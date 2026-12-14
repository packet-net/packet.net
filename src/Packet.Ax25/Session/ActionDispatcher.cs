using Packet.Ax25.Sdl;
using Packet.Core;

namespace Packet.Ax25.Session;

/// <summary>
/// Consumes the action chain attached to an SDL transition. Implementations
/// decide how (or whether) to enforce action handlers - production uses
/// <see cref="ActionDispatcher"/>, tests can substitute a recording stub.
/// </summary>
public interface IActionDispatcher
{
    /// <summary>
    /// Execute the supplied <paramref name="actions"/> in order against the
    /// supplied transition context. Every verb may read or mutate fields on
    /// <see cref="TransitionContext.Session"/>, arm / cancel timers on
    /// <see cref="TransitionContext.Scheduler"/>, read fields on
    /// <see cref="TransitionContext.IncomingFrame"/>, or accumulate fields
    /// onto <see cref="TransitionContext.Pending"/> for the next outgoing
    /// frame in the chain.
    /// </summary>
    void Execute(IEnumerable<ActionStep> actions, TransitionContext tx);
}

/// <summary>
/// Executes the action strings recorded in an SDL transition's
/// <c>actions:</c> list. Each verb maps to one method on the dispatcher,
/// which either mutates the <see cref="Ax25SessionContext"/>, arms /
/// cancels a timer via the <see cref="ITimerScheduler"/>, reads fields
/// from the triggering frame, or signals an outgoing supervisory frame
/// via the configured sink callback.
/// </summary>
/// <remarks>
/// <para>
/// The action vocabulary is bounded by the SDL transcriptions we've
/// produced. New verbs land here as new pages are transcribed - one
/// <c>case</c> arm per verb. Unknown actions throw, which keeps
/// transcription typos from being silent.
/// </para>
/// <para>
/// Timer durations default to T1=3000ms, T2=1500ms and T3=300000ms (see
/// the <c>Default*</c> members for where each figure comes from). The
/// actual values are negotiated via XID and should be updated on the
/// dispatcher when negotiation completes - for now we expose them as
/// <c>init</c>-only properties.
/// </para>
/// </remarks>
public sealed class ActionDispatcher : IActionDispatcher
{
    private readonly Action<string> onTimerExpiry;
    private readonly Action<SupervisoryFrameSpec> sendSFrame;
    private readonly Action<UFrameSpec> sendUFrame;
    private readonly Action<UiFrameSpec> sendUiFrame;
    private readonly Action<IFrameSpec> sendIFrame;
    private readonly Action<DataLinkSignal> sendUpward;
    private readonly Action<LinkMultiplexerSignal> sendLinkMux;
    private readonly Action<InternalSignal> sendInternal;
    private readonly Action<MdlSignal> sendMdl;
    private readonly Action<TransitionContext> sendXidCommand;
    private readonly Action<TransitionContext> retransmitXidCommand;
    private readonly Action<XidParameter, TransitionContext> respondToNegotiation;
    private readonly Action<TransitionContext> sendXidResponse;
    private readonly Action<XidParameter> initiateNegotiation;
    private readonly Action<XidParameter, TransitionContext> completeNegotiation;
    private readonly Action<Ax25SessionContext> setSegmentorOff;
    private readonly Action<Ax25SessionContext> setVersion20Defaults;
    private readonly Action<Ax25SessionContext> setVersion20;
    private readonly ISubroutineRegistry subroutines;

    /// <summary>
    /// The subroutine registry this dispatcher consults when a
    /// <c>kind: subroutine</c> action fires. Exposed so callers (e.g.
    /// <see cref="Ax25Session"/>) can wire a <see cref="DefaultSubroutineRegistry"/>
    /// with the guard evaluator it needs to walk
    /// <see cref="SubroutineSpec"/> paths.
    /// </summary>
    public ISubroutineRegistry Subroutines => subroutines;

    /// <summary>Spec-default response-delay timer (T2) - the fallback for <see cref="T2Duration"/>.</summary>
    public static readonly TimeSpan DefaultT2 = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Default inactive-link timer (T3) - the fallback for <see cref="T3Duration"/>.
    /// The spec gives no figure: §6.7.1.3 says T3 is "locally defined", "should be
    /// greater than T1" and "may be very large on channels of high integrity".
    /// 300 s matches LinBPQ's T3=300 default and the Linux kernel AX.25 default.
    /// The earlier 30 s put an RR poll pair on air every 30 s per idle link, seen
    /// on a live QPSK3600 link to GB7RDG on 2026-09-07, which is too chatty for a
    /// shared channel.
    /// </summary>
    public static readonly TimeSpan DefaultT3 = TimeSpan.FromMilliseconds(300000);

    /// <summary>Spec-default SRT initial default - the fallback for <see cref="InitialSrt"/> (§6.7.1.2 ⇒ T1V 6000 ms).</summary>
    public static readonly TimeSpan DefaultInitialSrt = TimeSpan.FromMilliseconds(3000);

    /// <summary>Spec-default N2 (retry count) - the fallback for <see cref="InitialN2"/> (§6.7.1.3 ⇒ 10).</summary>
    public const int DefaultInitialN2 = 10;

    /// <summary>
    /// Spec-default acknowledgement-timer T2 written by the <c>T2 := 3000</c>
    /// establishment verb - the fallback for <see cref="InitialT2"/> (§6.7.1.1
    /// ⇒ 3000 ms). Distinct from <see cref="DefaultT2"/> (1500 ms), which is the
    /// dispatcher's <see cref="T2Duration"/> fallback for arming a T2 timer; the
    /// figure's <c>Set_Version</c> establishment constant is 3000 ms.
    /// </summary>
    public static readonly TimeSpan DefaultInitialT2 = TimeSpan.FromMilliseconds(3000);

    /// <summary>Spec-default mod-8 send-window k written by the <c>k := 8</c> establishment verb - the fallback for <see cref="InitialK"/> (§6.7.1.4 ⇒ 8).</summary>
    public const int DefaultInitialK = 8;

    /// <summary>Default acknowledgement timer (T1).</summary>
    public TimeSpan T1Duration { get; init; } = TimeSpan.FromMilliseconds(3000);

    /// <summary>Default response-delay timer (T2).</summary>
    public TimeSpan T2Duration { get; init; } = DefaultT2;

    // I frames the discard verbs threw away since the session last asked: the figures' Discard I
    // Frame Queue / Discard I Queue Entries (also inside Clear Exception Conditions and Establish
    // Data Link). The session reads it after a transition commits to raise
    // DataLinkResetIndication (packet-net/packet.net#885).
    private int discardedSinceTaken;

    /// <summary>The number of queued I frames discarded since the last call, and reset it.</summary>
    public int TakeDiscardedCount()
    {
        int n = discardedSinceTaken;
        discardedSinceTaken = 0;
        return n;
    }

    private void DiscardQueue(Ax25SessionContext ctx)
    {
        discardedSinceTaken += ctx.IFrameQueue.Count;
        ctx.IFrameQueue.Clear();
    }

    /// <summary>Default inactive-link timer (T3).</summary>
    public TimeSpan T3Duration { get; init; } = DefaultT3;

    /// <summary>
    /// The "Initial Default" smoothed-round-trip-time written by the
    /// <c>SRT := Initial Default</c> verb (figc4.1/figc4.2 link-establishment
    /// paths) and, transitively, the initial T1V (<c>T1V := 2 * SRT</c>).
    /// Defaults to the AX.25 v2.2 §6.7.1.2 value (3000 ms ⇒ T1V 6000 ms).
    /// </summary>
    /// <remarks>
    /// §6.7.1.2 names this the SRT <em>initial default</em> - an implementation /
    /// configuration parameter, not a wire constant. Exposing it lets a node seed
    /// a longer (or shorter) acknowledgement-timer baseline per port without
    /// touching the figure: the establishment transition still runs
    /// <c>SRT := Initial Default; T1V := 2 * SRT</c> verbatim, it just starts from
    /// the configured baseline. The previous hard-coded 3000 ms silently
    /// overwrote any <see cref="Ax25SessionContext.T1V"/> seeded on an accepted
    /// session (packet-net/packet.net#292), so a port's configured <c>t1Ms</c> never
    /// reached the session's T1 timer.
    /// </remarks>
    public TimeSpan InitialSrt { get; init; } = DefaultInitialSrt;

    /// <summary>
    /// The retry count written by the <c>N2 := 10</c> verb on the figc4.1/figc4.2
    /// link-establishment paths. Defaults to the AX.25 v2.2 §6.7.1.3 value (10).
    /// </summary>
    /// <remarks>
    /// §6.7.1.3 names N2 a "retry count" implementation/configuration parameter,
    /// not a wire constant - the figure's <c>N2 := 10</c> just seeds the default.
    /// Exposing it lets a node configure a per-port retry count that survives the
    /// establishment handshake: the previous hard-coded 10 silently overwrote any
    /// <see cref="Ax25SessionContext.N2"/> seeded on the session (the same defect
    /// class as the SRT/T1V clobber in packet-net/packet.net#292), so a port's
    /// configured <c>n2</c> never took effect and, transitively, the listener's
    /// <c>(N2+1)·T1V</c> connect backstop was always the 66 s spec maximum.
    /// </remarks>
    public int InitialN2 { get; init; } = DefaultInitialN2;

    /// <summary>
    /// The acknowledgement-timer T2 written by the <c>T2 := 3000</c> verb inside
    /// figc4.7's <c>Set_Version_2_0</c> / <c>Set_Version_2_2</c> link-parameter
    /// bodies. Defaults to the AX.25 v2.2 §6.7.1.1 value (3000 ms).
    /// </summary>
    /// <remarks>
    /// §6.7.1.1 names T2 a configurable timer, not a wire constant - the figure's
    /// <c>T2 := 3000</c> just seeds the default. The hard-coded 3000 ms previously
    /// written by this verb would silently overwrite any
    /// <see cref="Ax25SessionContext.T2"/> seeded on the session - the same defect
    /// class as the SRT/T1V clobber (packet-net/packet.net#292) and the N2 clobber
    /// (#300). Today the data-link establishment path does not invoke
    /// <c>Set_Version</c> as a subroutine (so the verb is inert on connect, and a
    /// configured T2 already survives), but threading the configured value through
    /// here keeps the verb consistent with <see cref="InitialSrt"/> /
    /// <see cref="InitialN2"/> and forecloses a re-introduced clobber if an upstream
    /// <c>Packet.Ax25.Sdl</c> revision puts <c>Set_Version</c> back on the
    /// establishment path. (No T2 timer is armed from this in the current figures -
    /// the delayed-ack flush is LM-SEIZE-driven - but the value is the per-session
    /// T2 the day a real T2 timer lands.)
    /// </remarks>
    public TimeSpan InitialT2 { get; init; } = DefaultInitialT2;

    /// <summary>
    /// The mod-8 send-window size k written by the <c>k := 8</c> verb inside
    /// figc4.7's <c>Set_Version_2_0</c> link-parameter body. Defaults to the
    /// AX.25 v2.2 §6.7.1.4 mod-8 value (8).
    /// </summary>
    /// <remarks>
    /// §6.7.1.4 names k a configurable window, not a wire constant - the figure's
    /// <c>k := 8</c> just seeds the mod-8 default. The hard-coded 8 previously
    /// written by this verb would silently overwrite any
    /// <see cref="Ax25SessionContext.K"/> seeded on the session - the same defect
    /// class as #292 / #300. Today the data-link establishment path does not invoke
    /// <c>Set_Version</c> as a subroutine (so the verb is inert on connect, and a
    /// configured k already survives), but threading the configured value through
    /// here keeps the verb consistent with <see cref="InitialN2"/> and forecloses a
    /// re-introduced clobber if an upstream <c>Packet.Ax25.Sdl</c> revision puts
    /// <c>Set_Version</c> back on the establishment path. This is the <em>mod-8</em>
    /// window only - the mod-128 <c>k := 32</c> verb stays the spec mod-128 default
    /// (32), which is then legitimately narrowed by XID negotiation, so it is
    /// intentionally <b>not</b> seeded here.
    /// </remarks>
    public int InitialK { get; init; } = DefaultInitialK;

    /// <summary>
    /// Management retry timer (TM201) duration - armed by the MDL machine's
    /// <c>Start TM201</c> verb on each XID-command send (figc5.1/figc5.2,
    /// §C5.3). The §C5.3 prose does not give a numeric default for TM201; it is
    /// the management analogue of the data-link T1, so we default it to the same
    /// 3000 ms as T1. The MDL driver overrides it from the negotiated/forced T1V.
    /// </summary>
    public TimeSpan Tm201Duration { get; init; } = TimeSpan.FromMilliseconds(3000);

    /// <summary>
    /// Construct a dispatcher.
    /// </summary>
    /// <param name="onTimerExpiry">
    /// Called with the timer name ("T1" / "T2" / "T3") when a started
    /// timer expires. The session uses this to translate the expiry into
    /// an <see cref="Ax25Event"/> (e.g., <see cref="T1Expiry"/>) and feed
    /// it back into the dispatcher loop.
    /// </param>
    /// <param name="sendSFrame">
    /// Called when an action requests transmission of a supervisory
    /// frame (RR / RNR / REJ / SREJ). The session translates the spec
    /// into an <see cref="Ax25Frame"/> and ships it on the wire.
    /// </param>
    /// <param name="sendUFrame">
    /// Called when an action requests transmission of an unnumbered
    /// frame (SABM, SABME, DISC, UA, DM, FRMR, XID, TEST). The session
    /// translates the spec into an <see cref="Ax25Frame"/> and ships it.
    /// Defaults to a no-op sink when omitted so the dispatcher can run
    /// in test harnesses that don't care about U-frame emission.
    /// </param>
    /// <param name="sendUiFrame">
    /// Called when an action requests transmission of a UI frame
    /// (typically <c>UI_command</c> triggered by a
    /// <see cref="DlUnitDataRequest"/>). The session translates the
    /// spec into an <see cref="Ax25Frame"/> and ships it. Defaults to a
    /// no-op sink.
    /// </param>
    /// <param name="sendUpward">
    /// Called when an action raises a signal to Layer 3 - the five DL
    /// primitives (<c>DL_CONNECT_indication</c>, <c>DL_CONNECT_confirm</c>,
    /// <c>DL_DISCONNECT_indication</c>, <c>DL_DISCONNECT_confirm</c>,
    /// <c>DL_DATA_indication</c>) and the error-indication letter
    /// variants (<c>DL_ERROR_indication_*</c>). Defaults to a no-op sink.
    /// </param>
    /// <param name="sendLinkMux">
    /// Called when an action raises a signal to the link multiplexer
    /// (<c>LM_SEIZE_request</c>, <c>LM_RELEASE_request</c>,
    /// <c>LM_DATA_request</c>). Defaults to a no-op sink.
    /// </param>
    /// <param name="sendInternal">
    /// Called when an action raises an internal signal - to the
    /// management data-link (<c>MDL_NEGOTIATE_request</c>) or the
    /// internal I-frame queue (<c>push_*</c> verbs). Defaults to a
    /// no-op sink.
    /// </param>
    /// <param name="sendIFrame">
    /// Called when an action requests transmission of an information
    /// (I) frame. Triggered by the <c>I_command</c> verb after the
    /// session pops a payload off <see cref="Ax25SessionContext.IFrameQueue"/>
    /// and posts a synthetic <see cref="IFramePopsOffQueue"/> event.
    /// Defaults to a no-op sink.
    /// </param>
    /// <param name="subroutines">
    /// Registry for SDL subroutine action chains
    /// (<c>Establish_Data_Link</c>, <c>UI_Check</c>,
    /// <c>Select_T1_Value</c>, …). Defaults to a fresh
    /// <see cref="DefaultSubroutineRegistry"/> with no-op stubs for
    /// every known subroutine - sufficient for testing transition flow
    /// without figc4.7's real bodies wired.
    /// </param>
    /// <param name="sendMdl">
    /// Called when the MDL machine raises a signal to Layer 3 -
    /// <c>MDL-NEGOTIATE Confirm</c> / <c>MDL-ERROR Indicate (B/C/D)</c>
    /// (figc5.x, §C5.3). Defaults to a no-op sink; only the MDL driver wires it.
    /// </param>
    /// <param name="sendXidCommand">
    /// Called when the MDL <c>XID_command</c> verb fires - builds and sends the
    /// XID command frame carrying our offered parameter set (§6.3.2). Defaults to
    /// a no-op; only the MDL driver wires it (the data-link machine never emits
    /// this verb).
    /// </param>
    /// <param name="respondToNegotiation">
    /// Called for each of the six <c>... Negotiation Response</c> boxes of the XID Command arm
    /// (figure C5.1): merge that one parameter of the received command into the link and add the
    /// agreed value to the response being built. Defaults to a no-op; only the MDL driver wires it.
    /// </param>
    /// <param name="sendXidResponse">
    /// Called when the <c>XID Response</c> verb fires: send the response built in this chain, F from
    /// the pending P/F bit. Defaults to a no-op; only the MDL driver wires it.
    /// </param>
    /// <param name="retransmitXidCommand">
    /// Called when the MDL <c>Retransmit XID command</c> verb fires: send the last command again.
    /// Defaults to a no-op; only the MDL driver wires it.
    /// </param>
    /// <param name="initiateNegotiation">
    /// Called for each of the six MDL <c>Initiate ... Negotiation</c> verbs: put that one parameter
    /// of our offer into the XID command being built (§6.3.2). Defaults to a no-op.
    /// </param>
    /// <param name="completeNegotiation">
    /// Called for each of the six MDL <c>Complete ... Negotiation</c> verbs: merge that one
    /// parameter (our offer against the peer's XID response, §6.3.2) into the link. Defaults to a
    /// no-op; the MDL driver supplies the merge via <see cref="XidNegotiator"/>.
    /// </param>
    /// <param name="setSegmentorOff">
    /// Called when the MDL <c>Set Segmentor Off</c> verb fires. Defaults to clearing
    /// <see cref="Ax25SessionContext.SegmenterReassemblerEnabled"/> on the dispatching context; the
    /// MDL driver points it at the real link context.
    /// </param>
    /// <param name="setVersion20Defaults">
    /// Called when the MDL <c>Set Version 2.0 Defaults</c> verb fires (§6.3.2 version 2.0 defaults).
    /// Defaults to <see cref="XidNegotiator.ApplyVersion20Defaults"/> on the dispatching context; the
    /// MDL driver points it at the real link context.
    /// </param>
    /// <param name="setVersion20">
    /// Called when the shared <c>set_version_2_0</c> verb fires. Defaults to the
    /// data-link figc4.6 semantics (clear <see cref="Ax25SessionContext.IsExtended"/>
    /// only - the data-link path runs its remaining v2.0 verbs separately). The
    /// MDL driver overrides it with the complete §1436 version-2.0 default set,
    /// since the figc5.2 FRMR path draws a single "Set Version 2.0" box.
    /// </param>
    public ActionDispatcher(
        Action<string> onTimerExpiry,
        Action<SupervisoryFrameSpec> sendSFrame,
        Action<UFrameSpec>? sendUFrame = null,
        Action<UiFrameSpec>? sendUiFrame = null,
        Action<DataLinkSignal>? sendUpward = null,
        Action<LinkMultiplexerSignal>? sendLinkMux = null,
        Action<InternalSignal>? sendInternal = null,
        Action<IFrameSpec>? sendIFrame = null,
        ISubroutineRegistry? subroutines = null,
        Action<MdlSignal>? sendMdl = null,
        Action<TransitionContext>? sendXidCommand = null,
        Action<TransitionContext>? retransmitXidCommand = null,
        Action<XidParameter>? initiateNegotiation = null,
        Action<XidParameter, TransitionContext>? completeNegotiation = null,
        Action<Ax25SessionContext>? setSegmentorOff = null,
        Action<Ax25SessionContext>? setVersion20Defaults = null,
        Action<Ax25SessionContext>? setVersion20 = null,
        Action<XidParameter, TransitionContext>? respondToNegotiation = null,
        Action<TransitionContext>? sendXidResponse = null)
    {
        this.onTimerExpiry = onTimerExpiry ?? throw new ArgumentNullException(nameof(onTimerExpiry));
        this.sendSFrame = sendSFrame ?? throw new ArgumentNullException(nameof(sendSFrame));
        this.sendUFrame = sendUFrame ?? (_ => { });
        this.sendUiFrame = sendUiFrame ?? (_ => { });
        this.sendUpward = sendUpward ?? (_ => { });
        this.sendLinkMux = sendLinkMux ?? (_ => { });
        this.sendInternal = sendInternal ?? (_ => { });
        this.sendIFrame = sendIFrame ?? (_ => { });
        this.subroutines = subroutines ?? new DefaultSubroutineRegistry();
        // MDL (figc5.x) hooks - no-op / minimal defaults so a data-link
        // dispatcher built without them is unaffected. The MDL driver
        // (Ax25ManagementDataLink) supplies real callbacks. setVersion20
        // defaults to the data-link figc4.6 semantics (clear IsExtended only);
        // the MDL driver overrides it with the full §1436 v2.0 default set.
        this.sendMdl = sendMdl ?? (_ => { });
        this.sendXidCommand = sendXidCommand ?? (_ => { });
        this.retransmitXidCommand = retransmitXidCommand ?? (_ => { });
        this.initiateNegotiation = initiateNegotiation ?? (_ => { });
        this.completeNegotiation = completeNegotiation ?? ((_, _) => { });
        this.respondToNegotiation = respondToNegotiation ?? ((_, _) => { });
        this.sendXidResponse = sendXidResponse ?? (_ => { });
        this.setSegmentorOff = setSegmentorOff ?? (c => c.SegmenterReassemblerEnabled = false);
        this.setVersion20Defaults = setVersion20Defaults ?? XidNegotiator.ApplyVersion20Defaults;
        this.setVersion20 = setVersion20 ?? DowngradeToVersion20;
    }

    /// <inheritdoc/>
    public void Execute(IEnumerable<ActionStep> actions, TransitionContext tx)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(tx);

        foreach (var step in actions)
        {
            Execute(step.Verb, tx);
        }
    }

    /// <summary>
    /// Execute every action verb in <paramref name="actions"/> against the
    /// supplied transition context. Used by hand-rolled test fixtures and
    /// ad-hoc consumers that don't need shape-class metadata.
    /// </summary>
    public void Execute(IEnumerable<Ax25ActionVerb> actions, TransitionContext tx)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(tx);

        foreach (var verb in actions)
        {
            Execute(verb, tx);
        }
    }

    /// <summary>
    /// Test-ergonomics overload: execute a single verb with no triggering
    /// frame. Constructs a <see cref="TransitionContext"/> with a sentinel
    /// trigger that has no attached <see cref="Ax25Frame"/>; verbs that
    /// require <see cref="TransitionContext.IncomingFrame"/> (e.g.
    /// <c>V(a) := N(r)</c>) throw when invoked through this path.
    /// </summary>
    public void Execute(Ax25ActionVerb verb, Ax25SessionContext context, ITimerScheduler scheduler)
        => Execute(verb, new TransitionContext(context, scheduler, SyntheticTrigger.Instance));

    /// <summary>
    /// Test-ergonomics overload: execute multiple verbs with no triggering
    /// frame. See <see cref="Execute(Ax25ActionVerb, Ax25SessionContext, ITimerScheduler)"/>.
    /// </summary>
    public void Execute(IEnumerable<Ax25ActionVerb> actions, Ax25SessionContext context, ITimerScheduler scheduler)
        => Execute(actions, new TransitionContext(context, scheduler, SyntheticTrigger.Instance));

    /// <summary>
    /// Sentinel <see cref="Ax25Event"/> used by the test-ergonomics
    /// overloads when no real trigger is supplied. Has no attached frame
    /// and a deliberately distinctive name so any verb that ends up
    /// dereferencing it can point a clear error back at the test.
    /// </summary>
    private sealed record SyntheticTrigger() : Ax25Event("__synthetic_trigger__")
    {
        public static SyntheticTrigger Instance { get; } = new();
    }

    /// <summary>
    /// Execute a single action verb against the transition context.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The verb is a generated <see cref="Ax25ActionVerb"/> - the codegen
    /// in <c>Packet.Ax25.Sdl</c> (0.8.0+) is the SOLE canonicaliser, so
    /// every figure-spelling variant has already been folded to one typed
    /// member before it reaches us (no runtime alias map, no string
    /// normalisation). The dispatch below is a switch <em>expression</em>
    /// over the verbs of the machines packet.net runs. A verb with no arm
    /// (those of machines packet.net does not run, or one a new package version
    /// added to a machine it does) throws <see cref="SdlVerbNotBoundException"/>
    /// naming it; the table-surface test names every such verb the run tables
    /// use, so the verb-vs-dispatch bug class (UI-reception #258,
    /// DL-DATA-while-connecting #263) fails in the build, not on air.
    /// </para>
    /// <para>
    /// Each arm has side effects (mutate ctx, arm/cancel timers, send
    /// frames, raise signals, call subroutines) and most call void
    /// methods, so they are wrapped in the <see cref="Do"/> helper to
    /// yield a value; the whole switch is assigned to a discard. Behaviour
    /// is a 1:1 port of the prior string switch - keep each arm identical.
    /// </para>
    /// </remarks>
    public void Execute(Ax25ActionVerb verb, TransitionContext tx)
    {
        ArgumentNullException.ThrowIfNull(tx);

        var ctx = tx.Session;
        var scheduler = tx.Scheduler;

        // Quirk SrejCommandIgnored (default on): an SREJ sent as a COMMAND is off-spec -
        // §4.3.2.4 makes SREJ response-only - and no deployed stack acts on receiving one
        // (direwolf omits the path; linbpq gates the resend on RESP). Both still apply the
        // N(R) acknowledgement, and so do we: this suppresses the RETRANSMIT TAIL only.
        //
        // The tail is the run of verbs the corrected figc4.5 (ax25sdl 0.10.1+, from
        // packethacking/ax25spec#65) gives the command paths t24_srej_received_no_yes_*_no:
        //
        //     … CheckIFrameAcknowledged | PushOldIFrameNROnQueue | LMDataRequest
        //                               | StopT3 | StartT1 | ClearAcknowledgePending
        //
        // Everything before the push is acknowledgement bookkeeping and still runs; the push
        // onward exists solely to send the requested frame, and StopT3/StartT1/
        // ClearAcknowledgePending are the "we just transmitted" bookkeeping that must not
        // fire when we transmit nothing. Suppressing the whole tail reproduces exactly what
        // the pre-correction figure did on this path (which carried only the go-back-N verb
        // that the retired #38 workaround already skipped). packet-net/packet.net#674.
        if (ctx.Quirks.SrejCommandIgnored
            && tx.Trigger is SrejReceived { Frame.IsCommand: true }
            && verb is Ax25ActionVerb.PushOldIFrameNROnQueue
                    or Ax25ActionVerb.PushOnIFrameQueue
                    or Ax25ActionVerb.PushOnIFrameQueueNoteWordOrder
                    or Ax25ActionVerb.PushFrameOnQueue
                    or Ax25ActionVerb.PushIFrameOnIQueue
                    or Ax25ActionVerb.LMDataRequest
                    or Ax25ActionVerb.StopT3
                    or Ax25ActionVerb.StartT1
                    or Ax25ActionVerb.ClearAcknowledgePending
                    or Ax25ActionVerb.InvokeRetransmission)
        {
            return;
        }

        // Quirk Ax25Spec42SrejTargetsGap (default on): figc4.4's out-of-sequence
        // I_received SREJ path (with a selective-reject exception already
        // outstanding) does `N(r) := N(s)` before SREJ - requesting the frame that
        // just arrived rather than the missing gap, so multi-frame SREJ recovery
        // livelocks (packethacking/ax25spec#42; direwolf flags the same erratum and
        // requests the gap). Retarget the SREJ to V(R), the next still-missing
        // frame. `N(r) := N(s)` appears only in this one I_received figure path, so
        // gating on the I_received trigger scopes the rewrite precisely. Remove once
        // ax25sdl ships a corrected figc4.4. packet-net/packet.net#246.
        if (ctx.Quirks.Ax25Spec42SrejTargetsGap
            && tx.Trigger is IFrameReceived
            && verb == Ax25ActionVerb.NRAssignNS)
        {
            verb = Ax25ActionVerb.NRAssignVR;
        }

        // One arm per verb of the machines packet.net runs (the data link and the
        // management data link), then a wildcard that throws for the verbs of machines
        // it does not run. Each arm yields a value (via Do for the void-returning
        // ones); the result is discarded. A verb a new Packet.Ax25.Sdl version adds
        // to a machine we do run is not caught by the compiler here: the table-surface
        // test names it.
        _ = verb switch
        {
            // ─── Flag mutations ────────────────────────────────────────
            Ax25ActionVerb.SetOwnReceiverBusy => Do(() => ctx.OwnReceiverBusy = true),
            Ax25ActionVerb.ClearOwnReceiverBusy => Do(() => ctx.OwnReceiverBusy = false),
            Ax25ActionVerb.SetPeerReceiverBusy => Do(() => ctx.PeerReceiverBusy = true),
            Ax25ActionVerb.ClearPeerReceiverBusy => Do(() => ctx.PeerReceiverBusy = false),
            // Set Acknowledge Pending after an inline retransmission in the same
            // chain is a no-op. figc4.5's partial-ack arms (t18_rr_received_yes_yes_no,
            // t19_rnr_received_yes_yes_no: "... Invoke Retransmission, Stop T3,
            // Start T1, Set Acknowledge Pending") re-queue the frames and set the
            // flag; in the figure those frames then pop off the queue after the arm
            // and each pop (figc4.4 t03 "I frame pops off queue") runs Clear
            // Acknowledge Pending, so the flag never outlives the arm. The runtime
            // replays them inline during Invoke Retransmission (EmitOldIFrame, the
            // pinned semantic), so the pop's clear has already run by the time this
            // verb executes; applying the set now would leave the flag set with no
            // LM-SEIZE behind it, and the peer's next I frame would sit unacked
            // until the peer's own T1 poll (packet-net/packet.net#812). Same in
            // both quirk modes: this is the figure's end state, not a disagreement.
            Ax25ActionVerb.SetAcknowledgePending => Do(() =>
            {
                if (!tx.RetransmittedInline)
                {
                    ctx.AcknowledgePending = true;
                }
            }),
            // Clear Acknowledge Pending also cancels the §6.7.1.2 acknowledge-delay
            // timer the construction sites arm on LM-SEIZE Request (the deferred
            // grant that coalesces per-frame RRs into one cumulative ack - #385).
            // Every transmission whose N(R) supersedes the pending ack runs this
            // verb in its action chain (the I-command t03 paths, the RR/RNR/REJ
            // and enquiry/poll-response paths, Transmit_Enquiry, the t23 confirm
            // flush itself, and Clear_Exception_Conditions on link reset) - so the
            // verb is exactly the "delayed ack satisfied or superseded" chokepoint.
            // The SREJ chains deliberately do NOT run it (figc4.x bookkeeping: an
            // SREJ's N(R) is not a cumulative acknowledgement), so a pending
            // delayed ack still flushes after an SREJ - correct, and it keeps this
            // change entirely out of the SREJ recovery paths. No timer named "T2"
            // is ever armed by an SDL verb (no Start T2 exists in the figures), so
            // the cancel can never race a figure-armed timer; rigs that grant the
            // seize immediately never arm it and the cancel is a no-op.
            Ax25ActionVerb.ClearAcknowledgePending => Do(() => ClearAcknowledgePending(tx)),
            Ax25ActionVerb.SetLayer3Initiated => Do(() => ctx.Layer3Initiated = true),
            Ax25ActionVerb.ClearLayer3Initiated => Do(() => ctx.Layer3Initiated = false),

            // ─── Timer operations ──────────────────────────────────────
            //
            // T1 uses the per-session <see cref="Ax25SessionContext.T1V"/>
            // value - refreshed dynamically by figc4.7's Select_T1_Value
            // subroutine and by figc4.1/4.2's link-establishment paths
            // (SRT := Initial Default; T1V := 2 * SRT). T2 and T3 stay on
            // the dispatcher's static defaults until per-session values
            // get wired (the SDL pages don't currently mutate them). The
            // figc4.7 title-case spellings (Start T1 / Stop T3 / …) fold to
            // the same enum members as the snake_case state-page forms.
            Ax25ActionVerb.StartT1 => Do(() => scheduler.Arm(Ax25TimerNames.T1, ctx.T1V, () => onTimerExpiry(Ax25TimerNames.T1))),
            Ax25ActionVerb.StartT3 => Do(() => scheduler.Arm(Ax25TimerNames.T3, T3Duration, () => onTimerExpiry(Ax25TimerNames.T3))),
            // stop_T1: capture remaining time BEFORE cancelling so the next
            // Select_T1_Value gets a real round-trip sample for its IIR. The
            // spec calls this "Remaining Time on T1 When Last Stopped"; after
            // Cancel the timer is gone and queries return zero.
            Ax25ActionVerb.StopT1 => Do(() =>
            {
                ctx.T1RemainingWhenLastStopped = scheduler.TimeRemaining(Ax25TimerNames.T1);
                scheduler.Cancel(Ax25TimerNames.T1);
            }),
            Ax25ActionVerb.StopT3 => Do(() => scheduler.Cancel(Ax25TimerNames.T3)),

            // ─── Supervisory-frame transmissions ───────────────────────
            //
            // The bare verbs (RR, REJ, SREJ) are response-form per SDL
            // convention; the Command/Response-suffixed verbs are explicit.
            // Each emission consumes tx.Pending.Nr and tx.Pending.PfBit,
            // both of which must have been populated by an earlier
            // processing verb in the same chain. The figc4.7 full-word
            // spellings (RR Command, RNR Response, …) and the qualifier
            // variants (RR Command (P = 0), RNR Response (F = 0)) collapse
            // to these same members.
            Ax25ActionVerb.RRCommand => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rr, isCommand: true, tx))),
            Ax25ActionVerb.RRCommandPEq0 => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rr, isCommand: true, tx))),
            Ax25ActionVerb.RR => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rr, isCommand: false, tx))),
            Ax25ActionVerb.RRResponse => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rr, isCommand: false, tx))),
            Ax25ActionVerb.RNRCommand => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rnr, isCommand: true, tx))),
            Ax25ActionVerb.RNR => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rnr, isCommand: false, tx))),
            Ax25ActionVerb.RNRResponse => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rnr, isCommand: false, tx))),
            Ax25ActionVerb.RNRResponseFEq0 => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rnr, isCommand: false, tx))),
            Ax25ActionVerb.REJ => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Rej, isCommand: false, tx))),
            Ax25ActionVerb.SREJ => Do(() => sendSFrame(BuildSFrame(SupervisoryFrameType.Srej, isCommand: false, tx))),

            // ─── Unnumbered-frame transmissions ────────────────────────
            //
            // Spellings with an explicit poll/final qualifier (SABM (P == 1),
            // SABME (P = 1), DISC (P = 1), DM (F = 1)) force the P/F bit to 1
            // regardless of tx.Pending. Bare verbs (UA, DM, Expedited UA,
            // Expedited DM, DM Response (F = 0)) consume tx.Pending.PfBit,
            // defaulting to false. The figc4.7 bare SABM / SABME spellings
            // force P=1 (they are command frames soliciting a response).
            //
            // Expedited UA / Expedited DM (figc4.3) hint the frame should
            // jump ahead of the normal TX queue. The wire bit pattern is
            // identical to UA / DM; the wire-translation layer reads
            // <see cref="UFrameSpec.IsExpedited"/> to prioritise it.
            Ax25ActionVerb.UA => Do(() => sendUFrame(BuildUFrame(UFrameType.Ua, isCommand: false, pfBitOverride: null, isExpedited: false, tx))),
            Ax25ActionVerb.DM => Do(() => sendUFrame(BuildUFrame(UFrameType.Dm, isCommand: false, pfBitOverride: null, isExpedited: false, tx))),
            Ax25ActionVerb.DMResponseFEq0 => Do(() => sendUFrame(BuildUFrame(UFrameType.Dm, isCommand: false, pfBitOverride: null, isExpedited: false, tx))),
            Ax25ActionVerb.DMFEq1 => Do(() => sendUFrame(BuildUFrame(UFrameType.Dm, isCommand: false, pfBitOverride: true, isExpedited: false, tx))),
            Ax25ActionVerb.ExpeditedUA => Do(() => sendUFrame(BuildUFrame(UFrameType.Ua, isCommand: false, pfBitOverride: null, isExpedited: true, tx))),
            Ax25ActionVerb.ExpeditedDM => Do(() => sendUFrame(BuildUFrame(UFrameType.Dm, isCommand: false, pfBitOverride: null, isExpedited: true, tx))),
            Ax25ActionVerb.SABM => Do(() => sendUFrame(BuildUFrame(UFrameType.Sabm, isCommand: true, pfBitOverride: true, isExpedited: false, tx))),
            Ax25ActionVerb.SABMPEqEq1 => Do(() => sendUFrame(BuildUFrame(UFrameType.Sabm, isCommand: true, pfBitOverride: true, isExpedited: false, tx))),
            Ax25ActionVerb.SABME => Do(() => sendUFrame(BuildUFrame(UFrameType.Sabme, isCommand: true, pfBitOverride: true, isExpedited: false, tx))),
            Ax25ActionVerb.SABMEPEq1 => Do(() => sendUFrame(BuildUFrame(UFrameType.Sabme, isCommand: true, pfBitOverride: true, isExpedited: false, tx))),
            Ax25ActionVerb.DISCPEq1 => Do(() => sendUFrame(BuildUFrame(UFrameType.Disc, isCommand: true, pfBitOverride: true, isExpedited: false, tx))),

            // ─── UI-frame transmissions ────────────────────────────────
            //
            // UI Command is drawn in every state's DL_UNIT_DATA_request
            // column. The payload + PID come from the triggering
            // DL_UNIT_DATA_request primitive; the P/F bit defaults to false
            // unless populated via tx.Pending.PfBit by a preceding verb.
            Ax25ActionVerb.UICommand => Do(() => sendUiFrame(BuildUiFrame(isCommand: true, tx))),

            // ─── I-frame transmission ─────────────────────────────────
            //
            // I Command is figc4.4's signal_lower verb for I-frame emission.
            // The action chain preceding it (N(s):=V(s); N(r):=V(r); p:=0)
            // sets pending fields; this verb reads them along with the
            // payload + PID from the triggering IFramePopsOffQueue event.
            // The emitted I-frame's payload is also stored in
            // <see cref="Ax25SessionContext.SentIFrames"/> keyed by N(S), so
            // figc4.4's REJ/SREJ recovery paths can retrieve it via
            // Push Old I Frame N(r) on Queue.
            Ax25ActionVerb.ICommand => Do(() => EmitIFrame(tx)),

            // ─── DL upper-layer signals (signal_upper) ────────────────
            //
            // Pure event-out. Each verb maps to a DataLinkSignal record
            // forwarded via sendUpward to the upper-layer consumer.
            // DL_DATA_indication carries the triggering I-frame's Info and
            // Pid; the simple ones have no payload.
            Ax25ActionVerb.DLCONNECTIndication => Do(() => sendUpward(new DataLinkConnectIndication())),
            Ax25ActionVerb.DLCONNECTConfirm => Do(() => sendUpward(new DataLinkConnectConfirm())),
            Ax25ActionVerb.DLDISCONNECTIndication => Do(() => sendUpward(new DataLinkDisconnectIndication())),
            Ax25ActionVerb.DLDISCONNECTConfirm => Do(() => sendUpward(new DataLinkDisconnectConfirm())),
            Ax25ActionVerb.DLDATAIndication => Do(() => sendUpward(BuildDataIndication(tx))),
            // DL_UNIT_DATA_indication delivers a received UI frame's payload
            // upward. Previously the case label was left in display form so
            // the normalised verb fell through to the default throw - every
            // UI reception (UI_Check → DL-UNIT-DATA Indication) crashed
            // (packet-net/packet.net#258). The typed verb makes that impossible.
            Ax25ActionVerb.DLUNITDATAIndication => Do(() => sendUpward(new DataLinkUnitDataIndication(ExtractIncomingInfo(tx), ExtractIncomingPid(tx)))),

            // DL_ERROR_indication_* - per §C5 error-code letter table. The
            // letter (or the C_D pair / the (add) annotation) is surfaced as
            // the error code. The §C5 forms (C_D, D, E, F, G, I, K, L, M, N,
            // O, T, U) and the figc4.7 verbatim forms (A, J, K, Q, add)
            // collapse onto distinct members per letter.
            Ax25ActionVerb.DLERRORIndicationCD => Do(() => sendUpward(new DataLinkErrorIndication("C_D"))),
            Ax25ActionVerb.DLERRORIndicationD => Do(() => sendUpward(new DataLinkErrorIndication("D"))),
            Ax25ActionVerb.DLERRORIndicationE => Do(() => sendUpward(new DataLinkErrorIndication("E"))),
            Ax25ActionVerb.DLERRORIndicationF => Do(() => sendUpward(new DataLinkErrorIndication("F"))),
            Ax25ActionVerb.DLERRORIndicationG => Do(() => sendUpward(new DataLinkErrorIndication("G"))),
            Ax25ActionVerb.DLERRORIndicationI => Do(() => sendUpward(new DataLinkErrorIndication("I"))),
            Ax25ActionVerb.DLERRORIndicationK => Do(() => sendUpward(new DataLinkErrorIndication("K"))),
            Ax25ActionVerb.DLERRORIndicationL => Do(() => sendUpward(new DataLinkErrorIndication("L"))),
            Ax25ActionVerb.DLERRORIndicationM => Do(() => sendUpward(new DataLinkErrorIndication("M"))),
            Ax25ActionVerb.DLERRORIndicationN => Do(() => sendUpward(new DataLinkErrorIndication("N"))),
            Ax25ActionVerb.DLERRORIndicationO => Do(() => sendUpward(new DataLinkErrorIndication("O"))),
            Ax25ActionVerb.DLERRORIndicationT => Do(() => sendUpward(new DataLinkErrorIndication("T"))),
            Ax25ActionVerb.DLERRORIndicationU => Do(() => sendUpward(new DataLinkErrorIndication("U"))),
            Ax25ActionVerb.DLERRORIndicationA => Do(() => sendUpward(new DataLinkErrorIndication("A"))),
            Ax25ActionVerb.DLERRORIndicationJ => Do(() => sendUpward(new DataLinkErrorIndication("J"))),
            Ax25ActionVerb.DLERRORIndicationQ => Do(() => sendUpward(new DataLinkErrorIndication("Q"))),
            Ax25ActionVerb.DLERRORIndicationAdd => Do(() => sendUpward(new DataLinkErrorIndication("add"))),

            // ─── Link-multiplexer signals (signal_lower) ──────────────
            //
            // The LM_*_request verbs go to the link multiplexer (the
            // medium-access arbiter), not directly to the radio. See
            // figc4.4 t53-t59 for the seize/release/data flow that
            // implements P-persistence on the channel.
            Ax25ActionVerb.LMSeizeRequest => Do(() => sendLinkMux(new LinkMultiplexerSeizeRequest())),
            Ax25ActionVerb.LMReleaseRequest => Do(() => sendLinkMux(new LinkMultiplexerReleaseRequest())),
            Ax25ActionVerb.LMDataRequest => Do(() => sendLinkMux(new LinkMultiplexerDataRequest())),

            // ─── Internal-out signals ──────────────────────────────────
            //
            // MDL_NEGOTIATE_request triggers the management data-link to
            // start XID negotiation with the peer (figc4.6). The push_*
            // verbs enqueue an I-frame onto the internal TX queue, which the
            // session pops via I_frame_pops_off_queue events. The push-fresh
            // family (Push on I Frame Queue and its word-order / spelling
            // variants) all enqueue from the triggering DL_DATA_request.
            Ax25ActionVerb.MDLNEGOTIATERequest => Do(() => sendInternal(new MdlNegotiateRequestSignal())),

            // ─── Management Data-Link (MDL, figc5.1/figc5.2) ───────────────
            //
            // These verbs are only ever emitted by the management_data_link
            // machine, driven by Ax25ManagementDataLink. On a data-link
            // dispatcher the MDL callbacks default to no-ops / the bare timer
            // ops, so an accidental MDL verb in a data-link table is inert
            // rather than a crash (it can't happen - the tables are disjoint).
            //
            // XID_command (signal_lower): build + send our XID *command* frame
            // carrying the offered parameter set (§6.3.2). The frame factory
            // path (UFrameSpec) can't carry an info field, so this routes
            // through a dedicated builder callback the MDL driver supplies.
            Ax25ActionVerb.XIDCommand => Do(() => sendXidCommand(tx)),
            // Start/Stop TM201 (figc5.x management retry timer, §C5.3). Armed on
            // each XID-command send, cancelled when negotiation completes;
            // expiry routes through onTimerExpiry("TM201") like the data-link
            // timers, which the MDL driver maps to a Tm201Expiry event.
            Ax25ActionVerb.StartTM201 => Do(() => scheduler.Arm(Ax25TimerNames.TM201, Tm201Duration, () => onTimerExpiry(Ax25TimerNames.TM201))),
            Ax25ActionVerb.StopTM201 => Do(() => scheduler.Cancel(Ax25TimerNames.TM201)),
            // Apply Negotiated Parameters (figc5.2, subroutine placeholder): the
            // §6.3.2 reverts-to merge. The MDL driver supplies the real merge
            // (XidNegotiator.ApplyNegotiated); default is a no-op.
            // The six per-parameter negotiation boxes and the XID command they feed
            // (figures C5.1 / C5.2). Initiate puts one parameter of our offer in the
            // command being built; Complete merges one parameter of the response.
            Ax25ActionVerb.InitiateClassesOfProceduresNegotiation => Do(() => initiateNegotiation(XidParameter.ClassesOfProcedures)),
            Ax25ActionVerb.InitiateOptionalFunctionsNegotiation => Do(() => initiateNegotiation(XidParameter.OptionalFunctions)),
            Ax25ActionVerb.InitiateN1Negotiation => Do(() => initiateNegotiation(XidParameter.N1)),
            Ax25ActionVerb.InitiateWindowNegotiation => Do(() => initiateNegotiation(XidParameter.Window)),
            Ax25ActionVerb.InitiateRetryNegotiation => Do(() => initiateNegotiation(XidParameter.Retry)),
            Ax25ActionVerb.InitiateT1Negotiation => Do(() => initiateNegotiation(XidParameter.T1)),
            Ax25ActionVerb.CompleteClassesOfProceduresNegotiation => Do(() => completeNegotiation(XidParameter.ClassesOfProcedures, tx)),
            Ax25ActionVerb.CompleteOptionalFunctionsNegotiation => Do(() => completeNegotiation(XidParameter.OptionalFunctions, tx)),
            Ax25ActionVerb.CompleteN1Negotiation => Do(() => completeNegotiation(XidParameter.N1, tx)),
            Ax25ActionVerb.CompleteWindowNegotiation => Do(() => completeNegotiation(XidParameter.Window, tx)),
            Ax25ActionVerb.CompleteRetryNegotiation => Do(() => completeNegotiation(XidParameter.Retry, tx)),
            Ax25ActionVerb.CompleteT1Negotiation => Do(() => completeNegotiation(XidParameter.T1, tx)),
            // The responder side (figure C5.1, XID Command): each Response box merges that one
            // parameter of the command into the link and puts the agreed value in the response
            // being built; XID Response sends it.
            Ax25ActionVerb.ClassesOfProceduresNegotiationResponse => Do(() => respondToNegotiation(XidParameter.ClassesOfProcedures, tx)),
            Ax25ActionVerb.OptionalFunctionsNegotiationResponse => Do(() => respondToNegotiation(XidParameter.OptionalFunctions, tx)),
            Ax25ActionVerb.N1NegotiationResponse => Do(() => respondToNegotiation(XidParameter.N1, tx)),
            Ax25ActionVerb.WindowNegotiationResponse => Do(() => respondToNegotiation(XidParameter.Window, tx)),
            Ax25ActionVerb.RetryNegotiationResponse => Do(() => respondToNegotiation(XidParameter.Retry, tx)),
            Ax25ActionVerb.T1NegotiationResponse => Do(() => respondToNegotiation(XidParameter.T1, tx)),
            Ax25ActionVerb.XIDResponse => Do(() => sendXidResponse(tx)),
            Ax25ActionVerb.RetransmitXIDCommand => Do(() => retransmitXidCommand(tx)),
            // AV := 0 clears the retry count. The one-counter quirk (ax25spec#126) makes AV, RC
            // and AC the same variable, which is how the count has always run.
            Ax25ActionVerb.AVAssign0 => Do(() =>
            {
                if (ctx.Quirks.Ax25Spec126MdlRetryCountIsOneCounter)
                {
                    ctx.RC = 0;
                }
                else
                {
                    ctx.AV = 0;
                }
            }),
            // FRMR response: the peer cannot do XID, so version 2.0 (§6.3.2).
            Ax25ActionVerb.SetSegmentorOff => Do(() => setSegmentorOff(ctx)),
            Ax25ActionVerb.SetVersion20Defaults => Do(() => setVersion20Defaults(ctx)),
            // MDL → Layer 3 primitives (figc5.x, §5.1 / §C5.3).
            Ax25ActionVerb.MDLNEGOTIATEConfirm => Do(() => sendMdl(new MdlNegotiateConfirmSignal())),
            Ax25ActionVerb.MDLERRORIndicateA => Do(() => sendMdl(new MdlErrorIndicateSignal("A"))),
            Ax25ActionVerb.MDLERRORIndicateB => Do(() => sendMdl(new MdlErrorIndicateSignal("B"))),
            Ax25ActionVerb.MDLERRORIndicateC => Do(() => sendMdl(new MdlErrorIndicateSignal("C"))),
            Ax25ActionVerb.MDLERRORIndicateD => Do(() => sendMdl(new MdlErrorIndicateSignal("D"))),
            Ax25ActionVerb.MDLERRORIndicateE => Do(() => sendMdl(new MdlErrorIndicateSignal("E"))),

            Ax25ActionVerb.PushOnIFrameQueue => Do(() => PushOnIFrameQueue(tx)),
            Ax25ActionVerb.PushOnIFrameQueueNoteWordOrder => Do(() => PushOnIFrameQueue(tx)),
            Ax25ActionVerb.PushFrameOnQueue => Do(() => PushOnIFrameQueue(tx)),
            Ax25ActionVerb.PushIFrameOnIQueue => Do(() => PushOnIFrameQueue(tx)),
            // Push Old I Frame N(r) on Queue (figc4.4 REJ/SREJ retransmit):
            // re-emit the previously-sent I-frame at the incoming N(R).
            Ax25ActionVerb.PushOldIFrameNROnQueue => Do(() => PushOldIFrameNrOnQueue(tx)),

            // ─── Processing verbs (queue / storage / flags / counters) ─
            //
            // Multiple "discard queue" spellings exist across figures
            // (discard_frame_queue, discard_queue, discard_I_frame_queue,
            // Discard I Queue Entries) - all clear the I-frame transmit
            // queue.
            Ax25ActionVerb.DiscardFrameQueue => Do(() => DiscardQueue(ctx)),
            Ax25ActionVerb.DiscardQueue => Do(() => DiscardQueue(ctx)),
            Ax25ActionVerb.DiscardIFrameQueue => Do(() => DiscardQueue(ctx)),
            Ax25ActionVerb.DiscardIQueueEntries => Do(() => DiscardQueue(ctx)),

            // discard_I_frame / discard_contents_of_I_frame drop the current
            // incoming frame's payload - explicit "we are not delivering this
            // upward". No context mutation; we just don't fire a
            // DL_DATA_indication for this trigger.
            Ax25ActionVerb.DiscardIFrame => Do(() => { /* no-op: incoming not stored anywhere */ }),
            Ax25ActionVerb.DiscardContentsOfIFrame => Do(() => { /* no-op: incoming not stored anywhere */ }),

            // discard_primitive is the catch-all "drop the trigger and do
            // nothing" verb (figc4.1 t06: all-other-primitives-from-upper-
            // layer column).
            Ax25ActionVerb.DiscardPrimitive => Do(() => { /* no-op */ }),

            // SREJ exception bookkeeping. SrejExceptionCount tracks the number
            // of outstanding SREJ exceptions per §C4.3. The
            // SelectiveRejectException bool flag is set when the count
            // transitions 0 → 1+ and cleared on 1+ → 0. The figc4.7 title-case
            // "Clear Sreject Condition" clears both.
            Ax25ActionVerb.SetRejectException => Do(() => ctx.RejectException = true),
            Ax25ActionVerb.ClearRejectException => Do(() => ctx.RejectException = false),
            Ax25ActionVerb.ClearRejectCondition => Do(() => ctx.RejectException = false),
            Ax25ActionVerb.ClearSrejectCondition => Do(() =>
            {
                ctx.SelectiveRejectException = false;
                ctx.SrejExceptionCount = 0;
            }),
            Ax25ActionVerb.IncrementSrejectException => Do(() =>
            {
                ctx.SrejExceptionCount++;
                ctx.SelectiveRejectException = true;
            }),
            Ax25ActionVerb.DecrementSrejectExceptionIf0 => Do(() =>
            {
                if (ctx.SrejExceptionCount > 0)
                {
                    ctx.SrejExceptionCount--;
                    if (ctx.SrejExceptionCount == 0)
                    {
                        ctx.SelectiveRejectException = false;
                    }
                }
            }),
            // Sreject := Sreject + 1 (figc4.x SREJ-exception spelling variant) -
            // same bookkeeping as increment_srej_exception.
            Ax25ActionVerb.SrejectAssignSrejectPlus1 => Do(() =>
            {
                ctx.SrejExceptionCount++;
                ctx.SelectiveRejectException = true;
            }),

            // Out-of-sequence I-frame storage. Save Contents of I Frame stashes
            // the trigger I-frame's Info + Pid keyed by its N(S); Retrieve
            // Stored V(r) I Frame pulls back the frame whose N(S) == V(r) (the
            // next expected) when V(r) advances and stages it for delivery.
            Ax25ActionVerb.SaveContentsOfIFrame => Do(() => SaveIncomingIFrame(tx)),
            Ax25ActionVerb.RetrieveStoredVRIFrame => Do(() => RetrieveStoredVrIFrame(tx)),

            // ─── Set_Version_2_0 / Set_Version_2_2 (modulus + link params) ─
            //
            // set_version_2_0 / Set Version 2.2 are the figc4.1 / figc4.4
            // SABM(E) processing verbs that lock in mod-8 vs mod-128 once the
            // peer accepts. They are emitted as Processing-kind verbs (not
            // subroutine calls) by the state tables.
            // set_version_2_0 is shared between the data-link figc4.6 FRMR
            // fallback and the MDL figc5.2 FRMR (pre-v2.2 peer) path. Routed
            // through the injectable setVersion20 callback: the data-link
            // dispatcher's default clears IsExtended only (its other v2.0 verbs
            // run separately); the MDL driver overrides it to install the full
            // §1436 v2.0 default set (the figc5.2 box stands in for the whole set).
            Ax25ActionVerb.SetVersion20 => Do(() => setVersion20(ctx)),
            // Set Version 2.2 locks in mod-128 and selects selective reject, which is
            // the §6.3.2 ¶1426 v2.2 default reject scheme and what figc4.7's
            // Set_Version_2_2 body chooses. Both matter: the reject scheme is what the
            // XID exchange that follows the SABME then OFFERS (the management data-link
            // builds its offer from this context - Ax25ManagementDataLink.DefaultOfferFor
            // reads SrejEnabled), and §6.3.2's reverts-to-the-lesser merge drops it again
            // if the peer answers with implicit reject. Without it a v2.2 link offered
            // REJ and could never negotiate SREJ however capable both ends were, while a
            // mod-8 dial to the same peer got it from the pre-SABM XID probe
            // (packet-net/packet.net#817).
            //
            // The rest of the figc4.7 body (k := 32, N1 := 2048, T2 := 3000, N2 := 10)
            // is deliberately NOT applied here: those are configurable parameters
            // (§6.7.1) seeded per port, and establishment overwriting an operator's
            // window or paclen is the #292 / #300 clobber class. The same is true of the
            // mod-8 leg, where the equivalent body verbs are not on the establishment
            // path either. XID still narrows k and N1 to what the peer advertises.
            Ax25ActionVerb.SetVersion22 => Do(() =>
            {
                ctx.IsExtended = true;

                // The selection is a default, not an override: once an XID exchange has
                // settled this link's reject scheme, establishment must not undo it
                // (§6.3.2 ¶7). With negotiation running before the connection - which is
                // what §6.3.2 ¶1 asks for - the peer's answer has already landed by the
                // time the SABME is processed, so this guard is what keeps a peer that
                // asked for implicit reject on it.
                if (!ctx.ParametersNegotiated)
                {
                    ctx.ImplicitReject = false;
                    ctx.SrejEnabled = true;
                }
            }),

            // Individual Set_Version_2_x body verbs (figc4.7), used inside the
            // subroutine bodies via the walker.
            Ax25ActionVerb.SetHalfDuplex => Do(() => ctx.HalfDuplex = true),
            Ax25ActionVerb.SetImplicitReject => Do(() =>
            {
                ctx.ImplicitReject = true;
                ctx.SrejEnabled = false;
            }),
            Ax25ActionVerb.SetSelectiveReject => Do(() =>
            {
                ctx.ImplicitReject = false;
                ctx.SrejEnabled = true;
            }),
            Ax25ActionVerb.ModuloAssign8 => Do(() => ctx.IsExtended = false),
            Ax25ActionVerb.ModuloAssign128 => Do(() => ctx.IsExtended = true),
            Ax25ActionVerb.N1Assign2048 => Do(() => ctx.N1 = 2048),
            // k := 8 seeds the mod-8 send-window from the configurable
            // <see cref="InitialK"/> (§6.7.1.4; default 8) so a configured WindowSize
            // survives establishment, mirroring InitialN2 (#300). The mod-128 k := 32
            // stays the spec default (32), narrowed only by XID - intentionally not seeded.
            Ax25ActionVerb.KAssign8 => Do(() => ctx.K = InitialK),
            Ax25ActionVerb.KAssign32 => Do(() => ctx.K = 32),
            // T2 := 3000 seeds the response-delay timer from the configurable
            // <see cref="InitialT2"/> (§6.7.1.1; default 3000 ms), same clobber class
            // as InitialSrt (#292) / InitialN2 (#300).
            Ax25ActionVerb.T2Assign3000 => Do(() => ctx.T2 = InitialT2),
            Ax25ActionVerb.N2Assign10 => Do(() => ctx.N2 = InitialN2),

            // ─── Link-parameter assignments (SRT, T1V) ────────────────
            //
            // Smoothed Round-Trip Time and T1 timeout value per §6.7.1.
            // SRT := Initial Default seeds ctx.Srt from the dispatcher's
            // configurable <see cref="InitialSrt"/> (§6.7.1.2; default 3000 ms),
            // and T1V := 2 * SRT derives the initial T1V from it. ctx.T1V is the
            // *current* per-session value mutated by these verbs and (in
            // production) by RTT smoothing in figc4.7's Select_T1_Value
            // subroutine. T1V := 2 * SRT and the
            // figc4.7 Next T1 := 2 * SRT spelling fold to distinct members.
            Ax25ActionVerb.SRTAssignInitialDefault => Do(() => ctx.Srt = InitialSrt),
            Ax25ActionVerb.T1VAssign2TimesSRT => Do(() => ctx.T1V = ctx.Srt + ctx.Srt),
            Ax25ActionVerb.NextT1Assign2TimesSRT => Do(() => ctx.T1V = ctx.Srt * 2),
            Ax25ActionVerb.NextT1AssignRCTimes025PlusSRTTimes2 => Do(() =>
            {
                ctx.T1V = TimeSpan.FromMilliseconds(ctx.RC * 250 + ctx.Srt.TotalMilliseconds * 2);
                ctx.T1HadExpired = false;
            }),
            // Select_T1_Value IIR (figc4.7). The SRT formula is figure-verbatim;
            // the new-sample term is (T1V - remaining_when_stopped): the elapsed
            // portion of T1 from arm to stop. The sample is a valid round-trip
            // ONLY when T1 was stopped by an acknowledgement of the frame that
            // armed it - i.e. it was running, so remaining > 0. On a
            // timeout/retransmit remaining is 0, the sample degenerates to the
            // full T1V (= 2·SRT), and since T1V derives from SRT the IIR
            // self-amplifies (SRT' = 1.125·SRT) → unbounded growth → overflow.
            // Karn's algorithm: skip the update when there is no clean
            // measurement. packethacking/ax25spec#41; gated behind
            // Ax25Spec41KarnSrtSampling (packet-net/packet.net#241).
            Ax25ActionVerb.SRTAssign7SRT8PlusT18RemainingTimeOnT1WhenLastStopped8 => Do(() =>
            {
                var sample = ctx.T1V - ctx.T1RemainingWhenLastStopped;
                if (sample < TimeSpan.Zero)
                {
                    sample = TimeSpan.Zero;
                }

                bool cleanMeasurement = ctx.T1RemainingWhenLastStopped > TimeSpan.Zero;
                if (!ctx.Quirks.Ax25Spec41KarnSrtSampling || cleanMeasurement)
                {
                    ctx.Srt = TimeSpan.FromMilliseconds(
                        0.875 * ctx.Srt.TotalMilliseconds + 0.125 * sample.TotalMilliseconds);
                }
                ctx.T1HadExpired = false;
                ctx.T1RemainingWhenLastStopped = TimeSpan.Zero;
            }),

            // ─── Subroutine calls ──────────────────────────────────────
            //
            // Each routes through the registry. DefaultSubroutineRegistry
            // pre-populates with no-op stubs for every known name, upgraded to
            // figc4.7-walking implementations by Wire(). Tests can register
            // custom impls. The (F = 0)/(F = 1) Enquiry_Response variants and
            // the legacy N(r) Recovery / Select_T1_Value spellings map onto the
            // registry's alias names; Establish_Extended_Data_Link is no longer
            // emitted as a verb (the codegen folds it away) so it isn't dispatched
            // here, only walked by name from within a subroutine body.
            Ax25ActionVerb.EstablishDataLink => Do(() => subroutines.Invoke("Establish_Data_Link", tx)),
            // Clear Exception Conditions appears both as a subroutine call and as
            // a multi-line processing box (figc4.7's Establish_Data_Link draws it
            // inline). Both collapse to this member; routing through the registry
            // runs the canonical six-clear body either way (clear peer/own RX
            // busy, clear reject + sreject conditions, clear ack pending, discard
            // I-queue entries).
            Ax25ActionVerb.ClearExceptionConditions => Do(() => subroutines.Invoke("Clear_Exception_Conditions", tx)),
            Ax25ActionVerb.UICheck => Do(() => subroutines.Invoke("UI_Check", tx)),
            Ax25ActionVerb.SelectT1Value => Do(() => subroutines.Invoke("Select_T1_Value", tx)),
            Ax25ActionVerb.CheckIFrameAcknowledged => Do(() => subroutines.Invoke("Check_I_Frame_Acknowledged", tx)),
            Ax25ActionVerb.CheckNeedForResponse => Do(() => subroutines.Invoke("Check_Need_For_Response", tx)),
            Ax25ActionVerb.TransmitEnquiry => Do(() => subroutines.Invoke("Transmit_Enquiry", tx)),
            // "Transmit Enquery" is the figure's typo spelling; same subroutine.
            Ax25ActionVerb.TransmitEnquery => Do(() => subroutines.Invoke("Transmit_Enquiry", tx)),
            Ax25ActionVerb.InvokeRetransmission => Do(() => subroutines.Invoke("Invoke_Retransmission", tx)),
            Ax25ActionVerb.NRErrorRecovery => Do(() => subroutines.Invoke("N_r_Error_Recovery", tx)),
            // "N(r) Recovery" is a figure spelling variant of N(r) Error Recovery.
            Ax25ActionVerb.NRRecovery => Do(() => subroutines.Invoke("N_r_Error_Recovery", tx)),
            Ax25ActionVerb.EnquiryResponseFEq0 => Do(() => subroutines.Invoke("Enquiry_Response_F_0", tx)),
            Ax25ActionVerb.EnquiryResponseF1 => Do(() => subroutines.Invoke("Enquiry_Response_F_1", tx)),

            // ─── Sequence-variable assignments (pure context) ──────────
            //
            // The figure-canonical lowercase forms (V(s), V(r), V(a)) and the
            // figc4.7 arrow forms (X <- V(s), V(s) <- N(r), …) collapse to these
            // members.
            Ax25ActionVerb.VSAssign0 => Do(() => ctx.VS = 0),
            Ax25ActionVerb.VSAssignVSPlus1 => Do(() => ctx.VS = ctx.IncrementSeq(ctx.VS)),
            Ax25ActionVerb.VRAssign0 => Do(() => ctx.VR = 0),
            Ax25ActionVerb.VRAssignVRPlus1 => Do(() => ctx.VR = ctx.IncrementSeq(ctx.VR)),
            Ax25ActionVerb.VAAssign0 => Do(() => ctx.VA = 0),
            Ax25ActionVerb.XAssignVS => Do(() => ctx.X = ctx.VS),
            Ax25ActionVerb.VSAssignNR => Do(() => ctx.VS = ExtractNr(tx)),
            Ax25ActionVerb.RCAssign0 => Do(() => ctx.RC = 0),
            Ax25ActionVerb.RCAssign1 => Do(() => ctx.RC = 1),
            Ax25ActionVerb.RCAssignRCPlus1 => Do(() => ctx.RC++),

            // ─── Sequence-variable assignments (reads from incoming frame) ─
            //
            // V(a) := N(r) advances the acknowledge state to the N(R) of the
            // just-received frame. Only valid when the trigger is a frame-receipt
            // event; throws otherwise. The figc4.7 arrow form folds here too.
            // Pruning the just-acknowledged frames out of SentIFrames here keeps a
            // later stale/duplicate REJ/SREJ from replaying an already-acked frame
            // (the mod-8 SREJ ring-wrap duplicate; #231-class) - direwolf deletes
            // each acknowledged txdata_by_ns[ns] at the same point (ax25_link.c).
            Ax25ActionVerb.VAAssignNR => Do(() =>
            {
                byte previousVa = ctx.VA;
                ctx.VA = ExtractNr(tx);
                if (ctx.VA != previousVa)
                {
                    // Genuine acknowledgement progress: this is a new recovery
                    // cycle, so a frame may be selectively retransmitted again if
                    // re-requested. Prune the now-acked frames out of SentIFrames
                    // too (direwolf deletes the acknowledged txdata_by_ns[ns] here).
                    ctx.SelectivelyRetransmittedSinceAck.Clear();
                    ctx.PruneAcknowledgedSentIFrames();
                }
            }),

            // ─── Pending-frame field assignments (write side) ──────────
            //
            // These populate <see cref="TransitionContext.Pending"/>; the
            // signal_lower verb that follows in the same chain consumes pending
            // state to build a complete outgoing frame spec. For F := P /
            // N(r) := N(s) the right-hand side is a field of the triggering
            // incoming frame; the helper throws cleanly if the trigger doesn't
            // carry one. For constant assignments no incoming frame is required.
            //
            // P / F / p spellings (and figc4.5's P := 0/1 for the poll-bit on the
            // frame being sent) are the same operation: the runtime stores both
            // bits in the single PfBit field on Pending. Inbound frames
            // distinguish P vs F via IsCommand; outbound frames set the bit
            // unilaterally regardless of nomenclature.
            Ax25ActionVerb.NRAssignVR => Do(() => tx.Pending.Nr = ctx.VR),
            Ax25ActionVerb.NSAssignVS => Do(() => tx.Pending.Ns = ctx.VS),
            Ax25ActionVerb.NRAssignNS => Do(() => tx.Pending.Nr = ExtractNs(tx)),
            Ax25ActionVerb.FAssign0 => Do(() => tx.Pending.PfBit = false),
            Ax25ActionVerb.FAssign1 => Do(() => tx.Pending.PfBit = true),
            Ax25ActionVerb.FAssignP => Do(() => tx.Pending.PfBit = ExtractPollFinal(tx)),
            Ax25ActionVerb.PAssign0 => Do(() => tx.Pending.PfBit = false),
            Ax25ActionVerb.PAssign1 => Do(() => tx.Pending.PfBit = true),

            // ─── Invoke_Retransmission body markers ────────────────────
            //
            // Backtrack is an informational marker in figc4.7's
            // Invoke_Retransmission loop (no state effect).
            Ax25ActionVerb.Backtrack => Do(() => { /* informational marker */ }),
            // Push Old I Frame onto Queue (the Invoke_Retransmission loop body):
            // figc4.7 rewinds V(s):=N(r) and re-sends each stored frame as V(s)
            // climbs back to X. Each must go out with its ORIGINAL N(s) (= the
            // current rewound V(s)); emit it directly rather than enqueue, because
            // the fresh-frame drain (figc4.4 t03 "I frame pops off queue") would
            // renumber it to the post-loop V(s) (=X). See EmitOldIFrame.
            Ax25ActionVerb.PushOldIFrameOntoQueue => Do(() => EmitOldIFrame(tx, ctx.VS)),

            // Verbs of machines packet.net does not run (physical layer, link multiplexer,
            // reassembler, management data-link subroutine bodies).
            _ => throw new SdlVerbNotBoundException(verb),
        };
    }

    /// <summary>
    /// Run a side-effecting action arm and yield a value, so a switch
    /// <em>expression</em> (which requires every arm to produce a result and
    /// thereby gives compile-time exhaustiveness) can wrap the dispatcher's
    /// void-returning verb handlers. The returned value is always discarded.
    /// </summary>
    private static bool Do(Action action)
    {
        action();
        return true;
    }

    /// <summary>
    /// The data-link dispatcher's <c>Set Version 2.0</c>: drop to modulo 8, and undo the
    /// v2.2 reject-scheme selection when this is a v2.2 link being downgraded (figc4.6's
    /// FRMR / SABM fallbacks out of <c>AwaitingV22Connection</c>, and figc4.5's FRMR).
    /// </summary>
    /// <remarks>
    /// Only a link that is currently extended can be carrying the <c>Set Version 2.2</c>
    /// selective-reject selection, so the reject scheme is touched on that downgrade alone.
    /// A modulo-8 link is left exactly as it was, which is what keeps SREJ negotiated by the
    /// pre-SABM XID probe (<c>PreConnectXidNegotiatesSrej</c>, the LinBPQ accommodation)
    /// alive across the SABM that follows it; the figure's full §1436 v2.0 body, which would
    /// clear it, is what the MDL driver installs through its own override.
    /// </remarks>
    private static void DowngradeToVersion20(Ax25SessionContext ctx)
    {
        if (ctx.IsExtended)
        {
            ctx.SrejEnabled = false;
            ctx.ImplicitReject = true;
        }

        ctx.IsExtended = false;
    }

    /// <summary>
    /// Read the N(R) field from the incoming frame. Mode-aware: 3-bit under
    /// modulo-8, 7-bit under extended modulo-128. The frame carries its own
    /// control-field width (<see cref="Ax25Frame.ControlExtension"/>), set when
    /// the receive path parsed it at the link's negotiated modulo, so no
    /// session-level mode gate is needed here.
    /// </summary>
    private static byte ExtractNr(TransitionContext tx)
        => RequireIncomingFrame(tx, "V(a) := N(r)").Nr;

    /// <summary>
    /// Read the N(S) field from the incoming I-frame. Mode-aware (see
    /// <see cref="ExtractNr"/>). Only I-frames carry N(S); on an S-frame the
    /// same bits encode the S type + P/F, so this returns a meaningless value
    /// if called against the wrong frame type. The caller (the SDL
    /// transcription) decides when it's valid to invoke <c>N(r) := N(s)</c>.
    /// </summary>
    private static byte ExtractNs(TransitionContext tx)
        => RequireIncomingFrame(tx, "N(r) := N(s)").Ns;

    /// <summary>
    /// Read the P/F bit from the incoming frame. Used by <c>F := P</c> to echo
    /// the peer's poll bit back in the final. <see cref="Ax25Frame.PollFinal"/>
    /// is mode-aware - bit 4 of the control octet under modulo-8 (and for U
    /// frames), but bit 0 of the second control octet for an extended
    /// (modulo-128) I or S frame (Fig 4.1b).
    /// </summary>
    private static bool ExtractPollFinal(TransitionContext tx)
        => RequireIncomingFrame(tx, "F := P").PollFinal;

    /// <summary>Information field of the triggering frame. Throws if no frame attached.</summary>
    private static ReadOnlyMemory<byte> ExtractIncomingInfo(TransitionContext tx)
        => RequireIncomingFrame(tx, "DL-UNIT-DATA Indication").Info;

    /// <summary>PID byte of the triggering frame, or 0xF0 (no L3) if absent.</summary>
    private static byte ExtractIncomingPid(TransitionContext tx)
        => RequireIncomingFrame(tx, "DL-UNIT-DATA Indication").Pid ?? Ax25Frame.PidNoLayer3;

    /// <summary>
    /// Build a <see cref="SupervisoryFrameSpec"/> from the transition's
    /// <see cref="PendingFrame"/>, applying spec-implicit defaults for any
    /// field not explicitly set by a preceding processing verb.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The AX.25 SDL figures don't always populate N(R) and F/P before
    /// every <c>signal_lower</c> verb. For example, figc4.4 t23
    /// (DL_FLOW_OFF, own_receiver_busy=Yes) draws bare
    /// <c>set_own_receiver_busy; RNR_response; clear_acknowledge_pending</c>
    /// with no N(R) or F-bit setup beforehand - the spec assumes the
    /// implementation fills in <c>N(R) = V(R)</c> (current receive state)
    /// and <c>F = 0</c> implicitly. Other transitions are explicit when
    /// they need a specific value (e.g. <c>F := 1; N(r) := V(r); RR</c>
    /// for response-with-poll-final-set).
    /// </para>
    /// <para>
    /// Defaults applied here: <c>Nr</c> falls back to
    /// <see cref="Ax25SessionContext.VR"/>; <c>PfBit</c> falls back to
    /// <c>false</c>. These match the spec's implicit "no special value
    /// requested" semantics.
    /// </para>
    /// </remarks>
    private static SupervisoryFrameSpec BuildSFrame(
        SupervisoryFrameType type, bool isCommand, TransitionContext tx)
    {
        byte nr = tx.Pending.Nr ?? tx.Session.VR;
        bool pfBit = tx.Pending.PfBit ?? false;
        return new SupervisoryFrameSpec(type, IsCommand: isCommand, Nr: nr, PfBit: pfBit, Path: ReversedTriggerPath(tx));
    }

    /// <summary>
    /// Build a <see cref="UFrameSpec"/> for a U-frame signal_lower verb.
    /// Reads <see cref="PendingFrame.PfBit"/> for bare verbs, or forces
    /// it when the verb name carries an explicit qualifier
    /// (<c>SABM (P == 1)</c>, <c>SABME (P = 1)</c>, <c>DISC (P = 1)</c>,
    /// <c>DM (F = 1)</c>).
    /// </summary>
    /// <param name="type">The U-frame subtype to emit (e.g. SABM, DISC, UA, DM).</param>
    /// <param name="isCommand">
    /// <c>true</c> for a command frame (carries the P bit); <c>false</c> for a
    /// response (carries the F bit). SABM(E)/DISC are commands; UA/DM are responses.
    /// </param>
    /// <param name="pfBitOverride">
    /// <c>null</c> to read <see cref="PendingFrame.PfBit"/> (default
    /// <c>false</c> if unset); non-null to force the P/F bit value
    /// regardless of pending state.
    /// </param>
    /// <param name="isExpedited">
    /// <c>true</c> for the <c>Expedited UA</c> / <c>Expedited DM</c> verbs, setting
    /// <see cref="UFrameSpec.IsExpedited"/> so the frame bypasses any pending
    /// I-frame queue; <c>false</c> for the normal-priority forms.
    /// </param>
    /// <param name="tx">
    /// The transition context for the firing transition; supplies the pending
    /// frame's P/F value and the reversed digipeater path for the response.
    /// </param>
    private static UFrameSpec BuildUFrame(
        UFrameType type, bool isCommand, bool? pfBitOverride, bool isExpedited, TransitionContext tx)
    {
        bool pfBit = pfBitOverride ?? tx.Pending.PfBit ?? false;
        return new UFrameSpec(
            type,
            IsCommand: isCommand,
            PfBit: pfBit,
            IsExpedited: isExpedited,
            Path: ReversedTriggerPath(tx));
    }

    /// <summary>
    /// Implement <c>push_on_I_frame_queue</c> / <c>push_frame_on_queue</c>:
    /// pull the payload + PID from the triggering <see cref="DlDataRequest"/>
    /// and append it to <see cref="Ax25SessionContext.IFrameQueue"/>.
    /// Also raises the corresponding <see cref="InternalSignal"/> so
    /// observers can see the push.
    /// </summary>
    private void PushOnIFrameQueue(TransitionContext tx)
    {
        if (tx.Trigger is not DlDataRequest dr)
        {
            throw new InvalidOperationException(
                $"action `push_*_queue` requires the trigger to be DL_DATA_request, but it was '{tx.Trigger.Name}'.");
        }
        tx.Session.IFrameQueue.Enqueue((dr.Data, dr.Pid));
        sendInternal(new PushIFrameQueueSignal(dr.Data));
    }

    /// <summary>
    /// Implement <c>push_old_I_frame_N_r_on_queue</c>: retransmit the
    /// previously-sent I-frame whose N(S) equals the incoming frame's N(R).
    /// Used in figc4.4/figc4.5's selective SREJ/REJ recovery paths.
    /// </summary>
    private void PushOldIFrameNrOnQueue(TransitionContext tx)
        => EmitOldIFrame(tx, ExtractNr(tx), selectiveReplay: true);

    /// <summary>
    /// Retransmit a previously-sent I-frame, preserving its ORIGINAL N(S).
    /// Used by figc4.4's selective SREJ/REJ recovery
    /// (<c>push_old_I_frame_N_r_on_queue</c>) and figc4.7's go-back-N
    /// <c>Invoke_Retransmission</c> loop (<c>Push Old I Frame onto Queue</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Emits directly rather than via <see cref="Ax25SessionContext.IFrameQueue"/>:
    /// the queue + fresh-frame drain (figc4.4 t03 "I frame pops off queue")
    /// assigns <c>N(S):=V(S)</c> and increments V(S) - correct for a *fresh*
    /// frame, but it renumbers a *retransmitted* one to the current V(S), so the
    /// peer never sees the missing sequence number and the gap never fills (the
    /// figure assumes the push + transmit interleave; the runtime decoupled them
    /// into push-now / drain-later, losing the N(S) semantics). N(S) is the supplied
    /// original sequence; N(R) piggybacks the current V(R); P=0 (the poll, when
    /// needed, is a separate enquiry). Silently skips if the frame has been
    /// evicted from storage - matches linbpq/direwolf.
    /// </para>
    /// <para>
    /// For the SREJ-driven selective replay (<paramref name="selectiveReplay"/> =
    /// true) only an <em>outstanding</em> frame (N(S) ∈ [V(a), V(s))) is re-sent,
    /// and at most once per recovery cycle. A REJ/SREJ that names an already-
    /// acknowledged N(S) - a stale or duplicated supervisory frame arriving after
    /// V(a) has moved past it, or a redundant SREJ for a frame already in flight -
    /// must NOT cause a resend: that copy becomes a duplicate once the peer's V(R)
    /// has wrapped around the ring and is then mis-delivered as new data (the mod-8
    /// SREJ ring-wrap bug; #231-class). direwolf deletes each
    /// <c>txdata_by_ns[ns]</c> on acknowledgement (and de-duplicates SREJ requests)
    /// for the same reason. The go-back-N <c>Invoke_Retransmission</c> replay
    /// (<paramref name="selectiveReplay"/> = false) is exempt: it deliberately
    /// rewinds V(S) and re-sends the whole outstanding tail, so the live-window and
    /// once-per-cycle tests don't apply.
    /// </para>
    /// </remarks>
    private void EmitOldIFrame(TransitionContext tx, byte ns, bool selectiveReplay = false)
    {
        // SREJ selective replay only: re-send an outstanding frame at most once per
        // recovery cycle, so a stale/duplicate/redundant SREJ can't put a copy on
        // the wire that the peer mis-delivers after its V(R) wraps. See the remarks.
        if (selectiveReplay)
        {
            if (!tx.Session.IsOutstanding(ns))
            {
                return;
            }

            if (!tx.Session.SelectivelyRetransmittedSinceAck.Add(ns))
            {
                return;
            }
        }
        if (!tx.Session.SentIFrames.TryGetValue(ns, out var entry))
        {
            return;
        }

        sendIFrame(new IFrameSpec(
            IsCommand: true,
            PBit: false,
            Nr: tx.Session.VR,
            Ns: ns,
            Info: entry.Data,
            Pid: entry.Pid,
            Path: ReversedTriggerPath(tx)));

        // The frame just went out carrying N(r) = V(r), so any acknowledgement that
        // was pending has been sent. In the figure a retransmitted frame is
        // re-queued and pops through figc4.4 t03 "I frame pops off queue", whose
        // chain ends with Clear Acknowledge Pending; the inline replay never runs
        // that arm, so until packet-net/packet.net#812 the flag stayed set and the
        // peer's next I frame went unacknowledged until the peer's own T1 poll.
        // Mirror the pop's acknowledgement bookkeeping here (the flag and the
        // delayed-ack timer, exactly what the verb does); T1/T3 stay with the
        // calling arm, which carries them explicitly. This is the pinned
        // inline-replay semantic (packet-net/ax25sdl docs/explorer.md, "Pinned
        // delegated semantics" item 1: the re-emitted frame carries an
        // acknowledgement and Acknowledge Pending clears), in both quirk modes.
        // The marker makes a Set Acknowledge Pending later in the same chain a
        // no-op: in the figure the pops run after the arm, so the flag never
        // outlives it (see the SetAcknowledgePending arm).
        ClearAcknowledgePending(tx);
        tx.RetransmittedInline = true;
    }

    /// <summary>
    /// The <c>Clear Acknowledge Pending</c> verb's effect: drop the flag and cancel
    /// the §6.7.1.2 acknowledge-delay timer (see the verb arm's comment in
    /// <see cref="Execute(Ax25ActionVerb, TransitionContext)"/>). Shared with
    /// <see cref="EmitOldIFrame"/>, which runs it on behalf of the I-frame pop
    /// the inline retransmission stands in for.
    /// </summary>
    private static void ClearAcknowledgePending(TransitionContext tx)
    {
        tx.Session.AcknowledgePending = false;
        tx.Scheduler.Cancel(Ax25TimerNames.T2);
    }

    /// <summary>
    /// Implement <c>I_command</c>: build an <see cref="IFrameSpec"/>
    /// from pending fields + the triggering <see cref="IFramePopsOffQueue"/>
    /// event's payload, emit it via <c>sendIFrame</c>, and stash it in
    /// <see cref="Ax25SessionContext.SentIFrames"/> for potential
    /// retransmission.
    /// </summary>
    private void EmitIFrame(TransitionContext tx)
    {
        if (tx.Trigger is not IFramePopsOffQueue popped)
        {
            throw new InvalidOperationException(
                $"action `I_command` requires the trigger to be I_frame_pops_off_queue, but it was '{tx.Trigger.Name}'.");
        }
        byte ns = tx.Pending.Ns ?? tx.Session.VS;
        byte nr = tx.Pending.Nr ?? tx.Session.VR;
        bool pBit = tx.Pending.PfBit ?? false;
        sendIFrame(new IFrameSpec(
            IsCommand: true,
            PBit: pBit,
            Nr: nr,
            Ns: ns,
            Info: popped.Data,
            Pid: popped.Pid,
            Path: ReversedTriggerPath(tx)));
        tx.Session.SentIFrames[ns] = (popped.Data, popped.Pid);
        // A freshly transmitted frame at this N(S) is genuinely new data, so any
        // stale "already selectively retransmitted" mark from a prior ring cycle
        // must not suppress a future SREJ-driven replay of THIS frame.
        tx.Session.SelectivelyRetransmittedSinceAck.Remove(ns);
    }

    /// <summary>
    /// Implement <c>save_contents_of_I_frame</c>: store the triggering
    /// I-frame's <c>Info</c> + <c>Pid</c> keyed by its N(S), so a later
    /// <c>retrieve_stored_V_r_I_frame</c> can pull it back when V(r)
    /// advances to that seqno.
    /// </summary>
    private static void SaveIncomingIFrame(TransitionContext tx)
    {
        var frame = RequireIncomingFrame(tx, "save_contents_of_I_frame");
        byte ns = frame.Ns;   // mode-aware N(S) (3-bit mod-8 / 7-bit mod-128)
        if (frame.Pid is not byte pid)
        {
            throw new InvalidOperationException(
                "action `save_contents_of_I_frame` requires an I-frame trigger (which carries PID), but the frame has no PID.");
        }
        tx.Session.StoredReceivedIFrames[ns] = (frame.Info, pid);
    }

    /// <summary>
    /// Implement <c>retrieve_stored_V_r_I_frame</c>: pull the stored I-frame
    /// whose N(S) equals the session's current V(R), remove it from storage,
    /// and <em>stage</em> it on <see cref="TransitionContext.RetrievedStoredFrame"/>
    /// for the next <c>DL-DATA Indication</c> in the chain to deliver.
    /// </summary>
    /// <remarks>
    /// The figc4.4 / figc4.5 stored-frame drain loop draws retrieval and
    /// delivery as two separate actions (Retrieve, then DL-DATA Indication),
    /// so this stages rather than delivers - otherwise the loop body's own
    /// DL-DATA Indication would double-deliver. If no stored frame matches,
    /// this is a no-op (matching linbpq / direwolf).
    /// </remarks>
    private static void RetrieveStoredVrIFrame(TransitionContext tx)
    {
        if (tx.Session.StoredReceivedIFrames.Remove(tx.Session.VR, out var stored))
        {
            tx.RetrievedStoredFrame = (stored.Info, stored.Pid);
        }
    }

    /// <summary>
    /// Build a <see cref="DataLinkDataIndication"/> from the triggering
    /// I-frame. Reads <see cref="Ax25Frame.Info"/> and <see cref="Ax25Frame.Pid"/>
    /// from the incoming frame; throws if the trigger isn't a frame-receipt
    /// event or the frame doesn't carry a PID.
    /// </summary>
    /// <remarks>
    /// In figc4.4 some paths fire <c>DL_DATA_indication</c> after a
    /// <c>retrieve_stored_V_r_I_frame</c> verb, which dequeues a
    /// previously-saved out-of-sequence frame. That delivery path needs
    /// to plumb the stored frame's Info/Pid through - not yet wired,
    /// because <c>retrieve_stored_V_r_I_frame</c> itself isn't wired.
    /// The current implementation only handles the simple case (deliver
    /// the trigger frame's Info/Pid).
    /// </remarks>
    private static DataLinkDataIndication BuildDataIndication(TransitionContext tx)
    {
        // Inside the stored-frame drain loop, a preceding
        // `Retrieve Stored V(r) I Frame` stages the frame to deliver here;
        // consume it. Outside the loop, deliver the triggering frame.
        if (tx.RetrievedStoredFrame is { } staged)
        {
            tx.RetrievedStoredFrame = null;
            return new DataLinkDataIndication(staged.Info, staged.Pid);
        }

        var frame = RequireIncomingFrame(tx, "DL_DATA_indication");
        if (frame.Pid is not byte pid)
        {
            throw new InvalidOperationException(
                "action `DL_DATA_indication` requires the incoming frame to carry a PID octet, " +
                "but the frame has none (only I and UI frames have PID).");
        }
        return new DataLinkDataIndication(frame.Info, pid);
    }

    /// <summary>
    /// Build a <see cref="UiFrameSpec"/> for the <c>UI_command</c> verb.
    /// Payload + PID come from the triggering
    /// <see cref="DlUnitDataRequest"/>; P/F bit consumes
    /// <see cref="PendingFrame.PfBit"/> (default false). Throws if the
    /// trigger isn't a DL-UNIT-DATA request.
    /// </summary>
    private static UiFrameSpec BuildUiFrame(bool isCommand, TransitionContext tx)
    {
        if (tx.Trigger is not DlUnitDataRequest dud)
        {
            throw new InvalidOperationException(
                $"action `UI_command` requires the trigger to be DL_UNIT_DATA_request, but it was '{tx.Trigger.Name}'.");
        }
        bool pfBit = tx.Pending.PfBit ?? false;
        return new UiFrameSpec(
            IsCommand: isCommand,
            PfBit: pfBit,
            Info: dud.Data,
            Pid: dud.Pid,
            Path: ReversedTriggerPath(tx));
    }

    private static Ax25Frame RequireIncomingFrame(TransitionContext tx, string verb)
    {
        return tx.IncomingFrame
            ?? throw new InvalidOperationException(
                $"action `{verb}` requires an incoming frame, but the trigger '{tx.Trigger.Name}' is not a frame-receipt event.");
    }

    /// <summary>
    /// Return the trigger's inbound digipeater chain reversed, or
    /// <c>null</c> when the trigger has no inbound frame or the chain is
    /// empty. The wire-translation layer treats <c>null</c> as "use the
    /// session context's <see cref="Ax25SessionContext.Digipeaters"/>";
    /// non-null overrides it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implements AX.25 v2.2 §C.2 (Path Construction): a response to a
    /// digipeated frame is sent along the reversed inbound chain so the
    /// digipeater closest to the responder is the first hop. For example,
    /// inbound SABM via <c>[GB7CIP, MB7UR]</c> (source-to-destination
    /// transmission order) → outbound UA via <c>[MB7UR, GB7CIP]</c>.
    /// </para>
    /// <para>
    /// Returns <c>null</c> (rather than an empty list) when the trigger
    /// has no inbound frame OR the inbound frame has no digipeaters -
    /// this lets the wire-translation layer fall back to the context's
    /// <see cref="Ax25SessionContext.Digipeaters"/> for direct links and
    /// for outbound-initiated frames (SABM via our own configured digi
    /// chain), and keeps spec-record equality holding for tests that
    /// build specs without a Path override.
    /// </para>
    /// </remarks>
    private static Callsign[]? ReversedTriggerPath(TransitionContext tx)
    {
        var frame = tx.IncomingFrame;
        if (frame is null || frame.Digipeaters.Count == 0)
        {
            return null;
        }
        var src = frame.Digipeaters;
        var reversed = new Callsign[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            reversed[i] = src[src.Count - 1 - i].Callsign;
        }
        return reversed;
    }
}
