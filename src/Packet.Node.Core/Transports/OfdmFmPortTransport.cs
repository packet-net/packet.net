using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using M0LTE.OfdmFm;
using M0LTE.Radio.Audio;
using Packet.Ax25.ModemHost;
using Packet.Ax25.Transport;
using Packet.Node.Core.Audio;
using Packet.Node.Core.Configuration;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;

namespace Packet.Node.Core.Transports;

/// <summary>
/// The <c>kind: ofdm-fm</c> port: the adaptive OFDM-FM station (pdn-soundmodem's
/// <see cref="OfdmFmStationHost"/>) hosted in the node's own process over one audio device, with
/// the station's frame port presented to the AX.25 stack as a plain
/// <see cref="IAx25Transport"/>, <see cref="ITxCompletionTransport"/> and <see cref="ILinkAdvisor"/>.
/// </summary>
/// <remarks>
/// <para><b>What it owns.</b> A <see cref="SoundModemChannelHost"/> at 48 kHz (the RX pump and the
/// channel's transmitter over the audio device), the station over that channel, and over the
/// station (as an <c>IPacketModem</c>) the package's <c>Packet.Ax25.OfdmFm</c> pieces: the frame port,
/// the public AX.25 transport over the port, and the per-link
/// <see cref="OfdmFmLinkTuning"/> the node attaches its sessions to. Nothing else: the modem owns
/// channel access, so this class deliberately does not implement <c>ICarrierSense</c> or
/// <c>ICsmaChannelParams</c>, and there is no KISS modem in the path.</para>
/// <para><b>What it tells the layers above.</b> It is an <see cref="ILinkRateSource"/>: the
/// station's rate each way and reply wait for a neighbour, which NET/ROM uses to keep its level 4
/// retransmit timeout above the link's own T1 and to show the rate beside a neighbour (plan-962
/// A7). A read comes from the tuning's own copy of the last link state, never from the station,
/// and a change is announced from the station's link-state event with the peer's callsign.</para>
/// <para><b>Identity.</b> The station only listens until <see cref="SetIdentity"/> accepts a
/// callsign; a send before that faults with the package's <c>ModemNoIdentityException</c> and keys
/// nothing. The callsign is the licence callsign, not an address, so the SSID is dropped by the
/// caller. A callsign change is a different station, so the port is restarted.</para>
/// <para><b>Identification.</b> In band only: the node does not send audible Morse, so the
/// station's Morse interval is forced to zero here whatever the caller's options say. The time of
/// the last identification is kept in an <see cref="IdentificationNote"/> under
/// <c>ofdm-fm/</c> in the node's states directory, read before the station is built (so a node
/// restarted inside the interval does not identify again) and written when the station starts one,
/// off the host's thread.</para>
/// <para><b>The link advisor.</b> The frame transport's <see cref="ILinkAdvisor"/> facet (busy, burst finished,
/// per-peer advice) is forwarded as it is, so the AX.25 listener, which looks for the facet on the transport
/// it is given, holds its timers while the channel is busy or a burst is still being decoded and acknowledges
/// when a burst has finished. A wrapper that hid it would turn all of that off. The transport's one warning (a
/// received burst the stack never finished with, released at its bound) is logged as one line.</para>
/// <para><b>Threads.</b> The station raises its events on the receive thread inside its lock. The
/// frame port and the AX.25 transport follow the package's rule that a handler only copies
/// what it was given and never calls the host; this class's handlers do the same.</para>
/// </remarks>
public sealed partial class OfdmFmPortTransport : IAx25Transport, ITxCompletionTransport, ILinkAdvisor, ILinkRateSource
{
    /// <summary>The station's DSP and audio rate, fixed by the modem.</summary>
    public const int SampleRate = 48_000;

    /// <summary>The station's sub-channel on its channel. A port has the channel to itself.</summary>
    private const int SubChannel = 0;

    /// <summary>What the station's bursts peak at, a fraction of full scale: the renderer holds them
    /// to it.</summary>
    internal const double BurstPeak = 0.95;

    /// <summary>Test seam: where <see cref="OpenAsync(OfdmFmTransportConfig, string?, string?, TimeProvider?, ILogger?, CancellationToken)"/>
    /// gets its device. Null: the real prepared ALSA or Flex open. A test sets a fake here and
    /// calls the public open, so the whole production path is exercised - including the choice of
    /// a host that has not been started, which the constructor starts once. The seam must build
    /// the channel over the busy source it is given (the port's radio carrier).</summary>
    internal static Func<OfdmFmTransportConfig, TimeProvider?, IChannelBusySource, CancellationToken, Task<SoundModemChannelHost>>? DeviceOpener { get; set; }

    private readonly SoundModemChannelHost _channelHost;
    private readonly OfdmFmStationHost _host;
    private readonly ModemFramePort _port;
    private readonly ModemAx25Transport _frames;
    private readonly OfdmFmLinkTuning _tuning;
    private readonly IdentificationNote? _note;
    private readonly RawCaptureWriter? _rawCapture;
    private readonly RadioCarrier _carrier;
    private readonly string _endpoint;
    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<DateTimeOffset> _noteWritten =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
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
    /// <param name="options">Station settings. The transport sets the clock, the sub-channel and
    /// the Morse off; everything else is the caller's.</param>
    /// <param name="random">The station's source of random choices. Null: a fresh unseeded one. A
    /// test passes a seeded one.</param>
    /// <param name="callsign">The station's callsign, base only, for the identification note. Null:
    /// no note is kept.</param>
    /// <param name="stateDirectory">The states directory the note lives under. Null: the process's
    /// working directory, which is the node's state directory on the packaged service.</param>
    /// <param name="logger">Where a refused frame and a failed note write are said. Null: nowhere.</param>
    /// <param name="rawCapture">Optional bench raw capture of the channel's receive audio. Null: off.</param>
    public OfdmFmPortTransport(
        IAudioInput input,
        IAudioOutput output,
        IPttControl ptt,
        TimeProvider? timeProvider = null,
        OfdmFmStationHostOptions? options = null,
        Random? random = null,
        string? callsign = null,
        string? stateDirectory = null,
        ILogger? logger = null,
        OfdmFmRawCaptureConfig? rawCapture = null)
        : this(
            new RadioCarrier(timeProvider, logger),
            input,
            output,
            ptt,
            timeProvider,
            options,
            random,
            callsign,
            stateDirectory,
            logger,
            rawCapture)
    {
    }

    private const string TestDevice = "test";

    private OfdmFmPortTransport(
        RadioCarrier carrier,
        IAudioInput input,
        IAudioOutput output,
        IPttControl ptt,
        TimeProvider? timeProvider,
        OfdmFmStationHostOptions? options,
        Random? random,
        string? callsign,
        string? stateDirectory,
        ILogger? logger,
        OfdmFmRawCaptureConfig? rawCapture)
        : this(
            SoundModemChannelHost.Prepare(
                SampleRate, input, output, ptt, timeProvider,
                SoundModemChannelHost.ShortReceiveBlockMilliseconds, carrier,
                logger, EndpointFor(TestDevice), SoundModemTransmitGuard.OfdmFmKeyUpLimit),
            carrier,
            timeProvider,
            options,
            random,
            callsign,
            device: TestDevice,
            stateDirectory,
            logger,
            rawCapture)
    {
    }

    /// <summary>Builds over an audio device that is open but not yet running, and starts it. A
    /// failure releases whatever was built, the device included. <paramref name="carrier"/> is the
    /// busy source the channel was built over.</summary>
    internal OfdmFmPortTransport(
        SoundModemChannelHost channelHost,
        RadioCarrier carrier,
        TimeProvider? timeProvider,
        OfdmFmStationHostOptions? options,
        Random? random,
        string? callsign,
        string device,
        string? stateDirectory,
        ILogger? logger,
        OfdmFmRawCaptureConfig? rawCapture)
    {
        ArgumentNullException.ThrowIfNull(channelHost);
        ArgumentNullException.ThrowIfNull(carrier);
        _channelHost = channelHost;
        _carrier = carrier;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _endpoint = EndpointFor(device);
        _note = callsign is { Length: > 0 }
            ? new IdentificationNote(
                Path.Combine(
                    stateDirectory ?? Directory.GetCurrentDirectory(),
                    "ofdm-fm",
                    IdentificationNote.FileName(callsign, device)),
                _time,
                Say)
            : null;

        OfdmFmStationHost? host = null;
        OfdmFmLinkTuning? tuning = null;
        ModemFramePort? port = null;
        ModemAx25Transport? frames = null;
        RawCaptureWriter? capture = null;
        try
        {
            if (!ReferenceEquals(channelHost.Channel.BusySource, carrier))
            {
                throw new InvalidOperationException("the ofdm-fm channel was not built over the port's radio carrier");
            }

            // The tuning goes before the frame port and the transport, so the timer for a burst is
            // set before the port's report of that burst completes the send the stack awaits.
            host = new OfdmFmStationHost(channelHost.Channel, random ?? new Random(), Settings(options, _time, _note));
            tuning = OfdmFmLinkTuning.TryCreate(host)
                ?? throw new InvalidOperationException("the ofdm-fm station does not state the capabilities the link tuning needs");
            port = ModemFramePort.Attach(host);
            frames = new ModemAx25Transport(port, host, _time);
            if (rawCapture is not null)
            {
                capture = new RawCaptureWriter(
                    rawCapture.Path, rawCapture.MaxBytes, rawCapture.ChunkMinutes, SampleRate, _time);
                RawCaptureWriter writer = capture;
                writer.Failed = message => Say($"{_endpoint}: {message}");
                channelHost.Channel.AddReceiveTap(writer.Process);
                channelHost.Channel.KeyedReceiveBlock += writer.ProcessKeyed;
                if (_logger is not null)
                {
                    LogRawCapture(
                        _logger, _endpoint, rawCapture.Path, rawCapture.ChunkMinutes,
                        rawCapture.MaxBytes / (1024.0 * 1024 * 1024));
                }
            }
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
            capture?.Dispose();
            throw;
        }

        _host = host!;
        _tuning = tuning!;
        _port = port!;
        _frames = frames!;
        _rawCapture = capture;

        // The station does its own listening, so without a radio's carrier the channel has nothing to ask.
        _channelHost.Card?.ListenTo(() => Busy);
        _host.IdentificationStarted += OnIdentificationStarted;
        _host.LinkState += OnLinkStateForRates;
        _frames.Refused += OnRefused;
        _frames.Warning += OnBoundReleased;
        _frames.BurstNotDecodedReported += OnBurstNotDecoded;
        _frames.BurstNotDecodedActed += OnBurstNotDecoded;
        _host.Trace += OnTrace;
        _channelHost.Faulted.Register(OnDeviceFaulted);
    }

    /// <summary>
    /// Opens an <c>ofdm-fm</c> port's audio device (ALSA) and starts the station over it. The
    /// capture rate is fixed at 48 kHz, which is what the modem runs at.
    /// </summary>
    /// <param name="config">The port's settings.</param>
    /// <param name="callsign">The node callsign, base only. Null: the station listens only, as a
    /// program that has not given it an identity.</param>
    /// <param name="stateDirectory">The states directory the identification note lives under.
    /// Null: the process's working directory.</param>
    /// <param name="timeProvider">The clock the station and the note use. Null: the system's.</param>
    /// <param name="logger">Where a refused frame and a failed note write are said.</param>
    /// <param name="levels">The sound card levels to put on the card. Null: leave it alone.</param>
    /// <param name="cancellationToken">Cancels the device open.</param>
    /// <remarks>A failure during construction releases the audio device. The constructor owns it
    /// from the moment it is built, so it must not be disposed here as well. The device open
    /// returns a host that has NOT been started: the transport finishes its own construction first
    /// and then starts the pumps once, so the host never sees a second start.</remarks>
    public static Task<OfdmFmPortTransport> OpenAsync(
        OfdmFmTransportConfig config,
        string? callsign = null,
        string? stateDirectory = null,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        SoundCardLevelService? levels = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return OpenAsync(
            config,
            callsign,
            stateDirectory,
            timeProvider,
            logger,
            (carrier, token) => DeviceOpener is { } opener
                ? opener(config, timeProvider, carrier, token)
                : SoundModemChannelHost.PrepareAsync(
                    config.Device,
                    SampleRate,
                    SampleRate,
                    config.Ptt,
                    flex: null,
                    flexPacketBuffer: 0,
                    token,
                    timeProvider,
                    SoundModemChannelHost.ShortReceiveBlockMilliseconds,
                    carrier,
                    logger,
                    SoundModemTransmitGuard.OfdmFmKeyUpLimit,
                    levels,
                    BurstPeak),
            cancellationToken);
    }

    /// <summary>
    /// The open path with its device-open seam exposed, so a test can drive the real
    /// OpenAsync-and-constructor path through a fake audio device: the seam returns a prepared
    /// (not started) channel host, exactly as the device open does.
    /// </summary>
    private static async Task<OfdmFmPortTransport> OpenAsync(
        OfdmFmTransportConfig config,
        string? callsign,
        string? stateDirectory,
        TimeProvider? timeProvider,
        ILogger? logger,
        Func<IChannelBusySource, CancellationToken, Task<SoundModemChannelHost>> prepareChannel,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(prepareChannel);
        var carrier = new RadioCarrier(timeProvider, logger);
        SoundModemChannelHost channel = await prepareChannel(carrier, cancellationToken).ConfigureAwait(false);

        var transport = new OfdmFmPortTransport(
            channel,
            carrier,
            timeProvider,
            new OfdmFmStationHostOptions { OccupiedBandwidthKhz = config.OccupiedBandwidthKhz },
            random: null,
            callsign,
            config.Device,
            stateDirectory,
            logger,
            config.RawCapture);

        if (callsign is { Length: > 0 } && transport.SetIdentity(callsign) != IdentityResult.Accepted)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"the station refused the callsign {callsign}");
        }

        return transport;
    }

    /// <summary>The channel the station listens on, for a test that sets the access parameters or
    /// waits on its queue. Not part of the port's surface.</summary>
    internal SoundModemChannel Channel => _channelHost.Channel;

    /// <summary>The port's carrier indication from its radio (#1103). The port supervisor attaches
    /// the port's open radio to it, or says why there is none. Not part of the port's surface.</summary>
    internal RadioCarrier Carrier => _carrier;

    /// <summary>The station, for a test that watches what the modem reported. Not part of the
    /// port's surface.</summary>
    internal OfdmFmStationHost Station => _host;

    /// <summary>The frame port, for a test that watches what the stack was handed. Not part of the
    /// port's surface.</summary>
    internal ModemFramePort FramePort => _port;

    /// <summary>The per-link tuner. The supervisor's <c>OfdmFmLinkMonitor</c> attaches each
    /// session to it and the node reads it from outside a host event.</summary>
    internal OfdmFmLinkTuning Tuning => _tuning;

    /// <summary>A task that completes once the receive pump has finished with the next block of
    /// audio. A test that feeds the channel by hand takes this before feeding a block and waits
    /// on it before moving the fake clock: the clock then advances only as far as the DSP has
    /// run, instead of racing ahead of it. Not part of the port's surface.</summary>
    internal Task NextBlockProcessed() => _channelHost.NextBlockProcessed();

    /// <summary>True when the stack has nothing in hand: no frame waiting for the air, none of
    /// its reports outstanding, and its receive pump parked for the next frame. A test waits on
    /// this, with <see cref="StateChanged"/>, instead of a fixed settle. False on a port whose
    /// receive stream nobody is reading, because a stack that has not started cannot be at rest.
    /// Not part of the port's surface.</summary>
    internal bool Idle => _frames.Idle;

    /// <summary>The signal for the next change of anything <see cref="Idle"/> reads. Take it
    /// before looking at <see cref="Idle"/>, never after. Not part of the port's surface.</summary>
    internal Task StateChanged() => _frames.Changed();

    /// <summary>The identification note, for a test. Null when the transport was built without a
    /// callsign. Not part of the port's surface.</summary>
    internal IdentificationNote? Note => _note;

    /// <summary>Completes when the note has been written, with the time written. A test waits on
    /// this instead of polling the file. Never completes when there is no note. Not part of the
    /// port's surface.</summary>
    internal Task<DateTimeOffset> NoteWritten => _noteWritten.Task;

    /// <summary>
    /// The station's settings with this transport's clock and sub-channel forced, the Morse
    /// switched off, and the last identification time read from the note. The station's options
    /// are a class and not a record, so every setting is copied by hand: a setting added to
    /// <see cref="OfdmFmStationHostOptions"/> must be added here too, or a caller's value is
    /// silently lost.
    /// </summary>
    private static string EndpointFor(string device) => $"ofdm-fm:{device}";

    private static OfdmFmStationHostOptions Settings(
        OfdmFmStationHostOptions? options, TimeProvider time, IdentificationNote? note)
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
            LastIdentification = note?.Read() ?? options.LastIdentification,
            LastMorseIdentification = null,
            IdentificationInterval = options.IdentificationInterval,
            // In band only. The node never sends audible Morse, whatever a caller's options ask
            // for: zero is the host's own switch for it.
            MorseIdentificationInterval = TimeSpan.Zero,
            TimeProvider = time,
            OccupiedBandwidthKhz = options.OccupiedBandwidthKhz,
            RunLogFile = options.RunLogFile,
        };
    }

    private void OnIdentificationStarted(DateTimeOffset when)
    {
        IdentificationNote? note = _note;
        if (note is null)
        {
            return;
        }

        // Raised inside the host's lock on the receive thread. The note is a small file write, so
        // it goes to the pool rather than holding the station while the disk turns. The test seam
        // completes only after the write has finished.
        _ = Task.Run(() =>
        {
            note.Write(when);
            _noteWritten.TrySetResult(when);
        });
    }

    private void OnRefused(string reason)
    {
        if (_logger is not null)
        {
            LogRefused(_logger, _endpoint, reason);
        }
    }

    private void OnBoundReleased(string message)
    {
        if (_logger is not null)
        {
            LogBound(_logger, _endpoint, message);
        }
    }

    // Raised inside the station's lock on its receive thread: the line is already built by the library, so hand it to the logger and return.
    private void OnBurstNotDecoded(string line)
    {
        if (_logger is not null)
        {
            LogBurstNotDecoded(_logger, _endpoint, line);
        }
    }

    // The station's own per-burst trace (flow level: a line or two per burst, with the format and rate). Debug, like the stack's per-frame lines, so normal operation is quiet; the library builds
    // no line the logger would drop only if nobody subscribes, so the check here is the cheap part.
    private void OnTrace(TraceEvent line)
    {
        if (_logger is { } logger && logger.IsEnabled(LogLevel.Debug))
        {
            LogTrace(logger, _endpoint, line);
        }
    }

    private void Say(string message)
    {
        if (_logger is not null)
        {
            LogLine(_logger, message);
        }
    }

    /// <summary>
    /// Gives the station the callsign it transmits as. Until one is accepted the station only
    /// listens and a send faults. A different callsign later is refused: the station keeps the
    /// first. Takes the host's lock, so call it from outside the host's events.
    /// </summary>
    public IdentityResult SetIdentity(string callsign) => _host.SetIdentity(callsign);

    /// <inheritdoc />
    public LinkRate? RateFor(string callsign)
    {
        ArgumentNullException.ThrowIfNull(callsign);
        if (_tuning.LinkStateFor(callsign) is not { } state)
        {
            return null;
        }

        return new LinkRate(state.RateBitsPerSecond, state.RecommendedRateBitsPerSecond, state.ReplyWaitUpperSeconds);
    }

    /// <inheritdoc />
    public TimeSpan? LinkTimerFor(string callsign)
    {
        ArgumentNullException.ThrowIfNull(callsign);
        if (RateFor(callsign) is { ReplyWaitUpperSeconds: > 0, RateBackBitsPerSecond: > 0 } rate)
        {
            return M0LTE.OfdmFm.Hosting.LinkTuner.Timer(rate.ReplyWaitUpperSeconds.Value, rate.RateBackBitsPerSecond, OfdmFmLinkTuning.FrameBytes);
        }

        return null;
    }

    /// <inheritdoc />
    public event Action<string>? Changed;

    // Raised inside the station's lock: name the peer from the event's own address, hand the text
    // out and return. Never calls the station.
    private void OnLinkStateForRates(LinkStateEvent state)
    {
        Action<string>? changed = Changed;
        if (changed is null || state.Address.IsEveryone || state.Address.IsKeyOnly || state.Address.Bytes.IsEmpty)
        {
            return;
        }

        changed(System.Text.Encoding.ASCII.GetString(state.Address.Bytes));
    }

    /// <inheritdoc />
    public bool Busy => _frames.Busy;

    /// <inheritdoc />
    public event Action? BusyChanged
    {
        add => _frames.BusyChanged += value;
        remove => _frames.BusyChanged -= value;
    }

    /// <inheritdoc />
    public event Action<LinkBurstFinished>? BurstFinished
    {
        add => _frames.BurstFinished += value;
        remove => _frames.BurstFinished -= value;
    }

    /// <inheritdoc />
    public event Action<LinkBurstNotDecoded>? BurstNotDecoded
    {
        add => _frames.BurstNotDecoded += value;
        remove => _frames.BurstNotDecoded -= value;
    }

    /// <inheritdoc />
    public event Action<LinkAdvice>? AdviceChanged
    {
        add => _frames.AdviceChanged += value;
        remove => _frames.AdviceChanged -= value;
    }

    /// <inheritdoc />
    public LinkAdvice? AdviceFor(string peer) => _frames.AdviceFor(peer);

    /// <inheritdoc />
    public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        => _frames.SendAsync(ax25, cancellationToken);

    /// <inheritdoc />
    public Task<TxCompletion> SendAwaitingCompletionAsync(
        ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => _frames.SendAwaitingCompletionAsync(ax25, timeout, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Ends with an <see cref="IOException"/> when the audio device or the PTT fails, which
    /// is how the listener, and so the port supervisor, learns that the port needs restarting.</remarks>
    public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _channelHost.Faulted);
        await using IAsyncEnumerator<Ax25InboundFrame> frames =
            _frames.ReceiveAsync(ends.Token).GetAsyncEnumerator(ends.Token);
        while (true)
        {
            bool more;
            try
            {
                more = await frames.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (_channelHost.FaultReason is not null && !cancellationToken.IsCancellationRequested)
            {
                more = false;
            }

            if (_channelHost.FaultReason is { } reason && !cancellationToken.IsCancellationRequested)
            {
                throw new IOException(reason);
            }

            if (!more)
            {
                yield break;
            }

            yield return frames.Current;
        }
    }

    private void OnDeviceFaulted()
    {
        if (_logger is not null)
        {
            LogFaulted(_logger, _endpoint, _channelHost.FaultReason!);
        }
    }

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

        // Stop reading the radio first: the port disposes the radio after this transport, and the
        // station must not read a radio that is on its way out.
        _carrier.Detach();

        // Unsubscribe before the things that raise them go, then the stack's side (it unsubscribes
        // from the host), the port, the tuning and the station, and the audio device last: the
        // transmitter may still be keyed until it stops.
        _host.IdentificationStarted -= OnIdentificationStarted;
        _host.LinkState -= OnLinkStateForRates;
        _frames.Refused -= OnRefused;
        _frames.Warning -= OnBoundReleased;
        _frames.BurstNotDecodedReported -= OnBurstNotDecoded;
        _frames.BurstNotDecodedActed -= OnBurstNotDecoded;
        _host.Trace -= OnTrace;
        await _frames.DisposeAsync().ConfigureAwait(false);
        _port.Dispose();
        _tuning.Dispose();
        _host.Dispose();
        await _channelHost.DisposeAsync().ConfigureAwait(false);
        _rawCapture?.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Endpoint}: {Reason}; PTT released, restarting the port")]
    private static partial void LogFaulted(ILogger logger, string endpoint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Endpoint}: refused a frame: {Reason}")]
    private static partial void LogRefused(ILogger logger, string endpoint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Endpoint}: {Message}")]
    private static partial void LogBound(ILogger logger, string endpoint, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Endpoint}: {Line}")]
    private static partial void LogBurstNotDecoded(ILogger logger, string endpoint, string line);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Endpoint}: trace {Line}")]
    private static partial void LogTrace(ILogger logger, string endpoint, TraceEvent line);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Endpoint}: raw capture: {Path}, {ChunkMinutes} min chunks at 48000 Hz, budget {BudgetGb:F1} GB (oldest pruned)")]
    private static partial void LogRawCapture(ILogger logger, string endpoint, string path, int chunkMinutes, double budgetGb);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Message}")]
    private static partial void LogLine(ILogger logger, string message);
}
