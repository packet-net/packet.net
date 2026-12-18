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
public class Ax25ListenerBurstNotDecodedTests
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

        public bool Busy => false;

        public event Action? BusyChanged { add { } remove { } }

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

        public static async Task<Rig> ConnectAsync()
        {
            var modem = new NoticeModem();
            var time = new FakeTimeProvider();
            var listener = new Ax25Listener(modem, new Ax25ListenerOptions { MyCall = LocalCall, T1V = T1V, T2 = TimeSpan.FromSeconds(3), T3 = TimeSpan.FromHours(1) }, time);
            Ax25Session? session = null;
            listener.SessionAccepted += (_, e) => session = e.Session;
            await listener.StartAsync();
            modem.Inject(Ax25Frame.Sabm(LocalCall, PeerCall));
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
}
