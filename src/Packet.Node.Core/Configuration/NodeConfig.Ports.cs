namespace Packet.Node.Core.Configuration;

/// <summary>
/// One AX.25 port - a single radio channel reached through one KISS transport,
/// hosting exactly one <c>Ax25Listener</c>.
/// </summary>
/// <remarks>
/// <see cref="Id"/> is the <b>stable reconcile key</b>: the hot-reload delta
/// matches old and new ports by <see cref="Id"/> to decide added / removed /
/// changed. Renaming a port's <see cref="Id"/> therefore reads as "remove the
/// old, add the new" - a full restart of that port. Keep it stable across edits.
/// </remarks>
public sealed record PortConfig
{
    /// <summary>Stable, operator-chosen identifier for this port (the reconcile
    /// key - see the type remarks). Must be unique within
    /// <see cref="NodeConfig.Ports"/>.</summary>
    public required string Id { get; init; }

    /// <summary>Whether the port should be brought up. A disabled port is
    /// retained in config but torn down at runtime.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>How to reach the modem for this port (serial KISS, NinoTNC,
    /// KISS-over-TCP, or AXUDP). A discriminated union keyed by its <c>kind</c>.</summary>
    public required TransportConfig Transport { get; init; }

    /// <summary>
    /// Optional named channel-tuning profile (e.g. <c>slow-afsk1200</c>). Opt-in:
    /// it fills only the AX.25 / KISS fields the operator left unset on this port -
    /// an explicit value always wins - and absence means exact spec defaults. See
    /// <see cref="ChannelProfiles"/> for what each profile sets and why it is a
    /// named per-port choice rather than a silent node-wide default.
    /// </summary>
    public string? Profile { get; init; }

    /// <summary>AX.25 listener parameters for this port (timers, window, retries).
    /// Null = spec defaults (or the <see cref="Profile"/>'s value, if a profile is
    /// set and the field is unset here).</summary>
    public Ax25PortParams? Ax25 { get; init; }

    /// <summary>KISS modem tuning (TXDELAY, persistence, slot time) applied live
    /// once the port is up. Null = leave the modem at its power-on defaults.</summary>
    public KissParams? Kiss { get; init; }

    /// <summary>
    /// Optional radio-control attachment: the serial control channel of the radio
    /// behind this port's modem (e.g. a Tait CCDI programming/control port). When
    /// present, the port's transport is wrapped at bring-up so inbound frames carry
    /// per-frame RSSI/SNR metadata; a radio that fails to open degrades cleanly (the
    /// port runs without metadata). A local radio is valid on <c>serial-kiss</c>,
    /// <c>nino-tnc</c> and <c>ofdm-fm</c> ports. Null = no radio attached. See
    /// <see cref="PortRadioConfig"/>.
    /// </summary>
    public PortRadioConfig? Radio { get; init; }

    /// <summary>
    /// Optional rig-control (CAT) attachment: the station-control view of the transceiver
    /// behind this port - frequency/mode/PTT/meters polled over hamlib's rigctld protocol or
    /// flrig, projected read-only on <c>/api/v1/rigs</c>. The station-control sibling of
    /// <see cref="Radio"/> (which is the packet-medium seam); a rig never touches the packet
    /// path, and one that fails to connect degrades cleanly. Null = no rig attached. See
    /// <see cref="PortRigConfig"/>.
    /// </summary>
    public PortRigConfig? Rig { get; init; }

    /// <summary>
    /// Optional AX.25 compatibility profile for this port: which wire frames it
    /// accepts (an <c>Ax25ParseOptions</c> preset - <c>strict</c> / <c>lenient</c> /
    /// <c>bpq</c> / <c>xrouter</c> / <c>direwolf</c> - plus per-flag overrides) and
    /// which SDL session quirks new sessions run with. Null = lenient parsing +
    /// default (spec-correct) quirks, the node's historical behaviour. Applied
    /// live on edit: parsing changes take effect on the next inbound frame, quirks
    /// on the next-built session. See <see cref="PortCompatConfig"/>.
    /// </summary>
    public PortCompatConfig? Compat { get; init; }

    /// <summary>
    /// Optional per-port <b>link policy</b>: which AX.25 version this port's outbound connects
    /// offer first (<c>auto</c> / <c>v22</c> / <c>v20</c>) and whether a mod-8 dial leads with
    /// an SREJ-negotiating XID (<c>auto</c> / <c>on</c> / <c>off</c>). Null = all-auto, the
    /// node's historical behaviour (v2.2-first, learned per peer). Set <c>dial: v20</c> on a
    /// port facing BPQ / LinBPQ or an older TNC, which typically ignores a SABME outright
    /// instead of rejecting it. Applied live: it gates <em>future</em> dials only, never a link
    /// already up. See <see cref="PortLinkConfig"/>.
    /// </summary>
    public PortLinkConfig? Link { get; init; }

    /// <summary>
    /// Optional per-port ID-beacon override. Null = inherit the system default
    /// (<see cref="NodeConfig.Beacon"/>) wholesale. When present, its
    /// <see cref="PortBeaconConfig.Enabled"/> flag wins outright, and its nullable
    /// <see cref="PortBeaconConfig.IntervalMinutes"/> / <see cref="PortBeaconConfig.Text"/>
    /// fields fill in from the system default when left null (a per-field merge -
    /// see <see cref="EffectiveBeacon"/>).
    /// </summary>
    public PortBeaconConfig? Beacon { get; init; }

    /// <summary>
    /// Optional per-port NET/ROM <b>route quality</b> (0..255) - the quality assumed
    /// for a directly-heard neighbour on this port, and the quality basis the routes
    /// it advertises are combined against. Overrides the node-wide
    /// <see cref="NetRomConfig.DefaultNeighbourQuality"/> for routes learned on this
    /// port. Null (the default) ⇒ inherit the global value (then the canonical 192).
    /// This is the BPQ per-port <c>QUALITY</c> knob: a mixed-grade node advertises an
    /// accurate quality on each port (e.g. 191 on one link, 192 on another) instead of
    /// one uniform value, so neighbours pick routes correctly. See
    /// <see cref="EffectiveNetRomQuality"/> for the resolution chain.
    /// </summary>
    public int? NetRomQuality { get; init; }

    /// <summary>
    /// Resolve this port's effective NET/ROM neighbour quality: the explicit per-port
    /// <see cref="NetRomQuality"/> if set, else the node-wide
    /// <paramref name="globalDefault"/> (<see cref="NetRomConfig.DefaultNeighbourQuality"/>),
    /// else the canonical default (192 - see <c>NetRomRoutingOptions.DefaultNeighbourQuality</c>).
    /// The returned value is clamped to 0..255 defensively (validation already rejects
    /// out-of-range, but a clamp keeps the routing math total).
    /// </summary>
    public int EffectiveNetRomQuality(int? globalDefault)
        => Math.Clamp(NetRomQuality ?? globalDefault ?? 192, 0, 255);

    /// <summary>
    /// Optional per-port NET/ROM <b>minimum quality</b> (0..255) - the worst quality a
    /// route learned on this port may have and still be kept (the BPQ per-port
    /// <c>MINQUAL</c>). Overrides the node-wide <see cref="NetRomConfig.MinQuality"/> for
    /// NODES broadcasts heard on this port. Null (the default) ⇒ inherit the global value
    /// (then the canonical 0 - keep everything above zero). A mixed-grade node sets a high
    /// floor on a busy/poor port (GB7RDG's 100 on RF) so only good routes survive there,
    /// while keeping a permissive floor elsewhere. See <see cref="EffectiveNetRomMinQuality"/>
    /// for the resolution chain.
    /// </summary>
    public int? NetRomMinQuality { get; init; }

    /// <summary>
    /// Resolve this port's effective NET/ROM minimum quality (MINQUAL): the explicit per-port
    /// <see cref="NetRomMinQuality"/> if set, else the node-wide <paramref name="globalDefault"/>
    /// (<see cref="NetRomConfig.MinQuality"/>), else the canonical default (0 - keep everything
    /// above zero, <c>NetRomRoutingOptions.MinQuality</c>). The returned value is clamped to
    /// 0..255 defensively (validation already rejects out-of-range, but a clamp keeps the
    /// floor comparison total).
    /// </summary>
    public int EffectiveNetRomMinQuality(int? globalDefault)
        => Math.Clamp(NetRomMinQuality ?? globalDefault ?? 0, 0, 255);

    /// <summary>
    /// Optional per-port cap (in octets) on the size of a NET/ROM NODES-broadcast UI frame
    /// (the BPQ per-port <c>NODESPACLEN</c>). When set, a large NODES table fragments into
    /// several smaller UI frames each no larger than this, so the broadcast stays robust on a
    /// slow / shared channel (GB7RDG's <c>NODESPACLEN=160</c> on an RF port). Null (the
    /// default) ⇒ no cap: the broadcast uses the canonical structural limit of
    /// <see cref="Packet.NetRom.Wire.NodesBroadcast.MaxEntriesPerFrame"/> (11) entries per
    /// frame - byte-for-byte today's behaviour. This is the NODES-UI-frame size cap, distinct
    /// from <see cref="Ax25PortParams.N1"/> (the connected-mode I-frame / PACLEN limit).
    /// </summary>
    public int? NodesPaclen { get; init; }

    /// <summary>
    /// Whether the node sends its NET/ROM NODES broadcast on this port. Default <c>false</c>:
    /// a port never transmits NODES unless the operator ticks it. Both this and the node-wide
    /// <see cref="NetRomConfig.Broadcast"/> must be on for NODES to go out here; the node-wide
    /// switch stays the master (one place to stop all NODES transmission), and this picks the
    /// ports. Hearing NODES and learning routes on the port is unaffected either way. On an
    /// <c>axudp-multipoint</c> port the broadcast still fans out only to peers marked
    /// <c>broadcast: true</c>. Applied live: the next broadcast reads it. A node upgraded from
    /// a version without this key sends no NODES until at least one port has it on (#929).
    /// </summary>
    public bool NodesBroadcast { get; init; }

    /// <summary>
    /// Optional label feeding the <c>{instance}</c> segment of this port's kissproxy MQTT topics
    /// (see <see cref="MqttConfig"/>). Null (the default) ⇒ the port's <see cref="Id"/> is used. Set
    /// it to the band name (<c>70cm</c> / <c>40m</c> / …) when migrating a port off kissproxy, so the
    /// emitted topics match the existing collector DB's <c>band</c> key exactly (the collector reads
    /// the <c>{instance}</c> segment as the band). Free-text; it is a topic segment, not a
    /// first-class band concept. Purely a labelling knob - it changes only the MQTT topic string,
    /// never any on-air behaviour.
    /// </summary>
    public string? MqttInstance { get; init; }

    /// <summary>
    /// Optional per-port UK packet map details (LinBPQ's <c>M0LTEMapInfo</c>): link type, frequency, modulation, baud, bit rate, usage and the
    /// port's description on the map. Only read when <see cref="NodeConfig.M0lteMap"/> is
    /// enabled. Null (the default) = the port is reported with what the node can derive (its
    /// link type and id) and nothing else. Read live per report; never an on-air change. See
    /// <see cref="PortM0lteMapConfig"/>.
    /// </summary>
    public PortM0lteMapConfig? M0lteMap { get; init; }
}

/// <summary>
/// Per-port AX.25 listener tuning. Each value is optional; an unset value means
/// "use the engine's spec default". These map onto <c>Ax25ListenerOptions</c>.
/// </summary>
/// <remarks>
/// Changing any of these is a <b>new-sessions-only</b> change - the reconcile
/// rebuilds the listener's option seed so future sessions pick up the new
/// values, but it never reaches into a live session's negotiated context.
/// </remarks>
public sealed record Ax25PortParams
{
    /// <summary>T1 acknowledgement timer seed, milliseconds. Null = engine default.</summary>
    public int? T1Ms { get; init; }

    /// <summary>T2 acknowledge-delay timer (§6.7.1.2), milliseconds. Received
    /// in-sequence I-frames coalesce into one cumulative RR sent T2 after the
    /// first unacknowledged frame. 0 = no delay (ack per frame). Null = engine
    /// default (3000).</summary>
    public int? T2Ms { get; init; }

    /// <summary>T3 inactive-link timer, milliseconds. Null = engine default.</summary>
    public int? T3Ms { get; init; }

    /// <summary>N2 maximum retries before giving up. Null = engine default (10).</summary>
    public int? N2 { get; init; }

    /// <summary>Send-window size k. Null = engine default (4 for mod-8).</summary>
    public int? WindowSize { get; init; }

    /// <summary>
    /// Maximum information-field length in octets - N1 / PACLEN. This is the per-port
    /// frame-length limit: the node segments an outbound SDU into I-frames of at most
    /// this many info octets, and an inbound frame larger than this is not accepted into
    /// a session. Null = engine default (256, the AX.25 v2.2 default + the XID-offered N1).
    /// A heterogeneous node sets a small value on a slow/lossy medium - e.g. ~80 on a
    /// shared-HF port - so on-air frame durations stay short and robust, while leaving the
    /// VHF/UHF ports at the 256 default.
    /// </summary>
    /// <remarks>
    /// <b>Precedence vs XID.</b> The configured value is the port's <em>offered N1</em>
    /// (the link's starting cap). XID negotiation can only LOWER it - the negotiator takes
    /// the minimum of the two ends' offered N1 - so a peer offering a smaller N1 still wins,
    /// but the configured cap is never exceeded on the wire. With no per-port value the
    /// session starts at 256 and XID behaves exactly as before. Like the timer/window knobs
    /// this is a new-sessions-only reseed: it seeds <c>Ax25SessionContext.N1</c> at session
    /// build time and never reaches into a live session's negotiated N1.
    /// </remarks>
    public int? N1 { get; init; }

    /// <summary>LRU cap on cached per-peer sessions. Null = engine default (64).</summary>
    public int? MaxCachedPeers { get; init; }
}

/// <summary>
/// KISS modem tuning knobs, all in the units the KISS spec uses. Each is
/// optional. Applied via the <c>ICsmaChannelParams</c> setters once the port is
/// up, and re-applied live on a hot reconfigure (no port restart).
/// <para>
/// Every knob here is a single <b>byte on the wire</b> (0..255) - that is the KISS
/// protocol, and <c>ICsmaChannelParams</c> is typed <c>byte</c> accordingly. They are
/// <c>int?</c> on this record <em>deliberately</em>: a <c>byte?</c> made an out-of-range
/// value fail JSON model binding, so the API answered a bare <b>400</b> with no field
/// name instead of the 422 <c>ValidationProblem</c> every other bad value gets - and
/// "300" looks entirely reasonable to someone thinking in milliseconds (#672). The range
/// is enforced by <c>KissParamsValidator</c>, which can say which field and why.
/// </para>
/// </summary>
public sealed record KissParams
{
    /// <summary>KISS TXDELAY (0x01), in units of 10 ms - 0..255, so 30 is 300 ms
    /// and 255 (2.55 s) is the longest the wire can express.</summary>
    public int? TxDelay { get; init; }

    /// <summary>KISS PERSIST (0x02), 0..255 - the p-persistence byte
    /// (255 = always transmit when the channel is clear).</summary>
    public int? Persistence { get; init; }

    /// <summary>KISS SLOTTIME (0x03), in units of 10 ms - 0..255.</summary>
    public int? SlotTime { get; init; }

    /// <summary>
    /// KISS TXTAIL (0x04), in units of 10 ms (0..255). Unlike the other KISS knobs here this has
    /// an <b>implicit default of 0</b> (not "leave the modem alone"): the node sends an
    /// explicit, deterministic tail to the modem on bring-up, on the regular KISS-param
    /// apply cadence, and on a hot config change - so a port whose <c>txTail</c> is
    /// unset still receives <c>0</c> (see <c>PortSupervisor.ApplyKissParamsToModemAsync</c>).
    /// <para>
    /// 0 is correct for most paths - a NinoTNC into a fully analogue audio path, even on
    /// a slow AFSK1200 channel. A <b>non-zero</b> tail is needed only for a software modem
    /// (samoyed / Dire Wolf) or a NinoTNC driving a radio with a non-zero-latency audio
    /// path: the need is a <em>modem + radio-audio-path-latency</em> property, NOT a
    /// channel/baud one, which the node can't infer - so the operator overrides per port
    /// and that explicit value wins. Set non-null to override the implicit 0.
    /// </para>
    /// </summary>
    public int? TxTail { get; init; }

    /// <summary>
    /// Whether this port's outbound transmissions are <b>paced</b> over the G8BPQ
    /// ACKMODE extension. Default <c>false</c> - a stock port blasts frames
    /// fire-and-forget exactly as before. When <c>true</c> (and the transport is a
    /// kiss-tcp link to an ACKMODE-honouring TNC / net-sim), the node sends each
    /// frame in ACKMODE and waits for the TNC's TX-completion echo before releasing
    /// the next, serialising its transmissions onto the half-duplex channel instead
    /// of colliding with itself. Unlike the other KISS knobs here this is NOT a live
    /// modem setting - it gates how the modem is constructed (the
    /// <c>PacingKissModem</c> wrapper), so toggling it restarts the port (see
    /// <c>ReconcilePlanner</c>). Only meaningful on a kiss-tcp transport; a no-op on
    /// transports that don't speak ACKMODE.
    /// </summary>
    public bool AckMode { get; init; }

    /// <summary>
    /// TX-complete→T1: when <c>true</c>, the port's AX.25 engine transmits every
    /// T1-arming frame (I-frame, P=1 enquiry, SABM/SABME/DISC) in ACKMODE and
    /// re-arms a still-running T1 to (now + T1V) when the TNC's TX-completion
    /// echo reports the frame has actually cleared the air - so T1 bounds the
    /// peer's response time instead of also absorbing this port's own TX-queue
    /// and airtime (which at 1200 baud makes the default T1 expire mid-window;
    /// see <c>Ax25ListenerOptions.RestartT1OnTxComplete</c> for the full
    /// rationale and the LinkBench measurements). Default <c>false</c>.
    /// Requires an ACKMODE-capable transport (kiss-tcp to net-sim / a real
    /// NinoTNC); on anything else the engine quietly latches back to plain
    /// sends. Composes with (but does not require) <see cref="AckMode"/> pacing.
    /// Like <see cref="AckMode"/> this is a construction-time choice, so a
    /// toggle restarts the port (see <c>ReconcilePlanner</c>).
    /// </summary>
    public bool T1FromTxComplete { get; init; }
}
