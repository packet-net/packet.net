// Sound levels: the advice from the receive meter, the tone worked out for a deviation, the dB
// controls, and which buttons a sound card port has on the Ports screen.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { AuthProvider } from "@/app/auth";
import { api } from "@/lib/api";
import * as mock from "@/lib/mock";
import { Levels, adviseRx, besselJ, toneFor } from "@/screens/levels";
import { Ports } from "@/screens/ports";
import type { NodeConfig, SoundCardLevel, SoundCardReading } from "@/lib/types";

const noise = (rms: number, over: Partial<SoundCardReading> = {}): SoundCardReading =>
  ({ rmsDbfs: rms, peakDbfs: rms + 12, clipped: false, transmitting: false, tone: null, ...over });
const many = (rms: number, over: Partial<SoundCardReading> = {}) => Array.from({ length: 8 }, () => noise(rms, over));
const level: SoundCardLevel = { control: "Mic", db: 4, minDb: -12, maxDb: 23, cardDb: 4, trimDb: 0, set: true };

const signIn = (scope: string) => localStorage.setItem("pdn.session", JSON.stringify({ token: "t", refreshToken: null, username: "tom", scope }));
const show = (ui: React.ReactElement, at = "/") => render(<MemoryRouter initialEntries={[at]}><AuthProvider>{ui}</AuthProvider></MemoryRouter>);

const original = structuredClone(mock.SOUND_LEVELS);
beforeEach(() => { mock.SOUND_LEVELS.splice(0, 9, ...structuredClone(original)); mock.stopSoundTone(); signIn("admin"); });
afterEach(() => { localStorage.clear(); vi.restoreAllMocks(); });

describe("receive advice", () => {
  it.each([[-24, "good"], [-21.1, "good"], [-26.9, "good"], [-31, "adjust"], [-15, "adjust"]])("noise at %s dBFS: %s", (rms, tone) => {
    expect(adviseRx(many(rms), true, level).tone).toBe(tone);
  });
  it("says how far to go", () => {
    expect(adviseRx(many(-31), true, level)).toMatchObject({ text: "Turn up 7 dB.", move: 7 });
    expect(adviseRx(many(-15), true, level).text).toBe("Turn down 9 dB.");
  });
  it("asks for the squelch on silence, and for a clear channel on anything that is not steady noise", () => {
    expect(adviseRx(many(-80), true, level).text).toMatch(/squelch/);
    expect(adviseRx([...many(-24), noise(-35)], true, level).tone).toBe("wait");
    expect(adviseRx(many(-24, { peakDbfs: -21 }), true, level).tone).toBe("wait");
  });
  it("sends the operator to the radio when the card has no more to give", () => {
    expect(adviseRx(many(-40), true, { ...level, db: 23 }).text).toMatch(/radio's audio output up/);
  });
  it("always brings a clipping level down", () => {
    expect(adviseRx(many(-24, { clipped: true }), true, level).move).toBeLessThanOrEqual(-6);
  });
  it("has no noise target on SSB", () => {
    expect(adviseRx(many(-24), false, level).move).toBeUndefined();
  });
});

describe("the null tone", () => {
  it("matches pdn-ofdm for an ofdm-fm port", () => {
    expect(toneFor(2.5, 0.8, 0.95)).toBe(875);
    expect(toneFor(5, 0.8, 0.95)).toBe(1751);
  });
  it("is at a zero of J0", () => {
    expect(Math.abs(besselJ(0, 2.405))).toBeLessThan(1e-3);
    expect(besselJ(1, 2.405)).toBeCloseTo(0.519, 2);
  });
});

describe("Levels screen", () => {
  it("steps transmit by 1 and 0.1 dB, and goes back", async () => {
    show(<Levels />);
    const shown = await screen.findByTestId("Transmit-db");
    expect(shown).toHaveTextContent("−10.0 dB");
    fireEvent.click(screen.getByRole("button", { name: "Transmit down 0.1 dB" }));
    await waitFor(() => expect(shown).toHaveTextContent("−10.1 dB"));
    fireEvent.click(screen.getByRole("button", { name: "Transmit up 1 dB" }));
    await waitFor(() => expect(shown).toHaveTextContent("−9.1 dB"));
    fireEvent.click(screen.getByRole("button", { name: /Back to −10.0 dB/ }));
    await waitFor(() => expect(shown).toHaveTextContent("−10.0 dB"));
  });

  it("does not go above the top of the range", async () => {
    const set = vi.spyOn(api, "setSoundLevels");
    mock.SOUND_LEVELS[0].card.transmit!.db = -0.5;
    show(<Levels />);
    fireEvent.click(await screen.findByRole("button", { name: "Transmit up 1 dB" }));
    await waitFor(() => expect(set).toHaveBeenCalledWith("port:fm-data", { transmitDb: 0 }));
  });

  it("counts clicks made before the node has answered", async () => {
    let answer: () => void = () => {};
    const real = mock.setSoundLevels;
    const set = vi.spyOn(api, "setSoundLevels").mockImplementation((id, change) =>
      new Promise((done) => { answer = () => done(real(id, change)); }));
    show(<Levels />);
    const up = await screen.findByRole("button", { name: "Transmit up 1 dB" });
    fireEvent.click(up); fireEvent.click(up); fireEvent.click(up);
    expect(screen.getByTestId("Transmit-db")).toHaveTextContent("−7.0 dB");
    expect(set).toHaveBeenCalledTimes(1);
    await act(async () => { answer(); });
    await waitFor(() => expect(set).toHaveBeenLastCalledWith("port:fm-data", { transmitDb: -7 }));
    await act(async () => { answer(); });
    expect(screen.getByTestId("Transmit-db")).toHaveTextContent("−7.0 dB");
  });

  it("sends the tone for the chosen deviation", async () => {
    const start = vi.spyOn(api, "startTone");
    show(<Levels />);
    fireEvent.change(await screen.findByLabelText("Peak deviation"), { target: { value: "5" } });
    fireEvent.click(screen.getByRole("button", { name: /Transmit 1751 Hz tone/ }));
    expect(start).toHaveBeenCalledWith("port:fm-data", 1751, 60);
    expect(await screen.findByRole("button", { name: /Stop/ })).toBeInTheDocument();
  });

  it("opens on the port asked for, and says when it is not running", async () => {
    show(<Levels />, "/tools/levels?port=hf-sound");
    expect(await screen.findByText(/hf-sound is not running/)).toBeInTheDocument();
    expect(screen.queryByLabelText("Peak deviation")).toBeNull();
  });

  it("never shows another card in place of one that has no levels", async () => {
    show(<Levels />, "/tools/levels?port=flex-port");
    expect(await screen.findByText(/flex-port does not use a sound card/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Hz tone/ })).toBeNull();
  });

  it("is read-only without the admin scope", async () => {
    signIn("operate");
    show(<Levels />);
    expect(await screen.findByRole("button", { name: "Transmit up 1 dB" })).toBeDisabled();
    expect(screen.getByRole("button", { name: /Hz tone/ })).toBeDisabled();
  });
});

describe("Ports screen", () => {
  it("offers a sound card port its levels, and not a TNC's tuning or check", async () => {
    const config = structuredClone(mock.NODE_CONFIG) as NodeConfig;
    const base = config.ports[1];
    config.ports = [
      { ...base, id: "fm-data", radio: null, transport: { kind: "ofdm-fm", device: "plughw:CARD=Device,DEV=0", ptt: "cm108:/dev/hidraw0" } } as never,
      config.ports[0],
      { ...base, id: "flexy", radio: null, transport: { kind: "soundmodem", device: "flex:10.0.0.2", mode: "bpsk300" } } as never,
    ];
    vi.spyOn(api, "config").mockResolvedValue(config);
    show(<Ports />);
    const cardOf = async (id: string) => {
      let el: HTMLElement | null = (await screen.findAllByText(id))[0];
      while (el && !within(el).queryByRole("button", { name: "Edit" })) el = el.parentElement;
      return within(el!);
    };
    const sound = await cardOf("fm-data");
    expect(sound.getByRole("button", { name: /Levels/ })).toBeInTheDocument();
    expect(sound.queryByRole("button", { name: /Tune link/ })).toBeNull();
    expect(sound.queryByRole("button", { name: /Check radio/ })).toBeNull();
    const flex = await cardOf("flexy");
    expect(flex.queryByRole("button", { name: /Levels|Tune link|Check radio/ })).toBeNull();
    const tnc = await cardOf("vhf-1");
    expect(tnc.getByRole("button", { name: /Tune link/ })).toBeInTheDocument();
    expect(tnc.getByRole("button", { name: /Check radio/ })).toBeInTheDocument();
    expect(tnc.queryByRole("button", { name: /Levels/ })).toBeNull();
  });
});
