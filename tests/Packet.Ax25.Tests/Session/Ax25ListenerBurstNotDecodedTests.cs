using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// Slice 22b of epic #1052: a transport that says a burst of our I frames was heard and not decoded (<see cref="ILinkAdvisor.BurstNotDecoded"/>) makes the listener run T1 out now for that link, so the
/// session's own T1-expiry transition (an enquiry, then the retransmission) goes at once instead of T1 later. Only when the link is waiting on exactly those frames. Fake clock only; the notice is
/// raised on the pump thread as the contract says, and a handler's whole reaction is over by the time it returns, so after waiting for the handler the counts are exact.
/// </summary>
public partial class Ax25ListenerBurstNotDecodedTests
{
    private static readonly Callsign LocalCall = new("M9YYY", 0);
    private static readonly Callsign PeerCall = new("GB7BPQ", 1);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan T1V = TimeSpan.FromSeconds(30);

    /// <summary>A transport with the advisor facet that raises <see cref="LinkBurstNotDecoded"/> on the pump thread when the test asks.</summary>
    private sealed class NoticeModem : ITxCompletionTransport, ILinkAdvisor
    {
        private readonly Channel<object> rx = Channel.CreateUnbounded<object>();
        private readonly object gate = new();
        private TaskCompletionSource handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ObservableList<ReadOnlyMemory<byte>> SentFrames { get; } = new();

        private volatile bool busy;

        public bool Busy => busy;

        public event Action? BusyChanged;

        public void SetBusy(bool value)
        {
            busy = value;
            BusyChanged?.Invoke();
        }

        public event Action<LinkBurstFinished>? BurstFinished { add { } remove { } }

        public event Action<LinkAdvice>? AdviceChanged { add { } remove { } }

        public event Action<LinkBurstNotDecoded>? BurstNotDecoded;

        public LinkAdvice? AdviceFor(string peer) => null;

        public void Inject(Ax25Frame frame) => rx.Writer.TryWrite(frame);

        /// <summary>Raises the notice on the pump thread and returns once the handlers have.</summary>
        public Task NoticeAsync(LinkBurstNotDecoded notice)
        {
            Task done;
            lock (gate)
            {
                handled = new(TaskCreationOptions.RunContinuationsAsynchronously);
                done = handled.Task;
            }

            rx.Writer.TryWrite(notice);
            return done.WaitAsync(Budget);
        }

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            SentFrames.Add(ax25.ToArray());
            return Task.CompletedTask;
        }

        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            SentFrames.Add(ax25.ToArray());
            return Task.FromResult(new TxCompletion(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        }

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            while (await rx.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (rx.Reader.TryRead(out object? item))
                {
                    if (item is Ax25Frame frame)
                    {
                        yield return new Ax25InboundFrame(frame.ToBytes().ToArray(), 0, DateTimeOffset.UtcNow);
                    }
                    else if (item is LinkBurstNotDecoded notice)
                    {
                        BurstNotDecoded?.Invoke(notice);
                        lock (gate)
                        {
                            handled.TrySetResult();
                        }
                    }
                }
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required NoticeModem Modem { get; init; }

        public required FakeTimeProvider Time { get; init; }

        public required Ax25Listener Listener { get; init; }

        public required Ax25Session Session { get; init; }

        public static async Task<Rig> ConnectAsync(bool extended = false, int k = 4)
        {
            var modem = new NoticeModem();
            var time = new FakeTimeProvider();
            var listener = new Ax25Listener(modem, new Ax25ListenerOptions { MyCall = LocalCall, T1V = T1V, T2 = TimeSpan.FromSeconds(3), T3 = TimeSpan.FromHours(1), K = k }, time);
            Ax25Session? session = null;
            listener.SessionAccepted += (_, e) => session = e.Session;
            await listener.StartAsync();
            modem.Inject(extended ? Ax25Frame.Sabme(LocalCall, PeerCall) : Ax25Frame.Sabm(LocalCall, PeerCall));
            await modem.SentFrames.WaitForCountAsync(1, Budget);
            await ListenerTestSupport.WaitFor(() => session is { CurrentState: "Connected" }, Budget);
            return new Rig { Modem = modem, Time = time, Listener = listener, Session = session! };
        }

        public int Sent => Modem.SentFrames.Count;

        /// <summary>Sends <paramref name="count"/> I frames (N(S) 0 up), each waited for.</summary>
        public async Task SendIFramesAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                Listener.SendData(Session, new[] { (byte)i });
                await Modem.SentFrames.WaitForCountAsync(2 + i, Budget);
            }
        }

        /// <summary>Sends <paramref name="count"/> I frames from where V(S) is, each waited for.</summary>
        public async Task SendIFramesFromAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                int before = Modem.SentFrames.Count;
                Listener.SendData(Session, new[] { (byte)i });
                await Modem.SentFrames.WaitForCountAsync(before + 1, Budget);
            }
        }

        /// <summary>Sends I frames until V(S) is <paramref name="vs"/>, acknowledging each batch, so V(A) follows.</summary>
        public async Task AdvanceToAsync(int vs, int step)
        {
            int sent = 0;
            while (Session.Context.VS != vs)
            {
                int batch = Math.Min(step, (vs - Session.Context.VS + Session.Context.Modulus) % Session.Context.Modulus);
                for (int i = 0; i < batch; i++)
                {
                    Listener.SendData(Session, new byte[] { 1 });
                    sent++;
                    await Modem.SentFrames.WaitForCountAsync(1 + sent, Budget);
                }

                Modem.Inject(Ax25Frame.Rr(LocalCall, PeerCall, (byte)Session.Context.VS, isCommand: false, extended: Session.Context.IsExtended));
                await ListenerTestSupport.WaitFor(() => Session.Context.VA == Session.Context.VS, Budget);
            }
        }

        public static LinkBurstNotDecoded Notice(IReadOnlyList<int> sendNumbers, bool extended = false, Callsign? remote = null) =>
            new(LocalCall.ToString(), (remote ?? PeerCall).ToString(), extended, sendNumbers);

        public Ax25Frame LastSent()
        {
            Ax25Frame.TryParse(Modem.SentFrames[Modem.SentFrames.Count - 1].Span, out Ax25Frame? frame).Should().BeTrue();
            return frame!;
        }

        public ValueTask DisposeAsync() => Listener.DisposeAsync();
    }

    [Fact]
    public async Task Without_a_report_a_lost_window_waits_out_T1()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(3);

        rig.Time.Advance(T1V - TimeSpan.FromSeconds(1));
        rig.Sent.Should().Be(4, "the UA and three I frames; T1 has not run out");

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Modem.SentFrames.WaitForCountAsync(5, Budget);
    }

    [Fact]
    public async Task I_frames_lost_runs_T1_out_at_once_and_the_stack_recovers_without_waiting()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(3);
        var start = rig.Time.GetUtcNow();
        var notice = Rig.Notice([0, 1, 2]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("T1 expired early");
        notice.Acted.Should().BeTrue();
        rig.Time.GetUtcNow().Should().Be(start, "no time has passed");
        rig.Sent.Should().Be(5, "the UA, three I frames, and the recovery the T1-expiry transition sends");
        rig.LastSent().FrameType.Should().Be(Ax25FrameType.Rr);
        rig.LastSent().PollFinal.Should().BeTrue("the enquiry T1's expiry sends");
        rig.Session.CurrentState.Should().Be("TimerRecovery");
    }

    [Fact]
    public async Task Frames_already_acknowledged_are_left_alone()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(3);
        rig.Modem.Inject(Ax25Frame.Rr(LocalCall, PeerCall, 2, isCommand: false));
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VA == 2, Budget);
        var notice = Rig.Notice([0, 1]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: frames already acknowledged");
        notice.Acted.Should().BeFalse();
        rig.Sent.Should().Be(4, "nothing sent");
        rig.Session.CurrentState.Should().Be("Connected");
    }

    [Fact]
    public async Task Send_numbers_outside_the_window_are_left_alone()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(3);
        var notice = Rig.Notice([3, 4]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: frames already acknowledged");
        rig.Sent.Should().Be(4);
    }

    [Fact]
    public async Task With_nothing_outstanding_T1_is_not_running_and_nothing_is_done()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(2);
        rig.Modem.Inject(Ax25Frame.Rr(LocalCall, PeerCall, 2, isCommand: false));
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VA == 2, Budget);
        var notice = Rig.Notice([0, 1]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: T1 not running");
        rig.Sent.Should().Be(3);
    }

    [Fact]
    public async Task A_link_with_no_session_is_left_alone()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(1);
        var notice = Rig.Notice([0], remote: new Callsign("G4ABC", 2));

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: no session on the link");
        rig.Sent.Should().Be(2);
    }

    [Fact]
    public async Task Frames_sent_under_another_width_are_left_alone()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(1);
        var notice = Rig.Notice([0], extended: true);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: link width differs from the session's");
        rig.Sent.Should().Be(2);
    }

    [Fact]
    public async Task T1_still_backs_the_report_up_when_the_report_does_not_come()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(1);
        await rig.Modem.NoticeAsync(Rig.Notice([5]));

        rig.Time.Advance(T1V);

        await rig.Modem.SentFrames.WaitForCountAsync(3, Budget);
    }

    [Fact]
    public async Task In_TimerRecovery_a_report_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(2);
        rig.Time.Advance(T1V);
        await rig.Modem.SentFrames.WaitForCountAsync(4, Budget);
        await ListenerTestSupport.WaitFor(() => rig.Session.CurrentState == "TimerRecovery", Budget);
        int before = rig.Sent;
        var notice = Rig.Notice([0, 1]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: already recovering");
        notice.Acted.Should().BeFalse();
        rig.Sent.Should().Be(before);
    }

    [Fact]
    public async Task Before_the_link_is_up_a_report_is_logged_only()
    {
        var modem = new NoticeModem();
        var time = new FakeTimeProvider();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions { MyCall = LocalCall, T1V = T1V }, time);
        await listener.StartAsync();
        Task<Ax25Session> dialling = listener.ConnectAsync(PeerCall, LocalCall, extended: true, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget);
        await ListenerTestSupport.WaitFor(() => listener.ActiveSessions.Any(s => s.CurrentState == "AwaitingV22Connection"), Budget);
        var notice = Rig.Notice([0], extended: true);

        await modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: not connected (AwaitingV22Connection)");
        notice.Acted.Should().BeFalse();
        modem.SentFrames.Count.Should().Be(1, "only the SABME; its retry is still T1's");
        _ = dialling.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Fact]
    public async Task A_link_set_up_again_with_frames_outstanding_is_not_acted_on_from_the_old_window()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(2);
        rig.Session.PostEvent(new DlConnectRequest());
        await ListenerTestSupport.WaitFor(() => rig.Session.CurrentState.StartsWith("Awaiting", StringComparison.Ordinal), Budget);
        int before = rig.Sent;
        var notice = Rig.Notice([0, 1]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().StartWith("log only: not connected (Awaiting");
        notice.Acted.Should().BeFalse();
        rig.Sent.Should().Be(before);
    }

    [Fact]
    public async Task While_a_disconnect_is_pending_a_report_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(1);
        rig.Session.PostEvent(new DlDisconnectRequest());
        await ListenerTestSupport.WaitFor(() => rig.Session.CurrentState != "Connected", Budget);
        var notice = Rig.Notice([0]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: not connected (AwaitingRelease)");
        notice.Acted.Should().BeFalse();
    }

    [Fact]
    public async Task On_a_modulo_128_link_a_send_number_above_7_is_in_the_window()
    {
        await using var rig = await Rig.ConnectAsync(extended: true, k: 32);
        rig.Session.Context.IsExtended.Should().BeTrue();
        await rig.AdvanceToAsync(8, step: 8);
        await rig.SendIFramesFromAsync(3);
        var notice = Rig.Notice([9], extended: true);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("T1 expired early");
    }

    [Fact]
    public async Task A_window_that_crosses_the_sequence_wrap_is_read_across_it()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.AdvanceToAsync(6, step: 3);
        await rig.SendIFramesFromAsync(4);   // N(S) 6, 7, 0, 1: V(A) 6, V(S) 2
        rig.Session.Context.VA.Should().Be(6);
        rig.Session.Context.VS.Should().Be(2);
        var behind = Rig.Notice([3, 4, 5]);
        var across = Rig.Notice([0]);

        await rig.Modem.NoticeAsync(behind);
        behind.Outcome.Should().Be("log only: frames already acknowledged");
        await rig.Modem.NoticeAsync(across);

        across.Outcome.Should().Be("T1 expired early");
    }

    [Fact]
    public async Task A_T1_held_for_a_busy_channel_is_run_out_too_and_the_poll_goes_to_the_modem()
    {
        await using var rig = await Rig.ConnectAsync();
        await rig.SendIFramesAsync(2);
        rig.Modem.SetBusy(true);
        var notice = Rig.Notice([0, 1]);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("T1 expired early");
        rig.Sent.Should().Be(4, "the enquiry is handed to the transport, which owns channel access");
    }

    [Fact]
    public async Task ExpireNow_runs_a_held_timer_out_and_a_missing_one_not_at_all()
    {
        var time = new FakeTimeProvider();
        using var scheduler = new SystemTimerScheduler(time);
        int fired = 0;
        scheduler.Arm(Ax25TimerNames.T1, TimeSpan.FromSeconds(10), () => fired++);
        scheduler.SetHeld(Ax25TimerNames.T1, true);

        scheduler.ExpireNow(Ax25TimerNames.T1).Should().BeTrue();
        fired.Should().Be(1);
        scheduler.IsRunning(Ax25TimerNames.T1).Should().BeFalse();
        scheduler.ExpireNow(Ax25TimerNames.T1).Should().BeFalse();
        time.Advance(TimeSpan.FromMinutes(1));
        fired.Should().Be(1);
    }

    [Fact]
    public async Task A_scheduler_that_cannot_run_a_timer_out_says_so()
    {
        ITimerScheduler scheduler = new NoExpiryScheduler();

        scheduler.ExpireNow(Ax25TimerNames.T1).Should().BeFalse();
        await Task.CompletedTask;
    }

    private sealed class NoExpiryScheduler : ITimerScheduler
    {
        public void Arm(string name, TimeSpan duration, Action onExpiry) { }

        public void Cancel(string name) { }

        public bool IsRunning(string name) => false;

        public TimeSpan TimeRemaining(string name) => TimeSpan.Zero;

        public IReadOnlyList<ArmedTimer> CaptureState() => [];

        public void RestoreState(IReadOnlyList<ArmedTimer> state) { }
    }
}
