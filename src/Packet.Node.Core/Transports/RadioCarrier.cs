using Microsoft.Extensions.Logging;
using M0LTE.Rig;
using M0LTE.Tait.Ccdi;
using Packet.Node.Core.Radios;
using Packet.SoundModem.CarrierSense;

namespace Packet.Node.Core.Transports;

/// <summary>
/// An <c>ofdm-fm</c> port's carrier indication from its radio (#1103): the channel's busy source,
/// which the station reads once per receive block and passes on with <c>SetExternalBusy</c> each
/// time the answer changes. The class name is what the channel's diagnostics call the source.
/// </summary>
/// <remarks>
/// <para><b>It borrows the port's radio.</b> The port supervisor opens the radio's control channel
/// once, enables its progress messages (<c>f041</c>, in the radio factory) and hands the open radio
/// here with <see cref="Attach"/>. This class never opens a port and never resets the radio. A
/// head-end radio is the reconnect facade, so the reading follows whichever driver is live, and a
/// reopen goes through the factory, which enables progress messages again.</para>
/// <para><b>It fails open.</b> <see cref="Busy"/> is null, so the station falls back to its own
/// detection, while no radio is attached, before the radio has reported carrier at all (progress
/// messages not confirmed), while its link is down or faulted, while something else has the
/// control port out of command mode (a CCR or Transparent session), and while a busy has held for
/// longer than <see cref="BusyBound"/> with no change: a lost not-busy line, a radio that reset
/// and forgot its progress messages, or a squelch held open would otherwise keep the station off
/// the air for good. The radio is trusted again at its next change. A programming run stops the
/// whole port, which detaches this before the radio is closed; the restarted port attaches the
/// reopened radio to a new one.</para>
/// <para><b>A healed link.</b> When a cabled Tait's link comes back from faulted (it stopped
/// answering, for instance while it was power cycled), the radio may have lost its progress
/// messages, so <c>f041</c> is sent once more for that recovery. Nothing here repeats it.</para>
/// <para><b>Threads.</b> <see cref="Busy"/> is read on the receive thread inside the station's
/// lock, and by the channel's diagnostics. It reads state the driver already holds (no serial
/// I/O) and logs only on a change, one line each.</para>
/// </remarks>
internal sealed partial class RadioCarrier : IChannelBusySource
{
    /// <summary>
    /// The longest a busy from the radio is believed without a change: 60 s, the bound the station
    /// puts on its own audio-quieting busy (<c>Station.CarrierSenseBound</c> in M0LTE.OfdmFm 0.8.3,
    /// internal there): longer than the longest legitimate carrier, an 11.5 s burst or a 25.5 s
    /// announced Morse tail.
    /// </summary>
    internal static readonly TimeSpan BusyBound = TimeSpan.FromSeconds(60);

    private const int Waiting = 0;
    private const int Known = 1;
    private const int Lost = 2;

    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly Lock _gate = new();
    private string _port = "ofdm-fm";
    private IRadioControl? _radio;
    private TaitCcdiRadio? _cabled;
    private long _lastChangeTicks;
    private int _state;
    private int _stuck;
    private int _faulted;

    /// <summary>A source with no radio attached: no opinion until <see cref="Attach"/>.</summary>
    /// <param name="time">The clock the busy bound runs on. Null: the system's.</param>
    /// <param name="logger">Where the changes are said. Null: nowhere.</param>
    public RadioCarrier(TimeProvider? time, ILogger? logger)
    {
        _time = time ?? TimeProvider.System;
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
            if (busy == true && _time.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastChangeTicks) > BusyBound.Ticks)
            {
                if (Interlocked.CompareExchange(ref _stuck, 1, 0) == 0 && _logger is not null)
                {
                    LogStuck(_logger, _port, (int)BusyBound.TotalSeconds);
                }

                return null;
            }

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
    /// <param name="radio">The port's open radio.</param>
    /// <param name="port">The port as log lines name it, e.g. <c>ofdm-fm vhf</c>.</param>
    public void Attach(IRadioControl radio, string port)
    {
        ArgumentNullException.ThrowIfNull(radio);
        ArgumentNullException.ThrowIfNull(port);
        if (!radio.Capabilities.HasFlag(RadioCapabilities.CarrierSense))
        {
            Unavailable("the radio reports no carrier", port);
            return;
        }

        lock (_gate)
        {
            DetachLocked();
            _port = port;
            Volatile.Write(ref _state, Waiting);
            Volatile.Write(ref _stuck, 0);
            Volatile.Write(ref _faulted, 0);
            Interlocked.Exchange(ref _lastChangeTicks, _time.GetUtcNow().UtcTicks);
            radio.CarrierSenseChanged += OnChange;
            if (radio is TaitCcdiRadio cabled)
            {
                cabled.ConnectionStateChanged += OnConnectionState;
                _cabled = cabled;
            }

            Volatile.Write(ref _radio, radio);
        }
    }

    /// <summary>Says once why there is no radio carrier for this port. Nothing is attached.</summary>
    public void Unavailable(string reason, string port)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentNullException.ThrowIfNull(port);
        if (_logger is not null)
        {
            LogUnavailable(_logger, port, reason);
        }
    }

    /// <summary>Stops reading the radio: from here <see cref="Busy"/> is null. Call before the
    /// radio is closed.</summary>
    public void Detach()
    {
        lock (_gate)
        {
            DetachLocked();
        }
    }

    private void DetachLocked()
    {
        if (Volatile.Read(ref _radio) is { } radio)
        {
            radio.CarrierSenseChanged -= OnChange;
        }

        if (_cabled is { } cabled)
        {
            cabled.ConnectionStateChanged -= OnConnectionState;
            _cabled = null;
        }

        Volatile.Write(ref _radio, null);
    }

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

    // Raised on the driver's read pump: note the time and return.
    private void OnChange(object? sender, CarrierSenseChange change)
    {
        Interlocked.Exchange(ref _lastChangeTicks, _time.GetUtcNow().UtcTicks);
        Volatile.Write(ref _stuck, 0);
    }

    // Raised on the driver's pump or watchdog, only on a change of state: never block here.
    private void OnConnectionState(object? sender, TaitConnectionState state)
    {
        if (state == TaitConnectionState.Faulted)
        {
            Volatile.Write(ref _faulted, 1);
            return;
        }

        if (Interlocked.Exchange(ref _faulted, 0) == 1 && sender is TaitCcdiRadio radio)
        {
            _ = EnableProgressAsync(radio);
        }
    }

    private async Task EnableProgressAsync(TaitCcdiRadio radio)
    {
        try
        {
            await radio.SetProgressMessagesAsync(true).ConfigureAwait(false);
            if (_logger is not null)
            {
                LogProgressAgain(_logger, _port);
            }
        }
        catch (Exception ex) when (ex is TaitCcdiException or TimeoutException or IOException
            or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            if (_logger is not null)
            {
                LogProgressFailed(_logger, _port, ex.Message);
            }
        }
    }

    private void Note(bool known)
    {
        if (known)
        {
            if (Interlocked.Exchange(ref _state, Known) != Known && _logger is not null)
            {
                LogFromRadio(_logger, _port);
            }

            return;
        }

        if (Interlocked.CompareExchange(ref _state, Lost, Known) == Known && _logger is not null)
        {
            LogLost(_logger, _port);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Port}: carrier from the radio")]
    private static partial void LogFromRadio(ILogger logger, string port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Port}: radio carrier lost, using the station's own detection")]
    private static partial void LogLost(ILogger logger, string port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Port}: radio busy for over {Seconds} s, using the station's own detection until it changes")]
    private static partial void LogStuck(ILogger logger, string port, int seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Port}: radio link back, progress messages on again")]
    private static partial void LogProgressAgain(ILogger logger, string port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Port}: radio link back, progress messages not enabled: {Error}")]
    private static partial void LogProgressFailed(ILogger logger, string port, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Port}: no radio carrier ({Reason}), using the station's own detection")]
    private static partial void LogUnavailable(ILogger logger, string port, string reason);
}
