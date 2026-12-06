using Microsoft.Extensions.Time.Testing;
using Packet.Core;
using Packet.NetRom.Transport;
using Packet.NetRom.Wire;

namespace Packet.NetRom.Tests.Transport;

/// <summary>
/// The per-circuit level 4 retransmit timeout (plan-962 A7): it starts at the options' figure,
/// and raising it stretches a connect or disconnect deadline that is already running, so a link
/// learned slower mid-dial is waited for rather than retransmitted over at the old figure.
/// </summary>
public sealed class NetRomCircuitTimeoutTests
{
    private static readonly Callsign LocalNode = new("GB7AAA", 0);
    private static readonly Callsign RemoteNode = new("GB7RDG", 0);
    private static readonly Callsign User = new("M0LTE", 0);

    private static NetRomCircuit Circuit(
        FakeTimeProvider clock, List<NetRomPacket> sent, TimeSpan? timeout = null) =>
        new(1, 1, LocalNode, RemoteNode,
            new NetRomCircuitOptions { RetransmitTimeout = timeout ?? TimeSpan.FromSeconds(5) }, clock)
        {
            SendPacket = sent.Add,
        };

    [Fact]
    public void The_timeout_starts_at_the_options_figure()
    {
        var clock = new FakeTimeProvider();
        Circuit(clock, [], TimeSpan.FromSeconds(7)).RetransmitTimeout.Should().Be(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public void Raising_the_timeout_stretches_a_connect_deadline_already_running()
    {
        var clock = new FakeTimeProvider();
        var sent = new List<NetRomPacket>();
        NetRomCircuit circuit = Circuit(clock, sent);

        circuit.Connect(User);   // arms the connect retransmit timer at 5 s
        sent.Count(p => p.Transport.Opcode == NetRomOpcode.ConnectRequest).Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(2));
        circuit.RetransmitTimeout = TimeSpan.FromSeconds(16);

        clock.Advance(TimeSpan.FromSeconds(4));   // 6 s after the arm: past 5 s, inside 16 s
        circuit.Tick();
        sent.Count(p => p.Transport.Opcode == NetRomOpcode.ConnectRequest)
            .Should().Be(1, "the raised timeout stretched the running connect deadline");

        clock.Advance(TimeSpan.FromSeconds(11));  // 17 s after the arm
        circuit.Tick();
        sent.Count(p => p.Transport.Opcode == NetRomOpcode.ConnectRequest)
            .Should().Be(2, "the retransmission comes at the new figure");
    }

    [Fact]
    public void A_lower_timeout_is_refused_while_a_frame_sent_under_the_higher_one_is_outstanding()
    {
        var h = new CircuitPairHarness();
        h.AutoAcceptOnB();
        var a = h.OpenFromA();
        a.Circuit.Connect(User);
        h.Pump();
        a.Connected.Should().BeTrue();

        // The frame is lost on the wire, so it stays unacknowledged at A.
        h.DropNextAToB();
        a.Circuit.Send("hello"u8.ToArray());
        h.Pump();

        a.Circuit.RetransmitTimeout.Should().Be(TimeSpan.FromSeconds(5));
        a.Circuit.RetransmitTimeout = TimeSpan.FromSeconds(2);
        a.Circuit.RetransmitTimeout.Should().Be(TimeSpan.FromSeconds(5),
            "the frame went out under the higher figure, so it keeps that link's deadline");

        // Once the retransmission is delivered and acknowledged, a lower figure is safe.
        h.Advance(TimeSpan.FromSeconds(5));
        a.Circuit.RetransmitTimeout = TimeSpan.FromSeconds(2);
        a.Circuit.RetransmitTimeout.Should().Be(TimeSpan.FromSeconds(2));
    }
}
