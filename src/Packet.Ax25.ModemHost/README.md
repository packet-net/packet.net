# Packet.Ax25.ModemHost

AX.25 over the [Packet.ModemHost](https://github.com/packet-net/modem-host) interface, for any modem that speaks it. It depends on Packet.Ax25 and Packet.ModemHost only, so it pulls in no modem library. Part of [Packet.NET](https://github.com/packet-net/packet.net), a .NET amateur-radio / AX.25 packet stack.

Today it holds `Ax25Hops`: which station a frame was heard from, which station it is for next, whether a UI frame is for everyone and whether a frame is expedited.
