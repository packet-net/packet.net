using M0LTE.Radio.Audio;
using Packet.Node.Core.Api;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Ident;

namespace Packet.Node.Core.Audio;

/// <summary>
/// One open sound card: the software part of its transmit level, its receive meter and its test tone.
/// Made by <see cref="SoundCardLevelService"/> before the audio is opened, and disposed by whatever
/// opened the audio when it closes it.
/// </summary>
public sealed class SoundCardSession : IDisposable
{
    /// <summary>The test tone's peak, a fraction of full scale, as <c>pdn-ofdm tone</c> has it.</summary>
    internal const double ToneAmplitude = 0.8;

    /// <summary>What a transmission peaks at when its modem has not said.</summary>
    internal const double DefaultBurstPeak = 0.8;

    /// <summary>The longest tone.</summary>
    public const int MaxToneSeconds = 60;

    /// <summary>How long a tone waits for a clear channel.</summary>
    internal static readonly TimeSpan ChannelWait = TimeSpan.FromSeconds(30);

    /// <summary>How long after one identification the next tone identifies again.</summary>
    internal static readonly TimeSpan IdentifyEvery = TimeSpan.FromMinutes(15);

    private const int ReadingsPerSecond = 5;
    private const double FloorDbfs = -120;
    private const double MorseHz = 1500;
    private const double MorseWpm = 20;

    private readonly SoundCardLevelService owner;
    private readonly TimeProvider time;
    private readonly CancellationTokenSource closing = new();
    private readonly Lock gate = new();
    private readonly List<Action<SoundCardReading>> watchers = [];
    private ScaledOutput? output;
    private SoundModemChannel? channel;
    private Action<TimeSpan>? allowKeyUp;
    private Func<bool>? stationBusy;
    private float gain = 1;
    private volatile bool watched;
    private volatile bool transmitting;
    private volatile bool restart;
    private ToneRun? tone;
    private DateTimeOffset? identified;
    private bool disposed;

    // The receive thread's own.
    private double sum;
    private double squares;
    private float peak;
    private bool clipped;
    private int count;
    private int skip;

    internal SoundCardSession(SoundCardLevelService owner, string device, string card, TimeProvider time)
    {
        this.owner = owner;
        this.time = time;
        Device = device;
        Card = card;
        Closed = closing.Token;
    }

    /// <summary>The ALSA device, as configured.</summary>
    public string Device { get; }

    /// <summary>What identifies the physical card.</summary>
    internal string Card { get; }

    /// <summary>Cancelled when the card is closed.</summary>
    public CancellationToken Closed { get; }

    /// <summary>What the modem's transmissions peak at, a fraction of full scale.</summary>
    public double BurstPeak { get; private set; } = DefaultBurstPeak;

    /// <summary>The software part of the transmit level, dB.</summary>
    internal double TrimDb
    {
        set
        {
            lock (gate)
            {
                gain = (float)Math.Pow(10, value / 20);
                if (output is not null)
                {
                    output.Gain = gain;
                }
            }
        }
    }

    /// <summary>Whether this reading of the mixer differed from what is held, and has been said.</summary>
    internal bool DriftSaid { get; set; }

    /// <summary>The output to transmit through. It owns <paramref name="inner"/>.</summary>
    internal IAudioOutput Wrap(IAudioOutput inner)
    {
        lock (gate)
        {
            return output = new ScaledOutput(inner) { Gain = gain };
        }
    }

    /// <summary>Gives the session the channel its tone goes out through.</summary>
    /// <param name="onChannel">The channel.</param>
    /// <param name="extendKeyUp">Allows the key-up in progress to last this long.</param>
    /// <param name="burstPeak">What the modem's transmissions peak at.</param>
    internal void Attach(SoundModemChannel onChannel, Action<TimeSpan> extendKeyUp, double burstPeak)
    {
        BurstPeak = burstPeak;
        allowKeyUp = extendKeyUp;
        channel = onChannel;
        onChannel.TransmittingChanged += OnTransmitting;
        owner.Remember(this);
    }

    /// <summary>Gives the session a modem's own view of whether the channel is busy, for one that
    /// listens for itself and leaves the channel with nothing to ask.</summary>
    internal void ListenTo(Func<bool> busy) => stationBusy = busy;

    private void OnTransmitting(bool now)
    {
        transmitting = now;
        restart = true;
    }

    // ---- the meter ----

    /// <summary>Calls <paramref name="watcher"/> five times a second, on the receive thread, with what
    /// the card is hearing. Dispose the result to stop.</summary>
    public IDisposable Watch(Action<SoundCardReading> watcher)
    {
        ArgumentNullException.ThrowIfNull(watcher);
        lock (gate)
        {
            watchers.Add(watcher);
            restart = true;
            watched = true;
        }

        return new Watcher(this, watcher);
    }

    private sealed class Watcher(SoundCardSession session, Action<SoundCardReading> watcher) : IDisposable
    {
        public void Dispose()
        {
            lock (session.gate)
            {
                session.watchers.Remove(watcher);
                session.watched = session.watchers.Count > 0;
            }
        }
    }

    /// <summary>A block exactly as the card gave it, before any decimation: the receive target is for
    /// the whole of an FM receiver's noise, and clipping can only be seen here.</summary>
    internal void Hear(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (!watched)
        {
            return;
        }

        if (restart)
        {
            // A radio's audio can thump as it comes back from transmit.
            restart = false;
            Clear();
            skip = transmitting ? 0 : sampleRate * 3 / 10;
        }

        foreach (float sample in samples)
        {
            if (skip > 0)
            {
                skip--;
                continue;
            }

            sum += sample;
            squares += (double)sample * sample;
            peak = Math.Max(peak, Math.Abs(sample));
            clipped |= InputLevelMeter.IsClipped(sample);
            if (++count >= sampleRate / ReadingsPerSecond)
            {
                Report();
            }
        }
    }

    private void Report()
    {
        double mean = sum / count;
        double rms = Math.Sqrt(Math.Max((squares / count) - (mean * mean), 0));
        var reading = transmitting
            ? new SoundCardReading(null, null, false, true, Tone)
            : new SoundCardReading(Db(rms), Db(peak), clipped, false, Tone);
        Clear();

        Action<SoundCardReading>[] now;
        lock (gate)
        {
            now = [.. watchers];
        }

        foreach (Action<SoundCardReading> watcher in now)
        {
            watcher(reading);
        }
    }

    private void Clear()
    {
        sum = 0;
        squares = 0;
        peak = 0;
        clipped = false;
        count = 0;
    }

    private static double Db(double magnitude) =>
        magnitude <= 0 ? FloorDbfs : Math.Round(Math.Clamp(20 * Math.Log10(magnitude), FloorDbfs, 0), 1);

    // ---- the test tone ----

    private sealed class ToneRun(double hz, int seconds)
    {
        public double Hz { get; } = hz;

        public int Seconds { get; } = seconds;

        public CancellationTokenSource Stop { get; } = new();

        public TaskCompletionSource Keyed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // When the tone itself starts, after the key-up delay and any identification.
        public long? ToneFrom { get; set; }

        public bool Ended { get; set; }

        public string? Failure { get; set; }

        // The samples that must go out for the callsign to have been sent, or 0 when there is none.
        public int IdentifiedAt { get; set; }

        public DateTimeOffset KeyedAt { get; set; }
    }

    /// <summary>The latest tone, or null when there has been none.</summary>
    public SoundCardTone? Tone
    {
        get
        {
            lock (gate)
            {
                if (tone is not { } run)
                {
                    return null;
                }

                if (run.Ended)
                {
                    return new SoundCardTone(run.Failure is null ? "done" : "failed", run.Hz, run.Seconds, null, run.Failure);
                }

                if (run.ToneFrom is not { } from)
                {
                    return new SoundCardTone("waiting", run.Hz, run.Seconds);
                }

                // Negative while the key-up delay and the identification go out.
                double into = (time.GetTimestamp() - from) / (double)time.TimestampFrequency;
                return into < 0
                    ? new SoundCardTone("identifying", run.Hz, run.Seconds)
                    : new SoundCardTone(
                        "sending", run.Hz, run.Seconds, Math.Clamp((int)Math.Ceiling(run.Seconds - into), 0, run.Seconds));
            }
        }
    }

    /// <summary>
    /// Transmits one steady tone in a key-up of its own, once the channel is clear, with the callsign
    /// in Morse in front of it unless the whole of that has gone out in the last 15 minutes. Stopping part way
    /// through the callsign makes the next tone send it again.
    /// </summary>
    /// <returns>Null when it has been queued, or why it was not.</returns>
    public string? StartTone(double hz, int seconds, string callsign)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callsign);
        if (channel is not { } on)
        {
            return "The sound card is not ready to transmit.";
        }

        if (!double.IsFinite(hz) || hz < 100 || hz > on.SampleRate * 0.45)
        {
            return $"The tone must be from 100 to {on.SampleRate * 0.45:0} Hz.";
        }

        if (seconds is < 1 or > MaxToneSeconds)
        {
            return $"The tone must last from 1 to {MaxToneSeconds} seconds.";
        }

        ToneRun run;
        lock (gate)
        {
            if (disposed)
            {
                return "The sound card is closed.";
            }

            if (tone is { Ended: false })
            {
                return "A tone is already being sent.";
            }

            tone = run = new ToneRun(hz, seconds);
        }

        _ = SendToneAsync(on, run, callsign);
        return null;
    }

    /// <summary>Stops the tone, or withdraws it if it has not been sent.</summary>
    public void StopTone()
    {
        ToneRun? run;
        lock (gate)
        {
            run = tone is { Ended: false } ? tone : null;
        }

        run?.Stop.Cancel();
    }

    private async Task SendToneAsync(SoundModemChannel on, ToneRun run, string callsign)
    {
        string? failure = null;
        try
        {
            CancellationToken stop = run.Stop.Token;
            long asked = time.GetTimestamp();
            if (!await ClearAsync(asked, stop).ConfigureAwait(false))
            {
                failure = NotClear;
                return;
            }

            Task sent = on.EnqueueTransmit(
                txDelay => Render(on, run, callsign, txDelay),
                source: run,
                withdraw: stop,
                stopEarly: () => stop.IsCancellationRequested,
                written: samples =>
                {
                    if (run.IdentifiedAt > 0 && samples >= run.IdentifiedAt)
                    {
                        identified = run.KeyedAt;
                    }
                });

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(Closed);
            await Task.WhenAny(run.Keyed.Task, sent, Task.Delay(Left(asked), time, waiting.Token)).ConfigureAwait(false);
            await waiting.CancelAsync().ConfigureAwait(false);
            if (!run.Keyed.Task.IsCompleted && !sent.IsCompleted && !Closed.IsCancellationRequested)
            {
                await run.Stop.CancelAsync().ConfigureAwait(false);
                failure = NotClear;
            }

            // A transmit loop that has ended leaves what is queued unanswered.
            await sent.WaitAsync(Closed).ConfigureAwait(false);
            if (run.Keyed.Task.IsCompleted)
            {
                failure = null;
            }
        }
        catch (OperationCanceledException)
        {
            failure ??= Closed.IsCancellationRequested ? "The sound card was closed." : null;
        }
        catch (Exception ex)
        {
            failure = $"Could not transmit: {ex.Message}";
        }

        finally
        {
            lock (gate)
            {
                run.Failure = failure;
                run.Ended = true;
            }
        }
    }

    private static string NotClear => $"The channel was not clear for {ChannelWait.TotalSeconds:0} seconds, so nothing was sent.";

    private TimeSpan Left(long asked)
    {
        TimeSpan left = ChannelWait - time.GetElapsedTime(asked);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    // Waits for the modem to have heard nothing for half a second. False when that never came.
    private async Task<bool> ClearAsync(long asked, CancellationToken stop)
    {
        if (stationBusy is not { } busy)
        {
            return true;
        }

        using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, Closed);
        for (int clear = 0; clear < 5;)
        {
            if (Left(asked) == TimeSpan.Zero)
            {
                return false;
            }

            clear = busy() ? 0 : clear + 1;
            await Task.Delay(TimeSpan.FromMilliseconds(100), time, either.Token).ConfigureAwait(false);
        }

        return true;
    }

    // Called by the transmitter once the radio is keyed.
    private float[] Render(SoundModemChannel on, ToneRun run, string callsign, int txDelay)
    {
        int rate = on.SampleRate;
        DateTimeOffset now = time.GetUtcNow();
        float[] morse = identified is { } last && now - last < IdentifyEvery
            ? []
            : MorseGenerator.Real(MorseGenerator.IdText(callsign, null), MorseHz, ToneAmplitude, MorseWpm, rate);
        float[] steady = new TestTone([run.Hz], ToneAmplitude, rate, run.Seconds).Render();
        int lead = rate * txDelay / 1000;
        int gap = morse.Length > 0 ? rate / 2 : 0;
        int toneAt = lead + morse.Length + gap;
        var audio = new float[toneAt + steady.Length];
        morse.CopyTo(audio, lead);
        steady.CopyTo(audio, toneAt);

        allowKeyUp?.Invoke(TimeSpan.FromSeconds((audio.Length / (double)rate) + 5));
        run.KeyedAt = now;
        run.IdentifiedAt = morse.Length > 0 ? lead + morse.Length : 0;

        lock (gate)
        {
            run.ToneFrom = time.GetTimestamp() + (long)(toneAt / (double)rate * time.TimestampFrequency);
        }

        run.Keyed.TrySetResult();
        return audio;
    }

    /// <summary>Ends the meter and the tone. Does not close the audio, which is not the session's.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            watchers.Clear();
            watched = false;
        }

        owner.Forget(this);
        if (channel is not null)
        {
            channel.TransmittingChanged -= OnTransmitting;
        }

        StopTone();
        closing.Cancel();
    }
}
