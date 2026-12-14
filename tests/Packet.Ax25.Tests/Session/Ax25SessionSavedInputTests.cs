using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using Ax25Event = Packet.Ax25.Session.Ax25Event;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// Ax25Session honours the Saves list of each generated state (Packet.Ax25.Sdl 0.14.0, AX.25
/// 2.3 fix E; docs/explorer.md pinned semantic 19): a saved input causes nothing and is held in
/// arrival order; a committed transition releases the held inputs the entered state does not
/// save, each through the normal dispatch path and in turn. Queue discards and link resets
/// leave the held queue alone.
/// </summary>
public sealed class Ax25SessionSavedInputTests
{
    private sealed class Rig : IDisposable
    {
        public Rig(string initialState, bool extended = false)
        {
            Ctx = new Ax25SessionContext
            {
                Local = new Callsign("N0AAA", 1),
                Remote = new Callsign("N0BBB", 1),
                IsExtended = extended,
                Quirks = Ax25SessionQuirks.Default,
            };
            Scheduler = new SystemTimerScheduler(Time);
            Ax25Session? sessionRef = null;
            var dispatcher = new ActionDispatcher(
                onTimerExpiry: _ => { },
                sendSFrame: _ => { },
                sendUFrame: UFrames.Add,
                sendUpward: Upward.Add);
            var guards = new GuardEvaluator(
                Ax25SessionBindings.CreateDefault(Ctx, Scheduler, () => sessionRef?.CurrentTrigger));
            Session = new Ax25Session(
                Ctx, Scheduler, dispatcher, guards,
                transitionsByState: new Dictionary<string, IReadOnlyList<TransitionSpec>>
                {
                    ["Disconnected"] = DataLink_Disconnected.Transitions,
                    ["AwaitingConnection"] = DataLink_AwaitingConnection.Transitions,
                    ["AwaitingV22Connection"] = DataLink_AwaitingV22Connection.Transitions,
                    ["Connected"] = DataLink_Connected.Transitions,
                    ["AwaitingRelease"] = DataLink_AwaitingRelease.Transitions,
                    ["TimerRecovery"] = DataLink_TimerRecovery.Transitions,
                },
                initialState: initialState,
                onUnhandledEvent: Unhandled.Add);
            sessionRef = Session;
            Session.TransitionFired += (_, t) => Fired.Add(t);
        }

        public FakeTimeProvider Time { get; } = new();
        public SystemTimerScheduler Scheduler { get; }
        public Ax25SessionContext Ctx { get; }
        public Ax25Session Session { get; }
        public List<UFrameSpec> UFrames { get; } = new();
        public List<DataLinkSignal> Upward { get; } = new();
        public List<Ax25Event> Unhandled { get; } = new();
        public List<TransitionSpec> Fired { get; } = new();

        public void Dispose() => Scheduler.Dispose();
    }

    [Fact]
    public void Held_inputs_are_released_in_arrival_order_through_the_chain_of_entered_states()
    {
        using var rig = new Rig("AwaitingConnection");
        var s = rig.Session;

        s.PostEvent(new DlDisconnectRequest());
        s.PostEvent(new DlDisconnectRequest());
        s.HeldInputs.Should().HaveCount(2, "DL-DISCONNECT Request is saved in AwaitingConnection");
        rig.Unhandled.Should().BeEmpty("a save beats the unhandled path");
        rig.Fired.Should().BeEmpty("a saved input causes nothing");

        // The UA enters Connected (does not save): the first held disconnect runs there, sends
        // DISC and enters AwaitingRelease; the second held disconnect then runs in AwaitingRelease
        // (does not save) as its redundant-disconnect arm, staying there and sending DM.
        s.PostEvent(new UaReceived(Ax25Frame.Ua(rig.Ctx.Local, rig.Ctx.Remote, finalBit: true)));

        rig.Fired.Select(t => (t.From, t.Next)).Should().Equal(
            ("AwaitingConnection", "Connected"),
            ("Connected", "AwaitingRelease"),
            ("AwaitingRelease", "AwaitingRelease"));
        s.HeldInputs.Should().BeEmpty();
        rig.Unhandled.Should().BeEmpty();
        rig.UFrames.Select(u => u.Type).Should().Equal(UFrameType.Disc, UFrameType.Dm);
    }

    [Fact]
    public void Held_disconnect_stays_held_across_the_v22_fallback_and_queue_discards()
    {
        using var rig = new Rig("AwaitingV22Connection", extended: true);
        var s = rig.Session;

        s.PostEvent(new DlDisconnectRequest());
        s.HeldInputs.Should().ContainSingle("DL-DISCONNECT Request is saved in AwaitingV22Connection");

        // DL-CONNECT Request discards the frame queue and stays in the state, which still saves
        // the disconnect, so the held request keeps its place.
        s.PostEvent(new DlConnectRequest());
        s.CurrentState.Should().Be("AwaitingV22Connection");
        s.HeldInputs.Should().ContainSingle("DiscardQueue leaves held inputs alone");

        // A DM(F=1) runs the v2.0 fallback (ax25spec#48 quirk): SABM is sent and the state moves
        // to AwaitingConnection. That state also saves DL-DISCONNECT Request, so the input waits.
        s.PostEvent(new DmReceived(Ax25Frame.Dm(rig.Ctx.Local, rig.Ctx.Remote, finalBit: true)));
        s.CurrentState.Should().Be("AwaitingConnection");
        s.HeldInputs.Should().ContainSingle("AwaitingConnection saves DL-DISCONNECT Request too");
        rig.UFrames.Should().Contain(u => u.Type == UFrameType.Sabm, "the fallback re-establishes at v2.0");

        // The UA enters Connected: the held request is released there and takes the link down.
        s.PostEvent(new UaReceived(Ax25Frame.Ua(rig.Ctx.Local, rig.Ctx.Remote, finalBit: true)));
        s.CurrentState.Should().Be("AwaitingRelease");
        s.HeldInputs.Should().BeEmpty();
        rig.UFrames.Should().Contain(u => u.Type == UFrameType.Disc);
        rig.Unhandled.Should().BeEmpty();
    }
}
