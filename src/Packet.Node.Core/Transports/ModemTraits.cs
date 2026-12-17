using Packet.Node.Core.Configuration;

namespace Packet.Node.Core.Transports;

/// <summary>What the node knows about a kind of modem from its configuration alone, before any transport is open.</summary>
internal static class ModemTraits
{
    /// <summary>
    /// True when the modem owns the link settings of its port: the operator's <c>ax25:</c>, <c>profile:</c>, <c>link:</c> and <c>kiss:</c> blocks are ignored and the modem's own session
    /// parameters, dial policy and channel access apply. True for an ofdm-fm port.
    /// </summary>
    public static bool OwnsLinkSettings(TransportConfig transport) => transport is OfdmFmTransportConfig;
}
