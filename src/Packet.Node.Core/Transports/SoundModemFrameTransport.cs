using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using M0LTE.Dsp;
using M0LTE.Radio.Audio;
using Packet.Ax25.Transport;
using Packet.Node.Core.Audio;
using Packet.Node.Core.Configuration;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Dsp;
using Packet.SoundModem.FlexRadio;
using Packet.SoundModem.Modems;

namespace Packet.Node.Core.Transports;

/// <summary>Blocking capture source for the soundmodem RX pump (seam for tests; the
/// production implementation wraps ALSA).</summary>
public interface ISoundModemCapture : IDisposable
{
    /// <summary>Capture sample rate.</summary>
    int SampleRate { get; }

    /// <summary>Fills <paramref name="buffer"/> with mono S16 frames; blocks until data
    /// is available. Returns frames read (0 signals end-of-stream for tests).</summary>
    int Read(Span<short> buffer);
}

/// <summary>
/// The <c>kind: soundmodem</c> transport: runs the pdn-soundmodem engine in-process over
/// an audio device. Implements the full optional-facet set the seam anticipates -
/// <see cref="ICarrierSense"/> (native DCD + energy busy into the listener's
/// carrier-sense gate, the OQ-012 shape), <see cref="ITxCompletionTransport"/>
/// (the completion task resolves when the audio has been handed to the device, at most
/// one card buffer ahead of the air - pdn-soundmodem's completion semantics since 0.100.0),
/// and <see cref="ICsmaChannelParams"/> (the KISS channel-access knobs drive the
/// modem's own p-persistent CSMA). A device failure releases the PTT and ends
/// <see cref="ReceiveAsync"/> with the fault, which is how the listener, and so the port
/// supervisor, learns that the port needs restarting.
/// </summary>
public sealed partial class SoundModemFrameTransport : IAx25Transport, ICarrierSense, ITxCompletionTransport, ICsmaChannelParams
{
    private readonly SoundModemChannel _channel;
    private readonly ISoundModemCapture _capture;
    private readonly IAudioOutput _output;
    private readonly IPttControl _ptt;
    private readonly SoundModemTransmitGuard _guard;
    private readonly IAsyncDisposable? _deviceOwner;
    private readonly SoundCardSession? _card;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<Ax25InboundFrame> _inbound =
        System.Threading.Channels.Channel.CreateUnbounded<Ax25InboundFrame>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Thread _rxPump;
    private readonly Task _transmitter;
    private readonly SoundModemQualityMeter _quality = new(RecentQualityCapacity);
    private volatile bool _running;
    private readonly ILogger? _logger;
    private readonly string _endpoint;
    private readonly TaskCompletionSource _rxExited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How many recent per-frame quality samples the rolling
    /// <see cref="SoundModemQualitySnapshot.Recent"/> ring keeps (the waterfall detail bound;
    /// mirrors the heard log's last-32 pre-data-carrier window).</summary>
    private const int RecentQualityCapacity = 32;

    /// <summary>Creates the transport over explicit audio endpoints (the test seam; use
    /// <see cref="Open"/>/<see cref="OpenAsync"/> for the production paths). Pumps start
    /// immediately. <paramref name="deviceOwner"/>, when given, owns the audio endpoints (e.g. a
    /// <c>FlexRuntime</c> owning its Input/Output/Ptt) and is disposed instead of the individual
    /// output/ptt. <paramref name="card"/> is the sound card's levels, disposed with the transport.</summary>
    public SoundModemFrameTransport(
        SoundModemTransportConfig config,
        ISoundModemCapture capture,
        IAudioOutput output,
        IPttControl ptt,
        TimeProvider? timeProvider = null,
        IAsyncDisposable? deviceOwner = null,
        ILogger? logger = null,
        SoundCardSession? card = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(ptt);
        _capture = capture;
        _output = output;
        _ptt = ptt;
        _deviceOwner = deviceOwner;
        _timeProvider = timeProvider ?? TimeProvider.System;

        int dspRate = DspRate(config.Mode);
        if (capture.SampleRate % dspRate != 0)
        {
            throw new ArgumentException(
                $"capture rate {capture.SampleRate} is not a multiple of the mode's DSP rate {dspRate}",
                nameof(capture));
        }

        if (output.SampleRate != dspRate)
        {
            throw new ArgumentException(
                $"output rate {output.SampleRate} != DSP rate {dspRate}", nameof(output));
        }

        string endpoint = $"soundmodem:{config.Device}";
        _logger = logger;
        _endpoint = endpoint;
        _guard = new SoundModemTransmitGuard(
            ptt, _timeProvider, KeyUpLimitFor(config, dspRate, out double burstPeak), logger, endpoint);

        // The spectrum tap runs whether or not anyone is watching (a 4096-pt FFT at
        // ~3 lines/s is sub-percent CPU); the waterfall SSE endpoint subscribes to the
        // event. Line format: one dB-scaled byte per bin, 0 Hz .. dspRate/2.
        _channel = new SoundModemChannel(
            dspRate, _timeProvider, spectrumSink: line => SpectrumLine?.Invoke(line));
        SpectrumBinWidthHz = dspRate / 4096.0;
        _channel.AddModem(0, sink => CreateModem(config, dspRate, sink));
        // Subscribe on the quality-carrying event rather than the bare FrameReceived: the
        // library raises it once per decoded frame, right after (and for the same decode as)
        // the frame sink, so one inbound frame is delivered per decode WITH its FEC/CRC/branch
        // diagnostics attached. The quality is folded into the rolling per-port meter (metrics +
        // the /quality API read it) and pushed to FrameQualityDecoded subscribers (the port
        // supervisor's early-warning log line).
        _channel.FrameReceivedWithQuality += (_, frame, quality) =>
        {
            DateTimeOffset receivedAt = _timeProvider.GetUtcNow();
            // Fold the quality in BEFORE queuing the frame, so a consumer that observes the
            // inbound frame always sees the matching quality already reflected in QualitySnapshot.
            SoundModemFrameQuality sample = _quality.Record(quality, receivedAt);
            _inbound.Writer.TryWrite(new Ax25InboundFrame(frame, 0, receivedAt));
            FrameQualityDecoded?.Invoke(sample);
        };

        _card = card;
        _card?.Attach(_channel, _guard.ExtendKeyUp, burstPeak);
        SoundModemDevices.LogPttFailures(_channel, logger, endpoint);
        _guard.Faulted.Register(() =>
        {
            if (logger is not null)
            {
                LogFaulted(logger, endpoint, _guard.FaultReason!);
            }

            _inbound.Writer.TryComplete(new IOException(_guard.FaultReason));
        });
        _transmitter = _channel.RunTransmitterAsync(output, _guard, _stopping.Token);
        _ = _guard.WatchAsync(_transmitter, _stopping.Token);
        _rxPump = new Thread(RxPump) { IsBackground = true, Name = "soundmodem-rx" };
        _rxPump.Start();
        _running = true;
    }

    /// <summary>Test seam: opens the ALSA capture, so the real open order can be exercised.</summary>
    internal static Func<SoundModemTransportConfig, ISoundModemCapture>? CaptureOpener { get; set; }

    /// <summary>The longest one key-up of this port may run, from its mode's airtime.</summary>
    internal TimeSpan KeyUpLimit => _guard.Limit;

    // A second modem, so that rendering a frame leaves the port's own untouched.
    // The same rendering gives what the mode's transmissions peak at, which the test tone is matched to.
    private static TimeSpan KeyUpLimitFor(SoundModemTransportConfig config, int dspRate, out double burstPeak)
    {
        double peak = 0;
        TimeSpan limit = SoundModemTransmitGuard.KeyUpLimitFor(
            frame =>
            {
                float[] audio = CreateModem(config, dspRate, _ => { }).Modulate(frame, 0);
                foreach (float sample in audio)
                {
                    peak = Math.Max(peak, Math.Abs(sample));
                }

                return audio;
            },
            dspRate);
        burstPeak = peak is > 0.05 and <= 1 ? peak : SoundCardSession.DefaultBurstPeak;
        return limit;
    }

    /// <summary>Opens the transport over ALSA per the port configuration.</summary>
    public static SoundModemFrameTransport Open(
        SoundModemTransportConfig config, TimeProvider? timeProvider = null, ILogger? logger = null,
        SoundCardLevelService? levels = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfRemoved(config);

        // Before the card is opened, so that nothing is heard or sent at another level.
        SoundCardSession? card = levels?.Open(config.Device);
        try
        {
            return OpenCard(config, timeProvider, logger, card);
        }
        catch
        {
            card?.Dispose();
            throw;
        }
    }

    private static SoundModemFrameTransport OpenCard(
        SoundModemTransportConfig config, TimeProvider? timeProvider, ILogger? logger, SoundCardSession? card)
    {
        int dspRate = DspRate(config.Mode);
        (IPttControl ptt, ISoundModemCapture capture, IAudioOutput output) = SoundModemDevices.Open(
            config.Ptt,
            () => CaptureOpener is { } opener ? opener(config) : new AlsaCaptureSource(config.Device, config.CaptureRate),
            // Cards commonly refuse a direct 12 kHz playback open; play at the (card-
            // native) capture rate through the image-rejecting upsampler instead.
            () => config.CaptureRate == dspRate
                ? new AlsaAudioOutput(config.Device, dspRate)
                : new UpsamplingAudioOutput(new AlsaAudioOutput(config.Device, config.CaptureRate), dspRate));
        try
        {
            return new SoundModemFrameTransport(
                config, capture, card?.Wrap(output) ?? output, ptt, timeProvider, logger: logger, card: card);
        }
        catch
        {
            SoundModemDevices.Release(output, logger, config.Device, "audio output");
            SoundModemDevices.Release(capture, logger, config.Device, "audio input");
            SoundModemDevices.Release(ptt, logger, config.Device, "PTT");
            throw;
        }
    }

    /// <summary>Opens the transport for the port configuration, resolving the device backend:
    /// a <c>flex:</c> device string opens a FlexRadio slice (which supplies its own DAX audio
    /// and keys itself), anything else is an ALSA device (the <see cref="Open"/> path).</summary>
    public static async Task<SoundModemFrameTransport> OpenAsync(
        SoundModemTransportConfig config,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        SoundCardLevelService? levels = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!SoundModemFlexDevice.IsFlex(config.Device))
        {
            return Open(config, timeProvider, logger, levels);
        }

        ThrowIfRemoved(config);
        int dspRate = DspRate(config.Mode);
        FlexRuntime? flex = null;
        try
        {
            flex = await SoundModemFlexDevice
                .OpenAsync(config.Device, dspRate, config.Flex, SoundModemFlexDevice.PacketBuffer, cancellationToken)
                .ConfigureAwait(false);
            // The Flex DAX stream is native float; adapt it to the S16 capture seam the RX pump
            // consumes. The FlexRuntime owns Input/Output/Ptt, so it is passed as the deviceOwner.
            var capture = new AudioInputCaptureSource(flex.Input);
            return new SoundModemFrameTransport(
                config, capture, flex.Output, flex.Ptt, timeProvider, deviceOwner: flex, logger: logger);
        }
        catch
        {
            if (flex is not null)
            {
                await flex.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    // A stored config the validator now rejects is still started on, so the port says it too.
    private static void ThrowIfRemoved(SoundModemTransportConfig config)
    {
        if (RemovedSoundModemModes.Contains(config.Mode))
        {
            throw new NotSupportedException(RemovedSoundModemModes.Refusal(config.Mode));
        }
    }

    /// <inheritdoc/>
    public bool? ChannelBusy => _running ? _channel.ChannelBusy : null;

    /// <summary>One waterfall line per FFT frame (~3/s): 2048 dB-scaled bytes covering
    /// 0 Hz to half the DSP rate. The buffer is reused - copy if kept. Raised on the
    /// receive-pump thread.</summary>
    public event Action<ReadOnlyMemory<byte>>? SpectrumLine;

    /// <summary>Width of one spectrum bin in hertz.</summary>
    public double SpectrumBinWidthHz { get; }

    /// <summary>Raised once per decoded inbound frame with its receive-quality diagnostics - FEC
    /// corrections, CRC state, winning decoder branch (see <see cref="SoundModemFrameQuality"/>).
    /// Fired on the receive-pump thread, right as the matching <c>Ax25InboundFrame</c> is queued;
    /// keep the handler cheap. Used by the port supervisor for the corrections early-warning log
    /// line - the cumulative counters live on <see cref="QualitySnapshot"/> instead.</summary>
    public event Action<SoundModemFrameQuality>? FrameQualityDecoded;

    /// <summary>A point-in-time rolling summary of inbound receive quality on this port -
    /// cumulative FEC counters plus the most recent per-frame samples. Pulled by the Prometheus
    /// exporter (<c>pdn_port_fec_*</c>) and the port quality API; safe to call from any thread.
    /// Returns zeroed counters and an empty ring before the first frame decodes.</summary>
    public SoundModemQualitySnapshot QualitySnapshot() => _quality.Snapshot();

    /// <inheritdoc/>
    public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
    {
        // Fire-and-forget at this layer: queue for the CSMA/PTT machinery and return.
        // Failures surface on the completion-aware path or in the transmitter task.
        _ = _channel.EnqueueTransmit(0, ax25.ToArray());
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task<TxCompletion> SendAwaitingCompletionAsync(
        ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        DateTimeOffset queued = _timeProvider.GetUtcNow();
        Task sent = _channel.EnqueueTransmit(0, ax25.ToArray());
        // A transmit loop that has ended never completes what is queued, so a fault ends the wait.
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _guard.Faulted);
        try
        {
            if (timeout is { } limit)
            {
                await sent.WaitAsync(limit, _timeProvider, ends.Token).ConfigureAwait(false);
            }
            else
            {
                await sent.WaitAsync(ends.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_guard.FaultReason is not null && !cancellationToken.IsCancellationRequested)
        {
            throw new IOException(_guard.FaultReason);
        }

        return new TxCompletion(queued, _timeProvider.GetUtcNow());
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (Ax25InboundFrame frame in _inbound.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    /// <inheritdoc/>
    public Task SetTxDelayAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
    {
        _channel.Csma.TxDelayMilliseconds = tenMsUnits * 10;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task SetPersistenceAsync(byte value, CancellationToken cancellationToken = default)
    {
        _channel.Csma.Persistence = value;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task SetSlotTimeAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
    {
        _channel.Csma.SlotTimeMilliseconds = tenMsUnits * 10;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task SetTxTailAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
    {
        _channel.Csma.TxTailMilliseconds = tenMsUnits * 10;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        _card?.Dispose();

        // Cancelled inline, so the bounded wait below is on the clock before this first yields.
#pragma warning disable CA1849
        _stopping.Cancel();
#pragma warning restore CA1849
        _inbound.Writer.TryComplete();
        bool stopped = await _guard.StopTransmitterAsync(_transmitter).ConfigureAwait(false);

        // The pump says when it has gone. The bound is only for a read that never returns; disposing
        // the capture below unblocks that one, and the thread dies with the process either way.
        try
        {
            await _rxExited.Task.WaitAsync(TimeSpan.FromSeconds(2), _timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        SoundModemDevices.Release(_capture, _logger, _endpoint, "audio input");
        if (_deviceOwner is not null)
        {
            // The device owns the audio endpoints (a FlexRuntime owns its Input/Output/Ptt) -
            // dispose it, not them (the capture adapter's Dispose is a no-op for that reason).
            await _guard.CloseAsync(() => SoundModemDevices.ReleaseOwnerAsync(_deviceOwner, _logger, _endpoint))
                .ConfigureAwait(false);
        }
        else
        {
            if (stopped)
            {
                SoundModemDevices.Release(_output, _logger, _endpoint, "audio output");
            }
            else
            {
                // Closing an ALSA handle under a write in progress is not safe; close it on return.
                _ = _transmitter.ContinueWith(
                    _ => SoundModemDevices.Release(_output, _logger, _endpoint, "audio output"),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            await _guard.CloseAsync(() =>
            {
                SoundModemDevices.Release(_ptt, _logger, _endpoint, "PTT");
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        }

        _stopping.Dispose();
    }

    private void RxPump()
    {
        try
        {
            Pump();
        }
        catch (Exception) when (_stopping.IsCancellationRequested)
        {
            // Disposal races (capture closed under us) are expected on the way out.
        }
        catch (Exception ex)
        {
            // This is a raw thread: anything that escapes it ends the process.
            _guard.Fault($"receive failed ({ex.Message})");
        }
        finally
        {
            _rxExited.TrySetResult();
        }
    }

    private void Pump()
    {
        int dspRate = _channel.SampleRate;
        int factor = _capture.SampleRate / dspRate;
        Decimator? decimator = factor > 1 ? new Decimator(_capture.SampleRate, factor) : null;
        var pcm = new short[_capture.SampleRate / 10]; // 100 ms blocks
        var floats = new float[pcm.Length];
        var dsp = new float[decimator?.MaxOutput(pcm.Length) ?? pcm.Length];
        while (!_stopping.IsCancellationRequested)
        {
            int got = _capture.Read(pcm);
            if (got <= 0)
            {
                // End of stream (test sources); idle briefly rather than spin.
                if (_stopping.Token.WaitHandle.WaitOne(20))
                {
                    return;
                }

                continue;
            }

            for (int i = 0; i < got; i++)
            {
                floats[i] = pcm[i] / 32768f;
            }

            _card?.Hear(floats.AsSpan(0, got), _capture.SampleRate);
            if (decimator is null)
            {
                _channel.ProcessReceive(floats.AsSpan(0, got));
            }
            else
            {
                int produced = decimator.Process(floats.AsSpan(0, got), dsp);
                _channel.ProcessReceive(dsp.AsSpan(0, produced));
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Endpoint}: {Reason}; PTT released, restarting the port")]
    private static partial void LogFaulted(ILogger logger, string endpoint, string reason);

    /// <summary>The DSP rate a mode's demod/mod chain runs at, from the shared
    /// <see cref="ModemCatalog"/> so it can never disagree with the modem the transport builds
    /// (48 kHz for the baseband fsk*/c4fsk*/9600 and OFDM/MS110D families, 12 kHz otherwise).</summary>
    private static int DspRate(string mode) => ModemCatalog.DspRateFor(mode.ToLowerInvariant());

    private static IModem CreateModem(SoundModemTransportConfig config, int dspRate, Action<byte[]> sink)
    {
        string mode = config.Mode.ToLowerInvariant();
        double? frequency = config.Frequency > 0 ? config.Frequency : null;

        // bpsk1200 is deliberately NOT migrated to soundmodem 0.6.0's differential
        // frequency-diversity bank (which ModemCatalog builds for bpsk1200): we have no
        // over-the-air evidence for the bank at 1200 baud yet. Keep the legacy single-carrier
        // BpskModem. Revisit once validated, then drop this arm to fall through to the catalog.
        if (mode == "bpsk1200")
        {
            return BpskModem.Bpsk1200(dspRate, sink);
        }

        // Every other mode is built by the shared catalogue - one source of truth for the mode
        // set, DSP rate and detector defaults, kept in sync with the daemon.
        return ModemCatalog.Create(mode, dspRate, sink, new ModemOptions(
            CentreFrequencyHz: frequency,
            OffsetPairs: config.OffsetPairs,
            OffsetStepHz: config.OffsetStepHz,
            Detector: ParsePskDetector(config.PskDetector)));
    }

    private static PskDetector? ParsePskDetector(string? spec) => spec?.ToLowerInvariant() switch
    {
        null or "" => null,
        "coherent" => PskDetector.Coherent,
        "differential" => PskDetector.Differential,
        _ => throw new NotSupportedException($"unknown soundmodem pskDetector '{spec}'"),
    };

    /// <summary>ALSA-backed capture source.</summary>
    private sealed class AlsaCaptureSource(string device, int sampleRate) : ISoundModemCapture
    {
        private readonly AlsaPcm _pcm = AlsaPcm.Open(device, AlsaPcm.Direction.Capture, channels: 1, sampleRate);

        public int SampleRate { get; } = sampleRate;

        public int Read(Span<short> buffer) => _pcm.Read(buffer);

        public void Dispose() => _pcm.Dispose();
    }

    /// <summary>Adapts a native-float <see cref="IAudioInput"/> (e.g. a Flex DAX RX stream) to the
    /// S16 capture seam the RX pump consumes. Non-owning: the underlying input is disposed by its
    /// owner (the FlexRuntime), so <see cref="Dispose"/> is a no-op.</summary>
    private sealed class AudioInputCaptureSource(IAudioInput input) : ISoundModemCapture
    {
        private float[] _floats = [];

        public int SampleRate => input.SampleRate;

        public int Read(Span<short> buffer)
        {
            if (_floats.Length < buffer.Length)
            {
                _floats = new float[buffer.Length];
            }

            int got = input.Read(_floats.AsSpan(0, buffer.Length));
            for (int i = 0; i < got; i++)
            {
                buffer[i] = (short)Math.Clamp(MathF.Round(_floats[i] * 32767f), short.MinValue, short.MaxValue);
            }

            return got;
        }

        public void Dispose()
        {
            // The FlexRuntime owns the input; nothing to dispose here.
        }
    }
}
