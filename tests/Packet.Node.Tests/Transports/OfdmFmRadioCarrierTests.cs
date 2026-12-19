using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using M0LTE.Radio.Audio;
using M0LTE.Rig;
using M0LTE.Tait.Ccdi;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.Tests.Shared;
using OfdmTraceLevel = M0LTE.OfdmFm.TraceLevel;
using Pipe = Packet.Node.Tests.Transports.OfdmFmPortTransportTests.Pipe;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// An <c>ofdm-fm</c> port's carrier indication from its Tait (#1103): the radio's CCDI progress
/// messages reach the station as <c>SetExternalBusy</c>, the port's one open radio is shared and
/// sent nothing, and every way of losing it leaves the station on its own detection.
/// </summary>
/// <remarks>
/// The radio is the real CCDI driver over a scripted byte pipe, so the progress lines are parsed
/// exactly as they are off the cable. The station is real and runs on a fake clock that moves
/// 20 ms per receive block, only after the block has been processed; nothing waits on wall time.
/// What the station was told is read from its own detail trace, one line per
/// <c>SetExternalBusy</c> call.
/// </remarks>
[Trait("Category", "Node")]
public sealed class OfdmFmRadioCarrierTests
{
    private const int Rate = OfdmFmPortTransport.SampleRate;

    /// <summary>One read of the channel host on an ofdm-fm port: 20 ms.</summary>
    private static readonly float[] Silence = new float[Rate / 50];

    private static readonly TimeSpan ReadTime = TimeSpan.FromMilliseconds(20);

    private const string Busy = "p0205C9\r";
    private const string NotBusy = "p0206C8\r";
    private const string CarrierLine = "Carrier from the radio: ";
    private const string Name = "ofdm-fm vhf";

    /// <summary>The driver's RSSI query, its keep-alive probe in command mode.</summary>
    private const string RssiQuery = "q0450645C";

    /// <summary>FUNCTION 0/4/1, progress messages on (<c>f041</c>), without its checksum.</summary>
    private const string ProgressOn = "f03041";

    [Fact]
    public async Task Each_busy_edge_from_the_radio_reaches_the_station()
    {
        var clock = new FakeTimeProvider();
        var logs = new CapturingLoggerFactory();
        var io = new FakeCcdiIo();
        await using TaitCcdiRadio radio = Radio(io, clock);
        await using var rig = Rig(clock, logs);
        OfdmFmPortTransport port = rig.Port;
        Pipe input = rig.Input;
        var told = Told(port);

        port.Carrier.Attach(radio, Name);
        await StepAsync(clock, port, input);
        told.Should().BeEmpty("no report yet: the radio's carrier is unknown, which is what the station already has");

        await ReportAsync(radio, io, Busy, busy: true);
        await StepAsync(clock, port, input);
        await ReportAsync(radio, io, NotBusy, busy: false);
        await StepAsync(clock, port, input);
        await ReportAsync(radio, io, Busy, busy: true);
        await StepAsync(clock, port, input);
        await StepAsync(clock, port, input);

        told.Should().Equal(["present", "gone", "present"], "one call per change, none while it holds");
        io.Written.Should().BeEmpty("the feed borrows the port's radio and sends it nothing: no f041, no reset");
        logs.Lines.Count(l => l == "ofdm-fm vhf: carrier from the radio").Should().Be(1);
    }

    [Fact]
    public async Task Before_the_radio_reports_the_station_keeps_its_own_detection()
    {
        var clock = new FakeTimeProvider();
        var logs = new CapturingLoggerFactory();
        var io = new FakeCcdiIo();
        await using TaitCcdiRadio radio = Radio(io, clock);
        await using var rig = Rig(clock, logs);
        OfdmFmPortTransport port = rig.Port;
        Pipe input = rig.Input;
        var told = Told(port);

        port.Carrier.Attach(radio, Name);
        for (int i = 0; i < 10; i++)
        {
            await StepAsync(clock, port, input);
        }

        port.Carrier.Busy.Should().BeNull("progress messages are not confirmed until the radio reports");
        told.Should().BeEmpty();
        logs.Lines.Should().NotContain(l => l.Contains("carrier from the radio", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_lost_control_port_fails_open_and_says_so_once()
    {
        var clock = new FakeTimeProvider();
        var logs = new CapturingLoggerFactory();
        var io = new FakeCcdiIo();
        await using TaitCcdiRadio radio = Radio(io, clock);
        await using var rig = Rig(clock, logs);
        OfdmFmPortTransport port = rig.Port;
        Pipe input = rig.Input;
        var told = Told(port);
        port.Carrier.Attach(radio, Name);
        await ReportAsync(radio, io, Busy, busy: true);
        await StepAsync(clock, port, input);

        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        radio.ConnectionStateChanged += (_, state) =>
        {
            if (state == TaitConnectionState.Faulted)
            {
                faulted.TrySetResult();
            }
        };
        io.Lose();
        await faulted.Task.WaitAsync(TestWait.DefaultBudget);
        for (int i = 0; i < 5; i++)
        {
            await StepAsync(clock, port, input);
        }

        told.Should().Equal(["present", "not available"], "a radio that died busy must not hold the station off");
        port.Carrier.Busy.Should().BeNull();
        logs.Lines.Count(l => l == "ofdm-fm vhf: radio carrier lost, using the station's own detection")
            .Should().Be(1);
    }

    [Fact]
    public async Task A_session_that_takes_the_control_port_out_of_command_mode_fails_open()
    {
        var clock = new FakeTimeProvider();
        var io = new FakeCcdiIo { Reply = line => line.StartsWith("f0200", StringComparison.Ordinal) ? "M01R00\r" : null };
        await using TaitCcdiRadio radio = Radio(io, clock);
        await using var rig = Rig(clock, logs: null);
        OfdmFmPortTransport port = rig.Port;
        Pipe input = rig.Input;
        var told = Told(port);
        port.Carrier.Attach(radio, Name);
        await ReportAsync(radio, io, Busy, busy: true);
        await StepAsync(clock, port, input);

        // A CCR session owns the port: no progress messages come while it runs.
        await radio.EnterCcrModeAsync().WaitAsync(TestWait.DefaultBudget);
        radio.ChannelBusy.Should().BeTrue("the driver still holds the last report");
        await StepAsync(clock, port, input);

        told.Should().Equal(["present", "not available"]);
    }

    [Fact]
    public async Task A_busy_with_no_change_past_the_bound_stops_holding_the_station_until_the_next_change()
    {
        var clock = new FakeTimeProvider();
        var logs = new CapturingLoggerFactory();
        var io = new FakeCcdiIo();
        // The driver's own stale-busy check clears a busy only when the radio stops answering. With
        // it off the latched busy stays exactly as it does for a radio that answers every check:
        // a lost not-busy line, a radio that reset and forgot its progress messages, or an open
        // squelch.
        await using TaitCcdiRadio radio = TaitCcdiRadio.Open(
            io,
            new TaitCcdiRadioOptions
            {
                KeepAliveInterval = null,
                StaleBusyRevalidateAfter = null,
                PromptErrorGrace = TimeSpan.Zero,
            },
            clock);
        await using var rig = Rig(clock, logs);
        OfdmFmPortTransport port = rig.Port;
        Pipe input = rig.Input;
        var told = Told(port);
        port.Carrier.Attach(radio, Name);
        await ReportAsync(radio, io, Busy, busy: true);
        await StepAsync(clock, port, input);

        // Just inside the bound the busy still holds.
        clock.Advance(RadioCarrier.BusyBound - TimeSpan.FromMilliseconds(40));
        await StepAsync(clock, port, input);
        told.Should().Equal(["present"]);

        clock.Advance(TimeSpan.FromMinutes(5));
        await StepAsync(clock, port, input);
        await StepAsync(clock, port, input);
        told.Should().Equal(["present", "not available"], "a busy that never changes must not keep the station off the air");
        radio.ChannelBusy.Should().BeTrue("the driver still holds it; the port no longer believes it");

        // The radio is trusted again at its next change.
        await ReportAsync(radio, io, NotBusy, busy: false);
        await StepAsync(clock, port, input);
        await ReportAsync(radio, io, Busy, busy: true);
        await StepAsync(clock, port, input);
        told.Should().Equal(["present", "not available", "gone", "present"]);
        logs.Lines.Count(l => l == "ofdm-fm vhf: radio busy for over 60 s, using the station's own detection until it changes")
            .Should().Be(1);
        logs.Lines.Should().NotContain(l => l.Contains("radio carrier lost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_cabled_radio_whose_link_heals_gets_its_progress_messages_once_more()
    {
        var clock = new FakeTimeProvider();
        var logs = new CapturingLoggerFactory();
        var io = new FakeCcdiIo();
        await using TaitCcdiRadio radio = TaitCcdiRadio.Open(
            io,
            new TaitCcdiRadioOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(2),
                FaultAfterConsecutivePingFailures = 1,
                TransactionTimeout = TimeSpan.FromSeconds(10),
                StaleBusyRevalidateAfter = null,
                PromptErrorGrace = TimeSpan.Zero,
            },
            clock);
        var carrier = new RadioCarrier(clock, logs.CreateLogger("ofdm"));
        int faults = 0;
        int heals = 0;
        radio.ConnectionStateChanged += (_, state) =>
        {
            if (state == TaitConnectionState.Faulted)
            {
                Interlocked.Increment(ref faults);
            }
            else
            {
                Interlocked.Increment(ref heals);
            }
        };
        carrier.Attach(radio, Name);

        // The radio stops answering (power cycled): the keep-alive probe goes unanswered.
        await Wait.ForAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
                return Volatile.Read(ref faults) == 1;
            },
            "the unanswered probe faults the link");
        carrier.Busy.Should().BeNull();

        // It is back: it answers the probe and accepts the progress enable.
        io.Reply = line =>
            line == RssiQuery ? ".j07064-456C9\r." :
            line.StartsWith(ProgressOn, StringComparison.Ordinal) ? "." :
            null;
        await Wait.ForAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
                return logs.Lines.Contains("ofdm-fm vhf: radio link back, progress messages on again");
            },
            "the healed link has its progress messages enabled");
        Volatile.Read(ref heals).Should().Be(1);
        Count(io.Written, ProgressOn).Should().Be(1, "one enable for one recovery, never repeated");
        io.Written.Should().NotContain("^", "nothing resets the radio");

        await ReportAsync(radio, io, Busy, busy: true);
        carrier.Busy.Should().BeTrue("the radio's reports are believed again");
        carrier.Detach();
    }

    [Fact]
    public async Task Disposing_the_port_detaches_before_the_radio_goes()
    {
        var clock = new FakeTimeProvider();
        var io = new FakeCcdiIo();
        await using TaitCcdiRadio radio = Radio(io, clock);
        var rig = Rig(clock, logs: null);
        OfdmFmPortTransport port = rig.Port;
        port.Carrier.Attach(radio, Name);
        await ReportAsync(radio, io, Busy, busy: true);
        port.Carrier.Busy.Should().BeTrue();

        await rig.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);

        port.Carrier.Attached.Should().BeFalse();
        port.Carrier.Busy.Should().BeNull();
    }

    [Fact]
    public void A_radio_without_carrier_is_not_attached()
    {
        var logs = new CapturingLoggerFactory();
        var feed = new RadioCarrier(time: null, logs.CreateLogger("ofdm"));

        feed.Attach(new FakeRadioControl { Capabilities = RadioCapabilities.RssiRead }, "ofdm-fm x");

        feed.Attached.Should().BeFalse();
        feed.Busy.Should().BeNull();
        logs.Lines.Should().Equal(
            "ofdm-fm x: no radio carrier (the radio reports no carrier), using the station's own detection");
    }

    [Fact]
    public void The_supervisor_says_why_a_port_has_no_radio_carrier()
    {
        var logs = new CapturingLoggerFactory();
        var feed = new RadioCarrier(time: null, logs.CreateLogger("ofdm"));
        var tait = new PortRadioConfig { Kind = "tait-ccdi", Port = "/dev/ttyUSB0" };

        PortSupervisor.FeedRadioCarrier(feed, "ofdm-fm x", config: null, radio: null);
        PortSupervisor.FeedRadioCarrier(feed, "ofdm-fm x", tait, radio: null);
        PortSupervisor.FeedRadioCarrier(feed, "ofdm-fm x", new PortRadioConfig { Kind = "rig" }, new FakeRadioControl());

        feed.Attached.Should().BeFalse();
        logs.Lines.Should().Equal(
            "ofdm-fm x: no radio carrier (no radio on the port), using the station's own detection",
            "ofdm-fm x: no radio carrier (radio not open), using the station's own detection",
            "ofdm-fm x: no radio carrier (radio kind rig), using the station's own detection");

        PortSupervisor.FeedRadioCarrier(feed, "ofdm-fm x", tait, new FakeRadioControl());
        feed.Attached.Should().BeTrue();
    }

    [Fact]
    public async Task The_port_shares_its_one_radio_and_hands_it_over_for_a_programming_run()
    {
        const string endpoint = "ofdm-fm:/dev/pty-ofdm";
        var clock = new FakeTimeProvider();
        await using var firstRig = Rig(clock, logs: null);
        await using var secondRig = Rig(clock, logs: null);
        OfdmFmPortTransport first = firstRig.Port;
        OfdmFmPortTransport second = secondRig.Port;
        Pipe firstInput = firstRig.Input;
        Pipe secondInput = secondRig.Input;
        var toldFirst = Told(first);
        var toldSecond = Told(second);
        var before = new FakeRadioControl(name: "before");
        var after = new FakeRadioControl(name: "after");
        var radios = new FakeRadioControlFactory().Provide(before, after);
        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "NODE-1" },
            Ports =
            [
                new PortConfig
                {
                    Id = "ofdm",
                    Enabled = true,
                    Transport = new OfdmFmTransportConfig { Device = "/dev/pty-ofdm" },
                    Radio = new PortRadioConfig { Kind = "tait-ccdi", Port = "/dev/ttyUSB0", Baud = 28800 },
                },
            ],
        });
        var transports = new FakeTransportFactory().Provide(endpoint, first, second);

        await using var supervisor = new PortSupervisor(
            config, transports, clock, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            radioFactory: radios);
        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Contains("ofdm"), "the ofdm-fm port is up");

        radios.Requests.Should().ContainSingle("the port's radio is opened once and the feed borrows it");
        supervisor.GetPort("ofdm")!.Radio.Should().BeSameAs(before);
        supervisor.GetPort("ofdm")!.InnerTransport.Should().BeSameAs(first);
        first.Carrier.Attached.Should().BeTrue();
        before.RaiseCarrierSense(true, clock.GetUtcNow());
        await StepAsync(clock, first, firstInput);
        toldFirst.Should().Equal(["present"]);

        // What a programming run does: the port goes down, the programmer has the serial device,
        // the port comes back with the radio reopened. The audio ends first, so the station's
        // receive thread is not left waiting on it.
        firstInput.Dispose();
        (await supervisor.StopPortAsync("ofdm")).Should().BeTrue();
        first.Carrier.Attached.Should().BeFalse("the station stops reading the radio before it is closed");
        first.Carrier.Busy.Should().BeNull();
        before.Disposed.Should().BeTrue();

        (await supervisor.RestartPortAsync("ofdm")).Should().BeTrue();
        supervisor.GetPort("ofdm")!.InnerTransport.Should().BeSameAs(second, "the port is back on a new station");
        radios.Requests.Should().HaveCount(2, "one open per port start, never a second opener");
        second.Carrier.Attached.Should().BeTrue();

        await StepAsync(clock, second, secondInput);
        toldSecond.Should().BeEmpty("the reopened radio has not reported yet");
        after.RaiseCarrierSense(true, clock.GetUtcNow());
        await StepAsync(clock, second, secondInput);
        after.RaiseCarrierSense(false, clock.GetUtcNow());
        await StepAsync(clock, second, secondInput);
        toldSecond.Should().Equal(["present", "gone"]);
        secondInput.Dispose();
    }

    private static TaitCcdiRadio Radio(FakeCcdiIo io, FakeTimeProvider clock) => TaitCcdiRadio.Open(
        io,
        new TaitCcdiRadioOptions { KeepAliveInterval = null, PromptErrorGrace = TimeSpan.Zero },
        clock);

    private static Station Rig(FakeTimeProvider clock, CapturingLoggerFactory? logs)
    {
        var input = new Pipe();
        var output = new SilentOutput();
        var port = new OfdmFmPortTransport(
            input, output, output, clock,
            new OfdmFmStationHostOptions
            {
                RunJobsInline = true,
                LastIdentification = clock.GetUtcNow(),
                MorseIdentificationInterval = TimeSpan.Zero,
            },
            random: new Random(1),
            logger: logs?.CreateLogger("ofdm"));
        port.Station.TraceLevel = OfdmTraceLevel.Detail;
        return new Station(port, input);
    }

    /// <summary>A port over its audio input. Disposal ends the audio first, so the port's receive
    /// thread is not left waiting on a read when the port joins it.</summary>
    private sealed class Station(OfdmFmPortTransport port, Pipe input) : IAsyncDisposable
    {
        public OfdmFmPortTransport Port { get; } = port;

        public Pipe Input { get; } = input;

        public async ValueTask DisposeAsync()
        {
            Input.Dispose();
            await Port.DisposeAsync();
        }
    }

    /// <summary>What the station was told, one entry per <c>SetExternalBusy</c>, in order.</summary>
    private static ConcurrentQueue<string> Told(OfdmFmPortTransport port)
    {
        var told = new ConcurrentQueue<string>();
        port.Station.Trace += line =>
        {
            if (line.Text.StartsWith(CarrierLine, StringComparison.Ordinal))
            {
                told.Enqueue(line.Text[CarrierLine.Length..]);
            }
        };
        return told;
    }

    private static int Count(string text, string part)
    {
        int count = 0;
        for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>One receive block through the station, then the clock moves on by its length.</summary>
    private static async Task StepAsync(FakeTimeProvider clock, OfdmFmPortTransport port, Pipe input)
    {
        Task processed = port.NextBlockProcessed();
        input.Feed(Silence);
        clock.Advance(ReadTime);
        await processed.WaitAsync(TestWait.DefaultBudget);
    }

    /// <summary>The radio sends a progress line; returns once the driver has taken it in.</summary>
    private static async Task ReportAsync(TaitCcdiRadio radio, FakeCcdiIo io, string line, bool busy)
    {
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChange(object? sender, CarrierSenseChange change)
        {
            if (change.Busy == busy)
            {
                seen.TrySetResult();
            }
        }

        radio.CarrierSenseChanged += OnChange;
        try
        {
            io.Enqueue(line);
            await seen.Task.WaitAsync(TestWait.DefaultBudget);
        }
        finally
        {
            radio.CarrierSenseChanged -= OnChange;
        }
    }

    /// <summary>A Tait control port as a byte pipe: what the radio says is queued by the test,
    /// what is written to it is kept. A read blocks until there is something or the pipe ends.</summary>
    private sealed class FakeCcdiIo : ISerialIo
    {
        private readonly BlockingCollection<byte[]> _incoming = [];
        private readonly CancellationTokenSource _closed = new();
        private readonly StringBuilder _written = new();
        private readonly Lock _gate = new();

        private volatile Func<string, string?>? _reply;

        /// <summary>A reply to a written line (without its CR), or null for none. The test may
        /// change it while the driver runs.</summary>
        public Func<string, string?>? Reply
        {
            get => _reply;
            set => _reply = value;
        }

        public string PortName => "fake-ccdi";

        public string Written
        {
            get
            {
                lock (_gate)
                {
                    return _written.ToString();
                }
            }
        }

        public void Enqueue(string ascii) => _incoming.Add(Encoding.ASCII.GetBytes(ascii));

        /// <summary>The cable is pulled: every read from now fails.</summary>
        public void Lose() => _closed.Cancel();

        public int Read(byte[] buffer, int offset, int count)
        {
            byte[] chunk;
            try
            {
                chunk = _incoming.Take(_closed.Token);
            }
            catch (OperationCanceledException)
            {
                throw new IOException("the control port is gone");
            }

            chunk.CopyTo(buffer.AsSpan(offset, count));
            return chunk.Length;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            string ascii = Encoding.ASCII.GetString(buffer, offset, count);
            lock (_gate)
            {
                _written.Append(ascii);
            }

            if (Reply?.Invoke(ascii.TrimEnd('\r')) is { } reply)
            {
                Enqueue(reply);
            }
        }

        public void SetBaudRate(int baudRate)
        {
        }

        public void Dispose() => _closed.Cancel();
    }

    /// <summary>A playback device that takes everything and keys nothing.</summary>
    private sealed class SilentOutput : IAudioOutput, IPttControl
    {
        public int SampleRate => Rate;

        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }

        public void Key()
        {
        }

        public void Unkey()
        {
        }
    }
}
