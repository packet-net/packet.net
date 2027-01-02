using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Kiss;
using Packet.Kiss.NinoTnc;
using Packet.Kiss.Serial;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.HeadEnd;
using Packet.Node.Core.Radios;
using M0LTE.Tait.Ccdi;
using Packet.Ax25.Radio.Tait;

namespace Packet.Node.Core.Transports;

/// <summary>
/// The slice-1 <see cref="ITransportFactory"/>: maps each
/// <see cref="TransportConfig"/> arm onto its concrete IAx25Transport.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="SerialKissTransport"/> → <c>KissModemPort</c> over <c>KissSerialModem.Open</c> (plain KISS).</item>
/// <item><see cref="NinoTncTransport"/> → <c>NinoTncSerialPort.Open</c> +
/// <c>SetModeAsync</c>.</item>
/// <item><see cref="KissTcpTransport"/> → <c>KissTcpClient.ConnectAsync</c> - a
/// softmodem / net-sim (the software-RF channel).</item>
/// <item><see cref="AxudpTransport"/> → <c>AxudpFrameTransport</c> over a
/// <c>Packet.Axudp.AxudpSocket</c> (AX.25 frames over UDP - the BPQAXIP tunnel).</item>
/// </list>
/// <para>
/// The closed union means the switch is exhaustive over the known kinds; the
/// default arm throws <see cref="NotSupportedException"/> with a clear message,
/// guarding against a future subtype added without a factory arm.
/// </para>
/// </remarks>
public sealed class TransportFactory : ITransportFactory
{
    /// <summary>A shared default instance (the factory holds no state).</summary>
    public static TransportFactory Instance { get; } = new();

    private readonly ILoggerFactory? loggerFactory;
    private readonly Audio.SoundCardLevelService? levels;
    private readonly Func<string, int, TimeProvider?, KissSerialModem> openSerialKiss;
    private readonly Func<string, int, TimeProvider?, NinoTncSerialPort> openNinoTnc;

    /// <summary>Create a factory whose transports log to nothing.</summary>
    public TransportFactory()
        : this(null)
    {
    }

    /// <summary>Create a factory whose transports that log (multipoint AXUDP) use <paramref name="loggerFactory"/>.</summary>
    public TransportFactory(ILoggerFactory? loggerFactory)
        : this(loggerFactory,
            static (device, baud, time) => KissSerialModem.Open(device, baud, time),
            static (device, baud, time) => NinoTncSerialPort.Open(device, baud, time))
    {
    }

    /// <summary>As <see cref="TransportFactory(ILoggerFactory)"/>, with the sound cards' levels kept by
    /// <paramref name="levels"/>.</summary>
    public TransportFactory(ILoggerFactory? loggerFactory, Audio.SoundCardLevelService? levels)
        : this(loggerFactory)
    {
        this.levels = levels;
    }

    // Test seams (InternalsVisibleTo Packet.Node.Tests): the serial-kiss and nino-tnc arms over the drivers' fake serial lines.
    internal TransportFactory(
        ILoggerFactory? loggerFactory,
        Func<string, int, TimeProvider?, KissSerialModem> openSerialKiss,
        Func<string, int, TimeProvider?, NinoTncSerialPort>? openNinoTnc = null)
    {
        this.loggerFactory = loggerFactory;
        this.openSerialKiss = openSerialKiss ?? throw new ArgumentNullException(nameof(openSerialKiss));
        this.openNinoTnc = openNinoTnc ?? (static (device, baud, time) => NinoTncSerialPort.Open(device, baud, time));
    }

    // Test seam for a nino-tnc test that does not need to replace the serial driver.
    internal TransportFactory(ILoggerFactory? loggerFactory, Func<string, int, TimeProvider?, NinoTncSerialPort> openNinoTnc)
        : this(loggerFactory, static (device, baud, time) => KissSerialModem.Open(device, baud, time), openNinoTnc)
    {
    }

    /// <inheritdoc/>
    public Task<IAx25Transport> CreateAsync(
        TransportConfig transport,
        TimeProvider? timeProvider = null,
        HeadEndDeviceResolver? headEndResolver = null,
        CancellationToken cancellationToken = default)
        => CreateCoreAsync(transport, context: null, timeProvider, headEndResolver, cancellationToken);

    /// <inheritdoc/>
    public Task<IAx25Transport> CreateAsync(
        TransportConfig transport,
        TransportOpenContext context,
        TimeProvider? timeProvider = null,
        HeadEndDeviceResolver? headEndResolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return CreateCoreAsync(transport, context, timeProvider, headEndResolver, cancellationToken);
    }

    private async Task<IAx25Transport> CreateCoreAsync(
        TransportConfig transport,
        TransportOpenContext? context,
        TimeProvider? timeProvider,
        HeadEndDeviceResolver? headEndResolver,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);

        switch (transport)
        {
            case SerialKissTransport s:
                {
                    // Plain serial KISS has no ACKMODE: KissSerialModem is not an ITxCompletionTransport, so the
                    // port is always built plain whatever the port's kiss: block says (no pacing wrapper, T1 from
                    // the write). The driver goes behind the modem host interface and needs the node callsign to
                    // send, so the context carries it.
                    var time = timeProvider ?? TimeProvider.System;
                    KissSerialModem serial = openSerialKiss(s.Device, s.Baud, time);
                    return await KissModemPort.OpenAsync(
                        serial,
                        context?.Callsign,
                        ackMode: false,
                        t1FromTxComplete: false,
                        time,
                        loggerFactory?.CreateLogger<KissModemPort>(),
                        s.DescribeEndpoint()).ConfigureAwait(false);
                }

            case NinoTncTransport n:
                {
                    // Open the driver, set and verify the mode as before, and only then put the KISS modem
                    // host interface over it: the mode bytes always go out before any data frame. The shim
                    // needs the node callsign to send and uses the same ACKMODE rule as kiss-tcp.
                    var time = timeProvider ?? TimeProvider.System;
                    NinoTncSerialPort tnc = openNinoTnc(n.Device, n.Baud, time);
                    try
                    {
                        await tnc.SetModeAsync((byte)n.Mode, persistToFlash: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        await tnc.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                    return await KissModemPort.OpenAsync(
                        tnc,
                        context?.Callsign,
                        context?.AckMode ?? false,
                        context?.T1FromTxComplete ?? false,
                        time,
                        loggerFactory?.CreateLogger<KissModemPort>(),
                        n.DescribeEndpoint()).ConfigureAwait(false);
                }

            case NinoTncTcpTransport nt:
                {
                    // Full-control NinoTNC over a split-station head-end's raw TCP pipe: resolve
                    // (headEndId, deviceId) → host:tcpPort via the inventory, open, then apply the
                    // configured mode - the whole NinoTNC surface (GETVER / mode / GETRSSI / ACKMODE)
                    // works remotely, distinct from the control-less kiss-tcp arm. A NinoTNC's KISS
                    // baud is a fixed 57600 (never changes), so clock the head-end line to it via the
                    // line verb before opening the pipe (#567) - the raw socket cannot carry line rate.
                    var resolver = headEndResolver
                        ?? throw new InvalidOperationException(
                            $"nino-tnc-tcp transport for head-end '{nt.HeadEndId}' device '{nt.DeviceId}' needs a " +
                            "head-end resolver, but none was supplied.");
                    var binding = await resolver.ResolveAsync(nt.HeadEndId, nt.DeviceId, cancellationToken).ConfigureAwait(false);
                    await binding.SetBaud(HeadEndRadioScanner.NinoTncKissBaud, cancellationToken).ConfigureAwait(false);
                    // Default options carry the GETVER keep-alive poll (#580): an RF-quiet channel
                    // generates no bytes, and without the poll the pipe's 5-min read-idle liveness
                    // budget would tear a healthy port down every 5 minutes all night.
                    var time = timeProvider ?? TimeProvider.System;
                    var tnc = await NinoTncSerialPort.OpenTcp(
                        binding.Host, binding.TcpPort, time,
                        options: null, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await tnc.SetModeAsync((byte)nt.Mode, persistToFlash: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        await tnc.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    // Put the KISS modem host interface over the driver only after the mode has been
                    // set and verified: on a head-end re-dial the factory runs again and sets the mode
                    // again before any data frame. The shim needs the node callsign to send and uses
                    // the same ACKMODE rule as kiss-tcp.
                    return await KissModemPort.OpenAsync(
                        tnc,
                        context?.Callsign,
                        context?.AckMode ?? false,
                        context?.T1FromTxComplete ?? false,
                        time,
                        loggerFactory?.CreateLogger<KissModemPort>(),
                        nt.DescribeEndpoint()).ConfigureAwait(false);
                }

            case KissTcpTransport k:
                {
                    // Tuned TCP keepalive turns a half-open drop (peer rebooted with no FIN) into an
                    // end-of-stream so the port self-heals via ReconnectingKissModem instead of
                    // hanging (#464); the read-idle budget is only the fallback where keepalive can't
                    // be armed, so a quiet channel is never redialled for silence (#935). The driver
                    // goes behind the modem host interface; the modem needs the node callsign to send,
                    // so every dial, the re-dials included, is given the context.
                    if (context is not { Callsign.Length: > 0 })
                    {
                        throw new InvalidOperationException(
                            "a kiss-tcp port is built with the node callsign (the modem does not send without one): use the overload that takes a TransportOpenContext.");
                    }

                    var time = timeProvider ?? TimeProvider.System;
                    var client = await KissTcpClient.ConnectAsync(
                        k.Host, k.Port,
                        readIdleTimeout: KissTcpClient.DefaultReadIdleTimeout,
                        timeProvider: timeProvider,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    return await KissModemPort.OpenAsync(
                        client,
                        context.Callsign,
                        context.AckMode,
                        context.T1FromTxComplete,
                        time,
                        loggerFactory?.CreateLogger<KissModemPort>(),
                        k.DescribeEndpoint()).ConfigureAwait(false);
                }

            case AxudpTransport a:
                {
                    // AXUDP is a native IAx25Transport - no KISS, no synthesis, no CSMA/ACKMODE
                    // capabilities (a UDP link has none). Returned directly.
                    var remote = await ResolveAsync(a.Host, a.Port, cancellationToken).ConfigureAwait(false);
                    return new AxudpFrameTransport(remote, a.LocalPort, timeProvider);
                }

            case AxudpMultipointTransport m:
                {
                    // Multipoint AXUDP (the BPQAXIP analog): one socket, many callsign-mapped
                    // peers. Resolve each peer's host (the factory owns DNS) into the already-
                    // resolved endpoint form the transport routes against, then construct the
                    // native IAx25Transport. Validation has already guaranteed unique, valid
                    // callsigns + in-range ports, so the parse below cannot fail.
                    var peers = new List<AxudpMultipointPeerEndpoint>(m.Peers.Count);
                    foreach (var peer in m.Peers)
                    {
                        var endpoint = await ResolveAsync(peer.Host, peer.Port, cancellationToken).ConfigureAwait(false);
                        var call = Callsign.Parse(peer.Call);
                        peers.Add(new AxudpMultipointPeerEndpoint(call, endpoint, peer.Broadcast));
                    }
                    return new AxudpMultipointFrameTransport(peers, m.LocalPort, timeProvider,
                        logger: loggerFactory?.CreateLogger<AxudpMultipointFrameTransport>());
                }

            case SoundModemTransportConfig sm:
                // In-process soundcard modem (pdn-soundmodem engine): native carrier
                // sense, sample-accurate TX-complete, modem-side p-persistent CSMA. OpenAsync
                // resolves the device backend (ALSA, or a flex: FlexRadio slice).
                return await SoundModemFrameTransport.OpenAsync(
                    sm, timeProvider, loggerFactory?.CreateLogger<SoundModemFrameTransport>(), levels, cancellationToken);

            case OfdmFmTransportConfig fm:
                // In-process adaptive OFDM-FM station: the modem owns channel access, so the
                // transport offers no carrier sense and no KISS/CSMA parameters - only the
                // AX.25 frames and a completion at the end of the burst. The station identifies
                // on air, so it is given the node's callsign and states directory before it is
                // constructed (plan-962 A4); without an identity it only listens.
                return await OfdmFmPortTransport.OpenAsync(
                    fm,
                    context?.Callsign,
                    context?.StateDirectory,
                    timeProvider,
                    loggerFactory?.CreateLogger<OfdmFmPortTransport>(),
                    levels,
                    cancellationToken).ConfigureAwait(false);

            case TaitTransparentTransportConfig t:
                {
                    // The radio IS the modem: open it, enter Transparent mode, and frame AX.25
                    // over its FFSK byte pipe with KISS SLIP. Bind by serial (scanned), device
                    // path - same stable-identity resolution as the radio-attach path - or a
                    // split-station head-end device (#585).
                    var opts = new TaitTransparentTransportOptions
                    {
                        CommandBaud = t.Baud,
                        TransparentBaud = t.TransparentBaud,
                        FfskBaud = t.FfskBaud,
                        LeadIn = TimeSpan.FromMilliseconds(t.LeadInMs),
                    };

                    if (t.IsHeadEndBound)
                    {
                        // Head-end branch (#585): resolve (headEndId, deviceId) → host:tcpPort via
                        // the inventory and dial the raw pipe, with setBaud wired to the head-end's
                        // POST /ports/{id}/line verb. That callback carries BOTH the open-time
                        // clock to the CONFIGURED CCDI command baud (#576's configured-baud
                        // convention - a restarted head-end's bridge reopens at its default, so
                        // the inventory's current rate must not be trusted) AND the
                        // Command↔Transparent runtime re-clock (tait-transparent is the only
                        // runtime SetBaudRate caller; the raw socket cannot carry line rate).
                        var resolver = headEndResolver
                            ?? throw new InvalidOperationException(
                                $"tait-transparent transport for head-end '{t.HeadEndId}' device '{t.DeviceId}' " +
                                "needs a head-end resolver, but none was supplied.");
                        var binding = await resolver.ResolveAsync(t.HeadEndId, t.DeviceId, cancellationToken).ConfigureAwait(false);
                        return await TaitTransparentTransport.OpenTcpAsync(
                            binding.Host, binding.TcpPort, binding.SetBaud,
                            opts, timeProvider, cancellationToken).ConfigureAwait(false);
                    }

                    var device = await ResolveTaitTransparentDeviceAsync(t, cancellationToken).ConfigureAwait(false);
                    return await TaitTransparentTransport
                        .OpenAsync(device, opts, timeProvider, cancellationToken).ConfigureAwait(false);
                }

            default:
                throw new NotSupportedException(
                    $"transport kind '{transport.Kind}' has no IAx25Transport implementation in this build.");
        }
    }

    /// <summary>
    /// Resolve a tait-transparent transport's config to the device path to open: a
    /// <c>device</c>-bound radio resolves to itself; a <c>serial</c>-bound radio is located by
    /// scanning candidate ports (at the configured command baud) for the CCDI serial number
    /// (shared with the radio-attach path via <see cref="RadioSerialResolver"/>), so a
    /// re-enumerated <c>/dev/ttyUSB*</c> still resolves to the right physical radio. A serial with
    /// no plugged-in match throws - the port supervisor logs it and the port stays down, exactly
    /// like any other transport open failure.
    /// </summary>
    private static async Task<string> ResolveTaitTransparentDeviceAsync(
        TaitTransparentTransportConfig t, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(t.Serial))
        {
            return t.Device;
        }

        var match = await TaitEndpointResolver
            .FindBySerialAsync(TransportKinds.TaitTransparent, t.Serial, t.Baud, cancellationToken)
            .ConfigureAwait(false);
        return match.Port;
    }

    // Resolve a host:port to an IPEndPoint. A literal IP short-circuits DNS;
    // a name resolves to its first address (IPv4 preferred for AXUDP, which is
    // overwhelmingly v4 in the field). Throws if the name doesn't resolve.
    private static async Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return new IPEndPoint(literal, port);
        }

        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var address =
            Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? (addresses.Length > 0 ? addresses[0] : null)
            ?? throw new SocketException((int)SocketError.HostNotFound);
        return new IPEndPoint(address, port);
    }
}
