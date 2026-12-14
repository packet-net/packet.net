using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Packet.Ax25.Tests.Session.Tables;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// End-to-end smoke test for figc4.4 (Connected): drives every committed
/// transition in <see cref="DataLink_Connected"/> through
/// <see cref="Ax25Session"/> with a recording dispatcher and stubbed decision
/// predicates, asserting each lands on its declared next state with its declared
/// action sequence in order. Data-driven off the live table via
/// <see cref="DataLinkSmokeHarness"/>, so a transition added or renamed upstream
/// auto-appears here rather than slipping past a hand-maintained list.
/// </summary>
/// <remarks>
/// figc4.4 is the densest data-link page; its <c>I_received</c> column carries
/// long compound guards spelling out the full receive-path decision tree. The
/// harness derives a satisfying assignment from each transition's own guard and
/// asserts a unique match, so a guard that isn't mutually exclusive with its
/// siblings surfaces as a collision.
/// </remarks>
public class DataLinkConnectedSmokeTests
{
    public static IEnumerable<object[]> AllTransitions() =>
        Enumerable.Range(0, Ax25TableSurface.DataLinkStates.Single(s => s.State == "Connected").Transitions.Count)
            .Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(AllTransitions))]
    public void Transition_Fires_As_Declared(int armIndex) =>
        DataLinkSmokeHarness.AssertTransitionFiresAsDeclared(TableArm.At("Connected", armIndex));
}
