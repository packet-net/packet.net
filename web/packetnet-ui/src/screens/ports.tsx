// ============================================================
// pdn - Ports (§7): profile-first port editor + save-confirm. Port of the design
// handoff's screens-manage.jsx Ports/PortEditor, wired to the typed API client and
// the UI catalogue (lib/catalogue.ts).
// ============================================================
import { useEffect, useRef, useState, type ReactNode } from "react";
import { useNavigate } from "react-router-dom";
import {
  Button, Badge, Card, StatusDot, Input, Field, Label, Tooltip,
  Slider, Select, Switch, Modal, Sheet, EmptyState, Icon,
} from "@/components/ui";
import { Page, PageHeader } from "@/components/layout/shell";
import { cn } from "@/lib/utils";
import { PingButton } from "@/components/ping";
import { DoctorButton } from "@/components/doctor";
import type {
  PortConfig, PortStatus, TransportConfig, TransportKind, AuthorableTransportKind, AxudpPeer, Ax25PortParams, KissParams, PortSetup, PortBeacon,
  PortCompatConfig, CompatPreset, PortLinkConfig, LinkDialPreference, LinkPreConnectXid,
  PortM0lteMapConfig, M0lteMapLinkType,
  RadioConfig, RadioScanResult, ReconcileResult, ValidationProblem,
  RigConfig, RigScan, RigScanDevice, RigModelCatalogue, NinoMode,
  TaitProgramInfo, TaitProgramEvent, TaitProgramState, TaitProgramMode, TaitRadioSettings, TaitRadioConnections, TaitProgrammingPort,
  TaitProgramBandwidth, TaitProgramPower, TaitProgramProfile, TaitTestTxResult, TaitTestTxVerdict,
} from "@/lib/types";
import {
  RADIO_PROFILES, NINO_MODES, ninoModeLabel, SOUNDMODEM_MODES, REMOVED_SOUNDMODEM_MODES, CHANNEL_MODES,
  LINK_DIFFICULTY, PARAM_HELP,
  LINK_DIAL_OPTIONS, LINK_DIAL_HELP, LINK_XID_OPTIONS, LINK_XID_HELP,
  KIND_LABEL, KIND_USES_KISS, persistPct, pctToPersist, tenMsToMs, msToTenMs,
} from "@/lib/catalogue";
import { portDotState, portHealth, portIsServing, portIsSettling } from "@/lib/health";
import { api, apiMode, useQuery, subscribeRadioProgram, ConfigRejected, PortLifecycleUnavailable } from "@/lib/api";
import { useAuth } from "@/app/auth";
import { AudioAndPttFields, BandwidthField, NARROW_KHZ, bandwidthLabel } from "@/screens/port-audio";

// Transport kinds that can carry a LOCALLY-CABLED radio-control attachment - the kinds with a
// modem on this machine (serial-kiss, nino-tnc, and ofdm-fm, whose station takes the radio's
// carrier), where a physical radio sits beside the modem this node could cable to (server:
// PortConfigValidator's pairing rules). A head-end-bound radio pairs with nino-tnc-tcp instead,
// and a `rig`-kind radio (the port's CAT daemon re-presented) pairs with anything - see
// radioPairsWith below, which mirrors all three rules.
const RADIO_CAPABLE_KINDS = new Set<TransportKind>(["serial-kiss", "nino-tnc", "ofdm-fm"]);

// The transport kinds this editor AUTHORS. The other two server kinds (nino-tnc-tcp,
// tait-transparent) are created elsewhere - head-end adopt writes a nino-tnc-tcp port bound to a
// head-end modem + radio, tait-transparent is config-file authored - and are shown read-only here:
// the editor has no picker for a head-end device inventory, and re-typing such a port from this
// screen would strand its radio. They still round-trip byte-for-byte through a save.
const READ_ONLY_KINDS = new Set<TransportKind>(["nino-tnc-tcp", "tait-transparent"]);

// What the ENGINE does with an unset (null) block - shown as placeholders so an operator can see
// what a blank field means without the editor having to write a value to say it. AX.25:
// Ax25SessionParameters' own null semantics (T1V 6 s, T2 3 s, T3 300 s, N2 10, k 4, N1 256), fed by
// PortSupervisor.MapAx25Params. KISS: TXDELAY/PERSIST/SLOTTIME are opt-in - unset leaves the modem
// on its own firmware default - while TXTAIL has an implicit 0 sent on every apply (#465), see
// PortSupervisor.ApplyKissParamsToModemAsync.
export const ENGINE_AX25_DEFAULTS: Record<string, number> = { t1Ms: 6000, t2Ms: 3000, t3Ms: 300000, n2: 10, windowSize: 4, n1: 256 };
export const ENGINE_KISS_DEFAULTS: Record<string, string> = { txDelay: "modem default", slotTime: "modem default", persistence: "modem default", txTail: "0" };

// An ofdm-fm link's rate for the status card: bit/s under 10 kbit/s, else kbit/s.
function linkRate(bitsPerSecond: number | null): string {
  if (bitsPerSecond == null) return "rate unknown";
  return bitsPerSecond >= 10_000
    ? `${(bitsPerSecond / 1000).toFixed(1)} kbit/s`
    : `${Math.round(bitsPerSecond)} bit/s`;
}

// A link's rate line: one figure each way, or "rate unknown" once when the modem has measured
// neither direction yet, rather than saying it twice.
export function linkRateText(outBitsPerSecond: number | null, backBitsPerSecond: number | null): string {
  if (outBitsPerSecond == null && backBitsPerSecond == null) return "rate unknown";
  return `${linkRate(outBitsPerSecond)} out, ${linkRate(backBitsPerSecond)} back`;
}

// ---- the editor draft: a PortConfig plus the operator-facing setup choices ----
export interface PortDraft {
  id: string;
  enabled: boolean;
  transport: TransportConfig;
  // The SERVER channel profile (ChannelProfiles.Names), carried verbatim from the loaded port.
  // Never a RADIO_PROFILES id - that catalogue is a UI-only baseline picker (#690 C002).
  profile: string | null;
  // The AX.25 / KISS blocks EXACTLY as the server holds them: null stays null (the engine's own
  // defaults apply, and the editor shows them as placeholders), a partial block stays partial.
  // Editing one field of a null block creates a block with just that field - the server fills
  // the rest, so a save never materialises timings the operator did not ask for (#690 C005).
  ax25: Ax25PortParams | null;
  kiss: KissParams | null;
  setup: PortSetup;
  // The per-port beacon override is edited on the Config → Beacons tab, not here;
  // carried through untouched so a transport/timing edit never clobbers it.
  beacon: PortBeacon | null;
  // AX.25 compatibility profile. The editor only drives the preset dropdown;
  // YAML-set flag overrides / quirks are carried through untouched.
  compat: PortCompatConfig | null;
  // How this port dials OUT (which AX.25 version it offers first, and whether a 2.0 dial leads
  // with an XID to negotiate SREJ). The editor drives BOTH halves of the policy; one that says
  // nothing beyond the default (Auto + Auto) collapses back to null, so an untouched port stores
  // no link block at all. Null = the server's Auto + Auto, today's dial behaviour exactly.
  link: PortLinkConfig | null;
  // Per-port radio-control attachment (RSSI/health). Null = no radio attached.
  radio: RadioConfig | null;
  // Per-port rig-control (CAT) attachment. Null = no rig attached. Unlike radio, valid on
  // every transport kind — the rig never touches the packet path.
  rig: RigConfig | null;
  // Per-port NET/ROM route quality (BPQ per-port QUALITY), 0..255. Null = inherit the
  // node-wide netRom.defaultNeighbourQuality.
  netRomQuality: number | null;
  // Per-port NET/ROM minimum quality (BPQ per-port MINQUAL), 0..255. Null = inherit the
  // node-wide netRom.minQuality.
  netRomMinQuality: number | null;
  // Per-port NODES-broadcast frame-size cap (BPQ per-port NODESPACLEN), ~28..256. Null = no cap.
  nodesPaclen: number | null;
  // Whether this port sends the node's NODES broadcast (#929). Default false.
  nodesBroadcast: boolean;
  // UK packet map details (BPQ M0LTEMapInfo). Null = none set: the port is reported with what
  // the node derives. A block whose every field is blank collapses to null, so an untouched port
  // stores no block.
  m0lteMap: PortM0lteMapConfig | null;
  _new?: boolean;
  // The id the draft was opened against (the reconcile key for an edit) — set on edit,
  // unset on add. Lets a rename in the editor edit the original entry rather than 404.
  _origId?: string;
  // The PortConfig this draft was opened against, verbatim. The save body is built by SPREADING
  // it and overriding only the blocks the editor owns, so every server field the editor does not
  // model (mqttInstance today; whatever lands next) survives a Forms save (#690 C003/C004).
  // Unset on add - a brand-new port has no server state to preserve.
  _orig?: PortConfig;
}

// ---- the shared NinoTNC mode table ----------------------------------------
// One fetch of GET /api/v1/modems/nino-tnc/modes per page load, shared by every consumer (the
// port cards' descriptor lines and the editor's picker). The node's NinoTncCatalog is the ONE
// mode table; NINO_MODES is the fallback rendered before it lands or when the node can't be
// reached, so a mode number never gets shown under a name the TNC doesn't agree with.
let ninoModesPromise: Promise<NinoMode[]> | null = null;
function useNinoModes(): NinoMode[] {
  const [modes, setModes] = useState<NinoMode[]>(NINO_MODES);
  useEffect(() => {
    let live = true;
    ninoModesPromise ??= api.getNinoModes()
      .then((c) => (c.modes.length > 0 ? c.modes : NINO_MODES))
      // An unreachable node is not worth an error surface for a constant table - the fallback
      // IS the node's table. Clear the cache so a later mount retries.
      .catch(() => { ninoModesPromise = null; return NINO_MODES; });
    void ninoModesPromise.then((m) => { if (live) setModes(m); });
    return () => { live = false; };
  }, []);
  return modes;
}

// ---- transport descriptor line (e.g. "/dev/ttyACM0 · mode 5 - 3600 QPSK IL2P+CRC") ----
function transportDesc(t: TransportConfig, ninoModes: NinoMode[] = NINO_MODES): string {
  switch (t.kind) {
    case "kiss-tcp":
      return `${t.host}:${t.port}`;
    case "serial-kiss":
      return `${t.device} @ ${t.baud}`;
    case "nino-tnc": {
      const m = ninoModes.find((x) => x.mode === t.mode);
      return `${t.device} · ${m ? ninoModeLabel(m) : "mode " + t.mode}`;
    }
    case "axudp":
      return `${t.host}:${t.port}`;
    case "axudp-multipoint":
      return `local:${t.localPort} · ${t.peers.length} peer${t.peers.length === 1 ? "" : "s"}`;
    case "soundmodem":
      return `${t.device} · ${t.mode}${t.frequency ? ` @ ${t.frequency} Hz` : ""}`;
    case "nino-tnc-tcp":
      return `${t.headEndId}/${t.deviceId} · mode ${t.mode}`;
    case "tait-transparent": {
      const bind = t.headEndId && t.deviceId ? `${t.headEndId}/${t.deviceId}`
        : t.serial ? `s/n ${t.serial}`
        : t.device ?? "(unbound)";
      return `${bind}${t.baud ? ` @ ${t.baud}` : ""}`;
    }
    case "ofdm-fm":
      return `${t.device}${t.occupiedBandwidthKhz ? ` · ${bandwidthLabel(t.occupiedBandwidthKhz)}` : ""}`;
  }
}

// A link policy that says something beyond the default. The editor collapses an all-Auto policy
// back to null, but a config file may spell the defaults out, so the values decide - not presence.
function hasTunedLink(link: PortLinkConfig | null | undefined): boolean {
  return !!link && (link.dial !== "Auto" || link.preConnectXid !== "Auto");
}

// True when the port carries any explicitly-set AX.25 / KISS parameter, or a link policy beyond
// the default - i.e. it is tuned away from the engine defaults. Drives the card's setup line and
// whether the editor opens with the advanced section expanded (so an operator who set a dial
// preference can see it). An empty ({}) block counts as untuned: it says nothing.
function hasTunedParams(p: {
  ax25?: Ax25PortParams | null; kiss?: KissParams | null; link?: PortLinkConfig | null;
}): boolean {
  return Object.keys(p.ax25 ?? {}).length > 0 || Object.keys(p.kiss ?? {}).length > 0
    || hasTunedLink(p.link);
}

// ---- setup summary line, derived from the PORT'S OWN fields ----
// (It used to index a demo table by live port id, so a real port could be described - and then
// saved - as some fixture's setup: #690 C002.) Server channel profile + whether the operator has
// tuned anything on top of it.
function setupSummary(p: PortConfig): string {
  const profile = p.profile ? `profile ${p.profile}` : "no channel profile";
  return `${profile} · ${hasTunedParams(p) ? "tuned parameters" : "engine defaults"}`;
}

// Mirror of the server's radio<->transport pairing rules (PortConfigValidator): a `rig`-kind radio
// re-presents the port's CAT daemon and pairs with ANY transport; a head-end-bound radio pairs with
// the co-located nino-tnc-tcp modem; a locally-cabled radio (port/serial) needs a local modem
// transport (serial-kiss, nino-tnc, ofdm-fm). Used when the operator RE-TYPES the transport - the only moment a radio may be
// dropped, and only because the new transport cannot carry it.
export function radioPairsWith(radio: RadioConfig | null | undefined, kind: TransportKind): boolean {
  if (!radio) return true;
  if (radio.kind === "rig") return true;
  if (radio.headEndId?.trim() && radio.deviceId?.trim()) return kind === "nino-tnc-tcp";
  return RADIO_CAPABLE_KINDS.has(kind);
}

// Reconstruct the wire PortConfig from an editor draft: SPREAD the port as the server sent it, then
// override only what this editor owns. The spread is the point - a PUT replaces the entry wholesale,
// so any server field the editor doesn't model (mqttInstance, and whatever the server grows next)
// would otherwise be nulled on every Forms save (#690 C003). Nothing is dropped by kind here either:
// a radio/kiss block is only ever removed by the operator removing it (or by re-typing the transport
// to one that cannot carry the radio - handled in the editor's setKind, #690 C004).
export function portDraftToConfig(d: PortDraft): PortConfig {
  const base = (d._orig ?? {}) as Partial<PortConfig>;
  return {
    ...base,
    id: d.id,
    enabled: d.enabled,
    transport: d.transport,
    // The server channel profile, verbatim. A new port has none (null = spec defaults).
    profile: d.profile,
    // Exactly what was loaded plus what the operator edited - null stays null.
    ax25: d.ax25,
    kiss: d.kiss,
    // Preserve any existing per-port beacon override (edited on the Config → Beacons tab);
    // a brand-new port inherits the system default.
    beacon: d.beacon ?? null,
    compat: d.compat,
    // The outbound-dial policy, as the editor's two dropdowns left it (null = Auto + Auto).
    link: d.link,
    // The radio-control attachment (RSSI/health) and the rig-control (CAT) attachment, both
    // round-tripped intact - including the head-end binding the adopt flow writes, which no
    // control on this screen authors.
    radio: d.radio ?? null,
    rig: d.rig ?? null,
    netRomQuality: d.netRomQuality,
    netRomMinQuality: d.netRomMinQuality,
    nodesPaclen: d.nodesPaclen,
    nodesBroadcast: d.nodesBroadcast,
    m0lteMap: d.m0lteMap,
  };
}

// Drop a map block whose every field is blank (everything derived).
export function collapseM0lteMap(m: PortM0lteMapConfig | null): PortM0lteMapConfig | null {
  if (!m) return null;
  const blank = (v: unknown) => v === null || v === undefined || v === "";
  const fields: (keyof PortM0lteMapConfig)[] = ["linkType", "frequencyMhz", "modulation", "baud", "bitrate", "usage", "comment"];
  return fields.every((k) => blank(m[k])) ? null : m;
}

// A whole number from a number input, or null when blank (baud and bit rate are integers on the
// server, so "1.5" must never reach the wire).
export function intOrNull(v: string): number | null {
  if (v === "") return null;
  const n = Math.trunc(+v);
  return Number.isFinite(n) ? n : null;
}

const M0LTE_MAP_LINK_TYPES: { id: M0lteMapLinkType | ""; label: string }[] = [
  { id: "", label: "Auto (AXUDP = Internet, else RF)" },
  { id: "RF", label: "RF" },
  { id: "PrivateNet", label: "Private network" },
  { id: "Internet", label: "Internet" },
  { id: "Other", label: "Other" },
];

// What the node actually did, from the ReconcileResult the write returned - the save used to
// discard it, so the operator never learned whether the port restarted (#690 C038). Grouped
// exactly as the server groups it: node reset > port restart > live.
export function reconcileNotice(portId: string, r: ReconcileResult): { tone: "danger" | "warning" | "success"; text: string } {
  const summarise = (changes: { summary: string }[]) => changes.map((c) => c.summary).join("; ");
  if (r.nodeReset.length > 0) {
    return { tone: "danger", text: `Saved ${portId}. The node reset: ${summarise(r.nodeReset)}` };
  }
  if (r.portRestart.length > 0) {
    return { tone: "warning", text: `Saved ${portId}. Port restarted: ${summarise(r.portRestart)}` };
  }
  return {
    tone: "success",
    text: r.live.length > 0
      ? `Saved ${portId}. Applied live, no session dropped: ${summarise(r.live)}`
      : `Saved ${portId}. Nothing about the running node changed.`,
  };
}

// The node's dry-run answer, worded for the confirm dialog. Same grouping as reconcileNotice,
// future tense.
export function previewDisruption(r: ReconcileResult, portId: string, sessionText: string): Disruption {
  const summarise = (changes: { summary: string }[]) => changes.map((c) => c.summary).join("; ");
  if (r.nodeReset.length > 0) {
    return { tone: "danger", text: `The node will reset - every session on every port drops: ${summarise(r.nodeReset)}` };
  }
  if (r.portRestart.length > 0) {
    return { tone: "warning", text: `Port ${portId} will restart.${sessionText}` };
  }
  if (r.live.length > 0) {
    return { tone: "success", text: `Applied live to ${portId}, no sessions drop: ${summarise(r.live)}` };
  }
  return { tone: "success", text: `No change to the running node.` };
}

// Match a server validation path onto an editor field. The server reports per-port errors as
// `Ports[3].Kiss.TxDelay` (FluentValidation's RuleForEach chain), so a field claims an error when
// the path ends with its own key, case-insensitively.
function problemsFor(problem: ValidationProblem | null, key: string): string[] {
  if (!problem) return [];
  const want = key.toLowerCase();
  return problem.errors
    .filter((e) => (e.path ?? "").toLowerCase().replace(/^ports\[\d+]\./, "").replace(/^port\./, "") === want)
    .map((e) => e.message);
}

// A short, field-relative label for an error path, so the banner reads
// "Profile: 'vhf-fm-1200' is not a known channel profile" rather than repeating the array index.
function problemLabel(path: string): string {
  return (path ?? "").replace(/^ports\[\d+]\./i, "").replace(/^port\./i, "") || "config";
}

// How often the screen looks again at a port that is still on its way up or down.
const SETTLE_POLL_MS = 1500;

export function Ports() {
  const navigate = useNavigate();
  const { has } = useAuth();
  const canOperate = has("operate"); // port add/edit/lifecycle is operate-scoped
  const { data: config, loading: configLoading, error: configError, reload: reloadConfig } = useQuery(api.config, []);
  const { data: portStatus, reload: reloadPorts } = useQuery(api.ports, []);
  const { data: links } = useQuery(api.linkStats, []);
  // The node's NinoTNC mode table, for the nino-tnc cards' descriptor lines.
  const ninoModes = useNinoModes();

  const [edit, setEdit] = useState<PortDraft | null>(null);
  // Bumped on every open. It keys the PortEditor, so each open REMOUNTS it against the draft the
  // parent just built - the old "re-seed when id+_new changes" test never fired for two adds in a
  // row (both keyed "true") or two edits of the same port, leaving the previous scribbles in the
  // form (#690 C036).
  const [editSeq, setEditSeq] = useState(0);
  // A banner-style notice for a rejected/failed mutation, a deferred action, or the reconcile
  // the node reported after an apply (mirrors the config screen's `problem` surface - there is
  // no toast primitive).
  const [notice, setNotice] = useState<{ tone: "danger" | "warning" | "success"; text: string } | null>(null);

  // Refetch /config + /ports after a successful mutation so the screen reflects the
  // applied state (no local mock list — the server is the source of truth in live mode).
  const reloadAll = () => { reloadConfig(); reloadPorts(); };

  // THIS node's ports, or nothing. There used to be a `?? NODE_CONFIG.ports` /
  // `?? PORT_STATUS` fallback here, which painted the mock's five GB7RDG ports (hf-300
  // faulted and all) while /config loaded, and permanently if it failed - with Edit /
  // Remove / Tune / bring-up wired to the real API for ids this node has never had
  // (#691 C022). Loading and error are rendered as themselves instead.
  const list = config?.ports ?? [];
  const statusById: Record<string, PortStatus> = {};
  for (const st of portStatus ?? []) statusById[st.id] = st;

  // A port in a transitional state is on its way somewhere: a restart after a save can pass
  // through one failed open (the device's previous holder had not let go yet) before it comes
  // up, and the one fetch after the save used to freeze that retry's error on the card until the
  // operator refreshed the page (#777). Look again until every port has settled.
  useEffect(() => {
    if (!portStatus?.some((s) => portIsSettling(s.state))) return;
    const t = setTimeout(reloadPorts, SETTLE_POLL_MS);
    return () => clearTimeout(t);
  }, [portStatus, reloadPorts]);

  // Turn any caught error into a human banner (a 422 carries per-field problems).
  const showError = (e: unknown, fallback: string) => {
    if (e instanceof ConfigRejected) {
      setNotice({ tone: "danger", text: e.problem.errors.map((x) => `${x.path}: ${x.message}`).join("; ") || fallback });
    } else if (e instanceof PortLifecycleUnavailable) {
      setNotice({ tone: "warning", text: e.message });
    } else {
      setNotice({ tone: "danger", text: String((e as Error)?.message ?? e) || fallback });
    }
  };

  // Open the editor (add or edit) - always through here, so the seq bump that re-seeds the form
  // can never be forgotten at a call site.
  const open = (d: PortDraft) => { setEdit(d); setEditSeq((n) => n + 1); };

  // A stock new port: no channel profile, no AX.25/KISS block. Both null means "engine defaults",
  // which is exactly what an untuned port should be - and what the server validator accepts
  // (a RADIO_PROFILES id in `profile` was a guaranteed 422, #690 C002).
  const newPort = (): PortDraft => ({
    id: "",
    enabled: true,
    transport: { kind: "kiss-tcp", host: "127.0.0.1", port: 8001 },
    profile: null,
    ax25: null,
    kiss: null,
    setup: { radio: null, channel: "shared", difficulty: "moderate", custom: false },
    beacon: null,
    compat: null,
    link: null,
    radio: null,
    rig: null,
    netRomQuality: null,
    netRomMinQuality: null,
    nodesPaclen: null,
    nodesBroadcast: false,
    m0lteMap: null,
    _new: true,
  });

  // Seed the draft from the port EXACTLY as the server holds it: no default spread over a null
  // ax25:/kiss: block, no fixture lookup for the profile. `setup` is the UI-only baseline picker,
  // so it starts unpicked; `custom` only decides whether the advanced section opens.
  const openEdit = (p: PortConfig) => {
    open({
      id: p.id,
      enabled: p.enabled,
      transport: p.transport,
      profile: p.profile ?? null,
      ax25: p.ax25 ?? null,
      kiss: p.kiss ?? null,
      setup: { radio: null, channel: "shared", difficulty: "moderate", custom: hasTunedParams(p) },
      beacon: p.beacon,
      compat: p.compat ?? null,
      link: p.link ?? null,
      radio: p.radio ?? null,
      rig: p.rig ?? null,
      netRomQuality: p.netRomQuality ?? null,
      netRomMinQuality: p.netRomMinQuality ?? null,
      nodesPaclen: p.nodesPaclen ?? null,
      nodesBroadcast: p.nodesBroadcast ?? false,
      m0lteMap: p.m0lteMap ?? null,
      _origId: p.id,
      _orig: p,
    });
  };

  // Add (POST) or edit (PUT) the port through the config-write reconcile path, then reload so the
  // applied state shows. The _new flag decides add vs edit; an edit keys on the *original* id
  // (renaming the id edits the original entry). A 422 is handed BACK to the editor so it can be
  // rendered inside the drawer against the offending field (#690 C040) - the old code banner'd it
  // on the page behind the still-open modal overlay, where it could not even be dismissed.
  const saveDraft = async (d: PortDraft): Promise<ValidationProblem | null> => {
    const saved = portDraftToConfig(d);
    try {
      const result = d._new
        ? await api.addPort(saved)
        : await api.editPort(d._origId ?? saved.id, saved);
      setEdit(null);
      reloadAll();
      setNotice(reconcileNotice(saved.id, result));
      return null;
    } catch (e) {
      // Every save failure goes back INSIDE the drawer: a page banner would be dimmed behind the
      // editor's own modal overlay, which is what made the 422 unreachable (#690 C040). A
      // transport-level failure has no field path, so it renders as a bare message.
      if (e instanceof ConfigRejected) return e.problem;
      const fallback = d._new ? "Could not add the port." : "Could not save the port.";
      return { errors: [{ path: "", message: String((e as Error)?.message ?? e) || fallback }] };
    }
  };

  // Ask the node what a save WOULD do, without applying it (POST/PUT ?dryRun=true - the same
  // validate + ReconcilePreview the apply runs). The editor's confirmation summary is rendered
  // from the answer, so it can't drift from ReconcilePlanner's actual restart classes (#690 C038).
  const previewDraft = async (d: PortDraft): Promise<ReconcileResult> => {
    const candidate = portDraftToConfig(d);
    return d._new
      ? api.addPort(candidate, { dryRun: true })
      : api.editPort(d._origId ?? candidate.id, candidate, { dryRun: true });
  };

  const removePort = async (id: string) => {
    try { await api.removePort(id); reloadAll(); }
    catch (e) { showError(e, "Could not remove the port."); }
  };

  // up/down flip enabled via the lifecycle endpoint (persisted through the config seam);
  // restart drives the supervisor's serialized RestartPortAsync. A 409 (booting / disabled)
  // surfaces as a warning banner via PortLifecycleUnavailable; otherwise reload to show the
  // applied state.
  const lifecycle = async (id: string, action: "up" | "down" | "restart") => {
    try { await api.portLifecycle(id, action); reloadAll(); }
    catch (e) { showError(e, `Could not ${action} the port.`); }
  };

  return (
    <Page>
      <PageHeader
        title="Ports"
        subtitle="Each RF or network port pdn talks through"
        actions={
          <div className="flex items-center gap-2">
            {/* No pre-target: the header ping is "ping a station", and the station box
                used to be prefilled with the MOCK's callsign (#691 C021). */}
            <PingButton label="AX.25 ping" variant="outline" size="sm" />
            <Button size="sm" disabled={!canOperate} title={canOperate ? undefined : "Adding a port requires the operate scope"} onClick={() => open(newPort())}><Icon name="plus" size={14} /> Add port</Button>
          </div>
        }
      />

      {notice && (
        <div className={cn(
          "mb-4 flex items-start gap-2 rounded-md border px-3 py-2 text-sm",
          notice.tone === "danger" ? "border-danger/30 bg-danger/5 text-danger"
            : notice.tone === "warning" ? "border-warning/30 bg-warning/5 text-warning"
            : "border-success/30 bg-success/5 text-success",
        )}>
          <Icon name={notice.tone === "success" ? "check" : "alert"} size={15} className="mt-0.5 shrink-0" />
          <span className="flex-1">{notice.text}</span>
          <button onClick={() => setNotice(null)} className="shrink-0 opacity-70 hover:opacity-100"><Icon name="x" size={14} /></button>
        </div>
      )}

      {/* (The NinoTNC test-frame banner is gone. It was permanently disabled behind
          `false &&` because its only source was a mock fixture, so on a node with no
          NinoTNC it announced a test frame that never arrived. There is still no
          test-frame event on the wire; when one exists the banner comes back reading
          that, not a fixture.) */}

      {configError && (
        <EmptyState icon="alert" title="Couldn't load this node's ports" body={configError} />
      )}
      {!configError && configLoading && list.length === 0 && (
        <div className="py-10 text-center text-sm text-muted-foreground">Loading ports…</div>
      )}
      {!configError && !configLoading && list.length === 0 && (
        <EmptyState icon="ports" title="No ports configured" body="Add a port to give this node a way onto the air." />
      )}

      <div className="grid grid-cols-1 gap-3 lg:grid-cols-2">
        {list.map((p) => {
          const st = statusById[p.id];
          const h = portHealth(st, links ?? []);
          const accent = h.level === "faulted" ? "border-danger/40" : h.level === "degraded" ? "border-warning/40" : "border-border";
          const serving = portIsServing(st?.state);
          return (
            <Card key={p.id} className={cn("p-4", accent)}>
              <div className="flex items-start justify-between">
                <div className="flex items-center gap-2.5">
                  <StatusDot state={portDotState(st?.state)} live={st?.state === "up"} />
                  <div>
                    <div className="flex items-center gap-2">
                      <span className="font-mono text-sm font-semibold">{p.id}</span>
                      {!p.enabled && <Badge variant="muted">disabled</Badge>}
                      {h.level === "faulted" && <Badge variant="danger">faulted</Badge>}
                      {h.level === "degraded" && (
                        <Tooltip text={h.reason}><Badge variant="warning">needs attention</Badge></Tooltip>
                      )}
                    </div>
                    <p className="mt-0.5 font-mono text-xs text-muted-foreground">{transportDesc(p.transport, ninoModes)}</p>
                  </div>
                </div>
                <Badge variant="secondary">{KIND_LABEL[p.transport.kind]}</Badge>
              </div>

              {h.level === "degraded" && (
                <div className="mt-3 flex items-center gap-2 rounded-md bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
                  <Icon name="alert" size={13} /> {h.reason}
                </div>
              )}
              {!serving && st?.lastError && (
                <div className="mt-3 flex items-center gap-2 rounded-md bg-danger/10 px-2.5 py-1.5 text-xs text-danger">
                  <Icon name="alert" size={13} /> {st.lastError}
                </div>
              )}

              <div className="mt-3 rounded-md bg-muted/40 px-2.5 py-2 text-xs">
                <span className="text-muted-foreground">Setup </span>
                <span className="font-medium text-foreground">{setupSummary(p)}</span>
              </div>

              <div className="mt-3 grid grid-cols-3 gap-2 border-t border-border pt-3 text-xs">
                <div><p className="text-muted-foreground">Sessions</p><p className="tnum mt-0.5 font-mono font-semibold">{st?.sessionCount ?? 0}</p></div>
                <div><p className="text-muted-foreground">Frames ↓</p><p className="tnum mt-0.5 font-mono font-semibold">{(st?.framesIn ?? 0).toLocaleString()}</p></div>
                <div><p className="text-muted-foreground">Frames ↑</p><p className="tnum mt-0.5 font-mono font-semibold">{(st?.framesOut ?? 0).toLocaleString()}</p></div>
              </div>

              {/* Port-level carrier sense (radio DCD or a channel-sensing transport such
                  as the soundmodem); hidden when the port has no source. */}
              {st?.channelBusy != null && (
                <div className="mt-2 flex items-center gap-1.5 text-xs">
                  <span className={cn(
                    "h-2 w-2 rounded-full",
                    st.channelBusy ? "bg-warning animate-pulse" : "bg-success",
                  )} />
                  <span className="text-muted-foreground">
                    channel {st.channelBusy ? "busy" : "clear"}
                  </span>
                </div>
              )}

              {/* An ofdm-fm port's links: the modem's rate each way, the window and timer the
                  tuner set, and the path state (plan-962 A5). */}
              {st?.ofdmFmLinks && st.ofdmFmLinks.length > 0 && (
                <div className="mt-3 space-y-1 border-t border-border pt-3 text-xs" data-testid={`port-links-${p.id}`}>
                  {st.ofdmFmLinks.map((link) => (
                    <div key={`${link.local}>${link.remote}`} className="flex flex-wrap items-center gap-x-2 gap-y-0.5">
                      <span className="font-mono font-medium">{link.local} to {link.remote}</span>
                      <span className="text-muted-foreground">
                        {linkRateText(link.rateOutBitsPerSecond, link.rateBackBitsPerSecond)}
                      </span>
                      {link.window != null && <span className="text-muted-foreground">window {link.window}</span>}
                      {link.t1Seconds != null && <span className="text-muted-foreground">T1 {link.t1Seconds.toFixed(1)} s</span>}
                      <span className={cn("font-medium", link.pathState === "up" ? "text-success" : "text-warning")}>
                        {link.pathState}
                      </span>
                    </div>
                  ))}
                </div>
              )}

              {/* An ofdm-fm port's own figures (plan-962 A6): what the operator's ax25:,
                  kiss:, profile: and link: blocks cannot change, and the two loss counters the
                  bench watches. The count is known while the port is down; the counters only
                  while it serves. */}
              {p.transport.kind === "ofdm-fm" && (
                st?.ignoredSettingsCount != null || st?.audioLostCount != null || st?.burstsDropped != null
              ) && (
                <div className="mt-2 flex flex-wrap gap-x-3 text-xs text-muted-foreground" data-testid={`port-ofdm-health-${p.id}`}>
                  {st?.ignoredSettingsCount != null && (
                    <span>{st.ignoredSettingsCount} setting{st.ignoredSettingsCount === 1 ? "" : "s"} ignored</span>
                  )}
                  {st?.audioLostCount != null && <span>audio lost {st.audioLostCount}</span>}
                  {st?.burstsDropped != null && <span>bursts dropped {st.burstsDropped}</span>}
                </div>
              )}

              <div className="mt-3 flex flex-wrap items-center gap-2">
                <Button variant="outline" size="sm" onClick={() => openEdit(p)}>Edit</Button>
                {/* Tuning a link works a NinoTNC's pot, and the check is of a TNC and its radio. A
                    sound card port has levels instead, and a check only of a radio wired to it. */}
                {usesSoundCard(p) ? !onFlexRadio(p) && (
                  <Button variant="ghost" size="sm" title="Set the receive and transmit levels" onClick={() => navigate("/tools/levels?port=" + encodeURIComponent(p.id))}>
                    <Icon name="signal" size={14} /> Levels
                  </Button>
                ) : (
                  <Button variant="ghost" size="sm" title="Tune this link with a partner" onClick={() => navigate("/tools/tuner?port=" + p.id)}>
                    <Icon name="signal" size={14} /> Tune link
                  </Button>
                )}
                {p.transport.kind === "soundmodem" && (
                  <Button variant="ghost" size="sm" title="Live receive spectrum (set levels, centre the signal)" onClick={() => navigate("/tools/waterfall?port=" + p.id)}>
                    <Icon name="signal" size={14} /> Waterfall
                  </Button>
                )}
                {(!usesSoundCard(p) || p.radio) && <DoctorButton portId={p.id} />}
                {/* Restart drives the supervisor's serialized RestartPortAsync via
                    lifecycle(); only offered while the port is SERVING - up or degraded (a
                    409 surfaces as a warning banner). */}
                {serving
                  ? <Button variant="ghost" size="sm" title="Restart port (teardown + bring-up)" onClick={() => lifecycle(p.id, "restart")}><Icon name="restart" size={14} /> Restart</Button>
                  : <Button variant="ghost" size="sm" title="Bring up" onClick={() => lifecycle(p.id, "up")}><Icon name="power" size={14} /> Bring up</Button>}
                {serving && (
                  <Button variant="ghost" size="sm" className="text-muted-foreground" title="Take down" onClick={() => lifecycle(p.id, "down")}>
                    <Icon name="power" size={14} /> Down
                  </Button>
                )}
                <Button variant="ghost" size="sm" className="ml-auto text-muted-foreground hover:text-danger" title="Remove this port" onClick={() => removePort(p.id)}>
                  <Icon name="trash" size={14} /> Remove
                </Button>
              </div>
            </Card>
          );
        })}
      </div>

      {/* keyed on the open sequence: every open remounts the editor against the fresh draft */}
      <PortEditor
        key={editSeq}
        draft={edit}
        onClose={() => setEdit(null)}
        onSave={saveDraft}
        onPreview={previewDraft}
        statusById={statusById}
      />
    </Page>
  );
}

const onFlexRadio = (p: PortConfig) => ((p.transport as { device?: string }).device ?? "").toLowerCase().startsWith("flex:");
const usesSoundCard = (p: PortConfig) => p.transport.kind === "soundmodem" || p.transport.kind === "ofdm-fm";

// ---- AX.25 compatibility presets (mirrors Ax25CompatPresets server-side) ----
// Labels + help distilled from docs/strict-vs-pragmatic-audit.md: the presets are
// named bundles of the parser's spec-vs-pragmatic flags.
const COMPAT_PRESETS: { id: CompatPreset; label: string }[] = [
  { id: "lenient", label: "Lenient — accept every known real-world quirk (default)" },
  { id: "strict", label: "Strict — exactly AX.25 v2.2, drop everything else" },
  { id: "bpq", label: "BPQ — match a BPQ / LinBPQ neighbour" },
  { id: "xrouter", label: "XRouter — match an XRouter neighbour" },
  { id: "direwolf", label: "Dire Wolf — match a Dire Wolf neighbour" },
];
const COMPAT_HELP =
  "Which inbound AX.25 frames this port accepts. Lenient (the default) accepts the documented real-world quirks: " +
  "all-space callsign slots (BPQ ID beacons), trailing bytes on supervisory frames, and AX.25 v1.x connect frames " +
  "that lack the v2 command bits. Strict accepts exactly what AX.25 v2.2 describes and drops the rest — including " +
  "v1.x peers. The named presets match a specific neighbour implementation. Frames the node sends are always " +
  "spec-strict regardless. Applied live: parsing changes on the next received frame; existing sessions are untouched.";

// ---- transport defaults per kind (used when switching the Type select) ----
// Only the kinds the editor authors - the head-end / config-file kinds are never switched TO.
// A sound-card port starts with no device: the operator picks the card, and the node refuses a blank.
function transportDefaults(kind: AuthorableTransportKind): TransportConfig {
  switch (kind) {
    case "kiss-tcp": return { kind, host: "127.0.0.1", port: 8001 };
    case "serial-kiss": return { kind, device: "/dev/ttyUSB0", baud: 38400 };
    case "nino-tnc": return { kind, device: "/dev/ttyACM0", baud: 57600, mode: 4 }; // wire baud fixed at 57600
    case "axudp": return { kind, host: "44.0.0.1", port: 10093, localPort: 10093 };
    case "axudp-multipoint": return { kind, localPort: 10093, peers: [] };
    case "soundmodem": return { kind, device: "", captureRate: 48000, mode: "afsk1200" };
    case "ofdm-fm": return { kind, device: "", occupiedBandwidthKhz: NARROW_KHZ };
  }
}

export interface Disruption { tone: "success" | "warning" | "danger"; text: string }

// ---- transport + parameter editor: profile-first, with a custom escape hatch ----
// The parent keys this component on its open sequence, so every open remounts it and the local
// model is seeded from the fresh draft (#690 C036).
function PortEditor({ draft, onClose, onSave, onPreview, statusById }: {
  draft: PortDraft | null;
  onClose: () => void;
  onSave: (d: PortDraft) => Promise<ValidationProblem | null>;
  onPreview: (d: PortDraft) => Promise<ReconcileResult>;
  statusById: Record<string, PortStatus>;
}) {
  const [model, setModel] = useState<PortDraft | null>(draft);
  const [confirm, setConfirm] = useState(false);
  // The node's answer to "what would this save do?" (a dry-run write), and the save's own 422.
  const [preview, setPreview] = useState<ReconcileResult | null>(null);
  const [previewing, setPreviewing] = useState(false);
  const [problem, setProblem] = useState<ValidationProblem | null>(null);
  // Which of the folded sections of an existing port are open. All start folded.
  const [openSections, setOpenSections] = useState<ReadonlySet<SectionId>>(new Set());
  const [saving, setSaving] = useState(false);
  // The node's NinoTNC mode table, for the "Modem mode" picker. A hook, so it runs before the
  // no-draft early return below.
  const ninoModes = useNinoModes();

  if (!draft || !model) return null;

  const t = model.transport;
  const setup = model.setup;
  const usesKiss = KIND_USES_KISS[t.kind];
  const kindLocked = READ_ONLY_KINDS.has(t.kind);

  // Edit the draft, clearing any stale validation complaint - the operator is answering it.
  const edit = (f: (d: PortDraft) => PortDraft) => {
    setProblem(null);
    setModel((d) => (d ? f(d) : d));
  };

  const toggleSection = (id: SectionId, open: boolean) =>
    setOpenSections((cur) => {
      if (cur.has(id) === open) return cur;
      const next = new Set(cur);
      if (open) next.add(id); else next.delete(id);
      return next;
    });
  // Show the node's rejection, unfolding whichever section holds the field it names.
  const showProblem = (p: ValidationProblem | null) => {
    setProblem(p);
    for (const { path } of p?.errors ?? []) {
      const at = problemSection(path);
      if (at) toggleSection(at.section, true);
      if (at?.parameters) setSetup({ custom: true });
    }
  };

  const setT = (patch: Partial<TransportConfig>) =>
    edit((d) => ({ ...d, transport: { ...d.transport, ...patch } as TransportConfig }));
  // Re-typing the transport is the ONE place a radio block may be dropped, and only when the new
  // kind cannot carry it (server: PortConfigValidator's pairing rules) - a save never drops one
  // behind the operator's back (#690 C004). The KISS block always rides through: an inert block on
  // a UDP tunnel is harmless, and silently deleting the operator's keying is not.
  const setKind = (kind: AuthorableTransportKind) =>
    edit((d) => ({
      ...d,
      transport: transportDefaults(kind),
      radio: radioPairsWith(d.radio, kind) ? d.radio : null,
      // ofdm-fm has no preset picker, and ignores what one wrote. On a new port those values can
      // only have come from a preset picked for the previous type, and nothing here shows them.
      ...(d._new && kind === "ofdm-fm" ? { ax25: null, kiss: null, setup: { ...d.setup, radio: null } } : {}),
    }));
  // Multipoint-AXUDP peer table edits. Each operation rebuilds the peers list on the
  // (already narrowed) axudp-multipoint transport; a no-op on any other kind.
  const setPeer = (i: number, patch: Partial<AxudpPeer>) =>
    edit((d) => {
      if (d.transport.kind !== "axudp-multipoint") return d;
      const peers = d.transport.peers.map((p, j) => (j === i ? { ...p, ...patch } : p));
      return { ...d, transport: { ...d.transport, peers } };
    });
  const addPeer = () =>
    edit((d) => {
      if (d.transport.kind !== "axudp-multipoint") return d;
      const peers = [...d.transport.peers, { call: "", host: "", port: 10093, broadcast: false }];
      return { ...d, transport: { ...d.transport, peers } };
    });
  const removePeer = (i: number) =>
    edit((d) => {
      if (d.transport.kind !== "axudp-multipoint") return d;
      const peers = d.transport.peers.filter((_, j) => j !== i);
      return { ...d, transport: { ...d.transport, peers } };
    });
  const setSetup = (patch: Partial<PortSetup>) =>
    setModel((d) => (d ? { ...d, setup: { ...d.setup, ...patch } } : d));
  // Editing ONE field of a null block sends a block with just that field - the server fills the
  // rest from the engine defaults. The editor never materialises a whole block the operator did
  // not ask for (#690 C005).
  const setAx = (k: keyof Ax25PortParams, v: number) =>
    edit((d) => ({ ...d, ax25: { ...(d.ax25 ?? {}), [k]: v } }));
  const setKiss = (k: keyof KissParams, v: number) =>
    edit((d) => ({ ...d, kiss: { ...(d.kiss ?? {}), [k]: v } }));
  // The dropdown drives only the preset; YAML-set per-flag overrides / quirks are
  // preserved. A compat that says nothing beyond the default collapses back to
  // null so the stored config stays minimal (absent = lenient + default quirks).
  const setCompatPreset = (preset: CompatPreset) =>
    edit((d) => {
      const next: PortCompatConfig = { ...(d.compat ?? {}), preset: preset === "lenient" ? null : preset };
      const isDefault = !next.preset && next.allowEmptyCallsignBase == null &&
        next.allowInfoOnSupervisoryFrames == null && next.allowCommandFrameAsResponse == null && !next.quirks;
      return { ...d, compat: isDefault ? null : next };
    });
  // The two Link setup dropdowns. Each writes ONE half of the policy, defaulting the half it does
  // not own to Auto, and a policy that says nothing beyond the default collapses back to null so
  // the stored config stays minimal (absent = Auto + Auto, today's dial behaviour exactly).
  const setLink = (patch: Partial<PortLinkConfig>) =>
    edit((d) => {
      const next: PortLinkConfig = {
        dial: d.link?.dial ?? "Auto",
        preConnectXid: d.link?.preConnectXid ?? "Auto",
        ...patch,
      };
      return { ...d, link: hasTunedLink(next) ? next : null };
    });
  const setLinkDial = (dial: LinkDialPreference) => setLink({ dial });
  const setLinkPreConnectXid = (preConnectXid: LinkPreConnectXid) => setLink({ preConnectXid });
  const setMap = (patch: Partial<PortM0lteMapConfig>) =>
    edit((d) => ({ ...d, m0lteMap: collapseM0lteMap({ ...(d.m0lteMap ?? {}), ...patch }) }));
  const setRadio = (radio: RadioConfig | null) => edit((d) => ({ ...d, radio }));
  const setRig = (rig: RigConfig | null) => edit((d) => ({ ...d, rig }));

  // The radio-PRESET baseline (a UI catalogue, not a server profile): the reference the "modified"
  // badges compare against. With no preset picked, the reference is what the engine itself does
  // with an unset block.
  const presetBaseline: Record<string, number> | null =
    RADIO_PROFILES.find((r) => r.id === setup.radio)?.baseline ?? null;
  const baselineFor = (k: string): number | undefined => presetBaseline?.[k];

  // Picking a preset WRITES its baseline into ax25:/kiss: - an explicit operator action, and the
  // only path in this editor that materialises a whole block. It does not touch `profile`: the
  // server channel profile is its own (config-file) knob.
  const applyPreset = (presetId: string) => {
    const r = RADIO_PROFILES.find((x) => x.id === presetId);
    edit((d) => {
      const next: PortDraft = { ...d, setup: { ...d.setup, radio: presetId, custom: false } };
      if (r) {
        next.ax25 = { ...(d.ax25 ?? {}), t1Ms: r.baseline.t1Ms, t2Ms: r.baseline.t2Ms, t3Ms: r.baseline.t3Ms, n2: r.baseline.n2, windowSize: r.baseline.windowSize };
        next.kiss = { ...(d.kiss ?? {}), txDelay: r.baseline.txDelay, slotTime: r.baseline.slotTime, txTail: r.baseline.txTail, persistence: r.baseline.persistence };
        if (next.transport.kind === "nino-tnc") next.transport = { ...next.transport, mode: r.ninoMode };
      }
      return next;
    });
  };
  const resetToPreset = () => { if (setup.radio) applyPreset(setup.radio); };

  // ---- what this save would do ----
  // The LOCAL estimate mirrors ReconcilePlanner's restart classes exactly (transport / profile /
  // radio / rig / kiss.ackMode restart the one port; ax25 / kiss / compat / link / NET/ROM go live;
  // a rename is a teardown + bring-up of THAT port, never a node reset - that is callsign-only).
  // In live mode a dry-run write replaces it with the node's own verdict (#690 C038).
  const orig = draft;
  const before = orig._orig ?? null;
  const saved = portDraftToConfig(model);
  const live = statusById[orig._origId ?? orig.id];
  const liveHealth = portHealth(live, []);
  // Serving, but the radio never opened: the state every radio feature below refuses in.
  const radioMissing = live?.state === "degraded" && (live.degraded ?? []).includes("radio");
  const sessions = live?.sessionCount ?? 0;
  const sessionText = sessions > 0
    ? ` ${sessions} session${sessions > 1 ? "s" : ""} on this port will drop.`
    : "";
  const same = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
  let disrupt: Disruption;
  if (orig._new || !before) {
    disrupt = model.enabled
      ? { tone: "success", text: `Port ${model.id || "(new)"} will be created and brought up.` }
      : { tone: "success", text: `Port ${model.id || "(new)"} will be created, disabled - it stays down until you bring it up.` };
  } else if (model.id !== before.id) {
    disrupt = { tone: "warning", text: `Port ${before.id} will be torn down and brought back up as ${model.id || "(blank)"}.${sessionText} Other ports are untouched.` };
  } else if (model.enabled !== before.enabled) {
    disrupt = model.enabled
      ? { tone: "warning", text: `Port ${before.id} will be brought up.` }
      : { tone: "warning", text: `Port ${before.id} will be taken down.${sessionText}` };
  } else if (
    !same(saved.transport, before.transport) ||
    !same(saved.profile, before.profile) ||
    !same(saved.radio, before.radio) ||
    !same(saved.rig, before.rig) ||
    (saved.kiss?.ackMode ?? false) !== (before.kiss?.ackMode ?? false)
  ) {
    disrupt = { tone: "warning", text: `Port ${before.id} will restart.${sessionText}` };
  } else if (
    !same(saved.ax25, before.ax25) || !same(saved.kiss, before.kiss) || !same(saved.compat, before.compat) ||
    !same(saved.link, before.link) ||
    !same(saved.netRomQuality, before.netRomQuality) || !same(saved.netRomMinQuality, before.netRomMinQuality) ||
    !same(saved.nodesPaclen, before.nodesPaclen) || (saved.nodesBroadcast ?? false) !== (before.nodesBroadcast ?? false) ||
    !same(saved.m0lteMap ?? null, before.m0lteMap ?? null)
  ) {
    disrupt = { tone: "success", text: `Parameter changes apply live to ${before.id}. No sessions drop.` };
  } else {
    // Nothing the editor can change differs. (Fields it carries through but never edits -
    // mqttInstance, the per-port beacon - cannot have moved, so this really is a no-op.)
    disrupt = { tone: "success", text: `No changes to apply to ${before.id}.` };
  }
  // The node's own verdict wins when the dry run answered.
  if (preview) {
    disrupt = previewDisruption(preview, model.id || orig.id, sessionText);
  }

  // Open the confirmation and (in live mode) ask the node what the save would do. A dry-run 422 is
  // the same validation the apply would hit, so it goes straight to the inline error surface
  // instead of the operator pressing Apply to discover it.
  const askToApply = async () => {
    setPreview(null);
    setConfirm(true);
    if (apiMode !== "live") return;   // mock mode: no node to ask, keep the local estimate
    setPreviewing(true);
    try {
      setPreview(await onPreview(model));
    } catch (e) {
      if (e instanceof ConfigRejected) { setConfirm(false); showProblem(e.problem); }
      // any other failure (offline, 404): fall back to the local estimate silently
    } finally {
      setPreviewing(false);
    }
  };

  const apply = async () => {
    setSaving(true);
    try {
      showProblem(await onSave(model));
    } finally {
      setSaving(false);
      setConfirm(false);
    }
  };

  return (
    <Sheet
      open={!!draft}
      onClose={onClose}
      title={orig._new ? "Add port" : `Edit port — ${orig.id}`}
      subtitle={orig._new ? "Just the essentials" : undefined}
      footer={
        <>
          <Button variant="outline" size="sm" onClick={onClose}>Cancel</Button>
          <Button size="sm" disabled={saving} onClick={askToApply}><Icon name="check" size={14} /> Save changes</Button>
        </>
      }
    >
      <div className="space-y-5">
        {/* What the LIVE port is doing, as opposed to what the draft says it should. A port serving
            without its radio looks healthy from in here - it carries traffic - so the reason it is
            degraded only ever reached the journal, and the first the operator knew was a Test TX or
            a hail refusing with "this port has no Tait CCDI radio attached". */}
        {live?.state === "degraded" && liveHealth.reason && (
          <div data-testid="port-editor-degraded" className="flex items-start gap-2 rounded-md bg-warning/10 px-3 py-2 text-xs text-warning">
            <Icon name="alert" size={14} className="mt-px shrink-0" />
            <span>{liveHealth.reason}</span>
          </div>
        )}

        {/* The node's rejection, INSIDE the drawer (it used to render as a page banner behind the
            modal overlay, dimmed and un-dismissable - #690 C040). Each error is also shown against
            its own field below where the path matches. */}
        {problem && (
          <div data-testid="port-save-error" className="flex items-start gap-2 rounded-md border border-danger/30 bg-danger/5 px-3 py-2 text-sm text-danger">
            <Icon name="alert" size={15} className="mt-0.5 shrink-0" />
            <div className="flex-1 space-y-1">
              <p className="font-medium">The node rejected this port.</p>
              <ul className="space-y-0.5 text-xs">
                {problem.errors.map((e, i) => (
                  <li key={i}>
                    {e.path ? <><span className="font-mono">{problemLabel(e.path)}</span>: </> : null}{e.message}
                  </li>
                ))}
              </ul>
            </div>
            <button onClick={() => setProblem(null)} title="Dismiss" className="shrink-0 opacity-70 hover:opacity-100"><Icon name="x" size={14} /></button>
          </div>
        )}

        <div className="grid grid-cols-2 gap-3">
          <Field label="Port id" info="A short name you choose for this port (e.g. vhf-1). Used in logs, sessions, and the monitor.">
            <Input
              value={model.id}
              onChange={(e) => edit((d) => ({ ...d, id: e.target.value }))}
              className={cn("font-mono", problemsFor(problem, "id").length > 0 && "border-danger/60")}
              placeholder="vhf-1"
            />
            <FieldProblems messages={problemsFor(problem, "id")} />
          </Field>
          <Field label="Enabled" info="Whether pdn brings this port up. Disabling it takes the port down.">
            <div className="flex h-9 items-center"><Switch checked={model.enabled} onChange={(v) => edit((d) => ({ ...d, enabled: v }))} /></div>
          </Field>
        </div>

        {/* transport */}
        <div className="rounded-lg border border-border p-3">
          <Label className="text-foreground">Connection</Label>
          <div className="mt-3">
            <Field label="Type" info="How pdn reaches the modem: a KISS TNC over TCP or serial, a NinoTNC, or an AXUDP network link.">
              {kindLocked ? (
                // A head-end / config-file transport: shown, not editable. Re-typing it here would
                // strand the head-end binding (and the radio pinned to it), and the editor has no
                // device-inventory picker to re-bind with. It round-trips untouched on save.
                <div data-testid="transport-locked" className="flex h-9 items-center gap-2 rounded-md border border-input bg-muted/40 px-3 text-sm">
                  <span className="font-mono">{KIND_LABEL[t.kind]}</span>
                  <span className="truncate font-mono text-xs text-muted-foreground">{transportDesc(t, ninoModes)}</span>
                </div>
              ) : (
                <Select value={t.kind} onChange={(e) => setKind(e.target.value as AuthorableTransportKind)}>
                  <option value="kiss-tcp">{KIND_LABEL["kiss-tcp"]} — KISS TNC over TCP</option>
                  <option value="serial-kiss">{KIND_LABEL["serial-kiss"]} — KISS TNC over serial</option>
                  <option value="nino-tnc">{KIND_LABEL["nino-tnc"]} — NinoTNC</option>
                  <option value="axudp">{KIND_LABEL["axudp"]} — AXUDP network link</option>
                  <option value="axudp-multipoint">{KIND_LABEL["axudp-multipoint"]} — AXUDP multipoint (BPQAXIP)</option>
                  <option value="soundmodem">{KIND_LABEL["soundmodem"]} — in-process soundcard modem</option>
                  <option value="ofdm-fm">{KIND_LABEL["ofdm-fm"]} - in-process adaptive OFDM-FM station</option>
                </Select>
              )}
            </Field>
            {kindLocked && (
              <p className="mt-2 text-[11px] text-muted-foreground">
                {t.kind === "nino-tnc-tcp"
                  ? "This modem lives on a head-end - adopt or release it from the Head-ends screen. Its binding, radio and MQTT label are kept exactly as they are when you save."
                  : "This transport is set in the node's config file. Its binding and timing are kept exactly as they are when you save."}
              </p>
            )}
          </div>
          <div className="mt-3 grid grid-cols-2 gap-3">
            {t.kind === "kiss-tcp" && (
              <>
                <Field label="Host"><Input value={t.host} onChange={(e) => setT({ host: e.target.value })} className="font-mono" /></Field>
                <Field label="TCP port"><Input type="number" value={t.port} onChange={(e) => setT({ port: +e.target.value })} className="font-mono" /></Field>
              </>
            )}
            {t.kind === "serial-kiss" && (
              <>
                <Field label="Serial device"><Input value={t.device} onChange={(e) => setT({ device: e.target.value })} className="font-mono" /></Field>
                <Field label="Baud"><Input type="number" value={t.baud} onChange={(e) => setT({ baud: +e.target.value })} className="font-mono" /></Field>
              </>
            )}
            {t.kind === "nino-tnc" && (
              <>
                <Field label="Serial device"><Input value={t.device} onChange={(e) => setT({ device: e.target.value })} className="font-mono" /></Field>
                <Field label="USB wire speed" info="A NinoTNC always runs at 57600 baud on the USB-serial wire. The radio-side speed is set by the modem mode below, not here.">
                  <div className="flex h-9 items-center rounded-md border border-input bg-muted/40 px-3 font-mono text-sm text-muted-foreground">
                    57600 <span className="ml-1.5 text-[11px]">fixed</span>
                  </div>
                </Field>
                <Field
                  label="Modem mode"
                  info="The radio-side modulation and speed. Served by the node from the NinoTNC firmware's table. In software-control mode pdn can set this remotely."
                  className="col-span-2"
                >
                  <Select value={t.mode} onChange={(e) => setT({ mode: +e.target.value })}>
                    {ninoModes.map((m) => <option key={m.mode} value={m.mode}>{ninoModeLabel(m)}</option>)}
                  </Select>
                </Field>
              </>
            )}
            {t.kind === "axudp" && (
              <>
                <Field label="Peer host"><Input value={t.host} onChange={(e) => setT({ host: e.target.value })} className="font-mono" /></Field>
                <Field label="Peer port"><Input type="number" value={t.port} onChange={(e) => setT({ port: +e.target.value })} className="font-mono" /></Field>
                <Field label="Local port"><Input type="number" value={t.localPort} onChange={(e) => setT({ localPort: +e.target.value })} className="font-mono" /></Field>
              </>
            )}
            {t.kind === "axudp-multipoint" && (
              <div className="col-span-2 space-y-3">
                <Field
                  label="Local port"
                  info="The one shared UDP port this link binds for send and receive across every peer (1–65535). Conventionally a fixed well-known port so partners can map back to you."
                  className="max-w-[12rem]"
                >
                  <Input type="number" min={1} max={65535} value={t.localPort} onChange={(e) => setT({ localPort: +e.target.value })} className="font-mono" />
                </Field>
                <PeerTable peers={t.peers} onChange={setPeer} onAdd={addPeer} onRemove={removePeer} />
              </div>
            )}
            {t.kind === "soundmodem" && (() => {
              // The bank + PSK-detector knobs apply only to the bpsk*/qpsk* modes; the flex
              // slice-tuning sub-fields only to a `flex:` device (server: SoundModemValidator).
              const isPskFamily = t.mode.startsWith("bpsk") || t.mode.startsWith("qpsk");
              const isFlex = t.device.startsWith("flex:");
              const flex = t.flex ?? {};
              return (
                <>
                  <AudioAndPttFields transport={t} portId={orig._origId} suggestPtt={before?.transport.kind !== t.kind} onChange={setT} />
                  <Field label="Mode" info="The soundmodem modem mode — the NinoTNC-compatible AFSK/BPSK/QPSK/FSK modes, the C4FSK modes, the FreeDV HF OFDM modes, and the MIL-STD-188-110D App-D modes." className="col-span-2">
                    <Select value={t.mode} onChange={(e) => setT({ mode: e.target.value })}>
                      {/* Without this a stored mode with no option would read as the first one. */}
                      {!SOUNDMODEM_MODES.includes(t.mode) && (
                        <option value={t.mode}>
                          {t.mode}: {REMOVED_SOUNDMODEM_MODES.includes(t.mode) ? "removed; use an ofdm-fm port" : "not a supported mode"}
                        </option>
                      )}
                      {SOUNDMODEM_MODES.map((m) => <option key={m} value={m}>{m}</option>)}
                    </Select>
                  </Field>
                  {/* These have working defaults, so a new port does not ask. */}
                  {!orig._new && (
                    <>
                      <Field label="Capture rate" info="Card-native sample rate (48000 recommended; the modem decimates to the mode's DSP rate). Must be a positive multiple of the mode's DSP rate. Ignored for a flex: device (it clocks off DAX).">
                        <Input type="number" value={t.captureRate} onChange={(e) => setT({ captureRate: +e.target.value })} className="font-mono" />
                      </Field>
                      <Field label="Frequency (Hz)" info="Centre/carrier frequency; 0 = the mode's convention. The AFSK/BPSK/QPSK families take one natively and the FreeDV/MS110D modes take one by shifting the audio (300-3300 Hz); it is rejected only for the baseband FSK/C4FSK modes.">
                        <Input type="number" value={t.frequency ?? ""} placeholder="0" onChange={(e) => setT({ frequency: e.target.value === "" ? undefined : +e.target.value })} className="font-mono" />
                      </Field>
                      {isPskFamily && (
                        <>
                          <Field label="Offset pairs" info="PSK frequency-diversity bank width: 2·pairs+1 stepped decoder branches (0 = a plain single modem). Blank = the mode default (4, except qpsk3600's 0). Ignored by non-bank modes.">
                            <Input type="number" min={0} value={t.offsetPairs ?? ""} placeholder="default" onChange={(e) => setT({ offsetPairs: e.target.value === "" ? undefined : +e.target.value })} className="font-mono" />
                          </Field>
                          <Field label="Offset step (Hz)" info="Hz step between diversity-bank branches. Blank = the baud-derived default (baud/40).">
                            <Input type="number" value={t.offsetStepHz ?? ""} placeholder="default" onChange={(e) => setT({ offsetStepHz: e.target.value === "" ? undefined : +e.target.value })} className="font-mono" />
                          </Field>
                          <Field label="PSK detector" info="Detector for the bpsk*/qpsk* modes. Blank = the catalogue default, differential for every PSK mode.">
                            <Select
                              value={t.pskDetector ?? ""}
                              onChange={(e) => setT({ pskDetector: e.target.value === "" ? undefined : (e.target.value as "coherent" | "differential") })}
                            >
                              <option value="">default</option>
                              <option value="coherent">coherent</option>
                              <option value="differential">differential</option>
                            </Select>
                          </Field>
                        </>
                      )}
                    </>
                  )}
                  {isFlex && (
                    <div className="col-span-2 rounded-md border border-border/60 p-3">
                      <p className="mb-2 text-[11px] font-semibold uppercase tracking-wide text-muted-foreground">FlexRadio slice</p>
                      <div className="grid grid-cols-2 gap-3">
                        <Field label="Frequency (MHz)" info="Slice frequency in six-decimal Flex form. Default 14.100000.">
                          <Input value={flex.frequency ?? ""} placeholder="14.100000" onChange={(e) => setT({ flex: { ...flex, frequency: e.target.value } })} className="font-mono" />
                        </Field>
                        <Field label="Antenna" info="RX/TX antenna. Default ANT1.">
                          <Input value={flex.antenna ?? ""} placeholder="ANT1" onChange={(e) => setT({ flex: { ...flex, antenna: e.target.value } })} className="font-mono" />
                        </Field>
                        <Field label="Slice mode" info="Slice demod mode. Default DIGU (a data mode).">
                          <Input value={flex.mode ?? ""} placeholder="DIGU" onChange={(e) => setT({ flex: { ...flex, mode: e.target.value } })} className="font-mono" />
                        </Field>
                        <Field label="DAX channel" info="The DAX channel the headless client claims. Default 1; pick one SmartSDR is not using when sharing a box.">
                          <Input value={flex.daxChannel ?? ""} placeholder="1" onChange={(e) => setT({ flex: { ...flex, daxChannel: e.target.value } })} className="font-mono" />
                        </Field>
                      </div>
                    </div>
                  )}
                </>
              );
            })()}
            {t.kind === "ofdm-fm" && (
              <>
                <AudioAndPttFields transport={t} portId={orig._origId} suggestPtt={before?.transport.kind !== t.kind} onChange={setT} />
                <BandwidthField
                  value={t.occupiedBandwidthKhz}
                  stored={before?.transport.kind === "ofdm-fm" ? before.transport.occupiedBandwidthKhz : NARROW_KHZ}
                  onChange={(khz) => setT({ occupiedBandwidthKhz: khz })}
                />
                <p className="col-span-2 text-[11px] text-muted-foreground">
                  The station chooses the format, rate, burst length and window for each link.
                  {!orig._new && " AX.25, KISS, profile and link settings on this port are ignored."}
                </p>
              </>
            )}
          </div>
        </div>

        {/* preset-first setup: the preset FILLS IN the parameters below; it is not the server's
            channel profile (that is `profile:`, a config-file knob, shown read-only beside it). An
            ofdm-fm station works all of this out for itself and ignores the values. */}
        {t.kind !== "ofdm-fm" && (
          <div className="rounded-lg border border-border p-3">
            <div className="mb-3 flex items-center justify-between">
              <Label className="text-foreground">Starting point</Label>
              {setup.custom && <Badge variant="warning">customised</Badge>}
            </div>
            <div className="space-y-3">
              <Field
                label="Radio preset"
                info="A starting point for this kind of radio and speed: picking one fills in the timing and modem parameters, which you can fine-tune under Advanced once the port exists. It is a shortcut in this panel, not a setting stored on the port."
                badge={model.profile
                  ? <Tooltip text="The node's channel profile for this port (config-file setting). It fills in whatever you leave unset; the editor keeps it exactly as it is."><Badge variant="secondary">profile {model.profile}</Badge></Tooltip>
                  : null}
              >
                <Select value={setup.radio ?? ""} onChange={(e) => {
                if (e.target.value) applyPreset(e.target.value);
                // A new port has only what a preset wrote, so picking none takes it back out.
                else if (orig._new) edit((d) => ({ ...d, ax25: null, kiss: null, setup: { ...d.setup, radio: null } }));
              }}>
                  <option value="">Leave the parameters as they are</option>
                  {RADIO_PROFILES.map((r) => <option key={r.id} value={r.id}>{r.name}</option>)}
                </Select>
              </Field>
              {!orig._new && (
                <div className="grid grid-cols-2 gap-3">
                  <Field label="Channel use" info={CHANNEL_MODES.map((c) => `${c.name}: ${c.help}`).join("  ")}>
                    <SegMode options={CHANNEL_MODES} value={setup.channel} onChange={(v) => setSetup({ channel: v })} />
                  </Field>
                  <Field label="Link difficulty" info={LINK_DIFFICULTY.map((d) => `${d.name}: ${d.help}`).join("  ")}>
                    <SegMode options={LINK_DIFFICULTY} value={setup.difficulty} onChange={(v) => setSetup({ difficulty: v })} />
                  </Field>
                </div>
              )}
            </div>
          </div>
        )}

        {orig._new ? (
          <p className="text-xs text-muted-foreground">
            Radio control, rig control, NET/ROM, the UK packet map and the advanced parameters are under the port's Edit button once it is added.
          </p>
        ) : (
          <>
            <Section title="NET/ROM" id="netrom" open={openSections} onToggle={toggleSection}
              summary={model.netRomQuality != null || model.netRomMinQuality != null || model.nodesPaclen != null || model.nodesBroadcast ? "set" : ""}>
              <div className="grid grid-cols-2 gap-3 sm:grid-cols-3">
                <Field label={PARAM_HELP.netRomQuality.label} info={PARAM_HELP.netRomQuality.help}>
                  <Input
                    type="number"
                    min={0}
                    max={255}
                    value={model.netRomQuality ?? ""}
                    placeholder="inherit"
                    onChange={(e) => edit((d) => ({ ...d, netRomQuality: e.target.value === "" ? null : +e.target.value }))}
                    className="font-mono"
                  />
                </Field>
                <Field label={PARAM_HELP.netRomMinQuality.label} info={PARAM_HELP.netRomMinQuality.help}>
                  <Input
                    type="number"
                    min={0}
                    max={255}
                    value={model.netRomMinQuality ?? ""}
                    placeholder="inherit"
                    onChange={(e) => edit((d) => ({ ...d, netRomMinQuality: e.target.value === "" ? null : +e.target.value }))}
                    className="font-mono"
                  />
                </Field>
                <Field label={PARAM_HELP.nodesPaclen.label} info={PARAM_HELP.nodesPaclen.help}>
                  <Input
                    type="number"
                    min={28}
                    max={256}
                    value={model.nodesPaclen ?? ""}
                    placeholder="no cap"
                    onChange={(e) => edit((d) => ({ ...d, nodesPaclen: e.target.value === "" ? null : +e.target.value }))}
                    className="font-mono"
                  />
                </Field>
                <Field label={PARAM_HELP.nodesBroadcast.label} info={PARAM_HELP.nodesBroadcast.help}>
                  <label className="flex h-9 items-center gap-2 text-xs">
                    <input
                      type="checkbox"
                      checked={model.nodesBroadcast}
                      onChange={(e) => edit((d) => ({ ...d, nodesBroadcast: e.target.checked }))}
                      aria-label="Send NODES broadcasts on this port"
                    />
                    Send on this port
                  </label>
                </Field>
              </div>
            </Section>

            <Section title="UK packet map" id="map" open={openSections} onToggle={toggleSection} summary={model.m0lteMap ? "set" : ""}>
              <p className="mb-3 text-xs text-muted-foreground">What this port shows on the map when map reporting is on (Config, UK Packet Map). Leave a field blank to leave it off the map.</p>
                <div className="grid grid-cols-2 gap-3 sm:grid-cols-3">
                  <Field label="Link type" info="RF, a private network, or the internet. Auto treats an AXUDP port as Internet and anything else as RF.">
                    <Select value={model.m0lteMap?.linkType ?? ""} onChange={(e) => setMap({ linkType: e.target.value === "" ? null : (e.target.value as M0lteMapLinkType) })}>
                      {M0LTE_MAP_LINK_TYPES.map((o) => <option key={o.id} value={o.id}>{o.label}</option>)}
                    </Select>
                  </Field>
                  <Field label="Frequency (MHz)" info="The channel frequency in MHz, e.g. 144.9375.">
                    <Input type="number" step="any" min={0} value={model.m0lteMap?.frequencyMhz ?? ""} placeholder="none"
                      onChange={(e) => setMap({ frequencyMhz: e.target.value === "" ? null : +e.target.value })} className="font-mono" />
                  </Field>
                  <Field label="Modulation" info="Free text, e.g. QPSK, GFSK, AFSK1200.">
                    <Input value={model.m0lteMap?.modulation ?? ""} maxLength={32} placeholder="none"
                      onChange={(e) => setMap({ modulation: e.target.value === "" ? null : e.target.value })} className="font-mono" />
                  </Field>
                  <Field label="Baud" info="The symbol rate, e.g. 1800 for 3600 bit/s QPSK.">
                    <Input type="number" min={0} step={1} value={model.m0lteMap?.baud ?? ""} placeholder="none"
                      onChange={(e) => setMap({ baud: intOrNull(e.target.value) })} className="font-mono" />
                  </Field>
                  <Field label="Bit rate" info="The data rate in bits per second.">
                    <Input type="number" min={0} step={1} value={model.m0lteMap?.bitrate ?? ""} placeholder="none"
                      onChange={(e) => setMap({ bitrate: intOrNull(e.target.value) })} className="font-mono" />
                  </Field>
                  <Field label="Usage" info="What the port is for, e.g. Access, Backbone, Mixed.">
                    <Input value={model.m0lteMap?.usage ?? ""} maxLength={32} placeholder="none"
                      onChange={(e) => setMap({ usage: e.target.value === "" ? null : e.target.value })} className="font-mono" />
                  </Field>
                  <div className="col-span-2 sm:col-span-3">
                    <Field label="Description on the map" info="Shown with the port on the map. Blank = the port id.">
                      <Input value={model.m0lteMap?.comment ?? ""} maxLength={80} placeholder={model.id || "the port id"}
                        onChange={(e) => setMap({ comment: e.target.value === "" ? null : e.target.value })} />
                    </Field>
                  </div>
                </div>
            </Section>

            {/* Program a Tait's codeplug (#779). Gated on the SAVED port, not the draft: a run acts on the
                live node. Offered with no radio attached too, because programming is what turns on the
                CCDI that Radio control needs. */}
            {before && canProgramTait(before) && (
              <Section title="Program a Tait radio" id="tait" open={openSections} onToggle={toggleSection} summary="">
                <RadioProgrammingSection
                  port={before}
                  active={openSections.has("tait")}
                  draftRadio={model.radio}
                  onAttach={RADIO_CAPABLE_KINDS.has(t.kind) ? setRadio : undefined}
                  onRunning={() => toggleSection("tait", true)}
                />
              </Section>
            )}

            <Section title="Advanced" id="advanced" open={openSections} onToggle={toggleSection} summary={[
              model.compat && "compatibility", model.radio && "radio", model.rig && "rig", hasTunedParams(model) && "tuned",
            ].filter(Boolean).join(", ")}>
              <div className="space-y-5">
                {/* AX.25 compatibility profile (#366) */}
                <div className="rounded-lg border border-border p-3">
                  <div className="mb-3 flex items-center justify-between">
                    <Label className="text-foreground">AX.25 compatibility</Label>
                    {(model.compat?.quirks || model.compat?.allowEmptyCallsignBase != null ||
                      model.compat?.allowInfoOnSupervisoryFrames != null || model.compat?.allowCommandFrameAsResponse != null) && (
                      <Tooltip text="This port also has per-flag overrides or a quirks selector set in the config file. The dropdown changes only the preset; those are kept.">
                        <Badge variant="warning">customised</Badge>
                      </Tooltip>
                    )}
                  </div>
                  <Field label="Frame acceptance" info={COMPAT_HELP}>
                    <Select
                      value={model.compat?.preset ?? "lenient"}
                      onChange={(e) => setCompatPreset(e.target.value as CompatPreset)}
                    >
                      {COMPAT_PRESETS.map((p) => <option key={p.id} value={p.id}>{p.label}</option>)}
                    </Select>
                  </Field>
                </div>

                {/* radio-control attachment (RSSI / link-quality / health). The editor authors the locally
                    cabled shape only; a head-end-bound or rig-backed radio (which the Head-ends screen and
                    the config file author) is shown read-only and rides through the save untouched. */}
                {RADIO_CAPABLE_KINDS.has(t.kind) && !isManagedRadio(model.radio)
                  ? <RadioControlSection radio={model.radio} onChange={setRadio} />
                  : model.radio && <ManagedRadioSection radio={model.radio} />}

                {/* Key the attached Tait briefly and read its power detectors. Gated on the SAVED radio for
                    the same reason as programming, but offered for a head-end-bound Tait too: it runs over
                    the CCDI control channel, which reaches through the head-end's pipe perfectly well. */}
                {before?.radio?.kind === "tait-ccdi" && (
                  <RadioTestTxSection
                    portId={orig._origId ?? orig.id}
                    radioMissing={radioMissing ? liveHealth.reason ?? "the port is running without its radio" : null}
                  />
                )}

                {/* rig-control (CAT) attachment — every transport kind (the rig never touches the packet path) */}
                <RigControlSection rig={model.rig} onChange={setRig} />

                {/* advanced parameters */}
                <details className="rounded-lg border border-border" open={setup.custom}>
                  <summary
                    onClick={(e) => { e.preventDefault(); setSetup({ custom: !setup.custom }); }}
                    className="flex cursor-pointer list-none items-center justify-between p-3 text-sm font-medium text-foreground"
                  >
                    <span className="flex items-center gap-2"><Icon name="config" size={14} className="text-muted-foreground" /> Advanced parameters</span>
                    <span className="flex items-center gap-2">
                      {setup.custom && setup.radio && (
                        <button
                          onClick={(e) => { e.preventDefault(); e.stopPropagation(); resetToPreset(); }}
                          className="text-xs font-normal text-muted-foreground hover:text-primary"
                        >
                          Reset to preset
                        </button>
                      )}
                      <Icon name="chevDown" size={15} className={cn("text-muted-foreground transition-transform", setup.custom && "rotate-180")} />
                    </span>
                  </summary>
                  {setup.custom && (
                    <div className="space-y-4 border-t border-border p-3">
                      <div>
                        <p className="mb-2 text-[11px] font-semibold uppercase tracking-wide text-muted-foreground">Link timing</p>
                        <p className="mb-2 text-[11px] text-muted-foreground">
                          A blank field is not set on this port: the greyed value is what the node uses, and leaving it blank keeps
                          following the node rather than pinning a number here.
                        </p>
                        <div className="grid grid-cols-2 gap-3 sm:grid-cols-3">
                          {(["t1Ms", "t2Ms", "t3Ms", "n2", "windowSize", "n1"] as (keyof Ax25PortParams)[]).map((k) => (
                            <ParamField
                              key={k}
                              k={k}
                              value={model.ax25?.[k]}
                              base={baselineFor(k)}
                              placeholder={String(ENGINE_AX25_DEFAULTS[k])}
                              problems={problemsFor(problem, `ax25.${k}`)}
                              onChange={(v) => setAx(k, v)}
                            />
                          ))}
                        </div>
                      </div>
                      <div>
                        <p className="mb-2 text-[11px] font-semibold uppercase tracking-wide text-muted-foreground">Link setup</p>
                        <p className="mb-2 text-[11px] text-muted-foreground">
                          How this port calls OUT. Incoming calls are always answered in whatever version the caller
                          used, and a change here applies to the next call your node makes: nothing restarts, no session drops.
                        </p>
                        <div className="grid grid-cols-2 gap-3">
                          <Field label="Outgoing call version" info={LINK_DIAL_HELP}>
                            <Select
                              value={model.link?.dial ?? "Auto"}
                              onChange={(e) => setLinkDial(e.target.value as LinkDialPreference)}
                            >
                              {LINK_DIAL_OPTIONS.map((o) => <option key={o.id} value={o.id}>{o.label}</option>)}
                            </Select>
                          </Field>
                          <Field label="Ask for SREJ before a 2.0 call" info={LINK_XID_HELP}>
                            <Select
                              value={model.link?.preConnectXid ?? "Auto"}
                              onChange={(e) => setLinkPreConnectXid(e.target.value as LinkPreConnectXid)}
                            >
                              {LINK_XID_OPTIONS.map((o) => <option key={o.id} value={o.id}>{o.label}</option>)}
                            </Select>
                          </Field>
                        </div>
                      </div>
                      {usesKiss && (
                        <div>
                          <p className="mb-2 text-[11px] font-semibold uppercase tracking-wide text-muted-foreground">Modem keying</p>
                          <div className="grid grid-cols-2 gap-3 sm:grid-cols-3">
                            {(["txDelay", "txTail", "slotTime"] as (keyof KissParams)[]).map((k) => (
                              <ParamField
                                key={k}
                                k={k}
                                tenMs
                                value={model.kiss?.[k] as number | undefined}
                                base={baselineFor(k)}
                                placeholder={ENGINE_KISS_DEFAULTS[k]}
                                problems={problemsFor(problem, `kiss.${k}`)}
                                onChange={(v) => setKiss(k, v)}
                              />
                            ))}
                          </div>
                          <div className="mt-3">
                            <PersistenceField value={model.kiss?.persistence} base={baselineFor("persistence")} onChange={(v) => setKiss("persistence", v)} />
                          </div>
                        </div>
                      )}
                    </div>
                  )}
                </details>
              </div>
            </Section>
          </>
        )}
      </div>

      <Modal
        open={confirm}
        onClose={() => setConfirm(false)}
        title="Apply changes?"
        width="max-w-md"
        footer={
          <>
            <Button variant="outline" size="sm" onClick={() => setConfirm(false)}>Cancel</Button>
            <Button
              size="sm"
              disabled={saving || previewing}
              className={disrupt.tone === "danger" ? "bg-danger hover:bg-danger/90 text-danger-foreground" : disrupt.tone === "warning" ? "bg-warning hover:bg-warning/90 text-warning-foreground" : ""}
              onClick={apply}
            >
              <Icon name={disrupt.tone === "success" ? "check" : "alert"} size={14} /> Apply
            </Button>
          </>
        }
      >
        <div className={cn(
          "flex items-start gap-3 rounded-lg border p-3 text-sm",
          disrupt.tone === "danger" ? "border-danger/30 bg-danger/5 text-danger" : disrupt.tone === "warning" ? "border-warning/30 bg-warning/5 text-warning" : "border-success/30 bg-success/5 text-success",
        )}>
          <Icon name={disrupt.tone === "success" ? "check" : "alert"} size={16} className="mt-0.5 shrink-0" />
          <span>{disrupt.text}</span>
        </div>
        {(previewing || !preview) && (
          <p className="mt-2 text-[11px] text-muted-foreground">
            {previewing ? "Checking with the node…" : "Estimated from the node's reconcile rules."}
          </p>
        )}
      </Modal>
    </Sheet>
  );
}

// ---- the folded setup sections of an existing port ----
type SectionId = "netrom" | "map" | "tait" | "advanced";

// The folded section that holds the field a server validation path names, or null for a field that
// is always on screen. `parameters` = inside Advanced's own "Advanced parameters" fold.
export function problemSection(path: string): { section: SectionId; parameters?: boolean } | null {
  const p = (path ?? "").toLowerCase().replace(/^ports\[\d+]\./, "").replace(/^port\./, "");
  if (/^(netrom|nodes)/.test(p)) return { section: "netrom" };
  if (p.startsWith("m0ltemap")) return { section: "map" };
  if (/^(ax25|kiss|link)\b/.test(p)) return { section: "advanced", parameters: true };
  if (/^(compat|radio|rig)\b/.test(p)) return { section: "advanced" };
  return null;
}

// The content stays mounted while folded: a radio programming run reports into it, and folding the
// section must not lose the run.
function Section({ title, id, summary, open, onToggle, children }: {
  title: string; id: SectionId; summary: string; open: ReadonlySet<SectionId>;
  onToggle: (id: SectionId, open: boolean) => void; children: ReactNode;
}) {
  const isOpen = open.has(id);
  return (
    <div data-testid={`section-${id}`} className="rounded-lg border border-border">
      <button type="button" aria-expanded={isOpen} aria-controls={`port-section-${id}`} onClick={() => onToggle(id, !isOpen)}
        className="flex w-full items-center justify-between p-3 text-left text-sm font-medium text-foreground">
        <span>{title}</span>
        <span className="flex items-center gap-2">
          {summary && <span className="text-xs font-normal text-muted-foreground">{summary}</span>}
          <Icon name="chevDown" size={15} className={cn("text-muted-foreground transition-transform", isOpen && "rotate-180")} />
        </span>
      </button>
      <div id={`port-section-${id}`} hidden={!isOpen} className="border-t border-border p-3">{children}</div>
    </div>
  );
}

// A radio this screen must not author: bound to a head-end device (the Head-ends screen adopts and
// releases those, pairing the radio with its co-located nino-tnc-tcp modem) or a `rig`-kind radio
// (the port's CAT daemon re-presented as the packet medium). Shown read-only; carried through a
// save byte-for-byte.
function isManagedRadio(radio: RadioConfig | null | undefined): boolean {
  if (!radio) return false;
  return radio.kind === "rig" || (!!radio.headEndId?.trim() && !!radio.deviceId?.trim());
}

function ManagedRadioSection({ radio }: { radio: RadioConfig }) {
  const headEnd = !!radio.headEndId?.trim();
  return (
    <div data-testid="radio-managed" className="rounded-lg border border-border p-3">
      <div className="mb-2 flex items-center justify-between">
        <Label className="text-foreground">Radio control</Label>
        <Badge variant="success">attached</Badge>
      </div>
      <p className="font-mono text-xs text-foreground/80">
        {headEnd ? `${radio.kind} · ${radio.headEndId}/${radio.deviceId}` : `${radio.kind} · this port's rig`}
      </p>
      <p className="mt-2 text-[11px] text-muted-foreground">
        {headEnd
          ? "This radio is bound to a head-end device - adopt or release it from the Head-ends screen. Saving this port keeps the binding exactly as it is."
          : "This radio is the port's rig-control (CAT) daemon re-presented as the packet medium. Edit it in the Rig control section below; saving keeps it as it is."}
      </p>
    </div>
  );
}

// ---- radio-control attachment editor: attach a radio, scan + bind by CCDI serial (or path) ----
// A "Radio control" section for the transports with a modem on this machine. Toggle a radio on, pick its control
// protocol (Tait CCDI), then bind it — by CCDI serial (the stable key; a "Scan for radios" button
// discovers candidates) or, as an advanced fallback, by device path. Mirrors the backend's
// exactly-one-of-serial/port validation inline. baud defaults to the Tait CCDI factory 28800.
const DEFAULT_RADIO_BAUD = 28800;
function RadioControlSection({ radio, onChange }: {
  radio: RadioConfig | null;
  onChange: (r: RadioConfig | null) => void;
}) {
  const attached = radio != null;
  const hasSerial = !!radio?.serial?.trim();
  const hasPort = !!radio?.port?.trim();
  const bindingValid = hasSerial !== hasPort; // exactly one of serial / port
  // Bind-by-path is the advanced fallback; default to serial unless the loaded config binds by path.
  const [bindByPath, setBindByPath] = useState<boolean>(hasPort && !hasSerial);
  const [scanning, setScanning] = useState(false);
  const [scan, setScan] = useState<RadioScanResult[] | null>(null);
  const [scanError, setScanError] = useState<string | null>(null);

  // Patch keeps the block a valid RadioConfig (kind is required); clearing a bind field to undefined
  // drops it from the JSON so exactly one of serial/port is ever persisted.
  const patch = (p: Partial<RadioConfig>) => onChange({ ...(radio ?? { kind: "tait-ccdi" }), ...p });
  const enable = () => onChange({ kind: "tait-ccdi", serial: "", baud: DEFAULT_RADIO_BAUD });
  const disable = () => { onChange(null); setScan(null); setScanError(null); };
  const pick = (r: RadioScanResult) =>
    onChange({ kind: "tait-ccdi", serial: r.serial, port: undefined, baud: radio?.baud ?? r.baud ?? DEFAULT_RADIO_BAUD });

  const doScan = async () => {
    setScanning(true); setScanError(null);
    try { setScan(await api.scanRadios()); }
    catch (e) { setScanError(String((e as Error)?.message ?? e)); }
    finally { setScanning(false); }
  };

  return (
    <div className="rounded-lg border border-border p-3">
      <div className="mb-3 flex items-center justify-between">
        <Label className="text-foreground">Radio control</Label>
        <div className="flex items-center gap-2">
          {attached && (bindingValid ? <Badge variant="success">attached</Badge> : <Badge variant="warning">incomplete</Badge>)}
          <Switch checked={attached} onChange={(v) => (v ? enable() : disable())} title="Attach the radio's serial control channel for RSSI + health" />
        </div>
      </div>

      {!attached ? (
        <p className="text-xs text-muted-foreground">
          Attach the radio's serial <strong>control</strong> channel (a separate device from the modem) so pdn can read
          live RSSI, SNR and PA health — and tag every received frame with its signal strength. Tait TM8100 / TM8200 (CCDI).
        </p>
      ) : (
        <div className="space-y-3">
          <Field label="Radio type" info="The control protocol the radio speaks over its serial port. Tait TM8100 / TM8200 use CCDI.">
            <Select value={radio.kind} onChange={(e) => patch({ kind: e.target.value as RadioConfig["kind"] })}>
              <option value="tait-ccdi">Tait CCDI (TM8100 / TM8200)</option>
            </Select>
          </Field>

          {!bindByPath ? (
            <div className="space-y-2">
              <Field label="Bind by CCDI serial" info="The CCDI serial number is the stable key — it survives /dev/ttyUSB* renumbering across replug/reboot and the shared-USB-serial ambiguity of CP2102 dongles. Scan to discover it.">
                <div className="flex items-center gap-2">
                  <Input value={radio.serial ?? ""} onChange={(e) => patch({ serial: e.target.value, port: undefined })} placeholder="e.g. 19925328" className="font-mono" />
                  <Button variant="outline" size="sm" onClick={doScan} disabled={scanning}>
                    <Icon name={scanning ? "restart" : "search"} size={14} className={cn(scanning && "animate-spin")} />
                    {scanning ? "Scanning…" : "Scan for radios"}
                  </Button>
                </div>
              </Field>
              {scanError && <p className="text-[11px] text-danger">{scanError}</p>}
              {scan && scan.length === 0 && <p className="text-[11px] text-muted-foreground">No radios found on any candidate serial port.</p>}
              {scan && scan.length > 0 && (
                <div className="space-y-1.5">
                  {scan.map((r) => {
                    const selected = radio.serial === r.serial;
                    return (
                      <button
                        key={r.serial}
                        onClick={() => pick(r)}
                        className={cn("flex w-full items-center justify-between gap-2 rounded-md border px-3 py-2 text-left transition-colors", selected ? "border-primary bg-primary/5" : "border-border hover:bg-accent")}
                      >
                        <span className="min-w-0">
                          <span className="block text-sm font-medium">{r.model} · <span className="font-mono">s/n {r.serial}</span></span>
                          <span className="block truncate font-mono text-[11px] text-muted-foreground">{r.byIdPath || r.devicePath} · {r.baud} baud</span>
                        </span>
                        {selected && <Icon name="check" size={15} className="shrink-0 text-primary" />}
                      </button>
                    );
                  })}
                </div>
              )}
              <button onClick={() => { setBindByPath(true); patch({ serial: undefined }); }} className="text-[11px] text-muted-foreground hover:text-primary">
                Bind by device path instead →
              </button>
            </div>
          ) : (
            <div className="space-y-2">
              <Field label="Bind by device path" info="Advanced: pin the radio to a fixed /dev path instead of its CCDI serial. Less robust — the path can renumber across a replug or reboot. Prefer binding by serial.">
                <Input value={radio.port ?? ""} onChange={(e) => patch({ port: e.target.value, serial: undefined })} placeholder="/dev/ttyUSB0" className="font-mono" />
              </Field>
              <button onClick={() => { setBindByPath(false); patch({ port: undefined }); }} className="text-[11px] text-muted-foreground hover:text-primary">
                ← Bind by CCDI serial (recommended)
              </button>
            </div>
          )}

          <Field label="Control baud" info="Baud rate of the radio's control channel. 28800 is the Tait CCDI factory-programming default." className="max-w-[10rem]">
            <Input type="number" value={radio.baud ?? DEFAULT_RADIO_BAUD} onChange={(e) => patch({ baud: +e.target.value })} className="font-mono" />
          </Field>

          {!bindingValid && (
            <div className="flex items-start gap-2 rounded-md bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
              <Icon name="alert" size={13} className="mt-px shrink-0" />
              <span>Set exactly one of a CCDI serial or a device path — {hasSerial && hasPort ? "not both." : "the radio has neither yet (scan, or enter one)."}</span>
            </div>
          )}
        </div>
      )}
    </div>
  );
}

// ---- codeplug programming: write one channel into the attached Tait (#779) ----
// A "Program radio" panel for a port whose SAVED radio is a locally-cabled Tait CCDI. The operator
// types a frequency, bandwidth and power and optionally picks a PDN upgrade profile; the node stops
// the port, drives the radio's boot-time programming interface (prompting for the power-cycle the
// handshake needs), writes the channel, and puts the port back. "Read from radio" is the same run
// with the write left out: it fills the form in from what the radio is actually set to.
// A run is minutes long and outlives this panel, so the panel attaches to whatever run the node
// already has rather than owning one.
const BANDWIDTH_OPTIONS: { id: TaitProgramBandwidth; label: string }[] = [
  { id: "narrow", label: "Narrow - 12.5 kHz" },
  { id: "medium", label: "Medium - 20 kHz" },
  { id: "wide", label: "Wide - 25 kHz" },
];
const POWER_OPTIONS: { id: TaitProgramPower; label: string }[] = [
  { id: "verylow", label: "Very low" },
  { id: "low", label: "Low" },
  { id: "medium", label: "Medium" },
  { id: "high", label: "High" },
];
// The hints say what each profile WRITES: the data fields that can break an existing setup (the
// command baud and the power-up state), the auto-acknowledgement the SDM switch drags in, and the
// audio/PTT/IO/key/timer wiring every profile rewrites. An operator deciding between these needs
// the side effects, not just the headline.
const PROFILE_OPTIONS: { id: TaitProgramProfile; label: string; hint: string }[] = [
  {
    id: "none",
    label: "Don't apply one",
    hint: "Leave the radio's data, signalling, audio, PTT, key and timer settings exactly as they are.",
  },
  {
    id: "pdn-basic",
    label: "pdn-basic",
    hint: "Enables RSSI, PA temp, fwd/rev power, keying, carrier sense; data port on Mic. Note: radio powers " +
      "up in command mode and requires power cycle for future programming cycles. Also wires the modem " +
      "to the aux connector (audio R2/T12, AUX_GPI1 as External PTT 1, data from Audio Tap In), sets F1 " +
      "to Squelch Override and the Tx timer to 250 s; R2/T12 changes both receive and transmit levels.",
  },
  {
    id: "pdn-extra",
    label: "pdn-extra",
    hint: "Everything in pdn-basic (including the same aux-connector wiring, F1 and Tx timer), plus enables " +
      "the radio's own FFSK and SDM modems for experimental features.",
  },
  {
    id: "pdn-internal",
    label: "pdn-internal",
    hint: "For a board inside the radio, such as the M9TWM CM108 board. Everything in the profile above, with CCDI at " +
      "28800 baud, audio (R2/T12) and PTT (IOP_GPIO1) all on the internal options connector. The aux " +
      "connector no longer keys the radio.",
  },
];
// The states a run is still working in - the panel shows progress rather than the form.
const PROGRAM_RUNNING: TaitProgramState[] = ["starting", "power-cycle", "reading", "writing", "restoring"];
const PROGRAM_TERMINAL: TaitProgramState[] = ["done", "failed", "cancelled"];
const PROGRAM_STATE_LABEL: Record<TaitProgramState, string> = {
  "starting": "Looking for the radio",
  "power-cycle": "Waiting for the radio",
  "reading": "Reading the codeplug",
  "writing": "Writing the codeplug",
  "restoring": "Bringing the port back",
  "done": "Done",
  "failed": "Failed",
  "cancelled": "Cancelled",
};
// What the run was doing when it failed, in the words the failure line uses.
const PROGRAM_FAILED_DOING: Record<TaitProgramState, string> = {
  "starting": "getting ready",
  "power-cycle": "waiting for the radio to enter programming mode",
  "reading": "reading the codeplug",
  "writing": "writing the codeplug",
  "restoring": "bringing the port back into service",
  "done": "finishing",
  "failed": "running",
  "cancelled": "running",
};

// Whether a SAVED radio block is one this panel can program: a Tait CCDI on a local serial line.
// A head-end-bound radio is at the far end of a TCP bridge (the boot latch needs a cabled line, and
// the operator has to be at the radio anyway); a `rig` radio is a CAT daemon, not a Tait.
export function isProgrammableRadio(radio: RadioConfig | null | undefined): boolean {
  if (!radio || radio.kind !== "tait-ccdi") return false;
  if (radio.headEndId?.trim() && radio.deviceId?.trim()) return false;
  return !!radio.serial?.trim() || !!radio.port?.trim();
}

// Whether a SAVED port gets the programming section: a modem on this machine whose radio is, or could
// be, a Tait. A head-end or `rig` radio is out, as above, and a FlexRadio is its own radio.
export function canProgramTait(port: PortConfig): boolean {
  if (port.radio) return isProgrammableRadio(port.radio);
  return (RADIO_CAPABLE_KINDS.has(port.transport.kind) || usesSoundCard(port)) && !onFlexRadio(port);
}

// Whether the port's sound card is an M9TWM CM108 board inside a Tait.
function onTaitBoard(port: PortConfig): boolean {
  return usesSoundCard(port) && "device" in port.transport && /TaitCM108/i.test(port.transport.device ?? "");
}

// A serial port by what its USB device calls itself, without udev's wrapping.
function leadLabel(p: TaitProgrammingPort): string {
  const name = p.name?.replace(/^usb-/, "").replace(/-if\d+(-port\d+)?$/, "").replace(/_/g, " ");
  return name || p.devicePath;
}

// The lowest and highest frequency any Tait TM8100/TM8200 band split reaches - the same floor and
// ceiling the node checks, so the button is disabled rather than the run being refused after the
// operator has committed to it.
const TAIT_MIN_HZ = 66_000_000;
const TAIT_MAX_HZ = 870_000_000;

// What the frequency box accepts: decimal megahertz (144.8125) or plain hertz (144812500), with an
// optional unit written out. Without a unit the magnitude decides, and it can decide unambiguously:
// a Tait reaches 66-870 MHz, so the MHz form is always under 1000 and the Hz form always over 66
// million. Digit grouping (spaces, commas, underscores) is stripped, because 144,812,500 is how
// people write a frequency in hertz. Returns hertz, or null for anything a Tait cannot reach.
export function parseFrequencyHz(text: string): number | null {
  const raw = text.trim().toLowerCase().replace(/[\s,_]/g, "");
  const unit = raw.endsWith("mhz") ? "mhz" : raw.endsWith("khz") ? "khz" : raw.endsWith("hz") ? "hz" : null;
  const digits = unit ? raw.slice(0, -unit.length) : raw;
  if (!/^\d+(\.\d+)?$/.test(digits)) return null;
  const value = Number.parseFloat(digits);
  if (!Number.isFinite(value)) return null;
  const scale = unit === "hz" ? 1 : unit === "khz" ? 1_000 : unit === "mhz" ? 1_000_000
    : value >= 1_000_000 ? 1 : 1_000_000;
  const hz = Math.round(value * scale);
  return hz >= TAIT_MIN_HZ && hz <= TAIT_MAX_HZ ? hz : null;
}

// A frequency as an operator reads one: MHz to six decimal places.
function mhzText(hz: number): string {
  return (hz / 1e6).toFixed(6);
}

function RadioProgrammingSection({ port, active, draftRadio, onAttach, onRunning }: {
  port: PortConfig;
  // Whether the section is unfolded: the serial ports are only watched while it is.
  active: boolean;
  draftRadio: RadioConfig | null | undefined;
  // Turns Radio control on in the draft. Absent when the port's kind cannot have one.
  onAttach?: (radio: RadioConfig) => void;
  // Called when the node turns out to have a run in progress already, which may be waiting for the
  // operator to power-cycle the radio.
  onRunning: () => void;
}) {
  const portId = port.id;
  const announce = useRef(onRunning);
  const { has } = useAuth();
  const canProgram = has("admin");   // a run rewrites the radio and stops the port
  const [freq, setFreq] = useState("");
  // Blank until either the operator picks one or a Read fills it in: the panel has no way of
  // knowing what a radio it has never read is set to, and a pre-picked value reads as though it did.
  const [bandwidth, setBandwidth] = useState<TaitProgramBandwidth | "">("");
  const [power, setPower] = useState<TaitProgramPower | "">("");
  // Null until picked or read, so the default can follow what turns out to be plugged in.
  const [pickedProfile, setProfile] = useState<TaitProgramProfile | null>(null);
  const [leads, setLeads] = useState<TaitProgrammingPort[] | null>(null);
  const [pickedLead, setLead] = useState<string | null>(null);
  const [replaceChannels, setReplaceChannels] = useState(true);
  const [confirming, setConfirming] = useState<"program" | "read" | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [run, setRun] = useState<TaitProgramInfo | null>(null);
  // The feed's latest state + note, and a short tail of the log. Kept separately from `run` so a
  // live event renders immediately without re-fetching the run.
  const [live, setLive] = useState<TaitProgramEvent | null>(null);
  const [log, setLog] = useState<TaitProgramEvent[]>([]);
  // Which finished read run has already been folded into the form, so a re-render (or a browser
  // reload that re-attaches to the same run) cannot keep overwriting what the operator has typed
  // since.
  const filledFrom = useRef<string | null>(null);

  // Attach to whatever run the node already has for this port. A run outlives the panel, so
  // re-opening the editor (or reloading the browser) mid-run picks it back up.
  useEffect(() => {
    let alive = true;
    api.radioProgram(portId)
      .then((r) => {
        if (!alive) return;
        setRun(r);
        if (r && !r.finishedAt) announce.current();
      })
      .catch(() => { /* no run to attach to; the form is the right thing to show */ });
    return () => { alive = false; };
  }, [portId]);

  // Watch a run that is still going. The feed replays its whole history first, so the log is
  // complete however late this subscribes (a reopened editor mid-run picks up the whole story).
  // A terminal event ends it: the server completes the stream at that point, and an EventSource
  // left alone would re-dial it forever, replaying the same history each time - so the panel closes
  // the feed itself and re-reads the run for what the feed does not carry (the failure reason, the
  // backup path, the settings read off the radio).
  const runKey = run?.startedAt ?? null;
  const runLive = !!run && !run.finishedAt;
  useEffect(() => {
    if (!runKey || !runLive) return;
    let closed = false;
    let stop: (() => void) | null = null;
    const finish = () => {
      if (closed) return;
      closed = true;
      stop?.();
      void api.radioProgram(portId).then((r) => { if (r) setRun(r); }).catch(() => undefined);
    };
    stop = subscribeRadioProgram(
      portId,
      (e) => {
        setLive(e);
        if (e.message) setLog((prev) => [...prev.slice(-7), e]);
        if (PROGRAM_TERMINAL.includes(e.state)) finish();
      },
      finish,
    );
    return () => { closed = true; stop?.(); };
  }, [portId, runKey, runLive]);

  // A finished READ fills the form in from the radio - the whole point of the button. Only once per
  // run, and only for the fields the radio actually answered for.
  const current = run?.current ?? null;
  useEffect(() => {
    if (!run || run.mode !== "read" || run.state !== "done" || !current) return;
    if (filledFrom.current === run.startedAt) return;
    filledFrom.current = run.startedAt;
    if (current.rxFrequencyHz != null) setFreq(mhzText(current.rxFrequencyHz));
    setBandwidth(current.bandwidth ?? "");
    setPower(current.power && current.power !== "off" ? current.power : "");
    // "none" is what an unprovisioned radio reads as, not a choice: leave the default standing.
    if (current.profile && current.profile !== "none") setProfile(current.profile);
  }, [run, current]);

  // The feed's view wins over the run's, because it is newer. With no run at all the value is
  // never rendered (the badge, the progress panel and the outcome line all require one).
  const state: TaitProgramState = live?.state ?? run?.state ?? "done";
  const running = !!run && PROGRAM_RUNNING.includes(state);
  const hz = parseFrequencyHz(freq);
  const typed = freq.trim().length > 0;

  // The lead is plugged in for the occasion, so keep looking while the operator is on this form.
  useEffect(() => {
    if (!active || running) return;
    let alive = true;
    const look = () => api.radioProgramPorts(portId)
      .then((p) => { if (alive) setLeads(p); })
      .catch(() => { if (alive) setLeads((cur) => cur ?? []); });
    void look();
    const timer = setInterval(() => void look(), 3000);
    return () => { alive = false; clearInterval(timer); };
  }, [active, running, portId]);

  // A board inside the radio is not where it is programmed, so its port never stands in for the lead.
  // Told from this port's own sound card: the board may be another port's.
  const internalBoard = onTaitBoard(port);
  const ownLead = isProgrammableRadio(port.radio) && !internalBoard;
  const usable = (leads ?? []).filter((p) => p.usable);
  // A picked lead that has gone is no lead, never a different one.
  const lead = pickedLead != null
    ? (pickedLead === "" || usable.some((p) => p.devicePath === pickedLead) ? pickedLead : null)
    : ownLead ? "" : usable.length === 1 ? usable[0].devicePath : null;
  const profile = pickedProfile ?? (internalBoard ? "pdn-internal" : "none");
  const leadName = lead === "" ? "the lead pdn already uses" : leadLabel(usable.find((p) => p.devicePath === lead) ?? { devicePath: lead ?? "no lead", usable: false });
  const ready = hz != null && bandwidth !== "" && power !== "" && lead != null && !busy;

  // A finished run knows the radio's serial number, which is also its CCDI one, and whether its CCDI
  // is now on: everything Radio control needs.
  const [attached, setAttached] = useState(false);
  const wrote = run?.mode === "program" && run.plan != null && run.plan.profile !== "none";
  const ccdiBaud = wrote ? DEFAULT_RADIO_BAUD : current?.data?.ccdi ? current.data.ccdiBaud ?? null : null;
  const attachable = !!onAttach && !draftRadio && !running && state === "done" && !!run?.radioSerial && ccdiBaud != null;

  // Asking pins the lead, so what the dialog names is what the run uses.
  const confirm = (mode: "program" | "read") => {
    setLead(lead);
    setConfirming(mode);
  };

  const start = async (mode: "program" | "read") => {
    if (mode === "program" && (hz == null || bandwidth === "" || power === "")) return;
    if (lead == null) return;
    const programmingPort = lead || undefined;
    setConfirming(null);
    setBusy(true);
    setError(null);
    try {
      setLive(null);
      setLog([]);
      setRun(mode === "read"
        ? await api.readRadioProgram(portId, programmingPort)
        : await api.startRadioProgram(portId, {
          rxFrequencyHz: hz!,
          bandwidth: bandwidth as TaitProgramBandwidth,
          power: power as TaitProgramPower,
          profile,
          replaceChannelTable: replaceChannels,
          programmingPort,
        }));
    } catch (e) {
      setError(String((e as Error)?.message ?? e));
    } finally {
      setBusy(false);
    }
  };

  const cancel = async () => {
    setBusy(true);
    try { await api.cancelRadioProgram(portId); }
    catch (e) { setError(String((e as Error)?.message ?? e)); }
    finally { setBusy(false); }
  };

  return (
    <div data-testid="radio-programming">
      <div className="mb-3 flex items-center justify-end">
        {run && <Badge variant={state === "done" ? "success" : state === "failed" ? "danger" : running ? "warning" : "muted"}>{PROGRAM_STATE_LABEL[state]}</Badge>}
      </div>

      {running ? (
        <ProgramProgress
          state={state}
          mode={run?.mode ?? "program"}
          event={live}
          log={log}
          onCancel={cancel}
          canCancel={canProgram && !busy && state !== "restoring"}
        />
      ) : (
        <div className="space-y-3">
          <p className="text-xs text-muted-foreground">
            Write <strong>one channel</strong> into this port's Tait TM8100 / TM8200, with no Windows CPS.
            <strong> Read from radio</strong> shows what the radio is set to now and fills this form in from it,
            without writing anything.
          </p>

          <Field
            label="Programming lead"
            info="The serial port of the lead in the radio's microphone socket. A Tait can only be programmed through that socket, so a board inside the radio cannot do it. Unplug the lead again when you have finished."
          >
            <Select value={lead ?? "none"} aria-label="Programming lead" onChange={(e) => setLead(e.target.value)}>
              {lead == null && <option value="none" disabled>{usable.length > 0 ? "Choose the lead" : "Plug the lead in"}</option>}
              {ownLead && <option value="">The lead pdn already uses for this radio</option>}
              {(leads ?? []).map((p) => (
                <option key={p.devicePath} value={p.devicePath} disabled={!p.usable}>
                  {leadLabel(p)}{p.usable ? "" : ` (${p.reason ?? "cannot be used"})`}
                </option>
              ))}
            </Select>
            {leads && usable.length === 0 && !ownLead && (
              <p className="mt-1 text-[11px] text-warning">
                Connect a USB programming lead to the radio's microphone socket. It appears here when it is plugged in.
              </p>
            )}
          </Field>

          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field
              label="Frequency"
              info="The frequency the channel works on. Packet is simplex, so this is both receive and transmit. Type it in megahertz (144.8125) or in hertz (144812500) - either is accepted."
            >
              <Input
                value={freq}
                onChange={(e) => setFreq(e.target.value)}
                className="font-mono"
                inputMode="decimal"
                aria-label="Frequency"
                aria-invalid={typed && hz == null}
              />
              <p className={cn("mt-1 text-[11px]", typed && hz == null ? "text-danger" : "text-muted-foreground")}>
                {hz != null
                  ? `${mhzText(hz)} MHz (${hz.toLocaleString("en-GB")} Hz)`
                  : typed
                    ? `Not a frequency a Tait can reach. Give megahertz (144.8125) or hertz (144812500), between ${mhzText(TAIT_MIN_HZ)} and ${mhzText(TAIT_MAX_HZ)} MHz.`
                    : "Megahertz (144.8125) or hertz (144812500)."}
              </p>
            </Field>
            <Field label="Bandwidth" info="Channel spacing. UK amateur packet is normally narrow (12.5 kHz); wide (25 kHz) buys deviation headroom for the faster modes where the band plan allows it.">
              <Select value={bandwidth} aria-label="Bandwidth" onChange={(e) => setBandwidth(e.target.value as TaitProgramBandwidth | "")}>
                <option value="">Not set</option>
                {BANDWIDTH_OPTIONS.map((b) => <option key={b.id} value={b.id}>{b.label}</option>)}
              </Select>
            </Field>
            <Field label="Transmit power" info="The radio's power step for this channel. What each step is in watts depends on the band, the variant and the radio's calibration.">
              <Select value={power} aria-label="Transmit power" onChange={(e) => setPower(e.target.value as TaitProgramPower | "")}>
                <option value="">Not set</option>
                {POWER_OPTIONS.map((p) => <option key={p.id} value={p.id}>{p.label}</option>)}
              </Select>
            </Field>
            <Field
              label="Other channels"
              info="On: the radio is left with this channel and nothing else, so it cannot be sitting on a leftover channel from a previous life. Off: channel 1 is patched in place and the rest of the channel table is left alone - the narrower write, and the one to try if a full replacement is refused."
            >
              <label className="flex items-center gap-2 text-xs">
                <input
                  type="checkbox"
                  checked={replaceChannels}
                  onChange={(e) => setReplaceChannels(e.target.checked)}
                  aria-label="Delete the radio's other channels"
                />
                Delete them, leaving only this one
              </label>
            </Field>
          </div>

          <fieldset className="space-y-1.5">
            <legend className="mb-1 text-[11px] font-semibold uppercase tracking-wide text-muted-foreground">pdn upgrade profile</legend>
            {PROFILE_OPTIONS.map((p) => (
              <label key={p.id} className={cn("flex cursor-pointer items-start gap-2 rounded-md border px-3 py-2 transition-colors", profile === p.id ? "border-primary bg-primary/5" : "border-border hover:bg-accent")}>
                <input
                  type="radio"
                  name={`pdn-profile-${portId}`}
                  className="mt-1"
                  checked={profile === p.id}
                  onChange={() => setProfile(p.id)}
                />
                <span className="min-w-0">
                  <span className="block text-sm font-medium">{p.label}</span>
                  <span className="block text-[11px] text-muted-foreground">{p.hint}</span>
                </span>
              </label>
            ))}
            <p className="text-[11px] text-muted-foreground">
              Every profile rewrites the radio's data and signalling settings and the modem wiring: audio taps
              R2/T12, External PTT 1 sending data from Audio Tap In, F1 as Squelch Override and the Tx timer at
              250 s. R2/T12 changes both receive and transmit levels, so re-check them after programming. None
              touches frequencies, channels or power - the form above does that.
            </p>
          </fieldset>

          <div className="flex items-start gap-2 rounded-md bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
            <Icon name="alert" size={13} className="mt-px shrink-0" />
            <span>
              This <strong>stops the port</strong> for a few minutes and rewrites the radio's codeplug: channel 1
              becomes the channel above, any CTCSS/DCS on it is cleared{replaceChannels ? ", and the radio's other channels are deleted" : ""}.
              A selected profile also rewires its audio, PTT, key and Tx-timer settings. You may be asked to
              <strong> power-cycle the radio</strong> to start; it restarts on the new settings by itself when the
              write commits. The current codeplug is saved to a .m8p file on the node first, and the port comes
              back either way.
            </span>
          </div>

          {run && !running && <ProgramOutcome run={run} state={state} live={live} />}
          {attachable && (
            <div className="flex items-center justify-between gap-3 rounded-md border border-primary/40 bg-primary/5 px-2.5 py-2 text-xs">
              <span>
                This radio's CCDI is on. With Radio control, pdn reads its signal strength and carrier and watches its
                health.
              </span>
              <Button variant="outline" size="sm" className="shrink-0"
                onClick={() => { onAttach!({ kind: "tait-ccdi", serial: run!.radioSerial!, baud: ccdiBaud! }); setAttached(true); }}>
                Turn on Radio control
              </Button>
            </div>
          )}
          {attached && draftRadio && (
            <p className="text-xs text-success">Radio control is set to this radio, under Advanced. Save the port to start using it.</p>
          )}
          {error && <p className="text-[11px] text-danger">{error}</p>}

          <div className="flex justify-end gap-2">
            <Button
              variant="outline"
              size="sm"
              onClick={() => confirm("read")}
              disabled={busy || !canProgram || lead == null}
              title={canProgram
                ? (lead == null ? "Choose the programming lead first" : "Read this radio's settings without changing anything")
                : "Reading a radio takes its port off the air, so it requires the admin scope"}
            >
              <Icon name="config" size={14} />
              Read from radio
            </Button>
            <Button
              variant="destructive"
              size="sm"
              onClick={() => confirm("program")}
              disabled={!ready || !canProgram}
              title={canProgram
                ? (ready ? "Program this radio" : "Fill in the lead, a frequency, a bandwidth and a power step first")
                : "Programming a radio requires the admin scope"}
            >
              <Icon name="config" size={14} />
              {run?.mode === "program" ? "Program again" : "Program radio"}
            </Button>
          </div>
        </div>
      )}

      <Modal
        open={confirming !== null}
        onClose={() => setConfirming(null)}
        title={confirming === "read" ? "Read this radio?" : "Program this radio?"}
        footer={
          <>
            <Button variant="outline" size="sm" onClick={() => setConfirming(null)}>Cancel</Button>
            {confirming === "read"
              ? <Button variant="default" size="sm" disabled={lead == null} onClick={() => void start("read")}>Read from radio</Button>
              : <Button variant="destructive" size="sm" disabled={lead == null} onClick={() => void start("program")}>Program radio</Button>}
          </>
        }
      >
        {confirming === "read" ? (
          <div className="space-y-2 text-sm">
            <p>
              Port <strong>{portId}</strong> goes off the air while its radio's codeplug is read over <span className="font-mono text-xs">{leadName}</span>. <strong>Nothing is written.</strong>
            </p>
            <p className="text-xs text-muted-foreground">
              Have the radio in reach: you may be asked to switch it off and on again while the node waits for it.
            </p>
          </div>
        ) : (
          <div className="space-y-2 text-sm">
            <p>
              Port <strong>{portId}</strong> goes off the air, and its radio's channel 1 is rewritten:
            </p>
            <ul className="ml-4 list-disc space-y-0.5 font-mono text-xs">
              <li>{hz != null ? `${mhzText(hz)} MHz simplex` : "-"}</li>
              <li>{bandwidth} bandwidth, {power} power</li>
              <li>profile: {profile}</li>
              <li>other channels: {replaceChannels ? "deleted" : "left alone"}</li>
              <li>lead: {leadName}</li>
            </ul>
            <p className="text-xs text-muted-foreground">
              Have the radio in reach: you may be asked to switch it off and on again while the node waits for it.
            </p>
          </div>
        )}
      </Modal>
    </div>
  );
}

// The live half of the panel: what the run is doing, the power-cycle prompt when it needs one, and
// the last few lines of the feed.
function ProgramProgress({ state, mode, event, log, onCancel, canCancel }: {
  state: TaitProgramState;
  mode: TaitProgramMode;
  event: TaitProgramEvent | null;
  log: TaitProgramEvent[];
  onCancel: () => void;
  canCancel: boolean;
}) {
  const fraction = event?.fraction ?? null;
  return (
    <div className="space-y-3" data-testid="radio-programming-run">
      {state === "power-cycle" ? (
        <div className="rounded-md border border-warning bg-warning/10 px-3 py-2.5 text-sm text-warning" role="status">
          <p className="font-semibold">Power-cycle the radio now</p>
          <p className="mt-0.5 text-xs">
            Switch the radio off and on again. It only enters programming mode as it boots, so the node is
            watching for it - this waits about 90 seconds.
          </p>
        </div>
      ) : (
        <p className="text-sm font-medium">{PROGRAM_STATE_LABEL[state]}</p>
      )}

      <div className="h-1.5 w-full overflow-hidden rounded-full bg-muted">
        <div
          className={cn("h-full bg-primary transition-all", fraction == null && "animate-pulse")}
          style={{ width: fraction == null ? "100%" : `${Math.round(fraction * 100)}%` }}
        />
      </div>

      {log.length > 0 && (
        <div className="max-h-28 overflow-y-auto rounded-md bg-muted/40 p-2 font-mono text-[11px] text-muted-foreground">
          {log.map((e, i) => <div key={`${e.at}-${i}`} className="truncate">{e.message}</div>)}
        </div>
      )}

      <div className="flex items-center justify-between">
        <p className="text-[11px] text-muted-foreground">
          The port is off the air until this finishes. It comes back whether the run succeeds or not.
          {mode === "read" ? " Nothing is being written to the radio." : ""}
        </p>
        <Button variant="outline" size="sm" onClick={onCancel} disabled={!canCancel}
          title={canCancel ? "Abandon the run" : "Too late to stop - the codeplug is being committed"}>
          Stop
        </Button>
      </div>
    </div>
  );
}

// What the radio's codeplug held when it was last read: the answer a Read run exists to give, and
// on a write run the record of what was replaced.
function CurrentSettings({ current }: { current: TaitRadioSettings }) {
  if (current.rxFrequencyHz == null) {
    return (
      <p className="mt-1 text-[11px] text-warning">
        This node's field map does not cover codeplug database version{" "}
        <span className="font-mono">{current.databaseVersion ?? "(unknown)"}</span>, so the radio's settings
        could not be read and a write would be refused.
      </p>
    );
  }
  const parts = [
    `${mhzText(current.rxFrequencyHz)} MHz`,
    current.txFrequencyHz != null && current.txFrequencyHz !== current.rxFrequencyHz
      ? `tx ${mhzText(current.txFrequencyHz)} MHz` : "simplex",
    current.bandwidth ?? "?",
    `${current.power ?? "?"} power`,
    `tones rx ${current.rxTone ?? "?"} / tx ${current.txTone ?? "?"}`,
    current.channelCount != null ? `${current.channelCount} channel${current.channelCount === 1 ? "" : "s"}` : null,
    `pdn profile ${current.profile ?? "?"}`,
    current.databaseVersion ? `database ${current.databaseVersion}` : null,
  ].filter(Boolean);
  const channels = current.channels ?? [];
  return (
    <>
      <p className="mt-1 font-mono text-[11px] text-muted-foreground">channel 1: {parts.join(" · ")}</p>
      {current.data && <ConnectionSettings data={current.data} />}
      {channels.length > 1 && (
        <div className="mt-2 max-h-56 overflow-auto">
          <table className="w-full text-left text-[11px]" aria-label="Channels in the radio">
            <thead className="text-muted-foreground">
              <tr>{["Ch", "RX MHz", "TX MHz", "Width", "Power", "RX tone", "TX tone"].map((h) => <th key={h} className="pr-3 font-medium">{h}</th>)}</tr>
            </thead>
            <tbody className="font-mono">
              {channels.map((c, i) => (
                <tr key={i}>
                  <td className="pr-3">{i + 1}</td>
                  <td className="pr-3">{mhzText(c.rxFrequencyHz)}</td>
                  <td className="pr-3">{c.txFrequencyHz === c.rxFrequencyHz ? "same" : mhzText(c.txFrequencyHz)}</td>
                  <td className="pr-3">{c.bandwidth}</td>
                  <td className="pr-3">{c.power}</td>
                  <td className="pr-3">{c.rxTone}</td>
                  <td className="pr-3">{c.txTone}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  );
}

const CONNECTOR: Record<string, string> = {
  mic: "microphone socket", aux: "aux connector", internal: "internal connector", both: "aux and internal connectors", none: "nothing",
};

// Where the radio's control, audio and keying are, in the operator's words.
function ConnectionSettings({ data }: { data: TaitRadioConnections }) {
  const parts = [
    data.ccdi == null ? null
      : data.ccdi ? `CCDI on, ${data.ccdiBaud ?? "?"} baud, ${CONNECTOR[data.dataPort ?? ""] ?? "unknown connector"}` : "CCDI off",
    data.rxTap && data.txTap ? `audio ${data.rxTap}/${data.txTap}` : null,
    data.pttInput ? `modem PTT from ${CONNECTOR[data.pttInput]}` : null,
    data.txTimerSeconds != null ? (data.txTimerSeconds === 0 ? "no Tx timer" : `Tx timer ${data.txTimerSeconds} s`) : null,
  ].filter(Boolean);
  return <p className="mt-0.5 font-mono text-[11px] text-muted-foreground">{parts.join(" · ")}</p>;
}

// What the last run did, shown above the form so a repeat is one edit away. On a failure this is
// the only place the reason appears, so it takes the reason from the run OR from the terminal feed
// event - whichever arrived - rather than letting a race between them show a bare "it failed".
function ProgramOutcome({ run, state, live }: {
  run: TaitProgramInfo;
  state: TaitProgramState;
  live: TaitProgramEvent | null;
}) {
  const tone = state === "done" ? "text-success" : state === "failed" ? "text-danger" : "text-muted-foreground";
  const reason = run.error ?? live?.error ?? null;
  const failedDoing = run.failedState ?? live?.failedState ?? null;
  const read = run.mode === "read";
  const summary = state === "done"
    ? read
      ? `Read ${run.radioModel ?? "the radio"}${run.radioSerial ? ` (s/n ${run.radioSerial})` : ""}. Nothing was written; the form above is filled in from it.`
      : `Programmed ${run.radioModel ?? "the radio"}${run.radioSerial ? ` (s/n ${run.radioSerial})` : ""}${run.plan ? ` to ${mhzText(run.plan.rxFrequencyHz)} MHz` : ""}.`
    : state === "cancelled"
      ? "The last run was cancelled. The port is back in service."
      : reason
        ? `Failed${failedDoing ? ` while ${PROGRAM_FAILED_DOING[failedDoing]}` : ""}: ${reason}`
        : `The last run failed${failedDoing ? ` while ${PROGRAM_FAILED_DOING[failedDoing]}` : ""}. The node's log has the full fault: journalctl -u packetnet.`;
  const lines = run.log ?? [];
  return (
    <div className="rounded-md border border-border px-2.5 py-2 text-xs" data-testid="radio-programming-outcome">
      <p className={cn("font-medium", tone)}>{summary}</p>
      {run.current && <CurrentSettings current={run.current} />}
      {run.backupPath && (
        <p className="mt-0.5 break-all font-mono text-[11px] text-muted-foreground">
          codeplug backed up to {run.backupPath}
        </p>
      )}
      {lines.length > 0 && (
        <details className="mt-1.5">
          <summary className="cursor-pointer text-[11px] text-muted-foreground">Run log ({lines.length} lines)</summary>
          <div className="mt-1 max-h-48 overflow-y-auto rounded-md bg-muted/40 p-2 font-mono text-[11px] text-muted-foreground">
            {lines.map((line, i) => <div key={i} className="break-all">{line}</div>)}
          </div>
        </details>
      )}
    </div>
  );
}

// ---- test transmission: key the Tait for a second and read its power detectors ----
// The "is the antenna actually connected" check, without a test set. The node keys the radio over
// CCDI with no modulation, reads CCTM 318/319 (the forward and reverse detector diodes on the
// directional coupler) through the key, and reports the readings plus an ESTIMATED VSWR.
//
// The estimate is labelled as one everywhere it appears, and deliberately: those detectors are
// uncalibrated, Tait publishes no millivolts-to-watts curve, and its own service tooling never
// computes VSWR from them. What IS solid is the failure detection - the forward reading collapsing
// mid-key is the service manual's own signature for the antenna VSWR threshold having been
// exceeded, and a flat refusal to transmit arrives as a CCDI progress message.
const TESTTX_VERDICT: Record<TaitTestTxVerdict, { label: string; tone: "success" | "warning" | "danger" | "muted" }> = {
  "ok": { label: "Looks fine", tone: "success" },
  "elevated": { label: "Slightly high", tone: "warning" },
  "high-reverse": { label: "High reverse power", tone: "danger" },
  "foldback": { label: "PA folded back", tone: "danger" },
  "inhibited": { label: "Radio refused to transmit", tone: "danger" },
  "no-transmit": { label: "Nothing came out", tone: "danger" },
  "unknown": { label: "Not enough power to judge", tone: "muted" },
};

function RadioTestTxSection({ portId, radioMissing }: { portId: string; radioMissing?: string | null }) {
  const { has } = useAuth();
  const canTransmit = has("admin");   // it puts a carrier on the air
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [result, setResult] = useState<TaitTestTxResult | null>(null);

  const run = async () => {
    setConfirming(false);
    setBusy(true);
    setError(null);
    try {
      setResult(await api.radioTestTx(portId));
    } catch (e) {
      setResult(null);
      setError(String((e as Error)?.message ?? e));
    } finally {
      setBusy(false);
    }
  };

  const verdict = result ? TESTTX_VERDICT[result.verdict] ?? TESTTX_VERDICT.unknown : null;

  return (
    <div className="rounded-lg border border-border p-3" data-testid="radio-test-tx">
      <div className="mb-3 flex items-center justify-between">
        <Label className="text-foreground">Test transmit</Label>
        {verdict && <Badge variant={verdict.tone}>{verdict.label}</Badge>}
      </div>

      <p className="text-xs text-muted-foreground">
        Keys the radio for about a second with no modulation and reads its forward and reverse power
        detectors. Tells a connected antenna from a dead feeder without a test set. The port stays in
        service, so the node may key over the top of it.
      </p>

      <div className="mt-2 flex items-start gap-2 rounded-md bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
        <Icon name="alert" size={13} className="mt-px shrink-0" />
        <span>
          This <strong>transmits</strong> a carrier on the radio's current channel. Have an antenna or a
          dummy load connected.
        </span>
      </div>

      {/* The refusal this pane used to give with no reason attached: the port is serving, so the
          radio section above looks configured and correct, but the control channel never opened. */}
      {radioMissing && (
        <div className="mt-2 flex items-start gap-2 rounded-md bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
          <Icon name="alert" size={13} className="mt-px shrink-0" />
          <span>{radioMissing} A test transmission needs the radio's CCDI channel, so it will refuse until the radio is back and the port has been restarted.</span>
        </div>
      )}

      {result && <TestTxResult result={result} />}
      {error && <p className="mt-2 rounded-md bg-danger/10 px-2.5 py-1.5 text-xs text-danger" data-testid="radio-test-tx-error">{error}</p>}

      <div className="mt-3 flex justify-end">
        <Button
          variant="destructive"
          size="sm"
          onClick={() => setConfirming(true)}
          disabled={busy || !canTransmit}
          title={canTransmit
            ? "Key the radio for a second and read its power detectors"
            : "Transmitting requires the admin scope"}
        >
          <Icon name="config" size={14} />
          {busy ? "Transmitting..." : result ? "Test again" : "Test TX"}
        </Button>
      </div>

      <Modal
        open={confirming}
        onClose={() => setConfirming(false)}
        title="Transmit a test carrier?"
        footer={
          <>
            <Button variant="outline" size="sm" onClick={() => setConfirming(false)}>Cancel</Button>
            <Button variant="destructive" size="sm" onClick={() => void run()}>Transmit</Button>
          </>
        }
      >
        <div className="space-y-2 text-sm">
          <p>
            Port <strong>{portId}</strong>'s radio will be keyed for about a second on its current channel,
            with nothing modulating it.
          </p>
          <p className="text-xs text-muted-foreground">
            Check that an antenna or a dummy load is connected first. Keying into an open socket is exactly
            what this test is for, but it is still a transmission into a mismatch.
          </p>
        </div>
      </Modal>
    </div>
  );
}

// The numbers a test transmission came back with. Raw detector millivolts get equal billing with the
// derived VSWR, because they are the part that is actually measured.
function TestTxResult({ result }: { result: TaitTestTxResult }) {
  const cell = (label: string, value: string) => (
    <div key={label}>
      <div className="text-[10px] uppercase tracking-wide text-muted-foreground">{label}</div>
      <div className="font-mono text-sm">{value}</div>
    </div>
  );
  const mv = (v: number | null | undefined) => (v == null ? "-" : `${v} mV`);
  return (
    <div className="mt-3 space-y-2 rounded-md border border-border px-2.5 py-2" data-testid="radio-test-tx-result">
      <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">
        {cell("Forward", mv(result.forwardOverIdleMillivolts))}
        {cell("Reverse", mv(result.reverseOverIdleMillivolts))}
        {cell("VSWR (est.)", result.vswr == null ? "-" : `${result.vswr.toFixed(2)}:1`)}
        {cell("Keyed", `${result.keyedMilliseconds} ms`)}
      </div>
      <p className="text-[11px] text-muted-foreground">
        {result.radioModel ?? "the radio"}
        {result.radioSerial ? ` (s/n ${result.radioSerial})` : ""}
        {result.band ? `, ${result.band} band split` : ""} - {result.samples} detector reads while keyed,
        idle offsets {mv(result.idleForwardMillivolts)} forward / {mv(result.idleReverseMillivolts)} reverse.
      </p>
      {result.notes.map((n, i) => (
        <p key={i} className={cn("text-[11px]", i === 0 && result.verdict !== "ok" ? "text-warning" : "text-muted-foreground")}>{n}</p>
      ))}
    </div>
  );
}

// ---- rig-control (CAT) attachment editor: attach the transceiver's station-control channel ----
// A "Rig control (CAT)" section for EVERY transport kind (unlike radio:, the rig never touches the
// packet path — server: PortRigConfig). Two binding shapes, mirroring the server's
// `device`-selects-node-managed discipline (PortRigConfig.IsNodeManaged):
//   node-managed — "Scan for rigs" (GET /rigs/scan) → pick the detected device (byIdPath preferred:
//     it survives renumbering) → confirm/pick the hamlib model (GET /rigs/models, filter-as-you-
//     type). The node then spawns + supervises rigctld itself. hamlib only.
//   BYO daemon — the collapsible "Use an existing rigctld/flrig daemon" path: kind + host + optional
//     port, for a daemon the operator already runs (the only shape flrig supports).
// Mutating controls are operate-gated, disable-never-hide: without the scope the section stays
// visible read-only. Saving flows through the ordinary draft save (editPort/addPort).
const RIG_DEFAULT_PORTS: Record<RigConfig["kind"], number> = { hamlib: 4532, flrig: 12345 };

// One-line summary of the current rig config (kind + device/model, or kind + host:port).
function rigDesc(r: RigConfig): string {
  if (r.device?.trim()) {
    return `hamlib · ${r.device}` +
      (r.model != null ? ` · model #${r.model}` : " · model not set") +
      (r.serialSpeed != null ? ` · ${r.serialSpeed} baud` : "");
  }
  return `${r.kind} · ${r.host ?? "127.0.0.1"}:${r.port ?? RIG_DEFAULT_PORTS[r.kind]}`;
}

function RigControlSection({ rig, onChange }: {
  rig: RigConfig | null;
  onChange: (r: RigConfig | null) => void;
}) {
  const { has } = useAuth();
  const canOperate = has("operate"); // mutating the rig attachment is a config write (operate)
  const attached = rig != null;
  // The BYO-daemon path is collapsed by default; open it when the loaded config already binds
  // that way (`device` unset — the server's IsNodeManaged authority, inverted).
  const [useDaemon, setUseDaemon] = useState<boolean>(attached && !rig?.device?.trim());
  const [scanning, setScanning] = useState(false);
  const [scan, setScan] = useState<RigScan | null>(null);
  const [scanError, setScanError] = useState<string | null>(null);
  const [models, setModels] = useState<RigModelCatalogue | null>(null);
  const [modelsError, setModelsError] = useState<string | null>(null);
  const [modelQuery, setModelQuery] = useState("");

  // Load the hamlib catalogue once the node-managed shape is being edited (the model picker
  // needs it; the BYO shape doesn't — its daemon already knows its rig).
  useEffect(() => {
    if (!attached || useDaemon || models || modelsError) return;
    let live = true;
    api.getRigModels()
      .then((m) => { if (live) setModels(m); })
      .catch((e) => { if (live) setModelsError(String((e as Error)?.message ?? e)); });
    return () => { live = false; };
  }, [attached, useDaemon, models, modelsError]);

  // Keeps the block a valid RigConfig (kind is required); a field cleared to undefined drops
  // from the JSON, preserving the server's exactly-one-shape discipline.
  const patch = (p: Partial<RigConfig>) => onChange({ ...(rig ?? { kind: "hamlib" }), ...p });
  const enable = () => { onChange({ kind: "hamlib" }); setUseDaemon(false); };
  const disable = () => { onChange(null); setUseDaemon(false); setScan(null); setScanError(null); };
  // Flip between the two shapes, dropping the other shape's fields (the server rejects a mixed
  // block) while carrying the untouched passthrough cadences.
  const setDaemonMode = (on: boolean) => {
    setUseDaemon(on);
    if (!rig) return;
    if (on) {
      onChange({
        kind: rig.kind, host: rig.host ?? "127.0.0.1", port: rig.port,
        device: undefined, model: undefined, serialSpeed: undefined,
        pollIntervalSeconds: rig.pollIntervalSeconds, meterIntervalSeconds: rig.meterIntervalSeconds,
      });
    } else {
      onChange({
        kind: "hamlib", device: rig.device, model: rig.model, serialSpeed: rig.serialSpeed,
        host: undefined, port: undefined,
        pollIntervalSeconds: rig.pollIntervalSeconds, meterIntervalSeconds: rig.meterIntervalSeconds,
      });
    }
  };
  // Picking an unclaimed scan row binds the stable device path (by-id preferred) and fills the
  // model from the suggestion when the catalogue resolved one; otherwise the model picker takes over.
  const pick = (dev: RigScanDevice) => {
    onChange({
      kind: "hamlib",
      device: dev.byIdPath ?? dev.devicePath,
      model: dev.suggestion?.modelNumber ?? rig?.model,
      serialSpeed: rig?.serialSpeed,
      host: undefined, port: undefined,
      pollIntervalSeconds: rig?.pollIntervalSeconds, meterIntervalSeconds: rig?.meterIntervalSeconds,
    });
  };

  const doScan = async () => {
    setScanning(true); setScanError(null);
    try { setScan(await api.scanRigs()); }
    catch (e) { setScanError(String((e as Error)?.message ?? e)); }
    finally { setScanning(false); }
  };

  // What "complete" means per shape (the server validates the same way on save).
  const valid = !attached ? true : useDaemon
    ? !!rig.host?.trim()
    : !!rig.device?.trim() && rig.model != null;

  const noHamlib = models != null && !models.available;
  const selectedModel = rig?.model != null
    ? models?.models.find((m) => m.number === rig.model) ?? null
    : null;
  const q = modelQuery.trim().toLowerCase();
  const matches = q && models?.available
    ? models.models
        .filter((m) => `${m.manufacturer} ${m.model} ${m.number}`.toLowerCase().includes(q))
        .slice(0, 8)
    : [];

  return (
    <div className="rounded-lg border border-border p-3" data-testid="rig-control">
      <div className="mb-3 flex items-center justify-between">
        <Label className="text-foreground">Rig control (CAT)</Label>
        <div className="flex items-center gap-2">
          {attached && (valid ? <Badge variant="success">attached</Badge> : <Badge variant="warning">incomplete</Badge>)}
          <Switch
            checked={attached}
            onChange={(v) => (v ? enable() : disable())}
            disabled={!canOperate}
            title={canOperate
              ? (attached ? "Remove the rig attachment from this port" : "Attach the transceiver's CAT (rig-control) channel")
              : "Changing the rig attachment requires the operate scope"}
          />
        </div>
      </div>

      {!attached ? (
        <p className="text-xs text-muted-foreground">
          Attach the transceiver's <strong>CAT</strong> (rig-control) channel so pdn can show its dial
          frequency, mode, PTT and TX meters — and retune it from the panel. Scan for a plugged-in rig
          (the node runs <span className="font-mono">rigctld</span> for you), or point at a
          rigctld / flrig daemon you already run.
        </p>
      ) : (
        <div className="space-y-3">
          {/* the current attachment at a glance (kind + device/model, or kind + host:port) */}
          <div className="rounded-md bg-muted/40 px-2.5 py-1.5 font-mono text-[11px] text-muted-foreground" data-testid="rig-summary">
            {rigDesc(rig)}
          </div>

          {!useDaemon ? (
            <div className="space-y-2">
              <Field label="Rig serial device" info="The rig's CAT serial device. The /dev/serial/by-id path is preferred — it survives /dev/ttyUSB* renumbering across replug/reboot. Scan to discover plugged-in rigs; the node spawns and supervises rigctld against this device.">
                <div className="flex items-center gap-2">
                  <Input
                    value={rig.device ?? ""}
                    onChange={(e) => patch({ device: e.target.value })}
                    placeholder="/dev/serial/by-id/usb-…"
                    className="font-mono"
                    disabled={!canOperate}
                  />
                  <Button variant="outline" size="sm" onClick={doScan} disabled={scanning || !canOperate}
                    title={canOperate ? undefined : "Scanning is read-only, but binding the result requires the operate scope"}>
                    <Icon name={scanning ? "restart" : "search"} size={14} className={cn(scanning && "animate-spin")} />
                    {scanning ? "Scanning…" : "Scan for rigs"}
                  </Button>
                </div>
              </Field>
              {scanError && <p className="text-[11px] text-danger">{scanError}</p>}
              {scan && scan.devices.length === 0 && (
                <p className="text-[11px] text-muted-foreground">No candidate serial devices found on the node.</p>
              )}
              {scan && scan.devices.length > 0 && (
                <div className="space-y-1.5">
                  {scan.devices.map((dev) => {
                    const claimed = dev.claimedBy != null;
                    const key = dev.byIdPath ?? dev.devicePath;
                    const selected = rig.device === key;
                    const sugg = dev.suggestion;
                    return (
                      <button
                        key={dev.devicePath}
                        onClick={() => pick(dev)}
                        disabled={claimed || !canOperate}
                        title={claimed
                          ? `In use — claimed by ${dev.claimedBy}`
                          : canOperate ? undefined : "Binding a rig requires the operate scope"}
                        className={cn(
                          "flex w-full items-center justify-between gap-2 rounded-md border px-3 py-2 text-left transition-colors",
                          selected ? "border-primary bg-primary/5" : "border-border",
                          claimed ? "opacity-60" : !selected && "hover:bg-accent",
                        )}
                      >
                        <span className="min-w-0">
                          <span className="block truncate font-mono text-sm">{dev.descriptor ?? dev.devicePath}</span>
                          <span className="block truncate font-mono text-[11px] text-muted-foreground">
                            {dev.devicePath}
                            {claimed ? ` · claimed by ${dev.claimedBy}` : ""}
                          </span>
                          {sugg && (
                            <span className="block text-[11px] font-medium text-success">
                              {sugg.manufacturer} {sugg.model}
                              {sugg.modelNumber != null ? ` · hamlib #${sugg.modelNumber}` : " · pick the model below"}
                            </span>
                          )}
                        </span>
                        {claimed
                          ? <Badge variant="muted">claimed</Badge>
                          : selected && <Icon name="check" size={15} className="shrink-0 text-primary" />}
                      </button>
                    );
                  })}
                </div>
              )}

              <Field label="Hamlib model" info="The hamlib rig model number rigctld is launched with (rigctl -l lists them, e.g. 3073 = IC-7300). A scan suggestion fills it automatically when the device identifies itself; otherwise search the node's catalogue.">
                {noHamlib ? (
                  <div className="flex items-start gap-2 rounded-md bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
                    <Icon name="alert" size={13} className="mt-px shrink-0" />
                    <span>hamlib is not installed on the node — the model catalogue is unavailable, and the node can't run rigctld. Install hamlib, or use an existing daemon below.</span>
                  </div>
                ) : (
                  <div className="space-y-1.5">
                    <p className="text-[11px] text-muted-foreground">
                      {rig.model != null
                        ? <>Selected: <span className="font-mono text-foreground">
                            {selectedModel ? `${selectedModel.manufacturer} ${selectedModel.model} (#${selectedModel.number})` : `hamlib #${rig.model}`}
                          </span></>
                        : "No model selected yet — search the catalogue."}
                    </p>
                    <Input
                      value={modelQuery}
                      onChange={(e) => setModelQuery(e.target.value)}
                      placeholder="Search the catalogue — e.g. IC-7300"
                      disabled={!canOperate || models == null}
                      aria-label="Search rig models"
                    />
                    {modelsError && <p className="text-[11px] text-danger">{modelsError}</p>}
                    {q && models?.available && matches.length === 0 && (
                      <p className="text-[11px] text-muted-foreground">No catalogue model matches “{modelQuery.trim()}”.</p>
                    )}
                    {matches.length > 0 && (
                      <div className="space-y-1">
                        {matches.map((m) => (
                          <button
                            key={m.number}
                            onClick={() => { patch({ model: m.number }); setModelQuery(""); }}
                            disabled={!canOperate}
                            className="flex w-full items-center justify-between gap-2 rounded-md border border-border px-3 py-1.5 text-left text-sm transition-colors hover:bg-accent"
                          >
                            <span>{m.manufacturer} {m.model} <span className="font-mono text-[11px] text-muted-foreground">(#{m.number})</span></span>
                            <Badge variant="muted">{m.status}</Badge>
                          </button>
                        ))}
                      </div>
                    )}
                  </div>
                )}
              </Field>

              <Field label="CAT serial speed" info="Advanced, optional: the baud rigctld opens the CAT serial device at (rigctld -s). Leave blank for hamlib's per-model default." className="max-w-[12rem]">
                <Input
                  type="number"
                  value={rig.serialSpeed ?? ""}
                  placeholder="model default"
                  onChange={(e) => patch({ serialSpeed: e.target.value === "" ? undefined : +e.target.value })}
                  className="font-mono"
                  disabled={!canOperate}
                />
              </Field>
            </div>
          ) : (
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
              <Field label="Daemon kind" info="What protocol the daemon speaks: hamlib's rigctld network protocol, or flrig's XML-RPC server.">
                <Select value={rig.kind} onChange={(e) => patch({ kind: e.target.value as RigConfig["kind"] })} disabled={!canOperate} aria-label="Daemon kind">
                  <option value="hamlib">hamlib rigctld</option>
                  <option value="flrig">flrig</option>
                </Select>
              </Field>
              <Field label="Host" info="Where the daemon runs. Neither rigctld nor flrig authenticates, so anything beyond 127.0.0.1 is a deliberate station-owner choice.">
                <Input value={rig.host ?? ""} onChange={(e) => patch({ host: e.target.value })} placeholder="127.0.0.1" className="font-mono" disabled={!canOperate} />
              </Field>
              <Field label="TCP port" info="The daemon's TCP port. Leave blank for the kind default — 4532 (rigctld) or 12345 (flrig).">
                <Input
                  type="number" min={1} max={65535}
                  value={rig.port ?? ""}
                  placeholder={String(RIG_DEFAULT_PORTS[rig.kind])}
                  onChange={(e) => patch({ port: e.target.value === "" ? undefined : +e.target.value })}
                  className="font-mono"
                  disabled={!canOperate}
                />
              </Field>
            </div>
          )}

          {/* the BYO-daemon escape hatch, collapsed by default (mirrors AdoptOptions in headends.tsx) */}
          <button
            type="button"
            onClick={() => setDaemonMode(!useDaemon)}
            disabled={!canOperate}
            title={canOperate ? undefined : "Changing the rig binding requires the operate scope"}
            className="flex items-center gap-1 text-[11px] text-muted-foreground hover:text-foreground disabled:cursor-not-allowed disabled:opacity-50"
          >
            <Icon name="chevRight" size={12} className={cn("transition-transform", useDaemon && "rotate-90")} />
            {useDaemon ? "Use an existing rigctld/flrig daemon (on) — back to a node-managed rig" : "Use an existing rigctld/flrig daemon"}
          </button>

          {!valid && (
            <div className="flex items-start gap-2 rounded-md bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
              <Icon name="alert" size={13} className="mt-px shrink-0" />
              <span>
                {useDaemon
                  ? "Enter the daemon's host (127.0.0.1 for a daemon on the node itself)."
                  : "Pick the rig's serial device and its hamlib model — scan to discover plugged-in rigs."}
              </span>
            </div>
          )}
        </div>
      )}
    </div>
  );
}

// ---- multipoint-AXUDP peer table: callsign → host:port + a broadcast flag ----
// One row per partner (a BPQ `MAP <call> <ip> UDP <port> [B]` line). Mirrors the
// backend validation inline: peer call non-empty, port 1..65535, and no two peers
// sharing a call (the duplicate is flagged on the offending rows). Add/remove a row;
// an empty table is allowed (a receive-only listener).
function PeerTable({ peers, onChange, onAdd, onRemove }: {
  peers: AxudpPeer[];
  onChange: (i: number, patch: Partial<AxudpPeer>) => void;
  onAdd: () => void;
  onRemove: (i: number) => void;
}) {
  // Calls that appear on more than one row (case-insensitive, ignoring blanks) — the
  // set the backend's "no two peers share a call" rule would reject.
  const seen = new Map<string, number>();
  for (const p of peers) {
    const key = p.call.trim().toUpperCase();
    if (key) seen.set(key, (seen.get(key) ?? 0) + 1);
  }
  const isDup = (call: string) => {
    const key = call.trim().toUpperCase();
    return key.length > 0 && (seen.get(key) ?? 0) > 1;
  };

  return (
    <Field
      label="Peers"
      info="The partner table — each row maps a callsign to a UDP endpoint (the BPQ MAP line). An outbound frame is routed to the peer whose callsign matches its AX.25 destination; broadcast peers also receive NODES/ID/beacon frames. An empty table is a receive-only listener."
    >
      <div className="space-y-2">
        {peers.length === 0 && (
          <p className="rounded-md border border-dashed border-border px-3 py-2 text-xs text-muted-foreground">
            No peers yet — add a partner callsign and its host:port below.
          </p>
        )}
        {peers.map((p, i) => {
          const dup = isDup(p.call);
          return (
            <div key={i} className="flex items-end gap-2">
              <Field label={i === 0 ? "Callsign" : ""} className="flex-1">
                <Input
                  value={p.call}
                  onChange={(e) => onChange(i, { call: e.target.value })}
                  placeholder="N0CALL-1"
                  className={cn("font-mono", (dup || p.call.trim() === "") && "border-warning/60")}
                />
              </Field>
              <Field label={i === 0 ? "Host" : ""} className="flex-[1.4]">
                <Input value={p.host} onChange={(e) => onChange(i, { host: e.target.value })} placeholder="44.0.0.1" className="font-mono" />
              </Field>
              <Field label={i === 0 ? "Port" : ""} className="w-24">
                <Input type="number" min={1} max={65535} value={p.port} onChange={(e) => onChange(i, { port: +e.target.value })} className="font-mono" />
              </Field>
              <Field label={i === 0 ? "Broadcast" : ""} className="shrink-0">
                <div className="flex h-9 items-center justify-center">
                  <Switch checked={p.broadcast} onChange={(v) => onChange(i, { broadcast: v })} title="Fan NODES / ID / beacon broadcasts to this peer (the BPQ B suffix)" />
                </div>
              </Field>
              <Button variant="ghost" size="iconSm" className="mb-px text-muted-foreground hover:text-danger" title="Remove this peer" onClick={() => onRemove(i)}>
                <Icon name="trash" size={14} />
              </Button>
            </div>
          );
        })}
        {peers.some((p) => isDup(p.call)) && (
          <p className="text-[11px] text-warning">Two or more peers share a callsign — each callsign must be unique.</p>
        )}
        <Button variant="outline" size="sm" onClick={onAdd}><Icon name="plus" size={14} /> Add peer</Button>
      </div>
    </Field>
  );
}

// ---- segmented control for short option sets, with per-option tooltip ----
function SegMode({ options, value, onChange }: {
  options: { id: string; name: string; help: string }[];
  value: string;
  onChange: (v: string) => void;
}) {
  return (
    <div className="inline-flex w-full rounded-md border border-input p-0.5">
      {options.map((o) => (
        <Tooltip key={o.id} text={o.help} className="flex-1">
          <button
            onClick={() => onChange(o.id)}
            className={cn("w-full rounded px-2 py-1.5 text-xs font-medium transition-colors", value === o.id ? "bg-primary text-primary-foreground" : "text-muted-foreground hover:text-foreground")}
          >
            {o.name}
          </button>
        </Tooltip>
      ))}
    </div>
  );
}

// ---- per-field validation messages from the node's 422 ----
function FieldProblems({ messages }: { messages: string[] }) {
  if (messages.length === 0) return null;
  return (
    <div className="space-y-0.5">
      {messages.map((m, i) => <p key={i} className="text-[11px] text-danger">{m}</p>)}
    </div>
  );
}

// ---- a single tuneable: friendly label + help + unit + "modified" marker ----
// `tenMs` marks the KISS timing knobs (TXDELAY / TXTAIL / SLOTTIME): the wire carries a byte
// in units of 10 ms, the operator thinks in milliseconds, so the field converts on the way in
// and out — the same split persistence already uses (0-255 byte stored, percentage shown).
// Without it the panel wrote milliseconds straight into a byte and a stock 300 ms TX delay
// came back as an unexplained 400 from the API.
//
// While a tenMs field is FOCUSED it shows the raw text the operator typed and only re-renders the
// canonical value on blur. Round-tripping every keystroke through ms→units→ms rewrote the box
// under the operator's fingers: typing 1, 5, 0 into TX delay showed 0, then 10, then 100, and left
// the port on 100 ms rather than 150 (#690 C037). The draft still takes each keystroke's parsed
// value, so a save without blurring is the value on screen.
function ParamField({ k, value, base, placeholder, problems = [], onChange, tenMs = false }: {
  k: string;
  value: number | undefined;
  base: number | undefined;
  placeholder?: string;
  problems?: string[];
  onChange: (v: number) => void;
  tenMs?: boolean;
}) {
  const meta = PARAM_HELP[k];
  const [raw, setRaw] = useState<string | null>(null);
  const modified = base !== undefined && value !== base;
  const canonical = value === undefined ? "" : (tenMs ? tenMsToMs(value) : value);
  const shown = raw ?? canonical;
  const shownBase = base === undefined ? undefined : (tenMs ? tenMsToMs(base) : base);
  const badge: ReactNode = modified
    ? <Tooltip text={`This preset's value: ${shownBase}${meta.unit ? " " + meta.unit : ""}`}><Badge variant="warning">modified</Badge></Tooltip>
    : null;
  return (
    <Field label={meta.label} info={meta.help} badge={badge}>
      <div className="relative">
        <Input
          type="number"
          min={0}
          {...(tenMs ? { max: 2550, step: 10 } : {})}
          value={shown}
          placeholder={placeholder}
          onChange={(e) => {
            if (tenMs) setRaw(e.target.value);
            onChange(tenMs ? msToTenMs(+e.target.value) : +e.target.value);
          }}
          onBlur={() => setRaw(null)}
          onKeyDown={(e) => { if (e.key === "Enter") setRaw(null); }}
          className={cn("font-mono", meta.unit && "pr-12", problems.length > 0 ? "border-danger/60" : modified && "border-warning/60")}
        />
        {meta.unit && <span className="pointer-events-none absolute right-3 top-1/2 -translate-y-1/2 text-[11px] text-muted-foreground">{meta.unit}</span>}
      </div>
      <FieldProblems messages={problems} />
    </Field>
  );
}

// ---- persistence as a 0–100% slider (stored as a 0–255 byte) ----
function PersistenceField({ value, base, onChange }: {
  value: number | undefined;
  base: number | undefined;
  onChange: (v: number) => void;
}) {
  const meta = PARAM_HELP.persistence;
  const v = value ?? 0;
  const pct = persistPct(v);
  const modified = base !== undefined && value !== base;
  const badge: ReactNode = modified
    ? <Tooltip text={`This preset's value: ${persistPct(base)}%`}><Badge variant="warning">modified</Badge></Tooltip>
    : null;
  return (
    <Field label={meta.label} info={meta.help} badge={badge}>
      <div className="flex items-center gap-3">
        <Slider value={pct} min={0} max={100} onChange={(p) => onChange(pctToPersist(p))} />
        {/* Unset is NOT 0% (which would mean "never transmit"): the modem keeps its own default
            until the operator moves the slider. Say so rather than showing a value that isn't set. */}
        <span className="tnum w-28 shrink-0 text-right font-mono text-xs text-muted-foreground">
          {value === undefined
            ? <span className="text-muted-foreground/70">modem default</span>
            : <>{pct}% <span className="text-muted-foreground/50">({v})</span></>}
        </span>
      </div>
    </Field>
  );
}
