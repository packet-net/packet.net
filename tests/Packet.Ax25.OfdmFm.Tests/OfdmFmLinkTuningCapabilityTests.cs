using AwesomeAssertions;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>The tuning is made only for a modem that states a measured link, reply waits and exact transmitted reports, and a configured link state is never taken as a measurement.</summary>
public class OfdmFmLinkTuningCapabilityTests
{
    private static readonly LinkAddress Peer = LinkAddress.FromAscii("M0XYZ-1");

    public static TheoryData<string, ModemCapabilities> Unsuitable => new()
    {
        { "Adaptive", ModemCapabilities.AdaptiveModem with { Adaptive = false } },
        { "ReplyWait", ModemCapabilities.AdaptiveModem with { ReplyWait = false } },
        { "ExactTransmitted", ModemCapabilities.AdaptiveModem with { ExactTransmitted = false } },
    };

    [Fact]
    public void A_tuning_is_made_for_a_modem_with_link_state_reply_waits_and_exact_reports()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem };

        using OfdmFmLinkTuning? tuning = OfdmFmLinkTuning.TryCreate(modem);

        tuning.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(Unsuitable))]
    public void A_tuning_is_made_only_for_a_modem_with_link_state_reply_waits_and_exact_reports(string missing, ModemCapabilities capabilities)
    {
        var modem = new FakePacketModem { Capabilities = capabilities };

        OfdmFmLinkTuning.TryCreate(modem).Should().BeNull($"the modem does not state {missing}");

        Action make = () => _ = new OfdmFmLinkTuning(modem);
        make.Should().Throw<ArgumentException>().WithMessage("the modem does not state Adaptive, ReplyWait and ExactTransmitted*");
    }

    [Fact]
    public void A_configured_link_state_is_never_stored()
    {
        var configured = new LinkStateEvent(Peer, true, 2, 2400.0, 2400.0, 150, LinkKnowledge.Configured, 1.5, false, 100, 0.2, 0.4, Packet.ModemHost.LinkPathState.Up);
        var measured = configured with { Knowledge = LinkKnowledge.OwnEstimate };
        var modem = new FakePacketModem { SnapshotResult = [configured] };
        using var tuning = new OfdmFmLinkTuning(modem);

        tuning.LinkStateFor("M0XYZ-1").Should().BeNull("a configured answer in the modem's list is not a measurement");
        modem.RaiseLinkState(configured);
        tuning.LinkStateFor("M0XYZ-1").Should().BeNull("nor is one raised later");

        modem.RaiseLinkState(measured);
        tuning.LinkStateFor("M0XYZ-1").Should().Be(measured);

        modem.RaiseLinkState(configured);
        tuning.LinkStateFor("M0XYZ-1").Should().Be(measured, "a configured answer does not replace what was measured");
    }
}
