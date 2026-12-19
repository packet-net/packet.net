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

        port.Carrier.Attach(radio);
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
        logs.Lines.Count(l => l == "ofdm-fm:test: carrier from the radio").Should().Be(1);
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

        port.Carrier.Attach(radio);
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
        port.Carrier.Attach(radio);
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
        logs.Lines.Count(l => l == "ofdm-fm:test: radio carrier lost, using the station's own detection")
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
        port.Carrier.Attach(radio);
        await ReportAsync(radio, io, Busy, busy: true);
        await StepAsync(clock, port, input);

        // A CCR session owns the port: no progress messages come while it runs.
        await radio.EnterCcrModeAsync().WaitAsync(TestWait.DefaultBudget);
        radio.ChannelBusy.Should().BeTrue("the driver still holds the last report");
        await StepAsync(clock, port, input);

        told.Should().Equal(["present", "not available"]);
    }

    [Fact]
    public async Task Disposing_the_port_detaches_before_the_radio_goes()
    {
        var clock = new FakeTimeProvider();
        var io = new FakeCcdiIo();
        await using TaitCcdiRadio radio = Radio(io, clock);
        var rig = Rig(clock, logs: null);
        OfdmFmPortTransport port = rig.Port;
        port.Carrier.Attach(radio);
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
        var feed = new RadioCarrierFeed("ofdm-fm:x", logs.CreateLogger("ofdm"));

        feed.Attach(new FakeRadioControl { Capabilities = RadioCapabilities.RssiRead });

        feed.Attached.Should().BeFalse();
        feed.Busy.Should().BeNull();
        logs.Lines.Should().Equal(
            "ofdm-fm:x: no radio carrier (the radio reports no carrier), using the station's own detection");
    }

    [Fact]
    public void The_supervisor_says_why_a_port_has_no_radio_carrier()
    {
        var logs = new CapturingLoggerFactory();
        var feed = new RadioCarrierFeed("ofdm-fm:x", logs.CreateLogger("ofdm"));
        var tait = new PortRadioConfig { Kind = "tait-ccdi", Port = "/dev/ttyUSB0" };

        PortSupervisor.FeedRadioCarrier(feed, config: null, radio: null);
        PortSupervisor.FeedRadioCarrier(feed, tait, radio: null);
        PortSupervisor.FeedRadioCarrier(feed, new PortRadioConfig { Kind = "rig" }, new FakeRadioControl());

        feed.Attached.Should().BeFalse();
        logs.Lines.Should().Equal(
            "ofdm-fm:x: no radio carrier (no radio on the port), using the station's own detection",
            "ofdm-fm:x: no radio carrier (radio not open), using the station's own detection",
            "ofdm-fm:x: no radio carrier (radio kind rig), using the station's own detection");

        PortSupervisor.FeedRadioCarrier(feed, tait, new FakeRadioControl());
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

        /// <summary>A reply to a written line (without its CR), or null for none.</summary>
        public Func<string, string?>? Reply { get; init; }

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
