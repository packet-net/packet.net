using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// Story 2.4 (phase B3): with a transport that has the <see cref="Packet.Ax25.Transport.ILinkAdvisor"/>
/// facet, T1, T3 and TM201 are held while it reports busy, and T1 is also held until the frame that
/// armed it has left or been refused. T2 is never held. Every test runs on a fake clock; the sends
/// record synchronously and a timer expiry runs inside <c>Advance</c>, so a count read straight
/// after an advance is exact.
/// </summary>
public class Ax25ListenerTimerHoldTests
{
    private static readonly Callsign LocalCall = new("M9YYY", 0);
    private static readonly Callsign PeerCall = new("GB7BPQ", 1);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan T1V = TimeSpan.FromSeconds(10);

    private sealed class Rig : IAsyncDisposable
    {
        public required AdvisorModem Modem { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required Ax25Session Session { get; init; }
        public required Ax25Listener Listener { get; init; }
        public required CapturingLogger Log { get; init; }

        public int Sent => Modem.SentFrames.Count;

        public static async Task<Rig> Connect(bool busyFirst = false, TimeSpan? t3 = null)
        {
            var modem = new AdvisorModem();
            var time = new FakeTimeProvider();
            var log = new CapturingLogger();
            if (busyFirst)
            {
                modem.SetBusy(true);
            }
            var listener = new Ax25Listener(modem, new Ax25ListenerOptions
            {
                MyCall = LocalCall,
                T1V = T1V,
                T2 = TimeSpan.FromMilliseconds(500),
                T3 = t3 ?? TimeSpan.FromHours(1),
            }, time, log);

            var accepted = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.SessionAccepted += (_, e) => accepted.TrySetResult(e.Session);
            await listener.StartAsync();

            modem.Inject(Ax25Frame.Sabm(LocalCall, PeerCall));
            var session = await accepted.Task.WithTimeout(Budget);
            await modem.SentFrames.WaitForCountAsync(1, Budget);   // the UA
            await ListenerTestSupport.WaitFor(() => session.CurrentState == "Connected", Budget);
            return new Rig { Modem = modem, Time = time, Session = session, Listener = listener, Log = log };
        }

        public void Advance(double seconds) => Time.Advance(TimeSpan.FromSeconds(seconds));

        public ValueTask DisposeAsync() => Listener.DisposeAsync();
    }

    [Fact]
    public async Task T1_keeps_its_remaining_time_across_busy_including_busy_that_returns()
    {
        await using var rig = await Rig.Connect();
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Sent.Should().Be(2, "the UA and our I frame");

        rig.Advance(4);                  // six seconds of T1 left
        rig.Modem.SetBusy(true);
        rig.Advance(3600);
        rig.Modem.SetBusy(false);
        rig.Advance(2);                  // four left
        rig.Modem.SetBusy(true);         // busy again soon after the channel cleared
        rig.Advance(3600);
        rig.Sent.Should().Be(2, "no poll goes out while the channel is busy, however long");

        rig.Modem.SetBusy(false);
        rig.Advance(3.9);
        rig.Sent.Should().Be(2, "four seconds were left, not a fresh T1V");
        rig.Advance(0.2);
        rig.Sent.Should().Be(3, "T1 expires once its remaining time has run");
    }

    [Fact]
    public async Task T1_never_expires_while_its_frame_has_not_gone_and_runs_T1V_from_completion()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.AutoComplete = false;
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Sent.Should().Be(2);
        rig.Modem.PendingCount.Should().Be(1);

        rig.Advance(3600);
        rig.Sent.Should().Be(2, "no poll is sent while the frame is still waiting to leave");

        rig.Modem.CompleteOldest();
        rig.Advance(9.9);
        rig.Sent.Should().Be(2, "T1 runs a full T1V from the moment the frame left");
        rig.Advance(0.2);
        rig.Sent.Should().Be(3);
    }

    [Fact]
    public async Task A_faulted_send_logs_one_line_and_T1_runs_from_the_fault()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.AutoComplete = false;
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Advance(3600);
        rig.Sent.Should().Be(2);

        rig.Modem.FaultOldest();

        rig.Log.Lines.Count(l => l.Contains("send refused")).Should().Be(1);
        rig.Log.Lines.Where(l => l.Contains("send refused")).Should().OnlyContain(l => !l.Contains('!'));
        rig.Advance(9.9);
        rig.Sent.Should().Be(2);
        rig.Advance(0.2);
        rig.Sent.Should().Be(3, "the retry is the recovery");
    }

    [Fact]
    public async Task T1_stays_held_until_every_frame_that_arms_it_has_gone()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.AutoComplete = false;
        rig.Listener.SendData(rig.Session, new byte[] { 1 });
        rig.Listener.SendData(rig.Session, new byte[] { 2 });
        rig.Modem.PendingCount.Should().Be(2);

        rig.Modem.CompleteOldest();
        rig.Advance(3600);
        rig.Sent.Should().Be(3, "one frame is still in the transport, so T1 is still held");

        rig.Modem.CompleteOldest();
        rig.Advance(10.1);
        rig.Sent.Should().Be(4);
    }

    [Fact]
    public async Task T1_is_held_until_the_channel_clears_even_after_its_frame_has_gone()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.AutoComplete = false;
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Modem.SetBusy(true);

        rig.Modem.CompleteOldest();
        rig.Advance(3600);
        rig.Sent.Should().Be(2, "the channel is still busy");

        rig.Modem.SetBusy(false);
        rig.Advance(9.9);
        rig.Sent.Should().Be(2);
        rig.Advance(0.2);
        rig.Sent.Should().Be(3);
    }

    [Fact]
    public async Task T3_is_held_while_busy()
    {
        await using var rig = await Rig.Connect(t3: TimeSpan.FromSeconds(20));
        rig.Sent.Should().Be(1);

        rig.Advance(10);
        rig.Modem.SetBusy(true);
        rig.Advance(3600);
        rig.Sent.Should().Be(1, "the idle timer does not run on a busy channel");

        rig.Modem.SetBusy(false);
        rig.Advance(9.9);
        rig.Sent.Should().Be(1);
        rig.Advance(0.2);
        rig.Sent.Should().Be(2, "the idle enquiry goes when T3's remaining ten seconds have run");
    }

    [Fact]
    public async Task T2_is_never_held_so_the_acknowledgement_goes_while_busy()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.SetBusy(true);
        rig.Modem.Inject(Ax25Frame.I(LocalCall, PeerCall, nr: 0, ns: 0, info: new byte[] { 1 }, pollBit: false));
        rig.Modem.Inject(Ax25Frame.I(LocalCall, PeerCall, nr: 0, ns: 1, info: new byte[] { 2 }, pollBit: false));
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VR == 2, Budget);

        rig.Advance(0.6);

        rig.Sent.Should().Be(2, "the UA and one cumulative RR, sent at T2 although the channel is busy");
        Ax25Frame.TryParse(rig.Modem.SentFrames[1].Span, out var rr).Should().BeTrue();
        (rr!.Control & 0x0F).Should().Be(0x01, "an RR");
        (rr.Control >> 5).Should().Be(2, "acknowledging both frames");
    }

    [Fact]
    public async Task A_session_built_while_busy_starts_held()
    {
        await using var rig = await Rig.Connect(busyFirst: true);
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Sent.Should().Be(2, "busy never gates a send");

        rig.Advance(3600);
        rig.Sent.Should().Be(2);

        rig.Modem.SetBusy(false);
        rig.Advance(9.9);
        rig.Sent.Should().Be(2);
        rig.Advance(0.2);
        rig.Sent.Should().Be(3);
    }

    [Fact]
    public async Task Without_busy_or_a_pending_send_T1_expires_at_T1V_as_before()
    {
        await using var rig = await Rig.Connect();
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });

        rig.Advance(9.9);
        rig.Sent.Should().Be(2);
        rig.Advance(0.2);
        rig.Sent.Should().Be(3);
    }

    // The ceiling is four T1V (40 s here), counted from when the first hold of an episode began.
    private const double Ceiling = 40;

    [Fact]
    public async Task A_busy_level_that_never_clears_releases_the_timers_at_the_ceiling()
    {
        await using var rig = await Rig.Connect();
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Modem.SetBusy(true);

        rig.Advance(Ceiling - 1);
        rig.Sent.Should().Be(2);
        rig.Log.Lines.Should().NotContain(l => l.Contains("held too long"));

        rig.Advance(1.1);
        rig.Log.Lines.Count(l => l.Contains("held too long")).Should().Be(1);
        rig.Sent.Should().Be(2, "T1 carries on from the ten seconds it had left");
        rig.Advance(9.8);
        rig.Sent.Should().Be(2);
        rig.Advance(0.2);
        rig.Sent.Should().Be(3, "the poll goes although busy is still true");
        rig.Log.Lines.Count(l => l.Contains("held too long")).Should().Be(1, "one warning, not one per timer");
    }

    [Fact]
    public async Task A_new_episode_gets_a_fresh_ceiling_after_the_channel_has_been_clear()
    {
        await using var rig = await Rig.Connect(t3: TimeSpan.FromHours(10));
        rig.Modem.SetBusy(true);
        rig.Advance(Ceiling + 1);
        rig.Log.Lines.Count(l => l.Contains("held too long")).Should().Be(1);

        rig.Modem.SetBusy(false);
        rig.Modem.SetBusy(true);
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Advance(Ceiling - 1);
        rig.Sent.Should().Be(2, "held again, the ceiling counted from the new episode");
        rig.Advance(1.1);
        rig.Log.Lines.Count(l => l.Contains("held too long")).Should().Be(2);
    }

    [Fact]
    public async Task A_completion_that_never_comes_releases_T1_at_the_ceiling()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.AutoComplete = false;
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Modem.Timeouts.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(Ceiling),
            "the wait for completion is bounded by the same ceiling");

        rig.Advance(Ceiling - 0.1);
        rig.Sent.Should().Be(2);
        rig.Advance(0.2);
        rig.Log.Lines.Count(l => l.Contains("held too long")).Should().Be(1);

        rig.Advance(9.7);
        rig.Sent.Should().Be(2);
        rig.Advance(0.4);
        rig.Sent.Should().Be(3, "the poll goes although the first frame is still in the transport");
    }

    [Fact]
    public async Task Disposing_the_listener_with_a_hold_in_place_leaves_no_timer_behind()
    {
        var rig = await Rig.Connect();
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });
        rig.Modem.SetBusy(true);

        await rig.DisposeAsync();
        rig.Advance(3600);
        rig.Modem.SetBusy(false);
        rig.Modem.SetBusy(true);

        rig.Sent.Should().Be(2);
        rig.Log.Lines.Should().NotContain(l => l.Contains("held too long"));
    }

    [Fact]
    public async Task A_send_cancelled_on_shutdown_is_not_logged_as_refused()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.AutoComplete = false;
        rig.Listener.SendData(rig.Session, new byte[] { 0xAA });

        rig.Modem.CancelOldest();

        rig.Log.Lines.Should().NotContain(l => l.Contains("send refused"));
    }

    [Fact]
    public async Task TM201_is_held_while_busy()
    {
        var modem = new AdvisorModem();
        var time = new FakeTimeProvider();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            T1V = T1V,
            T3 = TimeSpan.FromHours(1),
        }, time);
        await listener.StartAsync();

        // A dial that negotiates first sends an XID command and waits on TM201 for the answer.
        _ = listener.ConnectAsync(PeerCall, LocalCall, extended: true, preConnectXidNegotiatesSrej: true);
        await modem.SentFrames.WaitForCountAsync(1, Budget);
        modem.SetBusy(true);

        // Well past TM201 (3 s) and T1 (10 s), well inside the dial's own backstop and the ceiling.
        time.Advance(TimeSpan.FromSeconds(30));
        modem.SentFrames.Count.Should().Be(1, "neither TM201 nor T1 runs on a busy channel");

        modem.SetBusy(false);
        time.Advance(TimeSpan.FromSeconds(30));
        modem.SentFrames.Count.Should().BeGreaterThan(1, "once the channel clears the timers carry on and the dial retries");
    }

    [Fact]
    public async Task An_outbound_dial_session_built_while_busy_starts_held()
    {
        var modem = new AdvisorModem();
        modem.SetBusy(true);
        var time = new FakeTimeProvider();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            T1V = T1V,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        _ = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget);   // the SABM goes although busy

        time.Advance(TimeSpan.FromSeconds(Ceiling - 1));
        modem.SentFrames.Count.Should().Be(1, "T1 was held from the moment the session was built");

        modem.SetBusy(false);
        time.Advance(T1V + TimeSpan.FromSeconds(1));
        modem.SentFrames.Count.Should().Be(2, "the SABM is retried once T1 runs");
    }
}
