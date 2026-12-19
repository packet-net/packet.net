using AwesomeAssertions;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// packet.net#1102: a burst that held only our RR (an acknowledgement) and was reported not decoded. The listener has the session send the RR again at once through its own delayed-acknowledgement arm,
/// when the session is Connected, its own receiver is not busy, V(R) is still the lost RR's N(R) and no acknowledgement is pending. Every other case is logged only. Fake clock; nothing waits on real time.
/// </summary>
public partial class Ax25ListenerBurstNotDecodedTests
{
    private static readonly TimeSpan T2 = TimeSpan.FromSeconds(3);

    private static LinkBurstNotDecoded RrNotice(int nr, bool pollFinal = false, bool command = false, LinkSupervisoryKind kind = LinkSupervisoryKind.Rr, bool extended = false) =>
        new(LocalCall.ToString(), PeerCall.ToString(), extended, [])
        {
            SupervisoryFrames = [new LinkSupervisoryFrame(kind, nr, pollFinal, command)],
        };

    /// <summary>The peer sends <paramref name="count"/> I frames from N(S) 0, and T2 runs out so the session acknowledges them with one RR response F=0; returns that RR.</summary>
    private static async Task<Ax25Frame> ReceiveAndAcknowledgeAsync(Rig rig, int count, bool extended = false)
    {
        for (int i = 0; i < count; i++)
        {
            rig.Modem.Inject(Ax25Frame.I(LocalCall, PeerCall, nr: 0, ns: (byte)i, info: new[] { (byte)i }, pollBit: false, extended: extended));
        }

        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VR == count && rig.Session.Context.AcknowledgePending, Budget);
        int before = rig.Sent;
        rig.Time.Advance(T2);
        await rig.Modem.SentFrames.WaitForCountAsync(before + 1, Budget);
        await ListenerTestSupport.WaitFor(() => !rig.Session.Context.AcknowledgePending, Budget);
        return LastSentAt(rig, extended);
    }

    private static Ax25Frame LastSentAt(Rig rig, bool extended)
    {
        Ax25Frame.TryParse(rig.Modem.SentFrames[rig.Sent - 1].Span, Ax25ParseOptions.Lenient, extended, out Ax25Frame? frame).Should().BeTrue();
        return frame!;
    }

    [Fact]
    public async Task A_lost_RR_is_sent_again_at_once_with_the_same_N_R_and_F_0()
    {
        await using var rig = await Rig.ConnectAsync();
        Ax25Frame ack = await ReceiveAndAcknowledgeAsync(rig, 2);
        ack.FrameType.Should().Be(Ax25FrameType.Rr);
        ack.IsResponse.Should().BeTrue();
        ack.PollFinal.Should().BeFalse();
        ack.Nr.Should().Be(2);
        var start = rig.Time.GetUtcNow();
        int before = rig.Sent;
        var notice = RrNotice(2);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("RR sent again");
        notice.Acted.Should().BeTrue();
        rig.Time.GetUtcNow().Should().Be(start, "no time has passed");
        rig.Sent.Should().Be(before + 1, "exactly one frame");
        Ax25Frame again = rig.LastSent();
        again.FrameType.Should().Be(Ax25FrameType.Rr);
        again.IsResponse.Should().BeTrue();
        again.PollFinal.Should().BeFalse();
        again.Nr.Should().Be(2);
        rig.Session.CurrentState.Should().Be("Connected");
        rig.Session.Context.AcknowledgePending.Should().BeFalse();
        rig.Session.Context.VR.Should().Be(2);
        rig.Session.Context.VA.Should().Be(0);
        rig.Session.Context.VS.Should().Be(0);
    }

    [Fact]
    public async Task Sending_the_RR_again_starts_no_timer_and_nothing_else_follows()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        var notice = RrNotice(1);
        await rig.Modem.NoticeAsync(notice);
        notice.Acted.Should().BeTrue();
        int after = rig.Sent;

        rig.Time.Advance(T1V + T2);

        // A timer the fake clock runs out fires inside Advance, and the session hands its frame to this transport on that thread, so anything T1 or T2 would send is already counted. A poll from the peer,
        // answered on the pump thread, then shows the pump has caught up too: the answer is the only frame since the resend.
        rig.Modem.Inject(Ax25Frame.Rr(LocalCall, PeerCall, 0, isCommand: true, pollFinal: true));
        await rig.Modem.SentFrames.WaitForCountAsync(after + 1, Budget);
        rig.Sent.Should().Be(after + 1, "no T1 enquiry and no further acknowledgement: the resend started nothing");
        rig.LastSent().PollFinal.Should().BeTrue("the one frame since is the answer to the peer's poll");
        rig.Session.CurrentState.Should().Be("Connected");
    }

    [Fact]
    public async Task The_RR_is_sent_again_at_most_once_for_each_N_R()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        int before = rig.Sent;
        var first = RrNotice(1);
        var second = RrNotice(1);

        await rig.Modem.NoticeAsync(first);
        await rig.Modem.NoticeAsync(second);

        first.Outcome.Should().Be("RR sent again");
        second.Outcome.Should().Be("log only: RR already sent again for this N(R)");
        second.Acted.Should().BeFalse();
        rig.Sent.Should().Be(before + 1, "a resend lost in a long fade is not followed by one every round trip; the peer's T1 poll recovers from there");
    }

    [Fact]
    public async Task Once_V_R_moves_the_next_lost_RR_is_sent_again()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        await rig.Modem.NoticeAsync(RrNotice(1));
        await ReceiveAndAcknowledgeAsyncFrom(rig, 1);
        int before = rig.Sent;
        var notice = RrNotice(2);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("RR sent again");
        rig.Sent.Should().Be(before + 1);
    }

    [Fact]
    public async Task Once_the_link_is_set_up_again_the_mark_is_gone()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        await rig.Modem.NoticeAsync(RrNotice(1));
        rig.Session.Context.AcknowledgedAgain.Should().BeTrue();
        int before = rig.Sent;

        rig.Modem.Inject(Ax25Frame.Sabm(LocalCall, PeerCall));
        await rig.Modem.SentFrames.WaitForCountAsync(before + 1, Budget);

        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VR == 0 && !rig.Session.Context.AcknowledgedAgain, Budget, "the link set up again assigns V(R) := 0, which clears the mark");
    }

    [Fact]
    public async Task A_lost_RR_whose_N_R_is_behind_V_R_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        await ReceiveAndAcknowledgeAsyncFrom(rig, 1);
        int before = rig.Sent;
        var notice = RrNotice(1);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: receive state moved on since");
        notice.Acted.Should().BeFalse();
        rig.Sent.Should().Be(before);
    }

    [Fact]
    public async Task With_an_acknowledgement_already_pending_the_report_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        rig.Modem.Inject(Ax25Frame.I(LocalCall, PeerCall, nr: 0, ns: 1, info: new byte[] { 1 }, pollBit: false));
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VR == 2 && rig.Session.Context.AcknowledgePending, Budget);
        int before = rig.Sent;
        var notice = RrNotice(2);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: acknowledgement already pending");
        rig.Sent.Should().Be(before, "T2 sends it");
        rig.Time.Advance(T2);
        await rig.Modem.SentFrames.WaitForCountAsync(before + 1, Budget);
    }

    [Fact]
    public async Task A_lost_answer_to_a_poll_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        rig.Modem.Inject(Ax25Frame.Rr(LocalCall, PeerCall, 0, isCommand: true, pollFinal: true));
        await rig.Modem.SentFrames.WaitForCountAsync(2, Budget);
        rig.LastSent().PollFinal.Should().BeTrue("the session answered the poll with F=1");
        var notice = RrNotice(0, pollFinal: true);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: an answer to a poll (F=1) in the burst; the far end polls again");
        notice.Acted.Should().BeFalse();
        rig.Sent.Should().Be(2);
    }

    [Fact]
    public async Task A_lost_poll_of_ours_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        var notice = RrNotice(0, pollFinal: true, command: true);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: a supervisory command (our poll) in the burst");
        rig.Sent.Should().Be(1);
    }

    [Fact]
    public async Task A_lost_RNR_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        var notice = RrNotice(0, kind: LinkSupervisoryKind.Rnr);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: RNR in the burst");
        rig.Sent.Should().Be(1);
    }

    [Fact]
    public async Task A_lost_REJ_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        var notice = RrNotice(0, kind: LinkSupervisoryKind.Rej);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: REJ in the burst");
        rig.Sent.Should().Be(1);
    }

    [Fact]
    public async Task While_our_receiver_is_busy_the_report_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        rig.Session.PostEvent(new DlFlowOffRequest());
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.OwnReceiverBusy, Budget);
        int before = rig.Sent;
        var notice = RrNotice(1);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: own receiver busy");
        rig.Sent.Should().Be(before);
    }

    [Fact]
    public async Task In_TimerRecovery_a_lost_RR_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        await rig.SendIFramesFromAsync(1);
        rig.Time.Advance(T1V);
        await ListenerTestSupport.WaitFor(() => rig.Session.CurrentState == "TimerRecovery", Budget);
        int before = rig.Sent;
        var notice = RrNotice(1);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: already recovering");
        rig.Sent.Should().Be(before);
    }

    [Fact]
    public async Task While_a_disconnect_is_pending_a_lost_RR_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        await ReceiveAndAcknowledgeAsync(rig, 1);
        rig.Session.PostEvent(new DlDisconnectRequest());
        await ListenerTestSupport.WaitFor(() => rig.Session.CurrentState != "Connected", Budget);
        int before = rig.Sent;
        var notice = RrNotice(1);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: not connected (AwaitingRelease)");
        rig.Sent.Should().Be(before);
    }

    [Fact]
    public async Task A_lost_RR_for_another_width_is_logged_only()
    {
        await using var rig = await Rig.ConnectAsync();
        var notice = RrNotice(0, extended: true);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("log only: link width differs from the session's");
        rig.Sent.Should().Be(1);
    }

    [Fact]
    public async Task On_a_modulo_128_link_a_lost_RR_above_7_is_sent_again()
    {
        await using var rig = await Rig.ConnectAsync(extended: true, k: 32);
        await ReceiveAndAcknowledgeAsync(rig, 9, extended: true);
        int before = rig.Sent;
        var notice = RrNotice(9, extended: true);

        await rig.Modem.NoticeAsync(notice);

        notice.Outcome.Should().Be("RR sent again");
        rig.Sent.Should().Be(before + 1);
        Ax25Frame again = LastSentAt(rig, extended: true);
        again.FrameType.Should().Be(Ax25FrameType.Rr);
        again.Nr.Should().Be(9);
        again.PollFinal.Should().BeFalse();
    }

    /// <summary>One more I frame from the peer at N(S) <paramref name="ns"/>, acknowledged on T2.</summary>
    private static async Task ReceiveAndAcknowledgeAsyncFrom(Rig rig, int ns)
    {
        rig.Modem.Inject(Ax25Frame.I(LocalCall, PeerCall, nr: 0, ns: (byte)ns, info: new[] { (byte)ns }, pollBit: false));
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VR == ns + 1 && rig.Session.Context.AcknowledgePending, Budget);
        int before = rig.Sent;
        rig.Time.Advance(T2);
        await rig.Modem.SentFrames.WaitForCountAsync(before + 1, Budget);
    }
}
