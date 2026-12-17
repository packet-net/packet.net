using System.Reflection;
using AwesomeAssertions;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>
/// The shells keep every public member the OFDM-FM package has offered, so a program built against it (pdn-soundmodem 0.118 against 0.57.0) still links. The members are listed literally.
/// </summary>
public class ShellSurfaceTests
{
    private const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static void Has(Type type, MemberTypes kind, params string[] names)
    {
        foreach (string name in names)
        {
            type.GetMember(name, kind, Public).Should().NotBeEmpty($"{type.Name}.{name} ({kind}) is part of the 0.57.0 surface");
        }
    }

    [Fact]
    public void Every_member_pdn_soundmodem_0_118_uses_is_still_there()
    {
        Type transport = typeof(OfdmFmAx25Transport);
        transport.GetConstructor([typeof(OfdmFmFramePort), typeof(IPacketModem), typeof(TimeProvider)]).Should().NotBeNull();
        Has(transport, MemberTypes.Event, "AdviceChanged", "BurstFinished", "BusyChanged", "Refused", "Warning");
        Has(transport, MemberTypes.Field, "DecodeLimit");
        Has(transport, MemberTypes.Method, "AdviceFor", "Changed", "Describe", "DisposeAsync", "ReceiveAsync", "SendAsync", "SendAwaitingCompletionAsync");
        Has(transport, MemberTypes.Property, "AtRest", "Busy", "FramesConsumed", "Idle");

        Type port = typeof(OfdmFmFramePort);
        Has(port, MemberTypes.Event, "FrameReceived", "NonAx25Counted");
        Has(port, MemberTypes.Method, "Attach", "Dispose", "Plan", "SetIdentity", "TransmitReporting");
        Has(port, MemberTypes.Property, "Callsign", "NonAx25Datagrams", "OrdinaryWaiting", "Outstanding");

        typeof(OfdmFmNoIdentityException).GetConstructor([typeof(string)]).Should().NotBeNull();
        typeof(OfdmFmNoIdentityException).IsAssignableTo(typeof(InvalidOperationException)).Should().BeTrue();
    }
}
