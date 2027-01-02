# The soundmodem transport and services

PDN can be its own modem. The `soundmodem` transport runs the pdn-soundmodem
engine **in-process** - the node demodulates and modulates AX.25 itself over a
sound card (or a FlexRadio), with **no external TNC or daemon**. Native carrier
detect (DCD) feeds the AX.25 stack's carrier-sense gate, transmit completion is
sample-accurate, and the KISS TXDELAY / PERSIST / SLOTTIME knobs drive the
modem's own p-persistent CSMA.

The same engine also backs two node-level **services** (not transports): a
**POCSAG paging** line server and an **ARDOP virtual TNC**. All three are
configured in the node's YAML and are off by default.

> These are all soundmodem-audio features. There is no dedicated web-UI editor
> for the paging/ardop services yet - configure them in YAML (a Services editor
> is a follow-up). The `soundmodem` transport **is** editable in the Ports
> screen of the control panel.

## A soundmodem port

Add a port whose transport `kind` is `soundmodem`:

```yaml
ports:
  - id: sound
    enabled: true
    transport:
      kind: soundmodem
      device: default       # ALSA capture+playback device (default, plughw:1,0),
                            # or a flex:<radio>[:slice][@station] FlexRadio device.
      captureRate: 48000    # card-native rate; the modem decimates to the mode's DSP
                            # rate. Must be a positive multiple of it (48000 fits every
                            # mode). Ignored for a flex: device (it clocks off DAX).
      mode: afsk1200        # the modem mode — see the catalogue below.
      # frequency: 1700     # centre/carrier Hz; 0/omit = the mode convention. Accepted by
                            # afsk/bpsk/qpsk natively and freedv-*/ms110d-* by audio shift
                            # (300-3300); rejected for the baseband fsk*/c4fsk* modes.
      # ptt: serial:/dev/ttyUSB0:rts   # empty = VOX · serial:<dev>[:rts|:dtr] · cm108:<hidraw>[:gpio]
```

Because a soundmodem port carries native AX.25 over a shared CSMA channel, it
uses the same `kiss:` channel-access block (TXDELAY / PERSIST / SLOTTIME / TXTAIL)
and `ax25:` timing block as the RF TNC transports.

### The mode catalogue

`mode` accepts the shared modem catalogue (the server's
`SoundModemValidator.KnownModes` - `ModemCatalog.KnownModes` minus
`bpsk1200-multi`):

| Family | Modes |
|---|---|
| AFSK 1200 | `afsk1200`, `afsk1200-fx25`, `afsk1200-fx25rx`, `afsk1200-multi`, `afsk1200-il2p`, `afsk1200-il2p-nocrc` |
| AFSK 300 | `afsk300`, `afsk300-il2p`, `afsk300-il2pc` |
| BPSK | `bpsk300`, `bpsk300-multi`, `bpsk300-nocrc`, `bpsk1200` |
| QPSK | `qpsk600`, `qpsk2400`, `qpsk3600` |
| FSK | `fsk9600`, `fsk9600-il2p`, `fsk4800-il2p` |
| C4FSK | `c4fsk9600`, `c4fsk19200` |
| FreeDV (HF OFDM) | `freedv-datac0`, `freedv-datac1`, `freedv-datac3`, `freedv-datac4`, `freedv-datac13`, `freedv-datac14` |
| MIL-STD-188-110D App-D | `ms110d-wn0` … `ms110d-wn6`, `ms110d-wn13` |

Three families are new alongside the classic NinoTNC-compatible AFSK/BPSK/QPSK/FSK
set:

- **C4FSK** (`c4fsk9600` / `c4fsk19200`) - four-level FSK at 9600 / 19200.
- **FreeDV datac** (`freedv-datac0/1/3/4/13/14`) - the FreeDV HF **OFDM** data
  waveforms, for robust HF paths.
- **MS110D App-D** (`ms110d-wn0..6/13`) - MIL-STD-188-110D Appendix D
  narrowband waveforms (`wn` = walsh/narrowband variants).

Only the baseband `fsk*` / `c4fsk*` modes have **no settable centre frequency**:
they run DC-to-Nyquist, so a non-zero `frequency` is rejected rather than
silently ignored. The `afsk` / `bpsk` / `qpsk` families take a centre natively,
and since pdn-soundmodem 0.37 the spec-fixed `freedv-*` / `ms110d-*` families
take one too, by shifting the audio either side of the waveform's native centre
so a band plan can place them anywhere in the passband. Nothing changes on air:
the RF centre still sets interop. In every accepting case, 0 = the mode
convention, otherwise 300-3300 Hz.

### The PSK differential frequency-diversity banks

Every `bpsk300*` mode, and since pdn-soundmodem 0.40.0 every `qpsk*` mode, is a
**differential frequency-diversity bank**, not a single carrier. A bank runs
`2·offsetPairs + 1` stepped decoder branches across the passband and combines
them, which buys robustness on a drifting or selective-fade HF channel. Tune it
with two knobs (both ignored by non-bank modes):

```yaml
transport:
  kind: soundmodem
  device: plughw:1,0
  mode: bpsk300
  offsetPairs: 4        # bank width: 2*pairs+1 branches (0 = a plain single modem;
                        # omit = the mode default: 4, except qpsk3600's 0).
  offsetStepHz: 7.5     # Hz step between branches (omit = the baud-derived default, baud/40).
  pskDetector: differential   # coherent | differential (omit = the catalogue default,
                              # differential for every PSK mode).
```

`qpsk3600` defaults to a **single branch** (`offsetPairs: 0`): it arrives
through FM, where the audio tones land on frequency whatever the RF offset, so
the bank's carrier-offset tolerance buys nothing unless asked for.

`bpsk1200` is deliberately **not** a bank - the node keeps it as the legacy
single-carrier modem (the 1200-baud diversity variant `bpsk1200-multi` is not
exposed, pending over-the-air evidence).

`pskDetector` (`coherent` | `differential`) applies to all the `bpsk*` / `qpsk*`
modes; omit it for the catalogue default, which is differential for every PSK
mode (the NinoTNC off-air corpus retired the old coherent defaults upstream).

### FlexRadio (`flex:`) devices

Set `device` to `flex:<radio>[:slice][@station]` to drive a FlexRadio over DAX
instead of a sound card. For a **headless** slice, add a `flex:` block to tune
it; leave `ptt` empty - the radio keys itself over CAT, so a configured PTT is
rejected. (An attach-mode `@station` flex device and ALSA devices ignore the
`flex:` block.)

```yaml
transport:
  kind: soundmodem
  device: "flex:MyFlex"
  mode: freedv-datac1
  flex:
    frequency: "14.100000"   # slice frequency (MHz, six-decimal Flex form; default 14.100000)
    antenna: ANT1            # RX/TX antenna (default ANT1)
    mode: DIGU              # slice demod mode — a data mode (default DIGU)
    daxChannel: "1"          # the DAX channel the client claims; pick one SmartSDR isn't
                            # using when sharing a box (default 1)
```

`captureRate` does not apply to a `flex:` device - it clocks off the DAX stream.

## An OFDM-FM port

The `ofdm-fm` transport runs the adaptive OFDM-FM station from pdn-soundmodem in
process over one audio device, at a fixed 48 kHz. From this release the OFDM-FM port
uses a new on-air format that does not work with earlier releases, so both ends of a
link must be upgraded together. The station chooses the format,
rate, burst length and window for each link itself, so the port carries only three
settings, plus an optional raw capture block for bench recordings:

```yaml
ports:
  - id: ofdm
    enabled: true
    transport:
      kind: ofdm-fm
      device: default      # ALSA capture+playback device
      # ptt: cm108:/dev/hidraw0:3   # empty = VOX, serial:<dev>[:rts|:dtr], or cm108
      # occupiedBandwidthKhz: 11     # optional cap, see below
      # rawCapture:                  # optional bench recording, see below
      #   path: /var/lib/packetnet/raw
      #   maxBytes: 17179869184
      #   chunkMinutes: 5
```

`rawCapture` records the channel's 48 kHz receive audio continuously as 16-bit mono
`raw-<UTC>.wav` chunks, patching the RIFF sizes every five seconds and pruning oldest
chunks to stay within `maxBytes` (default 4 GiB; `chunkMinutes` default 15). Blocks skipped
while the station transmits are written as silence of the same length (wired to the
channel's keyed-block event), so the WAV stays on one continuous sample clock and sample
positions line up with what the station received. `path` is required when the block is
present. This is for bench runs, where the default budget is hours of disk.

`occupiedBandwidthKhz` is the ITU 99 percent power bandwidth the station's signal
may not exceed, not a channel spacing: 11 on 12.5 kHz channel spacing, 16 on 25 kHz.
Leave it out for no cap. The control panel calls these "Narrow (12.5kHz spacing)" and
"Wide (25kHz spacing)", and adds new ports as narrow. A cap below the narrowest burst the station can send
(about 8.4 kHz) is refused at config load.

The port's `ax25:`, `kiss:`, `profile:`, `compat:` and `link:` blocks are ignored: the stack
runs the modem's own starting values (T1 30 s, T2 1 s, T3 120 s, N2 10, K 1,
N1 256, extended connect, no pre-connect XID), and the per-link settings follow
what the modem reports about each link. A config reseed does not put configured
timings back. Each setting that is set and ignored is named in the log, in the
modem's words (`ofdm-fm vhf: frack ignored, set by the modem`), once per port
start (a restart names them again) and a live edit names only what it adds; the
count is on the port's status as `ignoredSettingsCount`.

The station transmits as the node callsign without its SSID, and identifies in
band every fifteen minutes of activity. The node does not send audible Morse. The
time of the last identification is kept under `ofdm-fm/` in the node's own state
directory (the directory `pdn.db` lives in, usually `/var/lib/packetnet`; one file
per callsign and device), so a node restarted inside the interval does not identify
again. A callsign change restarts the port.

Each link's window and acknowledgement timer follow what the modem reports for it,
and the node logs one line per change (`ofdm-fm vhf: M0LTE-1 to GB7WIN: window 8,
T1 6.4 s`) and one per T1 expiry with the retry count and path state. The port's
status carries one row per link: the rate each way, the window, T1 and path state,
shown on the Ports screen and in `GET /api/v1/ports` as `ofdmFmLinks`. It also
carries the station's loss counters, `audioLostCount` and `burstsDropped` (rising
means the machine is behind the audio), and `ignoredSettingsCount`.

The port also tells the AX.25 stack when the channel is busy or a received burst is still being decoded, and when a burst has finished: the stack holds its timers over the first and acknowledges at the second, so a reply that has begun is never cut short and an acknowledgement does not wait for its own timer. Nothing is set for this.

With a Tait cabled to this machine on the port's `radio:` block (`kind: tait-ccdi`, with `port` or `serial`), the station also takes the radio's own carrier indication. It does not depend on audio levels, and it lets the station use its 100 ms notice time. It reads the CCDI progress messages the node already turns on when it opens the radio, over that same connection: the control port is never opened twice. Until the radio first reports, whenever its control link is down or busy with something else, and when it has said busy for over 60 s without a change, the station falls back to its own detection, and the log says so in one line. When a cabled radio's link comes back after a fault, its progress messages are turned on again. Carrier follows the channel's squelch, not the receive audio. Nothing is set for this.

```yaml
ports:
  - id: ofdm
    transport:
      kind: ofdm-fm
      device: plughw:1,0
      ptt: cm108:/dev/hidraw0
    radio:
      kind: tait-ccdi
      port: /dev/ttyUSB0
```

A head-end-bound radio (`headEndId`, `deviceId`) is not accepted on an `ofdm-fm` port: the port's audio is on this machine, so its radio is too.

The same figures feed NET/ROM. A level 4 circuit whose first hop is this port
keeps its retransmit timeout at or above that link's T1 instead of the fixed five
seconds, and the routing snapshot shows the rate each way beside the neighbour.

## Node-level services

Both services run over their **own dedicated audio device** (independent of any
`ports:` entry), use the same ALSA / `flex:` device model, and are off by
default.

### POCSAG paging

A TCP line server (PAGE / HEARD verbs) that transmits and receives POCSAG pages:

```yaml
paging:
  enabled: true
  device: default        # ALSA device, or flex:<radio>[:slice][@station]
  captureRate: 48000     # ALSA only (a flex: device supplies its own DAX clock)
  bind: 127.0.0.1
  port: 8106             # the paging line server's TCP port
  baud: 1200             # POCSAG baud: 512, 1200 (DAPNET) or 2400
  # invertPolarity: false
  # ptt: serial:/dev/ttyUSB0:rts   # ALSA only; empty = VOX (a flex: device keys itself)
```

### ARDOP virtual TNC

An **ardopcf-compatible** TCP host interface, so an external ARDOP host can drive
this node's sound card / FlexRadio as an ARDOP modem. It exposes the standard
ardopcf two-socket layout: a **command socket** on `port` and a **data socket**
on `port + 1` (defaults **8515** command / **8516** data). BPQ (`DRIVER=ARDOP`),
Pat, and Winlink Express can all connect to it.

```yaml
ardop:
  enabled: true
  device: default        # ALSA device, or flex:<radio>[:slice][@station]
  captureRate: 48000     # ALSA only (a flex: device supplies its own DAX clock)
  bind: 127.0.0.1
  port: 8515             # command socket; the data socket listens on port+1 (8516)
  # ptt: serial:/dev/ttyUSB0:rts   # ALSA only; empty = VOX (a flex: device keys itself)
```

Point your ARDOP host at `127.0.0.1:8515` (host/command) - Pat's ardop connection,
BPQ's `ARDOPPORT`, or Winlink Express's ARDOP TNC session all speak this.

## See also

- `packaging/packetnet.yaml` and the first-run template
  (`NodeConfigTemplate.cs`) - commented copies of every block above.
- `docs/node-api.md` and the `TransportConfig` records - the `SoundModemTransport`, `PagingConfig`, and
  `ArdopConfig` schemas the control API exposes.
