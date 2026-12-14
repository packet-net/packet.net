using AwesomeAssertions;
using Packet.Ax25.Session;
using Xunit;

namespace Packet.Ax25.Tests.Session.Conformance;

/// <summary>
/// AX.25 2.3 Annex C fix E (Packet.Ax25.Sdl 0.13.0, ax25spec PR #134 and #205): figures C4.2 and
/// C4.6 save DL-DISCONNECT Request while a connect is outstanding. A saved input is held in
/// arrival order and is dispatched, as a fresh input, when a state that does not save it is
/// entered (ax25sdl docs/explorer.md, pinned semantic 19). Where the request used to be lost,
/// the link now comes up and goes down again, or the failed connect is answered by a
/// DL-DISCONNECT confirm.
/// </summary>
public sealed class SavedInputConformanceTests
{
    // The upward signals that tell the story of a dial and its release, in order.
    private static List<Type> Story(TwoStationHarness.Endpoint e) => e.Signals
        .Select(s => s.GetType())
        .Where(t => t == typeof(DataLinkConnectConfirm)
            || t == typeof(DataLinkDisconnectConfirm)
            || t == typeof(DataLinkDisconnectIndication))
        .ToList();

    [Theory]
    [InlineData(false, "AwaitingConnection")]
    [InlineData(true, "AwaitingV22Connection")]
    public void A_disconnect_asked_for_while_dialling_is_held_then_sent_once_the_link_is_up(bool extended, string dialState)
    {
        var h = TwoStationHarness.Build(extended: extended);
        h.CheckAfterEachStep = false;

        h.A.Session.PostEvent(new DlConnectRequest());
        h.A.Session.PostEvent(new DlDisconnectRequest());

        h.A.State.Should().Be(dialState, "the request is held, not acted on");
        h.A.Session.HeldInputs.Should().ContainSingle().Which.Should().BeOfType<DlDisconnectRequest>();

        h.Settle();

        h.A.State.Should().Be("Disconnected");
        h.B.State.Should().Be("Disconnected");
        h.A.Session.HeldInputs.Should().BeEmpty();
        h.B.ReceivedFromPeer.Select(f => f.FrameType)
            .Where(t => t is Ax25FrameType.Sabm or Ax25FrameType.Sabme or Ax25FrameType.Disc)
            .Should().Equal(extended ? Ax25FrameType.Sabme : Ax25FrameType.Sabm, Ax25FrameType.Disc);
        Story(h.A).Should().Equal(typeof(DataLinkConnectConfirm), typeof(DataLinkDisconnectConfirm));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_disconnect_asked_for_while_dialling_is_confirmed_from_Disconnected_when_the_dial_fails(bool extended)
    {
        var h = TwoStationHarness.Build(extended: extended, n2: 2);
        h.CheckAfterEachStep = false;
        h.Link.Drop = _ => true;   // nobody answers

        h.A.Session.PostEvent(new DlConnectRequest());
        h.A.Session.PostEvent(new DlDisconnectRequest());
        h.A.Session.HeldInputs.Should().ContainSingle();

        for (var i = 0; i < 40 && h.A.State != "Disconnected"; i++)
        {
            h.AdvanceT1();
        }

        h.A.State.Should().Be("Disconnected", "the dial gave up");
        h.A.Session.HeldInputs.Should().BeEmpty("Disconnected consumed the request");
        Story(h.A).Should().Equal(typeof(DataLinkDisconnectIndication), typeof(DataLinkDisconnectConfirm));
    }

    [Fact]
    public void A_refused_dial_with_a_held_disconnect_ends_with_the_indication_then_the_confirm()
    {
        var h = TwoStationHarness.Build();
        h.CheckAfterEachStep = false;
        h.Link.Drop = _ => true;

        h.A.Session.PostEvent(new DlConnectRequest());
        h.A.Session.PostEvent(new DlDisconnectRequest());
        h.InjectFrameBytes(h.A, Ax25Frame.Dm(h.A.Context.Local, h.A.Context.Remote, finalBit: true).ToBytes());

        h.A.State.Should().Be("Disconnected");
        Story(h.A).Should().Equal(typeof(DataLinkDisconnectIndication), typeof(DataLinkDisconnectConfirm));
    }

    [Fact]
    public void A_disconnect_then_a_connect_while_dialling_brings_the_link_up_and_straight_down_again()
    {
        // ax25sdl pinned semantic 19 (d): the figure's DL-CONNECT arm leaves the held disconnect
        // alone, so first in, first out: up (DL-CONNECT confirm), then DISC.
        var h = TwoStationHarness.Build();
        h.CheckAfterEachStep = false;

        h.A.Session.PostEvent(new DlConnectRequest());
        h.A.Session.PostEvent(new DlDisconnectRequest());
        h.A.Session.PostEvent(new DlConnectRequest());
        h.A.Session.HeldInputs.Should().ContainSingle().Which.Should().BeOfType<DlDisconnectRequest>();

        h.Settle();

        h.A.State.Should().Be("Disconnected");
        h.B.State.Should().Be("Disconnected");
        Story(h.A).Should().Equal(typeof(DataLinkConnectConfirm), typeof(DataLinkDisconnectConfirm));
    }

    [Fact]
    public void Two_held_requests_are_released_in_arrival_order_and_both_dispatched()
    {
        var h = TwoStationHarness.Build();
        h.CheckAfterEachStep = false;
        h.A.Session.PostEvent(new DlConnectRequest());
        h.A.Session.PostEvent(new DlDisconnectRequest());
        h.A.Session.PostEvent(new DlDisconnectRequest());
        h.A.Session.HeldInputs.Should().HaveCount(2);

        var fired = new List<string>();
        h.A.Session.TransitionFired += (_, spec) => fired.Add($"{spec.From}:{spec.On}");
        h.Settle();

        h.A.Session.HeldInputs.Should().BeEmpty();
        h.A.State.Should().Be("Disconnected");
        fired.Where(f => f.EndsWith(":DLDISCONNECTRequest", StringComparison.Ordinal))
            .Should().Equal("Connected:DLDISCONNECTRequest", "AwaitingRelease:DLDISCONNECTRequest");
    }
}
