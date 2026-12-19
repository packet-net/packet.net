using Packet.Ax25.Sdl;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Session;

/// <summary>
/// One AX.25 connection's runtime state machine. Sits between the link
/// layer (frames arriving as events) and the upper-layer service-access
/// point (DL primitives, also as events).
/// </summary>
/// <remarks>
/// <para>
/// The session is fed events via <see cref="PostEvent"/>. For each event
/// it looks up the codegen-emitted transition table for the current
/// state, filters by the typed <see cref="SdlEvent"/> the event maps to,
/// evaluates guards, picks the matching
/// transition, executes its action chain, and updates the current state.
/// </para>
/// <para>
/// Transitions are sourced from the static tables in
/// <c>Packet.Ax25.Sdl</c> - one table per <c>(machine, state)</c>
/// transcription. Until we have a richer codegen-derived registry, the
/// caller passes in the table-by-state-name map at construction.
/// </para>
/// </remarks>
public sealed class Ax25Session
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<TransitionSpec>> transitionsByState;
    private readonly IActionDispatcher dispatcher;
    private readonly GuardEvaluator guards;
    private readonly ITimerScheduler scheduler;
    private readonly Action<Ax25Event>? onUnhandledEvent;

    // Run-to-completion machinery: events posted re-entrantly (from inside an
    // action's signal handler - e.g. a construction site granting LM-SEIZE by
    // posting LM-SEIZE-confirm back) are queued here and dispatched after the
    // in-flight transition commits. See PostEvent's remarks. (#327)
    private readonly Queue<Ax25Event> deferredEvents = new();
    private readonly object dispatchGate = new();
    private bool dispatching;

    // Inputs the current state saved (the figure's Save symbol), head first in arrival order.
    // Consumed in the first state entered that does not save them (Ax25TableSurface;
    // docs/explorer.md pinned semantic 19; AX.25 2.2 C1.2). Queue discards and link resets
    // leave this queue alone.
    private readonly List<Ax25Event> heldInputs = new();
    private bool releasingHeldInputs;

    // Early-inbound replay buffer. A consumer that wraps this session (the node's
    // Ax25NodeConnection) subscribes to DataLinkSignalEmitted, but for an OUTBOUND
    // session that is already connected by the time it is wrapped, the peer may have
    // sent data - a node's connect banner is the canonical case - in the window
    // between connect and subscribe, and the event fires it into the void. We buffer
    // inbound DL-DATA indications here (under dispatchGate, so it's consistent with
    // emission) until the next replay-consumer attaches via AttachConsumerWithReplay,
    // which atomically replays then subscribes and disarms. Bounded so a session that
    // is only ever tapped via the raw event (a NET/ROM interlink) can't grow it.
    //
    // The link ending is buffered too (DL-DISCONNECT indication or confirm), in order
    // after the data: a peer that answers the SABM and hangs up at once puts its DISC in
    // that same window, and a consumer that never hears the link end waits on it for
    // ever (packet.net#843, an RHPv2 open whose handle never got its close push).
    //
    // Armed PER CONNECTION, not once per object: Ax25Listener caches and REUSES an
    // Ax25Session per (local, remote) across connect/disconnect cycles (it evicts only
    // on LRU overflow, never on disconnect), so a one-shot buffer would stay disarmed
    // on every re-dial and silently drop the banner on the 2nd+ connect to a peer -
    // packet.net#659, the bug the first-connect replay test never saw. RaiseDataLinkSignal
    // re-arms it whenever the link (re)establishes (DL-CONNECT confirm/indication),
    // which always precedes the peer's post-connect data, so each connection replays
    // its own early inbound exactly as a fresh session would.
    private List<DataLinkSignal>? earlyInbound = new();
    private const int MaxEarlyInbound = 32;

    // ax25spec#9 (Ax25Spec9AckProgressResetsRc): set when a committed transition
    // advances V(A); consumed at the next T1 expiry to clamp RC. See
    // PreClampRetryCountOnT1Expiry.
    private bool vaAdvancedSinceT1Expiry;

    // Ax25Spec114RepeatedConnectUaIgnored (#842): the encoded UA that took this link to Connected, kept
    // only while it is still the last frame the peer sent. A byte-identical UA arriving next
    // is a second delivery of it, not the figure's unexpected UA. See IsRepeatedConnectUa.
    private byte[]? connectingUa;

    // Ax25Spec114UnexpectedUaIgnored (#874): the last UA dropped on the up link, kept until the peer shows
    // it carried on (an in-sequence I frame) or the link leaves the connected states. If the
    // peer's next I frame instead restarts at N(S) = 0 while V(r) is not 0, the peer reset on
    // the SABM(E) that UA answered, and this UA was the figure's unexpected UA after all: it is
    // dispatched then, so the reset is run and reported rather than the peer's resent frames
    // being taken for duplicates. See IsUaOnUpLink and PeerSequenceRestarted.
    private UaReceived? droppedUa;

    // The information field (with its PID) of the last I frame numbered 0 taken from the peer,
    // for PeerSequenceRestarted: a duplicated or retransmitted 0 carries the same bytes as the one
    // already delivered, a restarted sequence brings new ones.
    private byte[]? lastFrameZero;

    // Ax25Spec50RepeatedConnectSabmReacknowledged (#856): true once this session has answered a SABM(E)
    // from the peer (figc4.1 accepting its call, figc4.2 / figc4.6 answering it while our own
    // dial waited, or the figure's reset on one), until the peer sends anything that moves a
    // sequence variable (an I or S frame), or this end re-establishes the link itself. A
    // SABM(E) of the link's modulo arriving then is the peer still waiting for our UA, not the
    // figure's reset: both ends are at V(a) = V(r) = 0 either way. See IsRepeatedConnectSabm.
    private bool peerCallAnswered;

    /// <summary>The session's mutable per-connection state.</summary>
    public Ax25SessionContext Context { get; }

    /// <summary>Current state name, matching the SDL <c>state:</c> field.</summary>
    public string CurrentState { get; private set; }

    /// <summary>Inputs held by a save, in arrival order. Internal for the table-surface tests.</summary>
    internal IReadOnlyList<Ax25Event> HeldInputs => heldInputs;

    /// <summary>
    /// True while any input is held by a save, read under the dispatch lock so a caller sees the
    /// queue after the dispatch that filled or released it has finished. Used by the listener to
    /// keep a new dial off a cached session that still owes another caller's held request.
    /// </summary>
    internal bool HasHeldInputs
    {
        get
        {
            lock (dispatchGate)
            {
                return heldInputs.Count > 0;
            }
        }
    }

    /// <summary>
    /// <see cref="CurrentState"/> as it stands once any dispatch in progress has finished,
    /// signals and deferred events included. <see cref="CurrentState"/> moves on before a
    /// transition's actions run, so a reader on another thread can see the next state while
    /// that transition is still raising its signals; this waits them out instead
    /// (packet.net#844: a dial must not arm while a release is still raising its
    /// DL-DISCONNECT). Not for use from inside a signal handler of this session.
    /// </summary>
    internal string SettledState
    {
        get
        {
            lock (dispatchGate)
            {
                return CurrentState;
            }
        }
    }

    /// <summary>
    /// True when this link has nothing left to deliver: no DL-DATA request is waiting to be
    /// dispatched, the I-frame queue is empty, and every I-frame sent has been acknowledged
    /// (V(A) = V(S)). Read under the dispatch lock, so it never sees a transition half-done
    /// (an I-frame taken off the queue whose V(S) has not yet moved). An upper layer uses it
    /// to disconnect only once everything it handed down has reached the peer, which the
    /// DL-DISCONNECT request itself does not wait for (packet.net#850). Safe to read from a
    /// signal or <see cref="TransitionFired"/> handler of this session.
    /// </summary>
    public bool AllSentDataAcknowledged
    {
        get
        {
            lock (dispatchGate)
            {
                if (Context.IFrameQueue.Count != 0 || Context.VA != Context.VS)
                {
                    return false;
                }

                foreach (var deferred in deferredEvents)
                {
                    if (deferred is DlDataRequest)
                    {
                        return false;
                    }
                }

                return true;
            }
        }
    }

    /// <summary>
    /// Sends the link's acknowledgement again through the tables' own delayed-acknowledgement arm, for a supervisory response with F=0 and N(R) <paramref name="receiveNumber"/> that the far end did not
    /// decode. Only while it still describes the link: the session is Connected, its own receiver is not busy, V(R) is still <paramref name="receiveNumber"/>, no acknowledgement is pending, and this
    /// V(R)'s acknowledgement has not already been sent again (<see cref="Ax25SessionContext.AcknowledgedAgain"/>, cleared when V(R) is next assigned). Then
    /// Acknowledge Pending is set, as the I-frame arms set it for the frames that RR answered, and LM-SEIZE confirm is dispatched, as T2's expiry does: the Connected arm runs Clear Acknowledge Pending,
    /// Enquiry Response (F=0, an RR response with N(R) = V(R)) and LM-RELEASE, and touches no timer, state or sequence variable. Checked and dispatched under the dispatch lock, so no other input can come
    /// between. Returns null when sent, or why not.
    /// </summary>
    internal string? AcknowledgeAgain(int receiveNumber)
    {
        lock (dispatchGate)
        {
            if (dispatching)
            {
                return "session mid-transition";
            }

            if (CurrentState != "Connected")
            {
                return CurrentState == "TimerRecovery" ? "already recovering" : $"not connected ({CurrentState})";
            }

            if (Context.OwnReceiverBusy)
            {
                // The F=0 enquiry response in the tables is always an RR: sending it now would tell the far end we can take frames.
                return "own receiver busy";
            }

            if (Context.VR != receiveNumber)
            {
                return "receive state moved on since";
            }

            if (Context.AcknowledgePending)
            {
                return "acknowledgement already pending";
            }

            if (Context.AcknowledgedAgain)
            {
                // Once per N(R): a resend lost in a long fade is not followed by another every round trip. The far end's own T1 poll recovers from there, as it did before.
                return "RR already sent again for this N(R)";
            }

            Context.AcknowledgePending = true;
            PostEvent(new LmSeizeConfirm());
            Context.AcknowledgedAgain = true;
            return null;
        }
    }

    /// <summary>
    /// The event currently being dispatched. Non-null only during
    /// guard evaluation and action execution; <c>null</c> outside of
    /// <see cref="PostEvent"/>. Frame-aware bindings read this to
    /// resolve predicates like <c>P_eq_1</c>, <c>command</c>,
    /// <c>N_s_eq_V_r</c> against the triggering frame.
    /// </summary>
    public Ax25Event? CurrentTrigger { get; private set; }

    /// <summary>
    /// Raised when the session's dispatcher emits a Layer-3 signal
    /// (DL-CONNECT-confirm, DL-DATA-indication, DL-DISCONNECT-indication,
    /// DL-ERROR-indication, …). Consumers external to the session
    /// rig - typically <see cref="Ax25Listener"/>-side UI / app code -
    /// subscribe here instead of supplying a <c>sendUpward</c>
    /// closure at dispatcher-construction time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The Listener wires every session's dispatcher with a
    /// <c>sendUpward</c> shim that fan-outs into both the listener's
    /// own per-session queue (for <see cref="Ax25Listener.ConnectAsync(Packet.Core.Callsign, System.Threading.CancellationToken)"/>
    /// to await DL-CONNECT-confirm) AND this event (for UI / app
    /// observers that want push-style delivery). Pre-listener callers
    /// that build sessions directly via the <see cref="Ax25Session"/>
    /// constructor can still wire their own sink - this event is
    /// raised additively, never replacing the dispatcher's
    /// construction-time callback.
    /// </para>
    /// <para>
    /// Subscribers run synchronously on the thread that posted the
    /// triggering event into <see cref="PostEvent"/>. Keep handlers
    /// fast - long-running work belongs on a different task.
    /// </para>
    /// <para>
    /// Each subscriber is invoked in isolation: a handler that throws is logged by
    /// nothing and swallowed, and the remaining subscribers still run. That is not
    /// politeness, it is a safety property - these signals are raised from inside
    /// the transition's action chain, so an escaping exception would trip the #225
    /// rollback and undo state and timers for a transition whose frames are already
    /// on the wire.
    /// </para>
    /// </remarks>
    public event EventHandler<DataLinkSignal>? DataLinkSignalEmitted;

    /// <summary>
    /// Raise the <see cref="DataLinkSignalEmitted"/> event. Called by
    /// the dispatcher's <c>sendUpward</c> shim - typically wired by
    /// <see cref="Ax25Listener"/> at session-creation time. Public so
    /// custom rigs that build their own dispatcher can chain into the
    /// event from their own <c>sendUpward</c> callback.
    /// </summary>
    public void RaiseDataLinkSignal(DataLinkSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        // Serialise the buffer-append with AttachConsumerWithReplay's replay+subscribe so a
        // late-attaching consumer neither misses nor double-receives a signal. The dispatch
        // path already holds dispatchGate (reentrant here, ~free); a custom rig calling this
        // directly is simply serialised, which is safe.
        lock (dispatchGate)
        {
            // (Re-)arm the early-inbound buffer as the link comes up. A cached session
            // re-dialled to the same peer arrives here with the buffer disarmed by the
            // PREVIOUS connection's consumer; re-arming on the fresh connect confirm/
            // indication - which the SDL emits before any post-connect I-frame - makes
            // this connection replay its own banner just like a fresh session would
            // (packet.net#659). A connect signal is never itself buffered inbound data.
            if (signal is DataLinkConnectConfirm or DataLinkConnectIndication)
            {
                earlyInbound = new();
            }
            else if (earlyInbound is { } buffered
                && ((signal is DataLinkDataIndication && buffered.Count < MaxEarlyInbound)
                    || (signal is DataLinkDisconnectIndication or DataLinkDisconnectConfirm && buffered.Count <= MaxEarlyInbound)))
            {
                // The link's end gets one slot past the data bound, so a peer that sends more
                // than the buffer holds and then hangs up still ends the consumer's connection.
                buffered.Add(signal);
            }
            SafeInvokeSignal(signal);
        }
    }

    /// <summary>
    /// Invoke each <see cref="DataLinkSignalEmitted"/> subscriber independently,
    /// swallowing a fault per handler.
    /// </summary>
    /// <remarks>
    /// This runs inside the dispatch try that implements the #225 rollback: the
    /// dispatcher's <c>sendUpward</c> raises the upward signals from inside
    /// <c>SdlLoopExecutor.Execute</c>. An application handler that threw therefore
    /// used to unwind into that catch and roll the transition back - restoring the
    /// timers and the previous state <em>after</em> the transition's frames were
    /// already on the wire, leaving the peer connected and this end Disconnected and
    /// silent (packet-net/packet.net#696). A consumer's bug cannot be allowed to
    /// rewrite link state, so the isolation matches
    /// <c>Ax25Listener.SafeInvoke</c> (SessionAccepted / FrameTraced) and
    /// <see cref="TransitionFired"/>, which is deliberately raised outside the try.
    /// </remarks>
    private void SafeInvokeSignal(DataLinkSignal signal)
    {
        var handler = DataLinkSignalEmitted;
        if (handler is null)
        {
            return;
        }

        foreach (var del in handler.GetInvocationList())
        {
            try { ((EventHandler<DataLinkSignal>)del).Invoke(this, signal); }
            catch (Exception) { /* swallowed; see the remarks above */ }
        }
    }

    /// <summary>
    /// Subscribe <paramref name="handler"/> to <see cref="DataLinkSignalEmitted"/>, first
    /// replaying any inbound DL-DATA indications that were emitted <em>before</em> this call,
    /// and the link's end (DL-DISCONNECT indication or confirm) if that came too, in the order
    /// they were emitted - the early-inbound buffer. Atomic with respect to emission (both take the session's
    /// dispatch gate), so a signal in flight is delivered to the handler exactly once, with no
    /// loss and no duplication. Used by an outbound consumer (the node's Ax25NodeConnection)
    /// that can only wrap the session after <see cref="Ax25Listener.ConnectAsync(Packet.Core.Callsign, System.Threading.CancellationToken)"/> has already
    /// returned a connected link - closing the window in which a peer's immediate greeting
    /// (e.g. a node's connect banner) would otherwise be dropped, or a peer that hangs up
    /// straight after its UA would leave the consumer holding a link that has already gone
    /// (packet.net#843). The attach disarms the buffer
    /// (this consumer now owns the live stream); <see cref="RaiseDataLinkSignal"/> re-arms it on
    /// the next connect confirm/indication so a re-dialled cached session replays afresh. Raw
    /// <c>DataLinkSignalEmitted += </c> subscribers are unaffected either way.
    /// </summary>
    public void AttachConsumerWithReplay(EventHandler<DataLinkSignal> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (dispatchGate)
        {
            if (earlyInbound is { } buffered)
            {
                foreach (var signal in buffered)
                {
                    handler(this, signal);
                }
                earlyInbound = null;   // disarm: this consumer now owns the live stream
            }
            DataLinkSignalEmitted += handler;
        }
    }

    /// <summary>
    /// Raised after a transition fires: its guard matched the triggering event,
    /// its action chain ran to completion, and <see cref="CurrentState"/> has
    /// advanced to the transition's <c>Next</c>. The argument is the matched
    /// <see cref="TransitionSpec"/> (its <c>From</c> is the pre-transition state,
    /// its <c>Id</c> the codegen transition id). An observability hook - for
    /// transition-coverage instrumentation, tracing, or metrics - that fires
    /// only on a handled event (an unhandled event goes to
    /// <c>onUnhandledEvent</c>, not here) and only once the transition has
    /// committed (a transition whose actions throw is rolled back and not
    /// raised). Handlers run synchronously on the posting thread, after the
    /// state has advanced; keep them fast and non-throwing.
    /// </summary>
    public event EventHandler<TransitionSpec>? TransitionFired;

    /// <summary>
    /// Construct a session.
    /// </summary>
    /// <param name="context">Mutable session state - sequence variables, flags, queues.</param>
    /// <param name="scheduler">Timer scheduler the dispatcher arms / cancels.</param>
    /// <param name="dispatcher">Action interpreter - turns action strings into context mutations and frame-send signals.</param>
    /// <param name="guards">Guard evaluator - evaluates a transition's typed <see cref="GuardTerm"/> conjunction against the session state.</param>
    /// <param name="transitionsByState">
    /// Lookup of state name → transitions out of that state. Typically populated
    /// from the codegen's static tables (e.g.
    /// <c>Ax25TableSurface.DataLinkTransitionsByState</c>).
    /// </param>
    /// <param name="initialState">State the session starts in. Must be a key in <paramref name="transitionsByState"/>.</param>
    /// <param name="onUnhandledEvent">
    /// Optional hook fired when an event arrives that has no matching transition.
    /// Defaults to silently dropping the event (matching SDL semantics - events
    /// in states that don't handle them are ignored).
    /// </param>
    public Ax25Session(
        Ax25SessionContext context,
        ITimerScheduler scheduler,
        IActionDispatcher dispatcher,
        GuardEvaluator guards,
        IReadOnlyDictionary<string, IReadOnlyList<TransitionSpec>> transitionsByState,
        string initialState,
        Action<Ax25Event>? onUnhandledEvent = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(transitionsByState);
        ArgumentNullException.ThrowIfNull(initialState);

        if (!transitionsByState.ContainsKey(initialState))
        {
            throw new ArgumentException($"initial state '{initialState}' is not present in the transition map", nameof(initialState));
        }

        this.Context = context;
        this.scheduler = scheduler;
        this.dispatcher = dispatcher;
        this.guards = guards;
        this.transitionsByState = transitionsByState;
        this.CurrentState = initialState;
        this.onUnhandledEvent = onUnhandledEvent;

        // Auto-wire the default subroutine registry so figc4.7-generated
        // SubroutineSpecs walk their paths through this session's
        // dispatcher + guards. Custom ISubroutineRegistry implementations
        // and tests that pre-register delegates via Register() are
        // unaffected (Register is sticky - Wire skips overridden names).
        if (dispatcher is ActionDispatcher ad && ad.Subroutines is DefaultSubroutineRegistry defaultReg)
        {
            defaultReg.Wire(dispatcher, guards);
        }
    }

    /// <summary>
    /// Drive one event through the state machine. Looks up transitions for
    /// the current state, picks the first whose typed <c>On</c>
    /// (<see cref="SdlEvent"/>) matches the event (via <c>ToSdlEvent</c>) and
    /// whose guard evaluates true, runs its actions, and advances to
    /// <c>Next</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An input the current state saves (its generated <c>Saves</c> list in
    /// <see cref="Ax25TableSurface"/>) causes nothing and is held in arrival order; after a
    /// committed transition the held inputs the entered state does not save are dispatched
    /// again through this path, in order (docs/explorer.md pinned semantic 19; AX.25 2.2 C1.2).
    /// </para>
    /// <para>
    /// Events with no matching transition are passed to
    /// <see cref="onUnhandledEvent"/> (or silently dropped). The current
    /// state is unchanged in that case.
    /// </para>
    /// <para>
    /// Dispatch is run-to-completion: a <see cref="PostEvent"/> issued from
    /// <em>inside</em> a dispatch (an action's signal handler posting back into
    /// the session - e.g. the construction sites granting <c>LM-SEIZE</c> by
    /// answering the <c>LM-SEIZE Request</c> signal with an
    /// <see cref="LmSeizeConfirm"/>) is deferred and dispatched after the
    /// in-flight transition commits, in post order. Inline re-entrant dispatch
    /// would corrupt <see cref="CurrentTrigger"/>/<see cref="CurrentState"/>
    /// (the outer transition's <c>Next</c> would clobber the inner's), and in
    /// figc4.3's I-frame path the <c>LM-SEIZE Request</c> action runs
    /// <em>before</em> <c>Set Ack Pending</c>, so an inline confirm would
    /// match the no-ack-pending branch and silently drop the delayed ack
    /// (packet-net/packet.net#327). If a dispatch throws, any not-yet-dispatched
    /// deferred events are dropped - consistent with the #225 contract where a
    /// failed transition keeps the session alive and leaves recovery to
    /// T1/N2 rather than running follow-on work against half-applied state.
    /// </para>
    /// </remarks>
    public void PostEvent(Ax25Event evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        // A DL-DATA request is bounded by N1 (the peer rejects a longer I frame and
        // re-establishes the link, packet.net#808). Posted raw, an over-N1 byte-stream
        // payload is split into N1-sized requests here, and an over-N1 datagram is refused
        // (a segment the negotiated segmenter produced is within N1 by construction, so one
        // over N1 is malformed and refused like any datagram). Under the gate, so the pieces
        // of one request are not interleaved with another poster's, and N1 is read once.
        if (evt is DlDataRequest dr && dr.Data.Length > Context.N1)
        {
            lock (dispatchGate)
            {
                foreach (var part in SegmentationLayer.SplitAtN1(dr.Data, dr.Pid, Context.N1))
                {
                    PostEvent(part);
                }
            }
            return;
        }

        // Cross-thread serialisation. Real posters genuinely race: the
        // listener's inbound pump (frame events), timer-expiry callbacks
        // (SystemTimerScheduler fires them on TimeProvider timer threads), and
        // upper-layer callers (ConnectAsync / SendData on whatever thread the
        // app uses). Without the gate, two threads can both observe
        // `dispatching == false` and dispatch concurrently - corrupting the
        // deferred Queue and the run-to-completion invariant - or one thread's
        // enqueue can be wiped by the other's `deferredEvents.Clear()` (a
        // silently lost event; found by tools/Packet.LinkBench bulk transfers).
        // Monitor is reentrant, so a re-entrant post from inside a dispatch on
        // the SAME thread (an action's signal handler posting back - the #327
        // case) passes straight through to the deferred queue exactly as
        // before; only genuinely concurrent posters now wait their turn.
        lock (dispatchGate)
        {
            if (dispatching)
            {
                deferredEvents.Enqueue(evt);
                return;
            }

            dispatching = true;
            try
            {
                DispatchEvent(evt);
                DrainIFrameQueue();
                while (deferredEvents.TryDequeue(out var deferred))
                {
                    DispatchEvent(deferred);
                    DrainIFrameQueue();
                }
            }
            finally
            {
                dispatching = false;
                deferredEvents.Clear();
            }
        }
    }

    private void DispatchEvent(Ax25Event evt)
    {
        // SDL save (docs/explorer.md pinned semantic 19; AX.25 2.2 C1.2): an input the current
        // state saves causes nothing in this state. It joins the held inputs, after any already
        // held, and waits for a state that does not save it. An explicit save takes precedence
        // over any arm, catch-all or unhandled path.
        if (IsSavedHere(evt))
        {
            heldInputs.Add(evt);
            return;
        }

        if (!transitionsByState.ContainsKey(CurrentState))
        {
            throw new InvalidOperationException($"no transitions defined for current state '{CurrentState}'");
        }

        // ax25spec#9 (Ax25Spec9AckProgressResetsRc), step 2 of 2: the figures
        // only reset RC on the fully-acked Timer-Recovery checkpoint
        // (t18/t21/t23 …_yes_yes_yes → Connected, RCAssign0), so a sustained
        // transfer that lives in Timer Recovery with frames always in flight
        // ratchets RC across a WORKING link and dies (t21_t1_expiry_yes_no:
        // DL-ERROR I → DM) at the N2'th lifetime T1 hiccup - reproduced by
        // tools/Packet.LinkBench over net-sim. If V(A) advanced since the last
        // T1 expiry, the link is demonstrably alive, so this expiry is the
        // FIRST of a new consecutive-failure run: clamp RC to 1 before the
        // RCEqN2 guard is evaluated. Clamping (not zeroing) keeps Select_T1's
        // RC==0 Karn branch meaning what the figures intend - "no
        // retransmission in progress, round-trip sample is clean".
        if (evt is T1Expiry && Context.Quirks.Ax25Spec9AckProgressResetsRc)
        {
            if (vaAdvancedSinceT1Expiry && Context.RC > 1)
            {
                Context.RC = 1;
            }
            vaAdvancedSinceT1Expiry = false;
        }

        if (IsRepeatedConnectSabm(evt))
        {
            ReacknowledgeConnectSabm(evt);
            return;
        }

        if (IsUaOnUpLink(evt))
        {
            droppedUa = (UaReceived)evt;
            return;
        }

        if (IsRepeatedConnectUa(evt))
        {
            return;
        }

        bool committed = false;
        if (droppedUa is { } ua && PeerSequenceRestarted(evt))
        {
            // The peer's sequence starts over: it reset on the SABM(E) this UA answered. Run the
            // figure's UA arm now (DL-ERROR, Establish Data Link), before this I frame, which the
            // establishment state then discards as the figure does; the peer resets again on our
            // SABM(E) and both ends start from zero, told.
            droppedUa = null;
            committed |= DispatchFigure(ua);
        }
        else if (droppedUa is not null && IsInSequenceIFrame(evt))
        {
            droppedUa = null;
        }

        committed |= DispatchFigure(evt);
        if (committed)
        {
            ReleaseHeldInputs();
        }
    }

    /// <summary>
    /// Return the machine to <paramref name="state"/> without dispatching an input: used by the
    /// management data-link driver to stop an exchange when the data link leaves the connected
    /// states. Clears held inputs and deferred events and waits for any dispatch in progress.
    /// </summary>
    internal void StopToState(string state)
    {
        if (!transitionsByState.ContainsKey(state))
        {
            throw new ArgumentException($"initial state '{state}' is not present in the transition map", nameof(state));
        }

        lock (dispatchGate)
        {
            CurrentState = state;
            heldInputs.Clear();
            deferredEvents.Clear();
            droppedUa = null;
            connectingUa = null;
            lastFrameZero = null;
            peerCallAnswered = false;
            vaAdvancedSinceT1Expiry = false;
            CurrentTrigger = null;
        }
    }

    private bool IsSavedHere(Ax25Event evt)
    {
        // ax25spec#132: figure C5.2 saves an XID command received while negotiating. With the
        // quirk on it is answered at once by Ready's XID Command arms (figure C5.1) and the
        // negotiation carries on, so it is not held.
        if (evt is XidCommandReceived
            && string.Equals(CurrentState, "Negotiating", StringComparison.Ordinal)
            && Context.Quirks.Ax25Spec132MdlAnswersXidCommandWhileNegotiating)
        {
            return false;
        }

        return Ax25TableSurface.Saves(CurrentState, ToSdlEvent(evt));
    }

    /// <summary>
    /// After a committed transition, consume the held inputs the new state does not save, in
    /// arrival order, through the normal dispatch path; each released transition may enter a
    /// state that releases the next. Inputs the new state still saves keep their place. A
    /// replayed input is handled exactly as a fresh one would be (docs/explorer.md pinned
    /// semantic 19), including the unhandled path when the state has no arm for it.
    /// </summary>
    private void ReleaseHeldInputs()
    {
        if (releasingHeldInputs)
        {
            return;
        }

        releasingHeldInputs = true;
        try
        {
            while (true)
            {
                var index = heldInputs.FindIndex(h => !IsSavedHere(h));
                if (index < 0)
                {
                    return;
                }

                var input = heldInputs[index];
                heldInputs.RemoveAt(index);
                DispatchEvent(input);
            }
        }
        finally
        {
            releasingHeldInputs = false;
        }
    }

    private bool DispatchFigure(Ax25Event evt)
    {
        var stateTransitions = transitionsByState[CurrentState];

        // Expose the trigger to frame-aware guard bindings + the
        // dispatcher's TransitionContext. Cleared in the finally so
        // a thrown action doesn't leave stale state on the session.
        CurrentTrigger = evt;
        try
        {
            var on = ToSdlEvent(evt);
            TransitionSpec? match = null;
            foreach (var t in stateTransitions)
            {
                if (t.On != on)
                {
                    continue;
                }

                if (!guards.Evaluate(t.Guard))
                {
                    continue;
                }

                match = t;
                break;
            }

            // ax25spec#132: figure C5.2 saves an XID command received while negotiating. With the
            // quirk on it is answered at once by the XID Command arms of Ready (figure C5.1).
            if (match is null
                && on == SdlEvent.XIDCommandReceived
                && Context.Quirks.Ax25Spec132MdlAnswersXidCommandWhileNegotiating
                && string.Equals(CurrentState, "Negotiating", StringComparison.Ordinal)
                && transitionsByState.TryGetValue("Ready", out var readyTransitions))
            {
                foreach (var t in readyTransitions)
                {
                    if (t.On == on && guards.Evaluate(t.Guard))
                    {
                        match = t;
                        break;
                    }
                }
            }

            if (match is null)
            {
                onUnhandledEvent?.Invoke(evt);
                return false;
            }

            // figc4.6 DM-no-degrade gap (Ax25Spec48DmRejectionDegradesToV20): a DM
            // received in AwaitingV22Connection means the peer can't do v2.2, so it
            // must degrade to v2.0/SABM exactly like the FRMR fallback - NOT honour
            // the figure-literal F=1 teardown. Substitute the matched DM transition
            // for figc4.6's own t14_frmr_received transition (the v2.0 re-establish:
            // SRT reset → Establish_Data_Link → AwaitingConnection). The companion
            // IsExtended=false force (ApplyPreExecutionQuirks) makes Establish emit
            // SABM. See ResolveDmDegradeMatch for the full rationale + scope.
            match = ResolveDmDegradeMatch(match, stateTransitions);

            // Capture the armed-timer set before running the actions. If an
            // action throws part-way through (e.g. an unexpected verb for this
            // trigger), the side-effects already applied stay, but we restore
            // the pre-transition timers so a half-applied transition can't leave
            // the link watchdog (T1) cancelled and the session silently wedged -
            // it stays live so T1 / N2 drive recovery or a clean disconnect.
            // CurrentState is only advanced on success. (packet-net/packet.net#225)
            var timerState = scheduler.CaptureState();
            var vaBefore = Context.VA;
            var vsBefore = Context.VS;
            var stateBefore = CurrentState;
            (dispatcher as ActionDispatcher)?.TakeDiscardedCount();
            try
            {
                var tx = new TransitionContext(Context, scheduler, evt);
                ApplyPreExecutionQuirks(match);
                // Advance CurrentState BEFORE running the actions, not after. The action
                // chain raises the upward DL signals (DL-CONNECT-confirm, DL-DISCONNECT-…)
                // that callers block on - e.g. Ax25Listener.ConnectAsync resolves on
                // DataLinkConnectConfirm. With the advance ordered after the actions, a
                // caller resuming from ConnectAsync (on another thread) could read
                // CurrentState a hair before the dispatch thread settled it and see the
                // pre-transition state ("AwaitingV22Connection" instead of "Connected") -
                // a real race that flaked the interop connect tests under CPU contention,
                // and a latent one behind every "await connect-confirm; assert Connected"
                // assertion. Settling the state first makes the signal and the observable
                // state consistent: when the confirm fires, CurrentState is already the
                // next state. Nothing in the action/guard path reads CurrentState (guards
                // matched above off the pre-transition state; SDL verbs work on Context),
                // so this only changes what synchronous signal observers see - correctly.
                CurrentState = ResolveNextState(match);
                SdlLoopExecutor.Execute(match.Actions, match.Loops, dispatcher, guards, tx);
            }
            catch
            {
                // #225: a half-applied transition must not advance CurrentState - restore
                // the pre-transition state (and timers) so the link watchdog stays live.
                scheduler.RestoreState(timerState);
                CurrentState = stateBefore;
                throw;
            }

            // ax25spec#9 (Ax25Spec9AckProgressResetsRc), step 1 of 2: note that
            // this transition advanced V(A) - the peer acknowledged NEW data.
            // The RC clamp itself happens at the next T1 expiry (see
            // PreClampRetryCountOnT1Expiry); RC is deliberately NOT zeroed here
            // because RC==0 is also the figures' Karn signal to Select_T1 ("no
            // retransmission in progress - safe to sample the round trip"), and
            // a mid-recovery zero would feed retransmit-polluted samples into
            // the SRT estimator.
            if (Context.VA != vaBefore)
            {
                vaAdvancedSinceT1Expiry = true;
            }

            NoteConnectingUa(evt, stateBefore);
            NotePeerCall(evt, stateBefore);
            NoteFrameZero(evt, stateBefore);
            NoteReset(match, stateBefore, vsBefore, vaBefore);

            // Transition committed (state advanced, timers kept) - notify
            // observers. Raised here rather than inside the try so a throwing
            // observer can't trip the timer-rollback path.
            TransitionFired?.Invoke(this, match);
            return true;
        }
        finally
        {
            CurrentTrigger = null;
        }
    }

    /// <summary>
    /// <see cref="Ax25SessionQuirks.Ax25Spec114UnexpectedUaIgnored"/>: true when <paramref name="evt"/> is a UA
    /// received while the link is up, which is then dropped before the figure can read it as the
    /// §6.5 unexpected UA (figc4.4 <c>t17_ua_received_*</c>, figc4.5 <c>t11_ua_received</c>) and
    /// reset the link. With no SABM(E) or DISC of ours outstanding, it can only be a late or
    /// repeated answer to the one that set the link up. The windows of the two narrower quirks
    /// are left as they are: a UA closes neither.
    /// </summary>
    private bool IsUaOnUpLink(Ax25Event evt) =>
        Context.Quirks.Ax25Spec114UnexpectedUaIgnored
        && evt is UaReceived
        && CurrentState is "Connected" or "TimerRecovery";

    /// <summary>
    /// True when <paramref name="evt"/> is an I frame from the peer numbered 0 while this end has
    /// already received frames on the link (V(r) is not 0): the peer's send sequence has started
    /// over. After a dropped UA that is the sign of a peer that reset on the SABM(E) the UA
    /// answered, as a figure-following peer does (direwolf, rax25, the Linux kernel), rather than
    /// re-acknowledging it (#857, LinBPQ). Taking its resent frames for duplicates would discard
    /// and acknowledge them, and nobody would know; running the figure's reset instead costs what
    /// the peer's own reset already cost, and tells both ends.
    /// </summary>
    private bool PeerSequenceRestarted(Ax25Event evt) =>
        evt is IFrameReceived i
        && CurrentState is "Connected" or "TimerRecovery"
        && i.Frame.Ns == 0
        && Context.VR != 0
        && !(lastFrameZero is { } seen && seen.AsSpan().SequenceEqual(InfoWithPid(i.Frame)));

    private static byte[] InfoWithPid(Ax25Frame frame)
    {
        var bytes = new byte[frame.Info.Length + 1];
        bytes[0] = frame.Pid ?? 0;
        frame.Info.Span.CopyTo(bytes.AsSpan(1));
        return bytes;
    }

    /// <summary>Remember the bytes of an I frame numbered 0 the figure has just taken in
    /// sequence, so a later copy of it is known for what it is. Forgotten when the link leaves
    /// the connected states.</summary>
    private void NoteFrameZero(Ax25Event evt, string stateBefore)
    {
        if (CurrentState is not ("Connected" or "TimerRecovery"))
        {
            lastFrameZero = null;
        }
        else if (evt is IFrameReceived { Frame.Ns: 0 } i && stateBefore is "Connected" or "TimerRecovery")
        {
            lastFrameZero = InfoWithPid(i.Frame);
        }
    }

    /// <summary>True when <paramref name="evt"/> is an I frame carrying the N(S) this end expects
    /// next, other than 0: the peer's sequence carried on past the start, so the UA dropped
    /// before it was a repeat. An in-sequence 0 proves nothing: with V(r) = 0 it is as much a
    /// restarted sequence as a continued one, and the frames after it tell.</summary>
    private bool IsInSequenceIFrame(Ax25Event evt) =>
        evt is IFrameReceived i && i.Frame.Ns != 0 && i.Frame.Ns == Context.VR;

    /// <summary>
    /// <see cref="Ax25SessionQuirks.Ax25Spec114RepeatedConnectUaIgnored"/>: true when <paramref name="evt"/>
    /// is a second delivery of the UA that just connected this link, which is then dropped
    /// before the figure can read it as an unexpected UA (figc4.4 <c>t17_ua_received_*</c>) and
    /// reset the link. Any other frame from the peer ends the window, so only the frame straight
    /// after the connecting UA, and further identical copies of it, can be dropped.
    /// </summary>
    private bool IsRepeatedConnectUa(Ax25Event evt)
    {
        if (connectingUa is not { } connecting || !IsFrameFromPeer(evt))
        {
            return false;
        }

        if (evt is UaReceived repeat
            && Context.Quirks.Ax25Spec114RepeatedConnectUaIgnored
            && string.Equals(CurrentState, "Connected", StringComparison.Ordinal)
            && repeat.Frame.ToBytes().AsSpan().SequenceEqual(connecting))
        {
            return true;
        }

        connectingUa = null;
        return false;
    }

    /// <summary>
    /// Keep the UA that took a dial from AwaitingConnection or AwaitingV22Connection to
    /// Connected (for <see cref="IsRepeatedConnectUa"/>), and forget it once the link leaves
    /// Connected by any route.
    /// </summary>
    private void NoteConnectingUa(Ax25Event evt, string stateBefore)
    {
        if (CurrentState is not ("Connected" or "TimerRecovery"))
        {
            droppedUa = null;
        }

        if (!string.Equals(CurrentState, "Connected", StringComparison.Ordinal))
        {
            connectingUa = null;
        }
        else if (Context.Quirks.Ax25Spec114RepeatedConnectUaIgnored
            && evt is UaReceived connecting
            && stateBefore is "AwaitingConnection" or "AwaitingV22Connection")
        {
            connectingUa = connecting.Frame.ToBytes();
        }
    }

    /// <summary>
    /// <see cref="Ax25SessionQuirks.Ax25Spec50RepeatedConnectSabmReacknowledged"/>: true when
    /// <paramref name="evt"/> is a SABM(E) of the link's modulo arriving on the connected link
    /// from a peer whose SABM(E) this session has answered, while the peer has sent nothing since
    /// that moved a sequence variable. The peer is still waiting for that UA and has retried; the
    /// figure would read the retry as the §6.5 reset (figc4.4 / figc4.5
    /// <c>t1x_sabm(e)_received_*</c>) and discard what this end has queued. Re-acknowledging
    /// keeps the two ends in step: the peer is at V(s) = V(r) = 0, and so are this end's V(a) and
    /// V(r), since nothing from the peer has moved them; what this end has outstanding is sent
    /// from N(S) = 0 by the usual recovery. A SABM(E) of the other modulo, or one after an I or S
    /// frame from the peer, runs the figure: that peer has moved on and may really mean a reset.
    /// Frames that move no sequence variable (UA, XID, UI, TEST) leave the window open. A SABM(E)
    /// on a link this end dialled, from a peer whose call it never answered, runs the figure too:
    /// on the wire that is the same frame as a peer that started over, and the node hands such a
    /// link to a fresh owner.
    /// </summary>
    private bool IsRepeatedConnectSabm(Ax25Event evt)
    {
        if (!Context.Quirks.Ax25Spec50RepeatedConnectSabmReacknowledged
            || !peerCallAnswered
            || CurrentState is not ("Connected" or "TimerRecovery"))
        {
            return false;
        }

        return evt switch
        {
            SabmReceived => !Context.IsExtended,
            SabmeReceived => Context.IsExtended,
            _ => false,
        };
    }

    /// <summary>
    /// Answer the peer's repeated connecting SABM(E) as the figure answers a SABM(E) it does not
    /// act on (figc4.2 <c>t16_sabm_received</c>: <c>F := P</c>, <c>UA</c>), and change nothing
    /// else: no reset, no signal to layer 3, the I-frame queue and timers left as they are.
    /// </summary>
    private static readonly ActionStep[] ReacknowledgeSteps =
    [
        new(Ax25ActionVerb.FAssignP, ActionKind.Processing),
        new(Ax25ActionVerb.UA, ActionKind.SignalLower),
    ];

    private void ReacknowledgeConnectSabm(Ax25Event evt)
    {
        CurrentTrigger = evt;
        try
        {
            dispatcher.Execute(ReacknowledgeSteps, new TransitionContext(Context, scheduler, evt));
        }
        finally
        {
            CurrentTrigger = null;
        }
    }

    /// <summary>
    /// Track whether this session has answered a SABM(E) from the peer and heard nothing from it
    /// since that moved a sequence variable (for <see cref="IsRepeatedConnectSabm"/>). Set by a
    /// SABM(E) the figure answered with UA: one that took the link from Disconnected to Connected,
    /// one that crossed our own dial in AwaitingConnection or AwaitingV22Connection, or one that
    /// reset a connected link. Cleared by any I or S frame from the peer, and by leaving the
    /// connecting and connected states. This end re-establishing the link itself (a DL-CONNECT
    /// request on a link the peer's call had just brought up, packet-net/packet.net#862) does not
    /// clear it: that puts this end at zero too, so the peer's retry is still safe to answer, and
    /// the figure's reset on it would discard what this end queued on the new link with nothing
    /// said to its owner (seen on a simulated AFSK channel).
    /// </summary>
    private void NotePeerCall(Ax25Event evt, string stateBefore)
    {
        if (!Context.Quirks.Ax25Spec50RepeatedConnectSabmReacknowledged
            || CurrentState is not ("AwaitingConnection" or "AwaitingV22Connection" or "Connected" or "TimerRecovery"))
        {
            peerCallAnswered = false;
            return;
        }

        var answered = (evt, CurrentState) switch
        {
            (SabmReceived, "Connected" or "TimerRecovery" or "AwaitingConnection") => true,
            (SabmeReceived, "Connected" or "TimerRecovery" or "AwaitingV22Connection") => true,
            _ => false,
        };

        if (answered)
        {
            // Only when the answer left the link at zero: figc4.5's V(s) = V(a) arms
            // (t13 / t14 _yes) keep the sequence variables, and re-acknowledging a retry from
            // there would leave this end's V(r) ahead of a peer at zero.
            peerCallAnswered = Context.VS == 0 && Context.VA == 0 && Context.VR == 0;
        }
        else if (evt is IFrameReceived or RrReceived or RnrReceived or RejReceived or SrejReceived or IOrSCommandReceived)
        {
            peerCallAnswered = false;
        }
    }

    /// <summary>
    /// Raise <see cref="DataLinkResetIndication"/> when the transition that has just committed
    /// threw frames of ours away: queued I frames the discard verbs cleared, or the send window
    /// (sent, unacknowledged) that a reset's V(s) := V(a) := 0 abandoned. Counted here, after the
    /// arm, because the figures raise their DL-ERROR / DL-CONNECT indications at different points
    /// of the arm relative to the discard, and never with a count (packet-net/packet.net#885).
    /// </summary>
    private void NoteReset(TransitionSpec match, string stateBefore, int vsBefore, int vaBefore)
    {
        int queuedDiscarded = (dispatcher as ActionDispatcher)?.TakeDiscardedCount() ?? 0;
        int inFlight = (vsBefore - vaBefore + Context.Modulus) % Context.Modulus;
        bool leavingToEstablish = stateBefore is "Connected" or "TimerRecovery"
            && CurrentState is "AwaitingConnection" or "AwaitingV22Connection";
        int windowLost = 0;
        if (leavingToEstablish)
        {
            // This end re-establishing (Establish Data Link out of Connected or Timer Recovery,
            // on an unexpected UA, an FRMR, an N(R) error, a frame error or a DL-CONNECT
            // request): the send window is abandoned now, whatever the peer answers, so it is
            // counted now and named after this arm, not after the UA that later zeroes V(s).
            windowLost = inFlight;
        }
        else if (vsBefore != vaBefore && Context.VS == 0 && Context.VA == 0
            && stateBefore is "Connected" or "TimerRecovery"
            && CurrentTrigger is SabmReceived or SabmeReceived)
        {
            // Zeroed in place by the peer's SABM(E) on the up link (figc4.4 t14 / t15, figc4.5
            // t13 / t14). Only on that trigger: an ordinary acknowledgement at the sequence
            // wrap also leaves V(s) = V(a) = 0, and loses nothing.
            windowLost = inFlight;
        }

        // Only where the link carries on: a reset, or this end re-establishing. The arms that
        // end the link (a DL-DISCONNECT request, a DISC or DM received, the N2 give-up) discard
        // the queue too, but they are disconnects, and they say so themselves.
        if ((queuedDiscarded > 0 || windowLost > 0)
            && CurrentState is "Connected" or "TimerRecovery" or "AwaitingConnection" or "AwaitingV22Connection")
        {
            RaiseDataLinkSignal(new DataLinkResetIndication(queuedDiscarded, windowLost, match.Id));
        }
    }

    // The events the classifier and the listener make from a frame the peer sent, as opposed to
    // upper-layer primitives, timers and the session's own internal events.
    private static bool IsFrameFromPeer(Ax25Event evt) => evt is IFrameReceived or RrReceived or RnrReceived
        or RejReceived or SrejReceived or UiReceived or SabmReceived or SabmeReceived or DiscReceived
        or UaReceived or DmReceived or FrmrReceived or XidReceived or TestReceived or IOrSCommandReceived
        or AllOtherCommands or AllOtherPrimitivesFromLowerLayer or ControlFieldError
        or InfoNotPermittedInFrame or UOrSFrameLengthError;

    /// <summary>
    /// figc4.6 DM-no-degrade gap (<see cref="Ax25SessionQuirks.Ax25Spec48DmRejectionDegradesToV20"/>):
    /// when a <c>DM received</c> fires in <c>AwaitingV22Connection</c> and the quirk is on,
    /// substitute the matched DM transition (either F-branch - the F=1
    /// <c>t11_dm_received_yes</c> teardown <i>or</i> the F=0 <c>t11_dm_received_no</c>
    /// passive drop) for figc4.6's <c>FRMR received</c> transition, so a DM degrades the
    /// link to v2.0 and actively re-establishes via SABM - exactly as the FRMR fallback
    /// (<see cref="Ax25SessionQuirks.Ax25Spec45FrmrFallbackReestablishesV20"/>) does for a
    /// peer that signals "no v2.2" with an FRMR instead of a DM. The companion
    /// <see cref="ApplyPreExecutionQuirks"/> step forces
    /// <see cref="Ax25SessionContext.IsExtended"/> = <c>false</c> before the actions run,
    /// so <c>Establish_Data_Link</c> (figc4.7, branches on <c>mod_128</c>) emits a SABM.
    /// </summary>
    /// <remarks>
    /// Scope is deliberately tight: only a <c>DMReceived</c> trigger, only from
    /// <c>AwaitingV22Connection</c>, only while the link is still extended. A DM received
    /// in <c>AwaitingConnection</c> (in response to a later SABM) stays a genuine v2.0
    /// refusal → <c>Disconnected</c> (figc4.2 t03), untouched. If the FRMR transition is
    /// somehow absent from the state table the original DM match is returned unchanged
    /// (defensive - every figc4.6 table carries t14_frmr_received). See
    /// <see cref="Ax25SessionQuirks.Ax25Spec48DmRejectionDegradesToV20"/> for the full
    /// rationale, the wire evidence, and the direwolf cross-reference.
    /// </remarks>
    private TransitionSpec ResolveDmDegradeMatch(TransitionSpec match, IReadOnlyList<TransitionSpec> stateTransitions)
    {
        if (!Context.Quirks.Ax25Spec48DmRejectionDegradesToV20
            || !Context.IsExtended
            || match.On != SdlEvent.DMReceived
            || !string.Equals(match.From, "AwaitingV22Connection", StringComparison.Ordinal))
        {
            return match;
        }

        foreach (var t in stateTransitions)
        {
            if (t.On == SdlEvent.FRMRReceived)
            {
                return t;
            }
        }

        return match;   // defensive: figc4.6 always carries t14_frmr_received
    }

    /// <summary>
    /// Compute the state a just-committed transition advances to - normally
    /// <see cref="TransitionSpec.Next"/>, but with the figc4.2 connect-routing
    /// defect corrected when the relevant quirk is on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// figc4.2 routes the <c>Disconnected</c> <c>DL-CONNECT request</c>
    /// (<c>t03_dl_connect_request</c>) unconditionally to <c>AwaitingConnection</c>,
    /// with no version branch - so a v2.2-preferred connect (which the figc4.7
    /// <c>Establish_Data_Link</c> subroutine correctly sends as a <i>SABME</i>,
    /// branching on <c>mod_128</c>) ends up parked in the mod-8 establishment state.
    /// That state's T1 retry resends a hardcoded SABM (downgrading the link) and it
    /// has no FRMR handler (so the §975 v2.0 fallback can't fire). When
    /// <see cref="Ax25SessionQuirks.Ax25Spec44Mod128ConnectRoutesToV22"/> is on
    /// (default) and the link is extended at dispatch time, the target is rewritten
    /// to <c>AwaitingV22Connection</c> (figc4.6), which resends SABME on retry and
    /// handles the FRMR/DM fallbacks. See <see cref="Ax25SessionQuirks"/> for the
    /// full rationale, the graphml citation, and the direwolf cross-reference.
    /// </para>
    /// <para>
    /// Scope is deliberately tight: only the exact <c>Disconnected</c> DL-CONNECT
    /// transition (matched on <c>From</c> + <c>On</c> + <c>Next</c>, so it survives a
    /// transition-id renumber), only when <see cref="Ax25SessionContext.IsExtended"/>.
    /// Every other transition is returned unchanged - a mod-8 connect (not extended)
    /// keeps figc4.2's <c>AwaitingConnection</c> target, and the figc4.6 FRMR fallback
    /// (<c>t14</c>) which forces version 2.0 - clearing <c>IsExtended</c> - and routes
    /// to <c>AwaitingConnection</c> is untouched, so the redirect is self-consistent
    /// with the fallback (a later connect from that mod-8 state stays mod-8).
    /// </para>
    /// </remarks>
    private string ResolveNextState(TransitionSpec match)
    {
        if (Context.Quirks.Ax25Spec44Mod128ConnectRoutesToV22
            && Context.IsExtended
            && string.Equals(match.From, "Disconnected", StringComparison.Ordinal)
            && match.On == SdlEvent.DLCONNECTRequest
            && string.Equals(match.Next, "AwaitingConnection", StringComparison.Ordinal))
        {
            return "AwaitingV22Connection";
        }

        // ax25spec#127: the management data link's TM201 retry (retransmit the XID command)
        // is drawn going to Ready; it stays in Negotiating. Matched on the arm's content,
        // not its id.
        if (Context.Quirks.Ax25Spec127MdlRetryStaysNegotiating
            && string.Equals(match.From, "Negotiating", StringComparison.Ordinal)
            && match.On == SdlEvent.TM201Expiry
            && string.Equals(match.Next, "Ready", StringComparison.Ordinal)
            && match.Actions.Any(a => a.Verb == Ax25ActionVerb.RetransmitXIDCommand))
        {
            return "Negotiating";
        }

        // ax25spec#132: Ready's XID Command arms answer a command received while negotiating,
        // and the negotiation carries on.
        if (Context.Quirks.Ax25Spec132MdlAnswersXidCommandWhileNegotiating
            && string.Equals(CurrentState, "Negotiating", StringComparison.Ordinal)
            && string.Equals(match.From, "Ready", StringComparison.Ordinal)
            && match.On == SdlEvent.XIDCommandReceived)
        {
            return "Negotiating";
        }

        return match.Next;
    }

    /// <summary>
    /// Apply quirks that must take effect <em>before</em> a transition's actions
    /// run. Currently just the figc4.6 t14 FRMR-fallback ordering fix
    /// (<see cref="Ax25SessionQuirks.Ax25Spec45FrmrFallbackReestablishesV20"/>).
    /// </summary>
    /// <remarks>
    /// figc4.6's <c>FRMR received</c> handler (t14) draws <c>Establish Data Link</c>
    /// <em>before</em> <c>Set Version 2.0</c>. <c>Establish_Data_Link</c> (figc4.7)
    /// branches on <c>mod_128</c>, so while the link is still extended the §975 v2.0
    /// fallback re-establishes with a <i>SABME</i> - the opposite of what a FRMR
    /// (which only a pre-v2.2 peer sends) calls for. Forcing version 2.0
    /// (<c>IsExtended=false</c>) up front - before the actions - makes
    /// <c>Establish_Data_Link</c> emit a <i>SABM</i>; the figure's later
    /// <c>Set Version 2.0</c> action then re-applies it as a no-op. This mirrors
    /// direwolf's FRMR handler, which calls <c>set_version_2_0</c> before
    /// <c>establish_data_link</c> ("Erratum: Need to force v2.0. This is not in flow
    /// chart."). Scoped to the <c>AwaitingV22Connection</c> <c>FRMR_received</c>
    /// transition; inert otherwise.
    /// </remarks>
    private void ApplyPreExecutionQuirks(TransitionSpec match)
    {
        // ax25spec#128: both FRMR arms of the management data link (figure C5.2) leave
        // Negotiating with TM201 still running. Stop it first.
        if (Context.Quirks.Ax25Spec128MdlFrmrStopsTm201
            && string.Equals(match.From, "Negotiating", StringComparison.Ordinal)
            && match.On == SdlEvent.FRMRResponseReceived)
        {
            scheduler.Cancel(Ax25TimerNames.TM201);
        }

        if (Context.Quirks.Ax25Spec45FrmrFallbackReestablishesV20
            && Context.IsExtended
            && string.Equals(match.From, "AwaitingV22Connection", StringComparison.Ordinal)
            && match.On == SdlEvent.FRMRReceived)
        {
            ForceVersion20();
        }

        // figc4.6 DM-no-degrade gap (Ax25Spec48DmRejectionDegradesToV20): a DM in
        // AwaitingV22Connection has had its match substituted for t14_frmr_received
        // (ResolveDmDegradeMatch), so match.On is now FRMRReceived and the Spec45
        // branch above already forces v2.0 when Spec45 is on. Key this companion
        // force on the actual DM trigger so Spec48 stays self-contained even if
        // Spec45 is off - without it, Establish_Data_Link would re-send a SABME
        // (still extended) and the degrade would loop against the non-v2.2 peer.
        if (Context.Quirks.Ax25Spec48DmRejectionDegradesToV20
            && Context.IsExtended
            && CurrentTrigger is DmReceived
            && string.Equals(match.From, "AwaitingV22Connection", StringComparison.Ordinal))
        {
            ForceVersion20();
        }
    }

    /// <summary>
    /// Drop this link to v2.0 ahead of the transition that will re-establish it: modulo 8,
    /// and implicit reject with it.
    /// </summary>
    /// <remarks>
    /// The reject scheme travels with the version (§6.3.2 ¶1426; figc4.7's
    /// <c>Set_Version_2_0</c> / <c>Set_Version_2_2</c> bodies each select one), and a v2.2
    /// dial selects selective reject so the XID that follows the SABME offers it. A peer
    /// that answers FRMR or DM never negotiates anything, so the selection has to come off
    /// with the modulus: a v2.0 link nobody agreed SREJ on must not be left answering gaps
    /// with SREJ. Both quirks force the version here, before the transition runs, so the
    /// <c>Set Version 2.0</c> action inside it sees a link that is already v2.0 and its own
    /// downgrade handling is a no-op (packet-net/packet.net#817).
    /// </remarks>
    private void ForceVersion20()
    {
        Context.IsExtended = false;
        Context.SrejEnabled = false;
        Context.ImplicitReject = true;
    }

    // Loop expansion (SDL loop_while, Packet.Ax25.Sdl 0.7.0+) lives in
    // SdlLoopExecutor, shared with the subroutine path so Invoke_Retransmission
    // - itself a subroutine - iterates identically.

    /// <summary>
    /// After every event dispatch, if <see cref="Ax25SessionContext.IFrameQueue"/>
    /// has entries and conditions allow transmission (peer not busy, V(s)
    /// within window k beyond V(a)), pop entries one at a time and
    /// synthesise <see cref="IFramePopsOffQueue"/> events. Stops when the
    /// queue empties, the peer goes busy, the send window fills, or the
    /// session leaves a state that handles the synthetic event (e.g. moves
    /// to Disconnected).
    /// </summary>
    /// <remarks>
    /// This is the I-frame session-loop machinery the SDL figures rely on.
    /// figc4.4 t18 enqueues data via <c>push_on_I_frame_queue</c>; t19/t20
    /// handle the synthetic pop event by emitting the I-frame on the wire.
    /// Without this drain, t19/t20 would never fire and DL_DATA_request
    /// would silently sit on the queue.
    /// </remarks>
    private void DrainIFrameQueue()
    {
        while (Context.IFrameQueue.Count > 0 && CanTransmitIFrame())
        {
            var entry = Context.IFrameQueue.Dequeue();
            DispatchEvent(new IFramePopsOffQueue(entry.Data, entry.Pid));
        }
    }

    /// <summary>
    /// True if the link conditions allow an I-frame to be sent right now -
    /// the link is in an information-transfer state, the peer isn't busy, and the
    /// send window isn't full. Mirrors the figc4.4 t19/t20 guards
    /// (<c>peer_receiver_busy=No</c> + <c>V_s_eq_V_a_plus_k=No</c>).
    /// </summary>
    /// <remarks>
    /// I-frames are only transmitted from <c>Connected</c> (figc4.4) and
    /// <c>TimerRecovery</c> (figc4.5). In the establishment / release / disconnected
    /// states, data handed down (DL-DATA-request) is *buffered* on the I-frame queue
    /// and not sent until the link comes up - figc4.3's AwaitingConnection
    /// <c>DL_DATA_request</c> / <c>I_frame_pops_off_queue</c> both just "Push Frame
    /// on Queue". Without this state gate the drain would pop the just-queued frame
    /// in AwaitingConnection, routing <c>I_frame_pops_off_queue</c> into a push verb
    /// that has no DL-DATA trigger to read (it threw), and a faithful re-queue would
    /// instead spin the drain. The buffered frames flush automatically: the
    /// post-dispatch drain runs again after the UA_received transition advances the
    /// state to Connected.
    /// </remarks>
    private bool CanTransmitIFrame()
    {
        if (CurrentState is not ("Connected" or "TimerRecovery"))
        {
            return false;
        }

        if (Context.PeerReceiverBusy)
        {
            return false;
        }

        int outstanding = (Context.VS - Context.VA + Context.Modulus) % Context.Modulus;
        return outstanding < Context.EffectiveWindow;
    }

    /// <summary>
    /// Map a runtime <see cref="Ax25Event"/> (the in-memory event record the
    /// orchestrator dispatches, carrying any attached frame/payload) to the
    /// typed <see cref="SdlEvent"/> the codegen-emitted
    /// <see cref="TransitionSpec.On"/> carries. The mapping is on the event's
    /// CLR type - exhaustive over the runtime event vocabulary, no string
    /// comparison or name normalisation - so dispatch is a pure enum compare.
    /// </summary>
    private static SdlEvent ToSdlEvent(Ax25Event evt)
        => SdlEventByType.TryGetValue(evt.GetType(), out var on)
            ? on
            : throw new InvalidOperationException(
                $"no SDL-event mapping for runtime event '{evt.GetType().Name}' ('{evt.Name}') - " +
                "add it to Ax25Session.SdlEventByType.");

    /// <summary>
    /// The runtime event type to the typed <see cref="SdlEvent"/> a table arm's <c>On</c> carries.
    /// Read by the table-surface test, which names every event the run tables use that has no
    /// runtime event.
    /// </summary>
    internal static IReadOnlyDictionary<Type, SdlEvent> SdlEventByType { get; } = new Dictionary<Type, SdlEvent>
    {
        [typeof(DlConnectRequest)] = SdlEvent.DLCONNECTRequest,
        [typeof(DlDisconnectRequest)] = SdlEvent.DLDISCONNECTRequest,
        [typeof(DlDataRequest)] = SdlEvent.DLDATARequest,
        [typeof(DlUnitDataRequest)] = SdlEvent.DLUNITDATARequest,
        [typeof(DlFlowOffRequest)] = SdlEvent.DLFLOWOFFRequest,
        [typeof(DlFlowOnRequest)] = SdlEvent.DLFLOWONRequest,
        [typeof(MdlNegotiateRequest)] = SdlEvent.MDLNEGOTIATERequest,
        [typeof(MdlNegotiateConfirm)] = SdlEvent.MDLNEGOTIATEConfirm,
        [typeof(MdlErrorIndicate)] = SdlEvent.MDLERRORIndicate,
        [typeof(IFrameReceived)] = SdlEvent.IReceived,
        [typeof(RrReceived)] = SdlEvent.RRReceived,
        [typeof(RnrReceived)] = SdlEvent.RNRReceived,
        [typeof(RejReceived)] = SdlEvent.REJReceived,
        [typeof(SrejReceived)] = SdlEvent.SREJReceived,
        [typeof(UiReceived)] = SdlEvent.UIReceived,
        [typeof(SabmReceived)] = SdlEvent.SABMReceived,
        [typeof(SabmeReceived)] = SdlEvent.SABMEReceived,
        [typeof(DiscReceived)] = SdlEvent.DISCReceived,
        [typeof(UaReceived)] = SdlEvent.UAReceived,
        [typeof(DmReceived)] = SdlEvent.DMReceived,
        [typeof(FrmrReceived)] = SdlEvent.FRMRReceived,
        [typeof(FrmrResponseReceived)] = SdlEvent.FRMRResponseReceived,
        [typeof(XidReceived)] = SdlEvent.XIDReceived,
        [typeof(XidResponseReceived)] = SdlEvent.XIDResponseReceived,
        [typeof(XidCommandReceived)] = SdlEvent.XIDCommandReceived,
        [typeof(TestReceived)] = SdlEvent.TESTReceived,
        [typeof(IOrSCommandReceived)] = SdlEvent.IOrSCommandReceived,
        [typeof(IFramePopsOffQueue)] = SdlEvent.IFramePopsOffQueue,
        [typeof(AllOtherCommands)] = SdlEvent.AllOtherCommands,
        [typeof(AllOtherPrimitivesFromLowerLayer)] = SdlEvent.AllOtherPrimitivesFromLowerLayer,
        [typeof(AllOtherPrimitivesFromUpperLayer)] = SdlEvent.AllOtherPrimitivesFromUpperLayer,
        [typeof(ControlFieldError)] = SdlEvent.ControlFieldError,
        [typeof(InfoNotPermittedInFrame)] = SdlEvent.InfoNotPermittedInFrame,
        [typeof(UOrSFrameLengthError)] = SdlEvent.UOrSFrameLengthError,
        [typeof(LmSeizeConfirm)] = SdlEvent.LMSEIZEConfirm,
        [typeof(Tm201Expiry)] = SdlEvent.TM201Expiry,
        [typeof(T1Expiry)] = SdlEvent.T1Expiry,
        [typeof(T2Expiry)] = SdlEvent.T2Expiry,
        [typeof(T3Expiry)] = SdlEvent.T3Expiry,
    };
}
