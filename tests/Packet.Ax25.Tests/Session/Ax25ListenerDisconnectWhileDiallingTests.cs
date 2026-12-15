using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using static Packet.Ax25.Tests.Session.ListenerTestSupport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// AX.25 2.3 fix E (Packet.Ax25.Sdl 0.14.0): a DL-DISCONNECT Request asked for while dialling is
/// saved by Awaiting Connection / Awaiting V2.2 Connection and released into the first state
/// entered that does not save it. A dial that succeeds therefore sends DISC straight after the
/// link comes up. A dial that fails releases the request into Disconnected, whose DL-DISCONNECT
/// Request arm raises DL-DISCONNECT confirm. Before saves the input had no arm and was lost.
/// </summary>
public sealed class Ax25ListenerDisconnectWhileDiallingTests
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

    private static async Task<(Ax25Listener Listener, LoopbackModem Modem, Task<Ax25Session> Dial, Ax25Session Session, FakeTimeProvider Time)>
        StartDialAsync(bool extended)
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(Peer, Local, extended, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget);
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;
        session.CurrentState.Should().Be(extended ? "AwaitingV22Connection" : "AwaitingConnection");
        return (listener, modem, dial, session, time);
    }

    private static (ConcurrentQueue<DataLinkSignal> Signals, Task<string> Confirm) WatchSignals(Ax25Session session)
    {
        var signals = new ConcurrentQueue<DataLinkSignal>();
        var confirm = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DataLinkSignalEmitted += (_, sig) =>
        {
            signals.Enqueue(sig);
            if (sig is DataLinkDisconnectConfirm)
            {
                confirm.TrySetResult(session.CurrentState);
            }
        };
        return (signals, confirm.Task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_asked_for_while_dialling_is_acted_on_when_the_dial_succeeds(bool extended)
    {
        var (listener, modem, dial, session, time) = await StartDialAsync(extended);
        await using var _ = listener;
        var (signals, confirm) = WatchSignals(session);

        session.PostEvent(new DlDisconnectRequest());

        session.CurrentState.Should().Be(extended ? "AwaitingV22Connection" : "AwaitingConnection");
        session.HeldInputs.Should().ContainSingle("the request is held while the dial is still waiting");
        modem.SentFrames.Count.Should().Be(1, "a held request causes nothing while the dial waits");

        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));

        // The dial returns that the link came up, and the held request runs at once in Connected:
        // DISC goes out and the session is in AwaitingRelease. A mod-128 link also opens its
        // post-UA XID exchange on the way, so DISC is the last U frame after that.
        var connected = await dial.WithTimeout(Budget);
        connected.Should().BeSameAs(session);
        var expectedFrames = extended ? 3 : 2;
        await modem.SentFrames.WaitForCountAsync(expectedFrames, Budget);
        session.CurrentState.Should().Be("AwaitingRelease");
        session.HeldInputs.Should().BeEmpty("the held request was released in Connected");

        var sent = Sent(modem);
        sent.Count.Should().Be(expectedFrames);
        sent[0].FrameType.Should().Be(extended ? Ax25FrameType.Sabme : Ax25FrameType.Sabm);
        sent[^1].FrameType.Should().Be(Ax25FrameType.Disc);
        sent.Count(f => f.FrameType == Ax25FrameType.Disc).Should().Be(1);

        // The peer's UA to the DISC is byte-identical to the UA that connected the link, so
        // the duplicate-UA window drops it (packet.net#1020) and the release stays waiting.
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        session.CurrentState.Should().Be("AwaitingRelease");

        // T1 retries the DISC; the peer is by now Disconnected and answers it with DM(F=1).
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.From == "AwaitingRelease" && t.Next == "AwaitingRelease")
            {
                retried.TrySetResult();
            }
        };
        time.Advance(session.Context.T1V + TimeSpan.FromMilliseconds(50));
        await retried.Task.WaitAsync(Budget);
        Sent(modem).Count(f => f.FrameType == Ax25FrameType.Disc).Should().Be(2, "T1 retried the DISC");

        modem.InjectInbound(Ax25Frame.Dm(Local, Peer, finalBit: true));
        var stateAtConfirm = await confirm.WaitAsync(Budget);

        stateAtConfirm.Should().Be("Disconnected");
        session.CurrentState.Should().Be("Disconnected");
        signals.OfType<DataLinkDisconnectConfirm>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_asked_for_while_dialling_is_confirmed_from_Disconnected_when_the_dial_fails(bool extended)
    {
        var (listener, modem, dial, session, time) = await StartDialAsync(extended);
        await using var _ = listener;
        var (signals, confirm) = WatchSignals(session);

        session.PostEvent(new DlDisconnectRequest());
        session.HeldInputs.Should().ContainSingle("the request is held while dialling");

        if (extended)
        {
            // The default Ax25Spec48 quirk (ax25spec#48) degrades a DM to SABME into the v2.0
            // fallback: SABM goes out and the session moves to AwaitingConnection, which saves
            // the disconnect too.
            modem.InjectInbound(Ax25Frame.Dm(Local, Peer, finalBit: true));
            await modem.SentFrames.WaitForCountAsync(2, Budget);
            session.CurrentState.Should().Be("AwaitingConnection");
            session.HeldInputs.Should().ContainSingle("AwaitingConnection also saves DL-DISCONNECT Request");
            Sent(modem)[1].FrameType.Should().Be(Ax25FrameType.Sabm);
        }

        // The peer refuses the dial: Disconnected + DL-DISCONNECT indication, then the held
        // request is released into Disconnected, which raises DL-DISCONNECT confirm.
        modem.InjectInbound(Ax25Frame.Dm(Local, Peer, finalBit: true));
        var stateAtConfirm = await confirm.WaitAsync(Budget);

        stateAtConfirm.Should().Be("Disconnected");
        session.CurrentState.Should().Be("Disconnected");
        session.HeldInputs.Should().BeEmpty("the held request was released in Disconnected");
        signals.OfType<DataLinkDisconnectIndication>().Should().ContainSingle("the dial failure's indication");
        signals.OfType<DataLinkDisconnectConfirm>().Should().ContainSingle("the held request's confirmation");

        var act = async () => await dial;
        var ex = (await act.Should().ThrowAsync<Ax25ConnectFailedException>()).Which;
        ex.Failure.Should().Be(Ax25ConnectFailure.Refused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_then_connect_while_dialling_comes_up_and_goes_straight_down(bool extended)
    {
        var (listener, modem, dial, session, time) = await StartDialAsync(extended);
        await using var _ = listener;
        var (signals, confirm) = WatchSignals(session);

        session.PostEvent(new DlDisconnectRequest());
        session.PostEvent(new DlConnectRequest());

        // DL-CONNECT Request in the waiting state discards the frame queue and stays there; it
        // leaves the saved disconnect held. When the UA arrives the link comes up and the held
        // request takes it straight back down (packet.net#969).
        session.CurrentState.Should().Be(extended ? "AwaitingV22Connection" : "AwaitingConnection");
        session.HeldInputs.Should().ContainSingle("DiscardQueue does not discard held inputs");
        modem.SentFrames.Count.Should().Be(1, "the dial had sent only its establish frame");

        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));

        var connected = await dial.WithTimeout(Budget);
        connected.Should().BeSameAs(session);
        var expectedFrames = extended ? 3 : 2;
        await modem.SentFrames.WaitForCountAsync(expectedFrames, Budget);
        session.CurrentState.Should().Be("AwaitingRelease");
        var sent = Sent(modem);
        sent[0].FrameType.Should().Be(extended ? Ax25FrameType.Sabme : Ax25FrameType.Sabm);
        sent[^1].FrameType.Should().Be(Ax25FrameType.Disc);

        // The UA to the DISC matches the connecting UA and is dropped (packet.net#1020), so
        // T1 retries the DISC and the now-Disconnected peer answers that with DM(F=1).
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        session.CurrentState.Should().Be("AwaitingRelease");

        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.From == "AwaitingRelease" && t.Next == "AwaitingRelease")
            {
                retried.TrySetResult();
            }
        };
        time.Advance(session.Context.T1V + TimeSpan.FromMilliseconds(50));
        await retried.Task.WaitAsync(Budget);

        modem.InjectInbound(Ax25Frame.Dm(Local, Peer, finalBit: true));
        await confirm.WaitAsync(Budget);
        session.CurrentState.Should().Be("Disconnected");
        signals.OfType<DataLinkDisconnectConfirm>().Should().ContainSingle();
    }
}
