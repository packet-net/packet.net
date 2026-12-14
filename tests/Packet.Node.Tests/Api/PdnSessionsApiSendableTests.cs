using AwesomeAssertions;
using Packet.Node.Api;
using Xunit;

namespace Packet.Node.Tests.Api;

/// <summary>
/// Which sessions <c>POST /sessions/{id}/send</c> carries data for (AX.25 2.3, figure C4.2): an up
/// link, and a link the data link is re-establishing itself, where the table queues the data. A
/// Layer 3 dial that is not yet confirmed drops it, so the send is refused with 409.
/// </summary>
public sealed class PdnSessionsApiSendableTests
{
    [Theory]
    [InlineData("Connected", true)]
    [InlineData("Connected", false)]
    [InlineData("TimerRecovery", true)]
    [InlineData("AwaitingConnection", false)]
    [InlineData("AwaitingV22Connection", false)]
    public void Sends_are_carried(string state, bool layer3Initiated)
        => PdnSessionsApi.IsSendable(state, layer3Initiated).Should().BeTrue();

    [Theory]
    [InlineData("AwaitingConnection", true)]
    [InlineData("AwaitingV22Connection", true)]
    [InlineData("AwaitingRelease", false)]
    [InlineData("Disconnected", false)]
    public void Sends_are_refused(string state, bool layer3Initiated)
        => PdnSessionsApi.IsSendable(state, layer3Initiated).Should().BeFalse();
}
