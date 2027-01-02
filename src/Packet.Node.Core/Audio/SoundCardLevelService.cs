using Microsoft.Extensions.Logging;
using Packet.Node.Core.Api;
using Packet.SoundModem.Audio;
using Packet.SoundModem.FlexRadio;
using Packet.SoundModem.Linux;

namespace Packet.Node.Core.Audio;

/// <summary>
/// The one owner of the sound cards' mixers. Once either of a card's levels has been set here, it puts
/// them on the card before the audio is opened, keeps automatic gain, boost, monitoring and effects
/// off, and puts back anything that changes either while the card is in use.
/// </summary>
/// <remarks>
/// <para>A card nobody has set a level of is left exactly as it is, so that a station set up with other
/// tools does not change under its operator. Once set it is held: at every start,
/// and every <see cref="CheckEvery"/> while the card is open, in case <c>alsamixer</c>, a saved ALSA
/// state or a desktop sound server has moved it.</para>
/// <para>The mixer is opened afresh for each operation, so that a card unplugged and plugged back in is
/// never reached through a handle to the old one.</para>
/// </remarks>
public sealed partial class SoundCardLevelService : IDisposable
{
    /// <summary>How often an open card's mixer is checked.</summary>
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(10);

    /// <summary>How long the card waits after software has turned down, so that audio already on its
    /// way to the card at the old level has played.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    private const double Same = 0.05;

    private readonly SoundCardLevelStore store;
    private readonly ILogger? logger;
    private readonly TimeProvider time;
    private readonly Func<string, IAlsaMixer?> openMixer;
    private readonly Func<string, string> cardKey;
    private readonly SemaphoreSlim mixerGate = new(1, 1);
    private readonly Lock gate = new();
    private readonly Dictionary<string, SoundCardSession> open = new(StringComparer.Ordinal);
    private readonly ITimer check;

    /// <param name="stateDirectory">Where the levels are kept.</param>
    /// <param name="loggerFactory">Where changes are said.</param>
    /// <param name="timeProvider">The clock.</param>
    public SoundCardLevelService(string stateDirectory, ILoggerFactory? loggerFactory = null, TimeProvider? timeProvider = null)
        : this(stateDirectory, loggerFactory, timeProvider, OpenAlsa, device => CardKey.For(device, CardKey.Discover()))
    {
    }

    // Test seam: a fake card's mixer, and its identity.
    internal SoundCardLevelService(
        string stateDirectory, ILoggerFactory? loggerFactory, TimeProvider? timeProvider,
        Func<string, IAlsaMixer?> openMixer, Func<string, string> cardKey)
    {
        logger = loggerFactory?.CreateLogger<SoundCardLevelService>();
        time = timeProvider ?? TimeProvider.System;
        this.openMixer = openMixer;
        this.cardKey = cardKey;
        store = new SoundCardLevelStore(stateDirectory, out string? problem);
        if (problem is not null && logger is not null)
        {
            LogUnreadable(logger, problem);
        }

        check = time.CreateTimer(_ => Check(), null, CheckEvery, CheckEvery);
    }

    private static IAlsaMixer? OpenAlsa(string device) =>
        OperatingSystem.IsLinux() && AlsaMixer.TryOpen(AlsaMixer.CardFor(device), out AlsaMixer? mixer, out _) ? mixer : null;

    /// <summary>
    /// Readies a card and returns its session, or null for a device that is not a sound card. Call it
    /// before the audio is opened, so that nothing is heard or sent at another level. Never throws:
    /// a card whose mixer will not open can still carry a port.
    /// </summary>
    internal SoundCardSession? Open(string device)
    {
        if (FlexDevice.IsFlex(device))
        {
            return null;
        }

        string card;
        try
        {
            card = cardKey(device);
        }
        catch (Exception)
        {
            card = device;
        }

        var session = new SoundCardSession(this, device, card, time);
        mixerGate.Wait();
        try
        {
            SavedCardLevels saved = store.For(card);

            // For a mixer that cannot be reached; one that can works it out again from where the card is.
            session.TrimDb = SoundCardMixer.Trim(saved.TrimDb);
            if (saved.Any)
            {
                WithMixer(device, mixer =>
                {
                    mixer.HoldOff();
                    return PutBack(mixer, saved, session, always: true);
                });
            }
        }
        finally
        {
            mixerGate.Release();
        }

        lock (gate)
        {
            // Not over one already there: if that one has the card, opening the audio is about to fail
            // and this session goes. If it does open, Attach puts this one in its place.
            open.TryAdd(device, session);
        }

        return session;
    }

    /// <summary>Makes a session whose audio is open the one for its device.</summary>
    internal void Remember(SoundCardSession session)
    {
        lock (gate)
        {
            open[session.Device] = session;
        }
    }

    internal void Forget(SoundCardSession session)
    {
        lock (gate)
        {
            if (open.TryGetValue(session.Device, out SoundCardSession? held) && ReferenceEquals(held, session))
            {
                open.Remove(session.Device);
            }
        }
    }

    /// <summary>The open card for <paramref name="device"/>, or null when nothing has it open.</summary>
    public SoundCardSession? SessionFor(string device)
    {
        lock (gate)
        {
            return open.GetValueOrDefault(device);
        }
    }

    /// <summary>A user of a card with the card's state.</summary>
    public SoundCardLevels Describe(SoundCardUser user, SoundCardState state)
    {
        ArgumentNullException.ThrowIfNull(user);
        SoundCardSession? session = SessionFor(user.Device);
        return new SoundCardLevels(
            user.Id, user.Name, user.Device, user.Mode, user.Fm, user.BandwidthKhz, session is not null,
            session?.BurstPeak ?? user.BurstPeak, SoundCardSession.ToneAmplitude, state);
    }

    /// <summary>Reads a card's mixer.</summary>
    public async Task<SoundCardState> ReadAsync(string device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        await mixerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Describe(device);
        }
        finally
        {
            mixerGate.Release();
        }
    }

    /// <summary>Sets either level, puts it on the card at once and keeps it. Null leaves one alone.
    /// Returns the card as it then reads back, with a problem when something was refused.</summary>
    public async Task<SoundCardState> SetAsync(
        string device, double? receiveDb, double? transmitDb, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        await mixerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string card = KeyOf(device);
            SavedCardLevels saved = store.For(card);
            string? problem = null;
            using IAlsaMixer? raw = TryOpenMixer(device) ?? NoMixer(device);
            if (raw is null)
            {
                return Describe(device);
            }

            var mixer = new SoundCardMixer(raw);
            mixer.HoldOff();
            if (receiveDb is { } receive)
            {
                if (mixer.SetReceive(receive, mustMove: true) && mixer.Receive() is { } now)
                {
                    saved = saved with { ReceiveDb = now.Db };
                }
                else
                {
                    problem = "The card did not take the receive level.";
                }
            }

            if (transmitDb is { } transmit)
            {
                (double total, double trim) = await SetTransmitAsync(mixer, device, saved, transmit).ConfigureAwait(false);
                saved = saved with { TransmitDb = total, TrimDb = trim };
            }

            try
            {
                store.Save(card, saved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = $"The levels are in force but could not be saved: {ex.Message}";
            }

            SoundCardState state = Describe(mixer, saved);
            return problem is null ? state : state with { Problem = problem };
        }
        finally
        {
            mixerGate.Release();
        }
    }

    // Of the two parts, the one that turns down goes first, so that the level on the air is never
    // above both where it was and where it is going.
    private async Task<(double TotalDb, double TrimDb)> SetTransmitAsync(
        SoundCardMixer mixer, string device, SavedCardLevels saved, double db)
    {
        SoundCardSession? session = SessionFor(device);
        double before = TrimNow(mixer, saved);
        (int steps, double trim) = mixer.SplitTransmit(db);
        bool down = trim < before;
        if (down && session is not null)
        {
            session.TrimDb = trim;
            if (steps > 0)
            {
                await Task.Delay(Settle, time).ConfigureAwait(false);
            }
        }

        mixer.MoveTransmit(steps);

        // Made up from where the card says it is, in case it did not take the step.
        if (mixer.TransmitCard() is { } now)
        {
            (double min, double max) = mixer.TransmitRange();
            trim = SoundCardMixer.Trim(Math.Clamp(db, min, max) - now.Db);
        }

        if (session is not null)
        {
            session.TrimDb = trim;
        }

        return (Math.Round((mixer.TransmitCard()?.Db ?? 0) + trim, 2), trim);
    }

    // The software part in force: what is left of the held level once the card's part is taken off.
    private static double TrimNow(SoundCardMixer mixer, SavedCardLevels saved) =>
        saved.TransmitDb is { } held ? SoundCardMixer.Trim(held - (mixer.TransmitCard()?.Db ?? 0)) : 0;

    // Under the mixer gate. True when something had to be moved. With `always`, also brings a control's
    // other channels into line with its first, which is the only one read.
    private static bool PutBack(SoundCardMixer mixer, SavedCardLevels saved, SoundCardSession session, bool always)
    {
        bool moved = false;
        if (saved.ReceiveDb is { } receive && mixer.Receive() is { } heard && (always || Math.Abs(heard.Db - receive) > Same))
        {
            moved = mixer.SetReceive(receive, mustMove: false)
                && mixer.Receive() is { } after && Math.Abs(after.Db - heard.Db) > Same;
        }

        if (saved.TransmitDb is { } transmit)
        {
            (int steps, _) = mixer.SplitTransmit(transmit);
            if (steps != 0 || always)
            {
                moved |= mixer.MoveTransmit(steps);
            }

            session.TrimDb = TrimNow(mixer, saved);
        }
        else
        {
            session.TrimDb = 0;
        }

        return moved;
    }

    /// <summary>Puts back anything that has moved on an open card. Runs on a timer.</summary>
    internal void Check()
    {
        SoundCardSession[] sessions;
        lock (gate)
        {
            sessions = [.. open.Values];
        }

        foreach (SoundCardSession session in sessions)
        {
            // Someone is moving a level now: next time will do.
            if (!mixerGate.Wait(0))
            {
                return;
            }

            try
            {
                SavedCardLevels saved = store.For(session.Card);
                bool moved = saved.Any && WithMixer(session.Device, mixer =>
                {
                    bool switched = mixer.HoldOff();
                    return PutBack(mixer, saved, session, always: false) || switched;
                });
                if (moved && !session.DriftSaid && logger is not null)
                {
                    // Once, until it stays put: something that keeps moving it would fill the log.
                    LogPutBack(logger, session.Device);
                }

                session.DriftSaid = moved;
            }
            finally
            {
                mixerGate.Release();
            }
        }
    }

    // An open card keeps the identity it was opened with: another like it plugged in later can change
    // how they are told apart.
    private string KeyOf(string device) => SessionFor(device)?.Card ?? cardKey(device);

    private SoundCardState Describe(string device)
    {
        using IAlsaMixer? raw = TryOpenMixer(device) ?? NoMixer(device);
        return raw is null
            ? new SoundCardState(null, null, [], "The sound card's mixer could not be opened. Is the card plugged in?")
            : Describe(new SoundCardMixer(raw), store.For(KeyOf(device)));
    }

    private static SoundCardState Describe(SoundCardMixer mixer, SavedCardLevels saved)
    {
        SoundCardLevel? receive = mixer.Receive() is { } r
            ? new SoundCardLevel(mixer.ReceiveControl, Round(r.Db), Round(r.MinDb), Round(r.MaxDb), Round(r.Db), 0, saved.ReceiveDb is not null)
            : null;
        (double min, double max) = mixer.TransmitRange();
        double? card = mixer.TransmitCard()?.Db;
        double trim = TrimNow(mixer, saved);
        var transmit = new SoundCardLevel(
            mixer.TransmitControl, Round((card ?? 0) + trim), Round(min), Round(max),
            card is { } c ? Round(c) : null, Round(trim), saved.TransmitDb is not null);
        return new SoundCardState(receive, transmit, mixer.HeldOff(), null);
    }

    private static double Round(double db) => Math.Round(db, 2) + 0.0;

    private T? WithMixer<T>(string device, Func<SoundCardMixer, T> act)
    {
        try
        {
            using IAlsaMixer? raw = TryOpenMixer(device);
            return raw is null ? default : act(new SoundCardMixer(raw));
        }
        catch (Exception ex)
        {
            if (logger is not null)
            {
                LogMixerFailed(logger, device, ex.Message);
            }

            return default;
        }
    }

    // A card that is open and has no mixer at all still has a transmit level, made in software.
    private EmptyMixer? NoMixer(string device) => SessionFor(device) is null ? null : new EmptyMixer(device);

    private sealed class EmptyMixer(string card) : IAlsaMixer
    {
        public string Card => card;

        public IReadOnlyList<string> Controls => [];

        public void Refresh()
        {
        }

        public bool TrySetDb(string control, MixerDirection direction, double decibels) => false;

        public MixerDbRange? ReadDbRange(string control, MixerDirection direction) => null;

        public bool TrySetVolume(string control, MixerDirection direction, int percent) => false;

        public bool TryReadVolume(string control, MixerDirection direction, out int percent, out double? decibels)
        {
            percent = 0;
            decibels = null;
            return false;
        }

        public bool TrySetSwitch(string control, bool on) => false;

        public bool TryReadSwitch(string control, out bool on)
        {
            on = false;
            return false;
        }

        public void Dispose()
        {
        }
    }

    private IAlsaMixer? TryOpenMixer(string device)
    {
        try
        {
            return openMixer(device);
        }
        catch (Exception ex)
        {
            if (logger is not null)
            {
                LogMixerFailed(logger, device, ex.Message);
            }

            return null;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => check.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "{Device}: the sound card's settings had been changed by something else; put back")]
    private static partial void LogPutBack(ILogger logger, string device);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Device}: could not read or set the sound card's mixer ({Reason})")]
    private static partial void LogMixerFailed(ILogger logger, string device, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saved sound card levels could not be read, so the cards keep the levels they have ({Reason})")]
    private static partial void LogUnreadable(ILogger logger, string reason);
}
