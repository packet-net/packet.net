// ============================================================
// Sound levels (/tools/levels) - the one place a sound card's levels are set, for every port and
// service that uses one. The node owns the card's mixer: what is set here is kept, put back at every
// start, and put back if something else moves it. Reads ?port=<id> from the URL.
//
// Receive is set to the noise of an FM receiver with its squelch open. Transmit is set by the carrier
// null (Bessel) method: a tone whose first null falls at the wanted deviation, watched on an SDR.
// ============================================================
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { Page, PageHeader } from "@/components/layout/shell";
import { Badge, Button, Card, EmptyState, Field, Input, Select, Icon } from "@/components/ui";
import { cn } from "@/lib/utils";
import { api, subscribeSoundLevel } from "@/lib/api";
import { useAuth } from "@/app/auth";
import type { SoundCardHeldOff, SoundCardLevel, SoundCardLevels, SoundCardReading, SoundCardTone } from "@/lib/types";

// What pdn-ofdm aims for, and the modems were measured at.
export const RX_TARGET = -24;
export const RX_TOLERANCE = 3;
const SILENCE = -60;
const METER_FLOOR = -60;
// The first zero of J0: an FM carrier vanishes when deviation is this many times the tone.
export const BESSEL_NULL = 2.405;
const ADMIN_HINT = "Changing levels and transmitting require the admin scope";

const round1 = (n: number) => Math.round(n * 10) / 10;
const clamp = (n: number, lo: number, hi: number) => Math.max(lo, Math.min(hi, n));
const db = (n: number) => `${n > 0 ? "+" : n < 0 ? "−" : ""}${Math.abs(n).toFixed(1)} dB`;

/** The tone whose first carrier null is at `deviationKhz` for this modem. The tone and the modem's
 *  transmissions peak at slightly different levels, so the one is scaled to the other. */
export function toneFor(deviationKhz: number, toneAmplitude: number, burstPeak: number): number {
  return Math.round((deviationKhz * 1000 * toneAmplitude) / (burstPeak * BESSEL_NULL));
}

export interface RxAdvice {
  tone: "good" | "adjust" | "wait" | "problem";
  text: string;
  /** How far to move the level, when a "set it for me" would be right. */
  move?: number;
}

/** What the last second or two of readings say to do. */
export function adviseRx(readings: SoundCardReading[], fm: boolean, level: SoundCardLevel | null): RxAdvice {
  const heard = readings.filter((r) => r.rmsDbfs !== null && r.peakDbfs !== null);
  if (heard.length < 5) {
    return readings[readings.length - 1]?.transmitting
      ? { tone: "wait", text: "Transmitting. The meter resumes afterwards." }
      : { tone: "wait", text: "Listening…" };
  }
  const rms = heard.map((r) => r.rmsDbfs!);
  const mean = 10 * Math.log10(rms.reduce((sum, v) => sum + 10 ** (v / 10), 0) / rms.length);
  const peak = Math.max(...heard.map((r) => r.peakDbfs!));

  if (!fm) {
    if (heard.some((r) => r.clipped)) return { tone: "problem", text: "Too loud: the card is clipping. Turn it down." };
    return { tone: "wait", text: "Set this on a strong received signal: its peaks should be about −18 to −9 dBFS. There is no noise target on SSB." };
  }
  if (mean < SILENCE) {
    return { tone: "problem", text: "No audio. Open the radio's squelch fully, and check the receive audio lead." };
  }
  const delta = RX_TARGET - mean;
  if (heard.some((r) => r.clipped)) {
    return { tone: "problem", text: "Too loud: the card is clipping. Turn it down.", move: Math.min(delta, -6) };
  }
  if (Math.max(...rms) - Math.min(...rms) > 3) {
    return { tone: "wait", text: "The level is moving. Wait for a clear channel, so that only noise is heard." };
  }
  if (peak - mean < 6) {
    return { tone: "wait", text: "This sounds like a tone or a signal, not open-squelch noise. Wait for a clear channel." };
  }
  if (Math.abs(delta) <= RX_TOLERANCE) return { tone: "good", text: "The level is right." };
  const way = delta > 0 ? "up" : "down";
  if (level && ((delta > 0 && level.db >= level.maxDb) || (delta < 0 && level.db <= level.minDb))) {
    return { tone: "problem", text: `Still ${Math.abs(delta).toFixed(0)} dB too ${delta > 0 ? "quiet" : "loud"}, and the card is at its limit. Turn the radio's audio output ${way}.` };
  }
  return { tone: "adjust", text: `Turn ${way} ${Math.abs(delta).toFixed(0)} dB.`, move: delta };
}

// ---- a level: figure, slider, nudges ------------------------------------

function LevelControl({ label, level, nudges, step, disabled, onSet }: {
  label: string;
  level: SoundCardLevel;
  nudges: number[];
  step: number;
  disabled: boolean;
  onSet: (db: number) => void;
}) {
  // The level first seen for this card, to go back to. The parent remounts this for another card.
  const before = useRef(level.db).current;
  const set = (value: number) => onSet(clamp(round1(value), level.minDb, level.maxDb));
  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-end justify-between gap-2">
        <div>
          <div className="text-3xl font-semibold tabular-nums" data-testid={`${label}-db`}>{db(level.db)}</div>
          <div className="text-xs text-muted-foreground">
            {level.set ? "Set here, and held by the node." : "Not set here yet: this is how the card was found."}
          </div>
        </div>
        <div className="flex flex-wrap gap-1.5">
          {nudges.map((n) => (
            <Button key={n} variant="outline" size="sm" className="min-w-16 tabular-nums" disabled={disabled}
              title={disabled ? ADMIN_HINT : undefined}
              aria-label={`${label} ${n > 0 ? "up" : "down"} ${Math.abs(n)} dB`}
              onClick={() => set(level.db + n)}>
              {n > 0 ? "+" : "−"}{Math.abs(n)} dB
            </Button>
          ))}
        </div>
      </div>
      <div>
        <input type="range" aria-label={`${label} level, dB`} min={level.minDb} max={level.maxDb} step={step} value={level.db}
          disabled={disabled} onChange={(e) => set(+e.target.value)} className="h-6 w-full cursor-pointer disabled:cursor-not-allowed"
          style={{ accentColor: "hsl(var(--primary))" }} />
        <div className="flex justify-between text-[11px] tabular-nums text-muted-foreground">
          <span>{db(level.minDb)}</span><span>{db(level.maxDb)}</span>
        </div>
      </div>
      <div className="flex flex-wrap items-center gap-2">
        {!level.set && (
          <Button variant="outline" size="sm" disabled={disabled} title={disabled ? ADMIN_HINT : undefined} onClick={() => onSet(level.db)}>
            <Icon name="check" size={14} /> Keep this level
          </Button>
        )}
        {Math.abs(level.db - before) >= 0.05 && (
          <Button variant="ghost" size="sm" disabled={disabled} onClick={() => onSet(before)}>
            <Icon name="restart" size={14} /> Back to {db(before)}
          </Button>
        )}
      </div>
    </div>
  );
}

// ---- receive ------------------------------------------------------------

function Meter({ reading, fm }: { reading: SoundCardReading | null; fm: boolean }) {
  const at = (v: number) => `${clamp(((v - METER_FLOOR) / -METER_FLOOR) * 100, 0, 100)}%`;
  const rms = reading?.rmsDbfs ?? null;
  const peak = reading?.peakDbfs ?? null;
  const good = rms !== null && Math.abs(rms - RX_TARGET) <= RX_TOLERANCE;
  return (
    <div>
      <div className="relative h-9 overflow-hidden rounded-md bg-muted" role="meter" aria-label="Receive level, dBFS"
        aria-valuemin={METER_FLOOR} aria-valuemax={0} aria-valuenow={rms ?? METER_FLOOR}>
        {fm && (
          <div className="absolute inset-y-0 border-x-2 border-success bg-success/25"
            style={{ left: at(RX_TARGET - RX_TOLERANCE), width: `${((2 * RX_TOLERANCE) / -METER_FLOOR) * 100}%` }} />
        )}
        {rms !== null && (
          <div className={cn("absolute inset-y-2 left-0 rounded-r-sm transition-[width] duration-150",
            reading?.clipped ? "bg-danger" : !fm ? "bg-primary" : good ? "bg-success" : "bg-warning")} style={{ width: at(rms) }} />
        )}
        {peak !== null && <div className="absolute inset-y-1 w-0.5 bg-foreground" style={{ left: at(peak) }} />}
      </div>
      <div className="relative mt-1 h-4 text-[11px] tabular-nums text-muted-foreground">
        {[-60, -48, -36, RX_TARGET, -12, 0].map((v) => (
          <span key={v} className={cn("absolute", v === 0 ? "-translate-x-full" : v !== -60 && "-translate-x-1/2",
            fm && v === RX_TARGET && "font-semibold text-foreground")} style={{ left: at(v) }}>{v < 0 ? `−${-v}` : v}</span>
        ))}
      </div>
      <div className="flex flex-wrap gap-x-4 text-xs tabular-nums text-muted-foreground">
        <span>level {rms === null ? "—" : `${rms.toFixed(1)} dBFS`}</span>
        <span>peak {peak === null ? "—" : `${peak.toFixed(1)} dBFS`}</span>
        {reading?.clipped && <span className="font-semibold text-danger">CLIPPING</span>}
      </div>
    </div>
  );
}

const ADVICE_STYLE: Record<RxAdvice["tone"], { box: string; icon: "check" | "alert" | "info" | "signal" }> = {
  good: { box: "bg-success/15 text-success", icon: "check" },
  adjust: { box: "bg-warning/15 text-warning", icon: "signal" },
  wait: { box: "bg-muted text-muted-foreground", icon: "info" },
  problem: { box: "bg-danger/15 text-danger", icon: "alert" },
};

function Receive({ card, readings, disabled, onSet }: {
  card: SoundCardLevels; readings: SoundCardReading[]; disabled: boolean; onSet: (db: number) => void;
}) {
  const level = card.card.receive;
  const advice = adviseRx(readings, card.fm, level);
  const style = ADVICE_STYLE[advice.tone];
  return (
    <Card className="space-y-4 p-4">
      <div>
        <h2 className="font-semibold">Receive</h2>
        <p className="text-sm text-muted-foreground">
          {card.fm
            ? "Open the radio's squelch fully and leave it open. On a clear channel, bring the noise into the green zone."
            : "Set this while receiving a strong signal, and keep its peaks clear of 0 dBFS."}
        </p>
      </div>
      {card.running ? (
        <>
          <Meter reading={readings[readings.length - 1] ?? null} fm={card.fm} />
          <div className={cn("flex flex-wrap items-center gap-2 rounded-md px-3 py-2 text-sm font-medium", style.box)} data-testid="rx-advice" aria-live="polite">
            <Icon name={style.icon} size={16} /> <span>{advice.text}</span>
            {advice.move !== undefined && level && (
              <Button size="sm" variant="outline" className="ml-auto text-foreground" disabled={disabled} title={disabled ? ADMIN_HINT : undefined}
                onClick={() => onSet(clamp(level.db + advice.move!, level.minDb, level.maxDb))}>
                Set it for me
              </Button>
            )}
          </div>
        </>
      ) : <NotRunning name={card.name} what="see the receive level" />}
      {level
        ? <LevelControl label="Receive" level={level} nudges={[-1, 1]} step={1} disabled={disabled} onSet={onSet} />
        : <p className="text-sm text-muted-foreground">This card has no receive level in dB. Set the level with the radio's audio output.</p>}
    </Card>
  );
}

function NotRunning({ name, what }: { name: string; what: string }) {
  return <p className="rounded-md bg-muted px-3 py-2 text-sm text-muted-foreground">{name} is not running. Start it to {what}.</p>;
}

// ---- transmit -----------------------------------------------------------

/** Bessel function of the first kind, by its series: exact enough for the few lines drawn here. */
export function besselJ(n: number, x: number): number {
  let term = 1;
  for (let k = 1; k <= n; k++) term *= x / 2 / k;
  let sum = term;
  for (let k = 1; k < 30; k++) { term *= -((x / 2) ** 2) / (k * (k + n)); sum += term; }
  return sum;
}

// What an SDR shows: the carrier in the middle, sidebands one tone apart, 50 dB from top to bottom.
function Spectrum({ index, title, good }: { index: number; title: string; good?: boolean }) {
  const lines = [-4, -3, -2, -1, 0, 1, 2, 3, 4].map((n) => {
    const level = 20 * Math.log10(Math.max(Math.abs(besselJ(Math.abs(n), index)), 1e-4));
    return { n, height: clamp((level + 50) / 50, 0, 1) * 52 };
  });
  return (
    <figure className={cn("rounded-md border p-2", good ? "border-success" : "border-border")}>
      <svg viewBox="0 0 110 62" className="w-full" role="img" aria-label={`Spectrum: ${title}`}>
        <line x1="2" x2="108" y1="58" y2="58" className="stroke-border" strokeWidth="1" />
        {lines.map(({ n, height }) => (
          <rect key={n} x={55 + n * 12 - 1.5} y={58 - height} width="3" height={height} className={n === 0 ? "fill-danger" : "fill-primary"} />
        ))}
        {good && <circle cx="55" cy="46" r="9" className="fill-none stroke-success" strokeWidth="1.5" strokeDasharray="3 2" />}
      </svg>
      <figcaption className={cn("text-center text-xs", good ? "font-semibold text-success" : "text-muted-foreground")}>{title}</figcaption>
    </figure>
  );
}

function toneText(tone: SoundCardTone): string {
  switch (tone.state) {
    case "waiting": return "Waiting for a clear channel…";
    case "identifying": return "Sending your callsign, then the tone…";
    case "sending": return `ON AIR: ${Math.round(tone.toneHz)} Hz, ${tone.secondsLeft ?? 0} s left`;
    case "failed": return tone.message ?? "The tone was not sent.";
    default: return "The tone has ended.";
  }
}

function Transmit({ card, tone, toneError, disabled, onSet, onStart, onStop }: {
  card: SoundCardLevels; tone: SoundCardTone | null; toneError: string | null; disabled: boolean;
  onSet: (db: number) => void; onStart: (hz: number) => void; onStop: () => void;
}) {
  const level = card.card.transmit;
  const [spacing, setSpacing] = useState(() => (card.bandwidthKhz != null && card.bandwidthKhz > 12 ? "5" : "2.5"));
  const [custom, setCustom] = useState("3");
  const deviation = spacing === "custom" ? Number(custom) : Number(spacing);
  const valid = Number.isFinite(deviation) && deviation >= 0.5 && deviation <= 7.5;
  const hz = valid ? toneFor(deviation, card.toneAmplitude, card.burstPeak) : 0;
  const active = tone?.state === "waiting" || tone?.state === "identifying" || tone?.state === "sending";
  return (
    <Card className="space-y-4 p-4">
      <div>
        <h2 className="font-semibold">Transmit</h2>
        <p className="text-sm text-muted-foreground">
          {card.fm ? "Sets the deviation, measured with an SDR on another computer."
            : "Raise it until the radio's ALC just starts to move, then turn it down a little."}
        </p>
      </div>

      {card.fm && (
        <>
          <div className={cn("grid gap-3", spacing === "custom" && "sm:grid-cols-2")}>
            <Field label="Peak deviation">
              <Select aria-label="Peak deviation" value={spacing} disabled={active} onChange={(e) => setSpacing(e.target.value)}>
                <option value="2.5">2.5 kHz (12.5 kHz channels)</option>
                <option value="5">5 kHz (25 kHz channels)</option>
                <option value="custom">Other</option>
              </Select>
            </Field>
            {spacing === "custom" && (
              <Field label="Deviation, kHz" hint="0.5 to 7.5">
                <Input aria-label="Deviation, kHz" type="number" min={0.5} max={7.5} step={0.1} value={custom} disabled={active} onChange={(e) => setCustom(e.target.value)} />
              </Field>
            )}
          </div>
          <ol className="list-decimal space-y-1 pl-5 text-sm">
            <li>Put the radio on a dummy load or a clear channel, at low power.</li>
            <li>Tune the SDR to the transmit frequency. Zoom in to about ±5 kHz, with the finest resolution it has (50 Hz or less).</li>
            <li>Turn the transmit level down 10 dB or more, then start the tone. You should see a carrier with a line {valid ? `${hz} Hz` : "one tone"} either side.</li>
            <li>Raise the level until the centre line <b>first</b> disappears. Use 1 dB steps, then 0.1 dB for the deepest null. That is {valid ? `${deviation} kHz` : "the"} deviation.</li>
          </ol>
          <div className="grid grid-cols-3 gap-2">
            <Spectrum index={1.5} title="Too low: turn up" />
            <Spectrum index={BESSEL_NULL} title="Right: carrier gone" good />
            <Spectrum index={3.3} title="Too high: turn down" />
          </div>
          {card.running ? (
            <div className={cn("flex flex-wrap items-center gap-3 rounded-md px-3 py-2 text-sm",
              tone?.state === "sending" || tone?.state === "identifying" ? "bg-danger/15 font-semibold text-danger" : "bg-muted text-muted-foreground")}>
              {active ? (
                <Button variant="destructive" size="sm" disabled={disabled} onClick={onStop}><Icon name="x" size={14} /> Stop</Button>
              ) : (
                <Button size="sm" disabled={disabled || !valid} title={disabled ? ADMIN_HINT : undefined} onClick={() => onStart(hz)}>
                  <Icon name="signal" size={14} /> Transmit {valid ? `${hz} Hz ` : ""}tone
                </Button>
              )}
              <span aria-live="polite" data-testid="tone-state">{toneError ?? (tone ? toneText(tone) : "Keys the radio for up to 60 seconds.")}</span>
            </div>
          ) : <NotRunning name={card.name} what="send a tone" />}
        </>
      )}

      {level && <LevelControl label="Transmit" level={level} nudges={[-1, -0.1, 0.1, 1]} step={0.1} disabled={disabled} onSet={onSet} />}
      {level && (
        <p className="text-xs text-muted-foreground">
          {level.cardDb !== null
            ? `Made of ${db(level.cardDb)} on the card (${level.control}) and ${db(level.trimDb)} in software.`
            : "This card has no transmit control in dB, so the level is made in software."}
          {card.fm && " If even the top of the range is too quiet, use the radio's own deviation or audio input setting."}
        </p>
      )}
    </Card>
  );
}

// ---- what is kept off ---------------------------------------------------

const WHAT: Record<SoundCardHeldOff["what"], string> = {
  agc: "automatic gain", boost: "microphone boost", monitor: "input monitoring", effect: "audio effect",
};

function HeldOff({ items, held }: { items: SoundCardHeldOff[]; held: boolean }) {
  return (
    <Card className="space-y-2 p-4">
      <h2 className="font-semibold">Kept off</h2>
      <p className="text-sm text-muted-foreground">
        {held ? "The node turns off anything on the card that would change the audio, and keeps it off."
          : "The card is as it was found. Once you set a level, the node turns these off and keeps them off."}
      </p>
      <div className="flex flex-wrap gap-2">
        {items.length === 0 && <span className="text-sm text-muted-foreground">This card has no automatic gain, boost, monitoring or effects.</span>}
        {items.map((i) => (
          <Badge key={`${i.control}:${i.what}`} variant={i.off ? "success" : held ? "danger" : "warning"}>{i.control} ({WHAT[i.what]}): {i.off ? "off" : held ? "STILL ON" : "on"}</Badge>
        ))}
      </div>
    </Card>
  );
}

// ---- the screen ---------------------------------------------------------

function CardLevels({ card, disabled, onChanged }: { card: SoundCardLevels; disabled: boolean; onChanged: (c: SoundCardLevels) => void }) {
  const [readings, setReadings] = useState<SoundCardReading[]>([]);
  const [tone, setTone] = useState<SoundCardTone | null>(null);
  const [toneError, setToneError] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  // What has been asked for and not yet answered: shown at once, and each side's latest wins.
  const [asked, setAsked] = useState<{ receiveDb?: number; transmitDb?: number }>({});
  const waiting = useRef<{ receiveDb?: number; transmitDb?: number }>({});
  const sending = useRef(false);

  useEffect(() => {
    if (!card.running) { setReadings([]); setTone(null); return; }
    return subscribeSoundLevel(card.id, (r) => {
      setTone(r.tone);
      // Two seconds of readings. Going to or from transmit starts again.
      setReadings((was) => [...(was[was.length - 1]?.transmitting === r.transmitting ? was : []), r].slice(-10));
    });
  }, [card.id, card.running]);

  // One request at a time, so that a dragged slider cannot arrive out of order.
  const send = useCallback(async () => {
    if (sending.current) return;
    sending.current = true;
    try {
      while (waiting.current.receiveDb !== undefined || waiting.current.transmitDb !== undefined) {
        const next = waiting.current;
        waiting.current = {};
        const now = await api.setSoundLevels(card.id, next);
        setError(now.card.problem);
        if (next.receiveDb !== undefined) setReadings([]);
        onChanged(now);
        // A dragged slider: a few saves a second is plenty, and the node writes each to disk.
        if (Object.keys(waiting.current).length > 0) await new Promise((r) => setTimeout(r, 200));
      }
    } catch (e) {
      waiting.current = {};
      setError(String((e as Error)?.message ?? e));
    } finally {
      sending.current = false;
      setAsked({});
    }
  }, [card.id, onChanged]);

  const set = (change: { receiveDb?: number; transmitDb?: number }) => {
    waiting.current = { ...waiting.current, ...change };
    setAsked((was) => ({ ...was, ...change }));
    void send();
  };

  const shown: SoundCardLevels = {
    ...card,
    card: {
      ...card.card,
      receive: card.card.receive && { ...card.card.receive, db: asked.receiveDb ?? card.card.receive.db },
      transmit: card.card.transmit && { ...card.card.transmit, db: asked.transmitDb ?? card.card.transmit.db },
    },
  };
  const problem = error ?? card.card.problem;

  return (
    <div className="space-y-4">
      {problem && (
        <div role="alert" className="flex items-center gap-2 rounded-md bg-danger/15 px-3 py-2 text-sm text-danger"><Icon name="alert" size={16} /> {problem}</div>
      )}
      {disabled && <p className="text-sm text-muted-foreground">{ADMIN_HINT}.</p>}
      <div className="grid items-start gap-4 lg:grid-cols-2">
        <Receive card={shown} readings={readings} disabled={disabled} onSet={(receiveDb) => set({ receiveDb })} />
        <Transmit card={shown} tone={tone} toneError={toneError} disabled={disabled} onSet={(transmitDb) => set({ transmitDb })}
          onStart={(hz) => {
            setToneError(null);
            api.startTone(card.id, hz, 60).then(setTone).catch((e) => setToneError(String(e?.message ?? e)));
          }}
          onStop={() => { api.stopTone(card.id).catch((e) => setToneError(String(e?.message ?? e))); }} />
      </div>
      {card.card.problem === null && <HeldOff items={card.card.heldOff} held={!!(card.card.receive?.set || card.card.transmit?.set)} />}
    </div>
  );
}

export function Levels() {
  const [params, setParams] = useSearchParams();
  const canAdmin = useAuth().has("admin");
  const [cards, setCards] = useState<SoundCardLevels[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  // A poll that was already on its way when a level was set would show the old one.
  const changed = useRef(0);

  useEffect(() => {
    let alive = true;
    const load = () => {
      const at = changed.current;
      api.soundLevels()
        .then((rows) => { if (alive && at === changed.current) { setCards(rows); setError(null); } })
        .catch((e) => { if (alive) setError(String(e?.message ?? e)); });
    };
    load();
    const timer = setInterval(load, 5000);
    return () => { alive = false; clearInterval(timer); };
  }, []);

  const onChanged = useCallback((now: SoundCardLevels) => {
    changed.current++;
    setCards((was) => was?.map((c) => (c.id === now.id ? now : c)) ?? null);
  }, []);

  const wanted = params.get("card") ?? (params.get("port") ? `port:${params.get("port")}` : null);
  const card = useMemo(() => cards?.find((c) => c.id === wanted) ?? (wanted ? undefined : cards?.[0]), [cards, wanted]);

  return (
    <Page>
      <PageHeader title="Sound levels" subtitle="Receive and transmit levels for every sound card the node uses." />
      {error && <div role="alert" className="mb-4 rounded-md bg-danger/15 px-3 py-2 text-sm text-danger">{error}</div>}
      {cards?.length === 0 && <EmptyState icon="signal" title="No sound cards in use" body="Add a port that uses a sound card, then set its levels here." />}
      {/* Never another card in its place: the controls here key a radio. */}
      {cards && cards.length > 0 && !card && (
        <EmptyState icon="signal" title="No sound card levels for this" body={`${(wanted ?? "").replace(/^port:/, "")} does not use a sound card.`} />
      )}
      {card && (
        <div className="space-y-4">
          <Card className="flex flex-wrap items-end gap-3 p-4">
            <Field label="Sound card" className="min-w-56">
              <Select aria-label="Sound card" value={card.id} onChange={(e) => setParams({ card: e.target.value }, { replace: true })}>
                {cards!.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
              </Select>
            </Field>
            <div className="pb-2 text-xs text-muted-foreground">{card.device} · {card.mode}</div>
          </Card>
          <CardLevels key={`${card.id} ${card.device}`} card={card} disabled={!canAdmin} onChanged={onChanged} />
        </div>
      )}
    </Page>
  );
}
