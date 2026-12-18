using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using M0LTE.OfdmFm;
using Packet.Ax25.OfdmFm;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Packet.Node.Core.Api;
using Packet.SoundModem.Modems.OfdmFmStation;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;
using T1ExpiryFacts = Packet.Ax25.OfdmFm.T1ExpiryFacts;
using FmTuning = M0LTE.OfdmFm.Hosting.Tuning;

namespace Packet.Node.Core.Hosting;

/// <summary>
/// The node's side of an <c>ofdm-fm</c> port's per-link tuning: it attaches each session to the
/// port's <see cref="OfdmFmLinkTuning"/> as the listener builds it, retunes on connect, detaches
/// the link when it ends, writes the modem's tuning and T1 expiry facts into the node's log, and
/// answers the status projector with one row per link.
/// </summary>
/// <remarks>
/// <para><b>Threads.</b> <see cref="OfdmFmLinkTuning"/> raises <c>Applied</c> where the change was
/// made, which is inside the station's lock when a link-state event caused it. The handlers here
/// copy the figures they are given, write one log line and never call the station - the rule
/// plan-962 section 6 sets for every node handler. The session's own signals are raised on the
/// stack's thread; the same rule applies.</para>
/// <para><b>A link.</b> The tuning keys a link on its local and remote calls, so two sessions to
/// one peer from different local calls keep their own window and timer. A link is attached when
/// its session is built and whenever its connect signal arrives (a reconnect), and detached when
/// either disconnect signal arrives or the session reaches <c>Disconnected</c> without one.</para>
/// </remarks>
internal sealed partial class OfdmFmLinkMonitor : IDisposable
{
    private readonly string _portId;
    private readonly OfdmFmLinkTuning _tuning;
    private readonly OfdmFmStationHost? _station;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<LinkKey, Ax25Session> _links = new();
    private readonly ConcurrentDictionary<Ax25Session, bool> _retuneAtEndOfTransition = new();
    private bool _disposed;

    /// <param name="portId">The configured port id, for the log line and the status row.</param>
    /// <param name="tuning">The port transport's tuner. Not owned here: the transport disposes it.</param>
    /// <param name="logger">The port's logger, a category of its own per port.</param>
    /// <param name="station">The station the tuner follows, for the loss counters the status shows.
    /// Null in a test that has no station: the counters then read null, not zero.</param>
    public OfdmFmLinkMonitor(
        string portId, OfdmFmLinkTuning tuning, ILogger logger, OfdmFmStationHost? station = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portId);
        ArgumentNullException.ThrowIfNull(tuning);
        ArgumentNullException.ThrowIfNull(logger);
        _portId = portId;
        _tuning = tuning;
        _station = station;
        _logger = logger;
        _tuning.Applied += OnApplied;
    }

    /// <summary>The tuner, for the supervisor's test that the session hook reaches it.</summary>
    internal OfdmFmLinkTuning Tuning => _tuning;

    /// <summary>
    /// How many times the audio device reported lost audio, or null when this monitor has no
    /// station. The station's own counter, read without its lock: the status projector calls it
    /// on the API thread, never from inside a station event.
    /// </summary>
    public long? AudioLostCount => _station?.AudioLostCount;

    /// <summary>
    /// Bursts the station dropped because its decode queue was behind the audio, or null when this
    /// monitor has no station. Same read rule as <see cref="AudioLostCount"/>.
    /// </summary>
    public long? BurstsDropped => _station?.BurstsDropped;

    /// <summary>
    /// The listener's <c>ConfigureSession</c> hook: attaches a freshly built session and watches
    /// it for its connect and end. Runs on the stack's thread before any of the session's events.
    /// </summary>
    public void ConfigureSession(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Attach(session);
        session.DataLinkSignalEmitted += (_, signal) => OnSignal(session, signal);
        session.TransitionFired += (_, transition) => OnTransition(session, transition);
    }

    /// <summary>
    /// One row per attached link, in the shape the status projection shows: the rate each way,
    /// the window and timer the tuner last applied, and the modem's path state. Reads the
    /// tuning's own state only, so the API thread may call it.
    /// </summary>
    public IReadOnlyList<OfdmFmLinkStatus> Links()
    {
        var rows = new List<OfdmFmLinkStatus>(_links.Count);
        foreach ((LinkKey key, Ax25Session session) in _links)
        {
            // The listener keeps a disconnected peer cached so a returning station resumes
            // against the same state machine; that is not a link the status should show.
            if (!SessionLiveness.IsLive(session))
            {
                continue;
            }

            LinkStateEvent? state = _tuning.LinkStateFor(key.Remote);
            FmTuning? applied = _tuning.TuningFor(key.Local, key.Remote);
            rows.Add(new OfdmFmLinkStatus(
                key.Local,
                key.Remote,
                state?.RateBitsPerSecond,
                state?.RecommendedRateBitsPerSecond,
                applied?.K,
                applied?.T1V.TotalSeconds,
                PathText(state?.PathState)));
        }

        return rows;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tuning.Applied -= OnApplied;
    }

    private void Attach(Ax25Session session)
    {
        if (_disposed)
        {
            return;
        }

        _links[LinkKey.Of(session)] = session;
        _tuning.Attach(session);
    }

    private void Forget(Ax25Session session)
    {
        _links.TryRemove(LinkKey.Of(session), out _);
        _retuneAtEndOfTransition.TryRemove(session, out _);
        _tuning.Detach(session);
    }

    private void OnSignal(Ax25Session session, DataLinkSignal signal)
    {
        switch (signal)
        {
            case DataLinkConnectIndication:
            case DataLinkConnectConfirm:
                // A link state may have arrived while this link was dialling, or before it was
                // remade. Attach now so reports reach the link, but retune only once the
                // transition has finished: the establishment chain still has to run its own
                // SRT := Initial Default and T1V := 2 * SRT, which would undo a retune made here.
                Attach(session);
                _retuneAtEndOfTransition[session] = true;
                break;
            case DataLinkDisconnectIndication:
            case DataLinkDisconnectConfirm:
                Forget(session);
                break;
        }
    }

    private void OnTransition(Ax25Session session, TransitionSpec transition)
    {
        if (session.CurrentTrigger is T1Expiry && _logger.IsEnabled(LogLevel.Information))
        {
            // The facts come from the tuner's own copy: the session's retry count and limit and
            // the modem's path state at this moment. No call into the station (plan-962, the
            // T1 expiry line for #1009).
            T1ExpiryFacts facts = _tuning.ExpiryFactsFor(session);
            string local = session.Context.Local.ToString();
            string remote = session.Context.Remote.ToString();
            string path = PathText(facts.PathState);
            LogExpiry(_logger, _portId, local, remote, facts.Retry, facts.Retries, path);
        }

        bool retune = _retuneAtEndOfTransition.TryRemove(session, out _);
        if (string.Equals(session.CurrentState, "Disconnected", StringComparison.Ordinal))
        {
            // A dial that failed, a link that timed out or a DM can end a link with no disconnect
            // signal to catch: the state is the one ending every path has, T1 expiry included.
            Forget(session);
        }
        else if (IsDialStep(session, transition) && _tuning.LinkStateFor(session.Context.Remote.ToString()) is not null)
        {
            // A dial on a session the listener kept cached: Forget detached it at the last
            // disconnect, so the connect-confirm retune comes too late for the SABM(E) and its
            // first T1. TransitionFired is raised once the whole transition has run, so the
            // establishment's own SRT := Initial Default; T1V := 2 * SRT is already done and
            // this overrides it. A peer the modem has no figures for keeps the seeded first-contact
            // timer, so nothing is written for it here. The frame's TX-complete T1 re-arm reads the figure after that.
            Attach(session);
            _tuning.Retune(session);
        }
        else if (retune)
        {
            // The chain is done: apply the latest link state or burst the tuner holds, including
            // any that arrived between the connect signal and now.
            _tuning.Retune(session);
        }
    }

    // Moving into a connecting state on a dial, or falling back to the other modulus (the
    // transition changes state). A transition that stays in the state (a T1 expiry, a repeated
    // request, a DM with F=0) leaves the back-off T1V the retry set, which a retune must not overwrite.
    private static bool IsDialStep(Ax25Session session, TransitionSpec transition) =>
        session.CurrentState is "AwaitingConnection" or "AwaitingV22Connection"
        && session.CurrentTrigger is DlConnectRequest or DmReceived
        && !string.Equals(transition.From, transition.Next, StringComparison.Ordinal);

    private void OnApplied(string local, string remote, FmTuning tuning)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        // Raised inside the station's lock when a link-state event caused the change: one line,
        // the figures already copied, and straight back.
        string seconds = tuning.T1V.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        LogTuning(_logger, _portId, local, remote, tuning.K, seconds);
    }

    private static string PathText(LinkPathState? state) => state switch
    {
        LinkPathState.Up => "up",
        LinkPathState.BeingQueried => "being queried",
        LinkPathState.Gone => "gone",
        null => "unknown",
        _ => "unknown",
    };

    private readonly record struct LinkKey(string Local, string Remote)
    {
        public static LinkKey Of(Ax25Session session) => new(
            session.Context.Local.ToString(),
            session.Context.Remote.ToString());
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "ofdm-fm {Port}: {Local} to {Remote}: window {Window}, T1 {Seconds} s")]
    private static partial void LogTuning(
        ILogger logger, string port, string local, string remote, int window, string seconds);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "ofdm-fm {Port}: {Local} to {Remote}: T1 expiry, retry {Retry} of {Retries}, path {Path}")]
    private static partial void LogExpiry(
        ILogger logger, string port, string local, string remote, int retry, int retries, string path);
}
