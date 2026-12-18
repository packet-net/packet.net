using AwesomeAssertions;
using Packet.Ax25.OfdmFm;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>The package has shrunk to the link tuning and its T1 expiry facts; the forwarding shells are gone.</summary>
public class PublicTypesTests
{
    [Fact]
    public void The_assembly_exposes_only_OfdmFmLinkTuning_and_T1ExpiryFacts()
    {
        string[] publicTypes = typeof(OfdmFmLinkTuning).Assembly.GetExportedTypes()
            .Select(type => type.Name)
            .Order()
            .ToArray();

        publicTypes.Should().Equal(nameof(OfdmFmLinkTuning), nameof(T1ExpiryFacts));
    }
}
