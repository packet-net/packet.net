using Microsoft.Extensions.Logging;
using M0LTE.Rig;
using M0LTE.Tait.Ccdi;
using Packet.Node.Core.Radios;
using Packet.SoundModem.CarrierSense;

namespace Packet.Node.Core.Transports;

/// <summary>
/// An <c>ofdm-fm</c> port's carrier indication from its radio (#1103): the channel's busy source,
/// which the station reads once per receive block and passes on with <c>SetExternalBusy</c> each
/// time the answer changes.
/// </summary>
/// <remarks>
/// <para><b>It borrows the port's radio.</b> The port supervisor opens the radio's control channel
/// once, enables its progress messages once (<c>f041</c>, in the radio factory) and hands the open
/// radio here with <see cref="Attach"/>. This class sends nothing to the radio and never opens a
/// port: a Tait control port allows one opener, and the port's radio is it. A head-end radio is
/// the reconnect facade, so the reading follows whichever driver is live.</para>
/// <para><b>It fails open.</b> <see cref="Busy"/> is null, so the station falls back to its own
/// detection, while no radio is attached, before the radio has reported carrier at all (progress
/// messages not confirmed), while its link is down or faulted, and while something else has the
/// control port out of command mode (a CCR or Transparent session). A programming run stops the
/// whole port, which detaches this before the radio is closed; the restarted port attaches the
/// reopened radio to a new one.</para>
/// <para><b>Threads.</b> <see cref="Busy"/> is read on the receive thread inside the station's
/// lock, and by the channel's diagnostics. It reads state the driver already holds (no serial
/// I/O) and logs only on a change between known and unknown, one line each.</para>
/// </remarks>
internal sealed partial class RadioCarrierFeed : IChannelBusySource
{
    private const int Waiting = 0;
    private const int Known = 1;
    private const int Lost = 2;

    private readonly string _endpoint;
    private readonly ILogger? _logger;
    private IRadioControl? _radio;
    private int _state;

    /// <summary>A feed with no radio attached: no opinion until <see cref="Attach"/>.</summary>
    /// <param name="endpoint">The port's label in log lines, e.g. <c>ofdm-fm:default</c>.</param>
    /// <param name="logger">Where the changes are said. Null: nowhere.</param>
    public RadioCarrierFeed(string endpoint, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _endpoint = endpoint;
        _logger = logger;
    }

    /// <inheritdoc/>
    public bool? Busy
    {
        get
        {
            IRadioControl? radio = Volatile.Read(ref _radio);
            if (radio is null)
            {
                return null;
            }

            bool? busy = Read(radio);
            Note(busy is not null);
            return busy;
        }
    }

    /// <summary>True while a radio is attached.</summary>
    internal bool Attached => Volatile.Read(ref _radio) is not null;

    /// <summary>
    /// Reads carrier from <paramref name="radio"/>, an open radio the caller owns and keeps open
    /// until <see cref="Detach"/>. A radio that reports no carrier is not attached and the reason
    /// is logged.
    /// </summary>
    public void Attach(IRadioControl radio)
    {
        ArgumentNullException.ThrowIfNull(radio);
        if (!radio.Capabilities.HasFlag(RadioCapabilities.CarrierSense))
        {
            Unavailable("the radio reports no carrier");
            return;
        }

        Volatile.Write(ref _state, Waiting);
        Volatile.Write(ref _radio, radio);
    }

    /// <summary>Says once why there is no radio carrier for this port. Nothing is attached.</summary>
    public void Unavailable(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (_logger is not null)
        {
            LogUnavailable(_logger, _endpoint, reason);
        }
    }

    /// <summary>Stops reading the radio: from here <see cref="Busy"/> is null. Call before the
    /// radio is closed.</summary>
    public void Detach() => Volatile.Write(ref _radio, null);

    /// <summary>
    /// The radio's carrier as the station should take it: the driver's latched state, or null when
    /// the driver does not know or the control port is not in CCDI command mode or is faulted.
    /// </summary>
    internal static bool? Read(IRadioControl radio)
    {
        if (RadioControls.Live(radio) is TaitCcdiRadio tait
            && (tait.Mode != TaitProtocolMode.Command || tait.ConnectionState == TaitConnectionState.Faulted))
        {
            return null;
        }

        return radio.ChannelBusy;
    }

    private void Note(bool known)
    {
        if (known)
        {
            if (Interlocked.Exchange(ref _state, Known) != Known && _logger is not null)
            {
                LogFromRadio(_logger, _endpoint);
            }

            return;
        }

        if (Interlocked.CompareExchange(ref _state, Lost, Known) == Known && _logger is not null)
        {
            LogLost(_logger, _endpoint);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Endpoint}: carrier from the radio")]
    private static partial void LogFromRadio(ILogger logger, string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Endpoint}: radio carrier lost, using the station's own detection")]
    private static partial void LogLost(ILogger logger, string endpoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Endpoint}: no radio carrier ({Reason}), using the station's own detection")]
    private static partial void LogUnavailable(ILogger logger, string endpoint, string reason);
}
