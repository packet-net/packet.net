The node can now run an OFDM-FM radio port by itself. A new `ofdm-fm` port kind hosts pdn-soundmodem's adaptive OFDM-FM station inside the node process: no separate modem program, no KISS link in between. This was proven on the bench with two nodes on two Tait radios, moving 50 kB at 8.5 and 5.8 kbit/s (one rate each way) with no audio lost.

### New

- **`ofdm-fm` port kind** (plan-962). Three settings: `device` (the sound card), `ptt`, and an optional `occupiedBandwidthKhz` cap (refused below about 8.4 kHz, the narrowest burst the station can send). Everything else comes from the modem. The port transmits as the node callsign without its SSID, identifies in band every fifteen minutes of activity, sends no audible Morse, and does its own channel access, so there is no carrier-sense gate and no KISS setting. It can be authored in `packetnet.yaml` or on the Ports screen. Setup is in [`docs/soundmodem.md`](https://github.com/packet-net/packet.net/blob/main/docs/soundmodem.md).
- **Window and T1 per link, from the modem.** Each link on an `ofdm-fm` port gets its window and T1 from the rate the modem reports for that link, retuned as the rate changes. A slow burst is not retransmitted over. The `ax25:`, `kiss:`, `profile:`, `compat:` and `link:` blocks do not apply to the port; each setting that is set and ignored is named once in the log per port start (`ofdm-fm vhf: frack ignored, set by the modem`), a restart names them again, and a live edit names only what it adds.
- **Status per link.** The Ports screen and the status API show, for every link on an `ofdm-fm` port, the rate each way, the window and T1 in force and the path state, plus the station's lost-audio and dropped-burst counters and a count of ignored settings. The log carries one line per retune and one per T1 expiry.
- **NET/ROM follows the link.** A NET/ROM circuit whose first hop is an `ofdm-fm` port keeps its level 4 retransmit timer above that neighbour's T1, retimed when the rate changes, instead of the fixed five seconds. The routing view shows the rate each way per neighbour. Other ports are unchanged.

### Changed

- **pdn-soundmodem 0.43.0 to 0.111.1** is built into the node. Besides the OFDM-FM station this carries the many modem changes since 0.43.0; read pdn-soundmodem's own releases if you run a modem port.
- **`Packet.Aprs` is now its own package**, built and released from `packet-net/aprs-cs` (1.0.1), no longer from this repository. The node behaves the same.
- A dial waits on the listener's own clock rather than the wall clock (#979).
- Security package updates, Fido2.AspNet 4.3.3 and a daily same-major package upgrade job.
- The release job now fails if a package bundles an out-of-date .NET runtime.

### For library users

`lib-v0.55.0` carries a binary-breaking change to `Packet.NetRom`: `NetRomNeighbour` gained positional parameters for the rate each way (source-compatible once recompiled), and `NetRomCircuit` gained `RetransmitTimeout`. Recompile anything that builds against it. `Packet.Aprs` is no longer in this release; take it from NuGet at 1.0.1 from its own repository.
