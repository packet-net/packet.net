using System.Reflection;
using AwesomeAssertions;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>
/// The shells keep every public member the OFDM-FM package has offered, with its full signature, so a program built against it (pdn-soundmodem 0.118 against 0.57.0) still links. The members are listed literally.
/// </summary>
public class ShellSurfaceTests
{
    private const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static string Name(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } inner)
        {
            return Name(inner) + "?";
        }

        if (type.IsGenericType)
        {
            Type[] arguments = type.GetGenericArguments();
            if (type.FullName!.StartsWith("System.ValueTuple", StringComparison.Ordinal))
            {
                return "(" + string.Join(", ", arguments.Select(Name)) + ")";
            }

            return type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", arguments.Select(Name)) + ">";
        }

        if (type.IsArray)
        {
            return Name(type.GetElementType()!) + "[]";
        }

        return type.Name;
    }

    private static string Kind(bool isStatic) => isStatic ? "static" : "instance";

    private static IEnumerable<string> Signatures(Type type)
    {
        foreach (ConstructorInfo constructor in type.GetConstructors(Public))
        {
            yield return $"instance ctor({string.Join(", ", constructor.GetParameters().Select(p => Name(p.ParameterType)))})";
        }

        foreach (FieldInfo field in type.GetFields(Public))
        {
            yield return $"{Kind(field.IsStatic)} field {Name(field.FieldType)} {field.Name}{(field.IsInitOnly ? " readonly" : string.Empty)}";
        }

        foreach (PropertyInfo property in type.GetProperties(Public))
        {
            string accessors = (property.GetMethod is { IsPublic: true } ? " get" : string.Empty) + (property.SetMethod is { IsPublic: true } ? " set" : string.Empty);
            bool isStatic = (property.GetMethod ?? property.SetMethod)!.IsStatic;
            yield return $"{Kind(isStatic)} property {Name(property.PropertyType)} {property.Name} {{{accessors} }}";
        }

        foreach (EventInfo declared in type.GetEvents(Public))
        {
            yield return $"{Kind(declared.AddMethod!.IsStatic)} event {Name(declared.EventHandlerType!)} {declared.Name}";
        }

        foreach (MethodInfo method in type.GetMethods(Public).Where(m => !m.IsSpecialName))
        {
            yield return $"{Kind(method.IsStatic)} method {Name(method.ReturnType)} {method.Name}({string.Join(", ", method.GetParameters().Select(p => Name(p.ParameterType)))})";
        }
    }

    [Fact]
    public void Every_member_pdn_soundmodem_0_118_uses_is_still_there()
    {
        string[] transport =
        [
            "instance ctor(OfdmFmFramePort, IPacketModem, TimeProvider)",
            "static field TimeSpan DecodeLimit readonly",
            "instance property Boolean AtRest { get }",
            "instance property Boolean Busy { get }",
            "instance property Boolean Idle { get }",
            "instance property Int64 FramesConsumed { get }",
        ];
        transport = [.. transport,
            "instance event Action<LinkAdvice> AdviceChanged",
            "instance event Action<LinkBurstFinished> BurstFinished",
            "instance event Action BusyChanged",
            "instance event Action<String> Refused",
            "instance event Action<String> Warning",
            "instance method LinkAdvice? AdviceFor(String)",
            "instance method Task Changed()",
            "instance method String Describe()",
            "instance method ValueTask DisposeAsync()",
            "instance method IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken)",
            "instance method Task SendAsync(ReadOnlyMemory<Byte>, CancellationToken)",
            "instance method Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<Byte>, TimeSpan?, CancellationToken)"];
        Signatures(typeof(OfdmFmAx25Transport)).Should().BeEquivalentTo(transport, "nothing is added or changed in the shell's public surface");
        typeof(OfdmFmAx25Transport).IsAssignableTo(typeof(ITxCompletionTransport)).Should().BeTrue();
        typeof(OfdmFmAx25Transport).IsAssignableTo(typeof(ILinkAdvisor)).Should().BeTrue();
        typeof(OfdmFmAx25Transport).IsAssignableTo(typeof(IAsyncDisposable)).Should().BeTrue();

        string[] port =
        [
            "static method OfdmFmFramePort Attach(IPacketModem)",
            "static method (LinkAddress, LinkAddress, SendPriority)? Plan(Byte[])",
            "instance method IdentityResult SetIdentity(String)",
            "instance method Task<TransmittedEvent?> TransmitReporting(Byte[])",
            "instance method Void Dispose()",
            "instance property String Callsign { get }",
            "instance property Int64 NonAx25Datagrams { get }",
            "instance property Int32 OrdinaryWaiting { get }",
            "instance property Int32 Outstanding { get }",
            "instance event Action<Byte[]> FrameReceived",
            "instance event Action NonAx25Counted",
        ];
        Signatures(typeof(OfdmFmFramePort)).Should().BeEquivalentTo(port);
        typeof(OfdmFmFramePort).IsAssignableTo(typeof(IDisposable)).Should().BeTrue();

        Signatures(typeof(OfdmFmNoIdentityException)).Should().BeEquivalentTo(["instance ctor(String)"]);
        typeof(OfdmFmNoIdentityException).IsAssignableTo(typeof(InvalidOperationException)).Should().BeTrue();
    }
}
