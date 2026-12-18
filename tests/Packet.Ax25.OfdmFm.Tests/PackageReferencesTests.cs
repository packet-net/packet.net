using AwesomeAssertions;
using Packet.Ax25.OfdmFm;

namespace Packet.Ax25.OfdmFm.Tests;

public class PackageReferencesTests
{
    [Fact]
    public void The_Package_References_No_SoundModem_Assembly()
    {
        string[] referenced = typeof(OfdmFmLinkTuning).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name ?? "")
            .ToArray();

        referenced.Should().NotContain(
            name => name.Contains("pdn-soundmodem", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Packet.SoundModem", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void No_SoundModem_Package_Is_In_The_Dependency_Graph()
    {
        // GetReferencedAssemblies lists only assemblies whose types are used; a PackageReference with no use still ships as a
        // dependency. The tests reference no sound modem package, so any entry in the deps file comes from the library.
        string deps = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Packet.Ax25.OfdmFm.Tests.deps.json"));

        deps.Should().NotContainEquivalentOf("pdn-soundmodem").And.NotContainEquivalentOf("Packet.SoundModem");
    }
}
