using Microsoft.Extensions.Logging.Abstractions;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Core;
using Packet.Ax25.Transport;
using Packet.NetRom.Wire;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Console;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.NetRom;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Integration;

/// <summary>
/// End-to-end NET/ROM L3+L4 over the in-memory radio bus, mirroring the AX.25
/// conformance <c>TwoStationHarness</c> idea at the node-host level: two real
/// nodes - each a <see cref="PortSupervisor"/> + <see cref="NetRomService"/> on a
/// shared software-RF channel - exchange NODES routing broadcasts (L3 origination),
/// and a user connects to node A and is routed by <c>connect &lt;alias&gt;</c>
/// across a NET/ROM L4 circuit to node B's prompt (interlink + circuit + bridge).
/// </summary>
/// <remarks>
/// Real-time over the async bus (the <see cref="Wait"/> idiom) because the AX.25
/// listener pumps are inherently real-time; the deterministic FakeTimeProvider path
/// for the L4 transport + NODES exchange lives in <c>Packet.NetRom.Tests</c>
/// (<c>CircuitPairHarness</c> / <c>NodesExchangeTests</c>).
/// </remarks>
[Trait("Category", "Node")]
public sealed class NetRomL3L4IntegrationTests
{
    private static readonly Callsign ANodeCall = new("GB7AAA", 0);
    private static readonly Callsign BNodeCall = new("GB7BBB", 0);
    private static readonly Callsign CNodeCall = new("GB7CCC", 0);
    private static readonly Callsign DNodeCall = new("GB7DDD", 0);
    private static readonly Callsign UserCall = new("M0LTE", 7);

    private static NodeConfig NodeConfig(Callsign call, string alias) => new()
    {
        Identity = new Identity { Callsign = call.ToString(), Alias = alias },
        NetRom = new NetRomConfig
        {
            Enabled = true,
            Broadcast = true,
            Connect = true,
            // Fast retransmit so a circuit settles inside the test budget.
            TransportTimeoutSeconds = 2,
        },
        Ports =
        [
            new PortConfig
            {
                Id = "p1",
                Enabled = true,
                Transport = new KissTcpTransport { Host = call.Base, Port = 1 },
                Ax25 = new Ax25PortParams { N2 = TestAx25Timing.NodeN2 },
                NodesBroadcast = true,   // NODES go out only on a port that opts in (#929)
            },
        ],
    };

    private sealed record Node(PortSupervisor Supervisor, NetRomService NetRom) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Dispose NET/ROM first (its DisposeAsync DISCs interlinks while the
            // supervisor's listeners are still alive - mirrors NodeHostedService).
            await NetRom.DisposeAsync();
            await Supervisor.DisposeAsync();
        }
    }

    private static async Task<Node> StartNodeAsync(SharedRadioBus bus, Callsign call, string alias)
    {
        var modem = bus.Attach();
        var netRom = new NetRomService(NodeConfig(call, alias).NetRom, TimeProvider.System, NullLogger<NetRomService>.Instance, nodeAlias: alias);
        var config = new TestConfigProvider(NodeConfig(call, alias));
        var factory = new FakeTransportFactory().Provide($"kiss-tcp:{call.Base}:1", modem);
        var supervisor = new PortSupervisor(config, factory, TimeProvider.System, NullLoggerFactory.Instance, netRom);
        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Contains("p1"), $"{alias} port p1 should come up");
        return new Node(supervisor, netRom);
    }

    /// <summary>
    /// Start a node with one or more ports, each on a different software-RF channel -
    /// so a node can <b>bridge</b> two channels (the transit topology). Each port maps
    /// to a distinct transport endpoint (<c>kiss-tcp:{base}:{port}</c>) backed by the
    /// supplied modem.
    /// </summary>
    private static Task<Node> StartBridgeNodeAsync(
        Callsign call, string alias, params (string PortId, int Port, IAx25Transport Modem)[] ports)
        => StartBridgeNodeAsync(call, alias, [.. ports.Select(p => (p.PortId, p.Port, p.Modem, (int?)null))]);

    /// <summary>
    /// As above, but each port may declare its own NET/ROM <c>QUALITY</c> (BPQ's per-port
    /// <c>QUALITY</c>) - the knob that makes one band genuinely better than another, and so the
    /// only way to test that the better port wins for a station audible on both.
    /// </summary>
    private static async Task<Node> StartBridgeNodeAsync(
        Callsign call, string alias, (string PortId, int Port, IAx25Transport Modem, int? Quality)[] ports)
    {
        var nodeConfig = new NodeConfig
        {
            Identity = new Identity { Callsign = call.ToString(), Alias = alias },
            NetRom = new NetRomConfig
            {
                Enabled = true,
                Broadcast = true,
                Connect = true,   // Forward defaults on under Connect - the transit role
                TransportTimeoutSeconds = 2,
            },
            Ports = [.. ports.Select(p => new PortConfig
            {
                Id = p.PortId,
                Enabled = true,
                Transport = new KissTcpTransport { Host = call.Base, Port = p.Port },
                Ax25 = new Ax25PortParams { N2 = TestAx25Timing.NodeN2 },
                NodesBroadcast = true,   // NODES go out only on a port that opts in (#929)
                NetRomQuality = p.Quality,
            })],
        };

        var netRom = new NetRomService(nodeConfig.NetRom, TimeProvider.System, NullLogger<NetRomService>.Instance, nodeAlias: alias);
        var config = new TestConfigProvider(nodeConfig);
        var factory = new FakeTransportFactory();
        foreach (var p in ports)
        {
            factory.Provide($"kiss-tcp:{call.Base}:{p.Port}", p.Modem);
        }
        var supervisor = new PortSupervisor(config, factory, TimeProvider.System, NullLoggerFactory.Instance, netRom);
        await supervisor.StartAsync();
        foreach (var p in ports)
        {
            await Wait.ForAsync(() => supervisor.RunningPortIds.Contains(p.PortId), $"{alias} port {p.PortId} should come up");
        }
        return new Node(supervisor, netRom);
    }

    /// <summary>
    /// C070: the reconcile preview promises identity.alias applies live, but the alias in
    /// our own NODES broadcast was captured at construction and no plan arm restarted
    /// anything for an alias-only edit, so the new name never reached the air until the
    /// process restarted. With NodeAliasSource wired to the live config, the very next
    /// broadcast carries it and the neighbour can route to the new name.
    /// </summary>
    [Fact]
    public async Task An_alias_edit_reaches_the_next_NODES_broadcast_without_a_restart()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");
        var generous = TimeSpan.FromSeconds(60);

        a.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination("ANODE") is not null,
            "node B should learn node A under its original name", generous);

        // The config edit: identity.alias changes, nothing restarts. (Six chars max: the
        // NET/ROM alias field on the wire is six bytes, so a longer name is truncated.)
        var liveAlias = "ANODE";
        a.NetRom.NodeAliasSource = () => liveAlias;
        liveAlias = "RDG";

        a.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination("RDG") is not null,
            "the next broadcast must carry the edited alias, with no node restart", generous);
    }

    /// <summary>
    /// #727 item 7: CLEARING identity.alias reaches the air too. C070's fix read the live
    /// source as <c>NodeAliasSource?.Invoke() ?? nodeAlias</c>, which applies the coalesce to
    /// the RESULT rather than to the presence of the delegate - so a wired source returning
    /// null (the operator deleted the alias, expecting the callsign base) silently reinstated
    /// the value captured at construction, and every later NODES broadcast still advertised
    /// the old name until the process restarted, while the reconcile preview claimed the edit
    /// had applied live.
    /// </summary>
    [Fact]
    public async Task Clearing_the_alias_falls_back_to_the_callsign_base_in_the_next_broadcast()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");
        var generous = TimeSpan.FromSeconds(60);

        a.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination("ANODE") is not null,
            "node B should learn node A under its original name", generous);

        // The config edit: identity.alias is emptied. A wired source is authoritative,
        // including when it says "no alias".
        a.NetRom.NodeAliasSource = () => null;

        a.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination(ANodeCall.Base) is not null,
            "the next broadcast must advertise the callsign base once the alias is cleared", generous);
    }

    [Fact]
    public async Task Two_nodes_exchange_NODES_and_a_user_routes_across_an_L4_circuit_to_the_distant_node()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");

        // L3 origination: each node broadcasts its NODES; the other hears it and
        // learns it as a neighbour. (Broadcast is driven directly here rather than
        // waiting on the real-time NODESINTERVAL timer.)
        var generous = TimeSpan.FromSeconds(60);
        a.NetRom.BroadcastNodes();
        b.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("BNODE") is not null,
            "node A should hear node B's NODES broadcast and learn it as a destination", generous);
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination("ANODE") is not null,
            "node B should hear node A's NODES broadcast", generous);

        // A user dials in to node A over the air and reaches A's prompt.
        await using var user = new RemoteStation(bus.Attach(), UserCall);
        await user.StartAsync();
        await user.ConnectAsync(ANodeCall);
        await Wait.ForAsync(() => user.Saw("ANODE"), "node A's banner should arrive");

        // The headline: the user types `C BNODE` (B's alias). Node A resolves it in
        // the routing table → opens an interlink to B → originates an L4 circuit →
        // B accepts + bridges its console → the user reaches NODE B's prompt.
        // Generous budget (reused from above): this step chains several real-time
        // AX.25 handshakes (user dial-in, the A→B interlink) plus the L4 circuit +
        // relay over the async bus, so it does more real-time work than the simpler
        // console tests and needs more headroom under CI cross-assembly scheduling
        // load (the #47 rationale).
        user.SendLine("C BNODE");
        await Wait.ForAsync(() => user.Saw("BNODE") && user.Saw("Connected"),
            "the user should be routed across a NET/ROM L4 circuit to node B's prompt", generous);

        // Prove data flows over the circuit end-to-end: run a command on node B
        // through the relayed circuit and see B's reply come back.
        user.SendLine("I");
        await Wait.ForAsync(() => user.Saw("Software: Packet.NET"),
            "an Info command runs on node B over the L4 circuit and the reply relays back", generous);

        // The interlink + circuit are live on both nodes.
        a.NetRom.Circuits!.Circuits.Should().NotBeEmpty("node A holds the originating circuit");
        await Wait.ForAsync(() => b.NetRom.Circuits!.Circuits.Count > 0, "node B holds the accepted circuit");
    }

    [Fact]
    public async Task An_opt_in_app_alias_is_advertised_in_NODES_and_a_neighbour_learns_it()
    {
        // Slice 3 (docs/app-packages.md § Application packet identity): node A sets an app
        // NET/ROM advert (alias RDGBBS → the app's resolved callsign GB7AAA-7, via A). When A
        // broadcasts NODES, neighbour B should learn RDGBBS as a routable destination pointing
        // at the app callsign - composing with A's own node-self advert. (Absent advert = the
        // default, exercised by every other broadcast test in this file: none learns an app alias.)
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");

        var appCall = new Callsign(ANodeCall.Base, 7);
        a.NetRom.AppAdvertSource = () =>
            [new NodesBroadcastBuilder.Entry(appCall, "RDGBBS", ANodeCall, Quality: 255)];

        var generous = TimeSpan.FromSeconds(60);
        a.NetRom.BroadcastNodes();

        await Wait.ForAsync(
            () => b.NetRom.Snapshot().ResolveDestination("RDGBBS") is { } d && d.Destination.Equals(appCall),
            "neighbour B should learn the app alias RDGBBS → the app callsign from A's NODES advert",
            generous);

        // A node that set NO app advert never floods an app alias (the off-by-default contract):
        // B advertises only its own identity, so A never learns RDGBBS from B.
        b.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("BNODE") is not null,
            "A hears B's node-self advert", generous);
        a.NetRom.Snapshot().ResolveDestination("RDGBBS").Should().BeNull(
            "B set no app advert, so the alias is never on the mesh from B");
    }

    /// <summary>
    /// packet.net#931: a circuit addressed to an app's advertised callsign ends at the node that
    /// advertises it and reaches the app through the same registration an inbound AX.25 connect
    /// to that callsign uses. A user on B types <c>C RDGBBS</c> and lands in A's app, which sees
    /// the user's callsign as its peer.
    /// </summary>
    [Fact]
    public async Task A_circuit_to_an_advertised_app_alias_lands_in_the_app()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");

        var appCall = new Callsign(ANodeCall.Base, 7);
        a.NetRom.AppAdvertSource = () =>
            [new NodesBroadcastBuilder.Entry(appCall, "RDGBBS", ANodeCall, Quality: 255)];

        var appPeer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = a.Supervisor.RegisterAppCallsign(appCall, null, async (connection, port) =>
        {
            appPeer.TrySetResult(connection.PeerId);
            await connection.WriteAsync("Welcome to the test BBS\r"u8.ToArray());
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var chunk = await connection.ReadAsync();
                    if (chunk.IsEmpty)
                    {
                        break;
                    }
                    var line = System.Text.Encoding.ASCII.GetString(chunk.Span).Trim();
                    await connection.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"BBS heard {line}\r"));
                }
            });
        });

        var generous = TimeSpan.FromSeconds(60);
        a.NetRom.BroadcastNodes();
        b.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination("RDGBBS") is not null,
            "B learns the app alias from A's NODES", generous);
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("BNODE") is not null,
            "A learns B, so it can route its replies", generous);

        await using var user = new RemoteStation(bus.Attach(), UserCall);
        await user.StartAsync();
        await user.ConnectAsync(BNodeCall);
        await Wait.ForAsync(() => user.Saw("BNODE"), "node B's banner should arrive");

        user.SendLine("C RDGBBS");
        await Wait.ForAsync(() => user.Saw("Welcome to the test BBS"),
            "the circuit to the app alias should land in A's app, not A's node prompt", generous);
        (await appPeer.Task.WaitAsync(generous)).Should().Be(UserCall.ToString(), "the app sees the user who dialled");

        user.SendLine("hello");
        await Wait.ForAsync(() => user.Saw("BBS heard hello"), "data flows both ways over the app circuit", generous);

        var accepted = a.NetRom.Circuits!.Circuits.Should().ContainSingle().Subject;
        accepted.LocalNode.Should().Be(appCall, "A's end of the circuit identifies as the app");
        b.NetRom.Circuits!.Circuits.Should().ContainSingle().Which.RemoteNode.Should().Be(appCall);
    }

    /// <summary>
    /// packet.net#931: an advertised app alias whose app is not running is refused the way
    /// LinBPQ refuses a connect to an unavailable application (a Connect Acknowledge with the
    /// choke bit), so the caller is told at once and keeps their session.
    /// </summary>
    [Fact]
    public async Task A_circuit_to_an_advertised_app_alias_whose_app_is_stopped_is_refused()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");

        // Advertised, but no app has bound the callsign.
        var appCall = new Callsign(ANodeCall.Base, 7);
        a.NetRom.AppAdvertSource = () =>
            [new NodesBroadcastBuilder.Entry(appCall, "RDGBBS", ANodeCall, Quality: 255)];

        var generous = TimeSpan.FromSeconds(60);
        a.NetRom.BroadcastNodes();
        b.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination("RDGBBS") is not null,
            "B learns the app alias from A's NODES", generous);
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("BNODE") is not null,
            "A learns B, so it can route its refusal", generous);

        await using var user = new RemoteStation(bus.Attach(), UserCall);
        await user.StartAsync();
        await user.ConnectAsync(BNodeCall);
        await Wait.ForAsync(() => user.Saw("BNODE"), "node B's banner should arrive");

        user.SendLine("C RDGBBS");
        await Wait.ForAsync(() => user.Saw("refused"),
            "the stopped app's alias answers with a refusal, not a timeout or A's node prompt", generous);
        user.CurrentState.Should().Be("Connected", "a refusal must not drop the user's session");
        a.NetRom.Circuits!.Circuits.Should().BeEmpty("the refused circuit is not kept");
    }

    /// <summary>
    /// packet.net#939: an app whose alias is at quality 0 is not advertised but its callsign is
    /// still this node's, as LinBPQ's L4Code.c accepts a circuit for any APPLCALL whatever its
    /// quality. B learned the alias from an earlier broadcast (before the owner set quality 0),
    /// the way a neighbour can know it another way; a circuit to it lands in the app when the app
    /// is running and is refused, not forwarded, when it is stopped.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_circuit_to_a_quality_0_app_callsign_still_ends_at_the_app(bool appRunning)
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");

        var appCall = new Callsign(ANodeCall.Base, 9);
        byte quality = 255;
        a.NetRom.AppAdvertSource = () =>
            [new NodesBroadcastBuilder.Entry(appCall, "RDGTEL", ANodeCall, Quality: quality)];

        var generous = TimeSpan.FromSeconds(60);
        a.NetRom.BroadcastNodes();
        b.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => b.NetRom.Snapshot().ResolveDestination("RDGTEL") is not null,
            "B learns the alias while it is still advertised", generous);
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("BNODE") is not null,
            "A learns B, so it can route its replies", generous);

        // The owner sets quality 0; the reconcile refresh runs. B still holds its route.
        quality = 0;
        a.NetRom.RefreshLocalAppCalls();

        using var registration = appRunning
            ? a.Supervisor.RegisterAppCallsign(appCall, null, async (connection, port) =>
                await connection.WriteAsync("Welcome to TELSTAR\r"u8.ToArray()))
            : null;

        await using var user = new RemoteStation(bus.Attach(), UserCall);
        await user.StartAsync();
        await user.ConnectAsync(BNodeCall);
        await Wait.ForAsync(() => user.Saw("BNODE"), "node B's banner should arrive");

        user.SendLine("C RDGTEL");
        if (appRunning)
        {
            await Wait.ForAsync(() => user.Saw("Welcome to TELSTAR"),
                "the circuit to the quality 0 app's callsign lands in the app", generous);
            a.NetRom.Circuits!.Circuits.Should().ContainSingle().Which.LocalNode.Should().Be(appCall);
        }
        else
        {
            await Wait.ForAsync(() => user.Saw("refused"),
                "a stopped quality 0 app is refused at A, not forwarded on", generous);
            user.CurrentState.Should().Be("Connected", "a refusal must not drop the user's session");
            a.NetRom.Circuits!.Circuits.Should().BeEmpty();
        }
    }

    /// <summary>
    /// packet.net#939 with #954: a quality 0 app alias is still one of our app callsigns, so an
    /// echo of it in a neighbour's NODES teaches no route to it even with the app not attached.
    /// </summary>
    [Fact]
    public async Task A_neighbour_echoing_a_quality_0_app_call_teaches_no_route_to_it()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");

        var appCall = new Callsign(ANodeCall.Base, 9);
        a.NetRom.AppAdvertSource = () =>
            [new NodesBroadcastBuilder.Entry(appCall, "RDGTEL", ANodeCall, Quality: 0)];
        a.NetRom.RefreshLocalAppCalls();

        await SendNodesAsync(bus, BNodeCall, "BNODE",
            new NodesBroadcastBuilder.Entry(appCall, "RDGTEL", CNodeCall, Quality: 200),
            new NodesBroadcastBuilder.Entry(CNodeCall, "CNODE", CNodeCall, Quality: 200));

        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("CNODE") is not null,
            "A learns the ordinary destination in B's NODES", TimeSpan.FromSeconds(30));
        a.NetRom.Snapshot().Destinations.Should().NotContain(d => d.Destination == appCall,
            "a quality 0 app callsign is still ours, so no route to it is learned");
    }

    /// <summary>
    /// packet.net#954: a neighbour that echoes one of our app callsigns back in its NODES (here
    /// via a third node, which the best-neighbour loop guard does not catch) teaches us no route
    /// to it, as LinBPQ skips its APPLCALLs. Covers both an advertised app alias and a callsign an
    /// app is attached to without advertising it; the rest of the broadcast is learned as usual.
    /// </summary>
    [Fact]
    public async Task A_neighbour_echoing_our_app_call_back_in_NODES_teaches_no_route_to_it()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");

        var advertisedApp = new Callsign(ANodeCall.Base, 7);
        var attachedApp = new Callsign(ANodeCall.Base, 8);
        a.NetRom.AppAdvertSource = () =>
            [new NodesBroadcastBuilder.Entry(advertisedApp, "RDGBBS", ANodeCall, Quality: 255)];
        using var registration = a.Supervisor.RegisterAppCallsign(attachedApp, null, (_, _) => Task.CompletedTask);
        // What NodeHostedService does once the app wiring is in place. No broadcast has gone out
        // yet, so this is the only thing that has read the adverts (the restart window).
        a.NetRom.RefreshLocalAppCalls();

        await SendNodesAsync(bus, BNodeCall, "BNODE",
            new NodesBroadcastBuilder.Entry(advertisedApp, "RDGBBS", CNodeCall, Quality: 200),
            new NodesBroadcastBuilder.Entry(attachedApp, "RDGCHT", CNodeCall, Quality: 200),
            new NodesBroadcastBuilder.Entry(CNodeCall, "CNODE", CNodeCall, Quality: 200));

        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("CNODE") is not null,
            "A learns the ordinary destination in B's NODES", TimeSpan.FromSeconds(30));
        var snapshot = a.NetRom.Snapshot();
        snapshot.Destinations.Should().NotContain(d => d.Destination == advertisedApp,
            "a route to our own advertised app callsign is never learned");
        snapshot.Destinations.Should().NotContain(d => d.Destination == attachedApp,
            "nor to a callsign one of our apps is attached to");
    }

    /// <summary>
    /// packet.net#954: a route to a callsign learned before it was one of our app callsigns (a
    /// route restored from the store at start-up, or an app enabled later) is dropped by the
    /// refresh that runs when the apps are wired and after a config reconcile, and an echo
    /// heard after that is not learned.
    /// </summary>
    [Fact]
    public async Task Refreshing_the_app_callsigns_drops_a_route_already_held_to_one()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        var appCall = new Callsign(ANodeCall.Base, 7);
        var echo = new NodesBroadcastBuilder.Entry(appCall, "RDGBBS", CNodeCall, Quality: 200);
        var other = new NodesBroadcastBuilder.Entry(CNodeCall, "CNODE", CNodeCall, Quality: 200);

        // Not an app call yet, so it is an ordinary destination.
        await SendNodesAsync(bus, BNodeCall, "BNODE", echo, other);
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("RDGBBS") is not null,
            "before the app is enabled the call is learned like any other", TimeSpan.FromSeconds(30));

        // The app is enabled with that alias; the reconcile refresh drops the held route.
        a.NetRom.AppAdvertSource = () =>
            [new NodesBroadcastBuilder.Entry(appCall, "RDGBBS", ANodeCall, Quality: 255)];
        a.NetRom.RefreshLocalAppCalls();
        a.NetRom.Snapshot().Destinations.Should().NotContain(d => d.Destination == appCall,
            "the refresh drops a route to a call that is now one of our apps");
        a.NetRom.Snapshot().ResolveDestination("CNODE").Should().NotBeNull("other routes are untouched");

        // A later echo is not learned again.
        await SendNodesAsync(bus, BNodeCall, "BNODE", echo, new NodesBroadcastBuilder.Entry(DNodeCall, "DNODE", DNodeCall, Quality: 200));
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("DNODE") is not null,
            "A hears B's second broadcast", TimeSpan.FromSeconds(30));
        a.NetRom.Snapshot().Destinations.Should().NotContain(d => d.Destination == appCall);
    }

    /// <summary>
    /// packet.net#954: an app advert source that throws (package discovery failing) reads as "no
    /// app callsigns". NODES are still learned and our own broadcast still goes out.
    /// </summary>
    [Fact]
    public async Task A_throwing_app_advert_source_does_not_stop_NODES_ingest_or_broadcast()
    {
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        a.NetRom.AppAdvertSource = () => throw new InvalidOperationException("package discovery failed");
        var refresh = () => a.NetRom.RefreshLocalAppCalls();
        refresh.Should().NotThrow("a failed advert read means no app callsigns, not a fault");

        await SendNodesAsync(bus, BNodeCall, "BNODE",
            new NodesBroadcastBuilder.Entry(CNodeCall, "CNODE", CNodeCall, Quality: 200));
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("CNODE") is not null,
            "A still learns B's NODES", TimeSpan.FromSeconds(30));

        var broadcast = () => a.NetRom.BroadcastNodes();
        broadcast.Should().NotThrow("the broadcast goes out without the app adverts");
    }

    // Send one NODES broadcast onto the bus from a bare station (no node behind it).
    private static async Task SendNodesAsync(SharedRadioBus bus, Callsign from, string alias, params NodesBroadcastBuilder.Entry[] entries)
    {
        await using var listener = new Ax25Listener(bus.Attach(), new Ax25ListenerOptions { MyCall = from });
        await listener.StartAsync();
        listener.AcceptIncoming = false;
        foreach (var info in NodesBroadcastBuilder.Build(alias, entries))
        {
            await listener.SendUiAsync(new Callsign(NodesBroadcast.NodesDestination, 0), info, Packet.Ax25.Ax25Frame.PidNetRom);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transit_node_forwards_an_L4_circuit_between_two_channels_it_bridges_without_terminating_it(bool throwingAppAdvertSource)
    {
        // The transit topology: A is on channel 1, C is on channel 2, and B bridges
        // the two (a port on each). A can NOT hear C directly - it learns C only from
        // B's NODES, so A's only route to C is *via B*. When a user routes `C CNODE`
        // from A, A originates an L4 circuit whose datagrams are addressed to C; B
        // forwards them across the ch1↔ch2 bridge (the network-layer routing role)
        // without ever terminating the circuit, and C accepts it. This is the thing a
        // leaf node cannot do.
        var ch1 = new SharedRadioBus();   // A ↔ B
        var ch2 = new SharedRadioBus();   // B ↔ C

        await using var a = await StartNodeAsync(ch1, ANodeCall, "ANODE");
        await using var b = await StartBridgeNodeAsync(BNodeCall, "BNODE", ("p1", 1, ch1.Attach()), ("p2", 2, ch2.Attach()));
        await using var c = await StartNodeAsync(ch2, CNodeCall, "CNODE");
        if (throwingAppAdvertSource)
        {
            // packet.net#954: the bridge's app callsign check reads the advert source for a
            // Connect Request; a failure there means "not ours", so the circuit is still forwarded.
            b.NetRom.AppAdvertSource = () => throw new InvalidOperationException("package discovery failed");
        }

        var generous = TimeSpan.FromSeconds(60);

        // NODES propagation must settle BOTH ways so the circuit can establish and
        // its acks return: B hears A (ch1) + C (ch2) directly, then re-advertises so
        // A learns C-via-B and C learns A-via-B (neither hears the other directly).
        // (Broadcasts driven directly, not via the real-time NODESINTERVAL timer.)
        a.NetRom.BroadcastNodes();
        b.NetRom.BroadcastNodes();
        c.NetRom.BroadcastNodes();
        await Wait.ForAsync(
            () => b.NetRom.Snapshot().ResolveDestination("ANODE") is not null
               && b.NetRom.Snapshot().ResolveDestination("CNODE") is not null,
            "node B (the bridge) should hear node A on channel 1 and node C on channel 2", generous);

        b.NetRom.BroadcastNodes();   // re-advertise both ends now B knows both
        await Wait.ForAsync(
            () => a.NetRom.Snapshot().ResolveDestination("CNODE")?.BestRoute?.Neighbour.Equals(BNodeCall) == true
               && c.NetRom.Snapshot().ResolveDestination("ANODE")?.BestRoute?.Neighbour.Equals(BNodeCall) == true,
            "A learns C via B (ch1) and C learns A via B (ch2) — neither hears the other directly", generous);

        // A user dials node A and routes to C by alias.
        await using var user = new RemoteStation(ch1.Attach(), UserCall);
        await user.StartAsync();
        await user.ConnectAsync(ANodeCall);
        await Wait.ForAsync(() => user.Saw("ANODE"), "node A's banner should arrive");

        user.SendLine("C CNODE");
        await Wait.ForAsync(() => user.Saw("CNODE") && user.Saw("Connected"),
            "the user is routed across a NET/ROM L4 circuit — forwarded by B — to node C's prompt", generous);

        // Data round-trips end-to-end through the transit node.
        user.SendLine("I");
        await Wait.ForAsync(() => user.Saw("Software: Packet.NET"),
            "an Info command runs on node C over the forwarded L4 circuit and the reply relays back", generous);

        // The headline: A holds the originating circuit and C the accepted one, but
        // B holds NONE - it forwarded the circuit's datagrams as a transit node,
        // never terminating one. (B's OnInterlinkData routes a datagram addressed to
        // C onward instead of handing it to B's circuit manager.)
        a.NetRom.Circuits!.Circuits.Should().NotBeEmpty("node A holds the originating circuit");
        await Wait.ForAsync(() => c.NetRom.Circuits!.Circuits.Count > 0, "node C holds the accepted circuit", generous);
        b.NetRom.Circuits!.Circuits.Should().BeEmpty(
            "node B is a transit node — it forwarded the circuit's datagrams between its two channels without terminating one");
    }

    [Fact]
    public async Task A_remote_audible_on_two_ports_is_two_adjacencies_and_the_better_one_carries_the_circuit()
    {
        // The dual-homed backbone peer PC4 (#725) exists for. B bridges two channels; C sits on
        // BOTH of them, so B hears one callsign on two ports. B's ports declare different
        // NET/ROM QUALITY (200 on p1, 150 on p2) - which, before PC4, whichever broadcast landed
        // last simply overwrote, so the route quality (and therefore B's own NODES advert)
        // flapped, and C got exactly ONE interlink on whichever port won the race.
        var ch1 = new SharedRadioBus();
        var ch2 = new SharedRadioBus();

        await using var b = await StartBridgeNodeAsync(BNodeCall, "BNODE",
            [("p1", 1, ch1.Attach(), 200), ("p2", 2, ch2.Attach(), 150)]);
        await using var c = await StartBridgeNodeAsync(CNodeCall, "CNODE",
            [("c1", 1, ch1.Attach(), null), ("c2", 2, ch2.Attach(), null)]);

        var generous = TimeSpan.FromSeconds(60);

        // Which of C's ports accepts an interlink from B tells us which band B dialled on.
        var acceptedOn = new System.Collections.Concurrent.ConcurrentBag<string>();
        foreach (var portId in new[] { "c1", "c2" })
        {
            var port = c.Supervisor.GetPort(portId);
            port.Should().NotBeNull();
            port!.Listener.SessionAccepted += (_, e) =>
            {
                if (e.Session.Context.Remote.Equals(BNodeCall))
                {
                    acceptedOn.Add(portId);
                }
            };
        }

        c.NetRom.BroadcastNodes();
        await Wait.ForAsync(
            () => b.NetRom.Snapshot().Neighbours.Count(n => n.Neighbour.Equals(CNodeCall)) == 2,
            "B holds ONE neighbour row per port it heard C on - two adjacencies to one callsign", generous);

        var rows = b.NetRom.Snapshot().Neighbours.Where(n => n.Neighbour.Equals(CNodeCall)).ToList();
        rows.Single(n => n.PortId == "p1").PathQuality.Should().Be(200);
        rows.Single(n => n.PortId == "p2").PathQuality.Should().Be(150,
            "each adjacency keeps ITS OWN port's QUALITY - no overwrite");

        // The better port carries the circuit: the route B follows names p1, so the SABM does too.
        var destViaBest = b.NetRom.Snapshot().ResolveDestination("CNODE")!;
        destViaBest.BestRoute!.PortId.Should().Be("p1", "the higher-quality port wins route selection");
        await using (var conn = await b.NetRom.ConnectCircuitAsync(destViaBest, UserCall))
        {
            await Wait.ForAsync(() => acceptedOn.Contains("c1"),
                "the circuit leaves on p1 (channel 1), so C accepts it on c1", generous);
        }
        acceptedOn.Should().NotContain("c2", "the worse band was not dialled while the better one was up");

        // Now the better port goes away. DetachPortAsync drops that port's adjacencies and the
        // routes over them (MarkPortDown) - and nothing else: C is still audible on p2.
        await b.NetRom.DetachPortAsync("p1");

        var afterDetach = b.NetRom.Snapshot();
        afterDetach.Neighbours.Should().NotContain(n => n.PortId == "p1", "the detached port's adjacencies are gone");
        afterDetach.Neighbours.Should().ContainSingle(n => n.Neighbour.Equals(CNodeCall) && n.PortId == "p2",
            "the same station is still a neighbour on the surviving band");

        var destAfter = afterDetach.ResolveDestination("CNODE");
        destAfter.Should().NotBeNull("losing one band must not lose the destination");
        destAfter!.BestRoute!.PortId.Should().Be("p2", "routing failed over to the surviving port");

        await using (var conn2 = await b.NetRom.ConnectCircuitAsync(destAfter, UserCall))
        {
            await Wait.ForAsync(() => acceptedOn.Contains("c2"),
                "the next circuit leaves on p2 - the failover the port key exists to make possible", generous);
        }
    }

    [Fact]
    public async Task Disposing_the_service_cleanly_DISCs_its_interlink_so_the_neighbour_does_not_keep_a_half_open_link()
    {
        // Regression for the #309 interop-contamination class: the node that opens a
        // NET/ROM interlink must DISC that AX.25 session on teardown, otherwise the
        // neighbour is left with a half-open connected-mode link it keeps polling onto
        // the shared channel (which flakes timing-sensitive AX.25 tests, and on real
        // RF leaves a peer like LinBPQ holding a phantom session). Here we open an
        // interlink A→B, capture B's accepted interlink session, dispose A's
        // NetRomService, and assert B's session reaches Disconnected - i.e. A's DISC
        // crossed the wire and B tore its half down.
        var bus = new SharedRadioBus();
        var a = await StartNodeAsync(bus, ANodeCall, "ANODE");
        await using var b = await StartNodeAsync(bus, BNodeCall, "BNODE");

        // Capture the interlink session B accepts from A (remote == A's node call).
        Ax25Session? bInterlink = null;
        var bPort = b.Supervisor.GetPort("p1");
        bPort.Should().NotBeNull();
        bPort!.Listener.SessionAccepted += (_, e) =>
        {
            if (e.Session.Context.Remote.Equals(ANodeCall))
            {
                bInterlink = e.Session;
            }
        };

        var generous = TimeSpan.FromSeconds(60);
        a.NetRom.BroadcastNodes();
        b.NetRom.BroadcastNodes();
        await Wait.ForAsync(() => a.NetRom.Snapshot().ResolveDestination("BNODE") is not null,
            "node A should hear node B's NODES so it has a route to open the interlink", generous);

        // Open the interlink + L4 circuit A→B directly (no user needed for this test).
        var dest = a.NetRom.Snapshot().ResolveDestination("BNODE")!;
        await using (var conn = await a.NetRom.ConnectCircuitAsync(dest, UserCall))
        {
            await Wait.ForAsync(() => bInterlink is not null,
                "node B should accept node A's interlink AX.25 session", generous);
            bInterlink!.CurrentState.Should().Be("Connected", "the interlink AX.25 session is up on B");
        }

        // Tear node A's NET/ROM service down gracefully. This must DISC the interlink.
        await a.NetRom.DisposeAsync();
        await a.Supervisor.DisposeAsync();

        await Wait.ForAsync(() => bInterlink!.CurrentState == "Disconnected",
            "node A's DisposeAsync must DISC its interlink so B's AX.25 session returns to Disconnected (no half-open link left polling)",
            generous);
    }

    [Fact]
    public async Task Connect_to_an_unknown_alias_reports_failure_without_crashing()
    {
        var bus = new SharedRadioBus();

        // Tight AX.25 timing on this node's port so the fallback dial (NET/ROM has no
        // route → defer to a direct AX.25 dial) fails FAST instead of leaving a
        // 30 s background connect that could starve sibling tests under CI load.
        var cfg = NodeConfig(ANodeCall, "ANODE") with
        {
            Ports =
            [
                new PortConfig
                {
                    Id = "p1",
                    Enabled = true,
                    Transport = new KissTcpTransport { Host = ANodeCall.Base, Port = 1 },
                    Ax25 = new Ax25PortParams { N2 = 1, T1Ms = 200 },   // (1+1)·200 ms ≈ 0.4 s budget
                },
            ],
        };
        var modem = bus.Attach();
        var netRom = new NetRomService(cfg.NetRom, TimeProvider.System, NullLogger<NetRomService>.Instance);
        var config = new TestConfigProvider(cfg);
        var factory = new FakeTransportFactory().Provide($"kiss-tcp:{ANodeCall.Base}:1", modem);
        using var _ = netRom;
        await using var supervisor = new PortSupervisor(config, factory, TimeProvider.System, NullLoggerFactory.Instance, netRom);
        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Contains("p1"), "ANODE port p1 should come up");

        await using var user = new RemoteStation(bus.Attach(), UserCall);
        await user.StartAsync();
        await user.ConnectAsync(ANodeCall);
        await Wait.ForAsync(() => user.Saw("ANODE"), "node A's banner should arrive");

        // No route to NOWHER and no station of that callsign on the channel → the
        // connect path engages, reports, and (after the fast fallback dial fails)
        // the prompt survives. NOWHER is 6 chars so it parses as a callsign (the
        // connect-target parser caps at 6).
        user.SendLine("C NOWHER");
        await Wait.ForAsync(() => user.Saw("Connecting to NOWHER"),
            "the connect path engages and reports the attempt");
        await Wait.ForAsync(() => user.Saw("timed out") || user.Saw("failed"),
            "the routing-miss fallback dial fails (fast) and is reported");
        user.CurrentState.Should().Be("Connected", "a routing miss must not drop the user's session");
    }

    [Fact]
    public async Task A_connect_marks_a_down_next_hop_down_and_fails_over_to_the_alternate_route()
    {
        // The link-down failover signal at the connect path: a `connect <alias>`
        // whose best next-hop neighbour can't be reached marks that neighbour down
        // (dropping its routes) and re-routes to the destination's next-best route -
        // instead of failing outright or re-dialling a dead link. See
        // NetRomService.ConnectCircuitAsync + EnsureInterlinkAsync, and the routing
        // primitive NetRomRoutingTable.MarkNeighbourDown.
        var bus = new SharedRadioBus();
        await using var a = await StartNodeAsync(bus, ANodeCall, "ANODE");

        // Prime A's table with TWO routes to GB7CCC, as if it had heard NODES from
        // both neighbours: via GB7NB1 (higher quality → best) and via GB7NB2.
        var nb1 = new Callsign("GB7NB1", 0);
        var nb2 = new Callsign("GB7NB2", 0);
        IngestRoute(a.NetRom, originator: nb1, dest: CNodeCall, quality: 250);
        IngestRoute(a.NetRom, originator: nb2, dest: CNodeCall, quality: 150);

        // Both interlinks are dead: the dial hook throws immediately (deterministic -
        // no real N2 timeout). Record the dial order to prove the failover walked
        // from the best route to the alternate.
        var dialed = new List<Callsign>();
        a.NetRom.OpenInterlink = (_, neighbour, _, _) =>
        {
            dialed.Add(neighbour);
            throw new IOException($"{neighbour} did not answer");
        };

        var dest = a.NetRom.Snapshot().ResolveDestination(CNodeCall.ToString());
        dest.Should().NotBeNull();

        Func<Task> connect = async () => await a.NetRom.ConnectCircuitAsync(dest!, UserCall);
        await connect.Should().ThrowAsync<InvalidOperationException>(
            "with every next hop down, the connect exhausts its routes");

        dialed.Should().Equal([nb1, nb2],
            "the best route is tried first, then it fails over to the alternate once nb1 is marked down");
        a.NetRom.Snapshot().ResolveDestination(CNodeCall.ToString())
            .Should().BeNull("both dead next hops were marked down, so the destination has no routes left");
    }

    /// <summary>
    /// A bridge forwards a datagram between two interlinks. The tap that receives it runs inside
    /// the inbound session's Ax25Session dispatchGate, so forwarding there would take the other
    /// session's gate while holding the first; two directions doing that at once deadlock
    /// (AB-BA; the hang dump from main CI run 52399833161). Hold the outbound session's gate and
    /// prove the inbound session still discharges its signal: the forward runs off its thread.
    /// </summary>
    [Fact]
    public async Task A_bridge_forwards_off_the_inbound_session_gate()
    {
        var ch1 = new SharedRadioBus();
        var ch2 = new SharedRadioBus();
        var acceptable = TimeSpan.FromSeconds(60);

        await using var aRemote = new Ax25Listener(
            ch1.Attach(),
            new Ax25ListenerOptions { MyCall = ANodeCall, N2 = TestAx25Timing.StationN2 },
            TimeProvider.System);
        await using var cRemote = new Ax25Listener(
            ch2.Attach(),
            new Ax25ListenerOptions { MyCall = CNodeCall, N2 = TestAx25Timing.StationN2 },
            TimeProvider.System);
        await aRemote.StartAsync();
        await cRemote.StartAsync();
        aRemote.AcceptIncoming = false;
        cRemote.AcceptIncoming = false;

        await using var b = await StartBridgeNodeAsync(BNodeCall, "BNODE", ("p1", 1, ch1.Attach()), ("p2", 2, ch2.Attach()));
        var p1 = b.Supervisor.GetPort("p1")!.Listener;
        var p2 = b.Supervisor.GetPort("p2")!.Listener;

        var p2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseP2 = new ManualResetEventSlim(false);
        var holdP2 = 0;
        var bP2Session = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        p2.SessionAccepted += (_, e) =>
        {
            bP2Session.TrySetResult(e.Session);
            e.Session.DataLinkSignalEmitted += (_, sig) =>
            {
                if (sig is DataLinkDataIndication { Pid: Ax25Frame.PidNetRom } && Volatile.Read(ref holdP2) == 1)
                {
                    p2Entered.TrySetResult();
                    releaseP2.Wait(TimeSpan.FromSeconds(10));
                }
            };
        };

        var p1Signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        p1.SessionAccepted += (_, e) =>
        {
            e.Session.DataLinkSignalEmitted += (_, sig) =>
            {
                if (sig is DataLinkDataIndication { Pid: Ax25Frame.PidNetRom })
                {
                    p1Signal.TrySetResult();
                }
            };
        };

        Ax25Session aSession = await aRemote.ConnectAsync(BNodeCall);
        Ax25Session cSession = await cRemote.ConnectAsync(BNodeCall);

        // Teach the bridge a route to D via C on p2, then register C's session as that
        // interlink by carrying one NET/ROM datagram.
        foreach (byte[] info in NodesBroadcastBuilder.Build(
            "CNODE",
            [new NodesBroadcastBuilder.Entry(DNodeCall, "DNODE", CNodeCall, Quality: 200)]))
        {
            await cRemote.SendUiAsync(new Callsign(NodesBroadcast.NodesDestination, 0), info, Ax25Frame.PidNetRom);
        }
        await Wait.ForAsync(
            () => b.NetRom.Snapshot().ResolveDestination("DNODE") is not null,
            "the bridge learns D via C on p2",
            acceptable);

        var hello = new NetRomPacket
        {
            Network = new NetRomNetworkHeader { Origin = CNodeCall, Destination = BNodeCall, TimeToLive = 25 },
            Transport = new NetRomTransportHeader
            {
                CircuitIndex = 1,
                CircuitId = 1,
                TxSequence = 0,
                RxSequence = 0,
                Opcode = NetRomOpcode.Information,
                Flags = NetRomTransportFlags.None,
            },
        };
        cRemote.SendData(cSession, hello.ToBytes(), Ax25Frame.PidNetRom);
        await Wait.ForAsync(
            () => bP2Session.Task.IsCompleted && b.NetRom.UsesAsInterlink("p2", bP2Session.Task.Result),
            "C's session becomes an interlink",
            acceptable);

        // Hold p2's session gate: a data frame whose signal handler waits inside it.
        Volatile.Write(ref holdP2, 1);
        cRemote.SendData(cSession, new byte[] { 0x42 }, Ax25Frame.PidNetRom);
        await p2Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        bool p1Returned;
        try
        {
            var forwarded = new NetRomPacket
            {
                Network = new NetRomNetworkHeader { Origin = ANodeCall, Destination = DNodeCall, TimeToLive = 25 },
                Transport = new NetRomTransportHeader
                {
                    CircuitIndex = 2,
                    CircuitId = 3,
                    TxSequence = 0,
                    RxSequence = 0,
                    Opcode = NetRomOpcode.Information,
                    Flags = NetRomTransportFlags.None,
                },
                Payload = new byte[] { 1, 2, 3 },
            };
            aRemote.SendData(aSession, forwarded.ToBytes(), Ax25Frame.PidNetRom);
            Task completed = await Task.WhenAny(p1Signal.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            p1Returned = completed == p1Signal.Task;
        }
        finally
        {
            releaseP2.Set();
        }

        p1Returned.Should().BeTrue("p1's session signal returns without waiting for p2's session gate");
        await Wait.ForAsync(
            () => b.NetRom.ForwardingStats.ForwardedFrames == 1,
            "the queued datagram is forwarded",
            acceptable);
    }

    private sealed class StubConnector(string portId) : IOutboundConnector
    {
        public string PortId => portId;

        public Task<INodeConnection> ConnectAsync(Callsign target, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_connect_message_names_the_neighbour_and_port_of_the_route_actually_used()
    {
        // #947: "Connecting to BDH on axip-10093..." named the default connector's port although
        // the circuit went out on the route's port. The message must name the best route.
        await using var a = await StartNodeAsync(new SharedRadioBus(), ANodeCall, "ANODE");
        var nb1 = new Callsign("GB7NB1", 0);
        IngestRoute(a.NetRom, originator: nb1, dest: CNodeCall, quality: 200);

        var connector = new NetRomOutboundConnector(a.NetRom, new StubConnector("default-port"), UserCall);
        connector.DescribeRoute(CNodeCall).Should().Be($"{CNodeCall} via {nb1} on p1");

        // No route (and a direct L2 target): unchanged wording, naming the fallback's port.
        var direct = new Callsign("M0DIR", 1);
        connector.DescribeRoute(direct).Should().Be($"{direct} on default-port");

        // An L4 user has no fallback connector: still names the route, and "netrom" when none.
        var l4 = new NetRomOutboundConnector(a.NetRom, fallback: null, UserCall);
        l4.DescribeRoute(CNodeCall).Should().Be($"{CNodeCall} via {nb1} on p1");
        l4.DescribeRoute(direct).Should().Be($"{direct} on netrom");
    }

    // Prime a route to <paramref name="dest"/> via <paramref name="originator"/> by
    // ingesting a NODES broadcast as if heard firsthand from that neighbour.
    private static void IngestRoute(NetRomService svc, Callsign originator, Callsign dest, byte quality)
    {
        var info = NodesBroadcastBuilder.Build(
            originator.Base,
            [new NodesBroadcastBuilder.Entry(dest, dest.Base, originator, quality)])[0];
        NodesBroadcast.TryParse(info, out var bc).Should().BeTrue();
        svc.RoutingTable.Ingest(originator, ANodeCall, "p1", bc!);
    }
}
