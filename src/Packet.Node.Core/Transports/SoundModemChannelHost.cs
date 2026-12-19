using M0LTE.Dsp;
using M0LTE.Radio.Audio;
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
    private readonly IAsyncDisposable? _deviceOwner;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _blockGate = new();
    private TaskCompletionSource _blockProcessed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _rxPump;
    private Task? _transmitter;
    private bool _disposed;

    /// <summary>The hosted channel - attach receive taps and enqueue transmits here.</summary>
    public SoundModemChannel Channel { get; }

    /// <summary>Test seam: builds the audio endpoints for a device name without opening hardware.
    /// Null: the real ALSA or Flex open. A test sets a fake here and calls <see cref="OpenAsync"/>
    /// or <see cref="PrepareAsync"/> themselves, so each one's start decision is exercised rather
    /// than a seam that replaces the whole device open.</summary>
    internal static Func<string, int, int, (IAudioInput Input, IAudioOutput Output, IPttControl Ptt)>? DeviceEndpoints { get; set; }

    private SoundModemChannelHost(
        int dspRate, IAudioInput input, IAudioOutput output, IPttControl ptt, IAsyncDisposable? deviceOwner,
        TimeProvider? time, int receiveBlockMilliseconds, IChannelBusySource? busySource)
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
        _deviceOwner = deviceOwner;
        _receiveBlockMilliseconds = receiveBlockMilliseconds;
        Channel = new SoundModemChannel(dspRate, time, channelBusySource: busySource);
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
        int receiveBlockMilliseconds = DefaultReceiveBlockMilliseconds, IChannelBusySource? busySource = null)
        => new(dspRate, input, output, ptt, deviceOwner: null, time, receiveBlockMilliseconds, busySource);

    /// <summary>Starts the RX pump and the channel's transmitter. Once only.</summary>
    internal void Start()
    {
        if (_rxPump is not null)
        {
            throw new InvalidOperationException("the channel host is already running");
        }

        _transmitter = Channel.RunTransmitterAsync(_output, _ptt, _stopping.Token);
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
        TimeProvider? time = null)
        => OpenCoreAsync(
            device, dspRate, captureRate, pttSpec, flex, flexPacketBuffer, start: true, time: time,
            DefaultReceiveBlockMilliseconds, busySource: null, cancellationToken: cancellationToken);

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
        IChannelBusySource? busySource = null)
        => OpenCoreAsync(
            device, dspRate, captureRate, pttSpec, flex, flexPacketBuffer, start: false, time: time,
            receiveBlockMilliseconds, busySource, cancellationToken: cancellationToken);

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
        CancellationToken cancellationToken)
    {
        if (DeviceEndpoints is { } endpoints)
        {
            (IAudioInput fakeInput, IAudioOutput fakeOutput, IPttControl fakePtt) =
                endpoints(device, dspRate, captureRate);
            return Started(dspRate, fakeInput, fakeOutput, fakePtt, deviceOwner: null, time, receiveBlockMilliseconds, busySource, start);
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
                return Started(dspRate, runtime.Input, runtime.Output, runtime.Ptt, deviceOwner: runtime, time, receiveBlockMilliseconds, busySource, start);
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

        AlsaAudioInput? input = null;
        IAudioOutput? output = null;
        IPttControl? ptt = null;
        try
        {
            input = new AlsaAudioInput(device, captureRate);
            // Cards commonly refuse a direct 12 kHz playback open; play at the card-native capture
            // rate through the image-rejecting upsampler instead.
            output = captureRate == dspRate
                ? new AlsaAudioOutput(device, dspRate)
                : new UpsamplingAudioOutput(new AlsaAudioOutput(device, captureRate), dspRate);
            ptt = SoundModemPtt.Create(pttSpec);
            return Started(dspRate, input, output, ptt, deviceOwner: null, time, receiveBlockMilliseconds, busySource, start);
        }
        catch
        {
            (ptt as IDisposable)?.Dispose();
            (output as IDisposable)?.Dispose();
            input?.Dispose();
            throw;
        }
    }

    /// <summary>Builds over a device that is open, and starts it when the caller asked. A start-up failure disposes the endpoints here.</summary>
    private static SoundModemChannelHost Started(
        int dspRate, IAudioInput input, IAudioOutput output, IPttControl ptt, IAsyncDisposable? deviceOwner,
        TimeProvider? time, int receiveBlockMilliseconds, IChannelBusySource? busySource, bool start)
    {
        var host = new SoundModemChannelHost(dspRate, input, output, ptt, deviceOwner, time, receiveBlockMilliseconds, busySource);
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
        int dspRate = Channel.SampleRate;
        int factor = _input.SampleRate / dspRate;
        Decimator? decimator = factor > 1 ? new Decimator(_input.SampleRate, factor) : null;
        var block = new float[Math.Max(1, (int)((long)_input.SampleRate * _receiveBlockMilliseconds / 1000))];
        var dsp = new float[decimator?.MaxOutput(block.Length) ?? block.Length];
        try
        {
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
        catch (Exception) when (_stopping.IsCancellationRequested)
        {
            // Disposal races (device closed under us) are expected on the way out.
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_transmitter is { } transmitter)
        {
            try
            {
                await transmitter.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _rxPump?.Join(TimeSpan.FromSeconds(2));

        await ReleaseEndpointsAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }

    /// <summary>Releases the audio endpoints of a host that never started, and marks it disposed.</summary>
    private void DisposeEndpoints()
    {
        _disposed = true;
        _stopping.Dispose();
        if (_deviceOwner is not null)
        {
            _deviceOwner.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return;
        }

        (_input as IDisposable)?.Dispose();
        (_output as IDisposable)?.Dispose();
        (_ptt as IDisposable)?.Dispose();
    }

    private async ValueTask ReleaseEndpointsAsync()
    {
        if (_deviceOwner is not null)
        {
            // The device (a FlexRuntime) owns Input/Output/Ptt - dispose it, not them.
            await _deviceOwner.DisposeAsync().ConfigureAwait(false);
            return;
        }

        (_input as IDisposable)?.Dispose();
        (_output as IDisposable)?.Dispose();
        (_ptt as IDisposable)?.Dispose();
    }
}
