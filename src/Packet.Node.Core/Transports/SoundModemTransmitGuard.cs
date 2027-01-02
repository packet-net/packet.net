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

    /// <summary>The key-up limit of the ARDOP service: one key-up is one burst of a few seconds,
    /// as the TNC waits for each.</summary>
    internal static readonly TimeSpan ArdopKeyUpLimit = TimeSpan.FromSeconds(60);

    /// <summary>The key-up limit of the paging service: queued pages share a key-up, and the
    /// longest page is about 8 s at 512 baud.</summary>
    internal static readonly TimeSpan PagingKeyUpLimit = TimeSpan.FromMinutes(10);

    /// <summary>The key-up limit of a mode whose modem will not render a frame of any length, and
    /// of a channel host given no limit.</summary>
    internal static readonly TimeSpan FallbackKeyUpLimit = TimeSpan.FromHours(2);

    /// <summary>The least a limit worked out from airtime comes to.</summary>
    internal static readonly TimeSpan KeyUpFloor = TimeSpan.FromSeconds(60);

    /// <summary>The largest AX.25 window the configuration allows.</summary>
    private const int LargestWindow = 127;

    /// <summary>
    /// The key-up limit of a packet mode: the airtime of one maximum-length frame, times the
    /// largest window the configuration allows, plus a quarter, and at least
    /// <see cref="KeyUpFloor"/>. One key-up carries every queued frame, and on the slowest modes a
    /// window at default settings already runs to half an hour, so no one figure suits all modes.
    /// <paramref name="modulate"/> renders a frame as the port's modem would. A mode that cannot
    /// carry the full length (FX.25) is given half of it, and half again, and the airtime of the
    /// first that renders is scaled up by length. If none renders, the limit is
    /// <see cref="FallbackKeyUpLimit"/>.
    /// </summary>
    internal static TimeSpan KeyUpLimitFor(Func<byte[], float[]> modulate, int sampleRate)
    {
        byte[] longest = LongestFrame();
        for (int length = longest.Length; length >= ShortestFrame; length /= 2)
        {
            try
            {
                byte[] frame = length == longest.Length ? longest : ShortFrame(length);
                double airtime = modulate(frame).Length / (double)sampleRate * longest.Length / length;
                if (airtime > 0)
                {
                    var limit = TimeSpan.FromSeconds(airtime * LargestWindow * 1.25);
                    return limit > KeyUpFloor ? limit : KeyUpFloor;
                }
            }
            catch (Exception)
            {
                // Whatever a modem (or a plugin) objects to, the port still opens: try a shorter
                // frame, then the fallback.
            }
        }

        return FallbackKeyUpLimit;
    }

    // Two addresses, two control octets and PID, with no information.
    private const int ShortestFrame = (2 * 7) + 3;

    // As LongestFrame, without the digipeaters.
    private static byte[] ShortFrame(int length)
    {
        var frame = new byte[length];
        LongestFrame().AsSpan(0, 2 * 7).CopyTo(frame);
        frame[13] = 0x61; // last address
        frame[16] = 0xF0;
        frame.AsSpan(ShortestFrame).Fill(0xFF);
        return frame;
    }

    // Eight digipeaters, two control octets, PID and 256 octets of information. All ones in the
    // information field is the longest case for a mode that bit-stuffs.
    private static byte[] LongestFrame()
    {
        var frame = new byte[(10 * 7) + 3 + 256];
        for (int address = 0; address < 10; address++)
        {
            for (int i = 0; i < 6; i++)
            {
                frame[(address * 7) + i] = (byte)('A' << 1);
            }

            frame[(address * 7) + 6] = 0x60;
        }

        frame[69] = 0x61; // last address
        frame[72] = 0xF0;
        frame.AsSpan(73).Fill(0xFF);
        return frame;
    }

    /// <summary>How long closing waits for an unkey still owed, or a key call still running,
    /// before giving up on it. Long enough for the remaining unkey attempts.</summary>
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    /// <summary>The gap between attempts at an unkey that threw.</summary>
    internal static readonly TimeSpan UnkeyRetryInterval = TimeSpan.FromSeconds(1);

    /// <summary>How many times in a row an unkey is attempted before it is left.</summary>
    internal const int UnkeyAttempts = 5;

    /// <summary>How long stopping waits for the transmit loop once the PTT is released. The
    /// channel writes up to 5 s of audio in one call and only then sees the stop, so anything
    /// shorter calls a healthy output stuck.</summary>
    internal static readonly TimeSpan TransmitterStopWait = TimeSpan.FromSeconds(7);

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
    private TaskCompletionSource? _closeDone;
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

    /// <summary>The longest one key-up may run.</summary>
    public TimeSpan Limit => _limit;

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

    /// <summary>Lets the key-up in progress run for <paramref name="limit"/> from now, for a test tone
    /// longer than any of the modem's own transmissions. The next key-up has the usual limit.</summary>
    public void ExtendKeyUp(TimeSpan limit)
    {
        lock (_gate)
        {
            if (_timer is not null && !_owed && !_released && limit > _limit)
            {
                Arm(limit, Expire);
            }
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
    /// device stays open and is closed by the thread that finishes with it, and this waits for that
    /// for at most <see cref="CloseWait"/>: a process that exits sooner takes the retry with it.
    /// </summary>
    public async ValueTask CloseAsync(Func<ValueTask> release)
    {
        Task? deferred = null;
        lock (_gate)
        {
            _closed = true;
            _released = true;
            if (_owed || _keying)
            {
                _closePtt = release;
                _closeDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                deferred = _closeDone.Task;
            }
            else
            {
                Disarm();
            }
        }

        if (deferred is null)
        {
            await release().ConfigureAwait(false);
            return;
        }

        try
        {
            await deferred.WaitAsync(CloseWait, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (_logger is not null)
            {
                LogCloseGaveUp(_logger, _endpoint);
            }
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
            _ = CloseDeferredAsync(release, _closeDone!);
        }
    }

    private static async Task CloseDeferredAsync(Func<ValueTask> release, TaskCompletionSource done)
    {
        await release().ConfigureAwait(false);
        done.TrySetResult();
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

    [LoggerMessage(Level = LogLevel.Error, Message = "{Endpoint}: closing with the PTT still busy; check the radio")]
    private static partial void LogCloseGaveUp(ILogger logger, string endpoint);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Endpoint}: PTT will not unkey ({Reason}); check the radio")]
    private static partial void LogStillKeyed(ILogger logger, string endpoint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Endpoint}: audio output is stuck; PTT released, leaving the output open until it returns")]
    private static partial void LogStuck(ILogger logger, string endpoint);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Endpoint}: transmit loop had ended with an error")]
    private static partial void LogTransmitterEnded(ILogger logger, Exception ex, string endpoint);
}
