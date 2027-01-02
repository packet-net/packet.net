// The Audio device, PTT and bandwidth controls of a sound-card port (soundmodem and ofdm-fm).
// The lists come from the node (GET /audio/devices): cards and lines are the node's, not the
// browser's. Each list always offers a typed value as well, because a listing cannot see
// everything (a FlexRadio, an .asoundrc name, a UART header).
import { useEffect, useState, type ReactNode } from "react";
import { Field, Input, Select } from "@/components/ui";
import { api } from "@/lib/api";
import type { AudioDeviceScan, OfdmFmTransport, SoundModemTransport } from "@/lib/types";

// The occupied bandwidths the two FM channel spacings carry, kHz.
export const NARROW_KHZ = 11;
export const WIDE_KHZ = 16;

const TYPED = "\u0000typed";

function Picker({ label, info, value, placeholder, options, onChange, note }: {
  label: string; info: string; value: string; placeholder: string;
  options: { value: string; label: string; disabled?: boolean }[];
  // `listed` = picked from the list, rather than one keystroke of a typed value.
  onChange: (v: string, listed: boolean) => void;
  note?: ReactNode;
}) {
  const [typing, setTyping] = useState(false);
  const listed = options.some((o) => o.value === value);
  return (
    <Field label={label} info={info} className="col-span-2">
      <Select
        aria-label={label}
        value={typing ? TYPED : value}
        onChange={(e) => {
          const typed = e.target.value === TYPED;
          setTyping(typed);
          // Choosing "Other" keeps the value, so it can be edited rather than typed afresh.
          if (!typed) onChange(e.target.value, true);
        }}
      >
        {/* A value the list does not hold is shown as itself: a select with no matching option
            would read as its first one. */}
        {!listed && <option value={value}>{value === "" ? placeholder : `${value} (as configured)`}</option>}
        {options.map((o) => <option key={o.value} value={o.value} disabled={o.disabled && o.value !== value}>{o.label}</option>)}
        <option value={TYPED}>Other (type it)...</option>
      </Select>
      {typing && (
        <Input aria-label={`${label} (typed)`} value={value} onChange={(e) => onChange(e.target.value, false)} className="font-mono" autoFocus />
      )}
      <p role="status" className="text-[11px] text-warning empty:hidden">{note}</p>
    </Field>
  );
}

const inUse = (by: string | null) => (by ? ` - in use by ${by}` : "");

export function AudioAndPttFields({ transport, portId, suggestPtt, onChange }: {
  transport: SoundModemTransport | OfdmFmTransport;
  // The port being edited, by its saved id; undefined when adding.
  portId?: string;
  // Whether picking a card may also pick its PTT line: not for a sound-card port already set up.
  suggestPtt: boolean;
  onChange: (patch: { device?: string; ptt?: string }) => void;
}) {
  const [scan, setScan] = useState<AudioDeviceScan | null>(null);
  const [failed, setFailed] = useState(false);
  const [pttChosen, setPttChosen] = useState(false);

  useEffect(() => {
    let live = true;
    api.audioDevices(portId)
      .then((s) => { if (live) setScan(s); })
      .catch(() => { if (live) setFailed(true); });
    return () => { live = false; };
  }, [portId]);

  const ptt = transport.ptt ?? "";
  const twins = (name: string) => (scan?.audioDevices ?? []).filter((d) => d.name === name).length > 1;
  const card = scan?.audioDevices.find((d) => d.device === transport.device);
  const line = scan?.pttDevices.find((d) => d.spec === ptt);

  // The card's own PTT line comes with the card, until the operator picks one.
  const pickDevice = (device: string, listed: boolean) => {
    const found = scan?.audioDevices.find((d) => d.device === device);
    onChange(listed && suggestPtt && !pttChosen ? { device, ptt: found?.suggestedPtt ?? "" } : { device });
  };

  return (
    <>
      <Picker
        label="Audio device"
        info="The sound card the radio is connected to, on the machine the node runs on."
        value={transport.device}
        placeholder={scan || failed ? "Select a sound card..." : "Looking for sound cards..."}
        options={[
          ...(scan?.audioDevices ?? []).map((d) => ({
            value: d.device,
            // Two alike have one name; the card id is what tells them apart.
            label: `${d.name}${twins(d.name) ? ` (${d.device})` : ""}${inUse(d.claimedBy)}`,
            disabled: d.claimedBy != null,
          })),
          { value: "default", label: "System default" },
        ]}
        onChange={pickDevice}
        note={
          failed ? "The node could not list its sound cards. Choose Other to type an ALSA name."
            : card && !card.accessible ? <>The node is not allowed to open this sound card. Add its user to the audio group with <span className="font-mono">sudo usermod -aG audio packetnet</span>, then restart pdn.</>
            : scan && scan.audioDevices.length === 0 ? "No sound card with both input and output was found on the node."
            : null
        }
      />
      <Picker
        label="PTT"
        info="How the node keys the transmitter: a CM108-type interface's GPIO, or the RTS or DTR line of a serial port. VOX leaves it to the radio."
        value={ptt}
        placeholder="VOX (no PTT line)"
        options={[
          { value: "", label: "VOX (no PTT line)" },
          ...(scan?.pttDevices ?? []).map((d) => ({ value: d.spec, label: `${d.name}${inUse(d.claimedBy)}` })),
        ]}
        onChange={(v) => { setPttChosen(true); onChange({ ptt: v }); }}
        note={line && !line.accessible
          ? line.method === "serial"
            ? <>The node is not allowed to open this serial port. Add its user to the dialout group with <span className="font-mono">sudo usermod -aG dialout packetnet</span>, then restart pdn.</>
            : "The node is not allowed to open this PTT device. Unplug the interface and plug it back in. If that does not help, it needs its own udev rule: see the sound card section of the install guide."
          : null}
      />
    </>
  );
}

export function bandwidthLabel(khz: number | null | undefined): string {
  if (khz === NARROW_KHZ) return "Narrow (12.5kHz spacing)";
  if (khz === WIDE_KHZ) return "Wide (25kHz spacing)";
  return khz == null ? "No limit" : `${khz} kHz`;
}

// Wide or narrow. A port stored with some other cap, or none, keeps it as a third choice.
export function BandwidthField({ value, stored, onChange }: {
  value: number | null | undefined;
  stored: number | null | undefined;
  onChange: (khz: number | null) => void;
}) {
  const choices: (number | null)[] = [WIDE_KHZ, NARROW_KHZ];
  for (const v of [stored ?? null, value ?? null]) if (!choices.includes(v)) choices.push(v);
  return (
    <Field label="Bandwidth" info="The channel spacing of the radio. Wide limits the signal to 16 kHz, narrow to 11 kHz." className="col-span-2">
      <Select
        aria-label="Bandwidth"
        value={String(value ?? null)}
        onChange={(e) => onChange(e.target.value === "null" ? null : +e.target.value)}
      >
        {choices.map((v) => (
          <option key={String(v)} value={String(v)}>
            {bandwidthLabel(v)}{v === WIDE_KHZ || v === NARROW_KHZ ? "" : " (as configured)"}
          </option>
        ))}
      </Select>
    </Field>
  );
}
