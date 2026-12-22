using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using M0LTE.Radio.Audio;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Paging;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Packet.SoundModem.Channel;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// Transmit safety of the sound-card paths (packet-net/packet.net#1112 and #1113): a failed device
/// releases the PTT and faults its port instead of ending the process or leaving the radio keyed.
/// Every clock is fake; the waits are on signals, with a generous bound only so a failure cannot
/// hang the run.
/// </summary>
[Trait("Category", "Node")]
[Collection(OfdmFmPortTransportTests.DeviceStaticsCollection)]
public sealed class SoundModemTransmitSafetyTests
{
    private const int Rate = 12_000;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_capture_that_fails_while_keyed_unkeys_and_faults_the_host()
    {
        var clock = new FakeTimeProvider();
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate) { Block = true };
        var ptt = new FakePtt();
        await using var host = SoundModemChannelHost.Prepare(Rate, input, output, ptt, clock);
        Task faulted = Cancelled(host.Faulted);
        host.Start();
        _ = Send(host);
        await output.Writing.WaitAsync(Bound);
        ptt.Keyed.Should().BeTrue();

        input.Fail();

        await faulted.WaitAsync(Bound);
        ptt.Keyed.Should().BeFalse();
        host.FaultReason.Should().Be("receive failed (card gone)");
        output.Release();
    }

    [Fact]
    public async Task A_soundmodem_port_whose_capture_fails_unkeys_and_ends_receive_with_the_fault()
    {
        var clock = new FakeTimeProvider();
        using var capture = new FakeCapture(Rate);
        using var output = new FakeOutput(Rate) { Block = true };
        var ptt = new FakePtt();
        var log = new SignalLog();
        var transport = new SoundModemFrameTransport(
            Config("a"), capture, output, ptt, clock, logger: log);
        await transport.SetPersistenceAsync(255);
        Task logged = log.Line("receive failed (card gone); PTT released, restarting the port");
        Task send = transport.SendAwaitingCompletionAsync(new byte[20]);
        await output.Writing.WaitAsync(Bound);
        ptt.Keyed.Should().BeTrue();

        capture.Fail();

        Func<Task> receive = async () =>
        {
            await foreach (var _ in transport.ReceiveAsync())
            {
            }
        };
        await receive.Should().ThrowAsync<IOException>().WithMessage("receive failed (card gone)").WaitAsync(Bound);
        await ((Func<Task>)(() => send)).Should().ThrowAsync<IOException>().WaitAsync(Bound);
        ptt.Keyed.Should().BeFalse();
        await logged.WaitAsync(Bound);

        output.Release();
        await transport.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    [Fact]
    public async Task An_ofdm_fm_port_whose_capture_fails_ends_receive_with_the_fault()
    {
        using var input = new FakeInput(48_000);
        using var output = new FakeOutput(48_000);
        var ptt = new FakePtt();
        var log = new SignalLog();
        await using var port = new OfdmFmPortTransport(
            input, output, ptt, new FakeTimeProvider(), logger: log);
        Task logged = log.Line("receive failed (card gone); PTT released, restarting the port");
        Task receive = Task.Run(async () =>
        {
            await foreach (var _ in port.ReceiveAsync())
            {
            }
        });

        input.Fail();

        await ((Func<Task>)(() => receive)).Should().ThrowAsync<IOException>().WaitAsync(Bound);
        await logged.WaitAsync(Bound);
        ptt.Unkeys.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_failed_soundmodem_port_is_faulted_and_retried_while_the_other_port_stays_up()
    {
        var clock = new FakeTimeProvider();
        var badCapture = new FakeCapture(Rate);
        var bad = new SoundModemFrameTransport(Config("bad"), badCapture, new FakeOutput(Rate), new FakePtt(), clock);
        var good = new SoundModemFrameTransport(Config("good"), new FakeCapture(Rate), new FakeOutput(Rate), new FakePtt(), clock);
        var factory = new FakeTransportFactory()
            .Provide(Config("bad").DescribeEndpoint(), bad)
            .Provide(Config("good").DescribeEndpoint(), good);
        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "NODE-1" },
            Ports =
            [
                new PortConfig { Id = "bad", Enabled = true, Transport = Config("bad") },
                new PortConfig { Id = "good", Enabled = true, Transport = Config("good") },
            ],
        });
        await using var supervisor = new PortSupervisor(
            config, factory, clock, stateDirectory: TestPaths.NewDirectory("soundmodem-fault"));
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.PortStateChanged += change =>
        {
            if (change.PortId == "bad" && change.To == PortState.Retrying)
            {
                retrying.TrySetResult();
            }
        };
        await supervisor.StartAsync();
        RunningPort running = supervisor.GetPort("bad")!;

        badCapture.Fail();

        await Wait.ForAsync(() => !running.Listener.IsRunning, "the listener notices its pump faulted");
        await supervisor.SuperviseOnceAsync(CancellationToken.None);
        await retrying.Task.WaitAsync(Bound);
        supervisor.GetHealth("good")!.State.Should().Be(PortState.Up);
    }

    [Fact]
    public async Task A_paging_service_whose_capture_fails_stops_and_says_so()
    {
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate);
        var ptt = new FakePtt();
        var log = new SignalLog();
        SoundModemChannelHost.DeviceEndpoints = (_, _, _) => (input, output, ptt);
        try
        {
            var config = new TestConfigProvider(new NodeConfig
            {
                Identity = new Identity { Callsign = "NODE-1" },
                Paging = new PagingConfig { Enabled = true, Device = "test", Port = 0 },
            });
            await using var service = new PagingHostedService(config, log);
            await service.StartAsync(CancellationToken.None);
            service.LocalPort.Should().NotBe(0);
            Task logged = log.Line("receive failed (card gone); PTT released, stopped until the next config change");

            input.Fail();

            await logged.WaitAsync(Bound);
            // The host is disposed by the service stopping itself: nothing else here would.
            await input.Disposed.WaitAsync(Bound);
        }
        finally
        {
            SoundModemChannelHost.DeviceEndpoints = null;
        }
    }

    [Fact]
    public async Task The_host_opens_the_ptt_before_the_audio_and_releases_it_when_the_audio_will_not_open()
    {
        var ptt = new FakePtt();
        var opened = new List<string>();
        SoundModemDevices.PttOpener = _ =>
        {
            opened.Add("ptt");
            return ptt;
        };
        SoundModemChannelHost.CaptureOpener = (_, _) =>
        {
            opened.Add("capture");
            throw new IOException("no card");
        };
        try
        {
            Func<Task> open = () => SoundModemChannelHost.OpenAsync(
                "test", Rate, Rate, "serial:test", flex: null, flexPacketBuffer: 0, CancellationToken.None);

            await open.Should().ThrowAsync<IOException>().WithMessage("no card");
            opened.Should().Equal("ptt", "capture");
            ptt.Events.Should().Equal("unkey", "dispose");
        }
        finally
        {
            SoundModemDevices.PttOpener = null;
            SoundModemChannelHost.CaptureOpener = null;
        }
    }

    [Fact]
    public void A_soundmodem_port_opens_the_ptt_before_the_audio_and_releases_it_when_the_audio_will_not_open()
    {
        var ptt = new FakePtt();
        var opened = new List<string>();
        SoundModemDevices.PttOpener = _ =>
        {
            opened.Add("ptt");
            return ptt;
        };
        SoundModemFrameTransport.CaptureOpener = _ =>
        {
            opened.Add("capture");
            throw new IOException("no card");
        };
        try
        {
            Action open = () => SoundModemFrameTransport.Open(Config("test"));

            open.Should().Throw<IOException>().WithMessage("no card");
            opened.Should().Equal("ptt", "capture");
            ptt.Events.Should().Equal("unkey", "dispose");
        }
        finally
        {
            SoundModemDevices.PttOpener = null;
            SoundModemFrameTransport.CaptureOpener = null;
        }
    }

    [Fact]
    public async Task A_write_that_never_returns_is_unkeyed_at_the_limit_and_the_host_can_still_be_stopped()
    {
        var clock = new FakeTimeProvider();
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate) { Block = true };
        var ptt = new FakePtt();
        var limit = TimeSpan.FromSeconds(30);
        var host = SoundModemChannelHost.Prepare(Rate, input, output, ptt, clock, keyUpLimit: limit);
        Task faulted = Cancelled(host.Faulted);
        host.Start();
        _ = Send(host);
        await output.Writing.WaitAsync(Bound);

        clock.Advance(limit - TimeSpan.FromMilliseconds(1));
        ptt.Keyed.Should().BeTrue();
        clock.Advance(TimeSpan.FromMilliseconds(1));

        ptt.Keyed.Should().BeFalse();
        await faulted.WaitAsync(Bound);
        host.FaultReason.Should().Be("keyed for more than 30 s");

        Task disposing = host.DisposeAsync().AsTask();
        clock.Advance(SoundModemTransmitGuard.TransmitterStopWait);
        await disposing.WaitAsync(Bound);
        input.Disposed.IsCompleted.Should().BeTrue();
        ptt.Events.Should().EndWith("dispose");
        output.Disposed.IsCompleted.Should().BeFalse("closing under a write in progress is not safe");

        output.Release();
        await output.Disposed.WaitAsync(Bound);
    }

    [Fact]
    public async Task An_unkey_that_throws_is_retried_and_faults_the_host()
    {
        var clock = new FakeTimeProvider();
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate);
        var ptt = new FakePtt { UnkeyFailures = 1 };
        var log = new SignalLog();
        await using var host = SoundModemChannelHost.Prepare(Rate, input, output, ptt, clock, logger: log);
        Task faulted = Cancelled(host.Faulted);
        Task logged = log.Line("PTT failed (ptt gone)");
        host.Start();

        _ = Send(host);

        await faulted.WaitAsync(Bound);
        await logged.WaitAsync(Bound);
        host.FaultReason.Should().Be("PTT did not unkey (ptt gone)");
        ptt.Keyed.Should().BeTrue();

        clock.Advance(SoundModemTransmitGuard.UnkeyRetryInterval);

        ptt.Keyed.Should().BeFalse();
    }

    [Fact]
    public void A_released_guard_refuses_to_key_again()
    {
        var ptt = new FakePtt();
        var guard = Guard(ptt);
        guard.Release();

        Action key = guard.Key;

        key.Should().Throw<PttReleasedException>();
        ptt.Keyed.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_whose_transmit_loop_failed_disposes_without_throwing_and_releases_the_device()
    {
        var clock = new FakeTimeProvider();
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate) { FailWrites = true };
        var ptt = new FakePtt();
        var host = SoundModemChannelHost.Prepare(Rate, input, output, ptt, clock);
        Task faulted = Cancelled(host.Faulted);
        host.Start();
        _ = Send(host);
        await faulted.WaitAsync(Bound);
        host.FaultReason.Should().Be("transmit failed (playback gone)");
        ptt.Keyed.Should().BeFalse();

        Func<Task> dispose = () => host.DisposeAsync().AsTask();

        await dispose.Should().NotThrowAsync();
        input.Disposed.IsCompleted.Should().BeTrue();
        output.Disposed.IsCompleted.Should().BeTrue();
        ptt.Events.Should().EndWith("dispose");
    }

    [Fact]
    public async Task A_key_that_fails_is_logged_and_does_not_fault_the_host()
    {
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate);
        var ptt = new FakePtt { FailKey = true };
        var log = new SignalLog();
        await using var host = SoundModemChannelHost.Prepare(
            Rate, input, output, ptt, new FakeTimeProvider(), logger: log, endpoint: "card");
        Task logged = log.Line("card: PTT failed (ptt gone); check the PTT device");
        host.Start();

        _ = Send(host);

        await logged.WaitAsync(Bound);
        host.Faulted.IsCancellationRequested.Should().BeFalse();
    }

    private static SoundModemTransportConfig Config(string device) => new()
    {
        Device = device,
        Mode = "afsk1200",
        CaptureRate = Rate,
    };

    private static SoundModemTransmitGuard Guard(IPttControl ptt)
        => new(ptt, new FakeTimeProvider(), SoundModemTransmitGuard.DefaultKeyUpLimit, null, "test");

    private static Task Send(SoundModemChannelHost host)
        => host.Channel.EnqueueTransmit(_ => new float[100], ownsChannelTiming: true, source: host);

    private static Task Cancelled(CancellationToken token)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => done.TrySetResult());
        return done.Task;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A capture whose read waits until it is told to fail, or is disposed.</summary>
    private sealed class FakeInput(int rate) : IAudioInput, IDisposable
    {
        private readonly ManualResetEventSlim _wake = new();
        private readonly TaskCompletionSource _disposed = NewSignal();
        private volatile bool _fail;

        public int SampleRate => rate;

        public Task Disposed => _disposed.Task;

        public void Fail()
        {
            _fail = true;
            _wake.Set();
        }

        public int Read(Span<float> destination)
        {
            _wake.Wait();
            return _fail ? throw new InvalidOperationException("card gone") : 0;
        }

        public void Dispose()
        {
            _disposed.TrySetResult();
            _wake.Set();
        }
    }

    private sealed class FakeCapture(int rate) : ISoundModemCapture
    {
        private readonly ManualResetEventSlim _wake = new();
        private volatile bool _fail;

        public int SampleRate => rate;

        public void Fail()
        {
            _fail = true;
            _wake.Set();
        }

        public int Read(Span<short> buffer)
        {
            _wake.Wait();
            return _fail ? throw new InvalidOperationException("card gone") : 0;
        }

        public void Dispose() => _wake.Set();
    }

    private sealed class FakeOutput(int rate) : IAudioOutput, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _writing = NewSignal();
        private readonly TaskCompletionSource _disposed = NewSignal();

        public bool Block { get; init; }

        public bool FailWrites { get; init; }

        public int SampleRate => rate;

        public Task Writing => _writing.Task;

        public Task Disposed => _disposed.Task;

        public void Release() => _release.Set();

        public void Write(ReadOnlySpan<float> samples)
        {
            if (FailWrites)
            {
                throw new InvalidOperationException("playback gone");
            }

            _writing.TrySetResult();
            if (Block)
            {
                _release.Wait();
            }
        }

        public void Drain()
        {
        }

        public void Dispose() => _disposed.TrySetResult();
    }

    private sealed class FakePtt : IPttControl, IDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<string> _events = [];
        private volatile bool _keyed;
        private int _unkeys;

        public bool FailKey { get; init; }

        public int UnkeyFailures { get; set; }

        public bool Keyed => _keyed;

        public int Unkeys => Volatile.Read(ref _unkeys);

        public string[] Events
        {
            get
            {
                lock (_gate)
                {
                    return [.. _events];
                }
            }
        }

        public void Key()
        {
            if (FailKey)
            {
                throw new IOException("ptt gone");
            }

            _keyed = true;
            Note("key");
        }

        public void Unkey()
        {
            if (UnkeyFailures > 0)
            {
                UnkeyFailures--;
                throw new IOException("ptt gone");
            }

            _keyed = false;
            Interlocked.Increment(ref _unkeys);
            Note("unkey");
        }

        public void Dispose() => Note("dispose");

        private void Note(string what)
        {
            lock (_gate)
            {
                _events.Add(what);
            }
        }
    }

    /// <summary>A logger that signals when a line containing a fragment is written.</summary>
    private sealed class SignalLog : ILogger, ILoggerFactory, ILogger<OfdmFmPortTransport>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _lines = [];
        private readonly List<(string Fragment, TaskCompletionSource Seen)> _waits = [];

        public Task Line(string fragment)
        {
            lock (_gate)
            {
                var seen = NewSignal();
                if (_lines.Any(l => l.Contains(fragment, StringComparison.Ordinal)))
                {
                    seen.SetResult();
                }
                else
                {
                    _waits.Add((fragment, seen));
                }

                return seen.Task;
            }
        }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string line = formatter(state, exception);
            lock (_gate)
            {
                _lines.Add(line);
                foreach (var (fragment, seen) in _waits)
                {
                    if (line.Contains(fragment, StringComparison.Ordinal))
                    {
                        seen.TrySetResult();
                    }
                }
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
