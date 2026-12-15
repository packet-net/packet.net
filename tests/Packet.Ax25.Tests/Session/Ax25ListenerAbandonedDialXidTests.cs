using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Xid;
using Packet.Core;
using Xunit;
using static Packet.Ax25.Tests.Session.ListenerTestSupport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// packet.net#1019: a mod-128 dial with a held DL-DISCONNECT Request comes up and goes straight
/// down, so opening the post-UA XID exchange would put SABME, UA, XID, DISC, UA on the wire and
/// leave TM201 retrying XID commands after the link is gone. The exchanged is skipped when a
/// held disconnect is about to take the link down, the MDL is stopped when the link leaves the
/// connected states, and a late XID response is not merged into a link that is no longer up.
/// </summary>
public sealed class Ax25ListenerAbandonedDialXidTests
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
    public async Task An_abandoned_mod_128_dial_sends_DISC_without_an_XID_before_it_or_retries_after()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            N2 = 2,
            T1V = TimeSpan.FromSeconds(30),
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(Peer, Local, extended: true, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget); // SABME
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;
        session.CurrentState.Should().Be("AwaitingV22Connection");

        session.PostEvent(new DlDisconnectRequest());
        session.HeldInputs.Should().ContainSingle("AwaitingV22Connection saves DL-DISCONNECT Request");

        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.Next == "AwaitingRelease")
            {
                releasing.TrySetResult();
            }
        };
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));

        await releasing.Task.WaitAsync(Budget);
        var connected = await dial.WithTimeout(Budget);
        connected.Should().BeSameAs(session);
        session.CurrentState.Should().Be("AwaitingRelease");

        Sent(modem).Select(f => f.FrameType).Should().Equal(new[] { Ax25FrameType.Sabme, Ax25FrameType.Disc });

        // TM201 must not be running: several intervals later no XID command may have gone out.
        for (int i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(3050));
        }

        Sent(modem).Where(f => f.FrameType == Ax25FrameType.Xid).Should().BeEmpty(
            "the abandoned dial never opened an XID exchange and none outlives the link");
        session.CurrentState.Should().Be("AwaitingRelease");
    }

    private static async Task<(Ax25Listener Listener, LoopbackModem Modem, Ax25Session Session, FakeTimeProvider Time, int N1, int K, int N2, TimeSpan T1)>
        ConnectedAndNegotiatingAsync()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            N2 = 2,
            K = 8,
            T1V = TimeSpan.FromSeconds(30),
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(Peer, Local, extended: true, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget); // SABME
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        await dial.WithTimeout(Budget);

        await modem.SentFrames.WaitForCountAsync(2, Budget); // post-UA XID command
        Sent(modem)[1].FrameType.Should().Be(Ax25FrameType.Xid);
        session.CurrentState.Should().Be("Connected");

        return (listener, modem, session, time, session.Context.N1, session.Context.K,
            session.Context.N2, session.Context.T1V);
    }

    [Fact]
    public async Task A_link_dropping_mid_negotiation_stops_TM201()
    {
        var (listener, modem, session, time, unusedN1, unusedK, unusedN2, unusedT1) = await ConnectedAndNegotiatingAsync();
        await using var _ = listener;

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.Next == "Disconnected")
            {
                disconnected.TrySetResult();
            }
        };
        modem.InjectInbound(Ax25Frame.Disc(Local, Peer));
        await disconnected.Task.WaitAsync(Budget);
        session.CurrentState.Should().Be("Disconnected");

        var xidsWhenDropped = Sent(modem).Count(f => f.FrameType == Ax25FrameType.Xid);
        for (int i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(3050));
        }

        Sent(modem).Count(f => f.FrameType == Ax25FrameType.Xid).Should().Be(xidsWhenDropped,
            "TM201 stopped when the link left the connected states");
    }

    [Fact]
    public async Task A_late_XID_response_after_the_link_drops_is_not_merged()
    {
        var (listener, modem, session, unusedTime, n1Before, kBefore, n2Before, t1Before) = await ConnectedAndNegotiatingAsync();
        await using var _ = listener;

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.Next == "Disconnected")
            {
                disconnected.TrySetResult();
            }
        };
        modem.InjectInbound(Ax25Frame.Disc(Local, Peer));
        await disconnected.Task.WaitAsync(Budget);
        session.CurrentState.Should().Be("Disconnected");

        // A late XID response with different parameters must not merge into the dead link.
        var lateResponse = Ax25Frame.Xid(Local, Peer, XidInfoField.Encode(new XidParameters
        {
            HdlcOptionalFunctions = new HdlcOptionalFunctions
            {
                Reject = RejectMode.SelectiveReject,
                SrejMultiframe = true,
                Modulo128 = true,
                SegmenterReassembler = true,
            },
            IFieldLengthRxBits = XidParameters.OctetsToBits(Math.Max(1, n1Before - 1)),
            WindowSizeRx = 1,
            AckTimerMillis = (int)t1Before.TotalMilliseconds + 30000,
            Retries = n2Before + 5,
        }), isCommand: false, pollFinal: true);
        var before = Sent(modem).Count;
        modem.InjectInbound(lateResponse);

        // A poll command from the disconnected peer is always answered DM, which signals that
        // both frames have been dispatched.
        modem.InjectInbound(Ax25Frame.Rr(Local, Peer, nr: 0, isCommand: true, pollFinal: true));
        await modem.SentFrames.WaitForCountAsync(before + 1, Budget);

        session.CurrentState.Should().Be("Disconnected");
        var ctx = session.Context;
        ctx.N1.Should().Be(n1Before, "a late XID response is not merged into a link that is down");
        ctx.K.Should().Be(kBefore);
        ctx.N2.Should().Be(n2Before);
        ctx.T1V.Should().Be(t1Before);
    }
}
