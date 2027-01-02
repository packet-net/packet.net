using Microsoft.Extensions.Logging;
using M0LTE.Dsp;
using M0LTE.Radio.Audio;
using Packet.Node.Core.Audio;
using Packet.Node.Core.Configuration;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.FlexRadio;

namespace Packet.Node.Core.Transports;

/// <summary>
/// Hosts a <see cref="SoundModemChannel"/> over a resolved audio device (an ALSA device or a
/// <c>flex:</c> FlexRadio slice): it runs the RX pump (device audio → decimate → the channel) and
/// the channel's transmitter, and exposes the channel for a consumer to drive. The ARDOP virtual
/// TNC and the POCSAG paging server both attach to the channel's receive tap and transmit queue,
/// so this is the one place the device + channel plumbing lives for those services.
/// </summary>
/// <remarks>A failed receive pump, a transmit loop that ends by itself, a PTT that will not unkey
/// or a key-up past its limit releases the PTT and cancels <see cref="Faulted"/>; the owner stops
/// or restarts whatever it serves (<see cref="SoundModemTransmitGuard"/>).</remarks>
internal sealed class SoundModemChannelHost : IAsyncDisposable
{
    /// <summary>How much audio the receive pump reads and hands to the channel at a time, for a
    /// consumer that does not ask for another size: 100 ms, which ARDOP and paging have always run
    /// on.</summary>
    internal const int DefaultReceiveBlockMilliseconds = 100;

    /// <summary>The receive block an OFDM-FM port asks for: 20 ms. A burst's header is read, and
    /// its result delivered, inside the call that finishes the block holding it, so a block holds
    /// the result back by up to its own length. Short turn-rounds are what that costs.</summary>
    internal const int ShortReceiveBlockMilliseconds = 20;

    private readonly IAudioInput _input;
    private readonly int _receiveBlockMilliseconds;
    private readonly IAudioOutput _output;
    private readonly IPttControl _ptt;
    private readonly SoundModemTransmitGuard _guard;
    private readonly IAsyncDisposable? _deviceOwner;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _blockGate = new();
    private TaskCompletionSource _blockProcessed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _rxPump;
    private Task? _transmitter;
    private int _disposed;
    private readonly ILogger? _logger;
    private readonly string _endpoint;
    private readonly SoundCardSession? _card;

    /// <summary>The sound card's levels, or null for a device that has none.</summary>
    internal SoundCardSession? Card => _card;

    private readonly TimeProvider _time;
    private readonly TaskCompletionSource _rxExited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Cancelled, once, when the device has failed. The PTT is already released.</summary>
    public CancellationToken Faulted => _guard.Faulted;

    /// <summary>The longest one key-up may run.</summary>
    internal TimeSpan KeyUpLimit => _guard.Limit;

    /// <summary>What failed, once <see cref="Faulted"/> is cancelled.</summary>
    public string? FaultReason => _guard.FaultReason;

    /// <summary>The hosted channel - attach receive taps and enqueue transmits here.</summary>
    public SoundModemChannel Channel { get; }

    /// <summary>Test seam: builds the audio endpoints for a device name without opening hardware.
    /// Null: the real ALSA or Flex open. A test sets a fake here and calls <see cref="OpenAsync"/>
    /// or <see cref="PrepareAsync"/> themselves, so each one's start decision is exercised rather
    /// than a seam that replaces the whole device open.</summary>
    internal static Func<string, int, int, (IAudioInput Input, IAudioOutput Output, IPttControl Ptt)>? DeviceEndpoints { get; set; }

    /// <summary>Test seam: opens the ALSA capture, so the real open order can be exercised.</summary>
    internal static Func<string, int, IAudioInput>? CaptureOpener { get; set; }

    private SoundModemChannelHost(
        int dspRate, IAudioInput input, IAudioOutput output, IPttControl ptt, IAsyncDisposable? deviceOwner,
        TimeProvider? time, int receiveBlockMilliseconds, IChannelBusySource? busySource,
        ILogger? logger, string endpoint, TimeSpan? keyUpLimit, SoundCardSession? card = null, double? burstPeak = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(receiveBlockMilliseconds, 1);

        if (input.SampleRate % dspRate != 0)
        {
            throw new ArgumentException(
                $"device input rate {input.SampleRate} is not a multiple of the DSP rate {dspRate}", nameof(input));
        }

        if (output.SampleRate != dspRate)
        {
            throw new ArgumentException(
                $"device output rate {output.SampleRate} != DSP rate {dspRate}", nameof(output));
        }

        _input = input;
        _output = output;
        _ptt = ptt;
        _logger = logger;
        _endpoint = endpoint;
        _time = time ?? TimeProvider.System;
        _guard = new SoundModemTransmitGuard(
            ptt, time, keyUpLimit ?? SoundModemTransmitGuard.FallbackKeyUpLimit, logger, endpoint);
        _deviceOwner = deviceOwner;
        _receiveBlockMilliseconds = receiveBlockMilliseconds;
        Channel = new SoundModemChannel(dspRate, time, channelBusySource: busySource);
        SoundModemDevices.LogPttFailures(Channel, logger, endpoint);
        _card = card;
        _card?.Attach(Channel, _guard.ExtendKeyUp, burstPeak ?? SoundCardSession.DefaultBurstPeak);
    }

    /// <summary>
    /// Builds the host over explicit audio endpoints (the test seam) without starting it: the
    /// caller finishes its own construction and then calls <see cref="Start"/>, so a failure
    /// before the pumps run leaves no thread behind. The transport owns the endpoints from here.
    /// <paramref name="busySource"/> is the channel's carrier indication from outside the audio
    /// (the radio's), fixed for the channel's life; null leaves it on its own detection.
    /// </summary>
    internal static SoundModemChannelHost Prepare(
        int dspRate, IAudioInput input, IAudioOutput output, IPttControl ptt, TimeProvider? time = null,
        int receiveBlockMilliseconds = DefaultReceiveBlockMilliseconds, IChannelBusySource? busySource = null,
        ILogger? logger = null, string endpoint = "sound card", TimeSpan? keyUpLimit = null)
        => new(dspRate, input, output, ptt, deviceOwner: null, time, receiveBlockMilliseconds, busySource,
            logger, endpoint, keyUpLimit);

    /// <summary>Starts the RX pump and the channel's transmitter. Once only.</summary>
    internal void Start()
    {
        if (_rxPump is not null)
        {
            throw new InvalidOperationException("the channel host is already running");
        }

        _transmitter = Channel.RunTransmitterAsync(_output, _guard, _stopping.Token);
        _ = _guard.WatchAsync(_transmitter, _stopping.Token);
        _rxPump = new Thread(RxPump) { IsBackground = true, Name = "soundmodem-host-rx" };
        _rxPump.Start();
    }

    /// <summary>Opens the device backend (ALSA, or a <c>flex:</c> FlexRadio slice) and starts the
    /// channel host at <paramref name="dspRate"/>. On any failure the partially-opened device is
    /// released before the exception propagates.</summary>
    public static Task<SoundModemChannelHost> OpenAsync(
        string device,
        int dspRate,
        int captureRate,
        string pttSpec,
        SoundModemFlexConfig? flex,
        int flexPacketBuffer,
        CancellationToken cancellationToken,
        TimeProvider? time = null,
        ILogger? logger = null,
        TimeSpan? keyUpLimit = null,
        SoundCardLevelService? levels = null)
        => OpenCoreAsync(
            device, dspRate, captureRate, pttSpec, flex, flexPacketBuffer, start: true, time: time,
            DefaultReceiveBlockMilliseconds, busySource: null, logger, keyUpLimit, levels, burstPeak: null,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Opens the device backend and builds the host WITHOUT starting its pumps. A consumer that
    /// owns the start (the OFDM-FM transport finishes its own construction first, then starts
    /// once) uses this; <see cref="OpenAsync"/> is this plus the start.
    /// </summary>
    internal static Task<SoundModemChannelHost> PrepareAsync(
        string device,
        int dspRate,
        int captureRate,
        string pttSpec,
        SoundModemFlexConfig? flex,
        int flexPacketBuffer,
        CancellationToken cancellationToken,
        TimeProvider? time = null,
        int receiveBlockMilliseconds = DefaultReceiveBlockMilliseconds,
        IChannelBusySource? busySource = null,
        ILogger? logger = null,
        TimeSpan? keyUpLimit = null,
        SoundCardLevelService? levels = null,
        double? burstPeak = null)
        => OpenCoreAsync(
            device, dspRate, captureRate, pttSpec, flex, flexPacketBuffer, start: false, time: time,
            receiveBlockMilliseconds, busySource, logger, keyUpLimit, levels, burstPeak,
            cancellationToken: cancellationToken);

    private static async Task<SoundModemChannelHost> OpenCoreAsync(
        string device,
        int dspRate,
        int captureRate,
        string pttSpec,
        SoundModemFlexConfig? flex,
        int flexPacketBuffer,
        bool start,
        TimeProvider? time,
        int receiveBlockMilliseconds,
        IChannelBusySource? busySource,
        ILogger? logger,
        TimeSpan? keyUpLimit,
        SoundCardLevelService? levels,
        double? burstPeak,
        CancellationToken cancellationToken)
    {
        // Before the card is opened, so that nothing is heard or sent at another level.
        SoundCardSession? card = levels?.Open(device);
        try
        {
            return await OpenCardAsync().ConfigureAwait(false);
        }
        catch
        {
            card?.Dispose();
            throw;
        }

        SoundModemChannelHost Build(IAudioInput i, IAudioOutput o, IPttControl p, IAsyncDisposable? owner)
            => Started(
                new SoundModemChannelHost(
                    dspRate, i, card?.Wrap(o) ?? o, p, owner, time, receiveBlockMilliseconds, busySource, logger, device,
                    keyUpLimit, card, burstPeak),
                start);

        async Task<SoundModemChannelHost> OpenCardAsync()
        {
            if (DeviceEndpoints is { } endpoints)
            {
                (IAudioInput fakeInput, IAudioOutput fakeOutput, IPttControl fakePtt) =
                    endpoints(device, dspRate, captureRate);
                return Build(fakeInput, fakeOutput, fakePtt, owner: null);
            }

            if (SoundModemFlexDevice.IsFlex(device))
            {
                FlexRuntime? runtime = null;
                try
                {
                    runtime = await SoundModemFlexDevice
                        .OpenAsync(device, dspRate, flex, flexPacketBuffer, cancellationToken)
                        .ConfigureAwait(false);
                    // The FlexRuntime owns Input/Output/Ptt and keys the radio itself.
                    return Build(runtime.Input, runtime.Output, runtime.Ptt, runtime);
                }
                catch
                {
                    if (runtime is not null)
                    {
                        await runtime.DisposeAsync().ConfigureAwait(false);
                    }

                    throw;
                }
            }

            (IPttControl ptt, IAudioInput input, IAudioOutput output) = SoundModemDevices.Open(
                pttSpec,
                () => CaptureOpener is { } opener ? opener(device, captureRate) : new AlsaAudioInput(device, captureRate),
                // Cards commonly refuse a direct 12 kHz playback open; play at the card-native capture
                // rate through the image-rejecting upsampler instead.
                () => captureRate == dspRate
                    ? new AlsaAudioOutput(device, dspRate)
                    : new UpsamplingAudioOutput(new AlsaAudioOutput(device, captureRate), dspRate));
            try
            {
                return Build(input, output, ptt, owner: null);
            }
            catch
            {
                SoundModemDevices.Release(output, logger, device, "audio output");
                SoundModemDevices.Release(input, logger, device, "audio input");
                SoundModemDevices.Release(ptt, logger, device, "PTT");
                throw;
            }
        }
    }

    /// <summary>Starts a built host when the caller asked. A start-up failure disposes the endpoints here.</summary>
    private static SoundModemChannelHost Started(SoundModemChannelHost host, bool start)
    {
        if (!start)
        {
            return host;
        }

        try
        {
            host.Start();
            return host;
        }
        catch
        {
            host.DisposeEndpoints();
            throw;
        }
    }

    private void RxPump()
    {
        try
        {
            Pump();
        }
        catch (Exception) when (_stopping.IsCancellationRequested)
        {
            // Disposal races (device closed under us) are expected on the way out.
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
        int dspRate = Channel.SampleRate;
        int factor = _input.SampleRate / dspRate;
        Decimator? decimator = factor > 1 ? new Decimator(_input.SampleRate, factor) : null;
        var block = new float[Math.Max(1, (int)((long)_input.SampleRate * _receiveBlockMilliseconds / 1000))];
        var dsp = new float[decimator?.MaxOutput(block.Length) ?? block.Length];
        while (!_stopping.IsCancellationRequested)
        {
            int got = _input.Read(block);
            if (got <= 0)
            {
                // End of stream (e.g. a closing mock source); idle briefly rather than spin.
                if (_stopping.Token.WaitHandle.WaitOne(20))
                {
                    return;
                }

                continue;
            }

            _card?.Hear(block.AsSpan(0, got), _input.SampleRate);
            if (decimator is null)
            {
                Channel.ProcessReceive(block.AsSpan(0, got));
            }
            else
            {
                int produced = decimator.Process(block.AsSpan(0, got), dsp);
                Channel.ProcessReceive(dsp.AsSpan(0, produced));
            }

            // After ProcessReceive has returned, every modem, tap and handler has finished
            // with this block. A test that feeds the channel by hand waits on this rather
            // than on a count of blocks it has offered, so the fake clock can advance only
            // as far as the DSP has actually run.
            NoteBlockProcessed();
        }
    }

    /// <summary>
    /// A task that completes once the receive pump has finished with the next block of audio.
    /// Take it before feeding a block: a block fed afterwards completes this task, and a block
    /// already in flight completes it too, so the caller may be at most one block behind.
    /// </summary>
    internal Task NextBlockProcessed()
    {
        lock (_blockGate)
        {
            return _blockProcessed.Task;
        }
    }

    /// <summary>Completes the wait for a processed block and arms the next one.</summary>
    private void NoteBlockProcessed()
    {
        TaskCompletionSource done;
        lock (_blockGate)
        {
            done = _blockProcessed;
            _blockProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        done.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _card?.Dispose();

        // Cancelled inline, so the bounded wait below is on the clock before this first yields.
#pragma warning disable CA1849
        _stopping.Cancel();
#pragma warning restore CA1849
        bool stopped = await _guard.StopTransmitterAsync(_transmitter).ConfigureAwait(false);

        if (_rxPump is not null)
        {
            // The pump says when it has gone. The bound is only for a read that never returns.
            try
            {
                await _rxExited.Task.WaitAsync(TimeSpan.FromSeconds(2), _time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        await ReleaseEndpointsAsync(stopped).ConfigureAwait(false);
        _stopping.Dispose();
    }

    /// <summary>Releases the audio endpoints of a host that never started, and marks it disposed.</summary>
    private void DisposeEndpoints()
    {
        _disposed = 1;
        _stopping.Dispose();
        ReleaseEndpointsAsync(transmitterStopped: true).AsTask().GetAwaiter().GetResult();
    }

    private async ValueTask ReleaseEndpointsAsync(bool transmitterStopped)
    {
        if (_deviceOwner is not null)
        {
            // The device (a FlexRuntime) owns Input/Output/Ptt - dispose it, not them.
            await _guard.CloseAsync(() => SoundModemDevices.ReleaseOwnerAsync(_deviceOwner, _logger, _endpoint))
                .ConfigureAwait(false);
            return;
        }

        SoundModemDevices.Release(_input, _logger, _endpoint, "audio input");
        if (transmitterStopped)
        {
            SoundModemDevices.Release(_output, _logger, _endpoint, "audio output");
        }
        else
        {
            // Closing an ALSA handle under a write in progress is not safe; close it on return.
            _ = _transmitter!.ContinueWith(
                _ => SoundModemDevices.Release(_output, _logger, _endpoint, "audio output"),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        await _guard.CloseAsync(() =>
        {
            SoundModemDevices.Release(_ptt, _logger, _endpoint, "PTT");
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
    }
}
