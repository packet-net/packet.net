using AwesomeAssertions;
using Packet.Ax25.OfdmFm;

namespace Packet.Ax25.OfdmFm.Tests;

public class PackageReferencesTests
{
    [Fact]
    public void The_Package_References_No_SoundModem_Assembly()
    {
        string[] referenced = typeof(Ax25Hops).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name ?? "")
            .ToArray();

        referenced.Should().NotContain(
            name => name.Contains("pdn-soundmodem", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Packet.SoundModem", StringComparison.OrdinalIgnoreCase));
    }
}
