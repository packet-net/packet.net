using FluentValidation;
using Packet.Core;
using M0LTE.Tait.Ccdi;
using Packet.SoundModem.FlexRadio;
using Packet.SoundModem.Modems;

namespace Packet.Node.Core.Configuration;

/// <summary>Validates one <see cref="PortConfig"/> + its transport union arm.</summary>
public sealed class PortConfigValidator : AbstractValidator<PortConfig>
{
    public PortConfigValidator()
    {
        RuleFor(p => p.Id).NotEmpty().WithMessage("Port.Id is required (it is the reconcile key).");

        RuleFor(p => p.Transport).NotNull().WithMessage("Port.Transport is required.");

        // A profile is optional, but a typo'd one is a config error (it would
        // silently do nothing otherwise). Null/empty = no profile = spec defaults.
        RuleFor(p => p.Profile)
            .Must(ChannelProfiles.IsKnown)
            .WithMessage(p =>
                $"Port.Profile '{p.Profile}' is not a known channel profile " +
                $"(expected one of: {string.Join(", ", ChannelProfiles.Names)} - or omit it for spec defaults).");

        // Discriminated-union dispatch: validate the concrete transport arm.
        // A `kind:` the deserialiser didn't recognise never reaches here - it
        // fails at parse time - so every value is one of the known subtypes.
        When(p => p.Transport is SerialKissTransport, () =>
            RuleFor(p => (SerialKissTransport)p.Transport).SetValidator(new SerialKissValidator()));
        When(p => p.Transport is NinoTncTransport, () =>
            RuleFor(p => (NinoTncTransport)p.Transport).SetValidator(new NinoTncValidator()));
        When(p => p.Transport is NinoTncTcpTransport, () =>
            RuleFor(p => (NinoTncTcpTransport)p.Transport).SetValidator(new NinoTncTcpValidator()));
        When(p => p.Transport is KissTcpTransport, () =>
            RuleFor(p => (KissTcpTransport)p.Transport).SetValidator(new KissTcpValidator()));
        When(p => p.Transport is AxudpTransport, () =>
            RuleFor(p => (AxudpTransport)p.Transport).SetValidator(new AxudpValidator()));
        When(p => p.Transport is AxudpMultipointTransport, () =>
            RuleFor(p => (AxudpMultipointTransport)p.Transport).SetValidator(new AxudpMultipointValidator()));
        When(p => p.Transport is TaitTransparentTransportConfig, () =>
            RuleFor(p => (TaitTransparentTransportConfig)p.Transport).SetValidator(new TaitTransparentValidator()));
        When(p => p.Transport is SoundModemTransportConfig, () =>
            RuleFor(p => (SoundModemTransportConfig)p.Transport).SetValidator(new SoundModemValidator()));
        When(p => p.Transport is OfdmFmTransportConfig, () =>
            RuleFor(p => (OfdmFmTransportConfig)p.Transport).SetValidator(new OfdmFmValidator()));

        // Said here rather than by SoundModemValidator so that the line names the port.
        When(p => p.Transport is SoundModemTransportConfig sm && RemovedSoundModemModes.Contains(sm.Mode), () =>
            RuleFor(p => p.Transport)
                .Must(_ => false)
                .WithMessage(p =>
                    $"port {p.Id}: {RemovedSoundModemModes.Refusal(((SoundModemTransportConfig)p.Transport).Mode)}"));

        When(p => p.Ax25 is not null, () =>
            RuleFor(p => p.Ax25!).SetValidator(new Ax25ParamsValidator()));

        When(p => p.Kiss is not null, () =>
            RuleFor(p => p.Kiss!).SetValidator(new KissParamsValidator()));

        // Per-port NET/ROM route quality (BPQ per-port QUALITY): 0..255 - the NET/ROM
        // quality range. A typo'd value is rejected rather than silently clamped,
        // matching the per-port tuning discipline. Null = inherit the global default.
        RuleFor(p => p.NetRomQuality!.Value).InclusiveBetween(0, 255)
            .When(p => p.NetRomQuality.HasValue)
            .WithMessage("Port.netRomQuality must be in 0..255 (the NET/ROM quality range).");

        // Per-port NET/ROM MINQUAL (BPQ per-port MINQUAL): 0..255 - the NET/ROM quality
        // range, same discipline as netRomQuality above. Null = inherit the global default.
        RuleFor(p => p.NetRomMinQuality!.Value).InclusiveBetween(0, 255)
            .When(p => p.NetRomMinQuality.HasValue)
            .WithMessage("Port.netRomMinQuality must be in 0..255 (the NET/ROM quality range).");

        // Per-port NODESPACLEN: the NODES-broadcast UI-frame octet cap. A floor of one whole
        // entry past the header (7 + 21 = 28) - below that no entry fits - up to the AX.25 UI
        // ceiling (256). Out-of-range is rejected, not clamped (the per-port tuning discipline).
        // Null = no cap (today's behaviour).
        RuleFor(p => p.NodesPaclen!.Value).InclusiveBetween(28, 256)
            .When(p => p.NodesPaclen.HasValue)
            .WithMessage("Port.nodesPaclen must be in 28..256 octets (28 = the 7-octet header + one 21-octet entry; 256 = the AX.25 UI-frame ceiling).");

        // Per-port NODES broadcast (#929): any value is valid. A tick that would send nothing
        // (master off, or a multipoint port with no broadcast peer) is legal staging and is said
        // as a config note instead (NodeConfigWarnings), never refused here.

        When(p => p.Beacon is not null, () =>
            RuleFor(p => p.Beacon!).SetValidator(new PortBeaconValidator()));

        When(p => p.Compat is not null, () =>
            RuleFor(p => p.Compat!).SetValidator(new PortCompatValidator()));

        When(p => p.Link is not null, () =>
            RuleFor(p => p.Link!).SetValidator(new PortLinkValidator()));

        When(p => p.M0lteMap is not null, () =>
            RuleFor(p => p.M0lteMap!).SetValidator(new PortM0lteMapValidator()));

        // Optional radio-control attachment. Its own fields are validated by PortRadioValidator;
        // additionally the block must pair with a transport that has a co-located radio:
        //  - a LOCAL radio (port/serial) needs a local modem transport (serial-kiss / nino-tnc /
        //    ofdm-fm) - its control channel is a second cable beside the modem's serial or audio
        //    one, which a kiss-tcp / AXUDP port doesn't physically have. An ofdm-fm port takes the
        //    radio's carrier from it (#1103).
        //  - a HEAD-END-bound radio needs the co-located full-control NinoTNC on the same head-end
        //    (nino-tnc-tcp) - the modem+radio pair is always on one instance. This lifts the
        //    serial-only rule specifically for head-end ports; a kiss-tcp (LinBPQ) port still can't
        //    carry a cabled radio.
        //  - a RIG-backed radio (kind rig) has no cable at all - it dials the port's rig: daemon -
        //    so it pairs with ANY transport but requires the rig: block (rules inside the arm).
        // A rig (CAT/station-control) attachment has no transport pairing to enforce - rigctld and
        // flrig are always TCP daemons beside any kind of port (an HF kiss-tcp port with an IC-7300
        // behind it is the motivating case), so the block validates standalone.
        When(p => p.Rig is not null, () =>
            RuleFor(p => p.Rig!).SetValidator(new PortRigValidator()));

        When(p => p.Radio is not null, () =>
        {
            RuleFor(p => p.Radio!).SetValidator(new PortRadioValidator());

            // radio: kind rig - the port's rig: (CAT) daemon re-presented as the packet-medium
            // seam over a dedicated second connection. It has no control cable of its own, so
            // NONE of the transport-pairing rules below apply: a rig-backed radio works with any
            // transport (the headline case is a kiss-tcp soundmodem beside rigctld). What it DOES
            // need is the rig: block that says which daemon to dial.
            When(p => RadioKinds.Is(p.Radio!.Kind, RadioKinds.Rig), () =>
                RuleFor(p => p.Rig)
                    .NotNull()
                    .WithMessage(
                        "radio: kind rig requires a rig: block on the same port - it is the " +
                        "rig's DCD/strength/PTT re-presented as the port's radio."));

            When(p => !RadioKinds.Is(p.Radio!.Kind, RadioKinds.Rig), () =>
            {
                // The tait-ccdi (and future cabled-control) pairing rules, exactly as before -
                // the rig arm above must not weaken any of them.
                When(p => !p.Radio!.IsHeadEndBound, () =>
                    RuleFor(p => p.Transport)
                        .Must(t => t is SerialKissTransport or NinoTncTransport or OfdmFmTransportConfig)
                        .WithMessage(p =>
                            $"a local radio (port/serial) is only valid on a local modem transport " +
                            $"({TransportKinds.SerialKiss}, {TransportKinds.NinoTnc}, {TransportKinds.OfdmFm}) - a '{p.Transport?.Kind}' port has no " +
                            "locally-cabled radio control channel."));

                // An ofdm-fm port can key over a serial line (`ptt: serial:<device>`): that line
                // must not be the radio's control port, which the node opens for itself (#1103).
                When(p => !p.Radio!.IsHeadEndBound && p.Transport is OfdmFmTransportConfig, () =>
                    RuleFor(p => p)
                        .Must(p => !SameSerialDevice(
                            SoundModemValidator.SerialPttDevice(((OfdmFmTransportConfig)p.Transport).Ptt), p.Radio!.Port))
                        .WithMessage(p =>
                            $"ofdm-fm `ptt` and `radio.port` name the same serial device ('{p.Radio!.Port}'): " +
                            "the radio's control port cannot also key it. Key over another device, or with cm108."));

                When(p => p.Radio!.IsHeadEndBound, () =>
                {
                    RuleFor(p => p.Transport)
                        .Must(t => t is NinoTncTcpTransport)
                        .WithMessage(p =>
                            $"a head-end-bound radio pairs with a '{TransportKinds.NinoTncTcp}' transport (the co-located " +
                            $"full-control NinoTNC on the same head-end) - not a '{p.Transport?.Kind}' port.");

                    // "Same head-end" means SAME head-end: the transport-TYPE rule above admits a
                    // nino-tnc-tcp transport on instance A beside a radio on instance B, which is a
                    // split pair that can never be co-located hardware. When both halves carry an id,
                    // they must be equal (blank halves are reported by their own completeness rules).
                    RuleFor(p => p)
                        .Must(p => p.Transport is not NinoTncTcpTransport t
                            || string.IsNullOrWhiteSpace(t.HeadEndId)
                            || string.IsNullOrWhiteSpace(p.Radio!.HeadEndId)
                            || string.Equals(t.HeadEndId, p.Radio!.HeadEndId, StringComparison.Ordinal))
                        .WithMessage(p =>
                            $"a head-end-bound radio must live on the SAME head-end as its port's transport " +
                            $"(radio headEndId '{p.Radio!.HeadEndId}' != transport headEndId " +
                            $"'{(p.Transport as NinoTncTcpTransport)?.HeadEndId}') - the modem+radio pair is " +
                            "co-located on one instance.");
                });
            });
        });
    }

    // Two device paths name one serial device: equal as written, or once symlinks are followed
    // (a /dev/serial/by-id path and the /dev/ttyUSB it points at).
    private static bool SameSerialDevice(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && (string.Equals(a, b, StringComparison.Ordinal)
            || string.Equals(
                global::Packet.Node.Core.Rigs.ClaimedSerialDevices.Canonicalise(a), global::Packet.Node.Core.Rigs.ClaimedSerialDevices.Canonicalise(b), StringComparison.Ordinal));
}

/// <summary>
/// Validates a per-port radio-control attachment (<see cref="PortRadioConfig"/>):
/// a known <c>kind</c> (a typo'd one would otherwise silently fail at bring-up),
/// the binding-mode discipline for a cabled (non-<c>rig</c>) kind - <b>exactly one</b> of
/// <c>port</c> (the local control-channel device), <c>serial</c> (the local CCDI serial - the
/// stable identity that survives device renumbering), or <c>headEndId</c>+<c>deviceId</c> (a Tait
/// CCDI device on a split-station head-end, both halves required) - or, for kind <c>rig</c>,
/// that NO binding-mode field is set (the rig-backed radio dials the port's <c>rig:</c> daemon
/// instead) - plus a positive baud and a positive health interval when set. Kind knowledge lives
/// in <see cref="RadioKinds"/> (the same authority the radio factory resolves with), not here.
/// </summary>
public sealed class PortRadioValidator : AbstractValidator<PortRadioConfig>
{
    public PortRadioValidator()
    {
        RuleFor(r => r.Kind)
            .Must(RadioKinds.IsKnown)
            .WithMessage(r =>
                $"radio.kind '{r.Kind}' is not a known radio-control kind " +
                $"(expected one of: {string.Join(", ", RadioKinds.Names)}).");

        // Kind rig has no control channel of its own - it dials a SECOND, dedicated connection to
        // the port's rig: daemon - so the binding-mode fields (which describe a Tait CCDI link)
        // are meaningless and must stay unset. (That the rig: block exists is a cross-field rule
        // at the PortConfig level, where the sibling block is visible.)
        When(r => RadioKinds.Is(r.Kind, RadioKinds.Rig), () =>
            RuleFor(r => r)
                .Must(r => !HasNonEmptyPort(r) && !HasNonEmptySerial(r)
                    && !HasNonEmptyHeadEndId(r) && !HasNonEmptyDeviceId(r))
                .WithMessage(
                    "radio: kind rig has no control channel of its own (it dials the port's rig: " +
                    "daemon over a dedicated connection), so `port`, `serial`, `headEndId` and " +
                    "`deviceId` must not be set - they describe a tait-ccdi link."));

        When(r => !RadioKinds.Is(r.Kind, RadioKinds.Rig), () =>
        {
            // Pin the radio by EXACTLY ONE binding mode: the local device path (`port`), the local CCDI
            // serial (`serial`), or a split-station head-end device (`headEndId`+`deviceId`). Several is
            // ambiguous (which wins?); none leaves bring-up nothing to open.
            RuleFor(r => r)
                .Must(ExactlyOneBindingMode)
                .WithMessage(
                    "radio requires exactly one binding mode: `port` (the control-channel device, e.g. " +
                    "/dev/ttyUSB0), `serial` (the CCDI serial - the stable identity that survives device " +
                    "renumbering), or `headEndId`+`deviceId` (a Tait CCDI device on a split-station head-end); " +
                    "set one mode, not several, not none.");

            // A head-end binding needs BOTH halves - the instance id AND the device id on it.
            RuleFor(r => r)
                .Must(r => HasNonEmptyHeadEndId(r) && HasNonEmptyDeviceId(r))
                .When(r => HasNonEmptyHeadEndId(r) || HasNonEmptyDeviceId(r))
                .WithMessage(
                    "a head-end-bound radio requires BOTH `headEndId` (the head-end instance id) and " +
                    "`deviceId` (the device id on it) - set both, not one.");
        });

        RuleFor(r => r.Baud).GreaterThan(0).WithMessage("radio baud must be positive.");

        RuleFor(r => r.HealthIntervalSeconds!.Value).GreaterThan(0)
            .When(r => r.HealthIntervalSeconds.HasValue)
            .WithMessage("radio healthIntervalSeconds must be positive (omit it for the 10 s default).");

        // A resident hail responder must know whom to answer (v1 is point-to-point).
        RuleFor(r => r.HailResponderPeer)
            .Must(peer => peer.Length == TaitSdmSideChannel.IdentityLength)
            .When(r => r.HailResponder)
            .WithMessage(
                $"radio.hailResponderPeer must be exactly {TaitSdmSideChannel.IdentityLength} characters " +
                "(the neighbour's SDM data identity) when hailResponder is enabled.");
    }

    private static bool HasNonEmptyPort(PortRadioConfig r) => !string.IsNullOrWhiteSpace(r.Port);

    private static bool HasNonEmptySerial(PortRadioConfig r) => !string.IsNullOrWhiteSpace(r.Serial);

    private static bool HasNonEmptyHeadEndId(PortRadioConfig r) => !string.IsNullOrWhiteSpace(r.HeadEndId);

    private static bool HasNonEmptyDeviceId(PortRadioConfig r) => !string.IsNullOrWhiteSpace(r.DeviceId);

    // Exactly one of the three binding modes. A partial head-end binding (only one of
    // headEndId/deviceId) still counts as "attempting head-end mode" for exclusivity - the
    // completeness rule above reports the missing half separately, so a lone headEndId gives one
    // clear error, not a confusing "no binding mode".
    private static bool ExactlyOneBindingMode(PortRadioConfig r)
    {
        var modes =
            (HasNonEmptyPort(r) ? 1 : 0) +
            (HasNonEmptySerial(r) ? 1 : 0) +
            (HasNonEmptyHeadEndId(r) || HasNonEmptyDeviceId(r) ? 1 : 0);
        return modes == 1;
    }
}

/// <summary>
/// Validates a port's <c>rig:</c> attachment (<see cref="PortRigConfig"/>): a known kind, the
/// binding-shape discipline - the BYO-daemon shape (<c>host</c>/<c>port</c>, either rig kind) or
/// the node-managed shape (<c>device</c>+<c>model</c>, hamlib only, no <c>port</c>, no remote
/// <c>host</c>) - plus a non-empty host, a sane TCP port when set, and positive poll cadences
/// when set. Kind and shape knowledge live in <see cref="RigKinds"/> /
/// <see cref="PortRigConfig.IsNodeManaged"/> (the same authorities the rig factory and the port
/// supervisor resolve with), not here.
/// </summary>
public sealed class PortRigValidator : AbstractValidator<PortRigConfig>
{
    public PortRigValidator()
    {
        RuleFor(r => r.Kind)
            .Must(RigKinds.IsKnown)
            .WithMessage(r =>
                $"rig.kind '{r.Kind}' is not a known rig-control kind " +
                $"(expected one of: {string.Join(", ", RigKinds.Names)}).");

        RuleFor(r => r.Host)
            .Must(h => !string.IsNullOrWhiteSpace(h))
            .WithMessage("rig.host must not be empty (omit it for the 127.0.0.1 default).");

        RuleFor(r => r.Port!.Value).InclusiveBetween(1, 65535)
            .When(r => r.Port.HasValue)
            .WithMessage(r =>
                $"rig.port must be in 1..65535 (omit it for the kind default, " +
                $"{RigKinds.Hamlib} → {RigKinds.DefaultPort(RigKinds.Hamlib)}, " +
                $"{RigKinds.Flrig} → {RigKinds.DefaultPort(RigKinds.Flrig)}).");

        // The node-managed shape (`device` set → the node spawns and supervises rigctld):
        // `model` is what rigctld -m needs to speak the rig's CAT dialect, so it is required;
        // flrig is a GUI app the node can't sensibly spawn, so the shape is hamlib-only;
        // `port`/a remote `host` describe a daemon somebody ELSE runs, which contradicts a
        // locally-spawned one. (Mirrors PortRadioValidator's binding-mode discipline.)
        When(r => r.IsNodeManaged, () =>
        {
            RuleFor(r => r.Model)
                .NotNull()
                .WithMessage(
                    "a node-managed rig (`device` set) requires `model` - the hamlib rig model " +
                    "number rigctld is launched with (see `rigctl -l` for the list).");

            RuleFor(r => r)
                .Must(r => RigKinds.Is(r.Kind, RigKinds.Hamlib))
                .WithMessage(
                    "a node-managed rig (`device` set) must be kind `hamlib` - the node spawns " +
                    "rigctld itself. flrig is a GUI application the node cannot spawn; run it " +
                    "yourself and bind by `host`/`port` instead.");

            RuleFor(r => r.Port)
                .Null()
                .WithMessage(
                    "a node-managed rig (`device` set) must not set `port` - the node spawns " +
                    "rigctld on a loopback port it allocates itself. Set `host`/`port` (without " +
                    "`device`) to point at a daemon you run yourself.");

            RuleFor(r => r.Host)
                .Must(h => string.IsNullOrWhiteSpace(h) || h == "127.0.0.1")
                .WithMessage(
                    "a node-managed rig (`device` set) must not set a remote `host` - the node " +
                    "spawns rigctld locally on 127.0.0.1. Set `host`/`port` (without `device`) " +
                    "to point at a daemon running elsewhere.");
        });

        RuleFor(r => r.Model!.Value).GreaterThan(0)
            .When(r => r.Model.HasValue)
            .WithMessage("rig.model must be positive (a hamlib rig model number - see `rigctl -l`).");

        RuleFor(r => r.SerialSpeed!.Value).GreaterThan(0)
            .When(r => r.SerialSpeed.HasValue)
            .WithMessage("rig.serialSpeed must be positive (baud; omit it for hamlib's per-model default).");

        // `model`/`serialSpeed` describe the daemon the node spawns; without `device` there is
        // no spawned daemon for them to describe - a BYO daemon already knows its own rig.
        When(r => !r.IsNodeManaged, () =>
        {
            RuleFor(r => r.Model)
                .Null()
                .WithMessage(
                    "rig.model only applies to a node-managed rig - set `device` (the rig's " +
                    "serial device path) with it, or drop it for the `host`/`port` shape (your " +
                    "own daemon already knows its rig).");

            RuleFor(r => r.SerialSpeed)
                .Null()
                .WithMessage(
                    "rig.serialSpeed only applies to a node-managed rig - set `device` (the " +
                    "rig's serial device path) with it, or drop it for the `host`/`port` shape.");
        });

        RuleFor(r => r.PollIntervalSeconds!.Value).GreaterThan(0)
            .When(r => r.PollIntervalSeconds.HasValue)
            .WithMessage("rig.pollIntervalSeconds must be positive (omit it for the 5 s default).");

        RuleFor(r => r.MeterIntervalSeconds!.Value).GreaterThan(0)
            .When(r => r.MeterIntervalSeconds.HasValue)
            .WithMessage("rig.meterIntervalSeconds must be positive (omit it for the 1 s default).");
    }
}

/// <summary>
/// Validates a <see cref="NinoTncTcpTransport"/> - the full-control NinoTNC over a split-station
/// head-end: a non-empty head-end id + device id (the <c>(headEndId, deviceId)</c> binding resolved
/// at bring-up) and the 0..15 mode range (mirroring the local <see cref="NinoTncValidator"/>). That
/// the referenced head-end id actually exists is a whole-config check in
/// <see cref="NodeConfigValidator"/> (it needs the head-ends list).
/// </summary>
public sealed class NinoTncTcpValidator : AbstractValidator<NinoTncTcpTransport>
{
    public NinoTncTcpValidator()
    {
        RuleFor(t => t.HeadEndId).NotEmpty()
            .WithMessage("nino-tnc-tcp transport requires a headEndId (the head-end instance id).");
        RuleFor(t => t.DeviceId).NotEmpty()
            .WithMessage("nino-tnc-tcp transport requires a deviceId (the NinoTNC device id on the head-end).");
        RuleFor(t => t.Mode).InclusiveBetween(0, 15)
            .WithMessage("nino-tnc-tcp mode must be in 0..15.");
    }
}

/// <summary>
/// Validates a per-port AX.25 compatibility profile (<see cref="PortCompatConfig"/>).
/// A typo'd preset or quirks name is a config error - it would otherwise silently
/// resolve as the default, the accept-then-ignore failure the named-flag discipline
/// exists to prevent. Name knowledge lives in <see cref="Ax25CompatPresets"/> (the
/// same authority the supervisor resolves with), not here.
/// </summary>
public sealed class PortCompatValidator : AbstractValidator<PortCompatConfig>
{
    public PortCompatValidator()
    {
        RuleFor(c => c.Preset)
            .Must(Ax25CompatPresets.IsKnownPreset)
            .WithMessage(c =>
                $"compat.preset '{c.Preset}' is not a known AX.25 parse preset " +
                $"(expected one of: {string.Join(", ", Ax25CompatPresets.PresetNames)} - or omit it for lenient).");

        RuleFor(c => c.Quirks)
            .Must(Ax25CompatPresets.IsKnownQuirks)
            .WithMessage(c =>
                $"compat.quirks '{c.Quirks}' is not a known session-quirks selector " +
                $"(expected one of: {string.Join(", ", Ax25CompatPresets.QuirksNames)} - or omit it for default).");
    }
}

/// <summary>
/// Validates a per-port link policy (<see cref="PortLinkConfig"/>). Both members are enums, so
/// a typo'd YAML/JSON <em>name</em> is already rejected at parse time (the candidate config is
/// thrown out whole); what survives to here is a numeric value outside the declared set - which
/// the JSON enum converter accepts on read - so an out-of-range <c>dial: 99</c> is answered with
/// a named 422 rather than silently resolving as some default.
/// </summary>
public sealed class PortLinkValidator : AbstractValidator<PortLinkConfig>
{
    public PortLinkValidator()
    {
        RuleFor(l => l.Dial).IsInEnum()
            .WithMessage(l =>
                $"link.dial '{(int)l.Dial}' is not a known dial preference " +
                $"(expected one of: {string.Join(", ", Enum.GetNames<LinkDialPreference>())} - or omit it for auto).");

        RuleFor(l => l.PreConnectXid).IsInEnum()
            .WithMessage(l =>
                $"link.preConnectXid '{(int)l.PreConnectXid}' is not a known pre-connect-XID preference " +
                $"(expected one of: {string.Join(", ", Enum.GetNames<LinkPreConnectXid>())} - or omit it for auto).");
    }
}

/// <summary>
/// Validates the per-port KISS knobs. Every one is a single <b>byte on the wire</b>
/// (0..255) - that is the KISS protocol - so an out-of-range value is rejected here,
/// by name and with its units, rather than reaching the transport.
/// <para>
/// This validator is why <see cref="KissParams"/> is <c>int?</c> rather than <c>byte?</c>
/// (#672): a <c>byte?</c> made an out-of-range value fail JSON model binding, so the API
/// answered a bare <b>400</b> with no field name instead of the 422 every other bad value
/// gets. The messages name the unit, because the trap is thinking in milliseconds - the
/// panel itself made exactly that mistake and posted <c>txDelay: 300</c>.
/// </para>
/// </summary>
public sealed class KissParamsValidator : AbstractValidator<KissParams>
{
    private const string TenMs =
        "in units of 10 ms, so 30 means 300 ms and 255 (2.55 s) is the longest KISS can express";

    public KissParamsValidator()
    {
        RuleFor(k => k.TxDelay!.Value).InclusiveBetween(0, 255)
            .When(k => k.TxDelay.HasValue)
            .WithMessage(k => $"kiss.txDelay must be in 0..255 ({TenMs}) - got {k.TxDelay}.");

        RuleFor(k => k.Persistence!.Value).InclusiveBetween(0, 255)
            .When(k => k.Persistence.HasValue)
            .WithMessage(k => $"kiss.persistence must be in 0..255 (the KISS p-persistence byte; 255 = always transmit when the channel is clear) - got {k.Persistence}.");

        RuleFor(k => k.SlotTime!.Value).InclusiveBetween(0, 255)
            .When(k => k.SlotTime.HasValue)
            .WithMessage(k => $"kiss.slotTime must be in 0..255 ({TenMs}) - got {k.SlotTime}.");

        RuleFor(k => k.TxTail!.Value).InclusiveBetween(0, 255)
            .When(k => k.TxTail.HasValue)
            .WithMessage(k => $"kiss.txTail must be in 0..255 ({TenMs}) - got {k.TxTail}.");
    }
}

/// <summary>Validates a <see cref="SerialKissTransport"/>.</summary>
public sealed class SerialKissValidator : AbstractValidator<SerialKissTransport>
{
    public SerialKissValidator()
    {
        RuleFor(t => t.Device).NotEmpty().WithMessage("serial-kiss transport requires a device.");
        RuleFor(t => t.Baud).GreaterThan(0).WithMessage("serial-kiss baud must be positive.");
    }
}

/// <summary>Validates a <see cref="NinoTncTransport"/> incl. the 0-15 mode range.</summary>
public sealed class NinoTncValidator : AbstractValidator<NinoTncTransport>
{
    public NinoTncValidator()
    {
        RuleFor(t => t.Device).NotEmpty().WithMessage("nino-tnc transport requires a device.");
        RuleFor(t => t.Baud).GreaterThan(0).WithMessage("nino-tnc baud must be positive.");
        RuleFor(t => t.Mode).InclusiveBetween(0, 15).WithMessage("nino-tnc mode must be in 0..15.");
    }
}

/// <summary>Validates a <see cref="KissTcpTransport"/>.</summary>
public sealed class KissTcpValidator : AbstractValidator<KissTcpTransport>
{
    public KissTcpValidator()
    {
        RuleFor(t => t.Host).NotEmpty().WithMessage("kiss-tcp transport requires a host.");
        RuleFor(t => t.Port).InclusiveBetween(1, 65535).WithMessage("kiss-tcp port must be in 1..65535.");
    }
}

/// <summary>Validates an <see cref="AxudpTransport"/> (remote host/port + the
/// local bind port; localPort 0 = ephemeral, so it is allowed).</summary>
public sealed class AxudpValidator : AbstractValidator<AxudpTransport>
{
    public AxudpValidator()
    {
        RuleFor(t => t.Host).NotEmpty().WithMessage("axudp transport requires a host (the remote peer).");
        RuleFor(t => t.Port).InclusiveBetween(1, 65535).WithMessage("axudp port must be in 1..65535.");
        // localPort 0 means "pick an ephemeral port" (send-only / monitor); a
        // bound port for receiving must be in range.
        RuleFor(t => t.LocalPort).InclusiveBetween(0, 65535).WithMessage("axudp localPort must be in 0..65535 (0 = ephemeral).");
    }
}

/// <summary>
/// Validates a <see cref="TaitTransparentTransportConfig"/>: exactly one binding mode -
/// <c>device</c> (local path), <c>serial</c> (local CCDI serial), or <c>headEndId</c>+<c>deviceId</c>
/// (a split-station head-end device, both halves required, #585) - the two bauds and the FFSK
/// baud are positive, and the lead-in is non-negative. Mirrors <see cref="PortRadioValidator"/>'s
/// binding-mode discipline. That a referenced head-end id is actually declared is a whole-config
/// check in <see cref="NodeConfigValidator"/> (it needs the head-ends list).
/// </summary>
public sealed class TaitTransparentValidator : AbstractValidator<TaitTransparentTransportConfig>
{
    public TaitTransparentValidator()
    {
        // Pin the radio by EXACTLY ONE binding mode: the local device path (`device`), the local
        // CCDI serial (`serial`), or a split-station head-end device (`headEndId`+`deviceId`).
        // Several is ambiguous (which wins?); none leaves bring-up nothing to open.
        RuleFor(t => t)
            .Must(ExactlyOneBindingMode)
            .WithMessage(
                "tait-transparent transport requires exactly one binding mode: `device` (the radio's " +
                "serial device path), `serial` (the CCDI serial - the stable identity that survives " +
                "device renumbering), or `headEndId`+`deviceId` (the radio's serial port on a " +
                "split-station head-end); set one mode, not several, not none.");

        // A head-end binding needs BOTH halves - the instance id AND the device id on it.
        RuleFor(t => t)
            .Must(t => HasNonEmptyHeadEndId(t) && HasNonEmptyDeviceId(t))
            .When(t => HasNonEmptyHeadEndId(t) || HasNonEmptyDeviceId(t))
            .WithMessage(
                "a head-end-bound tait-transparent transport requires BOTH `headEndId` (the head-end " +
                "instance id) and `deviceId` (the device id on it) - set both, not one.");

        RuleFor(t => t.Baud).GreaterThan(0).WithMessage("tait-transparent baud must be positive.");
        RuleFor(t => t.TransparentBaud).GreaterThan(0).WithMessage("tait-transparent transparentBaud must be positive.");
        RuleFor(t => t.FfskBaud).GreaterThan(0).WithMessage("tait-transparent ffskBaud must be positive.");
        RuleFor(t => t.LeadInMs).GreaterThanOrEqualTo(0).WithMessage("tait-transparent leadInMs must be non-negative.");
    }

    private static bool HasNonEmptyDevice(TaitTransparentTransportConfig t) => !string.IsNullOrWhiteSpace(t.Device);

    private static bool HasNonEmptySerial(TaitTransparentTransportConfig t) => !string.IsNullOrWhiteSpace(t.Serial);

    private static bool HasNonEmptyHeadEndId(TaitTransparentTransportConfig t) => !string.IsNullOrWhiteSpace(t.HeadEndId);

    private static bool HasNonEmptyDeviceId(TaitTransparentTransportConfig t) => !string.IsNullOrWhiteSpace(t.DeviceId);

    // Exactly one of the three binding modes. A partial head-end binding (only one of
    // headEndId/deviceId) still counts as "attempting head-end mode" for exclusivity - the
    // completeness rule above reports the missing half separately, so a lone headEndId gives one
    // clear error, not a confusing "no binding mode". Mirrors PortRadioValidator.
    private static bool ExactlyOneBindingMode(TaitTransparentTransportConfig t)
    {
        var modes =
            (HasNonEmptyDevice(t) ? 1 : 0) +
            (HasNonEmptySerial(t) ? 1 : 0) +
            (HasNonEmptyHeadEndId(t) || HasNonEmptyDeviceId(t) ? 1 : 0);
        return modes == 1;
    }
}

/// <summary>
/// Validates an <see cref="AxudpMultipointTransport"/> (the BPQ <c>BPQAXIP</c> analog):
/// the local bind port, each peer's callsign / host / port, and that no two peers share
/// a callsign (the routing key must be unique - a duplicate would make routing ambiguous).
/// </summary>
public sealed class AxudpMultipointValidator : AbstractValidator<AxudpMultipointTransport>
{
    public AxudpMultipointValidator()
    {
        // The one shared socket must bind a real port (no ephemeral 0: partners MAP back
        // to a fixed port, so a non-deterministic bind would be unreachable).
        RuleFor(t => t.LocalPort).InclusiveBetween(1, 65535)
            .WithMessage("axudp-multipoint localPort must be in 1..65535 (the fixed port partners MAP back to).");

        RuleForEach(t => t.Peers).SetValidator(new AxudpPeerValidator());

        // No two peers may share a callsign - the callsign is the outbound routing key, so a
        // duplicate is an ambiguous MAP. Compared on the parsed Callsign (so "G7XYZ-0" and
        // "G7XYZ" collide), skipping peers whose callsign doesn't parse (the per-peer rule
        // already reports those).
        RuleFor(t => t.Peers)
            .Must(NoDuplicateCallsigns)
            .WithMessage("axudp-multipoint peers must have unique callsigns (the callsign is the routing key).");
    }

    private static bool NoDuplicateCallsigns(IReadOnlyList<AxudpPeerConfig> peers)
    {
        var seen = new HashSet<Callsign>();
        foreach (var peer in peers)
        {
            if (Callsign.TryParse(peer.Call, out var call) && !seen.Add(call))
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>Validates one <see cref="AxudpPeerConfig"/> (a BPQ <c>MAP</c> line).</summary>
public sealed class AxudpPeerValidator : AbstractValidator<AxudpPeerConfig>
{
    public AxudpPeerValidator()
    {
        RuleFor(p => p.Call)
            .Must(c => Callsign.TryParse(c, out _))
            .WithMessage(p => $"axudp-multipoint peer call '{p.Call}' is not a valid callsign.");
        RuleFor(p => p.Host).NotEmpty().WithMessage("axudp-multipoint peer requires a host.");
        RuleFor(p => p.Port).InclusiveBetween(1, 65535).WithMessage("axudp-multipoint peer port must be in 1..65535.");
    }
}

/// <summary>Validates the optional per-port AX.25 tuning.</summary>
public sealed class Ax25ParamsValidator : AbstractValidator<Ax25PortParams>
{
    public Ax25ParamsValidator()
    {
        RuleFor(p => p.T1Ms!.Value).GreaterThan(0).When(p => p.T1Ms.HasValue).WithMessage("T1Ms must be positive.");
        // T2Ms = 0 is meaningful: it disables the §6.7.1.2 acknowledge delay,
        // restoring ack-per-frame (one RR per received I-frame).
        RuleFor(p => p.T2Ms!.Value).GreaterThanOrEqualTo(0).When(p => p.T2Ms.HasValue)
            .WithMessage("T2Ms must be >= 0 (0 disables the T2 acknowledge delay - ack per frame).");
        RuleFor(p => p.T3Ms!.Value).GreaterThan(0).When(p => p.T3Ms.HasValue).WithMessage("T3Ms must be positive.");
        RuleFor(p => p.N2!.Value).GreaterThan(0).When(p => p.N2.HasValue).WithMessage("N2 must be positive.");
        // k is a PORT seed applied to every session the port builds. The wire bound is the
        // session's modulus, not this number: at modulus 8 at most Modulus-1 = 7 I-frames
        // can be outstanding (section 4.2.4 sizes V(S) mod 8; 6.4.4.1 stops at
        // V(S) = V(A) + k), and Ax25SessionContext.EffectiveWindow clamps the live value
        // to Modulus-1 per session (packet-net/packet.net#696, C083). A seed above 7 is
        // therefore legal (it is what lets a mod-128 / SABME link, which negotiates
        // min(ours, peer) by XID, run a window wider than 7) but is only reached on
        // extended links; NodeConfigWarnings.WideWindowSeeds says so on the boot log.
        RuleFor(p => p.WindowSize!.Value).InclusiveBetween(1, 127).When(p => p.WindowSize.HasValue)
            .WithMessage("WindowSize (k) must be in 1..127 (values above 7 only take effect on mod-128 links; mod-8 sessions clamp to 7).");
        // N1 / PACLEN: a sensible floor (>= 16 - below that an I-frame is almost all
        // header, and the segmenter needs room for a payload) up to the AX.25 v2.2
        // ceiling (256 octets - the XID-default N1 and the largest the spec negotiates).
        // An HF port wanting ~80 sits comfortably in range. Out-of-range is rejected,
        // not clamped, matching the per-port tuning discipline.
        RuleFor(p => p.N1!.Value).InclusiveBetween(16, 256).When(p => p.N1.HasValue)
            .WithMessage("N1 (PACLEN) must be in 16..256 octets (the AX.25 v2.2 max info-field length).");
        RuleFor(p => p.MaxCachedPeers!.Value).GreaterThan(0).When(p => p.MaxCachedPeers.HasValue)
            .WithMessage("MaxCachedPeers must be positive.");
    }
}

/// <summary>
/// Validates a <see cref="SoundModemTransportConfig"/>: a known modem mode, a capture
/// rate the modem's decimator can divide down to the mode's DSP rate, an in-passband
/// centre frequency where one applies, and a parseable PTT spec.
/// </summary>
public sealed class SoundModemValidator : AbstractValidator<SoundModemTransportConfig>
{
    // The exposed mode set is the shared catalogue's, minus bpsk1200-multi: the 1200-baud
    // diversity bank is not exposed (no over-the-air evidence yet - bpsk1200 stays the legacy
    // single-carrier modem, via the deliberate override in SoundModemFrameTransport.CreateModem).
    // Sourcing this from ModemCatalog keeps it from drifting again.
    private static readonly string[] KnownModes =
        ModemCatalog.KnownModes.Where(m => m != "bpsk1200-multi").ToArray();

    public SoundModemValidator()
    {
        RuleFor(t => t.Device)
            .NotEmpty()
            .WithMessage("soundmodem transport requires `device` (an ALSA device such as `default` or `plughw:1,0`, or a `flex:<radio>[:slice][@station]` FlexRadio device).");

        RuleFor(t => t.Mode)
            .Must(mode => KnownModes.Contains(mode, StringComparer.OrdinalIgnoreCase)
                || RemovedSoundModemModes.Contains(mode)) // refused by PortConfigValidator
            .WithMessage(t =>
                $"soundmodem `mode` '{t.Mode}' is not one of: {string.Join(", ", KnownModes)}.");

        // The RX pipeline captures at CaptureRate and decimates by an integer factor to the
        // mode's DSP rate: 48000 for the 9600 baseband modes, 12000 for everything else.
        // A flex: device supplies its own DAX sample clock, so captureRate does not apply.
        RuleFor(t => t)
            .Must(t => t.CaptureRate > 0 && t.CaptureRate % DspRate(t.Mode) == 0)
            .When(t => KnownModes.Contains(t.Mode, StringComparer.OrdinalIgnoreCase)
                && !FlexDevice.IsFlex(t.Device))
            .WithMessage(t =>
                $"soundmodem `captureRate` {t.CaptureRate} must be a positive multiple of {DspRate(t.Mode)} " +
                $"(the DSP rate for mode '{t.Mode}'); 48000 works for every mode.");

        // A centre frequency is settable on the variable-centre families (afsk/bpsk/qpsk), which
        // take it natively, and on the spec-fixed freedv-*/ms110d-* families, which take it by
        // audio shift (CentreSemantics.Shifted, pdn-soundmodem 0.37+). Either way it must leave
        // room for the mode's occupied bandwidth inside the audio passband.
        RuleFor(t => t.Frequency)
            .Must(f => f == 0 || (f >= 300 && f <= 3300))
            .When(t => ModemCatalog.AcceptsCentreFrequency(t.Mode.ToLowerInvariant()))
            .WithMessage("soundmodem `frequency` must be 0 (mode default) or 300-3300 Hz (the audio passband).");

        // The baseband fsk*/c4fsk* modes run DC-to-Nyquist and have no settable carrier; reject
        // a non-zero frequency rather than silently ignoring it (matches the daemon and
        // ModemCatalog.Create, which throws).
        RuleFor(t => t.Frequency)
            .Must(f => f == 0)
            .When(t => KnownModes.Contains(t.Mode, StringComparer.OrdinalIgnoreCase)
                && !ModemCatalog.AcceptsCentreFrequency(t.Mode.ToLowerInvariant()))
            .WithMessage(t =>
                $"soundmodem `frequency` is not settable for mode '{t.Mode}' (a DC-to-Nyquist baseband mode) - use 0.");

        // Diversity-bank knobs (the bpsk300*/qpsk* banks): range-checked here; ignored by
        // non-bank modes.
        RuleFor(t => t.OffsetPairs)
            .Must(p => p is null or >= 0)
            .WithMessage("soundmodem `offsetPairs` must be >= 0 (0 = a single modem; null = the mode default).");

        RuleFor(t => t.OffsetStepHz)
            .Must(s => s is null or > 0)
            .WithMessage("soundmodem `offsetStepHz` must be > 0 Hz (null = the mode default).");

        RuleFor(t => t.PskDetector)
            .Must(d => d is null
                || d.Equals("coherent", StringComparison.OrdinalIgnoreCase)
                || d.Equals("differential", StringComparison.OrdinalIgnoreCase))
            .WithMessage("soundmodem `pskDetector` must be `coherent` or `differential` (null = the catalogue default).");

        RuleFor(t => t.Ptt)
            .Must(ValidPttSpec)
            .WithMessage(
                "soundmodem `ptt` must be empty (VOX), `serial:<device>[:rts|:dtr]`, or `cm108:<hidraw>[:gpio]`.");

        // A flex: device keys itself over CAT - a configured PTT would be ignored, so reject it.
        RuleFor(t => t.Ptt)
            .Must(string.IsNullOrEmpty)
            .When(t => FlexDevice.IsFlex(t.Device))
            .WithMessage("soundmodem `ptt` must be empty for a `flex:` device - the radio keys itself.");
    }

    private static int DspRate(string mode) => ModemCatalog.DspRateFor(mode.ToLowerInvariant());

    /// <summary>The device a <c>serial:&lt;device&gt;[:rts|:dtr]</c> PTT spec keys over; null for
    /// any other spec (VOX, cm108).</summary>
    internal static string? SerialPttDevice(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        string[] parts = spec.Split(':');
        return parts switch
        {
            ["serial", var device] when !string.IsNullOrWhiteSpace(device) => device,
            ["serial", var device, _] when !string.IsNullOrWhiteSpace(device) => device,
            _ => null,
        };
    }

    internal static bool ValidPttSpec(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return true;
        }

        string[] parts = spec.Split(':');
        return parts switch
        {
            ["serial", var device] => !string.IsNullOrWhiteSpace(device),
            ["serial", var device, "rts" or "dtr"] => !string.IsNullOrWhiteSpace(device),
            ["cm108", var device] => !string.IsNullOrWhiteSpace(device),
            ["cm108", var device, var gpio] =>
                !string.IsNullOrWhiteSpace(device) && int.TryParse(gpio, out int pin) && pin is >= 1 and <= 8,
            _ => false,
        };
    }
}

/// <summary>
/// Validates an <see cref="OfdmFmTransportConfig"/>: an audio device, a parseable PTT spec, and -
/// when set - an occupied-bandwidth cap no narrower than the station's narrowest burst.
/// </summary>
/// <remarks>
/// The cap is the one modem setting the port carries. The station refuses a cap below
/// <see cref="M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz"/> or a non-positive one at
/// construction, which would fault the port at bring-up; refusing it as a config error says what
/// to do instead.
/// </remarks>
public sealed class OfdmFmValidator : AbstractValidator<OfdmFmTransportConfig>
{
    public OfdmFmValidator()
    {
        RuleFor(t => t.Device)
            .NotEmpty()
            .WithMessage("ofdm-fm transport requires `device` (an ALSA device such as `default` or `plughw:1,0`).");

        RuleFor(t => t.Ptt)
            .Must(SoundModemValidator.ValidPttSpec)
            .WithMessage("ofdm-fm `ptt` must be empty (VOX), `serial:<device>[:rts|:dtr]`, or `cm108:<hidraw>[:gpio]`.");

        RuleFor(t => t.OccupiedBandwidthKhz!.Value)
            .Must(khz => double.IsFinite(khz) && khz >= M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz)
            .When(t => t.OccupiedBandwidthKhz.HasValue)
            .WithMessage(t =>
                $"ofdm-fm `occupiedBandwidthKhz` {t.OccupiedBandwidthKhz} is too narrow: the station's narrowest burst " +
                $"occupies {M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} kHz. " +
                "Set a wider cap, or leave it out for no cap.");

        RuleFor(t => t.RawCapture!.Path)
            .NotEmpty()
            .When(t => t.RawCapture is not null)
            .WithMessage("ofdm-fm `rawCapture.path` is required when rawCapture is on.");

        RuleFor(t => t.RawCapture!.MaxBytes)
            .GreaterThan(0)
            .When(t => t.RawCapture is not null)
            .WithMessage("ofdm-fm `rawCapture.maxBytes` must be greater than 0.");

        RuleFor(t => t.RawCapture!.ChunkMinutes)
            .GreaterThan(0)
            .When(t => t.RawCapture is not null)
            .WithMessage("ofdm-fm `rawCapture.chunkMinutes` must be greater than 0.");
    }
}
