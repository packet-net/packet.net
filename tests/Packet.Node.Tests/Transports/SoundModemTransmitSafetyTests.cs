using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using M0LTE.Radio.Audio;
using Packet.Ax25.Transport;
using Packet.Node.Core.Ardop;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Paging;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Packet.SoundModem.Channel;
using Xunit.Abstractions;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// Transmit safety of the sound-card paths (packet-net/packet.net#1112 and #1113): a failed device
/// releases the PTT and faults its port instead of ending the process or leaving the radio keyed.
/// Every timer under test (key-up limit, unkey retry, stop wait, reopen backoff) is on a fake
/// clock. The receive pump is a real thread that idles on a short real wait while its fake device
/// has nothing, and each wait for a signal has a generous real bound so a failure cannot hang the
/// run.
/// </summary>
[Trait("Category", "Node")]
[Collection(OfdmFmPortTransportTests.DeviceStaticsCollection)]
public sealed class SoundModemTransmitSafetyTests(ITestOutputHelper output)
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
        var limit = SoundModemTransmitGuard.OfdmFmKeyUpLimit;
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
        host.FaultReason.Should().Be("keyed for more than 35 s");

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
        ptt.Events.Should().Equal(["unkey"], "a key call that threw may still have keyed");
        host.Faulted.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_ptt_that_throws_on_dispose_still_leaves_its_port_retried_and_the_others_watched()
    {
        var clock = new FakeTimeProvider();
        var badCapture = new FakeCapture(Rate);
        var goodCapture = new FakeCapture(Rate);
        var log = new SignalLog();
        var bad = new SoundModemFrameTransport(
            Config("bad"), badCapture, new FakeOutput(Rate), new FakePtt { DisposeThrows = true }, clock, logger: log);
        var good = new SoundModemFrameTransport(Config("good"), goodCapture, new FakeOutput(Rate), new FakePtt(), clock);

        await AssertBothAreSupervised(clock, bad, badCapture, good, goodCapture);

        log.Lines.Should().Contain("soundmodem:bad: could not close the PTT (tty gone)");
    }

    [Fact]
    public async Task A_port_whose_teardown_throws_is_still_retried_and_the_others_watched()
    {
        var clock = new FakeTimeProvider();
        var badCapture = new FakeCapture(Rate);
        var goodCapture = new FakeCapture(Rate);
        var bad = new ThrowsOnDispose(
            new SoundModemFrameTransport(Config("bad"), badCapture, new FakeOutput(Rate), new FakePtt(), clock));
        var good = new SoundModemFrameTransport(Config("good"), goodCapture, new FakeOutput(Rate), new FakePtt(), clock);

        await AssertBothAreSupervised(clock, bad, badCapture, good, goodCapture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_service_whose_capture_fails_is_reopened_with_a_backoff(bool ardop)
    {
        var clock = new FakeTimeProvider();
        var log = new SignalLog();
        var first = new FakeInput(Rate);
        var third = new FakeInput(Rate);
        var secondTried = NewSignal();
        int opens = 0;
        SoundModemChannelHost.DeviceEndpoints = (_, _, _) =>
        {
            int open = Interlocked.Increment(ref opens);
            if (open == 2)
            {
                secondTried.TrySetResult();
                throw new IOException("still gone");
            }

            return (open == 1 ? first : third, new FakeOutput(Rate), new FakePtt { DisposeThrows = true });
        };
        try
        {
            var config = new TestConfigProvider(new NodeConfig
            {
                Identity = new Identity { Callsign = "NODE-1" },
                Paging = new PagingConfig { Enabled = !ardop, Device = "test", Port = 0 },
                Ardop = new ArdopConfig { Enabled = ardop, Device = "test", Port = 0 },
            });
            var paging = new PagingHostedService(config, log, clock);
            var ardopService = new ArdopHostedService(config, log, clock);
            await using var disposePaging = paging;
            await using var disposeArdop = ardopService;
            IHostedService service = ardop ? ardopService : paging;
            await service.StartAsync(CancellationToken.None);
            string name = ardop ? "ARDOP" : "POCSAG paging";
            Task faulted = log.Line($"{name} on test: receive failed (card gone); PTT released, retrying");
            Task quiet = log.Line($"{name} on test: still not opening (still gone)");
            Task back = log.Line($"{name} on test is back");

            first.Fail();
            await faulted.WaitAsync(Bound);
            await first.Disposed.WaitAsync(Bound);
            // The retry is armed once the old service has been torn down, under the same gate.
            await (ardop ? ardopService.Settled() : paging.Settled()).WaitAsync(Bound);

            clock.Advance(PortSupervisor.RetryInitialDelay);
            await secondTried.Task.WaitAsync(Bound);
            await quiet.WaitAsync(Bound);
            await (ardop ? ardopService.Settled() : paging.Settled()).WaitAsync(Bound);

            await AdvanceUntil(clock, back);

            (ardop ? ardopService.LocalCommandPort : paging.LocalPort).Should().NotBe(0);
        }
        finally
        {
            SoundModemChannelHost.DeviceEndpoints = null;
        }
    }

    [Fact]
    public async Task Stopping_while_keyed_does_not_finish_until_an_owed_unkey_has_succeeded()
    {
        var clock = new FakeTimeProvider();
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate) { Block = true };
        var ptt = new FakePtt { UnkeyFailures = 2 };
        var host = SoundModemChannelHost.Prepare(Rate, input, output, ptt, clock);
        host.Start();
        _ = Send(host);
        await output.Writing.WaitAsync(Bound);

        Task disposing = host.DisposeAsync().AsTask(); // the first unkey throws
        output.Release(); // and so does the one that ends the key-up
        await output.Disposed.WaitAsync(Bound);

        ptt.Keyed.Should().BeTrue();
        disposing.IsCompleted.Should().BeFalse("an unkey is still owed");
        ptt.Disposed.IsCompleted.Should().BeFalse("it is still needed");

        clock.Advance(SoundModemTransmitGuard.UnkeyRetryInterval);

        await disposing.WaitAsync(Bound);
        ptt.Keyed.Should().BeFalse();
        ptt.Events.Should().EndWith(["unkey", "dispose"]);
        ptt.UsesAfterDispose.Should().Be(0);
    }

    [Fact]
    public async Task Closing_waits_no_longer_than_its_bound_for_an_unkey()
    {
        var clock = new FakeTimeProvider();
        var log = new SignalLog();
        var ptt = new FakePtt { UnkeyFailures = int.MaxValue };
        var guard = new SoundModemTransmitGuard(
            ptt, clock, SoundModemTransmitGuard.FallbackKeyUpLimit, log, "card");
        guard.Key();
        guard.Release();
        Task closing = guard.CloseAsync(() =>
        {
            ptt.Dispose();
            return ValueTask.CompletedTask;
        }).AsTask();

        // One step: the retry timer re-arms from the time it fires, so it has run only once.
        clock.Advance(SoundModemTransmitGuard.CloseWait - TimeSpan.FromMilliseconds(1));
        closing.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));

        await closing.WaitAsync(Bound);
        ptt.Disposed.IsCompleted.Should().BeFalse("attempts remain");
        log.Lines.Should().Equal("card: closing with the PTT still busy; check the radio");
    }

    [Theory]
    [InlineData(1200, 1905)] // a 12 s frame: 12 x 127 x 1.25
    [InlineData(10, 60)] // a 0.1 s frame: the floor
    public void The_key_up_limit_follows_the_airtime_of_a_frame(int centiseconds, double expected)
    {
        TimeSpan limit = SoundModemTransmitGuard.KeyUpLimitFor(_ => new float[centiseconds * Rate / 100], Rate);

        limit.TotalSeconds.Should().Be(expected);
    }

    [Fact]
    public void A_modem_that_will_not_render_a_frame_leaves_the_fallback_limit()
        => SoundModemTransmitGuard.KeyUpLimitFor(_ => throw new NotSupportedException(), Rate)
            .Should().Be(TimeSpan.FromHours(2));

    [Fact]
    public void A_mode_that_will_not_carry_the_longest_frame_is_scaled_up_from_a_shorter_one()
    {
        // 100 samples an octet, nothing over 200 octets: 329 is refused, 164 renders.
        var lengths = new List<int>();
        TimeSpan limit = SoundModemTransmitGuard.KeyUpLimitFor(
            frame =>
            {
                lengths.Add(frame.Length);
                return frame.Length > 200 ? throw new ArgumentException("too long") : new float[frame.Length * 100];
            },
            Rate);

        lengths.Should().Equal(329, 164);
        limit.TotalSeconds.Should().BeApproximately(329 * 100.0 / Rate * 127 * 1.25, 0.001);
    }

    // Each against its plain mode: framing and error correction cost airtime, but not another order
    // of it. afsk1200-fx25 is the one that cannot carry the longest frame.
    [Theory]
    [InlineData("afsk1200-fx25", "afsk1200")]
    [InlineData("afsk300-il2p", "afsk300")]
    public async Task A_mode_with_more_framing_gets_a_limit_near_its_plain_mode(string mode, string plain)
    {
        TimeSpan limit = await LimitOf(mode);
        TimeSpan reference = await LimitOf(plain);

        output.WriteLine($"{mode}: {limit.TotalSeconds:0} s");
        limit.Should().BeGreaterThan(reference * 0.8).And.BeLessThan(reference * 2.5);
    }

    [Theory]
    [InlineData(true, 60)]
    [InlineData(false, 600)]
    public async Task A_service_has_its_own_key_up_limit(bool ardop, int seconds)
    {
        using var input = new FakeInput(Rate);
        using var sink = new FakeOutput(Rate);
        SoundModemChannelHost.DeviceEndpoints = (_, _, _) => (input, sink, new FakePtt());
        try
        {
            var config = new TestConfigProvider(new NodeConfig
            {
                Identity = new Identity { Callsign = "NODE-1" },
                Paging = new PagingConfig { Enabled = !ardop, Device = "test", Port = 0 },
                Ardop = new ArdopConfig { Enabled = ardop, Device = "test", Port = 0 },
            });
            var log = new SignalLog();
            await using var paging = new PagingHostedService(config, log, new FakeTimeProvider());
            await using var ardopService = new ArdopHostedService(config, log, new FakeTimeProvider());
            IHostedService service = ardop ? ardopService : paging;

            await service.StartAsync(CancellationToken.None);

            (ardop ? ardopService.KeyUpLimit : paging.KeyUpLimit).Should().Be(TimeSpan.FromSeconds(seconds));
        }
        finally
        {
            SoundModemChannelHost.DeviceEndpoints = null;
        }
    }

    private static async Task<TimeSpan> LimitOf(string mode)
    {
        SoundModemTransportConfig config = Config("card") with { Mode = mode, CaptureRate = 48_000 };
        await using var transport = new SoundModemFrameTransport(
            config, new FakeCapture(48_000), new FakeOutput(Packet.SoundModem.Modems.ModemCatalog.DspRateFor(mode)),
            new FakePtt(), new FakeTimeProvider());
        return transport.KeyUpLimit;
    }

    // The second figure is one window at default settings (32 frames), measured on these modems.
    [Theory]
    [InlineData("afsk1200", 60)]
    [InlineData("afsk300", 60)]
    [InlineData("freedv-datac14", 1624)]
    [InlineData("ms110d-wn0", 1170)]
    public async Task A_soundmodem_port_takes_its_key_up_limit_from_its_mode(string mode, int window)
    {
        SoundModemTransportConfig config = Config("card") with { Mode = mode, CaptureRate = 48_000 };
        int rate = Packet.SoundModem.Modems.ModemCatalog.DspRateFor(mode);
        await using var transport = new SoundModemFrameTransport(
            config, new FakeCapture(48_000), new FakeOutput(rate), new FakePtt(), new FakeTimeProvider());

        output.WriteLine($"{mode}: {transport.KeyUpLimit.TotalSeconds:0} s");
        transport.KeyUpLimit.Should().BeGreaterThan(TimeSpan.FromSeconds(window))
            .And.NotBe(SoundModemTransmitGuard.FallbackKeyUpLimit);
    }

    [Fact]
    public async Task A_ptt_that_never_unkeys_is_closed_after_the_last_attempt()
    {
        var clock = new FakeTimeProvider();
        var log = new SignalLog();
        var ptt = new FakePtt { UnkeyFailures = int.MaxValue };
        var guard = new SoundModemTransmitGuard(
            ptt, clock, SoundModemTransmitGuard.FallbackKeyUpLimit, log, "card");
        guard.Key();
        guard.Release();
        Task closing = guard.CloseAsync(() =>
        {
            ptt.Dispose();
            return ValueTask.CompletedTask;
        }).AsTask();

        for (int i = 1; i < SoundModemTransmitGuard.UnkeyAttempts; i++)
        {
            ptt.Disposed.IsCompleted.Should().BeFalse($"only {i} attempts have been made");
            clock.Advance(SoundModemTransmitGuard.UnkeyRetryInterval);
        }

        ptt.Disposed.IsCompleted.Should().BeTrue();
        await closing.WaitAsync(Bound);
        log.Lines.Should().Equal("card: PTT will not unkey (ptt gone); check the radio");
    }

    [Fact]
    public async Task A_key_that_throws_after_keying_is_unkeyed()
    {
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate);
        var ptt = new FakePtt { KeyThenThrow = true };
        var log = new SignalLog();
        await using var host = SoundModemChannelHost.Prepare(
            Rate, input, output, ptt, new FakeTimeProvider(), logger: log);
        Task logged = log.Line("PTT failed (answer lost)");
        host.Start();

        _ = Send(host);

        await logged.WaitAsync(Bound);
        ptt.Keyed.Should().BeFalse();
    }

    [Fact]
    public async Task A_stuck_write_that_returns_after_the_close_does_not_touch_the_ptt()
    {
        var clock = new FakeTimeProvider();
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate) { Block = true };
        var ptt = new FakePtt();
        var log = new SignalLog();
        var host = SoundModemChannelHost.Prepare(Rate, input, output, ptt, clock, logger: log);
        host.Start();
        _ = Send(host);
        await output.Writing.WaitAsync(Bound);
        Task disposing = host.DisposeAsync().AsTask();
        clock.Advance(SoundModemTransmitGuard.TransmitterStopWait);
        await disposing.WaitAsync(Bound);

        output.Release();
        await output.Disposed.WaitAsync(Bound);

        ptt.UsesAfterDispose.Should().Be(0);
        log.Lines.Should().NotContain(l => l.Contains("will not unkey", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stop_is_not_held_up_by_a_key_call_that_has_not_returned()
    {
        var clock = new FakeTimeProvider();
        using var input = new FakeInput(Rate);
        using var output = new FakeOutput(Rate);
        using var hold = new ManualResetEventSlim();
        var ptt = new FakePtt { HoldKey = hold };
        var host = SoundModemChannelHost.Prepare(Rate, input, output, ptt, clock);
        host.Start();
        _ = Send(host);
        await ptt.Keying.Task.WaitAsync(Bound);

        // Off this thread: with the lock held over the key call, the release would block here.
        Task disposing = Task.Run(() => host.DisposeAsync().AsTask());
        await AdvanceUntil(clock, disposing);
        ptt.Disposed.IsCompleted.Should().BeFalse("the key call still holds the device");

        hold.Set();

        await ptt.Disposed.WaitAsync(Bound);
        ptt.Keyed.Should().BeFalse();
        ptt.UsesAfterDispose.Should().Be(0);
    }

    [Fact]
    public async Task A_ptt_that_will_not_open_leaves_the_audio_unopened()
    {
        var captures = 0;
        SoundModemDevices.PttOpener = _ => throw new IOException("tty gone");
        SoundModemChannelHost.CaptureOpener = (_, _) =>
        {
            captures++;
            return new FakeInput(Rate);
        };
        try
        {
            Func<Task> open = () => SoundModemChannelHost.OpenAsync(
                "test", Rate, Rate, "serial:test", flex: null, flexPacketBuffer: 0, CancellationToken.None);

            await open.Should().ThrowAsync<IOException>().WithMessage("tty gone");
            captures.Should().Be(0);
        }
        finally
        {
            SoundModemDevices.PttOpener = null;
            SoundModemChannelHost.CaptureOpener = null;
        }
    }

    private static async Task AssertBothAreSupervised(
        FakeTimeProvider clock, IAx25Transport bad, FakeCapture badCapture, IAx25Transport good, FakeCapture goodCapture)
    {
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
            config, factory, clock, stateDirectory: TestPaths.NewDirectory("soundmodem-teardown"));
        var faulted = new List<string>();
        var badRetrying = NewSignal();
        var goodRetrying = NewSignal();
        supervisor.PortStateChanged += change =>
        {
            if (change.To == PortState.Faulted)
            {
                faulted.Add(change.PortId);
            }
            else if (change.To == PortState.Retrying)
            {
                (change.PortId == "bad" ? badRetrying : goodRetrying).TrySetResult();
            }
        };
        await supervisor.StartAsync();
        RunningPort first = supervisor.GetPort("bad")!;
        RunningPort second = supervisor.GetPort("good")!;

        badCapture.Fail();
        await Wait.ForAsync(() => !first.Listener.IsRunning, "the listener notices its pump faulted");
        await supervisor.SuperviseOnceAsync(CancellationToken.None);
        await badRetrying.Task.WaitAsync(Bound);
        supervisor.GetHealth("good")!.State.Should().Be(PortState.Up);

        goodCapture.Fail();
        await Wait.ForAsync(() => !second.Listener.IsRunning, "the listener notices its pump faulted");
        await supervisor.SuperviseOnceAsync(CancellationToken.None);
        await goodRetrying.Task.WaitAsync(Bound);

        faulted.Should().Equal("bad", "good");
    }

    // The task under test arms its timer on a thread the test does not see, so the clock is
    // stepped until it completes; the bound only stops a failure from hanging the run.
    private static async Task AdvanceUntil(FakeTimeProvider clock, Task done)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (!done.IsCompleted)
        {
            bound.Token.ThrowIfCancellationRequested();
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        await done;
    }

    private sealed class ThrowsOnDispose(IAx25Transport inner) : IAx25Transport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
            => inner.SendAsync(ax25, cancellationToken);

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default)
            => inner.ReceiveAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            throw new IOException("teardown failed");
        }
    }

    [Fact]
    public async Task The_reopen_backoff_doubles_from_5_s_to_60_s()
    {
        var clock = new RecordingClock();
        var retry = new SoundModemRetry(clock);

        retry.Arm(_ => Task.FromResult(false));
        for (int i = 0; i < 6; i++)
        {
            TimeSpan due = await clock.NextTimer().WaitAsync(Bound);
            clock.Advance(due);
        }

        retry.Cancel();
        clock.Delays.Take(6).Select(d => d.TotalSeconds).Should().Equal(5, 10, 20, 40, 60, 60);
    }

    /// <summary>A fake clock that says what each timer was set for.</summary>
    private sealed class RecordingClock : FakeTimeProvider
    {
        private readonly global::System.Threading.Channels.Channel<TimeSpan> _armed =
            global::System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();

        public List<TimeSpan> Delays { get; } = [];

        public Task<TimeSpan> NextTimer() => _armed.Reader.ReadAsync().AsTask();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            lock (Delays)
            {
                Delays.Add(dueTime);
            }

            _armed.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    private static SoundModemTransportConfig Config(string device) => new()
    {
        Device = device,
        Mode = "afsk1200",
        CaptureRate = Rate,
    };

    private static SoundModemTransmitGuard Guard(IPttControl ptt)
        => new(ptt, new FakeTimeProvider(), SoundModemTransmitGuard.FallbackKeyUpLimit, null, "test");

    private static Task Send(SoundModemChannelHost host)
        => host.Channel.EnqueueTransmit(_ => new float[100], ownsChannelTiming: true, source: host);

    private static Task Cancelled(CancellationToken token)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => done.TrySetResult());
        return done.Task;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A capture with nothing on it until it is told to fail.</summary>
    private sealed class FakeInput(int rate) : IAudioInput, IDisposable
    {
        private readonly TaskCompletionSource _disposed = NewSignal();
        private volatile bool _fail;

        public int SampleRate => rate;

        public Task Disposed => _disposed.Task;

        public void Fail() => _fail = true;

        public int Read(Span<float> destination)
            => _fail ? throw new InvalidOperationException("card gone") : 0;

        public void Dispose() => _disposed.TrySetResult();
    }

    private sealed class FakeCapture(int rate) : ISoundModemCapture
    {
        private volatile bool _fail;

        public int SampleRate => rate;

        public void Fail() => _fail = true;

        public int Read(Span<short> buffer)
            => _fail ? throw new InvalidOperationException("card gone") : 0;

        public void Dispose()
        {
        }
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

        private readonly TaskCompletionSource _disposed = NewSignal();
        private volatile bool _gone;

        public bool FailKey { get; init; }

        /// <summary>Key the transmitter, then throw: the answer to the request was lost.</summary>
        public bool KeyThenThrow { get; init; }

        public bool DisposeThrows { get; init; }

        /// <summary>When set, <see cref="Key"/> signals <see cref="Keying"/> and waits for it.</summary>
        public ManualResetEventSlim? HoldKey { get; init; }

        public TaskCompletionSource Keying { get; } = NewSignal();

        public Task Disposed => _disposed.Task;

        public int UsesAfterDispose { get; private set; }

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

            Keying.TrySetResult();
            HoldKey?.Wait();
            _keyed = true;
            Note("key");
            if (KeyThenThrow)
            {
                throw new IOException("answer lost");
            }
        }

        public void Unkey()
        {
            if (_gone)
            {
                UsesAfterDispose++;
                throw new ObjectDisposedException("ptt");
            }

            if (UnkeyFailures > 0)
            {
                UnkeyFailures--;
                throw new IOException("ptt gone");
            }

            _keyed = false;
            Interlocked.Increment(ref _unkeys);
            Note("unkey");
        }

        public void Dispose()
        {
            Note("dispose");
            _gone = true;
            _disposed.TrySetResult();
            if (DisposeThrows)
            {
                throw new IOException("tty gone");
            }
        }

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

        public string[] Lines
        {
            get
            {
                lock (_gate)
                {
                    return [.. _lines];
                }
            }
        }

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
