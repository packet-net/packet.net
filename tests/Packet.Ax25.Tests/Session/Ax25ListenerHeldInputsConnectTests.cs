using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using static Packet.Ax25.Tests.Session.ListenerTestSupport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// packet.net#1021: the listener keeps one cached session per (local, remote) for every layer-3
/// user. If a disconnect was asked for while a dial was still in Awaiting Connection and that
/// first caller gave up, the request stays held in the cached session. A second caller's
/// ConnectAsync must not join that session and be handed a link the held request is about to
/// tear down: it waits for the held input to be consumed before dialling afresh.
/// </summary>
public sealed class Ax25ListenerHeldInputsConnectTests
{
    private static readonly Callsign Local = new("N0AAA", 3);
    private static readonly Callsign Peer = new("N0BBB", 3);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private static List<Ax25Frame> Sent(LoopbackModem modem) =>
        modem.SentFrames.SnapshotList()
            .Select(b => Ax25Frame.TryParse(b.Span, Ax25ParseOptions.Lenient, out var f) ? f : null)
            .Where(f => f is not null)
            .Select(f => f!)
            .ToList();

    [Fact]
    public async Task A_second_dial_waits_for_the_cached_session_s_held_disconnect_before_connecting()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        // First caller starts a mod-8 dial and gives up while the link is still waiting for its UA.
        using var firstCancel = new CancellationTokenSource();
        var firstDial = listener.ConnectAsync(Peer, Local, extended: false, preConnectXidNegotiatesSrej: false, firstCancel.Token);
        await modem.SentFrames.WaitForCountAsync(1, Budget); // SABM
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;
        session.CurrentState.Should().Be("AwaitingConnection");
        firstCancel.Cancel();
        var firstAct = async () => await firstDial;
        await firstAct.Should().ThrowAsync<OperationCanceledException>();

        // Another layer-3 user asks for a disconnect while dial 1 still waits: the request is held.
        session.PostEvent(new DlDisconnectRequest());
        session.HeldInputs.Should().ContainSingle("AwaitingConnection saves DL-DISCONNECT Request");

        // Second caller dials the same peer while that request is held. It must wait, not join
        // the first caller's dial: when the UA arrives the held request takes the link straight
        // down, and only after that release is over may the new dial go on the air.
        var secondDial = listener.ConnectAsync(Peer, Local, extended: false, preConnectXidNegotiatesSrej: false);

        // The UA answers dial 1: the link comes up and the held disconnect sends DISC at once.
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        await modem.SentFrames.WaitForCountAsync(2, Budget); // DISC
        session.CurrentState.Should().Be("AwaitingRelease");
        Sent(modem)[1].FrameType.Should().Be(Ax25FrameType.Disc);

        secondDial.IsCompleted.Should().BeFalse(
            "the second dial waits while the first caller's held disconnect is being torn down");

        // The peer answers the DISC. Now the cached session is Disconnected with its held input
        // consumed, and the second dial goes afresh with its own SABM.
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        await modem.SentFrames.WaitForCountAsync(3, Budget); // the second dial's SABM
        session.CurrentState.Should().Be("AwaitingConnection");
        Sent(modem)[2].FrameType.Should().Be(Ax25FrameType.Sabm, "the second dial starts a fresh connection");

        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        var connected = await secondDial.WithTimeout(Budget);

        connected.Should().BeSameAs(session, "the listener keeps one session per (local, remote)");
        connected.CurrentState.Should().Be("Connected");
        connected.HeldInputs.Should().BeEmpty();
        Sent(modem).Select(f => f.FrameType).Should().Equal(Ax25FrameType.Sabm, Ax25FrameType.Disc, Ax25FrameType.Sabm);
    }
}
