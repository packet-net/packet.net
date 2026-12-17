using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;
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
    public async Task A_port_built_without_a_callsign_refuses_to_send()
    {
        await using var tnc = new LoopbackTnc();
        await using var transport = await TransportFactory.Instance.CreateAsync(
            new KissTcpTransport { Host = "127.0.0.1", Port = tnc.Port });
        Connection connection = await tnc.ConnectionAsync(0);
        var refused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((KissModemPort)transport).Transport.Refused += text => refused.TrySetResult(text);

        await transport.SendAsync(UiFrame());

        (await refused.Task.WaitAsync(TimeSpan.FromSeconds(30))).Should().Contain("no callsign");
        await Task.Delay(SettleWindow);
        connection.Frames.Should().BeEmpty();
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
