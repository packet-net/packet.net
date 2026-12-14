using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// AX.25 2.3 fix C (figure C4.5, SABM and SABME columns, V(s) = V(a)? Yes): a SABM received in
/// Timer Recovery with nothing outstanding stops T1 and T3, zeroes V(s), V(a) and V(r), and stays
/// Connected. The test exchanges I frames first so all three counters are non-zero before the
/// reset; without the reset the peer's next I frame is not delivered and our next frame is
/// numbered from the old V(s), and the timers would still fire.
/// </summary>
public sealed class Ax25ListenerTimerRecoverySabmResetTests
{
    private static readonly Callsign LocalCall = new("N0AAA", 3);
    private static readonly Callsign PeerCall = new("N0BBB", 3);

    private static Task<TransitionSpec> NextTransition(Ax25Session session, Func<TransitionSpec, bool> match)
    {
        var tcs = new TaskCompletionSource<TransitionSpec>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<TransitionSpec>? handler = null;
        handler = (_, t) =>
        {
            if (match(t))
            {
                session.TransitionFired -= handler;
                tcs.TrySetResult(t);
            }
        };
        session.TransitionFired += handler;
        return tcs.Task;
    }

    [Fact]
    public async Task After_SABM_in_TimerRecovery_with_nothing_outstanding_counters_reset_and_the_next_I_frame_is_accepted_each_way()
    {
        var clock = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            T1V = TimeSpan.FromSeconds(2),
            T3 = TimeSpan.FromSeconds(1),
            T2 = TimeSpan.FromHours(1),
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

        // Exchange two I frames each way, all acknowledged, so V(s) = V(a) = V(r) = 2 with
        // nothing outstanding before the SABM.
        var sendOne = NextTransition(session, t => t.From == "Connected" && t.On == SdlEvent.IFramePopsOffQueue);
        listener.SendData(session, new byte[] { 0xA1 });
        await sendOne.WaitAsync(TimeSpan.FromSeconds(2));
        session.Context.VS.Should().Be(1);

        var ackOne = NextTransition(session, t => t.From == "Connected" && t.On == SdlEvent.RRReceived);
        modem.InjectInbound(Ax25Frame.Rr(LocalCall, PeerCall, nr: 1, isCommand: false, pollFinal: false));
        await ackOne.WaitAsync(TimeSpan.FromSeconds(2));
        session.Context.VA.Should().Be(1);

        var sendTwo = NextTransition(session, t => t.From == "Connected" && t.On == SdlEvent.IFramePopsOffQueue);
        listener.SendData(session, new byte[] { 0xA2 });
        await sendTwo.WaitAsync(TimeSpan.FromSeconds(2));
        session.Context.VS.Should().Be(2);

        var ackTwo = NextTransition(session, t => t.From == "Connected" && t.On == SdlEvent.RRReceived);
        modem.InjectInbound(Ax25Frame.Rr(LocalCall, PeerCall, nr: 2, isCommand: false, pollFinal: false));
        await ackTwo.WaitAsync(TimeSpan.FromSeconds(2));
        session.Context.VA.Should().Be(2);

        var peerOne = NextTransition(session, t => t.From == "Connected" && t.On == SdlEvent.IReceived);
        modem.InjectInbound(Ax25Frame.I(
            LocalCall, PeerCall, nr: 2, ns: 0, info: new byte[] { 0xB1 }, pollBit: false));
        await peerOne.WaitAsync(TimeSpan.FromSeconds(2));
        session.Context.VR.Should().Be(1);

        var peerTwo = NextTransition(session, t => t.From == "Connected" && t.On == SdlEvent.IReceived);
        modem.InjectInbound(Ax25Frame.I(
            LocalCall, PeerCall, nr: 2, ns: 1, info: new byte[] { 0xB2 }, pollBit: false));
        await peerTwo.WaitAsync(TimeSpan.FromSeconds(2));
        session.Context.VR.Should().Be(2);
        session.Context.VS.Should().Be(2);
        session.Context.VA.Should().Be(2);

        // Idle Connected T3 expiry: Transmit_Enquiry puts a poll on the air and enters Timer
        // Recovery with nothing outstanding.
        session.PostEvent(new T3Expiry());
        session.CurrentState.Should().Be("TimerRecovery");
        session.Context.VS.Should().Be(2);
        session.Context.VA.Should().Be(2);
        await modem.SentFrames.WaitForCountAsync(4, TimeSpan.FromSeconds(2));   // UA, 2 I frames, the poll

        // The peer re-sends SABM while we are recovering: fix C resets the counters, stops T1 and
        // T3, and returns to Connected with a UA.
        var reset = NextTransition(session, t => t.From == "TimerRecovery" && t.Next == "Connected");
        modem.InjectInbound(Ax25Frame.Sabm(LocalCall, PeerCall));
        await reset.WaitAsync(TimeSpan.FromSeconds(2));
        await modem.SentFrames.WaitForCountAsync(5, TimeSpan.FromSeconds(2));   // UA, not a discard
        session.CurrentState.Should().Be("Connected");
        session.Context.VS.Should().Be(0, "fix C zeroes V(s)");
        session.Context.VA.Should().Be(0, "fix C zeroes V(a)");
        session.Context.VR.Should().Be(0, "fix C zeroes V(r)");

        // T1 and T3 are stopped: time far past both sends nothing and leaves the link Connected.
        int sentAfterReset = modem.SentFrames.Count;
        clock.Advance(TimeSpan.FromSeconds(30));
        modem.SentFrames.Count.Should().Be(sentAfterReset, "fix C stops T1 and T3, so no retry or poll goes out");
        session.CurrentState.Should().Be("Connected");

        // The peer's next I frame, numbered 0, is accepted and delivered first time. Without
        // the reset V(r) would still be 2 and this frame would not be delivered.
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
        byte[] received = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        received.Should().Equal(new byte[] { 0x51 },
            "the first peer I frame after the fix C reset is in sequence at V(r) = 0");

        // Our next I frame leaves numbered 0 as well, not from the pre-reset V(s).
        var sendNext = NextTransition(session, t => t.From == "Connected" && t.On == SdlEvent.IFramePopsOffQueue);
        listener.SendData(session, new byte[] { 0x61 });
        await sendNext.WaitAsync(TimeSpan.FromSeconds(2));
        await modem.SentFrames.WaitForCountAsync(6, TimeSpan.FromSeconds(2));
        Ax25Frame.TryParse(modem.SentFrames[5].Span, out var sent).Should().BeTrue();
        sent!.FrameType.Should().Be(Ax25FrameType.I);
        sent.Ns.Should().Be(0, "the first I frame after the fix C reset starts from V(s) = 0");
        sent.Info.ToArray().Should().Equal(new byte[] { 0x61 });
        session.Context.VS.Should().Be(1, "our I frame advanced V(s) once after the reset");
    }
}
