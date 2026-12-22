using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Channel;

namespace Packet.Node.Core.Transports;

/// <summary>A key-up asked for after the guard released the PTT.</summary>
internal sealed class PttReleasedException : InvalidOperationException
{
    public PttReleasedException()
        : base("the PTT is released; no key-up until the port restarts")
    {
    }
}

/// <summary>
/// The transmit safety of a sound-card device (packet-net/packet.net#1112 and #1113): the PTT the
/// channel is handed, the limit on one key-up, and the latch a fault is reported through.
/// </summary>
/// <remarks>
/// <para><b>Fault.</b> A failed receive pump, a transmit loop that ended on its own, a PTT that will
/// not unkey and a key-up past its limit all come here. The PTT is released, no later key-up is
/// accepted, and <see cref="Faulted"/> is cancelled once, on the thread pool, for the owner to act
/// on.</para>
/// <para><b>Key-up limit.</b> A timer armed at key and disarmed only once an unkey has succeeded. It
/// does not depend on the thread writing audio, so a write that never returns cannot hold the radio
/// keyed. An unkey that throws is retried on the timer.</para>
/// </remarks>
[SuppressMessage("Design", "CA1001", Justification = "The token source holds no timer or handle, and owners read Faulted after the device is closed.")]
internal sealed partial class SoundModemTransmitGuard : IPttControl
{
    /// <summary>The longest key-up of an <c>ofdm-fm</c> port. The modem host refuses a burst over
    /// this, and the node sends no Morse.</summary>
    internal static readonly TimeSpan OfdmFmKeyUpLimit = TimeSpan.FromSeconds(30);

    /// <summary>The longest key-up of any other sound-card user. One key-up carries every frame
    /// queued, so a full mod-128 window at 300 baud runs to minutes; this is well over that.</summary>
    internal static readonly TimeSpan DefaultKeyUpLimit = TimeSpan.FromMinutes(10);

    /// <summary>The gap between attempts at an unkey that threw.</summary>
    internal static readonly TimeSpan UnkeyRetryInterval = TimeSpan.FromSeconds(1);

    /// <summary>How many times in a row an unkey is attempted before it is left.</summary>
    internal const int UnkeyAttempts = 5;

    /// <summary>How long stopping waits for the transmit loop once the PTT is released.</summary>
    internal static readonly TimeSpan TransmitterStopWait = TimeSpan.FromSeconds(3);

    private readonly IPttControl _inner;
    private readonly TimeProvider _time;
    private readonly TimeSpan _limit;
    private readonly ILogger? _logger;
    private readonly string _endpoint;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _faulted = new();
    private ITimer? _timer;
    private long _generation;
    private int _failedUnkeys;
    private bool _released;
    private bool _closed;
    private volatile string? _reason;

    public SoundModemTransmitGuard(
        IPttControl inner, TimeProvider? time, TimeSpan limit, ILogger? logger, string endpoint)
    {
        _inner = inner;
        _time = time ?? TimeProvider.System;
        _limit = limit;
        _logger = logger;
        _endpoint = endpoint;
    }

    /// <summary>Cancelled when the device has faulted. It stays cancelled.</summary>
    public CancellationToken Faulted => _faulted.Token;

    /// <summary>What failed, once <see cref="Faulted"/> is cancelled.</summary>
    public string? FaultReason => _reason;

    /// <inheritdoc />
    public void Key()
    {
        lock (_gate)
        {
            if (_released)
            {
                throw new PttReleasedException();
            }

            _inner.Key();
            Arm(_limit, Expire);
        }
    }

    /// <inheritdoc />
    public void Unkey()
    {
        lock (_gate)
        {
            try
            {
                _inner.Unkey();
                Unkeyed();
            }
            catch (Exception ex)
            {
                UnkeyFailed(ex);
                Latch($"PTT did not unkey ({ex.Message})");
                throw;
            }
        }
    }

    /// <summary>Refuses every later key-up and unkeys now. Never throws; a failed unkey is
    /// retried.</summary>
    public void Release()
    {
        lock (_gate)
        {
            _released = true;
            TryUnkey();
        }
    }

    /// <summary>Releases the PTT and reports the fault. Only the first reason is kept.</summary>
    public void Fault(string reason)
    {
        lock (_gate)
        {
            if (_reason is not null || _closed)
            {
                return;
            }

            Release();
            Latch(reason);
        }
    }

    /// <summary>Faults the device if the transmit loop ends while nothing asked it to.</summary>
    public async Task WatchAsync(Task transmitter, CancellationToken stopping)
    {
        try
        {
            await transmitter.ConfigureAwait(false);
            if (!stopping.IsCancellationRequested)
            {
                Fault("transmit stopped");
            }
        }
        catch (Exception ex)
        {
            if (!stopping.IsCancellationRequested)
            {
                Fault($"transmit failed ({ex.Message})");
            }
        }
    }

    /// <summary>Releases the PTT, then waits for the cancelled transmit loop for at most
    /// <see cref="TransmitterStopWait"/>. False when it is still running: it is stuck in the audio
    /// device.</summary>
    public async Task<bool> StopTransmitterAsync(Task? transmitter)
    {
        Release();
        if (transmitter is null)
        {
            return true;
        }

        try
        {
            await transmitter.WaitAsync(TransmitterStopWait, _time).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!transmitter.IsCompleted)
        {
            if (_logger is not null)
            {
                LogStuck(_logger, _endpoint);
            }

            return false;
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogTransmitterEnded(_logger, ex, _endpoint);
            }
        }

        return true;
    }

    /// <summary>Stops the timers, with a last attempt at an unkey still owed. Called before the
    /// PTT device is disposed.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_failedUnkeys > 0)
            {
                TryUnkey();
            }

            _closed = true;
            Disarm();
        }
    }

    private void Latch(string reason)
    {
        if (_reason is not null || _closed)
        {
            return;
        }

        _released = true;
        _reason = reason;
        _ = _faulted.CancelAsync();
    }

    private void TryUnkey()
    {
        try
        {
            _inner.Unkey();
            Unkeyed();
        }
        catch (Exception ex)
        {
            UnkeyFailed(ex);
        }
    }

    private void Unkeyed()
    {
        _failedUnkeys = 0;
        Disarm();
    }

    private void UnkeyFailed(Exception ex)
    {
        _released = true;
        if (++_failedUnkeys < UnkeyAttempts && !_closed)
        {
            Arm(UnkeyRetryInterval, Retry);
            return;
        }

        Disarm();
        if (_logger is not null)
        {
            LogStillKeyed(_logger, _endpoint, ex.Message);
        }
    }

    private void Arm(TimeSpan due, Action<long> elapsed)
    {
        Disarm();
        long generation = _generation;
        _timer = _time.CreateTimer(_ => elapsed(generation), null, due, Timeout.InfiniteTimeSpan);
    }

    private void Disarm()
    {
        _generation++;
        _timer?.Dispose();
        _timer = null;
    }

    private void Expire(long generation)
    {
        lock (_gate)
        {
            if (generation == _generation)
            {
                Fault($"keyed for more than {_limit.TotalSeconds:0} s");
            }
        }
    }

    private void Retry(long generation)
    {
        lock (_gate)
        {
            if (generation == _generation)
            {
                TryUnkey();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Endpoint}: PTT will not unkey ({Reason}); check the radio")]
    private static partial void LogStillKeyed(ILogger logger, string endpoint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Endpoint}: audio output is stuck; PTT released, leaving the output open until it returns")]
    private static partial void LogStuck(ILogger logger, string endpoint);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Endpoint}: transmit loop had ended with an error")]
    private static partial void LogTransmitterEnded(ILogger logger, Exception ex, string endpoint);
}
