using System.Collections.Concurrent;
using M0LTE.OfdmFm.Hosting;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm;

/// <summary>The retry count, the retry limit and the modem's path state at a T1 expiry, for a host to write its own line.</summary>
/// <param name="Retry">The session's retry counter, <see cref="Ax25SessionContext.RC"/>.</param>
/// <param name="Retries">The session's retry limit, <see cref="Ax25SessionContext.N2"/>, which is the session's own figure and not a host setting.</param>
/// <param name="PathState">The modem's path state to the peer, or null when nothing is known.</param>
public readonly record struct T1ExpiryFacts(int Retry, int Retries, LinkPathState? PathState);

/// <summary>
/// Applies what the modem says about the link to a peer to that peer's <see cref="Ax25Session"/>: the window from <see cref="LinkTuner.Compute(LinkStateEvent, int)"/> and the acknowledgement timer from
/// the last burst's own upper reply wait (<see cref="TransmittedEvent.ReplyWaitUpperSeconds"/>). One instance serves every session on one <see cref="IPacketModem"/>; a session is attached when its
/// link is made and detached when it ends. A link is identified by its local and remote address, so two sessions to the same peer from different local calls are tuned independently.
/// </summary>
/// <remarks>
/// <para><b>What it holds.</b> The latest <see cref="LinkStateEvent"/> per peer address, the session attached to each local and remote pair, the last tuning applied to each pair, and the per-burst timer the
/// last <see cref="IPacketModem.Transmitted"/> gave a link. A link-state update must not shorten the timer for a burst that has just gone: the next burst's own figure replaces it. A
/// <see cref="TransmittedEvent"/> names the peer and not the local identity, so its timer is given to every attached session to that peer; the next burst replaces it. The constructor takes one copy of the
/// modem's link list to seed that per-peer state, so the tuning must be made outside a modem event; after it is made, no handler and no public member calls the modem.</para>
/// <para><b>The rule.</b> <see cref="IPacketModem.LinkState"/> and <see cref="IPacketModem.Transmitted"/> are raised on the modem's threads, the first inside the modem's lock. The handlers here only
/// copy the event's own figures and never call the modem. <see cref="Applied"/> is raised where the change was made, so a handler of it is inside that lock when a link state caused the change: it must not call
/// the modem either.</para>
/// <para><b>Order.</b> Make this before <see cref="Packet.Ax25.ModemHost.ModemFramePort.Attach"/> and before the <see cref="Packet.Ax25.ModemHost.ModemAx25Transport"/>, so the timer for a burst is set before the port's report of that burst completes
/// the send the stack is awaiting. The stack's acknowledgement timer armed on that completion then reads it.</para>
/// </remarks>
public sealed class OfdmFmLinkTuning : IDisposable
{
    /// <summary>The AX.25 paclen in bytes, the largest information field of one frame.</summary>
    public const int Paclen = 256;

    /// <summary>The size in bytes of one host frame for link tuning: <see cref="Paclen"/> plus the longest AX.25 header (273).</summary>
    public const int FrameBytes = Paclen + 17;

    private readonly IPacketModem _modem;
    private readonly ConcurrentDictionary<uint, LinkStateEvent> _latest = new();
    private readonly ConcurrentDictionary<LinkKey, Ax25Session> _linked = new();
    private readonly ConcurrentDictionary<LinkKey, Tuning> _applied = new();
    private readonly Dictionary<LinkKey, TimeSpan> _perBurst = [];
    private readonly Lock _timerGate = new();
    private bool _disposed;

    /// <param name="modem">The modem whose link state and transmissions this follows.</param>
    /// <remarks>Make it outside a modem event: the constructor takes the modem's link list once, so a tuning made after the modem has learned a peer tunes the first session to it without waiting for a
    /// fresh link state. After the constructor, no handler and no public member calls the modem.</remarks>
    /// <exception cref="ArgumentException">The modem does not state <c>Adaptive</c>, <c>ReplyWait</c> and <c>ExactTransmitted</c>: its link state is not a measured path, its reply waits are not filled, or its transmitted report is not exact, and a tuning built on them would be wrong. <see cref="TryCreate"/> asks first.</exception>
    public OfdmFmLinkTuning(IPacketModem modem)
    {
        ArgumentNullException.ThrowIfNull(modem);
        if (!Suits(modem))
        {
            throw new ArgumentException("the modem does not state Adaptive, ReplyWait and ExactTransmitted", nameof(modem));
        }

        _modem = modem;
        modem.LinkState += OnLinkState;
        modem.Transmitted += OnTransmitted;

        // One copy of what the modem already knows, taken here and not from a handler: a tuning made after the modem has learned a peer must tune the first session to it, not wait for the next link state.
        // TryAdd, so a link state raised while this runs is not overwritten by the older copy.
        foreach (LinkStateEvent state in modem.Snapshot())
        {
            if (HasKey(state.Address) && state.Knowledge != LinkKnowledge.Configured)
            {
                _latest.TryAdd(state.Address.Key, state);
            }
        }
    }

    /// <summary>
    /// A tuning for <paramref name="modem"/>, or null when it does not state <c>Adaptive</c>, <c>ReplyWait</c> and <c>ExactTransmitted</c>. The same conditions as the constructor, which throws instead.
    /// </summary>
    public static OfdmFmLinkTuning? TryCreate(IPacketModem modem)
    {
        ArgumentNullException.ThrowIfNull(modem);
        return Suits(modem) ? new OfdmFmLinkTuning(modem) : null;
    }

    private static bool Suits(IPacketModem modem)
    {
        ModemCapabilities stated = modem.Capabilities;
        return stated.Adaptive && stated.ReplyWait && stated.ExactTransmitted;
    }

    /// <summary>Raised when the tuning a link is using changes, with the link's local and remote <c>CALL-SSID</c> text and the window and timer now set. It is raised where the change was made, so a
    /// handler is inside the modem's lock when a link state caused the change, and must not call the modem. A change that a later write has already replaced before its line is raised is not announced.</summary>
    public event Action<string, string, Tuning>? Applied;

    /// <summary>Bench seam, not for production use: for a test comparing a proposed tuning with this one; null uses <see cref="LinkTuner"/>. The tool's bench sets it through its own link; it never calls the modem.</summary>
    public Func<LinkStateEvent?, Tuning>? TuningOverride { get; set; }

    /// <summary>Bench seam, not for production use: for the bracket proof, do not let <see cref="LinkTuner"/> set T1V; the caller sets it from each burst's upper reply wait instead. The tool's bench sets it; it never calls the modem.</summary>
    public bool T1FromReplyWait { get; set; }

    /// <summary>Bench seam, not for production use: for the ordering proof, called outside <see cref="_timerGate"/> after a write that changed the tuning and before <see cref="Applied"/> is raised, so a test can hold a write between
    /// the record and the line. The tool's bench sets it; it never calls the modem.</summary>
    public Action<Tuning>? BetweenWriteAndApplied { get; set; }

    /// <summary>Links <paramref name="session"/> to its local and remote address, so link-state and burst reports reach it until <see cref="Detach"/>. The session is not tuned by this: call
    /// <see cref="Retune"/> after attaching. Takes the modem's lock through no call of its own; it never calls the modem. Throws <see cref="ObjectDisposedException"/> once the tuning is disposed.</summary>
    public void Attach(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _linked[LinkKey.Of(session)] = session;
    }

    /// <summary>Unlinks <paramref name="session"/> and forgets its last burst's timer and its applied tuning, so a session that has gone is not retuned and a later reconnect raises
    /// <see cref="Applied"/> again. It never calls the modem.</summary>
    public void Detach(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        LinkKey key = LinkKey.Of(session);
        if (_linked.TryGetValue(key, out Ax25Session? current) && ReferenceEquals(current, session))
        {
            _linked.TryRemove(key, out _);
        }

        ForgetBurst(key);
        _applied.TryRemove(key, out _);
    }

    /// <summary>Sets the link's window and acknowledgement timer from what the modem says now. From the stack's own thread, never from inside a modem event. It reads this tuning's own copy of the link
    /// state and never calls the modem.</summary>
    public void Retune(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        LinkKey key = LinkKey.Of(session);

        // The state is read under the lock that serialises the apply, and written under that same lock only if it is still the newest. A state stored and applied while this one is computed makes the
        // pass start again from the newer one, so whatever is applied last is the newest link state and an older K and T1 cannot go back over it (#1055). A pass repeats only when a link state arrived
        // during the compute, and the compute is a few instructions, so a repeat is rare and the loop is not a wait.
        Tuning tuning;
        bool changed;
        while (true)
        {
            LinkStateEvent? known;
            lock (_timerGate)
            {
                known = Latest(key);
            }

            tuning = Compute(known);
            lock (_timerGate)
            {
                if (!Nullable.Equals(Latest(key), known))
                {
                    continue;
                }

                (tuning, changed) = Write(session, key, tuning);
                break;
            }
        }

        if (changed)
        {
            BetweenWriteAndApplied?.Invoke(tuning);
            RaiseApplied(session, key, tuning);
        }
    }

    /// <summary>Sets the link's window and acknowledgement timer from <paramref name="state"/>, or to first contact when it is null. It writes the session's context and never calls the modem; from the
    /// stack's own thread, never from inside a modem event.</summary>
    public void Apply(Ax25Session session, LinkStateEvent? state)
    {
        ArgumentNullException.ThrowIfNull(session);
        LinkKey key = LinkKey.Of(session);
        Tuning tuning = Compute(state);
        bool changed;
        lock (_timerGate)
        {
            (tuning, changed) = Write(session, key, tuning);
        }

        if (changed)
        {
            BetweenWriteAndApplied?.Invoke(tuning);
            RaiseApplied(session, key, tuning);
        }
    }

    /// <summary>What the modem last said about the link to <paramref name="peer"/> (its <c>CALL-SSID</c> text), or null when nothing is known. It reads this tuning's own copy and never calls the
    /// modem, so it may be used by a handler inside the modem's lock.</summary>
    public LinkStateEvent? LinkStateFor(string peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return _latest.TryGetValue(LinkAddress.FromAscii(peer).Key, out LinkStateEvent known) ? known : null;
    }

    /// <summary>The window and timer last applied to the link from <paramref name="local"/> to <paramref name="remote"/> (<c>CALL-SSID</c> text each), or null when that link is not attached. It reads
    /// this tuning's own state and never calls the modem.</summary>
    public Tuning? TuningFor(string local, string remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        var key = new LinkKey(LinkAddress.FromAscii(local).Key, LinkAddress.FromAscii(remote).Key);
        return _applied.TryGetValue(key, out Tuning tuning) ? tuning : null;
    }

    /// <summary>The facts a host writes its own T1 expiry line from: the session's retry count and limit and the modem's path state to its peer. It reads this tuning's own state and never calls the
    /// modem, so it may be used by a handler inside the modem's lock.</summary>
    public T1ExpiryFacts ExpiryFactsFor(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        LinkPathState? path = _latest.TryGetValue(LinkKey.Of(session).Remote, out LinkStateEvent known) ? known.PathState : null;
        return new T1ExpiryFacts(session.Context.RC, session.Context.N2, path);
    }

    /// <summary>Unsubscribes from the modem. Call it from outside a modem event, and not again after this returns.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _modem.LinkState -= OnLinkState;
        _modem.Transmitted -= OnTransmitted;
    }

    /// <summary>The newest link state stored for the peer, or null when nothing is known.</summary>
    private LinkStateEvent? Latest(LinkKey key) => _latest.TryGetValue(key.Remote, out LinkStateEvent known) ? known : null;

    /// <summary>The tuning for <paramref name="state"/>, from the tool's bench when it set one, otherwise from <see cref="LinkTuner"/>.</summary>
    private Tuning Compute(LinkStateEvent? state) =>
        TuningOverride?.Invoke(state)
        ?? (state is { } known ? LinkTuner.Compute(known, FrameBytes) : LinkTuner.Compute(new LinkView(false, null, null, 0, null), FrameBytes));

    /// <summary>Writes the session's window and acknowledgement timer for <paramref name="tuning"/>, records it in <see cref="_applied"/> as the tuning now applied, and returns it with whether it
    /// changed. The caller holds <see cref="_timerGate"/>, so the record always matches the write and a later write replaces it in order.</summary>
    private (Tuning Applied, bool Changed) Write(Ax25Session session, LinkKey key, Tuning tuning)
    {
        TimeSpan timer = tuning.T1V;

        // A link-state update must not shorten the timer for a burst that has just gone; the next burst's figure replaces it.
        if (!T1FromReplyWait && TuningOverride is null && _perBurst.TryGetValue(key, out TimeSpan perBurst) && perBurst > timer)
        {
            timer = perBurst;
        }

        session.Context.K = tuning.K;
        if (!T1FromReplyWait)
        {
            session.Context.T1V = timer;
            session.Context.Srt = timer / 2;
        }

        var effective = new Tuning(tuning.K, timer);
        bool changed = !_applied.TryGetValue(key, out Tuning before) || before != effective;
        _applied[key] = effective;
        return (effective, changed);
    }

    /// <summary>Raises <see cref="Applied"/> for a write that recorded a change, unless a later write has already replaced it. The record is checked under <see cref="_timerGate"/> and the line is
    /// raised outside it, so a handler may call back into this tuning; <see cref="TuningFor"/> already reads that later write.</summary>
    private void RaiseApplied(Ax25Session session, LinkKey key, Tuning effective)
    {
        lock (_timerGate)
        {
            if (!_applied.TryGetValue(key, out Tuning now) || now != effective)
            {
                return;
            }
        }

        Applied?.Invoke(session.Context.Local.ToString(), session.Context.Remote.ToString(), effective);
    }

    private void ForgetBurst(LinkKey key)
    {
        lock (_timerGate)
        {
            _perBurst.Remove(key);
        }
    }

    private void OnLinkState(LinkStateEvent state)
    {
        // Raised inside the modem's lock: no call back into the modem, only the event's own figures.
        // A configured link state is one fixed answer, not a measured path: it is never stored or applied.
        if (!HasKey(state.Address) || state.Knowledge == LinkKnowledge.Configured)
        {
            return;
        }

        _latest[state.Address.Key] = state;
        foreach (KeyValuePair<LinkKey, Ax25Session> link in _linked)
        {
            if (link.Key.Remote == state.Address.Key)
            {
                Apply(link.Value, state);
            }
        }
    }

    private void OnTransmitted(TransmittedEvent e)
    {
        // A burst to everyone (a beacon, NODES, an unproto frame) belongs to no link, and Everyone
        // has no key: a throw here is inside the modem's lock on the receive thread.
        if (!HasKey(e.Address))
        {
            return;
        }

        if (T1FromReplyWait)
        {
            SetT1FromReplyWait(e);
        }
        else
        {
            SetT1FromBurst(e);
        }
    }

    /// <summary>The burst that just went: its own upper reply wait is the one the stack's timer should wait for, not the full-burst figure in the link state. The event names the peer, not the local
    /// identity, so every attached session to that peer gets the figure.</summary>
    private void SetT1FromBurst(TransmittedEvent e)
    {
        if (TuningOverride is not null)
        {
            return;
        }

        // The first-contact timer stands until the link is located and both rates are known.
        if (!_latest.TryGetValue(e.Address.Key, out LinkStateEvent known)
            || !known.Located
            || known.RateBitsPerSecond is not > 0
            || known.RecommendedRateBitsPerSecond is not { } backRate
            || backRate <= 0
            || known.ReplyWaitUpperSeconds is not > 0)
        {
            return;
        }

        TimeSpan t1 = LinkTuner.Timer(e.ReplyWaitUpperSeconds, backRate, FrameBytes);
        lock (_timerGate)
        {
            foreach (KeyValuePair<LinkKey, Ax25Session> link in _linked)
            {
                if (link.Key.Remote == e.Address.Key)
                {
                    _perBurst[link.Key] = t1;
                    link.Value.Context.T1V = t1;
                    link.Value.Context.Srt = t1 / 2;
                }
            }
        }
    }

    /// <summary>For the bracket proof: gives every session to the peer the retry time the library says this burst's reply should take.</summary>
    private void SetT1FromReplyWait(TransmittedEvent e)
    {
        if (e.Address.IsEveryone)
        {
            return;
        }

        TimeSpan t1 = TimeSpan.FromSeconds(e.ReplyWaitUpperSeconds);
        foreach (KeyValuePair<LinkKey, Ax25Session> link in _linked)
        {
            if (link.Key.Remote == e.Address.Key)
            {
                link.Value.Context.T1V = t1;
                link.Value.Context.Srt = t1 / 2;
            }
        }
    }

    /// <summary>Everyone and the empty address name no link and have no key.</summary>
    private static bool HasKey(LinkAddress address) => !address.IsEveryone && !address.IsEmpty;

    private readonly record struct LinkKey(uint Local, uint Remote)
    {
        public static LinkKey Of(Ax25Session session) => new(
            LinkAddress.FromAscii(session.Context.Local.ToString()).Key,
            LinkAddress.FromAscii(session.Context.Remote.ToString()).Key);
    }
}
