using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// AX.25 2.3 fix C (figure C4.5, SABM and SABME columns, V(s) = V(a)? Yes): a SABM received in
/// Timer Recovery with nothing outstanding stops T1 and T3, zeroes V(s), V(a) and V(r), and stays
/// Connected. A listener session that used to keep its counters would discard the peer's next I
/// frame as a duplicate or number its own from the old V(s). This drives the listener's real
/// session through that reset and proves the next I frame in each direction is accepted first
/// time, with no sleeps.
/// </summary>
public sealed class Ax25ListenerTimerRecoverySabmResetTests
{
    private static readonly Callsign LocalCall = new("N0AAA", 3);
    private static readonly Callsign PeerCall = new("N0BBB", 3);

    [Fact]
    public async Task After_SABM_in_TimerRecovery_with_nothing_outstanding_the_next_I_frame_is_accepted_each_way()
    {
        var clock = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            PreConnectXidNegotiatesSrej = false,
            // Let the figure's fix C SABM arm run rather than the repeated-connect quirk.
            Quirks = Ax25SessionQuirks.Default with { Ax25Spec50RepeatedConnectSabmReacknowledged = false },
        }, clock);
        await listener.StartAsync();

        var accepted = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionAccepted += (_, e) => accepted.TrySetResult(e.Session);
        modem.InjectInbound(Ax25Frame.Sabm(LocalCall, PeerCall));

        Ax25Session session = await accepted.Task.WithTimeout(TimeSpan.FromSeconds(2));
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // UA to the inbound SABM
        session.CurrentState.Should().Be("Connected");
        session.Context.VS.Should().Be(0);
        session.Context.VA.Should().Be(0);
        session.Context.VR.Should().Be(0);

        // Idle Connected T3 expiry: Transmit_Enquiry puts a poll on the air and enters Timer
        // Recovery with nothing outstanding (V(s) = V(a) = 0). Post the expiry event directly so
        // the test does not depend on the wall clock.
        session.PostEvent(new T3Expiry());
        session.CurrentState.Should().Be("TimerRecovery");
        session.Context.VS.Should().Be(0);
        session.Context.VA.Should().Be(0);
        await modem.SentFrames.WaitForCountAsync(2, TimeSpan.FromSeconds(2));   // the poll

        // The peer re-sends SABM while we are recovering: fix C resets the counters and returns
        // to Connected with a UA.
        var reset = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.From == "TimerRecovery" && t.Next == "Connected")
            {
                reset.TrySetResult(true);
            }
        };
        modem.InjectInbound(Ax25Frame.Sabm(LocalCall, PeerCall));
        await reset.Task.WithTimeout(TimeSpan.FromSeconds(2));
        await modem.SentFrames.WaitForCountAsync(3, TimeSpan.FromSeconds(2));   // UA, not a discard
        session.CurrentState.Should().Be("Connected");
        session.Context.VS.Should().Be(0, "fix C zeroes V(s)");
        session.Context.VA.Should().Be(0, "fix C zeroes V(a)");
        session.Context.VR.Should().Be(0, "fix C zeroes V(r)");

        // The peer's next I frame, numbered 0, is accepted and delivered first time.
        var delivered = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DataLinkSignalEmitted += (_, signal) =>
        {
            if (signal is DataLinkDataIndication data)
            {
                delivered.TrySetResult(data.Info.ToArray());
            }
        };
        modem.InjectInbound(Ax25Frame.I(
            LocalCall, PeerCall, nr: 0, ns: 0, info: new byte[] { 0x51 }, pollBit: false));
        byte[] received = await delivered.Task.WithTimeout(TimeSpan.FromSeconds(2));
        received.Should().Equal(new byte[] { 0x51 },
            "the first peer I frame after the fix C reset is in sequence at V(r) = 0");

        // Our next I frame leaves numbered 0 as well, not from the pre-reset V(s).
        listener.SendData(session, new byte[] { 0x61 });
        await modem.SentFrames.WaitForCountAsync(4, TimeSpan.FromSeconds(2));
        Ax25Frame.TryParse(modem.SentFrames[3].Span, out var sent).Should().BeTrue();
        sent!.FrameType.Should().Be(Ax25FrameType.I);
        sent.Ns.Should().Be(0, "the first I frame after the fix C reset starts from V(s) = 0");
        sent.Info.ToArray().Should().Equal(new byte[] { 0x61 });
        session.Context.VS.Should().Be(1, "the peer's I frame acked and our I frame advanced V(s) once");
    }
}
