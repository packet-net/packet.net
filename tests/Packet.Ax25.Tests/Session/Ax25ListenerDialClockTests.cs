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
        // N2 = 1 and T1V = 200 ms: the dial's own backstop is (N2+1) x T1V from the request,
        // and the SDL's Awaiting Connection gives up after one retry of the same length.
        // Either ends the dial, and both are on the listener's clock, so the test advances
        // that clock rather than waiting for anything.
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

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABM

        dial.IsCompleted.Should().BeFalse("nothing has answered and the listener's clock has not moved");

        time.Advance(TimeSpan.FromSeconds(30));

        var act = async () => await dial.WithTimeout(TimeSpan.FromSeconds(5));
        var ex = (await act.Should().ThrowAsync<Exception>()).Which;
        (ex is TimeoutException || ex is Ax25ConnectFailedException { Failure: Ax25ConnectFailure.NoAnswer })
            .Should().BeTrue("an unanswered dial ends on the listener's clock, as its own backstop or as the SDL's retry exhaustion");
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
        // air, and with no answer there either it ends too. Nothing waits on the wall.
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

        session.PostEvent(new DlDisconnectRequest());
        await WaitFor(() => session.CurrentState == "AwaitingRelease", TimeSpan.FromSeconds(5), "the previous link is releasing");
        var sentForRelease = modem.OutboundFrameCount;

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        dial.IsCompleted.Should().BeFalse("the previous link has not finished releasing");
        modem.OutboundFrameCount.Should().Be(sentForRelease, "a dial waiting for the release sends nothing of its own");

        time.Advance(TimeSpan.FromSeconds(30));

        var act = async () => await dial.WithTimeout(TimeSpan.FromSeconds(5));
        var ex = (await act.Should().ThrowAsync<Exception>()).Which;
        (ex is TimeoutException || ex is Ax25ConnectFailedException { Failure: Ax25ConnectFailure.NoAnswer })
            .Should().BeTrue("once the release ends the dial runs to its own end, all of it on the listener's clock");
    }

    [Fact]
    public void The_listener_source_has_no_Task_Delay_that_ignores_the_listener_clock()
    {
        var file = Path.Combine(RepoRoot(), "src", "Packet.Ax25", "Session", "Ax25Listener.cs");
        File.Exists(file).Should().BeTrue($"the listener's source must be found at {file}");

        var text = File.ReadAllText(file);
        var offenders = new List<string>();
        var at = 0;
        while ((at = text.IndexOf("Task.Delay(", at, StringComparison.Ordinal)) >= 0)
        {
            var call = DelayCallAt(text, at);
            if (!call.Contains("timeProvider", StringComparison.Ordinal))
            {
                offenders.Add(call.Replace('\n', ' '));
            }
            at += "Task.Delay(".Length;
        }

        offenders.Should().BeEmpty(
            "every Task.Delay in the listener must run on the listener's TimeProvider so a consumer's " +
            "FakeTimeProvider can drive it; a real-time wait cannot be driven by the consumer's clock. " +
            "Offenders: " + string.Join("; ", offenders));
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

    /// <summary>The whole <c>Task.Delay(...)</c> call starting at <paramref name="start"/>.</summary>
    private static string DelayCallAt(string text, int start)
    {
        int depth = 0;
        for (int i = start + "Task.Delay".Length; i < text.Length; i++)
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
