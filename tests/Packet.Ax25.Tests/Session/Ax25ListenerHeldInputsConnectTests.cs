using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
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

    private static async Task<(Ax25Listener Listener, Ax25Session Session, Task<Ax25Session> Waiter)>
        DialWaitingOnHeldDisconnectAsync(
            FakeTimeProvider time, IAx25Transport modem, ObservableList<ReadOnlyMemory<byte>> sentFrames)
    {
        var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        using var firstCancel = new CancellationTokenSource();
        var firstDial = listener.ConnectAsync(Peer, Local, extended: false, preConnectXidNegotiatesSrej: false, firstCancel.Token);
        await sentFrames.WaitForCountAsync(1, Budget); // SABM
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;
        firstCancel.Cancel();
        var firstAct = async () => await firstDial;
        await firstAct.Should().ThrowAsync<OperationCanceledException>();

        session.PostEvent(new DlDisconnectRequest());
        session.HeldInputs.Should().ContainSingle("AwaitingConnection saves DL-DISCONNECT Request");

        var waiter = listener.ConnectAsync(Peer, Local, extended: false, preConnectXidNegotiatesSrej: false);
        return (listener, session, waiter);
    }

    [Fact]
    public async Task A_dial_waiting_on_held_inputs_fails_on_its_backstop_on_the_listener_clock()
    {
        var time = new FakeTimeProvider();
        var modem = new AdvisorModem();
        var (listener, session, waiter) = await DialWaitingOnHeldDisconnectAsync(time, modem, modem.SentFrames);
        await using var _ = listener;

        // Hold T1 so the held disconnect cannot be released by the data link's own retries;
        // only the listener's backstop can end the wait.
        modem.SetBusy(true);

        int n2 = session.Context.N2;
        var budget = TimeSpan.FromMilliseconds(
            (n2 + 1) * ((2 * session.Context.T1V.TotalMilliseconds) + (125 * n2)));

        waiter.IsCompleted.Should().BeFalse("nothing has consumed the held input");
        time.Advance(budget - TimeSpan.FromMilliseconds(100));
        waiter.IsCompleted.Should().BeFalse("the listener clock has not reached the backstop");

        time.Advance(TimeSpan.FromMilliseconds(200));
        var act = async () => await waiter.WithTimeout(Budget);
        var ex = (await act.Should().ThrowAsync<TimeoutException>()).Which;
        ex.Message.Should().StartWith($"outbound connect to {Peer} timed out",
            "the dial budget's own TimeoutException, not the test guard's");
        session.CurrentState.Should().Be("AwaitingConnection");
    }

    [Fact]
    public async Task Disposing_the_listener_ends_a_dial_waiting_on_held_inputs_promptly()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        var (listener, _, waiter) = await DialWaitingOnHeldDisconnectAsync(time, modem, modem.SentFrames);

        await listener.DisposeAsync();

        var act = async () => await waiter.WithTimeout(Budget);
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("cached session was disposed");
    }

    [Fact]
    public async Task Evicting_the_cached_session_ends_a_dial_waiting_on_held_inputs_promptly()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        var (listener, _, waiter) = await DialWaitingOnHeldDisconnectAsync(time, modem, modem.SentFrames);
        await using var _ = listener;

        // A session for another peer evicts the cached one (MaxCachedPeers defaults to a
        // small pool; shrink it so one new peer is enough). The SessionAccepted event records
        // the new session, which proves the eviction pass has run.
        listener.UpdateSessionParameters(new Ax25SessionParameters { MaxCachedPeers = 1 });
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionAccepted += (_, _) => accepted.TrySetResult();
        modem.InjectInbound(Ax25Frame.Sabm(Local, new Callsign("N0CCC", 3)));
        await accepted.Task.WaitAsync(Budget);

        var act = async () => await waiter.WithTimeout(Budget);
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("cached session was disposed");
    }
}
