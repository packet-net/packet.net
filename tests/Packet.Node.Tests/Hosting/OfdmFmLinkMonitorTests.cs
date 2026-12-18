using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Time.Testing;
using M0LTE.OfdmFm;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Node.Core.Api;
using Packet.Node.Core.Hosting;
using Packet.Node.Tests.Support;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;
using FmTuning = M0LTE.OfdmFm.Hosting.Tuning;
using LinkPathState = Packet.ModemHost.LinkPathState;

namespace Packet.Node.Tests.Hosting;

/// <summary>
/// <see cref="OfdmFmLinkMonitor"/> against a real <see cref="Ax25Listener"/> on a fake clock: the
/// node attaches every session to the port's tuner, retunes it from the modem's link state,
/// detaches it when the link ends, writes one line per tuning change and one per T1 expiry, and
/// answers the status projection with a row per link (plan-962 A5).
/// </summary>
/// <remarks>
/// The modem's own events are faked at the tuner: <see cref="OfdmFmLinkTuning"/> raises
/// <c>LinkState</c> and <c>Transmitted</c> from the station's threads and offers no public way to
/// raise one, so this test invokes the tuner's private handlers, as pdn-soundmodem's own
/// <c>OfdmFmLinkTuningTests</c> does for the Everyone-address guard. Everything on the node side -
/// the listener, the sessions, the monitor, the timers - is real, and time is the fake clock.
/// </remarks>
[Trait("Category", "Node")]
public sealed class OfdmFmLinkMonitorTests
{
    private const string Port = "vhf";

    private static readonly Callsign Node = Callsign.Parse("M0LTE");
    private static readonly Callsign Alias = Callsign.Parse("M0LTE-15");
    private static readonly Callsign Peer = Callsign.Parse("G4ABC-2");

    private static readonly MethodInfo OnLinkStateMethod = typeof(OfdmFmLinkTuning)
        .GetMethod("OnLinkState", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo OnTransmittedMethod = typeof(OfdmFmLinkTuning)
        .GetMethod("OnTransmitted", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public async Task A_link_state_sets_K_and_T1_and_a_burst_is_not_shortened_by_the_next_state()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        Ax25Session session = await rig.CallInAsync(Node);

        session.Context.K.Should().Be(1, "a fresh link starts at the fixed set's window");
        session.Context.T1V.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.FirstContactT1);

        // The modem learns the peer: window and timer follow M0LTE.OfdmFm.Hosting.LinkTuner.Compute exactly.
        LinkStateEvent known = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        RaiseLinkState(rig.Tuning, known);
        FmTuning computed = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes);
        computed.K.Should().BeGreaterThan(1, "the state is past first contact, so the test can tell the tunings apart");
        session.Context.K.Should().Be(computed.K);
        session.Context.T1V.Should().Be(computed.T1V);

        // A burst goes: its own upper reply wait sets the timer for the turn.
        RaiseTransmitted(rig.Tuning, Burst(replyWaitUpper: 6.0));
        TimeSpan perBurst = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(6.0, 900, OfdmFmLinkTuning.FrameBytes);
        session.Context.T1V.Should().Be(perBurst);

        // The next link state would be shorter on its own; it must not cut the timer of the
        // burst that has just gone. The window does follow it.
        LinkStateEvent narrow = State(burstRoom: 1000, outRate: 1200, backRate: 30_000, replyWait: 0.5, path: LinkPathState.BeingQueried);
        M0LTE.OfdmFm.Hosting.LinkTuner.Compute(narrow, OfdmFmLinkTuning.FrameBytes).T1V.Should().BeLessThan(perBurst);
        RaiseLinkState(rig.Tuning, narrow);
        session.Context.K.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Compute(narrow, OfdmFmLinkTuning.FrameBytes).K);
        session.Context.T1V.Should().Be(perBurst, "a link-state update never shortens a just-sent burst's T1");

        // The next burst's own figure replaces it.
        RaiseTransmitted(rig.Tuning, Burst(replyWaitUpper: 0.2));
        session.Context.T1V.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Timer(0.2, 30_000, OfdmFmLinkTuning.FrameBytes));

        // The status row carries the modem's figures and what the tuner last applied.
        FmTuning applied = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(narrow, OfdmFmLinkTuning.FrameBytes);
        OfdmFmLinkStatus row = rig.Monitor.Links().Should().ContainSingle().Subject;
        row.Local.Should().Be(Node.ToString());
        row.Remote.Should().Be(Peer.ToString());
        row.RateOutBitsPerSecond.Should().Be(1200);
        row.RateBackBitsPerSecond.Should().Be(30_000);
        row.Window.Should().Be(applied.K);
        row.T1Seconds.Should().Be(perBurst.TotalSeconds, "the tuner keeps the burst's timer over the shorter state");
        row.PathState.Should().Be("being queried");
    }

    [Fact]
    public async Task A_link_state_with_a_longer_T1_after_a_shorter_burst_timer_takes_the_longer_figure()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        Ax25Session session = await rig.CallInAsync(Node);

        // A fast link and a burst with a short reply wait: the burst's figure sets the timer.
        RaiseLinkState(rig.Tuning, State(burstRoom: 4000, outRate: 1200, backRate: 30_000, replyWait: 0.5));
        RaiseTransmitted(rig.Tuning, Burst(replyWaitUpper: 0.2));
        TimeSpan perBurst = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(0.2, 30_000, OfdmFmLinkTuning.FrameBytes);
        session.Context.T1V.Should().Be(perBurst);

        // A slower state needs a longer timer than the burst's: the per-burst figure only ever
        // holds a timer up, so the longer one is taken.
        LinkStateEvent slow = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 6.0);
        M0LTE.OfdmFm.Hosting.LinkTuner.Compute(slow, OfdmFmLinkTuning.FrameBytes).T1V.Should().BeGreaterThan(perBurst);
        RaiseLinkState(rig.Tuning, slow);
        session.Context.T1V.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Compute(slow, OfdmFmLinkTuning.FrameBytes).T1V);
    }

    [Fact]
    public async Task An_inbound_link_whose_peer_is_already_known_starts_on_the_learned_T1_not_first_contact()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        LinkStateEvent known = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        RaiseLinkState(rig.Tuning, known);
        FmTuning computed = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes);
        computed.T1V.Should().NotBe(M0LTE.OfdmFm.Hosting.LinkTuner.FirstContactT1, "the test can tell the tunings apart");

        Ax25Session session = await rig.CallInAsync(Node);

        session.Context.K.Should().Be(computed.K);
        session.Context.T1V.Should().Be(computed.T1V, "the establishment's own T1V := 2 * SRT must not undo the retune");
        session.Context.Srt.Should().Be(computed.T1V / 2);
    }

    [Fact]
    public async Task A_link_state_and_a_burst_arriving_during_the_connect_transition_are_not_lost()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        LinkStateEvent first = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        LinkStateEvent latest = State(burstRoom: 2000, outRate: 1200, backRate: 900, replyWait: 3.0);
        FmTuning latestTuning = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(latest, OfdmFmLinkTuning.FrameBytes);
        latestTuning.K.Should().NotBe(M0LTE.OfdmFm.Hosting.LinkTuner.Compute(first, OfdmFmLinkTuning.FrameBytes).K, "the test can tell the two states apart");

        // Raised on the stack's thread at the connect signal, before the chain's own T1V and SRT
        // assignments: the window the report used to fall into.
        rig.DuringConnectSignal = () =>
        {
            RaiseLinkState(rig.Tuning, first);
            RaiseLinkState(rig.Tuning, latest);
        };
        Ax25Session session = await rig.CallInAsync(Node);

        session.Context.K.Should().Be(latestTuning.K, "the latest report is the one applied");
        session.Context.T1V.Should().Be(latestTuning.T1V);

        // A burst that goes in the same window keeps its own, longer timer.
        rig.DuringConnectSignal = () => RaiseTransmitted(rig.Tuning, Burst(replyWaitUpper: 6.0));
        TimeSpan perBurst = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(6.0, 900, OfdmFmLinkTuning.FrameBytes);
        perBurst.Should().BeGreaterThan(latestTuning.T1V);
        Ax25Session second = await rig.CallInAsync(Alias);
        second.Context.T1V.Should().Be(perBurst);
        second.Context.K.Should().Be(latestTuning.K);
    }

    [Fact]
    public async Task An_outbound_link_whose_peer_is_already_known_starts_on_the_learned_T1()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        LinkStateEvent known = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        RaiseLinkState(rig.Tuning, known);
        FmTuning computed = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes);

        using var stop = new CancellationTokenSource();
        Task<Ax25Session> dial = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.NodeWire.Sent > 0, "the call has gone");
        await rig.PeerWire.SendAsync(Ax25Frame.Ua(Node, Peer).ToBytes());
        Ax25Session session = await dial;
        await rig.SettledAsync(session);

        session.Context.K.Should().Be(computed.K);
        session.Context.T1V.Should().Be(computed.T1V);
    }

    [Fact]
    public async Task A_crossed_dial_whose_peer_is_already_known_starts_on_the_learned_T1()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        LinkStateEvent known = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        RaiseLinkState(rig.Tuning, known);
        FmTuning computed = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes);

        using var stop = new CancellationTokenSource();
        Task<Ax25Session> dial = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.NodeWire.Sent > 0, "the call has gone");

        // The peer dials at the same moment: its SABME crosses ours, then it answers ours.
        await rig.PeerWire.SendAsync(Ax25Frame.Sabme(Node, Peer).ToBytes());
        await rig.PeerWire.SendAsync(Ax25Frame.Ua(Node, Peer).ToBytes());
        Ax25Session session = await dial;
        await rig.SettledAsync(session);

        session.CurrentState.Should().Be("Connected");
        session.Context.K.Should().Be(computed.K);
        session.Context.T1V.Should().Be(computed.T1V);
    }

    [Fact]
    public async Task A_link_reestablished_from_TimerRecovery_by_fix_D_ends_with_the_learned_T1_and_window_applied()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        LinkStateEvent known = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        RaiseLinkState(rig.Tuning, known);
        FmTuning computed = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes);

        Ax25Session session = await rig.CallInAsync(Node);
        session.CurrentState.Should().Be("Connected");
        session.Context.K.Should().Be(computed.K);
        session.Context.T1V.Should().Be(computed.T1V);

        // Leave one of our I frames outstanding, so V(s) != V(a) when the link re-establishes and
        // the UA takes the !VsEqVa arm (which resets SRT and T1V and raises DL-CONNECT confirm).
        int sentBefore = rig.NodeWire.Sent;
        session.PostEvent(new DlDataRequest("hello"u8.ToArray()));
        await Wait.ForAsync(
            () => rig.NodeWire.Sent > sentBefore && session.Context.VS == 1,
            "the I frame is sent and V(s) is ahead of V(a)");
        session.Context.VA.Should().Be(0, "the I frame is outstanding before the peer's bad N(R)");

        // T1 expiry moves Connected to Timer Recovery with the frame still outstanding.
        var inTimerRecovery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.From == "Connected" && t.Next == "TimerRecovery")
            {
                inTimerRecovery.TrySetResult(true);
            }
        };
        clock.Advance(computed.T1V + TimeSpan.FromMilliseconds(100));
        await inTimerRecovery.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.CurrentState.Should().Be("TimerRecovery");
        session.Context.VS.Should().Be(1);
        session.Context.VA.Should().Be(0);

        // Fix D: a bare RR response with F=0 and N(R) outside the window re-establishes from
        // Timer Recovery and enters AwaitingV22Connection (the link is mod-128).
        var reestablishing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.From == "TimerRecovery" && t.Next == "AwaitingV22Connection")
            {
                reestablishing.TrySetResult(true);
            }
            else if (t.From == "AwaitingV22Connection" && t.Next == "Connected")
            {
                reconnected.TrySetResult(true);
            }
        };
        session.DataLinkSignalEmitted += (_, signal) =>
        {
            if (signal is DataLinkConnectConfirm)
            {
                confirm.TrySetResult(true);
            }
        };
        await rig.PeerWire.SendAsync(
            Ax25Frame.Rr(Node, Peer, nr: 5, isCommand: false, pollFinal: false, extended: true).ToBytes());
        await reestablishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.CurrentState.Should().Be("AwaitingV22Connection");
        session.Context.IsExtended.Should().BeTrue("the re-establish runs mod-128");
        session.Context.VS.Should().Be(1, "the outstanding I frame is still outstanding at the re-establish");
        session.Context.VA.Should().Be(0);

        // The peer accepts the new SABME. The UA arm resets SRT and T1V to the defaults and raises
        // DL-CONNECT confirm; the monitor's end-of-transition retune then restores the tuner's
        // learned T1 and window.
        await rig.PeerWire.SendAsync(Ax25Frame.Ua(Node, Peer, finalBit: true).ToBytes());
        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await confirm.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.CurrentState.Should().Be("Connected");
        session.Context.K.Should().Be(computed.K, "the learned window still applies after the fix D re-establish");
        session.Context.T1V.Should().Be(computed.T1V, "the learned T1 still applies after the fix D re-establish");
        session.Context.Srt.Should().Be(computed.T1V / 2);
    }

    [Fact]
    public async Task Two_sessions_on_one_port_tune_independently_and_a_finished_link_is_detached()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        Ax25Session first = await rig.CallInAsync(Node);
        Ax25Session second = await rig.CallInAsync(Alias);
        await Wait.ForAsync(() => rig.Monitor.Links().Count == 2, "both links are attached");

        rig.Tuning.Apply(first, State(burstRoom: 1000));
        rig.Tuning.Apply(second, State(burstRoom: 3000));
        first.Context.K.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Compute(State(burstRoom: 1000), OfdmFmLinkTuning.FrameBytes).K);
        second.Context.K.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Compute(State(burstRoom: 3000), OfdmFmLinkTuning.FrameBytes).K);
        first.Context.K.Should().NotBe(second.Context.K);
        rig.Tuning.TuningFor(Node.ToString(), Peer.ToString()).Should().NotBeNull();
        rig.Tuning.TuningFor(Alias.ToString(), Peer.ToString()).Should().NotBeNull();

        // One line per link per change, and none for a state that changes nothing.
        int linesBefore = rig.Lines.Count;
        LinkStateEvent shared = State(burstRoom: 2000);
        RaiseLinkState(rig.Tuning, shared);
        int afterChange = rig.Lines.Count;
        afterChange.Should().Be(linesBefore + 2, "a link-state event retunes both local sessions to that peer");
        rig.Lines.Skip(linesBefore).Should().OnlyContain(line => line.Contains("window", StringComparison.Ordinal));
        RaiseLinkState(rig.Tuning, shared);
        rig.Lines.Count.Should().Be(afterChange, "an unchanged tuning writes no line");

        string line = rig.Lines[linesBefore];
        line.Should().StartWith($"ofdm-fm {Port}: ");
        line.Should().Contain(" to ").And.Contain(", T1 ").And.EndWith(" s");

        // The peer disconnects one link: that session is detached, the other stays tuned.
        await rig.PeerWire.SendAsync(Ax25Frame.Disc(Node, Peer).ToBytes());
        await Wait.ForAsync(
            () => rig.Tuning.TuningFor(Node.ToString(), Peer.ToString()) is null,
            "the finished link is detached");
        rig.Tuning.TuningFor(Alias.ToString(), Peer.ToString()).Should().NotBeNull("the other link is untouched");
        rig.Monitor.Links().Should().ContainSingle().Which.Local.Should().Be(Alias.ToString());
    }

    [Fact]
    public async Task A_T1_expiry_is_logged_with_the_retry_count_and_the_path_state()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        Ax25Session session = await rig.CallInAsync(Node);

        LinkStateEvent known = State(burstRoom: 2000, replyWait: 0.5);
        RaiseLinkState(rig.Tuning, known);
        session.Context.T1V.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes).T1V);

        // An I-frame goes and nothing answers: T1 runs out on the fake clock.
        int sentBefore = rig.NodeWire.Sent;
        session.PostEvent(new DlDataRequest("hello"u8.ToArray()));
        await Wait.ForAsync(() => rig.NodeWire.Sent > sentBefore, "the frame is sent");
        clock.Advance(M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes).T1V + TimeSpan.FromSeconds(1));

        await Wait.ForAsync(
            () => rig.Lines.Any(line => line.Contains("T1 expiry", StringComparison.Ordinal)),
            "the expiry is logged");
        string line = rig.Lines.First(l => l.Contains("T1 expiry", StringComparison.Ordinal));
        line.Should().StartWith($"ofdm-fm {Port}: {Node} to {Peer}: T1 expiry, retry ");
        line.Should().Contain(" of 10, path up");
    }

    [Fact]
    public async Task A_link_that_runs_out_of_retries_is_detached()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        Ax25Session session = await rig.CallInAsync(Node);

        // An I-frame goes and nothing answers: T1 runs out N2 times and the session gives up.
        int sentBefore = rig.NodeWire.Sent;
        session.PostEvent(new DlDataRequest("hello"u8.ToArray()));
        await Wait.ForAsync(() => rig.NodeWire.Sent > sentBefore, "the frame is sent");

        await ExhaustAsync(rig, clock, session, "the timed-out link is detached");

        rig.Monitor.Links().Should().BeEmpty("a link that exhausted its retries is detached");
        rig.Tuning.TuningFor(Node.ToString(), Peer.ToString()).Should().BeNull("the tuner forgot it too");
    }

    [Fact]
    public async Task A_dial_refused_with_a_DM_is_detached()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<Ax25Session> dial = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.Monitor.Links().Count == 1, "the dialling link is attached");
        await Wait.ForAsync(() => rig.NodeWire.Sent > 0, "the call has gone");

        // The first DM to the SABME makes the dial retry v2.0 (Ax25Spec48); the DM to that SABM
        // is the refusal that ends the dial.
        await rig.PeerWire.SendAsync(Ax25Frame.Dm(Node, Peer, finalBit: true).ToBytes());
        await Wait.ForAsync(() => rig.NodeWire.Sent >= 2, "the dial retries v2.0 after the first DM");
        await rig.PeerWire.SendAsync(Ax25Frame.Dm(Node, Peer, finalBit: true).ToBytes());

        await Wait.ForAsync(() => rig.Monitor.Links().Count == 0, "the refused link is detached");
        rig.Tuning.TuningFor(Node.ToString(), Peer.ToString()).Should().BeNull("the tuner forgot it too");
        var refusedDial = async () => await dial;
        Ax25ConnectFailedException refused = (await refusedDial.Should().ThrowAsync<Ax25ConnectFailedException>()).Which;
        refused.Failure.Should().Be(Ax25ConnectFailure.Refused);
    }

    [Fact]
    public async Task A_dial_that_gets_no_answer_is_detached_when_it_gives_up()
    {
        // A one-second T1 and a single retry: the session's own N2 give-up lands inside the
        // listener's (N2 + 1) x T1 dial budget, so the failure is NoAnswer rather than a budget
        // timeout.
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock, n2: 1, t1: TimeSpan.FromSeconds(1));
        await rig.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<Ax25Session> dial = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.Monitor.Links().Count == 1, "the dialling link is attached");
        Ax25Session dialling = rig.SessionFor(Node)!;

        await ExhaustAsync(rig, clock, dialling, "the failed dial is detached");

        rig.Monitor.Links().Should().BeEmpty("a dial that got no answer is detached");
        var failedDial = async () => await dial;
        Ax25ConnectFailedException failed = (await failedDial.Should().ThrowAsync<Ax25ConnectFailedException>()).Which;
        failed.Failure.Should().Be(Ax25ConnectFailure.NoAnswer);
    }

    [Fact]
    public async Task A_second_dial_on_a_cached_session_sends_its_SABME_with_the_derived_T1_not_the_fixed_one()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock, restartT1OnTxComplete: true);
        await rig.StartAsync();

        // First dial: nothing is known about the peer. It connects, then the peer ends the link,
        // which detaches the session; the listener keeps it cached.
        using var stop = new CancellationTokenSource();
        Task<Ax25Session> first = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.NodeWire.Sent >= 1, "the first SABME has gone");
        await rig.PeerWire.SendAsync(Ax25Frame.Ua(Node, Peer, finalBit: true).ToBytes());
        Ax25Session session = await first;
        var ended = new TaskCompletionSource();
        session.TransitionFired += (_, _) =>
        {
            if (session.CurrentState == "Disconnected")
            {
                ended.TrySetResult();
            }
        };
        await rig.PeerWire.SendAsync(Ax25Frame.Disc(Node, Peer, pollBit: true).ToBytes());
        await ended.Task.WaitAsync(Wait.DefaultBudget);
        rig.Tuning.TuningFor(Node.ToString(), Peer.ToString()).Should().BeNull("the tuner forgot the link");

        // The modem now has figures for the peer.
        LinkStateEvent known = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        RaiseLinkState(rig.Tuning, known);
        TimeSpan derived = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes).T1V;
        derived.Should().BeLessThan(M0LTE.OfdmFm.Hosting.LinkTuner.FirstContactT1, "the test can tell the timers apart");

        // Second dial on the cached session. The SABME's frame is still on the air (its TX
        // completion is held) while the transition finishes, as it is on the modem.
        int expiries = Expiries(rig);
        int sent = rig.NodeWire.Sent;
        rig.NodeWire.HoldCompletions();
        Task<Ax25Session> second = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.NodeWire.Sent > sent, "the second SABME has gone");
        await Wait.ForAsync(
            () => session.Context.T1V == derived,
            "the dial's transition has finished and the link is tuned");
        rig.NodeWire.ReleaseCompletions();

        // The retry comes after the derived T1, measured from the frame's TX completion.
        clock.Advance(derived - TimeSpan.FromMilliseconds(1));
        Expiries(rig).Should().Be(expiries, "T1 has not run out yet");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Wait.ForAsync(() => Expiries(rig) > expiries, "T1 runs out after the derived time, not the fixed 30 s");
        await Wait.ForAsync(() => rig.NodeWire.Sent > sent + 1, "the SABME is retried");

        stop.Cancel();
        await Task.WhenAny(second);
    }

    [Fact]
    public async Task A_DM_with_F_clear_mid_retry_keeps_the_backed_off_T1()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock);
        await rig.StartAsync();
        LinkStateEvent known = State(burstRoom: 4000, outRate: 1200, backRate: 900, replyWait: 2.0);
        RaiseLinkState(rig.Tuning, known);
        TimeSpan derived = M0LTE.OfdmFm.Hosting.LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes).T1V;

        using var stop = new CancellationTokenSource();
        Task<Ax25Session> dial = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.NodeWire.Sent >= 1, "the SABME has gone");
        Ax25Session session = rig.SessionFor(Node)!;
        await Wait.ForAsync(() => session.Context.T1V == derived, "the dial is tuned");

        // The peer's DM with F set sends the dial back to the SABM; that is a state change and is tuned.
        int transitions = rig.TransitionsOf(session);
        await rig.PeerWire.SendAsync(Ax25Frame.Dm(Node, Peer, finalBit: true).ToBytes());
        await Wait.ForAsync(() => rig.NodeWire.Sent >= 2 && rig.TransitionsOf(session) > transitions, "the dial falls back to SABM");
        session.CurrentState.Should().Be("AwaitingConnection");
        session.Context.T1V.Should().Be(derived);

        // A retry has backed T1 off. A DM with F clear stays in the state and must leave it alone.
        TimeSpan backedOff = derived + TimeSpan.FromSeconds(1);
        session.Context.T1V = backedOff;
        transitions = rig.TransitionsOf(session);
        await rig.PeerWire.SendAsync(Ax25Frame.Dm(Node, Peer, finalBit: false).ToBytes());
        await Wait.ForAsync(() => rig.TransitionsOf(session) > transitions, "the DM has been handled");
        session.Context.T1V.Should().Be(backedOff, "a same-state DM does not retune over the retry's back-off");

        stop.Cancel();
        await Task.WhenAny(dial);
    }

    [Fact]
    public async Task A_first_dial_to_a_peer_with_no_figures_keeps_the_first_contact_T1()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock, restartT1OnTxComplete: true);
        await rig.StartAsync();
        TimeSpan firstContact = M0LTE.OfdmFm.Hosting.LinkTuner.FirstContactT1;

        using var stop = new CancellationTokenSource();
        rig.NodeWire.HoldCompletions();
        Task<Ax25Session> dial = rig.DialAsync(Peer, stop.Token);
        await Wait.ForAsync(() => rig.NodeWire.Sent >= 1, "the SABME has gone");
        await Wait.ForAsync(() => rig.SessionFor(Node) is { } built && rig.TransitionsOf(built) >= 1, "the dial's transition has finished");
        rig.NodeWire.ReleaseCompletions();

        // The first-contact timer runs its full length, to the millisecond.
        clock.Advance(firstContact - TimeSpan.FromMilliseconds(1));
        rig.NodeWire.Sent.Should().Be(1, "T1 has not run out yet");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Wait.ForAsync(() => rig.NodeWire.Sent > 1, "the SABM(E) is retried when the first-contact time has passed");

        stop.Cancel();
        await Task.WhenAny(dial);
    }

    /// <summary>
    /// Advance the fake clock one timer at a time until the link leaves the monitor, waiting for
    /// each T1 expiry to be handled before the next advance so the retry's own timer is armed.
    /// </summary>
    private static async Task ExhaustAsync(Rig rig, FakeTimeProvider clock, Ax25Session session, string because)
    {
        for (int i = 0; i < 15 && rig.Monitor.Links().Count > 0; i++)
        {
            int expiries = Expiries(rig);
            // Exactly the timer the session last armed (Select_T1_Value rewrites it each retry),
            // plus a whisker: one expiry per advance, so the retry is armed before the next one.
            clock.Advance(session.Context.T1V + TimeSpan.FromMilliseconds(100));
            await Wait.ForAsync(
                () => rig.Monitor.Links().Count == 0 || Expiries(rig) > expiries,
                because);
        }
    }

    private static int Expiries(Rig rig) =>
        rig.Lines.Count(line => line.Contains("T1 expiry", StringComparison.Ordinal));

    private static LinkStateEvent State(
        int burstRoom,
        double outRate = 1200,
        double backRate = 900,
        double replyWait = 2.0,
        LinkPathState path = LinkPathState.Up) =>
        new(LinkAddress.FromAscii(Peer.ToString()), true, 3, outRate, backRate, 200,
            LinkKnowledge.Report, 1.0, false, burstRoom, replyWait, replyWait, path);

    private static TransmittedEvent Burst(double replyWaitUpper) =>
        new(new HostTag(1), LinkAddress.FromAscii(Peer.ToString()), 1, 3, 1200, 1.7, 30, 1.6, replyWaitUpper);

    private static void RaiseLinkState(OfdmFmLinkTuning tuning, LinkStateEvent state) =>
        OnLinkStateMethod.Invoke(tuning, [state]);

    private static void RaiseTransmitted(OfdmFmLinkTuning tuning, TransmittedEvent burst) =>
        OnTransmittedMethod.Invoke(tuning, [burst]);

    /// <summary>One station's tuner, its monitor and a listener on a two-endpoint bus, all on the
    /// test's fake clock.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly CapturingLoggerFactory _log = new();
        private readonly SharedRadioBus _bus = new();
        private readonly ConcurrentDictionary<string, Ax25Session> _built = new();
        private readonly ConcurrentDictionary<Ax25Session, bool> _settled = new();
        private readonly ConcurrentDictionary<Ax25Session, int> _transitions = new();
        private readonly Ax25Listener _listener;
        private Task? _started;
        private volatile Action? _duringConnectSignal;

        public Rig(FakeTimeProvider clock, int n2 = 10, TimeSpan? t1 = null, bool restartT1OnTxComplete = false)
        {
            Clock = clock;
            Channel = new SoundModemChannel(48_000, clock);
            Host = new OfdmFmStationHost(Channel, new Random(17), new OfdmFmStationHostOptions
            {
                RunJobsInline = true,
                TimeProvider = clock,
            });
            Tuning = new OfdmFmLinkTuning(Host);
            Monitor = new OfdmFmLinkMonitor(Port, Tuning, _log.CreateLogger($"ofdm-fm.{Port}"));
            NodeWire = new RecordingTransport(_bus.Attach());
            PeerWire = _bus.Attach();
            _listener = new Ax25Listener(NodeWire, new Ax25ListenerOptions
            {
                MyCall = Node,
                T1V = t1 ?? M0LTE.OfdmFm.Hosting.LinkTuner.FirstContactT1,
                T2 = TimeSpan.FromSeconds(1),
                T3 = TimeSpan.FromSeconds(120),
                N2 = n2,
                K = 1,
                PreferExtendedConnect = true,
                RestartT1OnTxComplete = restartT1OnTxComplete,
                PreConnectXidNegotiatesSrej = false,
                ConfigureSession = session =>
                {
                    _built[session.Context.Local.ToString()] = session;
                    Monitor.ConfigureSession(session);
                    // Subscribed after the monitor so that, handlers running in subscription order,
                    // the monitor has retuned before a test sees the link as settled.
                    // CurrentState moves to Connected before the transition's actions, and the
                    // DL-CONNECT-indication is one of those actions. The rest of the chain
                    // (SRT := Initial Default; T1V := 2 * SRT) then runs after it, so a caller
                    // that waited only for the signal can still have its T1 overwritten by the
                    // establishment. TransitionFired is raised once the whole chain is done.
                    session.TransitionFired += (_, _) =>
                    {
                        _transitions.AddOrUpdate(session, 1, (_, n) => n + 1);
                        if (string.Equals(session.CurrentState, "Connected", StringComparison.Ordinal))
                        {
                            _settled[session] = true;
                        }
                    };
                    session.DataLinkSignalEmitted += (_, signal) =>
                    {
                        if (signal is DataLinkConnectIndication or DataLinkConnectConfirm)
                        {
                            _duringConnectSignal?.Invoke();
                        }
                    };
                },
            }, clock);
        }

        public FakeTimeProvider Clock { get; }

        /// <summary>Runs on the stack's thread when a session raises its connect signal, after the
        /// monitor's own handler and before the rest of the transition's actions.</summary>
        public Action? DuringConnectSignal
        {
            set => _duringConnectSignal = value;
        }

        /// <summary>Waits until the session's connect transition has run its whole action chain.</summary>
        public Task SettledAsync(Ax25Session session) => Wait.ForAsync(
            () => _settled.ContainsKey(session),
            "the connect transition's actions have finished");

        /// <summary>How many transitions the session has finished, counted after the monitor's own handler.</summary>
        public int TransitionsOf(Ax25Session session) => _transitions.TryGetValue(session, out int n) ? n : 0;

        public SoundModemChannel Channel { get; }

        public OfdmFmStationHost Host { get; }

        public OfdmFmLinkTuning Tuning { get; }

        public OfdmFmLinkMonitor Monitor { get; }

        public RecordingTransport NodeWire { get; }

        public IAx25Transport PeerWire { get; }

        public IReadOnlyList<string> Lines => _log.Lines;

        public Task StartAsync() => _started ??= StartCoreAsync();

        /// <summary>Dial <paramref name="remote"/> as the node's own call, through the listener's
        /// ConfigureSession hook, so the dialling link is attached before it ends.</summary>
        public Task<Ax25Session> DialAsync(Callsign remote, CancellationToken ct)
            => _listener.ConnectAsync(remote, ct);

        /// <summary>The session built for a local call, once the listener has built it.</summary>
        public Ax25Session? SessionFor(Callsign local)
            => _built.TryGetValue(local.ToString(), out Ax25Session? session) ? session : null;

        /// <summary>An inbound SABME to <paramref name="local"/> confirms at once and brings the
        /// session up, through the listener's ConfigureSession hook.</summary>
        public async Task<Ax25Session> CallInAsync(Callsign local)
        {
            await StartAsync();
            await PeerWire.SendAsync(Ax25Frame.Sabme(local, Peer).ToBytes());
            Ax25Session? session = null;
            await Wait.ForAsync(
                () => _built.TryGetValue(local.ToString(), out session),
                "the inbound link is built");
            await Wait.ForAsync(
                () => session!.CurrentState == "Connected",
                "the link is connected");
            await Wait.ForAsync(
                () => _settled.ContainsKey(session!),
                "the connect transition's actions have finished, so its T1 seed cannot land after the test's");
            await Wait.ForAsync(
                () => Monitor.Links().Any(row => row.Local == local.ToString()),
                "the link is attached to the tuner");
            return session!;
        }

        public async ValueTask DisposeAsync()
        {
            await _listener.DisposeAsync();
            Monitor.Dispose();
            Tuning.Dispose();
            Host.Dispose();
            await NodeWire.DisposeAsync();
            await PeerWire.DisposeAsync();
        }

        private async Task StartCoreAsync()
        {
            _listener.AddLocalAlias(Alias);
            await _listener.StartAsync();
        }
    }

    private sealed class RecordingTransport(IAx25Transport inner) : IAx25Transport, ITxCompletionTransport
    {
        private int sent;
        private TaskCompletionSource<TxCompletion>? gate;

        public int Sent => Volatile.Read(ref sent);

        /// <summary>From now on a confirmed send does not complete until <see cref="ReleaseCompletions"/>.</summary>
        public void HoldCompletions() => Volatile.Write(ref gate, new TaskCompletionSource<TxCompletion>());

        /// <summary>Completes every held send on the calling thread, so the listener's T1 re-arm has run when this returns.</summary>
        public void ReleaseCompletions() => Interlocked.Exchange(ref gate, null)?.TrySetResult(new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref sent);
            return inner.SendAsync(ax25, cancellationToken);
        }

        // Not async: the held send hands back the gate's own task, so releasing it runs the
        // listener's continuation (the T1 re-arm) on the releasing thread, before the release returns.
        public Task<TxCompletion> SendAwaitingCompletionAsync(
            ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Task sending = SendAsync(ax25, cancellationToken);
            TaskCompletionSource<TxCompletion>? held = Volatile.Read(ref gate);
            return held is not null
                ? held.Task
                : sending.ContinueWith(
                    _ => new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
                    cancellationToken,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default)
            => inner.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
