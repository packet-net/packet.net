using M0LTE.OfdmFm;
using M0LTE.Radio.Audio;
using Packet.Ax25.Transport;
using Packet.Node.Core.Configuration;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.Node.Core.Transports;

/// <summary>
/// The <c>kind: ofdm-fm</c> port: the adaptive OFDM-FM station (pdn-soundmodem's
/// <see cref="OfdmFmStationHost"/>) hosted in the node's own process over one audio device, with
/// the station's frame port presented to the AX.25 stack as a plain
/// <see cref="IAx25Transport"/> and <see cref="ITxCompletionTransport"/>.
/// </summary>
/// <remarks>
/// <para><b>What it owns.</b> A <see cref="SoundModemChannelHost"/> at 48 kHz (the RX pump and the
/// channel's transmitter over the audio device), the station over that channel, the station's
/// frame port, the public AX.25 transport over the port, and the per-link
/// <see cref="OfdmFmLinkTuning"/> the node attaches its sessions to. Nothing else: the modem owns
/// channel access, so this class deliberately does not implement <c>ICarrierSense</c> or
/// <c>ICsmaChannelParams</c>, and there is no KISS modem in the path.</para>
/// <para><b>Identity.</b> The station only listens until <see cref="SetIdentity"/> accepts a
/// callsign; a send before that faults with the station's <c>NoIdentityException</c> and keys
/// nothing. The callsign is the licence callsign, not an address, so the SSID is dropped by the
/// caller.</para>
/// <para><b>Threads.</b> The station raises its events on the receive thread inside its lock. The
/// frame port and the AX.25 transport follow the pdn-soundmodem rule that a handler only copies
/// what it was given and never calls the host; this class adds no handler of its own beyond what
/// those two install.</para>
/// </remarks>
public sealed class OfdmFmPortTransport : IAx25Transport, ITxCompletionTransport
{
    /// <summary>The station's DSP and audio rate, fixed by the modem.</summary>
    public const int SampleRate = 48_000;

    /// <summary>The station's sub-channel on its channel. A port has the channel to itself.</summary>
    private const int SubChannel = 0;

    private readonly SoundModemChannelHost _channelHost;
    private readonly OfdmFmStationHost _host;
    private readonly OfdmFmFramePort _port;
    private readonly OfdmFmAx25Transport _frames;
    private readonly OfdmFmLinkTuning _tuning;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>
    /// Builds the transport over explicit audio endpoints and starts it: the test seam, as
    /// <see cref="SoundModemFrameTransport"/> has. The transport owns the endpoints from here.
    /// </summary>
    /// <param name="input">Capture, at 48 kHz or a multiple of it.</param>
    /// <param name="output">Playback, at 48 kHz.</param>
    /// <param name="ptt">The transmitter's keying line.</param>
    /// <param name="timeProvider">The clock the station, the channel and the frame times use. Null:
    /// the system's.</param>
    /// <param name="options">Station settings. The transport sets the clock and the sub-channel;
    /// everything else is the caller's.</param>
    /// <param name="random">The station's source of random choices. Null: a fresh unseeded one. A
    /// test passes a seeded one.</param>
    public OfdmFmPortTransport(
        IAudioInput input,
        IAudioOutput output,
        IPttControl ptt,
        TimeProvider? timeProvider = null,
        OfdmFmStationHostOptions? options = null,
        Random? random = null)
        : this(SoundModemChannelHost.Prepare(SampleRate, input, output, ptt, timeProvider), timeProvider, options, random)
    {
    }

    /// <summary>Builds over an audio device that is open but not yet running, and starts it. A
    /// failure releases whatever was built, the device included.</summary>
    internal OfdmFmPortTransport(
        SoundModemChannelHost channelHost,
        TimeProvider? timeProvider,
        OfdmFmStationHostOptions? options,
        Random? random)
    {
        ArgumentNullException.ThrowIfNull(channelHost);
        _channelHost = channelHost;
        _time = timeProvider ?? TimeProvider.System;

        OfdmFmStationHost? host = null;
        OfdmFmLinkTuning? tuning = null;
        OfdmFmFramePort? port = null;
        OfdmFmAx25Transport? frames = null;
        try
        {
            // The tuning goes before the frame port and the transport, so the timer for a burst is
            // set before the port's report of that burst completes the send the stack awaits.
            host = new OfdmFmStationHost(channelHost.Channel, random ?? new Random(), Settings(options, _time));
            tuning = new OfdmFmLinkTuning(host);
            port = OfdmFmFramePort.Attach(channelHost.Channel, SubChannel, host);
            frames = new OfdmFmAx25Transport(port, host, channelHost.Channel, SubChannel, _time);
            channelHost.Start();
        }
        catch
        {
            if (frames is not null)
            {
                frames.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            port?.Dispose();
            tuning?.Dispose();
            host?.Dispose();
            channelHost.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        _host = host!;
        _tuning = tuning!;
        _port = port!;
        _frames = frames!;
    }

    /// <summary>
    /// Opens an <c>ofdm-fm</c> port's audio device (ALSA) and starts the station over it. The
    /// capture rate is fixed at 48 kHz, which is what the modem runs at.
    /// </summary>
    public static async Task<OfdmFmPortTransport> OpenAsync(
        OfdmFmTransportConfig config,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        SoundModemChannelHost channel = await SoundModemChannelHost
            .OpenAsync(config.Device, SampleRate, SampleRate, config.Ptt, flex: null, flexPacketBuffer: 0, cancellationToken, timeProvider)
            .ConfigureAwait(false);
        try
        {
            var options = new OfdmFmStationHostOptions { OccupiedBandwidthKhz = config.OccupiedBandwidthKhz };
            return new OfdmFmPortTransport(channel, timeProvider, options, random: null);
        }
        catch
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The channel the station listens on, for a test that sets the access parameters or
    /// waits on its queue. Not part of the port's surface.</summary>
    internal SoundModemChannel Channel => _channelHost.Channel;

    /// <summary>The station, for a test that watches what the modem reported. Not part of the
    /// port's surface.</summary>
    internal OfdmFmStationHost Station => _host;

    /// <summary>The frame port, for a test that watches what the stack was handed. Not part of the
    /// port's surface.</summary>
    internal OfdmFmFramePort FramePort => _port;

    /// <summary>The per-link tuner. The supervisor attaches each session to it when the tuner
    /// wiring lands (plan-962 A5); the node reads it from outside a host event.</summary>
    internal OfdmFmLinkTuning Tuning => _tuning;

    /// <summary>
    /// The station's settings with this transport's clock and sub-channel forced. The station's
    /// options are a class and not a record, so every setting is copied by hand: a setting added
    /// to <see cref="OfdmFmStationHostOptions"/> must be added here too, or a caller's value is
    /// silently lost.
    /// </summary>
    private static OfdmFmStationHostOptions Settings(OfdmFmStationHostOptions? options, TimeProvider time)
    {
        options ??= new OfdmFmStationHostOptions();
        return new OfdmFmStationHostOptions
        {
            RunJobsInline = options.RunJobsInline,
            WorkerCount = options.WorkerCount,
            SubChannel = SubChannel,
            LeadInMilliseconds = options.LeadInMilliseconds,
            MorseToneHz = options.MorseToneHz,
            MorseWordsPerMinute = options.MorseWordsPerMinute,
            MorseAmplitude = options.MorseAmplitude,
            BurstLevelDb = options.BurstLevelDb,
            LastIdentification = options.LastIdentification,
            LastMorseIdentification = options.LastMorseIdentification,
            IdentificationInterval = options.IdentificationInterval,
            MorseIdentificationInterval = options.MorseIdentificationInterval,
            TimeProvider = time,
            OccupiedBandwidthKhz = options.OccupiedBandwidthKhz,
        };
    }

    /// <summary>
    /// Gives the station the callsign it transmits as. Until one is accepted the station only
    /// listens and a send faults. A different callsign later is refused: the station keeps the
    /// first. Takes the host's lock, so call it from outside the host's events.
    /// </summary>
    public IdentityResult SetIdentity(string callsign) => _host.SetIdentity(callsign);

    /// <inheritdoc />
    public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        => _frames.SendAsync(ax25, cancellationToken);

    /// <inheritdoc />
    public Task<TxCompletion> SendAwaitingCompletionAsync(
        ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => _frames.SendAwaitingCompletionAsync(ax25, timeout, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default)
        => _frames.ReceiveAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        // The stack's side first (it unsubscribes from the host), then the port, the tuning and the
        // station, and the audio device last: the transmitter may still be keyed until it stops.
        await _frames.DisposeAsync().ConfigureAwait(false);
        _port.Dispose();
        _tuning.Dispose();
        _host.Dispose();
        await _channelHost.DisposeAsync().ConfigureAwait(false);
    }
}
