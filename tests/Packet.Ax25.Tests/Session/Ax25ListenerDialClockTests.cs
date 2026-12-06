using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using static Packet.Ax25.Tests.Session.ListenerTestSupport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// The dial's waits are the listener's, not the wall clock's (packet-net/packet.net#963 item 3).
/// <see cref="Ax25Listener.ConnectAsync(Packet.Core.Callsign, Packet.Core.Callsign, bool, bool, System.Threading.CancellationToken)"/>
/// and the wait for a previous link to finish releasing used to poll their state with a real
/// 25 ms <c>Task.Delay</c>: a consumer driving a <see cref="FakeTimeProvider"/> still spent
/// wall-clock time in the dial, and no node test on a fake clock could dial through the
/// listener. Both now complete from the signal the session already offers - the dial's queued
/// DL-CONNECT-confirm / teardown, and the release's own transition - and the only time budget
/// left (the connect backstop and the release backstop) is taken on the listener's provider.
/// </summary>
public sealed class Ax25ListenerDialClockTests
{
    private static readonly Callsign LocalCall = new("N0AAA", 3);
    private static readonly Callsign PeerCall = new("N0BBB", 3);

    [Fact]
    public async Task A_connect_confirms_with_the_listener_clock_never_moving()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var before = time.GetUtcNow();
        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABM
        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));

        var session = await dial.WithTimeout(TimeSpan.FromSeconds(5));

        session.CurrentState.Should().Be("Connected");
        time.GetUtcNow().Should().Be(before,
            "the confirm is handed to the waiting dial as it is raised, so nothing in a completed dial needs the clock to move");
    }

    [Fact]
    public async Task A_connect_with_no_answer_ends_when_the_listener_clock_reaches_its_budget()
    {
        // N2 = 1 and T1V = 200 ms. Awaiting Connection sends the SABM with RC = 1 and gives up
        // on the T1 expiry that finds RC == N2, so its own retry budget - N2 x T1V from the
        // request - ends the dial on the listener's clock, one T1V before the listener's
        // (N2+1) x T1V backstop. The test steps the clock to the retry budget: nothing on that
        // clock is due before it, so the dial must still be waiting at the step below, and once
        // the clock reaches the budget the test waits on the dial itself rather than looking at
        // IsCompleted. That makes the verdict independent of when the dial's continuation is
        // scheduled: a check taken after an expiry may race the expiry's own continuation, and
        // on a busy runner it found the dial already ended at the first T1 expiry.
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var started = time.GetUtcNow();
        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABM

        dial.IsCompleted.Should().BeFalse("nothing has answered and the listener's clock has not moved");

        var retryBudget = TimeSpan.FromMilliseconds(1 * 200);   // N2 x T1V

        // One step short of the first expiry the listener's clock will run. Nothing is due
        // before then, so the dial is still waiting whatever order its continuations run in;
        // a check any later would race the expiry itself, which may run between the Advance
        // and the look.
        time.Advance(Step);
        dial.IsCompleted.Should().BeFalse("the listener's clock has not reached its N2 x T1V retry budget");

        // Reach the budget and wait on the dial: its completion is the signal that the session
        // has run the expiry on the listener's clock, so there is nothing to poll.
        time.Advance(Step);
        await AssertNoAnswerAsync(dial, PeerCall);

        time.GetUtcNow().Should().Be(started + retryBudget,
            "the dial ended at the listener's retry budget on its clock, one T1V before the listener's own backstop");
    }

    [Fact]
    public async Task A_connect_waiting_for_an_answer_ends_at_once_when_the_caller_cancels()
    {
        // The wait takes the caller's token as well as the budget, so a cancel that arrives
        // while the dial is parked ends it there and then rather than at the budget.
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            N2 = 10,
            T1V = TimeSpan.FromSeconds(5),   // otherwise the dial would wait a minute
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        using var cancel = new CancellationTokenSource();
        var before = time.GetUtcNow();
        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false, cancel.Token);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABM
        cancel.Cancel();

        var act = async () => await dial.WithTimeout(TimeSpan.FromSeconds(5));
        await act.Should().ThrowAsync<OperationCanceledException>();
        time.GetUtcNow().Should().Be(before, "the cancel ends the wait where it stands; the listener's clock has not moved");
    }

    [Fact]
    public async Task A_dial_completes_from_the_release_signal_with_the_listener_clock_never_moving()
    {
        // A cached session serves every link to a peer, so a dial can arrive while the
        // previous link is still releasing (packet.net#844). The dial waits on the release's
        // own transitions; here the peer answers the DISC with its UA and the whole dial runs
        // without the fake clock moving at all.
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        var session = await BringUpInboundLinkAsync(listener, modem);
        var before = time.GetUtcNow();

        session.PostEvent(new DlDisconnectRequest());
        await WaitFor(() => session.CurrentState == "AwaitingRelease", TimeSpan.FromSeconds(5), "the previous link is releasing");
        var sentForRelease = modem.OutboundFrameCount;
        sentForRelease.Should().BeGreaterThan(0, "the DISC is on the air");

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        modem.OutboundFrameCount.Should().Be(sentForRelease, "a dial waiting for the release sends nothing of its own");

        // The peer answers the DISC: the release is over and the dial goes on the air.
        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));
        await WaitFor(() => session.CurrentState == "AwaitingConnection", TimeSpan.FromSeconds(5), "the dial has gone on the air");
        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));

        var connected = await dial.WithTimeout(TimeSpan.FromSeconds(5));

        connected.Should().BeSameAs(session, "the listener keeps one session per (local, remote)");
        connected.CurrentState.Should().Be("Connected");
        time.GetUtcNow().Should().Be(before,
            "the release wait ends on the transition the session raises, not on a poll of the wall clock");
    }

    [Fact]
    public async Task A_dial_waiting_for_a_release_ends_on_the_listener_clock()
    {
        // The peer never answers the DISC, so the release ends the way the SDL bounds it: T1
        // runs out N2 times and the link is declared gone. Only then does the dial go on the
        // air, and with no answer there either it ends too. The clock is stepped, so the test
        // shows the wait ends on the listener's budget rather than at its own guard.
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
        }, time);
        var session = await BringUpInboundLinkAsync(listener, modem);

        // The dial starts its own connect only after it has observed that the release is over,
        // and arms its connect budget there. Take the seam's signal - the dial reaches it only
        // after arming that budget - so the step below cannot be spent before the budget is on
        // the listener's clock. Without it the test could finish every step before the dial's
        // continuation ran, and the budget would then expire after the clock had stopped.
        var connectArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.OnDialBetweenDrainAndWait = () => connectArmed.TrySetResult();

        session.PostEvent(new DlDisconnectRequest());
        await WaitFor(() => session.CurrentState == "AwaitingRelease", TimeSpan.FromSeconds(5), "the previous link is releasing");
        var sentForRelease = modem.OutboundFrameCount;

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        dial.IsCompleted.Should().BeFalse("the previous link has not finished releasing");
        modem.OutboundFrameCount.Should().Be(sentForRelease, "a dial waiting for the release sends nothing of its own");

        // The release backstop is (N2+1) x (2 x T1V + 125 x N2) from the dial's start, and the
        // dial that follows it has its own (N2+1) x T1V. Step through both on the listener's
        // clock: the release must be over by its budget, and the dial must end by the pair.
        var releaseBudget = TimeSpan.FromMilliseconds((1 + 1) * ((2 * 200) + (125 * 1)));
        var connectBudget = TimeSpan.FromMilliseconds((1 + 1) * 200);

        await StepUntilAsync(time, dial, releaseBudget);

        // The dial reaches the seam only after it has seen the release end and armed its own
        // budget, so this is the signal that the release ended within its budget on the
        // listener's clock, rather than at the test's guard.
        await connectArmed.Task.WithTimeout(TimeSpan.FromSeconds(5));
        session.SettledState.Should().NotBe("AwaitingRelease",
            "the release ends within the listener's budget on its clock, not at the test's guard");

        // The dial is parked on its own budget: spend that budget on the clock and wait on the
        // dial itself rather than on a poll of IsCompleted.
        time.Advance(connectBudget);
        await AssertNoAnswerAsync(dial, PeerCall);
    }

    [Fact]
    public async Task A_confirm_offered_between_the_dial_s_drain_and_its_wait_is_not_lost()
    {
        // The dial registers its wake-up before it drains, so a signal that lands after the
        // drain has found nothing still completes the wait. The seam places the UA exactly in
        // that window and waits there until the listener has offered the confirm: a dial that
        // registered its wait after the drain would then park with the confirm already queued
        // and never woken, and the listener's clock is never advanced, so it would fail at the
        // guard.
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            N2 = 10,
            T1V = TimeSpan.FromSeconds(5),
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int taken = 0;
        listener.OnDialBetweenDrainAndWait = () =>
        {
            if (Interlocked.Exchange(ref taken, 1) != 0)
            {
                return;
            }

            var dialling = listener.ActiveSessions.Should().ContainSingle().Subject;
            dialling.DataLinkSignalEmitted += (_, sig) =>
            {
                if (sig is DataLinkConnectConfirm)
                {
                    offered.TrySetResult();
                }
            };
            modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));
            offered.Task.Wait(TimeSpan.FromSeconds(5))
                .Should().BeTrue("the confirm reaches the dial while it is between drain and wait");
        };

        var before = time.GetUtcNow();
        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);

        var session = await dial.WithTimeout(TimeSpan.FromSeconds(5));

        session.CurrentState.Should().Be("Connected", "a confirm offered after the drain still completes the dial");
        time.GetUtcNow().Should().Be(before, "the dial needed no clock movement, so nothing about it waits on a timer");
    }

    [Fact]
    public void The_listener_source_has_no_wall_clock_wait()
    {
        var file = Path.Combine(RepoRoot(), "src", "Packet.Ax25", "Session", "Ax25Listener.cs");
        File.Exists(file).Should().BeTrue($"the listener's source must be found at {file}");

        var text = File.ReadAllText(file);
        var offenders = new List<string>();

        // Task.Delay must take the listener's provider: Task.Delay(ms, token) is real time.
        var at = 0;
        while ((at = text.IndexOf("Task.Delay(", at, StringComparison.Ordinal)) >= 0)
        {
            var call = CallAt(text, at, "Task.Delay");
            if (!call.Contains("timeProvider", StringComparison.Ordinal))
            {
                offenders.Add(Where(text, at) + ": " + Flatten(call));
            }
            at += "Task.Delay(".Length;
        }

        // And nothing else that waits on real time, however it is written.
        foreach (var token in new[] { "Thread.Sleep", "SpinWait", "SpinUntil", "Thread.Yield", "PeriodicTimer", "new Timer" })
        {
            var index = 0;
            while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
            {
                offenders.Add(Where(text, index) + ": " + Flatten(CallAt(text, index, token)));
                index += token.Length;
            }
        }

        offenders.Should().BeEmpty(
            "every wait in the listener must run on the listener's TimeProvider so a consumer's " +
            "FakeTimeProvider can drive it; a wall-clock wait cannot be driven by the consumer's clock. " +
            "Offenders: " + string.Join("; ", offenders));
    }

    /// <summary>Advance a fake clock in fixed steps until a task ends, or for at most <paramref name="limit"/>.</summary>
    private static async Task StepUntilAsync(FakeTimeProvider time, Task task, TimeSpan limit)
    {
        var stepped = TimeSpan.Zero;
        while (!task.IsCompleted && stepped < limit)
        {
            time.Advance(Step);
            stepped += Step;
            await Task.Yield();   // let the task's continuation run before the next step
        }
    }

    /// <summary>
    /// The two ways an unanswered dial ends on the listener's clock: its own timeout, or the
    /// SDL's retry exhaustion. Anything else, including the test guard's own TimeoutException,
    /// fails.
    /// </summary>
    private static async Task AssertNoAnswerAsync(Task<Ax25Session> dial, Callsign remote)
    {
        var act = async () => await dial.WithTimeout(TimeSpan.FromSeconds(5));
        var ex = (await act.Should().ThrowAsync<Exception>()).Which;
        if (ex is TimeoutException)
        {
            ex.Message.Should().StartWith(
                $"outbound connect to {remote}",
                "the listener's own timeout on its clock, not the test guard's");
            return;
        }

        ex.Should().BeOfType<Ax25ConnectFailedException>("an unanswered dial ends as the listener's timeout or the SDL's retry exhaustion");
        ((Ax25ConnectFailedException)ex).Failure.Should().Be(Ax25ConnectFailure.NoAnswer);
    }

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    private static string Where(string text, int index) => $"Ax25Listener.cs:{text.AsSpan(0, index).Count('\n') + 1}";

    private static string Flatten(string call) => string.Join(' ', call.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The whole <paramref name="name"/>(...) call starting at <paramref name="start"/>.</summary>
    private static string CallAt(string text, int start, string name)
    {
        int depth = 0;
        for (int i = start + name.Length; i < text.Length; i++)
        {
            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return text[start..(i + 1)];
                }
            }
        }
        return text[start..];
    }

    /// <summary>
    /// Bring a link up by injecting an inbound SABM, as the node's inbound path does, and hand
    /// back the listener's cached session for that peer.
    /// </summary>
    private static async Task<Ax25Session> BringUpInboundLinkAsync(Ax25Listener listener, LoopbackModem modem)
    {
        var accepted = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionAccepted += (_, e) => accepted.TrySetResult(e.Session);
        await listener.StartAsync();

        modem.InjectInbound(Ax25Frame.Sabm(LocalCall, PeerCall));
        var session = await accepted.Task.WithTimeout(TimeSpan.FromSeconds(5));
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // UA
        await WaitFor(() => session.CurrentState == "Connected", TimeSpan.FromSeconds(5), "the link is up");
        return session;
    }

    /// <summary>Walk up from the test assembly to the repository root (the dir holding src/Packet.Ax25).</summary>
    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "src", "Packet.Ax25")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("could not find the repository root above " + AppContext.BaseDirectory);
    }
}
