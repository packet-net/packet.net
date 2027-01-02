// The Add-port screen asks for the essentials; everything else is a folded section of an existing
// port. Also the sound-card pickers and the wide/narrow choice that replaced typed values.
import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { render, screen, waitFor, fireEvent, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { AuthProvider } from "@/app/auth";
import { Ports, problemSection } from "@/screens/ports";
import { api, ConfigRejected } from "@/lib/api";
import { NODE_CONFIG } from "@/lib/mock";
import type { AudioDeviceScan, PortConfig, ReconcileResult, TransportConfig } from "@/lib/types";

const OK: ReconcileResult = { valid: true, live: [], portRestart: [], nodeReset: [], applied: true };
const CM108 = "plughw:CARD=Device,DEV=0";
const CODEC = "plughw:CARD=CODEC,DEV=0";
const TAKEN = "plughw:CARD=Taken,DEV=0";
const LOCKED = "plughw:CARD=Locked,DEV=0";
const SCAN: AudioDeviceScan = {
  audioDevices: [
    { device: CM108, name: "USB PnP Sound Device", suggestedPtt: "cm108:/dev/hidraw0", claimedBy: null, accessible: true },
    { device: CODEC, name: "USB Audio CODEC", suggestedPtt: null, claimedBy: null, accessible: true },
    { device: TAKEN, name: "Busy card", suggestedPtt: null, claimedBy: "port 'hf'", accessible: true },
    { device: LOCKED, name: "Locked card", suggestedPtt: null, claimedBy: null, accessible: false },
  ],
  pttDevices: [
    { spec: "cm108:/dev/hidraw0", name: "USB PnP Sound Device, GPIO 3 (/dev/hidraw0)", method: "cm108", claimedBy: null, accessible: true },
    { spec: "serial:/dev/ttyUSB0:rts", name: "RTS on /dev/ttyUSB0", method: "serial", claimedBy: "port 'hf' rig", accessible: true },
  ],
};

function port(transport: TransportConfig, rest: Partial<PortConfig> = {}): PortConfig {
  return { id: "p1", enabled: true, transport, profile: null, ax25: null, kiss: null, beacon: null, ...rest };
}
function mount(...ports: PortConfig[]) {
  vi.spyOn(api, "config").mockResolvedValue({ ...NODE_CONFIG, ports });
  render(<MemoryRouter><AuthProvider><Ports /></AuthProvider></MemoryRouter>);
}
const select = (name: string) => screen.getByRole("combobox", { name }) as HTMLSelectElement;
const choose = (el: HTMLElement, value: string) => fireEvent.change(el, { target: { value } });
const options = (name: string) => [...select(name).options].map((o) => o.textContent);

async function openAdd(kind?: string) {
  fireEvent.click(await screen.findByRole("button", { name: "Add port" }));
  choose(screen.getByPlaceholderText("vhf-1"), "new-1");
  if (kind) {
    choose(screen.getByDisplayValue(/KISS TNC over TCP/), kind);
    await waitFor(() => expect(options("Audio device").length).toBeGreaterThan(3));
  }
}
async function openEdit() {
  fireEvent.click(await screen.findByRole("button", { name: "Edit" }));
  await screen.findByText(/Edit port/);
}
async function apply() {
  fireEvent.click(screen.getByRole("button", { name: /Save changes/ }));
  await screen.findByText("Apply changes?");
  fireEvent.click(screen.getByRole("button", { name: "Apply" }));
}

beforeEach(() => {
  localStorage.setItem("pdn.session", JSON.stringify({ token: "t", refreshToken: null, username: "tom", scope: "operate" }));
  vi.spyOn(api, "audioDevices").mockResolvedValue(SCAN);
});
afterEach(() => { localStorage.clear(); vi.restoreAllMocks(); });

describe("Add port", () => {
  it.each(["serial-kiss", "nino-tnc", "axudp", "axudp-multipoint", "soundmodem", "ofdm-fm"])(
    "%s asks for none of the advanced or map settings", async (kind) => {
      mount();
      await openAdd();
      choose(screen.getByDisplayValue(/KISS TNC over TCP/), kind);
      for (const label of ["AX.25 compatibility", "Radio control", "Rig control (CAT)", "Advanced parameters", "NET/ROM", "UK packet map", "Advanced", "Capture rate", "Channel use", "Link difficulty"]) {
        expect(screen.queryByText(label)).toBeNull();
      }
      expect(screen.queryByText("Starting point") === null).toBe(kind === "ofdm-fm");
    });

  it("an ofdm-fm port takes its PTT from the chosen card and is narrow unless told otherwise", async () => {
    const add = vi.spyOn(api, "addPort").mockResolvedValue(OK);
    mount();
    await openAdd("ofdm-fm");
    expect(options("Bandwidth")).toEqual(["Wide (25kHz spacing)", "Narrow (12.5kHz spacing)"]);
    choose(select("Audio device"), CM108);
    expect(select("PTT").value).toBe("cm108:/dev/hidraw0");
    await apply();
    await waitFor(() => expect(add).toHaveBeenCalled());
    expect(add.mock.calls[0][0].transport).toEqual(
      { kind: "ofdm-fm", device: CM108, ptt: "cm108:/dev/hidraw0", occupiedBandwidthKhz: 11 });
  });

  it("wide is 16 kHz", async () => {
    const add = vi.spyOn(api, "addPort").mockResolvedValue(OK);
    mount();
    await openAdd("ofdm-fm");
    choose(select("Bandwidth"), "16");
    expect(select("Bandwidth").selectedOptions[0].textContent).toBe("Wide (25kHz spacing)");
    await apply();
    await waitFor(() => expect(add).toHaveBeenCalled());
    expect(add.mock.calls[0][0].transport).toMatchObject({ occupiedBandwidthKhz: 16 });
  });

  it("a PTT the operator chose survives changing card", async () => {
    mount();
    await openAdd("soundmodem");
    choose(select("PTT"), "serial:/dev/ttyUSB0:rts");
    choose(select("Audio device"), CM108);
    expect(select("PTT").value).toBe("serial:/dev/ttyUSB0:rts");
  });

  it("the previous card's PTT does not stay behind with a card that has none", async () => {
    mount();
    await openAdd("soundmodem");
    choose(select("Audio device"), CM108);
    choose(select("Audio device"), CODEC);
    expect(select("PTT").value).toBe("");
  });

  it("typing over a card's name leaves its PTT alone", async () => {
    mount();
    await openAdd("soundmodem");
    choose(select("Audio device"), CM108);
    choose(select("Audio device"), [...select("Audio device").options].find((o) => /^Other/.test(o.textContent!))!.value);
    choose(screen.getByRole("textbox", { name: "Audio device (typed)" }), "plughw:CARD=Device,DEV=1");
    expect(select("PTT").value).toBe("cm108:/dev/hidraw0");
  });

  it("tells two identical cards apart", async () => {
    const [first] = SCAN.audioDevices;
    vi.spyOn(api, "audioDevices").mockResolvedValue({ ...SCAN, audioDevices: [first, { ...first, device: "plughw:CARD=Device_1,DEV=0" }] });
    mount();
    await openAdd("soundmodem");
    expect(options("Audio device")).toContain("USB PnP Sound Device (plughw:CARD=Device_1,DEV=0)");
  });

  it("a preset can be taken back", async () => {
    const add = vi.spyOn(api, "addPort").mockResolvedValue(OK);
    mount();
    await openAdd();
    const preset = screen.getByDisplayValue("Leave the parameters as they are");
    choose(preset, "vhf-fm-1200");
    choose(preset, "");
    await apply();
    await waitFor(() => expect(add).toHaveBeenCalled());
    expect(add.mock.calls[0][0]).toMatchObject({ ax25: null, kiss: null });
  });

  it("a card in use cannot be picked, a shared PTT cable can, and a locked card says why", async () => {
    mount();
    await openAdd("soundmodem");
    const row = (name: string, value: string) => [...select(name).options].find((o) => o.value === value)!;
    expect(row("Audio device", TAKEN).disabled).toBe(true);
    expect(row("Audio device", TAKEN).textContent).toContain("in use by port 'hf'");
    expect(row("PTT", "serial:/dev/ttyUSB0:rts").disabled).toBe(false);
    choose(select("Audio device"), LOCKED);
    expect(screen.getByText(/not allowed to open this sound card/)).toBeInTheDocument();
  });

  it("a device the list cannot see can be typed, and a failed listing is not a dead end", async () => {
    vi.spyOn(api, "audioDevices").mockRejectedValue(new Error("offline"));
    const add = vi.spyOn(api, "addPort").mockResolvedValue(OK);
    mount();
    await openAdd();
    choose(screen.getByDisplayValue(/KISS TNC over TCP/), "soundmodem");
    await screen.findByText(/could not list its sound cards/);
    choose(select("Audio device"), [...select("Audio device").options].find((o) => /^Other/.test(o.textContent!))!.value);
    choose(screen.getByRole("textbox", { name: "Audio device (typed)" }), "flex:10.0.0.2");
    await apply();
    await waitFor(() => expect(add).toHaveBeenCalled());
    expect(add.mock.calls[0][0].transport).toMatchObject({ device: "flex:10.0.0.2" });
  });

  it("switching to ofdm-fm drops the timings a preset wrote, since nothing shows them", async () => {
    const add = vi.spyOn(api, "addPort").mockResolvedValue(OK);
    mount();
    await openAdd();
    choose(screen.getByDisplayValue("Leave the parameters as they are"), "vhf-fm-1200");
    choose(screen.getByDisplayValue(/KISS TNC over TCP/), "ofdm-fm");
    await apply();
    await waitFor(() => expect(add).toHaveBeenCalled());
    expect(add.mock.calls[0][0]).toMatchObject({ ax25: null, kiss: null });
  });
});

describe("Edit port", () => {
  const OFDM = { kind: "ofdm-fm", device: "plughw:1,0", ptt: "serial:/dev/ttyS0" } as const;

  it("keeps values the lists do not hold, through a save", async () => {
    const edit = vi.spyOn(api, "editPort").mockResolvedValue(OK);
    mount(port({ ...OFDM, occupiedBandwidthKhz: 9 }));
    await openEdit();
    await waitFor(() => expect(options("Audio device")).toContain("USB Audio CODEC"));
    expect(api.audioDevices).toHaveBeenCalledWith("p1");
    expect(select("Audio device").selectedOptions[0].textContent).toBe("plughw:1,0 (as configured)");
    expect(select("PTT").selectedOptions[0].textContent).toBe("serial:/dev/ttyS0 (as configured)");
    expect(select("Bandwidth").selectedOptions[0].textContent).toBe("9 kHz (as configured)");
    await apply();
    await waitFor(() => expect(edit).toHaveBeenCalled());
    expect(edit.mock.calls[0][1].transport).toEqual({ ...OFDM, occupiedBandwidthKhz: 9 });
  });

  it("an uncapped port still reads as uncapped, and can go back to it", async () => {
    mount(port(OFDM));
    await openEdit();
    expect(select("Bandwidth").selectedOptions[0].textContent).toBe("No limit (as configured)");
    choose(select("Bandwidth"), "11");
    expect(options("Bandwidth")).toContain("No limit (as configured)");
  });

  it("changing card leaves the PTT alone", async () => {
    mount(port(OFDM));
    await openEdit();
    await waitFor(() => expect(options("Audio device")).toContain("USB Audio CODEC"));
    choose(select("Audio device"), CM108);
    expect(select("PTT").value).toBe("serial:/dev/ttyS0");
  });

  it("changing a port to a sound-card type suggests the card's PTT", async () => {
    mount(port({ kind: "kiss-tcp", host: "h", port: 1 }));
    await openEdit();
    choose(screen.getByDisplayValue(/KISS TNC over TCP/), "ofdm-fm");
    await waitFor(() => expect(options("Audio device")).toContain("USB Audio CODEC"));
    choose(select("Audio device"), CM108);
    expect(select("PTT").value).toBe("cm108:/dev/hidraw0");
  });

  it("opens on a radio programming run in progress", async () => {
    vi.spyOn(api, "radioProgram").mockResolvedValue({ startedAt: "2027-01-02T00:00:00Z", finishedAt: null, state: "power-cycle", mode: "program" } as never);
    mount(port({ kind: "serial-kiss", device: "/dev/ttyUSB1", baud: 9600 }, { radio: { kind: "tait-ccdi", serial: "1" } }));
    await openEdit();
    await waitFor(() => expect(screen.getByTestId("radio-programming")).toBeVisible());
  });

  it("has the other settings folded, each saying whether it is set", async () => {
    mount(port({ kind: "kiss-tcp", host: "h", port: 1 }, { rig: { kind: "hamlib", host: "127.0.0.1" }, netRomQuality: 100 }));
    await openEdit();
    const toggle = (id: string) => within(screen.getByTestId(`section-${id}`)).getAllByRole("button")[0];
    expect(screen.getByText("Rig control (CAT)")).not.toBeVisible();
    expect(toggle("advanced")).toHaveTextContent("rig");
    expect(toggle("netrom")).toHaveTextContent("set");
    expect(toggle("map")).not.toHaveTextContent("set");
    fireEvent.click(toggle("advanced"));
    for (const t of ["AX.25 compatibility", "Rig control (CAT)", "Advanced parameters"]) expect(screen.getByText(t)).toBeVisible();
  });

  it("unfolds the section holding a field the node rejected", async () => {
    vi.spyOn(api, "editPort").mockRejectedValue(new ConfigRejected({ errors: [{ path: "Ports[0].Kiss.TxDelay", message: "too long" }] }));
    mount(port({ kind: "kiss-tcp", host: "h", port: 1 }));
    await openEdit();
    expect(screen.getByText("AX.25 compatibility")).not.toBeVisible();
    await apply();
    await screen.findByTestId("port-save-error");
    expect(screen.getByText("TX delay")).toBeVisible();
  });

  it("knows where each rejected field lives", () => {
    expect(problemSection("Ports[2].NetRomQuality")?.section).toBe("netrom");
    expect(problemSection("Ports[2].NodesPaclen")?.section).toBe("netrom");
    expect(problemSection("Ports[2].M0lteMap.Comment")?.section).toBe("map");
    expect(problemSection("Ports[2].Radio")?.section).toBe("advanced");
    expect(problemSection("Ports[2].Transport.Device")).toBeNull();
    expect(problemSection("")).toBeNull();
  });
});
