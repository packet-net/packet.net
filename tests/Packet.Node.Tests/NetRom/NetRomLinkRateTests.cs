using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.NetRom.Routing;
using Packet.NetRom.Transport;
using Packet.NetRom.Wire;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.NetRom;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.Node.Tests.NetRom;

/// <summary>
/// NET/ROM told the link's rate (plan-962 A7): a level 4 circuit whose first hop is on a port
/// with an <see cref="ILinkRateSource"/> keeps its retransmit timeout at or above that
/// neighbour's T1, and the routing snapshot shows the rate each way beside the neighbour. A port
/// with no source behaves exactly as before - the fixed five seconds and null rates.
/// </summary>
/// <remarks>
/// A real <see cref="NetRomService"/> and a real <see cref="Ax25Listener"/> on a fake clock. The
/// neighbour is learned the honest way, by a NODES broadcast arriving on the port; the inbound
/// circuit then arrives through the service's interlink dispatch seam, and the circuit's own
/// datagrams are captured by the interlink send seam, so the retransmission count is exact.
/// </remarks>
[Trait("Category", "Node")]
public sealed class NetRomLinkRateTests
{
    private const string Port = "vhf";

    private static readonly Callsign Me = new("GB7AAA", 0);
    private static readonly Callsign Neighbour = new("GB7RDG", 0);
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The modem's upper reply wait in the fake figures, seconds.</summary>
    private const double ReplyWait = 3.0;

    private sealed class FakeRateSource : ILinkRateSource
    {
        private readonly ConcurrentDictionary<string, LinkRate> rates = new(StringComparer.Ordinal);

        public event Action<string>? Changed;

        public void Set(string callsign, LinkRate rate)
        {
            rates[callsign] = rate;
            Changed?.Invoke(callsign);
        }

        public LinkRate? RateFor(string callsign)
            => rates.TryGetValue(callsign, out LinkRate rate) ? rate : null;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Ax25Listener _listener;
        private readonly IAx25Transport _far;
        private readonly List<NetRomPacket> _sent = [];

        public Harness(bool withRateSource)
        {
            (IAx25Transport near, IAx25Transport far) = InMemoryRadio.CreatePair();
            _far = far;
            _listener = new Ax25Listener(
                near,
                new Ax25ListenerOptions { MyCall = Me, N2 = TestAx25Timing.StationN2 },
                Clock);
            Service = new NetRomService(
                new NetRomConfig { Enabled = true, Connect = true },
                Clock,
                NullLogger<NetRomService>.Instance);
            Service.AttachPort(Port, Me, _listener, rateSource: withRateSource ? Rates : null);
            Service.interlinkSendSinkForTest = (_, bytes) =>
            {
                if (NetRomPacket.TryParse(bytes, out NetRomPacket? packet))
                {
                    lock (_sent)
                    {
                        _sent.Add(packet);
                    }
                }

                return true;
            };
        }

        public FakeTimeProvider Clock { get; } = new(T0);

        public NetRomService Service { get; }

        public FakeRateSource Rates { get; } = new();

        public int InformationCount
        {
            get
            {
                lock (_sent)
                {
                    return _sent.Count(p => p.Transport.Opcode == NetRomOpcode.Information);
                }
            }
        }

        /// <summary>Start the listener and teach the routing table that the neighbour is directly
        /// heard on the port, by sending a NODES broadcast from it.</summary>
        public async Task StartAsync()
        {
            await _listener.StartAsync();
            byte[] info = NodesBroadcastBuilder.Build(
                "RDGBPQ",
                [new NodesBroadcastBuilder.Entry(Neighbour, "RDG", Me, 200)])[0];
            Ax25Frame nodes = Ax25Frame.Ui(
                new Callsign("NODES", 0), Neighbour, info, Ax25Frame.PidNetRom, isCommand: true);
            await _far.SendAsync(nodes.ToBytes());
            await Wait.ForAsync(
                () => Service.Snapshot().Neighbours.Any(n => n.Neighbour == Neighbour && n.PortId == Port),
                "the neighbour is learned on the port");
        }

        /// <summary>An inbound level 4 Connect Request from the neighbour, accepted by the
        /// service, returning the live circuit.</summary>
        public NetRomCircuit ConnectInbound()
        {
            NetRomCircuit? circuit = null;
            Service.Circuits!.IncomingCircuit += (_, e) => circuit = e.Circuit;
            var request = new NetRomPacket
            {
                Network = new NetRomNetworkHeader { Origin = Neighbour, Destination = Me, TimeToLive = 25 },
                Transport = new NetRomTransportHeader
                {
                    CircuitIndex = 1,
                    CircuitId = 2,
                    TxSequence = 0,
                    RxSequence = 0,
                    Opcode = NetRomOpcode.ConnectRequest,
                    Flags = NetRomTransportFlags.None,
                },
                Payload = ConnectRequestInfo.Build(4, Neighbour, Neighbour),
            };

            Service.IngestInterlinkForTest(Port, Neighbour, request.ToBytes());

            circuit.Should().NotBeNull("the connect request minted a circuit");
            circuit!.State.Should().Be(NetRomCircuitState.Connected);
            return circuit;
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await _listener.DisposeAsync();
            await _far.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(250.0)]
    [InlineData(30_000.0)]
    public async Task A_circuit_on_a_measured_link_does_not_retransmit_before_the_neighbours_T1(double rate)
    {
        await using var rig = new Harness(withRateSource: true);
        rig.Rates.Set(Neighbour.ToString(), new LinkRate(rate, rate, ReplyWait));
        await rig.StartAsync();
        NetRomCircuit circuit = rig.ConnectInbound();

        TimeSpan t1 = LinkTuner.Timer(ReplyWait, rate);
        t1.Should().BeGreaterThan(TimeSpan.FromSeconds(5),
            "the fixed level 4 timeout is the figure this test has to beat");
        circuit.RetransmitTimeout.Should().Be(t1, "the first hop's T1 holds the level 4 timer up");

        int before = rig.InformationCount;
        circuit.Send("hello"u8.ToArray());
        rig.InformationCount.Should().Be(before + 1, "the frame goes once");

        rig.Clock.Advance(t1 - TimeSpan.FromMilliseconds(100));
        rig.Service.Circuits!.Tick();
        rig.InformationCount.Should().Be(before + 1, "nothing is retransmitted before the neighbour's T1");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Service.Circuits!.Tick();
        rig.InformationCount.Should().Be(before + 2, "the retransmission comes at the neighbour's T1");
    }

    [Fact]
    public async Task The_snapshot_shows_the_rate_each_way_beside_the_neighbour()
    {
        await using var rig = new Harness(withRateSource: true);
        rig.Rates.Set(Neighbour.ToString(), new LinkRate(30_000, 21_000, ReplyWait));
        await rig.StartAsync();

        NetRomNeighbour row = rig.Service.Snapshot().Neighbours
            .Should().ContainSingle(n => n.Neighbour == Neighbour).Subject;
        row.PortId.Should().Be(Port);
        row.RateOutBitsPerSecond.Should().Be(30_000);
        row.RateBackBitsPerSecond.Should().Be(21_000);
    }

    [Fact]
    public async Task A_rate_change_retimes_a_live_circuit()
    {
        await using var rig = new Harness(withRateSource: true);
        rig.Rates.Set(Neighbour.ToString(), new LinkRate(30_000, 30_000, ReplyWait));
        await rig.StartAsync();
        NetRomCircuit circuit = rig.ConnectInbound();
        circuit.RetransmitTimeout.Should().Be(LinkTuner.Timer(ReplyWait, 30_000));

        rig.Rates.Set(Neighbour.ToString(), new LinkRate(250, 250, ReplyWait));

        circuit.RetransmitTimeout.Should().Be(LinkTuner.Timer(ReplyWait, 250),
            "the modem's change event retimes the live circuit, not just the next one");
    }

    [Fact]
    public async Task A_port_without_a_rate_source_keeps_the_fixed_timeout_and_a_bare_snapshot()
    {
        await using var rig = new Harness(withRateSource: false);
        await rig.StartAsync();
        NetRomCircuit circuit = rig.ConnectInbound();

        circuit.RetransmitTimeout.Should().Be(TimeSpan.FromSeconds(5),
            "no source: exactly NetRomCircuitOptions' fixed figure");

        int before = rig.InformationCount;
        circuit.Send("hello"u8.ToArray());

        rig.Clock.Advance(TimeSpan.FromSeconds(4.9));
        rig.Service.Circuits!.Tick();
        rig.InformationCount.Should().Be(before + 1, "nothing before the fixed 5 s");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Service.Circuits!.Tick();
        rig.InformationCount.Should().Be(before + 2, "the fixed 5 s still governs the circuit");

        NetRomNeighbour row = rig.Service.Snapshot().Neighbours
            .Should().ContainSingle(n => n.Neighbour == Neighbour).Subject;
        row.RateOutBitsPerSecond.Should().BeNull("no source, no rate");
        row.RateBackBitsPerSecond.Should().BeNull();
    }
}
