using Packet.Ax25.Transport;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.HeadEnd;

namespace Packet.Node.Core.Transports;

/// <summary>
/// Builds a live <see cref="IAx25Transport"/> from a <see cref="TransportConfig"/>.
/// The seam between config and hardware/network: the port supervisor calls this
/// to bring a port up, and only this class knows how each transport kind maps
/// onto a concrete transport.
/// </summary>
public interface ITransportFactory
{
    /// <summary>
    /// Open the transport described by <paramref name="transport"/>. For serial
    /// transports this opens the port; for KISS-TCP it dials the endpoint; for a
    /// NinoTNC it opens the port and applies the configured mode. Every transport
    /// kind - the KISS-speaking ones and AXUDP alike - implements
    /// <see cref="IAx25Transport"/> natively, so the factory uniformly returns
    /// <see cref="IAx25Transport"/>.
    /// </summary>
    /// <param name="transport">The transport to open.</param>
    /// <param name="timeProvider">
    /// Clock for any transport-internal timers (e.g. the KISS-TCP read-idle
    /// liveness timeout - #464) and inbound-frame timestamping. Null uses the system
    /// clock; the port supervisor threads its own clock through so component tests
    /// stay deterministic.
    /// </param>
    /// <param name="headEndResolver">Resolves a <c>nino-tnc-tcp</c> transport's
    /// <c>(headEndId, deviceId)</c> to the head-end's raw TCP pipe (split-station topology).
    /// Required for a head-end transport; null (or a local/kiss-tcp/AXUDP transport) ignores it.</param>
    /// <param name="cancellationToken">Cancels the open/connect.</param>
    /// <exception cref="NotSupportedException">If the transport kind has no
    /// implementation in this build.</exception>
    Task<IAx25Transport> CreateAsync(
        TransportConfig transport,
        TimeProvider? timeProvider = null,
        HeadEndDeviceResolver? headEndResolver = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Open the transport with the node identity it must know at construction. Only a port whose
    /// modem identifies itself needs this: an <c>ofdm-fm</c> station is given the node's
    /// transmitter callsign at bring-up and keeps its identification note under
    /// <see cref="TransportOpenContext.StateDirectory"/>; a <c>kiss-tcp</c> port is given the
    /// callsign its modem sends with and its ACKMODE choices, and is refused without one; a
    /// <c>serial-kiss</c> port is given the callsign its modem sends with (plain KISS); a
    /// <c>nino-tnc</c> or <c>nino-tnc-tcp</c> port is given the callsign its modem sends with and
    /// its ACKMODE choices. Other kinds ignore the context, so the default implementation forwards
    /// to the overload above.
    /// </summary>
    /// <param name="transport">The transport to open.</param>
    /// <param name="context">The node identity and states directory.</param>
    /// <param name="timeProvider">Clock for transport-internal timers and frame times.</param>
    /// <param name="headEndResolver">Resolves a head-end-bound transport's pipe.</param>
    /// <param name="cancellationToken">Cancels the open/connect.</param>
    Task<IAx25Transport> CreateAsync(
        TransportConfig transport,
        TransportOpenContext context,
        TimeProvider? timeProvider = null,
        HeadEndDeviceResolver? headEndResolver = null,
        CancellationToken cancellationToken = default)
        => CreateAsync(transport, timeProvider, headEndResolver, cancellationToken);
}

/// <summary>
/// What a transport that identifies on air or sends through a modem needs to know before it is
/// constructed: the node's callsign without its SSID (the transmitter identifier is the licence
/// callsign, not an address), the writable state directory the identification note lives under,
/// and, for a kiss-tcp, nino-tnc or nino-tnc-tcp port, the port's resolved ACKMODE choices.
/// </summary>
/// <param name="Callsign">The node callsign, base only (for example <c>M0LTE</c>).</param>
/// <param name="StateDirectory">The node's writable state directory (for example
/// <c>/var/lib/packetnet</c>).</param>
/// <param name="AckMode">The port's resolved <c>kiss.ackMode</c>. Read by a <c>kiss-tcp</c>, <c>nino-tnc</c> or <c>nino-tnc-tcp</c> port.</param>
/// <param name="T1FromTxComplete">The port's resolved <c>kiss.t1FromTxComplete</c>. Read by a <c>kiss-tcp</c>, <c>nino-tnc</c> or <c>nino-tnc-tcp</c> port.</param>
public sealed record TransportOpenContext(
    string Callsign, string StateDirectory, bool AckMode = false, bool T1FromTxComplete = false);
