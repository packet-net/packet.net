using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Core;
using Packet.NetRom;
using Packet.NetRom.Routing;
using Packet.NetRom.Transport;
using Packet.NetRom.Wire;
using Packet.Node.Core.Capabilities;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Console;
using Packet.Node.Core.Transports;

namespace Packet.Node.Core.NetRom;

/// <summary>
/// The node-level NET/ROM service: a singleton above the <see cref="Hosting.PortSupervisor"/>
/// that hears NODES routing broadcasts on every AX.25 port and maintains a
/// <see cref="NetRomRoutingTable"/> (the read-only awareness slice), and - when the
/// operator opts in - <b>originates</b> its own NODES broadcast on the NODESINTERVAL
/// schedule (L3 origination) and runs the <b>L4 virtual-circuit</b> layer over
/// connected-mode AX.25 interlinks (a <see cref="CircuitManager"/>) so
/// <c>connect &lt;alias&gt;</c> routes a user to a distant node across the network.
/// </summary>
/// <remarks>
/// <para>
/// <b>Hearing can never disturb a QSO.</b> The read-only tap is the existing
/// <see cref="Ax25Listener.FrameTraced"/> event (fires before address filtering, so
/// it hears NODES - dest <c>NODES</c>, not us - with no engine change) and only
/// reads. The TX-bearing behaviours are opt-in (<see cref="NetRomConfig.Broadcast"/> plus
/// each port's <c>nodesBroadcast</c> / a <see cref="NetRomConfig.Routing"/> mode that opens
/// interlinks) and default off.
/// </para>
/// <para>
/// <b>Interlinks.</b> The service owns the connected-mode AX.25 sessions (PID 0xCF)
/// to neighbours: it dials one out (cached per neighbour) to carry a circuit's
/// datagrams, and it taps inbound 0xCF data on every session (the supervisor's
/// console ignores 0xCF - see <see cref="Ax25NodeConnection"/>) to feed the
/// circuit manager. An inbound circuit (a user routed to us via NET/ROM) is bridged
/// to a fresh node console via the injected <see cref="RunInboundConsole"/> hook.
/// </para>
/// </remarks>
public sealed partial class NetRomService : INetRomRoutingView, IDisposable, IAsyncDisposable
{
    // States from which an interlink AX.25 session still owes the peer a clean
    // DISC. Mirrors Ax25NodeConnection's teardown set - anything that isn't fully
    // Disconnected leaves the neighbour with a half-open link it will poll.
    private static readonly string[] LiveSessionStates =
        ["Connected", "TimerRecovery", "AwaitingConnection", "AwaitingV22Connection", "AwaitingRelease"];

    // How long to wait for an interlink's DISC/UA to settle on the wire before we
    // give up and drop the socket anyway. Bounded so teardown can never hang - a
    // peer that won't UA still gets the DISC frame on the wire (which is what stops
    // it polling); the wait only buys the clean DISC/UA round-trip when the channel
    // is healthy.
    private static readonly TimeSpan InterlinkDisconnectGrace = TimeSpan.FromSeconds(8);

    // How long after the last NODES ingest to wait before persisting the table - a
    // debounce so a burst of broadcast frames produces one write, not dozens.
    private static readonly TimeSpan PersistDebounce = TimeSpan.FromSeconds(30);

    private readonly NetRomConfig config;
    // The node's own NET/ROM alias for the NODES broadcast - unified with Identity.Alias (the
    // single node-name concept). The construction-time fallback only: NodeAliasSource is the
    // live read the composition root wires, so an alias edit hot-applies (C070).
    private readonly string? nodeAlias;
    // The resolved routing role (Endpoint/Transit ⇒ interlinks; Transit ⇒ also relay
    // transit). Resolved once from config.ResolveRouting() so every gate below reads one
    // settled value, not the raw routing/connect/forward fields.
    private readonly NetRomRouting routing;
    private readonly NetRomRoutingTable table;
    private readonly NetRomRoutingOptions routingOptions;
    private readonly NetRomCircuitOptions circuitOptions;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<NetRomService> logger;
    private readonly ITimer? sweepTimer;
    private readonly CircuitManager? circuits;
    private readonly INetRomRoutingStore? store;
    private readonly ITimer? persistTimer;

    // The per-peer AX.25 capability cache (optional). Null ⇒ today's behaviour exactly:
    // interlinks dial hard-coded mod-8 with the listener's pre-connect-XID default, and
    // nothing is recorded. Non-null ⇒ each interlink dial consults PlanDial for the
    // version + XID probe and records the OUTCOME of a RETURNED dial (never on a throw -
    // a dial that throws yielded no link of either version, so it carries no capability
    // signal; that is the correctness hinge).
    private readonly PeerCapabilityCache? capabilityCache;

    // The INP3 routing overlay (link timing + RIF ingest/emit + triggered updates).
    // Null ⇔ INP3 disabled ⇔ the node is byte-for-byte today: no Inp3Engine, no
    // Inp3UpdateScheduler, no INP3 timer, no SendL3Rtt/Advertise/NeighbourDown wiring.
    // Created only under config.Enabled && interlinks-enabled (routing Endpoint/Transit)
    // && config.Inp3.Enabled. Every seam in NetRomService is `inp3?.` so the default-off
    // guarantee is structural, not a scatter of `if`s. The implementation lives in
    // NetRomService.Inp3.cs.
    private readonly Inp3Host? inp3;

    // Live port attachments: portId -> attachment. Concurrent because attach/detach
    // run on the reconcile worker while FrameTraced fires on listener pump threads.
    private readonly ConcurrentDictionary<string, Attachment> attachments = new(StringComparer.Ordinal);

    // The adjacency each live L4 circuit's first hop leaves on, so its retransmit timeout can be
    // held above that link's own T1 (plan-962 A7). Added when the circuit is minted or opened,
    // dropped when it closes. Concurrent: circuits are minted on a port's pump thread and read
    // from the modem's link-state thread.
    private readonly ConcurrentDictionary<NetRomCircuit, NeighbourKey> circuitHops = new();

    // The port and the neighbour an inbound L4 datagram arrived from, for the moment the circuit
    // manager raises IncomingCircuit inside DispatchL4. That raise is synchronous on the calling
    // thread, and AsyncLocal keeps two ports' pumps from seeing each other's value. The neighbour
    // is the adjacent station the datagram came from, which on a multi-hop circuit is NOT the far
    // node in its L3 header - that is the circuit's remote end, not its first hop.
    private readonly AsyncLocal<IncomingRoute?> incomingCircuitRoute = new();

    private readonly record struct IncomingRoute(string PortId, Callsign From);

    // Interlink sessions to neighbours, keyed by the ADJACENCY - (port, callsign). A station
    // audible on two ports gets two interlinks, each carrying the routes learned on its own port,
    // which is what gives a dual-homed backbone peer port diversity and failover (#725). It also
    // removes the guesswork: the port an interlink leaves on comes from the route being followed,
    // never from a first-match scan.
    private readonly ConcurrentDictionary<NeighbourKey, Interlink> interlinks = new();

    // Adjacencies whose interlink dial is in flight. The link is recorded as an interlink only
    // once the dial returns, and a session of the neighbour's that comes up meanwhile (its own
    // call crossing ours) is the one the dial lands on.
    private readonly ConcurrentDictionary<NeighbourKey, byte> interlinkDials = new();

    // The session most recently accepted on each adjacency from the node's own callsign (a
    // neighbour calling our console, or our own dial's confirm). An interlink dial that finds
    // one up takes it instead of sending SABM(E) on a live link, which would reset it
    // (packet.net#889): the rule #862 gives app and console dials, applied here.
    private readonly ConcurrentDictionary<NeighbourKey, Ax25Session> accepted = new();

    /// <summary>Whether <paramref name="session"/> on <paramref name="portId"/> carries a
    /// NET/ROM interlink right now, or is the neighbour's session an interlink dial is landing
    /// on: L4 recovers its own frames over a reset, so the console connection sharing the
    /// session must not end on one (packet.net#885).</summary>
    internal bool UsesAsInterlink(string portId, Ax25Session session)
    {
        foreach (var link in interlinks.Values)
        {
            if (ReferenceEquals(link.Session, session))
            {
                return true;
            }
        }

        return interlinkDials.ContainsKey(new NeighbourKey(portId, session.Context.Remote));
    }

    // Sessions we have already tapped for inbound 0xCF (so we attach the tap once).
    private readonly ConcurrentDictionary<Ax25Session, byte> tapped = new();

    // Inbound NET/ROM datagrams lifted off the AX.25 session's dispatch thread. A session
    // signal is raised inside Ax25Session's dispatchGate; forwarding or answering from the
    // handler would take a second session's gate while holding the first, and two directions
    // doing that at once deadlock (AB-BA on the two dispatchGate locks; hang dump from run
    // 52399833161). The tap queues the datagram and returns, and one drain at a time processes
    // the queue in arrival order outside every session gate.
    private readonly ConcurrentQueue<InboundInterlinkData> inboundInterlinkData = new();
    private int inboundDrainScheduled;

    private readonly record struct InboundInterlinkData(string PortId, Callsign FromNeighbour, byte[] Info);

    // Our node callsign (set on first attach; all ports share the node identity).
    private Callsign nodeCall;
    private bool nodeCallSet;

    // L3 transit-forwarding throughput counters (the /metrics exporter's "forwarding"
    // bucket - #457). Bumped only on the transit-forward path (ForwardDatagram); a
    // datagram addressed to us terminates here and never touches these. Interlocked
    // because ForwardDatagram runs on listener pump threads. Bytes are the encoded
    // NET/ROM datagram length (the L3 PDU forwarded on toward the destination).
    private long forwardedFrames;
    private long forwardedBytes;
    private long droppedTtl;
    private long droppedLooped;
    private long droppedNoRoute;

    private int disposed;

    /// <inheritdoc/>
    public bool Enabled => config.Enabled;

    /// <summary>
    /// A snapshot of the L3 transit-forwarding throughput counters (frames/bytes forwarded
    /// + the three drop reasons), for the Prometheus <c>/metrics</c> exporter's forwarding
    /// bucket (#457). All-zero on an endpoint-only / disabled node (nothing is ever forwarded).
    /// The counters are monotonic for the lifetime of the service (process uptime), which is the
    /// counter semantics Prometheus expects.
    /// </summary>
    public NetRomForwardingStats ForwardingStats => new(
        ForwardedFrames: Interlocked.Read(ref forwardedFrames),
        ForwardedBytes: Interlocked.Read(ref forwardedBytes),
        DroppedTtlExpired: Interlocked.Read(ref droppedTtl),
        DroppedLooped: Interlocked.Read(ref droppedLooped),
        DroppedNoRoute: Interlocked.Read(ref droppedNoRoute));

    /// <summary>True if NET/ROM L4 connect-routing is enabled (interlinks + circuits) -
    /// the routing role opens connected-mode interlinks (<see cref="NetRomRouting.Endpoint"/>
    /// or <see cref="NetRomRouting.Transit"/>). The successor to the old <c>connect</c>
    /// capability.</summary>
    public bool ConnectEnabled => config.Enabled && routing is NetRomRouting.Endpoint or NetRomRouting.Transit;

    /// <summary>True if this node forwards transit datagrams (the network-layer
    /// routing role) - only under <see cref="NetRomRouting.Transit"/>. The successor to
    /// the old <c>connect &amp;&amp; forward</c> gate; <see cref="NetRomRouting.Endpoint"/> ⇒
    /// interlinks but endpoint-only (no transit).</summary>
    public bool ForwardEnabled => config.Enabled && routing == NetRomRouting.Transit;

    // Whether this node opens connected-mode interlinks at all (the routing role is
    // Endpoint or Transit). The construction-time gate for the CircuitManager / INP3 /
    // the per-port session tap - what the old `config.Connect` gated. Equivalent to
    // ConnectEnabled, named for the construction seam where it reads more clearly.
    private bool InterlinksEnabled => config.Enabled && routing is NetRomRouting.Endpoint or NetRomRouting.Transit;

    /// <summary>
    /// The hook the supervisor supplies to run a node console over an inbound NET/ROM
    /// circuit (a user routed to us reaching the prompt). Null = inbound circuits are
    /// accepted but not bridged to a console (still useful for transit/tests).
    /// </summary>
    public Func<INodeConnection, CancellationToken, Task>? RunInboundConsole { get; set; }

    /// <summary>
    /// The hook the supervisor supplies to hand an inbound NET/ROM circuit addressed to a local
    /// application's callsign to that application (packet.net#931): given the callsign, it
    /// returns the app's accept handler (the same one an inbound AX.25 connect to that callsign
    /// reaches), or null when no app is attached to it right now. The handler owns the
    /// connection once it returns. Null hook = no app is ever reachable over NET/ROM.
    /// </summary>
    public Func<Callsign, Func<INodeConnection, Task>?>? ResolveInboundApp { get; set; }

    // Application callsigns this node terminates NET/ROM datagrams for, as BPQ does for its
    // APPLCALLs (packet.net#931): every callsign this node has advertised for an app alias, plus
    // any an attached app took a circuit on. Kept for the life of the service, so a circuit to an
    // app that has since stopped or been disabled still ends here (and is refused) rather than
    // being forwarded back out while the far nodes' routes to it age out.
    private readonly ConcurrentDictionary<Callsign, byte> localAppCalls = new();

    /// <summary>
    /// The hook the supervisor supplies to dial an interlink AX.25 session to a
    /// neighbour with the <em>outbound claim</em> held - so the supervisor does not
    /// start a node console against the neighbour we dialled (an interlink carries
    /// NET/ROM datagrams, not console text; a console against it would flood the
    /// session with banner/prompt frames and starve the circuit). When null, the
    /// service dials the listener directly (the unit-test path, where no supervisor
    /// console competes).
    /// </summary>
    /// <remarks>
    /// Carries the <see cref="PeerDialPlan"/> the service computed from the per-peer
    /// capability cache (version + pre-connect-XID), so the supervisor's claim-aware
    /// dial uses the very same plan the direct-fallback path does.
    /// </remarks>
    public Func<string, Callsign, PeerDialPlan, CancellationToken, Task<Ax25Session>>? OpenInterlink { get; set; }

    /// <summary>
    /// Resolve a port's declared link policy (<c>PortConfig.Link</c>) for an interlink dial.
    /// Supplied by the port supervisor, which owns the config; null (or a null answer) ⇒ all-auto,
    /// under which interlinks keep their conservative mod-8 default. Read per dial, so a hot
    /// <c>link:</c> edit reaches the next interlink without a restart.
    /// </summary>
    /// <remarks>
    /// The rule, stated: an interlink dials mod-8 unless the PORT declares <c>dial: v22</c>. The
    /// NET/ROM neighbour population is overwhelmingly v2.0/mod-8 (BPQ/XRouter) and a stalled SABME
    /// costs the whole backbone a retry cycle, so <c>auto</c> and <c>v20</c> both mean SABM here;
    /// only an explicit <c>v22</c> makes an interlink lead with SABME.
    /// </remarks>
    public Func<string, PortLinkConfig?>? PortLinkPolicy { get; set; }

    /// <summary>
    /// The node's <b>canonical port order</b> (configuration order, serving ports only) - set by
    /// the <c>PortSupervisor</c>. Null on a bare service (unit tests, an embedder with no
    /// supervisor), in which case attached ports are ordered by id, which is at least stable.
    /// Used wherever this service has to pick "a port" rather than "the port": the NODES
    /// broadcast walk (packet-net/packet.net#723 item 3) and the routing table's per-port
    /// route tie-break (<see cref="NetRomRoutingOptions.PortRank"/>, #725).
    /// <para>
    /// #723 item 4's interim interlink-egress fallback is <b>gone</b>: since PC4 the egress port
    /// is the port of the route being followed, so there is nothing left to guess.
    /// </para>
    /// </summary>
    public Func<IReadOnlyList<string>>? PortOrder { get; set; }

    // The canonical rank of a port, for the routing table's tie-break between two equal-quality
    // routes via one callsign on different ports. Read per comparison (not captured), so a config
    // reorder reaches the next decision. No supervisor wired => every port ranks 0 and the table
    // falls back to ordinal port id, which is at least stable; a port not in the canonical list
    // (a read racing a detach) sorts last rather than first.
    private int PortRankOf(string portId)
    {
        var canonical = PortOrder?.Invoke();
        if (canonical is null)
        {
            return 0;
        }
        for (int i = 0; i < canonical.Count; i++)
        {
            if (string.Equals(canonical[i], portId, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return int.MaxValue;
    }

    // The attached port ids in canonical order. Falls back to id order when no supervisor wired
    // the seam; a port that is attached but absent from the canonical list (a read racing a
    // detach) is appended by id rather than dropped.
    private List<string> AttachedPortIdsInOrder()
    {
        var attached = attachments.Keys.ToHashSet(StringComparer.Ordinal);
        var canonical = PortOrder?.Invoke();
        if (canonical is null)
        {
            return [.. attached.OrderBy(id => id, StringComparer.Ordinal)];
        }
        var ordered = canonical.Where(attached.Contains).ToList();
        ordered.AddRange(attached.Except(ordered, StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal));
        return ordered;
    }

    /// <summary>The circuit manager (null when NET/ROM connect is disabled). Exposed
    /// for the outbound connector + tests.</summary>
    public CircuitManager? Circuits => circuits;

    /// <summary>Test seam (InternalsVisibleTo <c>Packet.Node.Tests</c>): the live
    /// routing table, so a test can prime routes and inspect link-down failover
    /// directly instead of staging NODES traffic over a bus.</summary>
    internal NetRomRoutingTable RoutingTable => table;

    /// <summary>Construct the service from the node's NET/ROM config. When
    /// <paramref name="store"/> is supplied the learned routing table is persisted to it
    /// - hydrated (downtime-aged) on construction and saved on the sweep tick, after a
    /// debounced ingest, and on graceful dispose - so a restart does not lose the
    /// learned topology. Null = in-memory only (the default; every existing call site
    /// and test is unchanged).</summary>
    /// <summary>
    /// Optional source of <b>app NET/ROM adverts</b> (<c>docs/app-packages.md</c> § Application
    /// packet identity): returns one entry per enabled app whose owner set <c>netrom.alias</c>,
    /// each pointing the alias at the app's resolved callsign with the configured quality
    /// (best-neighbour = this node). Every entry names a callsign this node terminates NET/ROM
    /// circuits for; only entries with a quality above 0 are appended to our NODES broadcast
    /// (quality 0 = not advertised, as in BPQ, packet.net#939). Null /
    /// returns-empty ⇒ nothing extra advertised (the opt-in default, off). Read fresh on each
    /// broadcast so an alias edit hot-applies. Set by the composition root, which holds the
    /// catalog + the node callsign authority the resolution needs.
    /// </summary>
    public Func<IReadOnlyList<NodesBroadcastBuilder.Entry>>? AppAdvertSource { get; set; }

    /// <summary>
    /// Live source of the node's own NET/ROM alias, read fresh on every broadcast. Null =
    /// the constructor's <c>nodeAlias</c> is used (the old fixed-at-construction behaviour,
    /// which every test and embedder keeps).
    /// <para>
    /// C070: the composition root points this at <c>config.Current.Identity.Alias</c>. The
    /// alias used to be captured once at construction while the reconcile preview told the
    /// operator it applied live, and no plan arm restarted anything on an alias-only edit -
    /// so an alias change never reached the wire until the next process restart. Same shape
    /// as <see cref="AppAdvertSource"/>: read per broadcast, so an edit hot-applies.
    /// </para>
    /// </summary>
    public Func<string?>? NodeAliasSource { get; set; }

    public NetRomService(
        NetRomConfig config,
        TimeProvider? timeProvider = null,
        ILogger<NetRomService>? logger = null,
        INetRomRoutingStore? store = null,
        PeerCapabilityCache? capabilityCache = null,
        string? nodeAlias = null)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        this.nodeAlias = nodeAlias;
        routing = this.config.EffectiveRouting;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.logger = logger ?? NullLogger<NetRomService>.Instance;
        this.store = store;
        this.capabilityCache = capabilityCache;

        // PortRank is wired to this service's PortOrder seam (the supervisor's canonical
        // configuration order) - the table breaks a per-port route tie by it. The delegate is
        // read lazily, so wiring it here, before PortOrder is set, is correct.
        routingOptions = ResolveRoutingOptions(config) with { PortRank = PortRankOf };
        circuitOptions = ResolveCircuitOptions(config);
        table = new NetRomRoutingTable(routingOptions, this.timeProvider)
        {
            // Our applications' callsigns are local, like the node call: no route to one is ever
            // learned from a neighbour echoing it back (packet.net#954, as BPQ skips APPLCALLs).
            // A lock-free lookup, as the table calls it under its own lock.
            IsLocalCall = localAppCalls.ContainsKey,
        };

        if (config.Enabled)
        {
            var interval = SweepInterval(config);

            // Hydrate the table from the store BEFORE the sweep timer arms, ageing the
            // persisted routes by however many broadcast intervals elapsed while we
            // were down (so a long-dead route is not restored at full obsolescence).
            HydrateFromStore(interval);

            // The NODESINTERVAL tick: ages the table (obsolescence) and, when
            // broadcast is on, originates our NODES broadcast. It never disturbs a
            // session - broadcasts are UI frames, the sweep is pure table maintenance.
            sweepTimer = this.timeProvider.CreateTimer(_ => OnInterval(), state: null, dueTime: interval, period: interval);

            // A one-shot debounce that persists the table a short while after the last
            // ingest, so routes learned between sweeps survive an ungraceful crash.
            // Idle until ArmPersist() fires it.
            if (store is not null)
            {
                persistTimer = this.timeProvider.CreateTimer(
                    _ => SaveSnapshot(), state: null, dueTime: Timeout.InfiniteTimeSpan, period: Timeout.InfiniteTimeSpan);
            }

            if (InterlinksEnabled)
            {
                circuits = new CircuitManager(default, circuitOptions, this.timeProvider, tickInterval: TimeSpan.FromSeconds(1));
                circuits.SendPacket = packet => SendNetRomPacket(null, packet);
                circuits.IncomingCircuit += OnIncomingCircuit;

                // INP3 rides on the connected-mode interlink machinery (the L3RTT / RIF
                // frames are 0xCF I-frames on the same interlink sessions L4 uses), so it
                // is created only when interlinks are enabled (routing Endpoint/Transit) -
                // and then only when the operator opts in. When inp3 is null the node is
                // byte-for-byte today (design §1).
                if (config.Inp3.Enabled)
                {
                    inp3 = new Inp3Host(this, config.Inp3, this.timeProvider);
                }
            }
        }
    }

    private static TimeSpan SweepInterval(NetRomConfig config) =>
        TimeSpan.FromSeconds(config.SweepIntervalSeconds is > 0 ? config.SweepIntervalSeconds.Value : 3600);

    // Load the persisted routing table (if any) into the fresh table, ageing each route
    // by the elapsed downtime measured in sweep intervals. Resilient: the store returns
    // null on any failure, and Restore of an empty/odd snapshot is harmless.
    private void HydrateFromStore(TimeSpan sweepInterval)
    {
        if (store is null || store.Load() is not { } persisted)
        {
            return;
        }

        int decay = 0;
        var elapsed = timeProvider.GetUtcNow() - persisted.SavedAt;
        if (elapsed > TimeSpan.Zero && sweepInterval > TimeSpan.Zero)
        {
            decay = (int)Math.Min(elapsed.Ticks / sweepInterval.Ticks, int.MaxValue);
        }

        table.Restore(persisted.Snapshot, decay);
        LogRestored(persisted.Snapshot.DestinationCount, persisted.Snapshot.NeighbourCount, decay);
    }

    private static NetRomRoutingOptions ResolveRoutingOptions(NetRomConfig config)
    {
        var d = NetRomRoutingOptions.Default;
        return d with
        {
            DefaultNeighbourQuality = config.DefaultNeighbourQuality ?? d.DefaultNeighbourQuality,
            MinQuality = config.MinQuality ?? d.MinQuality,
            ObsoleteInitial = config.ObsoleteInitial ?? d.ObsoleteInitial,
            ObsoleteMinimum = config.ObsoleteMinimum ?? d.ObsoleteMinimum,
        };
    }

    private static NetRomCircuitOptions ResolveCircuitOptions(NetRomConfig config)
    {
        var d = NetRomCircuitOptions.Default;
        return d with
        {
            WindowSize = config.Window ?? d.WindowSize,
            RetransmitTimeout = config.TransportTimeoutSeconds is > 0
                ? TimeSpan.FromSeconds(config.TransportTimeoutSeconds.Value) : d.RetransmitTimeout,
            MaxRetries = config.TransportRetries ?? d.MaxRetries,
            TimeToLive = config.TimeToLive is > 0 and <= 255 ? (byte)config.TimeToLive.Value : d.TimeToLive,
            CompressionEnabled = config.Compress,
        };
    }

    /// <summary>
    /// Begin hearing NODES on a port and, when connect is enabled, make the port
    /// available for interlinks. No-op if NET/ROM is disabled or already attached.
    /// </summary>
    /// <param name="portId">The node-host port id.</param>
    /// <param name="myCall">This node's callsign (all ports share the identity).</param>
    /// <param name="listener">The port's AX.25 listener whose frame/session taps we subscribe.</param>
    /// <param name="neighbourQuality">
    /// The per-port NET/ROM route quality (BPQ per-port <c>QUALITY</c>) to assume for a
    /// directly-heard neighbour on this port. <c>null</c> (the default) ⇒ the node-wide
    /// <see cref="NetRomConfig.DefaultNeighbourQuality"/> - byte-for-byte the prior behaviour.
    /// When set, routes learned on this port are quality-combined against this value, so a
    /// mixed-grade node advertises an accurate per-port quality.
    /// </param>
    /// <param name="minQuality">
    /// The per-port NET/ROM minimum quality (BPQ per-port <c>MINQUAL</c>): the worst quality a
    /// route learned on this port may have and still be kept. <c>null</c> (the default) ⇒ the
    /// node-wide <see cref="NetRomConfig.MinQuality"/> - byte-for-byte the prior behaviour. When
    /// set, a route heard on this port deriving below it is not kept (the route-keep decision).
    /// </param>
    /// <param name="nodesPaclen">
    /// The per-port NODES-broadcast UI-frame octet cap (BPQ per-port <c>NODESPACLEN</c>):
    /// our NODES broadcast on this port fragments into frames no larger than this. <c>null</c>
    /// (the default) ⇒ no cap (the canonical 11-entries-per-frame structural limit) -
    /// byte-for-byte the prior behaviour.
    /// </param>
    /// <param name="nodesBroadcast">
    /// Whether our NODES broadcast is sent on this port (#929). <c>false</c> (the default) means
    /// never: <see cref="BroadcastNodes"/> skips the port even with
    /// <see cref="NetRomConfig.Broadcast"/> on. Hearing NODES on the port is unaffected.
    /// </param>
    /// <param name="rateSource">
    /// The transport's link figures for this port, when it has any (an <c>ofdm-fm</c> port does;
    /// plan-962 A7). Used to keep a level 4 circuit's retransmit timeout at or above the first
    /// hop's T1 and to show the rate each way beside the neighbour in
    /// <see cref="Snapshot"/>. <c>null</c> (the default, and every other kind) leaves both at
    /// their fixed behaviour.
    /// </param>
    public void AttachPort(string portId, Callsign myCall, Ax25Listener listener, int? neighbourQuality = null, int? minQuality = null, int? nodesPaclen = null, bool nodesBroadcast = false, ILinkRateSource? rateSource = null)
    {
        ArgumentNullException.ThrowIfNull(portId);
        ArgumentNullException.ThrowIfNull(listener);
        if (!config.Enabled || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        // Pin the node callsign (all ports share the node identity) the first time so
        // the circuit manager + origination use it.
        if (!nodeCallSet)
        {
            nodeCall = myCall;
            nodeCallSet = true;
            circuits?.SetLocalNode(myCall);
            inp3?.SetLocalNode(myCall);   // INP3 engine stamps it into probes + the reflection self-test
        }

        void FrameHandler(object? sender, Ax25FrameEventArgs e) => OnFrameTraced(portId, myCall, e);
        void SessionHandler(object? sender, Ax25SessionEventArgs e) => OnSessionAccepted(portId, e.Session);
        Action<string>? rateHandler = rateSource is null
            ? null
            : peer => OnRatesChanged(portId, peer);

        var attachment = new Attachment(
            portId, myCall, listener, FrameHandler, SessionHandler,
            neighbourQuality, minQuality, nodesPaclen, nodesBroadcast, rateSource, rateHandler);
        if (!attachments.TryAdd(portId, attachment))
        {
            return;
        }

        listener.FrameTraced += FrameHandler;
        if (InterlinksEnabled)
        {
            // Tap inbound NET/ROM data on every session this port accepts so the
            // circuit manager sees interlink datagrams.
            listener.SessionAccepted += SessionHandler;
        }

        if (rateSource is not null && rateHandler is not null)
        {
            rateSource.Changed += rateHandler;
        }

        var callText = myCall.ToString();
        LogAttached(portId, callText);
    }

    // Test seam (InternalsVisibleTo Packet.Node.Tests): the rate source the host passed for a
    // port, so a wiring test can assert an ofdm-fm transport's figures actually reach NET/ROM
    // (plan-962 A7). Null for an unattached port or one whose transport has none.
    internal ILinkRateSource? RateSourceForTest(string portId)
        => attachments.TryGetValue(portId, out Attachment? attachment) ? attachment.RateSource : null;

    // Test seam: how many live circuits the host is tracking a first hop for, so a test can see
    // a closed circuit's entry leave and stay gone.
    internal int TrackedCircuitCountForTest => circuitHops.Count;

    /// <summary>
    /// Hot-apply the per-port NET/ROM awareness/advertisement knobs - route quality (BPQ
    /// per-port <c>QUALITY</c>), minimum quality (<c>MINQUAL</c>), the NODES-broadcast
    /// UI-frame cap (<c>NODESPACLEN</c>) and whether NODES are sent on the port at all - to a
    /// running attachment without re-subscribing its taps. No-op if the port isn't attached.
    /// All four affect only how the <em>next</em> NODES ingest/broadcast on this port is
    /// handled (read-only awareness + outbound advertisement) - none can ever disturb a live
    /// session - so they are applied live rather than via a port restart. Every value is
    /// replaced, so pass the port's full current set (<paramref name="nodesBroadcast"/>
    /// defaults to off, as in config).
    /// </summary>
    public void UpdatePortQuality(string portId, int? neighbourQuality, int? minQuality = null, int? nodesPaclen = null, bool nodesBroadcast = false)
    {
        ArgumentNullException.ThrowIfNull(portId);
        if (attachments.TryGetValue(portId, out var existing) &&
            (existing.NeighbourQuality != neighbourQuality ||
             existing.MinQuality != minQuality ||
             existing.NodesPaclen != nodesPaclen ||
             existing.NodesBroadcast != nodesBroadcast))
        {
            attachments[portId] = existing with
            {
                NeighbourQuality = neighbourQuality,
                MinQuality = minQuality,
                NodesPaclen = nodesPaclen,
                NodesBroadcast = nodesBroadcast,
            };
        }
    }

    /// <summary>Stop hearing NODES on a port and unsubscribe its taps. Interlinks on the port
    /// are <b>disconnected</b> (a best-effort DISC is posted so the neighbour doesn't keep a
    /// half-open AX.25 link) and dropped, and the port's adjacencies + the routes that ran over
    /// them leave the routing table at once (<see cref="NetRomRoutingTable.MarkPortDown"/>) -
    /// routes on <em>other</em> ports, including ones to the very same stations, are untouched,
    /// so a dual-homed destination fails over to the surviving band on the next decision. For a
    /// clean DISC/UA round-trip on the wire before the listener is disposed, prefer
    /// <see cref="DetachPortAsync"/>.</summary>
    public void DetachPort(string portId)
    {
        ArgumentNullException.ThrowIfNull(portId);
        if (attachments.TryRemove(portId, out var attachment))
        {
            attachment.Listener.FrameTraced -= attachment.FrameHandler;
            attachment.Listener.SessionAccepted -= attachment.SessionHandler;
            if (attachment.RateSource is not null && attachment.RateHandler is not null)
            {
                attachment.RateSource.Changed -= attachment.RateHandler;
            }

            // Drop interlinks running on this port, posting a best-effort DISC first
            // so the neighbour tears its half of the AX.25 link down (otherwise it is
            // left with a half-open session it polls - channel noise / interop flake).
            foreach (var (key, link) in interlinks)
            {
                if (string.Equals(key.PortId, portId, StringComparison.Ordinal))
                {
                    RequestInterlinkDisconnect(link);
                    interlinks.TryRemove(key, out Interlink? _);
                }
            }
            ForgetAcceptedOn(portId);
            DropPortRoutes(portId);
            LogDetached(portId);
        }
    }

    // The routing half of a detach: this port's adjacencies and the routes over them leave the
    // table now, rather than aging out over a whole broadcast interval during which forwarding
    // and connect-routing would keep choosing a link that no longer exists. Other ports' rows
    // survive - that is the point of keying neighbours per (port, callsign).
    private void DropPortRoutes(string portId)
    {
        if (!config.Enabled)
        {
            return;
        }
        int dropped = table.MarkPortDown(portId);
        if (dropped > 0)
        {
            LogPortRoutesDropped(portId, dropped);
        }
    }

    /// <summary>
    /// Async counterpart to <see cref="DetachPort"/>: gracefully <b>disconnects</b>
    /// the port's interlink AX.25 sessions - posting the DISC and waiting (bounded)
    /// for each to reach Disconnected so the DISC/UA round-trips on the wire - before
    /// the caller disposes the listener. Use this on port teardown / reconfigure so a
    /// neighbour is never left with a half-open interlink it polls (the #309
    /// contamination class). This port's routes leave the table (see
    /// <see cref="DetachPort"/>); other ports' routes survive.
    /// </summary>
    public async Task DetachPortAsync(string portId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(portId);
        if (!attachments.TryRemove(portId, out var attachment))
        {
            return;
        }
        attachment.Listener.FrameTraced -= attachment.FrameHandler;
        attachment.Listener.SessionAccepted -= attachment.SessionHandler;

        var onPort = interlinks
            .Where(kv => string.Equals(kv.Key.PortId, portId, StringComparison.Ordinal))
            .ToArray();
        foreach (var (key, link) in onPort)
        {
            interlinks.TryRemove(key, out Interlink? _);
            await CloseInterlinkAsync(link, ct).ConfigureAwait(false);
        }
        ForgetAcceptedOn(portId);
        DropPortRoutes(portId);
        LogDetached(portId);
    }

    // The sessions accepted on a port that is going: its listener stops without disconnecting
    // them, so they would stay "Connected" for ever, and a dial after the port comes back must
    // not take one the new listener does not own (packet.net#889, review).
    private void ForgetAcceptedOn(string portId)
    {
        foreach (var key in accepted.Keys)
        {
            if (string.Equals(key.PortId, portId, StringComparison.Ordinal))
            {
                accepted.TryRemove(key, out Ax25Session? _);
            }
        }
    }

    // ─── L4: interlink teardown ─────────────────────────────────────────

    // Post a best-effort DISC to an interlink session if it is still live. Fire and
    // forget: the SDL serialises the DISC frame onto the wire on its pump. Used by
    // the synchronous Dispose / DetachPort paths where we cannot await the round-trip
    // (the caller must keep the listener alive a moment for the frame to flush).
    private static void RequestInterlinkDisconnect(Interlink link)
    {
        var session = link.Session;
        if (session is null)
        {
            return;
        }
        try
        {
            if (LiveSessionStates.Contains(session.CurrentState, StringComparer.Ordinal))
            {
                session.PostEvent(new DlDisconnectRequest());
            }
        }
        catch
        {
            // Best-effort teardown; never throw while tearing an interlink down.
        }
    }

    // Gracefully disconnect an interlink: post the DISC and wait (bounded) for the
    // session to reach Disconnected, so the DISC/UA round-trips on the wire before
    // the listener/socket is dropped. Best-effort - a peer that never UAs still got
    // the DISC frame (which stops it polling); we just stop waiting at the grace cap.
    private async Task CloseInterlinkAsync(Interlink link, CancellationToken ct)
    {
        var session = link.Session;
        if (session is null)
        {
            return;
        }
        try
        {
            if (!LiveSessionStates.Contains(session.CurrentState, StringComparer.Ordinal))
            {
                return;
            }

            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnSignal(object? _, DataLinkSignal sig)
            {
                if (sig is DataLinkDisconnectConfirm or DataLinkDisconnectIndication)
                {
                    disconnected.TrySetResult();
                }
            }
            session.DataLinkSignalEmitted += OnSignal;
            try
            {
                session.PostEvent(new DlDisconnectRequest());

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(InterlinkDisconnectGrace);
                // Poll the state too (covers a DISC that completes without a signal we
                // subscribed for, and lets us exit the moment it is Disconnected).
                while (!cts.IsCancellationRequested &&
                       !disconnected.Task.IsCompleted &&
                       !string.Equals(session.CurrentState, "Disconnected", StringComparison.Ordinal))
                {
                    try { await Task.Delay(50, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                session.DataLinkSignalEmitted -= OnSignal;
            }
            var neighbourText = session.Context.Remote.ToString();
            LogInterlinkClosed(neighbourText);
        }
        catch
        {
            // Best-effort teardown; never throw while tearing an interlink down.
        }
    }

    /// <inheritdoc/>
    public NetRomRoutingSnapshot Snapshot()
    {
        if (!config.Enabled)
        {
            return NetRomRoutingSnapshot.Empty;
        }

        NetRomRoutingSnapshot snapshot = table.Snapshot();

        // The rate each way beside a neighbour, where the port's transport measures it (plan-962
        // A7). A port with no rate source, or a neighbour it has not measured, leaves both null -
        // byte-for-byte the old snapshot for every other kind.
        NetRomNeighbour[] neighbours = [.. snapshot.Neighbours.Select(WithRate)];
        return snapshot with { Neighbours = neighbours };

        NetRomNeighbour WithRate(NetRomNeighbour neighbour)
        {
            if (!attachments.TryGetValue(neighbour.PortId, out Attachment? attachment)
                || attachment.RateSource is not { } source
                || source.RateFor(neighbour.Neighbour.ToString()) is not { } rate)
            {
                return neighbour;
            }

            return neighbour with
            {
                RateOutBitsPerSecond = rate.RateOutBitsPerSecond,
                RateBackBitsPerSecond = rate.RateBackBitsPerSecond,
            };
        }
    }

    /// <summary>Age the routing table by one obsolescence tick (test-driven decay).</summary>
    public int Sweep() => config.Enabled ? table.Sweep() : 0;

    // (Re)arm the debounce so the table is persisted shortly after the last ingest.
    private void ArmPersist() => persistTimer?.Change(PersistDebounce, Timeout.InfiniteTimeSpan);

    // Persist the current table snapshot. No-op without a store; resilient - the store
    // swallows + logs its own faults and we guard here too, so a persist can never
    // disturb the node.
    private void SaveSnapshot()
    {
        if (store is null || !config.Enabled)
        {
            return;
        }
        try
        {
            store.Save(table.Snapshot(), timeProvider.GetUtcNow());
        }
        catch (Exception ex)
        {
            LogPersistFault(ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "NET/ROM: restored {Destinations} destination(s) + {Neighbours} neighbour(s) from the routing store (obsolescence aged {Decay} interval(s)).")]
    private partial void LogRestored(int destinations, int neighbours, int decay);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "NET/ROM: failed to persist the routing table; continuing in-memory.")]
    private partial void LogPersistFault(Exception ex);

    // ─── L3: the read-only tap ──────────────────────────────────────────

    private void OnFrameTraced(string portId, Callsign myCall, Ax25FrameEventArgs e)
    {
        try
        {
            if (e.Direction != FrameDirection.Received)
            {
                return;
            }
            var frame = e.Frame;
            if (!frame.IsUi || frame.Pid != Ax25Frame.PidNetRom || !IsNodesDestination(frame.Destination.Callsign))
            {
                return;
            }

            var originator = frame.Source.Callsign;
            var originatorText = originator.ToString();
            if (!NodesBroadcast.TryParse(frame.Info.Span, out var broadcast))
            {
                LogUnparseable(portId, originatorText);
                return;
            }

            // Per-port QUALITY + MINQUAL (BPQ per-port QUALITY / MINQUAL): the directly-heard
            // neighbour on this port gets the port's configured quality, and a route learned via
            // this broadcast is kept only if it derives at/above the port's MINQUAL floor (both
            // null ⇒ the table-wide defaults - byte-for-byte the prior behaviour).
            attachments.TryGetValue(portId, out var att);
            int? portQuality = att?.NeighbourQuality;
            int? portMinQuality = att?.MinQuality;
            NoteLocalAppCalls(broadcast.Entries.Select(e => e.Destination));
            table.Ingest(originator, myCall, portId, broadcast, portQuality, portMinQuality);
            LogHeard(portId, originatorText, broadcast.SenderAlias, broadcast.Entries.Count);
            ArmPersist();
        }
        catch (Exception ex)
        {
            LogTapFault(ex, portId);
        }
    }

    private static bool IsNodesDestination(Callsign dest)
        => dest.Ssid == 0 && string.Equals(dest.Base, NodesBroadcast.NodesDestination, StringComparison.Ordinal);

    // ─── L3: origination + obsolescence (the NODESINTERVAL tick) ────────

    private void OnInterval()
    {
        try
        {
            // Refresh the app callsigns first, so the sweep drops any route to one that became
            // local since it was learned (an app enabled at runtime, packet.net#954).
            ReadAppAdverts();
            int purged = Sweep();
            if (purged > 0)
            {
                LogSwept(purged);
            }

            // The NODESINTERVAL sweep may have aged out the last INP3 route to some
            // destination (table.Sweep populates recentlyWithdrawn). Escalate those to the
            // scheduler NEGATIVE so the withdrawal fans out promptly rather than waiting for
            // the periodic RIF. Also nudge the INP3 ticks so a node whose own 1 s timer is
            // somehow starved still makes progress on the coarse cadence. No-op when INP3 is
            // off (inp3 == null). (The 1 s Inp3Host timer is the primary driver - design §5.)
            inp3?.OnNodesInterval();

            if (config.Broadcast)
            {
                BroadcastNodes();
            }

            // Persist the freshly-aged table (no-op without a store).
            SaveSnapshot();
        }
        catch (Exception ex)
        {
            LogSweepFault(ex);
        }
    }

    /// <summary>
    /// Originate our NODES broadcast on every attached port that has the per-port switch on
    /// (<c>nodesBroadcast</c>, #929): our alias + the best route to each advertisable
    /// destination (OBSMIN-gated). Sent as UI frames (dest <c>NODES</c>, PID 0xCF). Nothing
    /// goes out unless <see cref="NetRomConfig.Broadcast"/> is on too (the node-wide master).
    /// Exposed so a test can drive a broadcast deterministically without waiting on the
    /// interval timer.
    /// </summary>
    public void BroadcastNodes()
    {
        if (!config.Enabled || !config.Broadcast || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        // The per-port switch (#929, default off): a port without it never carries our NODES.
        // This is the only NODES origination path; an axudp-multipoint port's fan-out to its
        // broadcast peers happens below the listener, so gating the port gates every peer.
        var sendOn = new List<Attachment>();
        foreach (var portId in AttachedPortIdsInOrder())
        {
            if (attachments.TryGetValue(portId, out var attachment) && attachment.NodesBroadcast)
            {
                sendOn.Add(attachment);
            }
        }
        if (sendOn.Count == 0)
        {
            LogBroadcastNoPorts();
            return;
        }

        var learned = table.BuildAdvertisement(routingOptions.ObsoleteMinimum);
        var alias = ResolveAlias();

        // Opt-in app aliases (docs/app-packages.md § Application packet identity): append each
        // enabled app whose owner set netrom.alias, advertised AT our node (best-neighbour =
        // nodeCall) so a station C's the alias and routes to us, then to the app. Absent source
        // (or no aliases) ⇒ nothing extra - the off-by-default, anti-noise behaviour. Composes
        // with the learned routes + the implicit node-self advert (the UI frame's source call).
        // Quality 0 means "not in NODES", as BPQ's APPLICATION line does (cMain.c only builds a
        // NODES entry for an APPLCALL with APPLQUAL > 0, packet.net#939). Such an app is still one
        // of ours: ReadAppAdverts has noted its callsign, so circuits to it end here and routes
        // to it are never learned.
        var appAdverts = ReadAppAdverts().Where(e => e.Quality > 0).ToList();
        var entries = appAdverts.Count == 0 ? learned : [.. learned, .. appAdverts];

        var dest = new Callsign(NodesBroadcast.NodesDestination, 0);

        // The entry list is identical on every port, but the FRAMING is per-port: a port with
        // a NODESPACLEN cap fragments the same entries into more, smaller UI frames so a large
        // NODES table stays robust on a slow/shared channel. A port with no cap (the default)
        // uses the canonical structural limit (11 entries/frame) - byte-for-byte today's
        // behaviour. Build once per port so the cap is honoured per port.
        foreach (var attachment in sendOn)
        {
            var frames = NodesBroadcastBuilder.Build(alias, entries, attachment.NodesPaclen);
            foreach (var info in frames)
            {
                _ = SendUiSafe(attachment.Listener, dest, info, attachment.PortId);
            }
        }
        LogBroadcast(alias, entries.Count, sendOn.Count);
    }

    // Read the app adverts and remember every callsign they name as one this node terminates
    // NET/ROM traffic for (packet.net#931). A source that throws (package discovery failing)
    // reads as "no adverts" and is logged, so neither a broadcast nor a transit Connect Request
    // on the receive path is lost to it (packet.net#954).
    private IReadOnlyList<NodesBroadcastBuilder.Entry> ReadAppAdverts()
    {
        IReadOnlyList<NodesBroadcastBuilder.Entry> appAdverts;
        try
        {
            appAdverts = AppAdvertSource?.Invoke() ?? [];
        }
        catch (Exception ex)
        {
            LogAppAdvertFault(ex);
            return [];
        }
        foreach (var entry in appAdverts)
        {
            localAppCalls.TryAdd(entry.Destination, 0);
        }
        return appAdverts;
    }

    // The attached-app lookup, with a throwing hook read as "no app attached" (logged).
    private Func<INodeConnection, Task>? TryResolveInboundApp(Callsign call)
    {
        try
        {
            return ResolveInboundApp?.Invoke(call);
        }
        catch (Exception ex)
        {
            LogAppAdvertFault(ex);
            return null;
        }
    }

    /// <summary>
    /// Re-read the app adverts into the set of this node's app callsigns and drop any learned or
    /// restored route to one (packet.net#954). The composition root calls this once the app
    /// wiring is in place and after each config reconcile (an app enabled or disabled, an alias
    /// edit), so NODES ingest itself never touches the package catalog.
    /// </summary>
    public void RefreshLocalAppCalls()
    {
        ReadAppAdverts();
        int dropped = table.ForgetLocalDestinations();
        if (dropped > 0)
        {
            LogForgotLocalAppRoutes(dropped);
            ArmPersist();
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "NET/ROM: dropped {Count} route(s) to this node's own app callsigns.")]
    private partial void LogForgotLocalAppRoutes(int count);

    // Before a NODES or INP3 ingest: note any advertised destination that an app is attached to
    // right now, so the table (which only reads localAppCalls, under its lock) skips it
    // (packet.net#954). An in-memory lookup, done outside the table lock because it reaches into
    // the supervisor. Advertised app callsigns are already in the set: every broadcast and
    // RefreshLocalAppCalls read the adverts, so an alias is known before it goes on the air.
    private void NoteLocalAppCalls(IEnumerable<Callsign> destinations)
    {
        if (ResolveInboundApp is null)
        {
            return;
        }
        foreach (var destination in destinations)
        {
            if (!(nodeCallSet && destination.Equals(nodeCall))
                && !localAppCalls.ContainsKey(destination)
                && TryResolveInboundApp(destination) is not null)
            {
                localAppCalls.TryAdd(destination, 0);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "NET/ROM: could not read the local app callsigns; treating the call as not ours.")]
    private partial void LogAppAdvertFault(Exception ex);

    private async Task SendUiSafe(Ax25Listener listener, Callsign dest, byte[] info, string portId)
    {
        try
        {
            await listener.SendUiAsync(dest, info, Ax25Frame.PidNetRom).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogBroadcastFault(ex, portId);
        }
    }

    private string ResolveAlias()
    {
        // The node alias is unified with Identity.Alias (the single node-name concept).
        // Read the LIVE source first (C070) so an alias-only config edit reaches the next
        // broadcast; fall back to the value captured at construction when no source is set.
        //
        // The coalesce is on the PRESENCE of the delegate, not on its result (#727 item 7):
        // `NodeAliasSource?.Invoke() ?? nodeAlias` silently reinstated the boot-time capture
        // whenever the live source returned null, so CLEARING identity.alias never reached the
        // air - every later NODES broadcast still advertised the alias the node booted with.
        // A wired source is authoritative including when it says "no alias".
        var alias = NodeAliasSource is { } src ? src() : nodeAlias;
        if (!string.IsNullOrWhiteSpace(alias))
        {
            return alias!;
        }
        // Fall back to the node callsign base (the first 6 chars reach the wire).
        return nodeCallSet ? nodeCall.Base : string.Empty;
    }

    // ─── L4: interlink session tap + inbound circuits ───────────────────

    private void OnSessionAccepted(string portId, Ax25Session session)
    {
        // Attach the NET/ROM data tap to this session exactly once. The tap feeds
        // PID-0xCF DL-DATA indications into the circuit manager; the console
        // (Ax25NodeConnection) ignores 0xCF, so the two coexist on one session. We
        // record the session as an interlink only when it actually carries NET/ROM
        // (on the first 0xCF datagram) so a plain console session is never mistaken
        // for one.
        if (circuits is null || !tapped.TryAdd(session, 0))
        {
            return;
        }

        var listener = attachments.TryGetValue(portId, out var a) ? a.Listener : null;
        var peer = session.Context.Remote;
        // The interlink is keyed by the ADJACENCY this session runs on, so the same station
        // calling in on a second port opens a second interlink instead of losing the race to
        // whichever port carried the first 0xCF datagram.
        var key = new NeighbourKey(portId, peer);
        if (a is not null && session.Context.Local.Equals(a.MyCall))
        {
            accepted[key] = session;
        }

        // The tap is declared as a self-referencing local so it can DETACH itself on
        // disconnect. A cached Ax25Session is reused across disconnect/reconnect (the
        // listener re-runs figc4.1 on a re-SABM and re-fires SessionAccepted), so if
        // the tap merely dropped its `tapped` membership on disconnect, the next
        // accept would add a SECOND closure to the same session and every inbound
        // datagram would be processed twice. (Today the lower layers absorb it - the
        // circuit dedups a stale-sequence datagram and byPeerKey dedups a Connect
        // Request - so it's currently benign, but a duplicated tap is a latent
        // footgun on exactly the fresh/re-established interlinks this guards.) Detach
        // on disconnect + remove from `tapped`, so a reconnect re-attaches exactly one.
        EventHandler<DataLinkSignal> tap = null!;
        tap = (_, sig) =>
        {
            if (sig is DataLinkDataIndication di && di.Pid == Ax25Frame.PidNetRom)
            {
                // First 0xCF data → this is an interlink; remember the session so our
                // outbound datagrams to this neighbour reuse it.
                if (listener is not null)
                {
                    interlinks.TryAdd(key, new Interlink(listener, session));
                }
                EnqueueInterlinkData(portId, session.Context.Remote, di.Info);
            }
            else if (sig is DataLinkDisconnectIndication or DataLinkDisconnectConfirm)
            {
                session.DataLinkSignalEmitted -= tap;
                tapped.TryRemove(session, out byte _);
                accepted.TryRemove(KeyValuePair.Create(key, session));
                if (interlinks.TryGetValue(key, out var link) && ReferenceEquals(link.Session, session))
                {
                    interlinks.TryRemove(key, out Interlink? _);
                }
            }
        };
        session.DataLinkSignalEmitted += tap;
    }

    private void EnqueueInterlinkData(string portId, Callsign fromNeighbour, ReadOnlyMemory<byte> info)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        // Copy: the signal's Info points into the transport's receive buffer, which is reused
        // after the session's dispatch returns.
        inboundInterlinkData.Enqueue(new InboundInterlinkData(portId, fromNeighbour, info.ToArray()));
        ScheduleInboundDrain();
    }

    private void ScheduleInboundDrain()
    {
        if (Interlocked.CompareExchange(ref inboundDrainScheduled, 1, 0) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(
                static state => ((NetRomService)state!).DrainInboundInterlinkData(), this, preferLocal: false);
        }
    }

    private void DrainInboundInterlinkData()
    {
        try
        {
            while (inboundInterlinkData.TryDequeue(out InboundInterlinkData item))
            {
                if (Volatile.Read(ref disposed) != 0)
                {
                    while (inboundInterlinkData.TryDequeue(out _))
                    {
                    }
                    return;
                }
                ProcessInterlinkData(item.PortId, item.FromNeighbour, item.Info);
            }
        }
        finally
        {
            Volatile.Write(ref inboundDrainScheduled, 0);
            // A datagram enqueued after the loop's last TryDequeue and before the flag cleared
            // found the flag still set and did not schedule a drain; arm one now.
            if (!inboundInterlinkData.IsEmpty && Volatile.Read(ref disposed) == 0)
            {
                ScheduleInboundDrain();
            }
        }
    }

    private void ProcessInterlinkData(string portId, Callsign fromNeighbour, ReadOnlyMemory<byte> info)
    {
        try
        {
            // ── INP3 taps come FIRST, and only when the overlay is on (inp3 != null ⇔
            //    config.Inp3.Enabled). A RIF (0xFF-led) or an L3RTT (a NetRomPacket to
            //    L3RTT-0) must be peeled off here so it can NEVER reach circuits /
            //    forwarding. When the frame is consumed, we return; otherwise we fall
            //    through to the existing L4 dispatch with the already-parsed packet
            //    (no double-parse). See docs/netrom-inp3-host-integration-design.md §3.2.
            if (inp3 is not null)
            {
                if (DispatchInp3(portId, fromNeighbour, info, out var l4Packet))
                {
                    return;   // consumed as a RIF or an L3RTT (or dropped as malformed) - never L4.
                }
                if (l4Packet is not null)
                {
                    DispatchL4(l4Packet, fromNeighbour, portId);   // a normal L4 datagram - reuse the parsed packet.
                }
                return;
            }

            // ── INP3 off: EXACTLY today's body, unchanged (the default-off guarantee).
            if (circuits is null)
            {
                return;
            }
            if (!NetRomPacket.TryParse(info.Span, out var packet))
            {
                return;
            }
            DispatchL4(packet!, fromNeighbour, portId);
        }
        catch (Exception ex)
        {
            var peerText = fromNeighbour.ToString();
            LogInterlinkFault(ex, peerText);
        }
    }

    // The existing dest-==-us → circuits / else forward switch, extracted verbatim so it
    // is shared by the INP3-on and INP3-off paths (a pure extract-method; no behaviour
    // change). L3 dispatch mirrors BPQ L4Code.c: a datagram addressed to this node
    // terminates here (up to the L4 circuit layer); one addressed to another node is
    // forwarded toward its destination (the network-layer routing role); an endpoint-only
    // node silently drops it (we don't relay third-party traffic we didn't opt into).
    private void DispatchL4(NetRomPacket packet, Callsign receivedFrom, string portId)
    {
        if (circuits is null)
        {
            return;
        }
        if (nodeCallSet && packet.Network.Destination.Equals(nodeCall))
        {
            DispatchToCircuits(packet, portId, receivedFrom);
        }
        else if (IsLocalAppCall(packet))
        {
            // Addressed to one of our applications' callsigns (BPQ's APPLCALL): it ends here,
            // and OnIncomingCircuit hands a new circuit to the app, or refuses it.
            DispatchToCircuits(packet, portId, receivedFrom);
        }
        else if (ForwardEnabled)
        {
            ForwardDatagram(packet, receivedFrom);
        }
    }

    // Hand a datagram addressed to us to the circuit layer with the arrival port and neighbour
    // visible to OnIncomingCircuit: the manager raises IncomingCircuit synchronously, on this
    // thread, for a Connect Request. AsyncLocal, not a field, because two ports' pumps run at once.
    private void DispatchToCircuits(NetRomPacket packet, string portId, Callsign receivedFrom)
    {
        IncomingRoute? previous = incomingCircuitRoute.Value;
        incomingCircuitRoute.Value = new IncomingRoute(portId, receivedFrom);
        try
        {
            circuits!.OnPacket(packet);
        }
        finally
        {
            incomingCircuitRoute.Value = previous;
        }
    }

    // Whether a datagram is addressed to a local application's callsign. A callsign already
    // known as one is a set lookup. Otherwise only a Connect Request looks further: an app
    // attached to that callsign right now, or one this node advertises an alias for (the
    // advert read can touch the disk, so ordinary transit traffic never pays for it).
    private bool IsLocalAppCall(NetRomPacket packet)
    {
        var destination = packet.Network.Destination;
        if (localAppCalls.ContainsKey(destination))
        {
            return true;
        }
        if (packet.Transport.Opcode != NetRomOpcode.ConnectRequest)
        {
            return false;
        }
        if (TryResolveInboundApp(destination) is not null)
        {
            localAppCalls.TryAdd(destination, 0);
            return true;
        }
        return ReadAppAdverts().Any(e => e.Destination.Equals(destination));
    }

    /// <summary>
    /// Forward a transit datagram (one whose destination node is not us) one hop
    /// toward its destination, mirroring the BPQ <c>L4Code.c</c> forward decision:
    /// decrement the hop-limit TTL (discard at zero), cap it, drop a datagram that
    /// has looped back to its own origin, resolve the destination's best next-hop
    /// neighbour that is not the one it just arrived from (don't bounce it straight
    /// back), ensure the interlink to that neighbour, and re-send. Synchronous when
    /// the interlink is already up (the common transit path - preserves datagram
    /// order); a cold-start interlink is dialled on a background task first.
    /// </summary>
    // The resolved INP3 forwarding/selection preference (BPQ PREFERINP3ROUTES). False
    // unless the overlay is constructed (inp3 != null ⇒ inp3.enabled + connect) AND the
    // operator flipped the knob - so forward + connect route by quality byte-for-byte as
    // today by default, even with the overlay on for awareness. When the overlay is off no
    // INP3 route is ever ingested, so this is moot; gating on `inp3 is not null` makes the
    // default-off guarantee explicit at the selection seam.
    private bool PreferInp3Routes => inp3 is not null && config.Inp3.PreferInp3Routes;

    // The active route to a destination under the INP3 selection policy (the connect /
    // best-route-forward next hop): the lowest-target-time INP3 route when the overlay is on,
    // the knob is set, and the destination holds a time-route; otherwise the best-quality
    // route, exactly as today. Null when the destination has no usable route. Shares
    // Inp3RouteSelector with the forward path's SelectInp3NextHop so the two agree.
    /// <summary>
    /// The route a connect to <paramref name="target"/> (alias or callsign) would use right now,
    /// or null when there is none. Same selection <see cref="ConnectCircuitAsync"/> makes; used
    /// to tell the user which neighbour and port the circuit is going out on.
    /// </summary>
    public NetRomRoute? ActiveRouteFor(string target)
    {
        var dest = table.Snapshot().ResolveDestination(target);
        return dest is null ? null : SelectActiveRoute(dest);
    }

    private NetRomRoute? SelectActiveRoute(NetRomDestination destination) =>
        Inp3RouteSelector.SelectActiveRoute(destination, PreferInp3Routes);

    private void ForwardDatagram(NetRomPacket packet, Callsign receivedFrom)
    {
        // The forward decision (TTL decrement/cap, loop guard, next-hop resolution)
        // is the pure NetRomForwarding.Decide; this method does only the I/O it asks
        // for. destText is a local (not an inline log arg) so it isn't evaluated when
        // the trace is disabled (CA1873).
        var destText = packet.Network.Destination.ToString();
        var decision = NetRomForwarding.Decide(packet, receivedFrom, nodeCall, table.Snapshot(), circuitOptions.TimeToLive, config.ForwardMode, PreferInp3Routes);

        switch (decision.Outcome)
        {
            case NetRomForwarding.ForwardOutcome.DropTtlExpired:
                Interlocked.Increment(ref droppedTtl);
                LogForwardTtlExpired(destText);
                return;
            case NetRomForwarding.ForwardOutcome.DropLooped:
                Interlocked.Increment(ref droppedLooped);
                LogForwardLoop(destText);
                return;
            case NetRomForwarding.ForwardOutcome.DropNoRoute:
                Interlocked.Increment(ref droppedNoRoute);
                LogForwardNoRoute(destText);
                return;
        }

        // The decision names the ADJACENCY, not just the station: the selected route's port is
        // the link this datagram leaves on, so the interlink lookup is exact.
        var neighbour = decision.NextHopKey;
        var forwarded = decision.Packet;

        // Count the forward once the decision resolved a next hop - the datagram is on its way
        // toward the destination whether the interlink is hot (sent now) or cold (dialled then
        // sent). Bytes are the encoded L3 PDU length. A cold interlink that ultimately can't be
        // raised is rare and still counts as a forward attempt accepted by routing.
        Interlocked.Increment(ref forwardedFrames);
        Interlocked.Add(ref forwardedBytes, forwarded.ToBytes().Length);

        // If the interlink is already up, send now (in order); otherwise dial it on a
        // background task and send when it comes up.
        if (TrySendOverInterlink(neighbour, forwarded))
        {
            var neighbourText = neighbour.ToString();
            LogForwarded(destText, neighbourText, forwarded.Network.TimeToLive);
            return;
        }

        _ = ForwardOverColdInterlinkAsync(forwarded, neighbour);
    }

    private async Task ForwardOverColdInterlinkAsync(NetRomPacket forwarded, NeighbourKey neighbour)
    {
        var neighbourText = neighbour.ToString();
        try
        {
            await EnsureInterlinkAsync(neighbour, CancellationToken.None).ConfigureAwait(false);
            if (TrySendOverInterlink(neighbour, forwarded))
            {
                var destText = forwarded.Network.Destination.ToString();
                LogForwarded(destText, neighbourText, forwarded.Network.TimeToLive);
            }
            else
            {
                LogNoInterlink(neighbourText);
            }
        }
        catch (Exception ex)
        {
            LogSendFault(ex);
        }
    }

    /// <summary>Send an encoded datagram over the existing interlink to the adjacency
    /// <paramref name="neighbour"/>. Returns <c>false</c> if no interlink is up.</summary>
    private bool TrySendOverInterlink(NeighbourKey neighbour, NetRomPacket packet)
        => TrySendOverInterlinkBytes(neighbour, packet.ToBytes());

    /// <summary>
    /// Send raw 0xCF info-field bytes over an existing interlink to
    /// <paramref name="neighbour"/> - the byte-shaped sibling of
    /// <see cref="TrySendOverInterlink"/>, used by the INP3 host because a RIF is an
    /// <c>Inp3Rif</c> (not a <see cref="NetRomPacket"/>) and an L3RTT frame is already
    /// bytes. Both funnel to the same <c>SendData(session, bytes, 0xCF)</c> seam L4 uses.
    /// Returns <c>false</c> if no interlink is up (the INP3 cold-interlink policy is
    /// drop-don't-dial - design §4.1, so the host treats false as "not probed/advertised
    /// this round," not a failure). A test seam (<see cref="interlinkSendSinkForTest"/>)
    /// captures the bytes instead of touching a real listener when set.
    /// </summary>
    private bool TrySendOverInterlinkBytes(NeighbourKey neighbour, byte[] info)
    {
        if (interlinkSendSinkForTest is { } sink)
        {
            return sink(neighbour, info);
        }
        if (interlinks.TryGetValue(neighbour, out var link) && link.Session is not null && link.Listener is not null)
        {
            link.Listener.SendData(link.Session, info, Ax25Frame.PidNetRom);
            return true;
        }
        return false;
    }

    // Every live interlink to `neighbour`, best first: the routing table's preference (its best
    // adjacency to that station) leads, then any remaining live links in canonical port order.
    // Used where the caller genuinely means "the station", not "this link" - replying to a peer
    // over the session its datagram arrived on, and the INP3 selected-link rule.
    private List<NeighbourKey> LiveInterlinksTo(Callsign neighbour)
    {
        var keys = interlinks.Keys.Where(k => k.Callsign.Equals(neighbour)).ToList();
        if (keys.Count <= 1)
        {
            return keys;
        }
        var preferred = table.BestNeighbourPort(neighbour);
        return keys
            .OrderByDescending(k => string.Equals(k.PortId, preferred, StringComparison.Ordinal))
            .ThenBy(k => PortRankOf(k.PortId))
            .ThenBy(k => k.PortId, StringComparer.Ordinal)
            .ToList();
    }

    // Test seam (InternalsVisibleTo Packet.Node.Tests): when set, every interlink send
    // (L4 and INP3) is captured here instead of being posted to a real Ax25Session, so a
    // deterministic node test can drive the INP3 host on a FakeTimeProvider and assert what
    // went on the wire without standing up real AX.25 handshakes. Returns the "did it send"
    // result TrySendOverInterlinkBytes would have returned (true = an interlink was up).
    internal Func<NeighbourKey, byte[], bool>? interlinkSendSinkForTest;

    // Test seam (InternalsVisibleTo Packet.Node.Tests): drive ONE interlink dial directly,
    // exercising the capability-cache wiring in EnsureInterlinkAsync (PlanDial → the dial →
    // RecordOutcome-on-return / no-record-on-throw) without standing up the full L4 circuit
    // machinery a public ConnectCircuitAsync would pull in. Behaviour-identical to the dial
    // ConnectCircuitAsync performs; it just stops once the interlink is up (or rethrows).
    internal Task EnsureInterlinkForTestAsync(NeighbourKey neighbour, CancellationToken ct = default)
        => EnsureInterlinkAsync(neighbour, ct);

    // The shared neighbour-down path. With INP3 off (inp3 == null) this is EXACTLY today's
    // table.MarkNeighbourDown - the L4 dial-failure failover, byte-for-byte. With INP3 on it
    // additionally drops the engine's per-neighbour timing state and escalates every
    // destination that just lost its last INP3 route to the scheduler (NEGATIVE → immediate
    // fan-out), so an L4 dial failure also propagates the INP3 withdrawal promptly. The 180 s
    // INP3 reflection-timeout uses Inp3Host's own NeighbourDown handler (which calls this too).
    // Takes the ADJACENCY: a dial that fails on one band drops that link's routes only, so the
    // very next selection can pick the same station on another port. The INP3 engine is still
    // keyed by callsign (the deliberate interim, docs/netrom-multiport-neighbours.md §4), so its
    // per-neighbour timing state is dropped only when NO link to that station survives - a
    // failover between bands must not throw away a measured SNTT that is still valid.
    private int MarkNeighbourDownShared(NeighbourKey neighbour)
    {
        int dropped = table.MarkNeighbourDown(neighbour);
        if (inp3 is not null && table.BestNeighbourPort(neighbour.Callsign) is null)
        {
            inp3.OnNeighbourGone(neighbour.Callsign);
        }
        return dropped;
    }

    private void OnIncomingCircuit(object? sender, IncomingCircuitEventArgs e)
    {
        // The first hop is the neighbour the Connect Request arrived from, on the port it
        // arrived on - not e.RemoteNode, which is the far node the circuit ends at and can be
        // several hops away. Note it before anything can send, so the circuit's level 4 timer is
        // set from that link's T1 (plan-962 A7).
        if (incomingCircuitRoute.Value is { } arrival)
        {
            NoteCircuitHop(e.Circuit, new NeighbourKey(arrival.PortId, arrival.From));
        }

        // A remote opened a circuit to us. If a console hook is wired, bridge it to a
        // fresh node console so the routed user reaches the prompt.
        var userText = e.OriginatingUser.ToString();
        var remoteNodeText = e.RemoteNode.ToString();

        // A circuit addressed to an application's callsign goes to that application, exactly
        // as an inbound AX.25 connect to the callsign would (packet.net#931).
        if (!(nodeCallSet && e.LocalCall.Equals(nodeCall)) && localAppCalls.ContainsKey(e.LocalCall))
        {
            OnIncomingAppCircuit(e, userText, remoteNodeText);
            return;
        }

        LogInboundCircuit(remoteNodeText, userText);

        var runConsole = RunInboundConsole;
        if (runConsole is null)
        {
            // No console bridge - just accept the circuit (useful for transit/tests).
            CircuitManager.AcceptIncoming(e);
            return;
        }

        // Subscribe the connection's data tap BEFORE accepting, so no inbound Info
        // that races the connect-ack can be delivered before there is a reader (the
        // connection subscribes circuit.DataReceived in its constructor).
        var connection = new NetRomNodeConnection(e.Circuit, e.OriginatingUser);
        CircuitManager.AcceptIncoming(e);
        _ = Task.Run(async () =>
        {
            await using (connection.ConfigureAwait(false))
            {
                try
                {
                    await runConsole(connection, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogConsoleFault(ex, userText);
                }
            }
        }, CancellationToken.None);
    }

    // Hand an inbound circuit for an application's callsign to that application. When no app
    // is attached to the callsign (stopped, disabled, or not yet bound), refuse it the way
    // LinBPQ refuses a connect to an application that is not available (L4Code.c SendConNAK):
    // a Connect Acknowledge with the choke (busy) bit set, from the application's callsign.
    private void OnIncomingAppCircuit(IncomingCircuitEventArgs e, string userText, string remoteNodeText)
    {
        var appText = e.LocalCall.ToString();
        var handler = ResolveInboundApp?.Invoke(e.LocalCall);
        if (handler is null || circuits is null)
        {
            LogInboundAppCircuitRefused(appText, remoteNodeText, userText);
            circuits?.RefuseIncoming(e);
            return;
        }

        LogInboundAppCircuit(appText, remoteNodeText, userText);

        // Subscribe the connection's data tap before accepting, as for the console.
        var connection = new NetRomNodeConnection(e.Circuit, e.OriginatingUser);
        CircuitManager.AcceptIncoming(e);
        _ = Task.Run(async () =>
        {
            try
            {
                // The handler owns the connection once it returns (it pumps it in the
                // background and disposes it when the app closes), as on the AX.25 path.
                await handler(connection).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogAppCircuitFault(ex, appText, userText);
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // teardown best effort
                }
            }
        }, CancellationToken.None);
    }

    // ─── L4: outbound circuit origination (connect-routing) ─────────────

    /// <summary>
    /// Open a NET/ROM L4 circuit to <paramref name="destinationNode"/> on behalf of
    /// <paramref name="originatingUser"/>, routing it via the best neighbour the
    /// routing table knows, and await it reaching Connected (or fail). Returns the
    /// circuit wrapped as an <see cref="INodeConnection"/> the console relays
    /// against. Throws if connect-routing is disabled, there is no route, or the
    /// circuit is refused / times out.
    /// </summary>
    public async Task<INodeConnection> ConnectCircuitAsync(
        NetRomDestination destination, Callsign originatingUser, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (circuits is null || !nodeCallSet)
        {
            throw new InvalidOperationException("NET/ROM connect-routing is not enabled on this node.");
        }
        var destCall = destination.Destination;

        // Failover loop: try the best route; if the interlink to its neighbour can't
        // be raised (the neighbour is down), EnsureInterlinkAsync has already marked
        // that neighbour down - which drops its routes from the table - so re-resolve
        // the destination's now-best route and try again, until one connects or the
        // destination has no routes left. This is the connect-side of the link-down
        // failover signal: a `connect <alias>` re-routes around a dead next hop
        // instead of failing outright. Bounded by the dwindling route set (each
        // failure removes a route) with a hard cap as a backstop.
        for (int attempt = 0; attempt < 1 + NetRomRoutingOptions.Default.MaxRoutesPerDestination; attempt++)
        {
            var liveDest = table.Snapshot().ResolveDestination(destCall.ToString());
            var best = (liveDest is null ? null : SelectActiveRoute(liveDest))
                ?? throw (attempt == 0
                    ? new NetRomNoRouteException(destCall.ToString(), $"no usable NET/ROM route to {destCall}.")
                    : new NetRomNoRouteException(destCall.ToString(),
                        $"no NET/ROM next hop to {destCall} answered (all {attempt} tried are down).", nextHopsFailed: true));

            try
            {
                // Ensure the interlink to the best route's ADJACENCY is up before originating -
                // the route names both the station and the port, so the SABM leaves on the band
                // the route was learned on.
                await EnsureInterlinkAsync(best.Key, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // EnsureInterlinkAsync marked that adjacency down already; loop to the
                // next-best route - which may be the SAME station on another port. If that was
                // the last route, the next ResolveDestination returns null → the throw above
                // surfaces the no-route failure.
                var failedNeighbour = best.Key.ToString();
                var failedDest = destCall.ToString();
                LogConnectFailoverRetry(failedNeighbour, failedDest, ex);
                continue;
            }

            return await OriginateCircuitAsync(destCall, originatingUser, best.Key, ct).ConfigureAwait(false);
        }

        throw new NetRomNoRouteException(destCall.ToString(),
            $"no NET/ROM next hop to {destCall} answered (all next hops are down).", nextHopsFailed: true);
    }

    private async Task<INodeConnection> OriginateCircuitAsync(
        Callsign destCall, Callsign originatingUser, NeighbourKey firstHop, CancellationToken ct)
    {
        var circuit = circuits!.OpenCircuit(destCall);

        // The route being followed names the first hop, so its link's T1 can hold the level 4
        // timer up before the circuit sends anything (plan-962 A7).
        NoteCircuitHop(circuit, firstHop);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        circuit.Connected += () => connected.TrySetResult();
        circuit.Closed += r => connected.TrySetException(new NetRomCircuitFailedException(destCall, r));

        var connection = new NetRomNodeConnection(circuit, destCall);
        circuit.Connect(originatingUser);

        // Wait for Connected (or close), bounded by the cancellation token.
        using (ct.Register(() => connected.TrySetCanceled(ct)))
        {
            try
            {
                await connected.Task.ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        return connection;
    }

    private async Task EnsureInterlinkAsync(NeighbourKey key, CancellationToken ct)
    {
        if (interlinks.TryGetValue(key, out var existing) && existing.Session is { } s &&
            !string.Equals(s.CurrentState, "Disconnected", StringComparison.Ordinal))
        {
            return;   // already up
        }

        interlinkDials[key] = 0;
        try
        {
            await DialInterlinkAsync(key, ct).ConfigureAwait(false);
        }
        finally
        {
            interlinkDials.TryRemove(key, out _);
        }
    }

    private async Task DialInterlinkAsync(NeighbourKey key, CancellationToken ct)
    {
        var neighbour = key.Callsign;

        // Which port this interlink leaves on is not a choice any more: it is in the KEY. The
        // caller reached here by following a route, and a route names its adjacency, so the SABM
        // leaves on the band that route was learned on. PC2's interim rule (last-heard port, else
        // the first attached port in canonical order) is superseded and gone - there is nothing
        // left to guess, and nothing left to log a "reason" for.
        //
        // A key naming a port that is not attached FAILS the dial rather than silently dialling
        // another band: dialling elsewhere would put the SABM on a channel the peer may not be
        // on, and would seed the per-(port, peer) capability cache for a port the link never used.
        // The caller's failover loop then tries the next route, which may be the same station on
        // a port that IS attached.
        if (!attachments.TryGetValue(key.PortId, out var attachment))
        {
            throw new InvalidOperationException(
                $"NET/ROM port '{key.PortId}' is not attached; cannot open an interlink to {neighbour} on it.");
        }

        // A link to the neighbour that is already up (it called our console, say) is the
        // interlink: take it, with nothing sent. A DL-CONNECT request on it would re-establish
        // the link (figc4.4 / figc4.5: SABM(E) on an up link, a §6.5 reset), discarding what
        // is in flight at both ends for no reason (packet.net#889). Only a session the port's
        // listener still serves (not one evicted, or left over from before a port restart),
        // and not one a close is draining: its DISC is coming.
        if (accepted.TryGetValue(key, out var live)
            && live.CurrentState is "Connected" or "TimerRecovery"
            && attachment.Listener.ActiveSessions.Contains(live)
            && !Ax25GracefulClose.IsClosing(live))
        {
            OnSessionAccepted(attachment.PortId, live);
            interlinks[key] = new Interlink(attachment.Listener, live);
            var liveText = key.ToString();
            LogInterlinkTakesLiveLink(liveText);
            return;
        }

        LogInterlinkEgress(neighbour, attachment.PortId);

        // Consult the port's declared link policy, then the per-peer capability cache, for this
        // dial. The default (all-auto, no cache) preserves today's behaviour exactly:
        // extended:false (mod-8 NET/ROM infrastructure) + PreConnectXid:true (the listener's
        // pre-connect-XID default, which the no-arg ConnectAsync overload was honouring). A
        // learned positive lets a known-extended neighbour go straight to SABME, and a learned
        // non-XID-answerer skips the pre-connect XID it would only stall on. The port's own
        // dial: v22 is the only thing that makes an interlink LEAD with SABME.
        var link = PortLinkPolicy?.Invoke(attachment.PortId);
        var plan = capabilityCache?.PlanDial(attachment.PortId, neighbour.ToString(), PeerDialPolicy.Interlink, link)
            ?? PeerCapabilityCache.PlanWithoutCache(PeerDialPolicy.Interlink, link);

        // Dial the interlink. Prefer the supervisor's claim-aware hook (so no console
        // is started against the neighbour - see OpenInterlink); fall back to a direct
        // listener dial when no supervisor is wired (unit tests). A dial that fails
        // (the neighbour never answered the SABM - ConnectAsync exhausts N2 and throws)
        // is the explicit link-down signal: mark the neighbour down so its now-dead
        // routes leave the table at once and the caller (forward / connect failover)
        // re-routes to an alternate next hop instead of re-dialling a link that isn't
        // there. A pre-dial setup fault (no port) is a local-config problem, not a
        // neighbour-down - only the dial itself is guarded.
        Ax25Session session;
        try
        {
            session = OpenInterlink is { } open
                ? await open(attachment.PortId, neighbour, plan, ct).ConfigureAwait(false)
                // NET/ROM interlinks are mod-8 infrastructure by default: dial v2.0 (SABM),
                // NOT the listener's PreferExtendedConnect default. The NET/ROM neighbour
                // population is overwhelmingly v2.0/mod-8 (BPQ/XRouter), and a peer that
                // silently ignores our SABME (e.g. BPQ's AXUDP NET/ROM port) makes the dial
                // exhaust N2 and throw instead of FRMR-degrading - breaking circuit
                // origination. The per-peer capability cache (above) makes this adaptive:
                // a neighbour learned-extended dials SABME, and a known non-XID-answerer
                // skips the pre-connect XID - but with no cache the plan is the conservative
                // mod-8 + pre-connect-XID default, byte-for-byte today's behaviour.
                : await attachment.Listener.ConnectAsync(
                    neighbour, attachment.Listener.MyCall, plan.Extended, plan.PreConnectXid, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only THIS adjacency is down. The same station on another port keeps its routes,
            // so the caller's failover can pick it up on the next attempt.
            int dropped = MarkNeighbourDownShared(key);
            var downText = key.ToString();
            LogNeighbourDown(downText, dropped);
            throw;
        }
        // The dial RETURNED a session - record the outcome (plan-aware: what we dialled +
        // what the resulting link observed). This is reached ONLY on a returned dial; the
        // catch above rethrows, so a dial that throws never records (no link ⇒ no signal).
        capabilityCache?.RecordOutcome(
            attachment.PortId, neighbour.ToString(),
            dialedExtended: plan.Extended, observedIsExtended: session.Context.IsExtended,
            dialedPreConnectXid: plan.PreConnectXid, observedSrejEnabled: session.Context.SrejEnabled);

        // Tap the session for inbound NET/ROM (the tap is idempotent - TryAdd guards
        // it - so OnSessionAccepted firing for the dial too is harmless).
        OnSessionAccepted(attachment.PortId, session);
        interlinks[key] = new Interlink(attachment.Listener, session);
        var neighbourText = key.ToString();
        LogInterlinkUp(neighbourText);
    }

    // The circuit manager's SendPacket sink: route a datagram to its destination
    // node's best neighbour over that neighbour's interlink.
    private void SendNetRomPacket(NetRomCircuit? circuit, NetRomPacket packet)
    {
        try
        {
            var dest = packet.Network.Destination;

            // Find the next-hop adjacency. Order: (1) a direct interlink to the destination node
            // itself - this covers replying to a peer over the very session its datagram arrived
            // on, even one that never broadcast NODES (e.g. a pure client); with the node
            // dual-homed there can be two such links, so we take the best by the routing table's
            // own preference, then canonical port order; (2) the best route in the routing table,
            // which names its own port; (3) the destination as a directly-heard neighbour, on its
            // best adjacency.
            NeighbourKey? neighbour = null;
            var direct = LiveInterlinksTo(dest);
            if (direct.Count > 0)
            {
                neighbour = direct[0];
            }
            else
            {
                var snap = table.Snapshot();
                var resolved = snap.Destinations.FirstOrDefault(d => d.Destination.Equals(dest));
                if ((resolved is null ? null : SelectActiveRoute(resolved)) is { } route)
                {
                    neighbour = route.Key;
                }
                else if (snap.BestNeighbourFor(dest) is { } adjacency)
                {
                    neighbour = new NeighbourKey(adjacency.PortId, dest);
                }
            }

            if (neighbour is null)
            {
                var destText = dest.ToString();
                LogNoRoute(destText);
                return;
            }

            // The hop this datagram actually leaves by is the circuit's first hop now: a route
            // change moves the level 4 timer with it, so a reroute onto a slow link cannot leave
            // the short timer of the fast one (plan-962 A7). Update only an entry that is still
            // there: a datagram that reaches the sink after its circuit closed must not re-add
            // the entry, because the Closed handler has already run and would never remove it.
            if (circuit is not null && circuitHops.TryGetValue(circuit, out NeighbourKey previousHop))
            {
                circuitHops.TryUpdate(circuit, neighbour.Value, previousHop);
                ApplyCircuitTimeout(circuit, neighbour.Value);
            }

            // The same send seam INP3 uses (and the one the deterministic tests capture): an
            // interlink that is not up is logged and dropped, never blocked on - the outbound
            // connect path has already raised it before the first datagram.
            if (!TrySendOverInterlinkBytes(neighbour.Value, packet.ToBytes()))
            {
                var neighbourText = neighbour.Value.ToString();
                LogNoInterlink(neighbourText);
            }
        }
        catch (Exception ex)
        {
            LogSendFault(ex);
        }
    }

    // --- The link's figures in the level 4 timer (plan-962 A7) ---

    /// <summary>
    /// Record the adjacency a circuit's first hop leaves on and hold its level 4 retransmit
    /// timeout at or above that link's T1. A circuit whose port has no rate source, or whose
    /// neighbour the modem has not measured, keeps the fixed
    /// <see cref="NetRomCircuitOptions.RetransmitTimeout"/>.
    /// </summary>
    private void NoteCircuitHop(NetRomCircuit circuit, NeighbourKey hop)
    {
        if (circuitHops.TryAdd(circuit, hop))
        {
            circuit.Closed += reason => circuitHops.TryRemove(circuit, out NeighbourKey _);

            // The circuit's own sink, so the hop it uses for each datagram is the one its timer
            // follows (the manager's default sink passes no circuit).
            circuit.SendPacket = packet => SendNetRomPacket(circuit, packet);
        }

        ApplyCircuitTimeout(circuit, hop);
    }

    // The circuit's timeout: the fixed figure, or the first hop's T1 when that is longer. The T1
    // is the modem's own link timer (ILinkRateSource.LinkTimerFor), so a level 4 retransmission
    // cannot beat the link's own reply wait. Without a measured back rate there is no honest T1,
    // so the fixed figure stands.
    private void ApplyCircuitTimeout(NetRomCircuit circuit, NeighbourKey hop)
    {
        TimeSpan timeout = circuitOptions.RetransmitTimeout;
        if (attachments.TryGetValue(hop.PortId, out Attachment? attachment)
            && attachment.RateSource is { } source
            && source.LinkTimerFor(hop.Callsign.ToString()) is { } t1
            && t1 > timeout)
        {
            timeout = t1;
        }

        circuit.RetransmitTimeout = timeout;
    }

    // The modem's figures for a neighbour changed: retime every live circuit whose first hop is
    // that adjacency. Raised inside the station's lock, so this copies the figure, sets a
    // timeout and returns - it never calls the station.
    private void OnRatesChanged(string portId, string peer)
    {
        if (!Callsign.TryParse(peer, out Callsign neighbour))
        {
            return;
        }

        var hop = new NeighbourKey(portId, neighbour);
        foreach (KeyValuePair<NetRomCircuit, NeighbourKey> entry in circuitHops)
        {
            if (entry.Value == hop)
            {
                ApplyCircuitTimeout(entry.Key, hop);
            }
        }
    }

    /// <summary>
    /// Synchronous dispose. Tears down the timer + circuit manager and detaches every
    /// port, posting a <b>best-effort</b> DISC to each interlink AX.25 session on the
    /// way (so a neighbour doesn't keep a half-open link). The DISC is fire-and-forget
    /// here - the caller must keep the listeners alive momentarily for the frame to
    /// flush. For a guaranteed clean DISC/UA round-trip on the wire, dispose via
    /// <see cref="DisposeAsync"/> instead (the node host does).
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        SaveSnapshot();             // final flush before teardown
        persistTimer?.Dispose();
        sweepTimer?.Dispose();
        inp3?.Dispose();            // stop INP3 ticking + tear down engine/scheduler
        circuits?.Dispose();
        foreach (var portId in attachments.Keys.ToArray())
        {
            DetachPort(portId);   // posts a best-effort DISC per interlink
        }
    }

    /// <summary>
    /// Graceful async dispose: stops origination, tears the L4 circuits down (their
    /// Disconnect Requests flow over the still-live interlinks), then <b>cleanly
    /// disconnects each interlink AX.25 session</b> - posting the DISC and waiting
    /// (bounded) for the DISC/UA to round-trip on the wire - before detaching the
    /// ports. This is what stops a neighbour (e.g. LinBPQ) being left with a half-open
    /// connected-mode link that it polls onto the shared channel (the #309
    /// contamination class). The caller must still keep the listeners alive until this
    /// returns (the node host disposes NetRomService before the ports for exactly
    /// this reason).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        SaveSnapshot();             // final flush before teardown
        persistTimer?.Dispose();
        sweepTimer?.Dispose();
        inp3?.Dispose();            // stop INP3 ticking before the interlinks go down
        // Tear the L4 circuits down first so their Disconnect Requests ride the
        // interlinks while those AX.25 sessions are still up.
        circuits?.Dispose();

        // Now cleanly disconnect every interlink AX.25 session, waiting (bounded) for
        // each DISC/UA to settle on the wire. Done while the listeners are still alive.
        using var cts = new CancellationTokenSource(InterlinkDisconnectGrace + TimeSpan.FromSeconds(2));
        foreach (var (nbr, link) in interlinks.ToArray())
        {
            interlinks.TryRemove(nbr, out Interlink? _);
            await CloseInterlinkAsync(link, cts.Token).ConfigureAwait(false);
        }

        // Detach the ports (unsubscribe taps). Any interlinks are already closed +
        // removed above, so this just drops the frame/session handlers.
        foreach (var portId in attachments.Keys.ToArray())
        {
            DetachPort(portId);
        }
    }

    private sealed record Attachment(
        string PortId, Callsign MyCall, Ax25Listener Listener,
        EventHandler<Ax25FrameEventArgs> FrameHandler, EventHandler<Ax25SessionEventArgs> SessionHandler,
        int? NeighbourQuality, int? MinQuality, int? NodesPaclen, bool NodesBroadcast,
        ILinkRateSource? RateSource = null, Action<string>? RateHandler = null);

    // The port is in the interlinks dictionary KEY (NeighbourKey), so it is not repeated here.
    private sealed record Interlink(Ax25Listener? Listener, Ax25Session? Session);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: listening for NODES on port {PortId} (as {Callsign}).")]
    private partial void LogAttached(string portId, string callsign);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: stopped listening on port {PortId}.")]
    private partial void LogDetached(string portId);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: port {PortId} went away - dropped {Dropped} route(s) that ran over it; other ports are unaffected.")]
    private partial void LogPortRoutesDropped(string portId, int dropped);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: opening interlink to {Neighbour} on port {PortId} (the port of the route being followed).")]
    private partial void LogInterlinkEgress(Callsign neighbour, string portId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: heard NODES from {Originator} (alias {Alias}) on {PortId} with {EntryCount} entr(ies).")]
    private partial void LogHeard(string portId, string originator, string alias, int entryCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: NODES from {Originator} on {PortId} did not parse; ignored.")]
    private partial void LogUnparseable(string portId, string originator);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: obsolescence sweep purged {Purged} route(s).")]
    private partial void LogSwept(int purged);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: broadcast NODES as {Alias} ({EntryCount} entr(ies)) on {PortCount} port(s).")]
    private partial void LogBroadcast(string alias, int entryCount, int portCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: NODES broadcast due, but no attached port has nodesBroadcast on; nothing sent.")]
    private partial void LogBroadcastNoPorts();

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: interlink to {Neighbour} up.")]
    private partial void LogInterlinkUp(string neighbour);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: interlink to {Neighbour} uses the link already up; nothing dialled.")]
    private partial void LogInterlinkTakesLiveLink(string neighbour);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: interlink to {Neighbour} disconnected (clean teardown).")]
    private partial void LogInterlinkClosed(string neighbour);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: neighbour {Neighbour} down (interlink unreachable) - dropped {Dropped} route(s); failing over.")]
    private partial void LogNeighbourDown(string neighbour, int dropped);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: connect via {Neighbour} to {Destination} failed (neighbour down); trying next route.")]
    private partial void LogConnectFailoverRetry(string neighbour, string destination, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: inbound circuit from {OriginatingUser} via {RemoteNode}.")]
    private partial void LogInboundCircuit(string remoteNode, string originatingUser);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: inbound circuit for app {App} from {RemoteNode} (user {OriginatingUser}), handed to the app.")]
    private partial void LogInboundAppCircuit(string app, string remoteNode, string originatingUser);

    [LoggerMessage(Level = LogLevel.Information, Message = "NET/ROM: inbound circuit for app {App} from {RemoteNode} (user {OriginatingUser}) refused, the app is not running.")]
    private partial void LogInboundAppCircuitRefused(string app, string remoteNode, string originatingUser);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NET/ROM: handing a circuit for app {App} (user {OriginatingUser}) to the app faulted.")]
    private partial void LogAppCircuitFault(Exception ex, string app, string originatingUser);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: no route to {Destination} for an outbound datagram.")]
    private partial void LogNoRoute(string destination);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: no interlink to {Neighbour} for an outbound datagram.")]
    private partial void LogNoInterlink(string neighbour);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: forwarded transit datagram for {Destination} via {Neighbour} (ttl {TimeToLive}).")]
    private partial void LogForwarded(string destination, string neighbour, byte timeToLive);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: dropped transit datagram for {Destination} - TTL expired.")]
    private partial void LogForwardTtlExpired(string destination);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: dropped transit datagram for {Destination} - looped back to its origin.")]
    private partial void LogForwardLoop(string destination);

    [LoggerMessage(Level = LogLevel.Debug, Message = "NET/ROM: dropped transit datagram for {Destination} - no onward route.")]
    private partial void LogForwardNoRoute(string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NET/ROM: frame tap on port {PortId} faulted (frame ignored).")]
    private partial void LogTapFault(Exception ex, string portId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NET/ROM: NODESINTERVAL tick faulted.")]
    private partial void LogSweepFault(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NET/ROM: NODES broadcast on port {PortId} faulted.")]
    private partial void LogBroadcastFault(Exception ex, string portId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NET/ROM: interlink data from {Neighbour} faulted (datagram ignored).")]
    private partial void LogInterlinkFault(Exception ex, string neighbour);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NET/ROM: outbound datagram send faulted.")]
    private partial void LogSendFault(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NET/ROM: inbound circuit console for {OriginatingUser} faulted.")]
    private partial void LogConsoleFault(Exception ex, string originatingUser);
}

/// <summary>
/// An immutable read of the node's L3 transit-forwarding throughput counters - the
/// "forwarding" bucket of the Prometheus <c>/metrics</c> exporter (#457). All counts are
/// monotonic over the service lifetime (process uptime), the semantics Prometheus
/// counters expect. All-zero on an endpoint-only or NET/ROM-disabled node.
/// </summary>
/// <param name="ForwardedFrames">Transit datagrams routed onward toward their destination.</param>
/// <param name="ForwardedBytes">Total encoded NET/ROM PDU bytes of those forwarded datagrams.</param>
/// <param name="DroppedTtlExpired">Datagrams discarded because the hop-limit TTL reached zero.</param>
/// <param name="DroppedLooped">Datagrams discarded because they had looped back to their own origin.</param>
/// <param name="DroppedNoRoute">Datagrams discarded because no onward route to the destination was known.</param>
public sealed record NetRomForwardingStats(
    long ForwardedFrames,
    long ForwardedBytes,
    long DroppedTtlExpired,
    long DroppedLooped,
    long DroppedNoRoute)
{
    /// <summary>Total datagrams dropped on the forward path, across all three drop reasons.</summary>
    public long DroppedTotal => DroppedTtlExpired + DroppedLooped + DroppedNoRoute;
}
