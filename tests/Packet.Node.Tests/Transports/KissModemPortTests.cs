using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Packet.Ax25.Session;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Connection = Packet.Node.Tests.Transports.LoopbackTnc.Connection;

namespace Packet.Node.Tests.Transports;

/// <summary>A kiss-tcp port behind the host interface: its shape, its identity, its parameters and its echo timeouts, over a loopback socket.</summary>
public sealed class KissModemPortTests
{
    private static readonly TimeSpan SettleWindow = TimeSpan.FromMilliseconds(250);

    private static byte[] UiFrame(byte info = 0x11)
    {
        var bytes = new List<byte>();
        AddAddress(bytes, "M0BBB", 2, last: false);
        AddAddress(bytes, "M0AAA", 1, last: true);
        bytes.Add(0x03);
        bytes.Add(0xF0);
        bytes.Add(info);
        return [.. bytes];
    }

    private static void AddAddress(List<byte> bytes, string call, int ssid, bool last)
    {
        foreach (char c in call.PadRight(6))
        {
            bytes.Add((byte)(c << 1));
        }

        bytes.Add((byte)(0x60 | (ssid << 1) | (last ? 1 : 0)));
    }

    private static Task<IAx25Transport> OpenViaFactoryAsync(LoopbackTnc tnc, bool ackMode, bool t1FromTxComplete, TimeProvider? time = null, string callsign = "M0AAA")
        => TransportFactory.Instance.CreateAsync(
            new KissTcpTransport { Host = "127.0.0.1", Port = tnc.Port },
            new TransportOpenContext(callsign, Path.GetTempPath(), ackMode, t1FromTxComplete),
            time);

    [Fact]
    public async Task The_factory_returns_a_port_over_the_kiss_tcp_driver()
    {
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: false, t1FromTxComplete: false);

        var port = transport.Should().BeOfType<KissModemPort>().Subject;
        port.Driver.Should().BeOfType<KissTcpClient>();
    }

    [Fact]
    public async Task Without_ackmode_or_t1_from_tx_complete_the_port_offers_no_completion()
    {
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: false, t1FromTxComplete: false);

        transport.Should().NotBeAssignableTo<ITxCompletionTransport>();
        transport.Should().NotBeAssignableTo<ILinkAdvisor>();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Either_setting_turns_ackmode_on_and_the_port_offers_completion(bool ackMode, bool t1FromTxComplete)
    {
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode, t1FromTxComplete);

        transport.Should().BeAssignableTo<ITxCompletionTransport>();
        ((KissModemPort)transport).Modem.Capabilities.ExactTransmitted.Should().BeTrue();
        transport.Should().NotBeAssignableTo<ILinkAdvisor>("a KISS modem states no advice, so the node's own timers and gate stay in charge");
    }

    [Fact]
    public async Task A_driver_that_cannot_do_ackmode_gives_a_plain_port_whatever_the_settings()
    {
        // The reconnect and pacing wrappers claim completion over any inner, so the port must not offer what its driver cannot give.
        var driver = new PlainDriver();
        await using KissModemPort port = await KissModemPort.OpenAsync(driver, "M0AAA", ackMode: true, t1FromTxComplete: true, TimeProvider.System);

        port.Should().NotBeAssignableTo<ITxCompletionTransport>();
        port.Modem.Capabilities.ExactTransmitted.Should().BeFalse();
        port.Driver.Should().BeSameAs(driver);
    }

    [Fact]
    public async Task The_node_callsign_is_the_modems_identity_and_frames_are_sent()
    {
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: false, t1FromTxComplete: false);
        Connection connection = await tnc.ConnectionAsync(0);

        await transport.SendAsync(UiFrame());

        await connection.WaitForAsync(f => f.Any(x => x.Command == KissCommand.Data));
        connection.Frames.Single().Payload.Should().Equal(UiFrame());
    }

    [Fact]
    public async Task A_kiss_tcp_port_is_not_built_without_a_callsign()
    {
        await using var tnc = new LoopbackTnc();
        var config = new KissTcpTransport { Host = "127.0.0.1", Port = tnc.Port };

        Func<Task> plain = () => TransportFactory.Instance.CreateAsync(config);
        Func<Task> empty = () => TransportFactory.Instance.CreateAsync(config, new TransportOpenContext("", Path.GetTempPath()));

        await plain.Should().ThrowAsync<InvalidOperationException>().WithMessage("*callsign*");
        await empty.Should().ThrowAsync<InvalidOperationException>().WithMessage("*callsign*");
    }

    [Fact]
    public async Task A_refused_frame_is_logged_as_one_line()
    {
        await using var tnc = new LoopbackTnc();
        var log = new CapturingLogger();
        var driver = await KissTcpClient.ConnectAsync("127.0.0.1", tnc.Port);
        await using KissModemPort port = await KissModemPort.OpenAsync(driver, "M0AAA", ackMode: false, t1FromTxComplete: false, TimeProvider.System, log, "kiss-tcp:test");
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        port.Transport.Refused += _ => refused.TrySetResult();

        await port.SendAsync(new byte[3000]);
        await refused.Task.WaitAsync(TimeSpan.FromSeconds(30));

        log.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, int Id, string Text)>(
            e => e.Level == LogLevel.Warning && e.Id == 5114 && e.Text.Contains("kiss-tcp:test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_missed_echo_through_the_pacing_wrapper_is_a_debug_line_not_a_warning()
    {
        var time = new FakeTimeProvider();
        var log = new CapturingLogger();
        await using var tnc = new LoopbackTnc();
        IAx25Transport port = await OpenViaFactoryAsync(tnc, ackMode: true, t1FromTxComplete: false, time);
        var reconnecting = new ReconnectingKissModem(port, _ => throw new IOException("no re-dial expected"), "kiss-tcp:test", NullLogger.Instance, time);
        await using var paced = new PacingKissModem(reconnecting, PacingKissModem.DefaultPacingTimeout, log, time);
        Connection connection = await tnc.ConnectionAsync(0);

        await paced.SendAsync(UiFrame());
        await connection.WaitForAsync(f => f.Count == 1);
        time.Advance(PacingKissModem.DefaultPacingTimeout);
        await log.WaitForAsync(e => e.Id == 5111);

        log.Entries.Should().ContainSingle(e => e.Id == 5111 && e.Level == LogLevel.Debug);
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_completion_send_whose_echo_never_comes_ends_in_a_timeout_exception()
    {
        var time = new FakeTimeProvider();
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: true, t1FromTxComplete: false, time);
        Connection connection = await tnc.ConnectionAsync(0);

        Task<TxCompletion> send = ((ITxCompletionTransport)transport).SendAwaitingCompletionAsync(UiFrame());
        await connection.WaitForAsync(f => f.Count == 1);
        time.Advance(KissModemPort.PacedAckTimeout);

        await send.Invoking(t => t).Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task A_completion_send_in_flight_when_the_link_drops_ends_in_an_object_disposed_exception()
    {
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: true, t1FromTxComplete: false);
        Connection connection = await tnc.ConnectionAsync(0);

        Task<TxCompletion> send = ((ITxCompletionTransport)transport).SendAwaitingCompletionAsync(UiFrame());
        await connection.WaitForAsync(f => f.Count == 1);
        connection.Close();

        await send.Invoking(t => t).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_listener_straight_on_a_port_stops_when_the_drivers_stream_ends()
    {
        // With no re-dial wrapper above it (a local line), a clean end would leave the listener running and the port up but deaf.
        var time = new FakeTimeProvider();
        var driver = new EndableDriver();
        await using KissModemPort port = await KissModemPort.OpenAsync(driver, "M0AAA", ackMode: false, t1FromTxComplete: false, time);
        await using var listener = new Ax25Listener(port, new Ax25ListenerOptions { MyCall = new Packet.Core.Callsign("M0AAA", 1) }, time);
        await listener.StartAsync();
        listener.IsRunning.Should().BeTrue();

        driver.End();

        await Wait.ForAsync(() => !listener.IsRunning, "the listener stops when the link closes");
    }

    [Fact]
    public async Task A_port_that_is_disposed_ends_its_stream_without_a_fault()
    {
        var driver = new EndableDriver();
        KissModemPort port = await KissModemPort.OpenAsync(driver, "M0AAA", ackMode: false, t1FromTxComplete: false, TimeProvider.System);
        Task read = Task.Run(async () =>
        {
            await foreach (Ax25InboundFrame unused in port.ReceiveAsync())
            {
            }
        });

        await Wait.ForAsync(() => port.Transport.Idle, "the stream is being read");

        await port.DisposeAsync();

        await read.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task The_csma_parameters_go_straight_to_the_driver()
    {
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: false, t1FromTxComplete: false);
        Connection connection = await tnc.ConnectionAsync(0);
        var csma = transport.Should().BeAssignableTo<ICsmaChannelParams>().Subject;

        await csma.SetTxDelayAsync(40);
        await csma.SetPersistenceAsync(63);
        await csma.SetSlotTimeAsync(10);
        await csma.SetTxTailAsync(2);

        await connection.WaitForAsync(f => f.Count >= 4);
        connection.Frames.Select(f => (f.Command, f.Payload[0])).Should().Equal(
            (KissCommand.TxDelay, (byte)40),
            (KissCommand.Persistence, (byte)63),
            (KissCommand.SlotTime, (byte)10),
            (KissCommand.TxTail, (byte)2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_ackmode_a_missed_echo_ends_the_frame_at_5_seconds(bool t1AsWell)
    {
        var time = new FakeTimeProvider();
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: true, t1FromTxComplete: t1AsWell, time);
        var port = (KissModemPort)transport;
        Connection connection = await tnc.ConnectionAsync(0);
        var dropped = new TaskCompletionSource<DropReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        port.Modem.Dropped += e => dropped.TrySetResult(e.Reason);

        await transport.SendAsync(UiFrame());
        await connection.WaitForAsync(f => f.Count == 1);
        time.Advance(KissModemPort.PacedAckTimeout);

        (await dropped.Task.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(DropReason.Expired);
        KissModemPort.PacedAckTimeout.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task With_t1_from_tx_complete_alone_a_missed_echo_waits_30_seconds()
    {
        var time = new FakeTimeProvider();
        await using var tnc = new LoopbackTnc();
        await using var transport = await OpenViaFactoryAsync(tnc, ackMode: false, t1FromTxComplete: true, time);
        var port = (KissModemPort)transport;
        Connection connection = await tnc.ConnectionAsync(0);
        var dropped = new TaskCompletionSource<DropReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        port.Modem.Dropped += e => dropped.TrySetResult(e.Reason);

        await transport.SendAsync(UiFrame());
        await connection.WaitForAsync(f => f.Count == 1);

        // A window of frames can be queued in the TNC ahead of this one, so the paced figure is not enough here. A bounded window before a negative check.
        time.Advance(KissModemPort.PacedAckTimeout);
        await Task.Delay(SettleWindow);
        dropped.Task.IsCompleted.Should().BeFalse("5 s is the paced figure, and nothing paces this shape");

        time.Advance(KissModemPort.UnpacedAckTimeout - KissModemPort.PacedAckTimeout);
        (await dropped.Task.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(DropReason.Expired);
        KissModemPort.UnpacedAckTimeout.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task With_ackmode_the_pacing_wrapper_leaves_one_frame_with_the_modem_at_a_time()
    {
        // The 5 s echo timeout runs from hand-off to the modem. Under ackMode the pacing wrapper hands over one frame at a time, so the timer covers
        // one frame on the air and not a window of them queued in the TNC.
        var time = new FakeTimeProvider();
        await using var tnc = new LoopbackTnc();
        IAx25Transport transport = await OpenViaFactoryAsync(tnc, ackMode: true, t1FromTxComplete: false, time);
        var reconnecting = new ReconnectingKissModem(transport, _ => throw new IOException("no re-dial expected"), "kiss-tcp:test", NullLogger.Instance, time);
        await using var paced = new PacingKissModem(reconnecting, PacingKissModem.DefaultPacingTimeout, null, time);
        Connection connection = await tnc.ConnectionAsync(0);

        await paced.SendAsync(UiFrame(0x11));
        await paced.SendAsync(UiFrame(0x22));
        await paced.SendAsync(UiFrame(0x33));
        await connection.WaitForAsync(f => f.Count == 1);

        // Nothing is echoed: a bounded window before the negative check.
        await Task.Delay(SettleWindow);
        connection.Frames.Should().HaveCount(1, "the next frame waits for this one's echo");

        await connection.WriteAsync(KissEncoder.Encode(0, KissCommand.AckMode, connection.Frames[0].Payload.AsSpan(0, 2)));
        await connection.WaitForAsync(f => f.Count == 2);
        connection.Frames.Select(f => f.Payload[^1]).Should().Equal((byte)0x11, (byte)0x22);
    }

    private sealed class EndableDriver : IAx25Transport
    {
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void End() => ended.TrySetResult();

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            yield break;
        }

        public ValueTask DisposeAsync()
        {
            ended.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly object gate = new();
        private readonly List<(LogLevel Level, int Id, string Text)> entries = [];
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<(LogLevel Level, int Id, string Text)> Entries
        {
            get
            {
                lock (gate)
                {
                    return [.. entries];
                }
            }
        }

        public async Task WaitForAsync(Func<(LogLevel Level, int Id, string Text), bool> match)
        {
            while (true)
            {
                Task signal;
                lock (gate)
                {
                    if (entries.Any(match))
                    {
                        return;
                    }

                    signal = changed.Task;
                }

                await signal.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (gate)
            {
                entries.Add((logLevel, eventId.Id, formatter(state, exception)));
                TaskCompletionSource old = changed;
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                old.TrySetResult();
            }
        }
    }

    private sealed class PlainDriver : IAx25Transport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
