using AwesomeAssertions;
using Packet.Ax25.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

public class PackageReferencesTests
{
    private static bool IsForbidden(string name) =>
        name.Contains("pdn-soundmodem", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Packet.SoundModem", StringComparison.OrdinalIgnoreCase)
        || name.Contains("OfdmFm", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void The_Package_References_No_SoundModem_Or_OfdmFm_Assembly()
    {
        string[] referenced = typeof(Ax25Hops).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name ?? "")
            .ToArray();

        referenced.Should().NotContain(name => IsForbidden(name));
    }

    [Fact]
    public void No_SoundModem_Or_OfdmFm_Package_Is_In_The_Dependency_Graph()
    {
        // GetReferencedAssemblies lists only assemblies whose types are used; a PackageReference with no use still ships as a
        // dependency. The tests reference no sound modem package, so any entry in the deps file comes from the library.
        string deps = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Packet.Ax25.ModemHost.Tests.deps.json"));

        deps.Should().NotContainEquivalentOf("pdn-soundmodem").And.NotContainEquivalentOf("Packet.SoundModem")
            .And.NotContainEquivalentOf("OfdmFm");
    }
}
