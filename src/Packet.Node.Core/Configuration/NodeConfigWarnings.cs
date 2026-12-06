namespace Packet.Node.Core.Configuration;

/// <summary>
/// Non-fatal config quirk detection: things that parse + validate but deserve the operator's
/// attention on the boot log. Consumed by the providers' <c>WarnOnConfigQuirks</c> at load/apply -
/// the same channel the NET/ROM routing back-compat resolver warns through - except
/// <see cref="IgnoredOnOfdmFm"/>, which the supervisor logs once per port per start. Deliberately
/// NOT validator rules: each is a legal configuration that may be intentional, so it must never
/// block an apply.
/// </summary>
public static class NodeConfigWarnings
{
    /// <summary>
    /// The node-wide <c>netRom.broadcast</c> is on but no enabled port has
    /// <see cref="PortConfig.NodesBroadcast"/> on, so no NODES broadcast goes out anywhere (#929).
    /// The per-port switch defaults off, so this is exactly the state a node upgraded from a
    /// version without it starts in, and the state an operator reaches by unticking the last
    /// port live. Said on every load and apply so neither is a silent stop.
    /// </summary>
    public static IReadOnlyList<string> NodesBroadcastOnNoPort(NodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return config.NetRom.Enabled && config.NetRom.Broadcast && !config.Ports.Any(p => p.Enabled && p.NodesBroadcast)
            ? ["NET/ROM: netRom.broadcast is on but no enabled port has nodesBroadcast on, so this node sends NO NODES broadcasts. " +
               "NODES now go out only on ports with nodesBroadcast: true (the Send NODES box in the port's editor); tick it on each port that should carry them."]
            : [];
    }

    /// <summary>
    /// Enabled <c>axudp-multipoint</c> ports with <see cref="PortConfig.NodesBroadcast"/> on but no
    /// peer marked <c>broadcast: true</c> (#929). The multipoint transport fans a broadcast out only
    /// to those peers, so the tick sends nothing there. Legal (it may be staged ahead of marking a
    /// peer), hence a warning rather than a validation error.
    /// </summary>
    public static IReadOnlyList<string> NodesBroadcastWithNoBroadcastPeer(NodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return config.Ports
            .Where(p => p.Enabled && p.NodesBroadcast && p.Transport is AxudpMultipointTransport mp && !mp.Peers.Any(peer => peer.Broadcast))
            .Select(p =>
                $"port '{p.Id}' has nodesBroadcast on, but none of its axudp-multipoint peers has broadcast: true, " +
                "so no NODES go out on it. Mark at least one peer broadcast, or turn nodesBroadcast off.")
            .ToArray();
    }

    /// <summary>
    /// One warning per MQTT <c>{instance}</c> label shared by two or more ports (#586). The label is
    /// the port's <see cref="PortConfig.MqttInstance"/> when set, else its id - exactly how the frame
    /// emitter resolves the topic segment - so sharing one silently merges the ports' kissproxy topic
    /// streams under a single <c>{instance}</c>. That can be intentional (multi-port same-band feeding
    /// one collector key), hence a logged warning rather than a validation error.
    /// </summary>
    public static IReadOnlyList<string> DuplicateMqttInstances(NodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return config.Ports
            .Select(p => (Port: p, Label: string.IsNullOrWhiteSpace(p.MqttInstance) ? p.Id : p.MqttInstance!.Trim()))
            .Where(x => !string.IsNullOrWhiteSpace(x.Label))
            .GroupBy(x => x.Label, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g =>
                $"ports {string.Join(", ", g.Select(x => $"'{x.Port.Id}'"))} share the MQTT instance label " +
                $"'{g.Key}' - their kissproxy topic streams will merge under one {{instance}} segment. " +
                "If that is not intended, give each port a distinct mqttInstance.")
            .ToArray();
    }

    /// <summary>
    /// One warning per transport endpoint claimed by two or more ports, naming the ports and
    /// the endpoint they collide on.
    /// </summary>
    /// <remarks>
    /// This is the same collision <c>NodeConfigValidator</c>'s <c>NoDuplicateEndpoints</c> rule
    /// rejects, so it is silent on any config that validates. It exists for the config that is
    /// already PERSISTED: since #727 item 5 a stored config that no longer validates is logged
    /// and booted rather than thrown, and the operator then needs to be told which two ports
    /// are the problem, not just that something is wrong. The concrete case is #711 (C074)
    /// narrowing the soundmodem key from <c>device/mode</c> to <c>device</c>, which turned two
    /// soundmodem ports on one ALSA device from legal into a validation error across an
    /// upgrade. The endpoint is printed as the DESCRIPTION (which includes the soundmodem
    /// mode), because that is the text an operator can match against their config.
    /// </remarks>
    public static IReadOnlyList<string> DuplicateEndpoints(NodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return config.Ports
            .Where(p => p.Transport is not null)
            .GroupBy(p => p.Transport!.EndpointKey, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g =>
                $"ports {string.Join(", ", g.Select(p => $"'{p.Id}'"))} all claim the transport endpoint " +
                $"'{g.Key}' ({string.Join(", ", g.Select(p => p.Transport!.DescribeEndpoint()).Distinct(StringComparer.Ordinal))}) - " +
                "one physical device cannot be owned by two ports. Give each port its own device, " +
                "or remove the duplicate port.")
            .ToArray();
    }

    /// <summary>
    /// Ports whose AX.25 window seed (k) exceeds 7. Legal, but only a mod-128 (SABME) link
    /// can use it: a mod-8 session clamps the live window to Modulus-1 = 7
    /// (Ax25SessionContext.EffectiveWindow), so on a port that only ever answers plain
    /// SABM the extra is inert. Surfaced so an operator who meant "wider window" on a
    /// mod-8 link learns why it never gets wider (packet-net/packet.net#696, C083).
    /// </summary>
    public static IReadOnlyList<string> WideWindowSeeds(NodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return config.Ports
            .Where(p => p.Ax25?.WindowSize is > 7)
            .Select(p =>
                $"port '{p.Id}' sets ax25.windowSize {p.Ax25!.WindowSize} - a window wider than 7 " +
                "only takes effect on mod-128 (SABME) links; mod-8 (SABM) sessions on this port " +
                "clamp to 7 outstanding I-frames.")
            .ToArray();
    }

    /// <summary>
    /// The settings an <c>ofdm-fm</c> port ignores, one warning line each, in the modem daemon's
    /// words (plan-962 A6, story 2.7): <c>ofdm-fm vhf: frack ignored, set by the modem</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On this kind the station owns the link - its format, rate, burst length, window and channel
    /// access - so the port runs the fixed starting set (<c>OfdmFmLinkSettings</c>) and the
    /// per-link tuner, and the operator's <c>ax25:</c>, <c>kiss:</c>, <c>profile:</c>,
    /// <c>compat:</c> and <c>link:</c> blocks cannot reach the stack. Every value that is set and would have done
    /// something on another kind is named once, with the word the daemon uses for it: the BPQ names
    /// the modem's design uses (<c>frack</c>, <c>resptime</c>, <c>t3</c>, <c>maxframe</c>,
    /// <c>paclen</c>, <c>retries</c>), the KISS names the daemon already prints (<c>txdelay</c>,
    /// <c>persistence</c>, <c>slottime</c>, <c>txtail</c>), and the block's own name for
    /// <c>profile</c>, <c>compat</c> and the two <c>link:</c> choices. The cache cap is named too:
    /// the fixed parameter record carries the engine's own.
    /// </para>
    /// <para>
    /// The supervisor logs these once per setting per port per program run - as the port comes up
    /// and again when a live edit adds one - and the status projection counts them all. A value set
    /// twice - an explicit timer and a profile that would also set it, say - is one line. The line
    /// names the setting and nothing more, as the daemon does for a KISS parameter it ignores.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> IgnoredOnOfdmFm(PortConfig port)
    {
        ArgumentNullException.ThrowIfNull(port);
        if (port.Transport is not OfdmFmTransportConfig)
        {
            return [];
        }

        var settings = new List<string>(12);
        void Add(string setting, bool set)
        {
            if (set && !settings.Contains(setting, StringComparer.Ordinal))
            {
                settings.Add(setting);
            }
        }

        if (port.Ax25 is { } ax25)
        {
            Add("frack", ax25.T1Ms.HasValue);
            Add("resptime", ax25.T2Ms.HasValue);
            Add("t3", ax25.T3Ms.HasValue);
            Add("maxframe", ax25.WindowSize.HasValue);
            Add("paclen", ax25.N1.HasValue);
            Add("retries", ax25.N2.HasValue);
            Add("maxcachedpeers", ax25.MaxCachedPeers.HasValue);
        }

        if (port.Kiss is { } kiss)
        {
            Add("txdelay", kiss.TxDelay.HasValue);
            Add("persistence", kiss.Persistence.HasValue);
            Add("slottime", kiss.SlotTime.HasValue);
            Add("txtail", kiss.TxTail.HasValue);
            // Pacing is a construction-time wrapper no ofdm-fm transport takes: the station's own
            // transmitter is the queue. t1FromTxComplete is not listed - the port already starts T1
            // at Transmitted, which is what the switch asks for, so a true value is honoured.
            Add("ackmode", kiss.AckMode);
        }

        Add("profile", !string.IsNullOrWhiteSpace(port.Profile));

        // The compat block's parse preset and quirks never reach this kind either: the port runs
        // the modem's own stack options, so both halves are ignored like the rest.
        Add("compat", port.Compat is not null);

        if (port.Link is { } link)
        {
            Add("dial", link.Dial != LinkDialPreference.Auto);
            Add("preconnectxid", link.PreConnectXid != LinkPreConnectXid.Auto);
        }

        return [.. settings.Select(setting => $"ofdm-fm {port.Id}: {setting} ignored, set by the modem")];
    }

    /// <summary>
    /// Ports whose id is itself a port number, but not their own position in configuration
    /// order. An RHPv2 client names a port by id or by number (#841), and an id match wins, so
    /// on <c>[id "2", id "1"]</c> an app asking for port 1 gets the second entry. Legal, and the
    /// usual reason is the old workaround of naming a port <c>1</c> for DAPPS, but worth saying
    /// on the boot log because it disagrees with <c>PORTS</c> and <c>C &lt;n&gt;</c>.
    /// </summary>
    public static IReadOnlyList<string> NumericIdsOutOfPosition(NodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var warnings = new List<string>();
        for (int i = 0; i < config.Ports.Count; i++)
        {
            var id = config.Ports[i].Id;
            if (int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
                && number >= 1 && number <= config.Ports.Count && number != i + 1)
            {
                warnings.Add(
                    $"port '{id}' is port {i + 1} in configuration order, but its id is the number {number}: " +
                    $"an RHPv2 app asking for port {number} gets this port, not port {number} in PORTS and C <n>. " +
                    $"Give it a name that is not a number, or move it to position {number}.");
            }
        }
        return warnings;
    }
}
