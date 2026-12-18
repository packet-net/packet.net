# Packet.Ax25.OfdmFm

The OFDM-FM link tuning for modem hosts: it sets an AX.25 session window and acknowledgement timer from the link state a modem measures, and only for a modem that states `Adaptive`, `ReplyWait` and `ExactTransmitted` (`OfdmFmLinkTuning.TryCreate` returns null for any other). A configured link state is never taken as a measurement. It also carries `T1ExpiryFacts`, the facts a host writes its own T1 expiry line from.

The frame port, the AX.25 transport and the header questions live in `Packet.Ax25.ModemHost`. Part of [Packet.NET](https://github.com/packet-net/packet.net), a .NET amateur-radio / AX.25 packet stack.
