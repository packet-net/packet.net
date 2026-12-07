`ofdm-fm` ports now keep the AX.25 timers honest on a shared channel. While the channel is busy, or a received burst is still being decoded, the node holds its retry timers, so a reply that has begun is never cut short by a timer; and as soon as a burst has finished it sends its acknowledgement, instead of waiting for the acknowledgement timer to run out. No setting is involved. This needs pdn-soundmodem 0.112.0, which this release builds in.

### New

- **Timers held while the channel is busy.** On an `ofdm-fm` port the retry timer (T1), the idle-link timer (T3) and the connect timer are held while the modem reports the channel busy or a burst still being decoded, and resume when it is clear. T1 also stays held while its own frame is waiting in the modem for the air, and starts from the moment the frame has left. The acknowledgement timer (T2) is never held. A burst that never finishes in the stack releases the hold after 15 seconds and the node logs one line (`ofdm-fm:<device>: ... not finished ...`).
- **Acknowledge when the burst has finished.** The node sends its acknowledgement as soon as the modem says the burst that carried the frames has finished, for every link on the port, rather than when the acknowledgement timer expires. The timer stays as the backstop. A link with data of its own to send still sends that first.
- **The radio wrappers keep these.** A port with an RSSI radio, or any port whose transport reports transmit completion, now keeps the transport's timer-hold and acknowledgement signals through the node's RSSI and per-frame radio wrappers. One behaviour change elsewhere: a KISS or NinoTNC port with `t1FromTxComplete` set that also has an RSSI radio now honours that option, as it already did without a radio.

### Changed

- **pdn-soundmodem 0.111.1 to 0.112.0** is built into the node. It carries the link-advisor support above.
- The `ofdm-fm` log lines for a refused frame and the released hold name the port once (`ofdm-fm:hw:1: refused a frame: ...`).

### For library users

`lib-v0.56.0` adds an optional `ILinkAdvisor` facet to `Packet.Ax25.Transport.Abstractions` (busy level, burst-finished signal, per-peer advice), `TxCompletion.ReplyWaitUpper`, `ITimerScheduler.SetHeld`, and the listener behaviour above for a transport that has the facet. A transport without it behaves exactly as before. `Packet.Ax25.Radio` gains `RssiTaggingTransport.Wrap`, which forwards the facets the inner transport has; the constructor still builds a wrapper that forwards neither.
