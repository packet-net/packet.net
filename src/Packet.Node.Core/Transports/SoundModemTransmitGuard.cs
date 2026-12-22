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
/// keyed. An unkey that throws is retried on the timer, and the PTT device stays open until that
/// succeeds or the attempts run out, even when the owner is closing.</para>
/// <para><b>A key that hangs.</b> The device's <c>Key</c> is called outside the lock, so a slow one
/// (Flex arbitration) does not hold up a stop. A release asked for meanwhile is carried out by the
/// keying thread when the call returns.</para>
/// </remarks>
[SuppressMessage("Design", "CA1001", Justification = "The token source holds no timer or handle, and owners read Faulted after the device is closed.")]
internal sealed partial class SoundModemTransmitGuard : IPttControl
{
    /// <summary>The longest key-up of an <c>ofdm-fm</c> port. The modem host refuses a burst over
    /// 30 s and the node sends no Morse; the extra 5 s covers the output drain, which this timer
    /// also covers.</summary>
    internal static readonly TimeSpan OfdmFmKeyUpLimit = TimeSpan.FromSeconds(35);

    /// <summary>The longest key-up of any other sound-card user. One key-up carries every frame
    /// queued: a full mod-128 window of 127 frames of about 276 bytes at 300 baud is
    /// 127 x 276 x 8 / 300, about 935 s. This is 1200 s.</summary>
    internal static readonly TimeSpan DefaultKeyUpLimit = TimeSpan.FromMinutes(20);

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
    private bool _keying;
    private bool _owed;
    private Func<ValueTask>? _closePtt;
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

            _keying = true;
        }

        try
        {
            _inner.Key();
        }
        catch
        {
            // The device may have acted on the request before failing to say so.
            lock (_gate)
            {
                _keying = false;
                UnkeyAfterKey();
            }

            throw;
        }

        lock (_gate)
        {
            _keying = false;
            if (_released)
            {
                UnkeyAfterKey();
                throw new PttReleasedException();
            }

            Arm(_limit, Expire);
        }
    }

    /// <inheritdoc />
    public void Unkey()
    {
        lock (_gate)
        {
            // Once closed the device may be disposed; only an unkey still owed reaches it.
            if (_closed && !_owed)
            {
                return;
            }

            try
            {
                _inner.Unkey();
                Unkeyed();
            }
            catch (Exception ex)
            {
                UnkeyFailed(ex, fromRetry: false);
                Latch($"PTT did not unkey ({ex.Message})");
                throw;
            }
        }
    }

    /// <summary>Refuses every later key-up and unkeys now. Never throws; a failed unkey is
    /// retried. While a key call is in progress, or a retry is already pending, that one does the
    /// unkey.</summary>
    public void Release()
    {
        lock (_gate)
        {
            _released = true;
            if (!_keying && !_owed && !_closed)
            {
                TryUnkey(fromRetry: false);
            }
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

    /// <summary>
    /// Ends the guard's use of the PTT and closes the device with <paramref name="release"/>,
    /// which must not throw. While an unkey is still owed, or a key call has not returned, the
    /// device stays open and is closed afterwards, on the thread that finishes with it.
    /// </summary>
    public ValueTask CloseAsync(Func<ValueTask> release)
    {
        lock (_gate)
        {
            _closed = true;
            _released = true;
            if (_owed || _keying)
            {
                _closePtt = release;
                return ValueTask.CompletedTask;
            }

            Disarm();
        }

        return release();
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

    // The unkey after a key call that failed, or that a release overtook.
    private void UnkeyAfterKey()
    {
        TryUnkey(fromRetry: false);
        if (_owed)
        {
            Latch("PTT did not unkey");
        }

        CloseIfDone();
    }

    private void TryUnkey(bool fromRetry)
    {
        try
        {
            _inner.Unkey();
            Unkeyed();
        }
        catch (Exception ex)
        {
            UnkeyFailed(ex, fromRetry);
        }
    }

    private void Unkeyed()
    {
        _failedUnkeys = 0;
        Disarm();
        CloseIfDone();
    }

    private void UnkeyFailed(Exception ex, bool fromRetry)
    {
        _released = true;
        if (_owed && !fromRetry)
        {
            return; // the pending retry counts the attempts
        }

        if (++_failedUnkeys < UnkeyAttempts)
        {
            Arm(UnkeyRetryInterval, Retry);
            _owed = true;
            return;
        }

        Disarm();
        if (_logger is not null)
        {
            LogStillKeyed(_logger, _endpoint, ex.Message);
        }

        CloseIfDone();
    }

    private void CloseIfDone()
    {
        if (_closePtt is { } release && !_owed && !_keying)
        {
            _closePtt = null;
            _ = release().AsTask();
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
        _owed = false;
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
                TryUnkey(fromRetry: true);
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
