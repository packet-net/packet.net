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
using Packet.Ax25.OfdmFm;

namespace Packet.Node.Tests.NetRom;

/// <summary>
/// NET/ROM told the link's rate (plan-962 A7): a level 4 circuit whose first hop is on a port
/// with an <see cref="ILinkRateSource"/> keeps its retransmit timeout at or above that
/// neighbour's T1, and the routing snapshot shows the rate each way beside the neighbour. A port
/// with no source behaves exactly as before - the fixed five seconds and null rates.
/// </summary>
/// <remarks>
/// A real <see cref="NetRomService"/> and real <see cref="Ax25Listener"/>s on a fake clock. The
/// neighbours are learned the honest way, by NODES broadcasts arriving on the ports; the inbound
/// circuit then arrives through the service's interlink dispatch seam, and the circuit's own
/// datagrams are captured by the interlink send seam, so both the retransmission count and the
/// hop each datagram left by are exact.
/// </remarks>
[Trait("Category", "Node")]
public sealed class NetRomLinkRateTests
{
    private const string Vhf = "vhf";
    private const string Uhf = "uhf";

    private static readonly Callsign Me = new("GB7AAA", 0);
    private static readonly Callsign Neighbour = new("GB7RDG", 0);
    private static readonly Callsign Far = new("GB7SOT", 0);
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

        public TimeSpan? LinkTimerFor(string callsign)
            => RateFor(callsign) is { ReplyWaitUpperSeconds: > 0, RateBackBitsPerSecond: > 0 } rate
                ? M0LTE.OfdmFm.Hosting.LinkTuner.Timer(rate.ReplyWaitUpperSeconds.Value, rate.RateBackBitsPerSecond, OfdmFmLinkTuning.FrameBytes)
                : null;
    }

    private sealed record PortRig(
        string Id, FakeRateSource Rates, Ax25Listener Listener, IAx25Transport Far);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Dictionary<string, PortRig> _ports = new(StringComparer.Ordinal);
        private readonly List<(NeighbourKey Key, NetRomPacket Packet)> _sent = [];

        public Harness(params (string Id, bool WithRateSource, int? Quality)[] ports)
        {
            Service = new NetRomService(
                new NetRomConfig { Enabled = true, Connect = true },
                Clock,
                NullLogger<NetRomService>.Instance);
            Service.interlinkSendSinkForTest = (key, bytes) =>
            {
                if (NetRomPacket.TryParse(bytes, out NetRomPacket? packet))
                {
                    lock (_sent)
                    {
                        _sent.Add((key, packet));
                    }
                }

                return true;
            };

            foreach ((string id, bool withSource, int? quality) in ports)
            {
                (IAx25Transport near, IAx25Transport far) = InMemoryRadio.CreatePair();
                var listener = new Ax25Listener(
                    near,
                    new Ax25ListenerOptions { MyCall = Me, N2 = TestAx25Timing.StationN2 },
                    Clock);
                var rates = new FakeRateSource();
                Service.AttachPort(
                    id, Me, listener, neighbourQuality: quality, rateSource: withSource ? rates : null);
                _ports[id] = new PortRig(id, rates, listener, far);
            }
        }

        public FakeTimeProvider Clock { get; } = new(T0);

        public NetRomService Service { get; }

        public FakeRateSource Rates(string portId) => _ports[portId].Rates;

        public int InformationCount(byte sequence)
        {
            lock (_sent)
            {
                return _sent.Count(s => s.Packet.Transport.Opcode == NetRomOpcode.Information
                    && s.Packet.Transport.TxSequence == sequence);
            }
        }

        public IReadOnlyList<(NeighbourKey Key, NetRomPacket Packet)> Sent
        {
            get
            {
                lock (_sent)
                {
                    return [.. _sent];
                }
            }
        }

        public async Task StartAsync()
        {
            foreach (PortRig port in _ports.Values)
            {
                await port.Listener.StartAsync();
            }
        }

        /// <summary>A NODES broadcast from <paramref name="from"/> arriving on <paramref name="portId"/>,
        /// which teaches the table that adjacency and whatever the entries advertise.</summary>
        public async Task HearNodesAsync(
            string portId, Callsign from, params NodesBroadcastBuilder.Entry[] entries)
        {
            byte[] info = NodesBroadcastBuilder.Build("RDGBPQ", entries)[0];
            Ax25Frame frame = Ax25Frame.Ui(
                new Callsign("NODES", 0), from, info, Ax25Frame.PidNetRom, isCommand: true);
            await _ports[portId].Far.SendAsync(frame.ToBytes());
            await Wait.ForAsync(
                () => Service.Snapshot().Neighbours.Any(n => n.Neighbour == from && n.PortId == portId),
                "the neighbour is learned on the port");
        }

        /// <summary>An inbound level 4 Connect Request from <paramref name="origin"/> arriving
        /// from <paramref name="from"/> on <paramref name="portId"/>, accepted by the service,
        /// returning the live circuit.</summary>
        public NetRomCircuit ConnectInbound(Callsign origin, string portId, Callsign from)
        {
            NetRomCircuit? circuit = null;
            Service.Circuits!.IncomingCircuit += (_, e) => circuit = e.Circuit;
            var request = new NetRomPacket
            {
                Network = new NetRomNetworkHeader { Origin = origin, Destination = Me, TimeToLive = 25 },
                Transport = new NetRomTransportHeader
                {
                    CircuitIndex = 1,
                    CircuitId = 2,
                    TxSequence = 0,
                    RxSequence = 0,
                    Opcode = NetRomOpcode.ConnectRequest,
                    Flags = NetRomTransportFlags.None,
                },
                Payload = ConnectRequestInfo.Build(4, origin, origin),
            };

            Service.IngestInterlinkForTest(portId, from, request.ToBytes());

            circuit.Should().NotBeNull("the connect request minted a circuit");
            circuit!.State.Should().Be(NetRomCircuitState.Connected);
            return circuit;
        }

        /// <summary>A datagram from the peer to the circuit, arriving on <paramref name="portId"/>,
        /// carrying the circuit's own index/id as a real peer's would.</summary>
        public void ReceiveFrom(
            NetRomCircuit circuit, Callsign from, string portId, NetRomOpcode opcode, byte txSequence = 0)
        {
            var packet = new NetRomPacket
            {
                Network = new NetRomNetworkHeader { Origin = from, Destination = Me, TimeToLive = 25 },
                Transport = new NetRomTransportHeader
                {
                    CircuitIndex = circuit.LocalIndex,
                    CircuitId = circuit.LocalId,
                    TxSequence = txSequence,
                    RxSequence = 0,
                    Opcode = opcode,
                    Flags = NetRomTransportFlags.None,
                },
            };
            Service.IngestInterlinkForTest(portId, from, packet.ToBytes());
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            foreach (PortRig port in _ports.Values)
            {
                await port.Listener.DisposeAsync();
                await port.Far.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(250.0)]
    [InlineData(30_000.0)]
    public async Task A_circuit_on_a_measured_link_does_not_retransmit_before_the_neighbours_T1(double rate)
    {
        await using var rig = new Harness((Vhf, true, null));
        rig.Rates(Vhf).Set(Neighbour.ToString(), new LinkRate(rate, rate, ReplyWait));
        await rig.StartAsync();
        await rig.HearNodesAsync(Vhf, Neighbour, new NodesBroadcastBuilder.Entry(Neighbour, "RDG", Me, 200));

        NetRomCircuit circuit = rig.ConnectInbound(Neighbour, Vhf, Neighbour);

        TimeSpan t1 = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(ReplyWait, rate, OfdmFmLinkTuning.FrameBytes);
        t1.Should().BeGreaterThan(TimeSpan.FromSeconds(5),
            "the fixed level 4 timeout is the figure this test has to beat");
        circuit.RetransmitTimeout.Should().Be(t1, "the first hop's T1 holds the level 4 timer up");

        circuit.Send("hello"u8.ToArray());
        rig.InformationCount(0).Should().Be(1, "the frame goes once");

        rig.Clock.Advance(t1 - TimeSpan.FromMilliseconds(100));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(1, "nothing is retransmitted before the neighbour's T1");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(2, "the retransmission comes at the neighbour's T1");
    }

    [Fact]
    public async Task An_inbound_circuit_two_hops_away_times_from_the_neighbour_it_arrived_from()
    {
        await using var rig = new Harness((Vhf, true, null));
        rig.Rates(Vhf).Set(Neighbour.ToString(), new LinkRate(250, 250, ReplyWait));
        await rig.StartAsync();

        // The far node is a destination reachable via the adjacent neighbour, and nothing has
        // measured the far node itself: only the first hop's link is known.
        await rig.HearNodesAsync(
            Vhf, Neighbour, new NodesBroadcastBuilder.Entry(Far, "SOT", Neighbour, 200));

        NetRomCircuit circuit = rig.ConnectInbound(Far, Vhf, Neighbour);

        circuit.RemoteNode.Should().Be(Far, "the circuit ends at the far node");
        TimeSpan t1 = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(ReplyWait, 250, OfdmFmLinkTuning.FrameBytes);
        circuit.RetransmitTimeout.Should().Be(t1,
            "the timer follows the neighbour the Connect Request arrived from, not the far node in its L3 header");
        rig.Rates(Vhf).RateFor(Far.ToString()).Should().BeNull("nothing measured the far node");

        circuit.Send("hello"u8.ToArray());

        rig.Clock.Advance(t1 - TimeSpan.FromMilliseconds(100));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(1, "nothing is retransmitted before the first hop's T1");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(2, "the retransmission comes at the first hop's T1");
    }

    [Fact]
    public async Task A_reroute_onto_a_slower_link_raises_the_running_timer()
    {
        await using var rig = new Harness((Vhf, true, 200), (Uhf, true, 100));
        rig.Rates(Vhf).Set(Neighbour.ToString(), new LinkRate(30_000, 30_000, ReplyWait));
        rig.Rates(Uhf).Set(Neighbour.ToString(), new LinkRate(250, 250, ReplyWait));
        await rig.StartAsync();
        await rig.HearNodesAsync(Vhf, Neighbour);
        await rig.HearNodesAsync(Uhf, Neighbour);

        NetRomCircuit circuit = rig.ConnectInbound(Neighbour, Vhf, Neighbour);
        TimeSpan fast = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(ReplyWait, 30_000, OfdmFmLinkTuning.FrameBytes);
        circuit.RetransmitTimeout.Should().Be(fast, "the vhf adjacency is the better one, so it is the first hop");

        // The uhf adjacency becomes the better one: the next datagram leaves by it, and the timer
        // must follow the slow link rather than keep the fast one.
        rig.Service.UpdatePortQuality(Uhf, neighbourQuality: 250);
        await rig.HearNodesAsync(Uhf, Neighbour);
        await Wait.ForAsync(
            () => rig.Service.Snapshot().Neighbours.Any(n => n.PortId == Uhf && n.PathQuality == 250),
            "the uhf adjacency's quality is refreshed");

        circuit.Send("hello"u8.ToArray());

        rig.Sent[^1].Key.Should().Be(new NeighbourKey(Uhf, Neighbour), "the reroute put the datagram on uhf");
        TimeSpan slow = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(ReplyWait, 250, OfdmFmLinkTuning.FrameBytes);
        slow.Should().BeGreaterThan(fast);
        circuit.RetransmitTimeout.Should().Be(slow, "the timer follows the hop the last send used");
    }

    [Fact]
    public async Task A_faster_hop_does_not_shorten_the_timer_under_a_frame_already_on_the_slow_link()
    {
        await using var rig = new Harness((Vhf, true, 200), (Uhf, true, 100));
        rig.Rates(Vhf).Set(Neighbour.ToString(), new LinkRate(250, 250, ReplyWait));
        rig.Rates(Uhf).Set(Neighbour.ToString(), new LinkRate(30_000, 30_000, ReplyWait));
        await rig.StartAsync();
        await rig.HearNodesAsync(Vhf, Neighbour);
        await rig.HearNodesAsync(Uhf, Neighbour);

        NetRomCircuit circuit = rig.ConnectInbound(Neighbour, Vhf, Neighbour);
        TimeSpan slow = M0LTE.OfdmFm.Hosting.LinkTuner.Timer(ReplyWait, 250, OfdmFmLinkTuning.FrameBytes);
        circuit.RetransmitTimeout.Should().Be(slow);

        // A frame goes on the slow link and stays unacknowledged.
        circuit.Send("hello"u8.ToArray());
        rig.InformationCount(0).Should().Be(1);

        // The route moves to the fast link, and the peer's data is acknowledged over it: that
        // ack re-times the circuit, but must not pull the outstanding frame's deadline in.
        rig.Service.UpdatePortQuality(Uhf, neighbourQuality: 250);
        await rig.HearNodesAsync(Uhf, Neighbour);
        await Wait.ForAsync(
            () => rig.Service.Snapshot().Neighbours.Any(n => n.PortId == Uhf && n.PathQuality == 250),
            "the uhf adjacency's quality is refreshed");

        rig.ReceiveFrom(circuit, Neighbour, Uhf, NetRomOpcode.Information);
        rig.Sent[^1].Key.Should().Be(new NeighbourKey(Uhf, Neighbour), "the ack left by the fast hop");
        rig.Sent[^1].Packet.Transport.Opcode.Should().Be(NetRomOpcode.InformationAcknowledge);

        rig.Clock.Advance(slow - TimeSpan.FromMilliseconds(100));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(1,
            "the frame sent on the slow link is not retransmitted before that link's T1");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(2, "it is retransmitted at the slow link's T1");
    }

    [Fact]
    public async Task A_datagram_from_a_closed_circuit_does_not_re_add_its_hop_entry()
    {
        await using var rig = new Harness((Vhf, true, null));
        await rig.StartAsync();
        await rig.HearNodesAsync(Vhf, Neighbour);
        NetRomCircuit circuit = rig.ConnectInbound(Neighbour, Vhf, Neighbour);
        rig.Service.TrackedCircuitCountForTest.Should().Be(1);

        rig.ReceiveFrom(circuit, Neighbour, Vhf, NetRomOpcode.DisconnectRequest);
        circuit.State.Should().Be(NetRomCircuitState.Disconnected);
        rig.Service.TrackedCircuitCountForTest.Should().Be(0, "a closed circuit's entry leaves with it");

        // A late flush through the circuit's own sink must not resurrect the entry: the Closed
        // handler has already run, so nothing would ever remove it again.
        circuit.SendPacket!(new NetRomPacket
        {
            Network = new NetRomNetworkHeader { Origin = Me, Destination = Neighbour, TimeToLive = 25 },
            Transport = new NetRomTransportHeader
            {
                CircuitIndex = circuit.LocalIndex,
                CircuitId = circuit.LocalId,
                TxSequence = 0,
                RxSequence = 0,
                Opcode = NetRomOpcode.Information,
                Flags = NetRomTransportFlags.None,
            },
        });

        rig.Service.TrackedCircuitCountForTest.Should().Be(0, "the closed circuit's entry is not re-added");
    }

    [Fact]
    public async Task The_snapshot_shows_the_rate_each_way_beside_the_neighbour()
    {
        await using var rig = new Harness((Vhf, true, null));
        rig.Rates(Vhf).Set(Neighbour.ToString(), new LinkRate(30_000, 21_000, ReplyWait));
        await rig.StartAsync();
        await rig.HearNodesAsync(Vhf, Neighbour);

        NetRomNeighbour row = rig.Service.Snapshot().Neighbours
            .Should().ContainSingle(n => n.Neighbour == Neighbour).Subject;
        row.PortId.Should().Be(Vhf);
        row.RateOutBitsPerSecond.Should().Be(30_000);
        row.RateBackBitsPerSecond.Should().Be(21_000);
    }

    [Fact]
    public async Task A_rate_change_retimes_a_live_circuit()
    {
        await using var rig = new Harness((Vhf, true, null));
        rig.Rates(Vhf).Set(Neighbour.ToString(), new LinkRate(30_000, 30_000, ReplyWait));
        await rig.StartAsync();
        await rig.HearNodesAsync(Vhf, Neighbour);
        NetRomCircuit circuit = rig.ConnectInbound(Neighbour, Vhf, Neighbour);
        circuit.RetransmitTimeout.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Timer(ReplyWait, 30_000, OfdmFmLinkTuning.FrameBytes));

        rig.Rates(Vhf).Set(Neighbour.ToString(), new LinkRate(250, 250, ReplyWait));

        circuit.RetransmitTimeout.Should().Be(M0LTE.OfdmFm.Hosting.LinkTuner.Timer(ReplyWait, 250, OfdmFmLinkTuning.FrameBytes),
            "the modem's change event retimes the live circuit, not just the next one");
    }

    [Fact]
    public async Task A_port_without_a_rate_source_keeps_the_fixed_timeout_and_a_bare_snapshot()
    {
        await using var rig = new Harness((Vhf, false, null));
        await rig.StartAsync();
        await rig.HearNodesAsync(Vhf, Neighbour);
        NetRomCircuit circuit = rig.ConnectInbound(Neighbour, Vhf, Neighbour);

        circuit.RetransmitTimeout.Should().Be(TimeSpan.FromSeconds(5),
            "no source: exactly NetRomCircuitOptions' fixed figure");

        circuit.Send("hello"u8.ToArray());

        rig.Clock.Advance(TimeSpan.FromSeconds(4.9));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(1, "nothing before the fixed 5 s");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Service.Circuits!.Tick();
        rig.InformationCount(0).Should().Be(2, "the fixed 5 s still governs the circuit");

        NetRomNeighbour row = rig.Service.Snapshot().Neighbours
            .Should().ContainSingle(n => n.Neighbour == Neighbour).Subject;
        row.RateOutBitsPerSecond.Should().BeNull("no source, no rate");
        row.RateBackBitsPerSecond.Should().BeNull();
    }
}
