using Packet.Ax25.Sdl;
using Packet.Ax25.Xid;
using Packet.Core;

namespace Packet.Ax25.Session;

/// <summary>
/// The runtime driver for the AX.25 <strong>management data-link (MDL)</strong>
/// state machine - the XID parameter-negotiation FSM of Appendix C5
/// (figures C5.1 <c>Ready</c> / C5.2 <c>Negotiating</c>). It is the consumer of the
/// <c>MDL-NEGOTIATE Request</c> poke the data-link side emits after the UA on a
/// v2.2 connect (figc4.6), and it drives the single XID command/response
/// exchange that turns SREJ / segmentation / modulo / window / T1 / N2 from
/// config-flag-forced defaults into <em>negotiated</em> link parameters.
/// </summary>
/// <remarks>
/// <para>
/// This is a small (2-state) sibling of <see cref="Ax25Session"/>. It is driven
/// from the generated tables (<see cref="ManagementDataLink_Ready"/> /
/// <see cref="ManagementDataLink_Negotiating"/>) through the same
/// <see cref="Ax25Session"/> / <see cref="ActionDispatcher"/> / <see cref="GuardEvaluator"/>
/// machinery the data-link uses. The MDL-specific behaviour rides on the
/// dispatcher's injectable MDL hooks: the six per-parameter
/// <c>Initiate</c> / <c>Complete ... Negotiation</c> boxes, the XID command, the
/// FRMR fallback, the MDL-to-L3 signal sink and TM201.
/// </para>
/// <para>
/// <b>State isolation.</b> The MDL machine reads/writes <c>RC</c> and arms TM201;
/// the data-link session has its own <c>RC</c> and T1/T2/T3. To keep the two
/// retry/timer regimes from colliding, the MDL driver runs the generated tables
/// against its <em>own</em> <see cref="Ax25SessionContext"/> and timer
/// scheduler. The negotiated parameters are applied to the <em>real</em>
/// data-link context (<see cref="LinkContext"/>) - that is the whole point of
/// the exercise. <c>NM201</c> (the management retry limit) maps onto the MDL
/// context's <see cref="Ax25SessionContext.N2"/>.
/// </para>
/// <para>
/// <b>Provenance.</b> The tables are figures C5.1 and C5.2 as drawn, which carry
/// open defects (packethacking/ax25spec #126, #127, #128; see the quirks of those
/// numbers). The per-parameter subroutine pages (figures C5.3 to C5.8) are not run:
/// their bodies test the wrong value and most calls name no subroutine (#130, #131),
/// so each box is bound by hand to the §6.3.2 rule for its parameter, in
/// <see cref="XidNegotiator"/>. The same goes for the six Response boxes of the XID Command
/// arms of Ready (figure C5.1); the arms themselves run from the tables.
/// </para>
/// </remarks>
public sealed class Ax25ManagementDataLink
{
    private readonly Ax25Session machine;
    private readonly ITimerScheduler scheduler;
    private readonly Ax25SessionContext mdlContext;
    private readonly Ax25SessionContext linkContext;
    private readonly XidParameters? explicitOffer;
    private readonly Action<ReadOnlyMemory<byte>> responderSendFrame;

    // The XID command being built across the six Initiate boxes of one MDL-NEGOTIATE Request,
    // and (once sent) the offer the response is merged against and the bytes a retry resends.
    private XidParameters commandBeingBuilt = new();
    private XidParameters sentOffer = new();
    private ReadOnlyMemory<byte> lastCommand;

    // The same for the responder: the offer and the command's parameters, fixed by the first
    // Response box of a command, and the response being built across the six.
    private XidParameters responderOffer = new();
    private XidParameters responderCommand = new();
    private XidParameters responseBeingBuilt = new();

    /// <summary>
    /// Our XID offer - an explicit set if one was supplied at construction, else
    /// derived from the <em>current</em> link context (so a context mutated
    /// between construction and negotiation is reflected). Used as the "our
    /// offer" half of the §6.3.2 merge on both the initiator and responder sides,
    /// and as the payload of the XID command/response we emit.
    /// </summary>
    private XidParameters Offered => explicitOffer ?? DefaultOfferFor(linkContext);

    /// <summary>The real data-link session state the negotiated parameters are applied to.</summary>
    public Ax25SessionContext LinkContext => linkContext;

    /// <summary>Current MDL state - <c>Ready</c> or <c>Negotiating</c>.</summary>
    public string State => machine.CurrentState;

    /// <summary>
    /// Raised when the MDL machine emits a Layer-3 signal - <c>MDL-NEGOTIATE
    /// Confirm</c> or <c>MDL-ERROR Indicate (A to E)</c>. Subscribers run
    /// synchronously on the posting thread; keep handlers fast.
    /// </summary>
    public event EventHandler<MdlSignal>? MdlSignalEmitted;

    /// <summary>
    /// Raised after a transition of the underlying <c>management_data_link</c>
    /// machine commits - forwarded verbatim from the internal
    /// <see cref="Ax25Session.TransitionFired"/> of the MDL's state machine.
    /// The argument is the matched <see cref="TransitionSpec"/> (its <c>From</c>
    /// is <c>Ready</c>/<c>Negotiating</c>, its <c>Id</c> the codegen transition
    /// id). A pure observability hook (transition-coverage instrumentation,
    /// tracing) with the same contract as <see cref="Ax25Session.TransitionFired"/>;
    /// it adds no MDL behaviour. Handlers run synchronously on the posting thread;
    /// keep them fast and non-throwing.
    /// </summary>
    public event EventHandler<TransitionSpec>? TransitionFired;

    /// <summary>
    /// Construct an MDL driver bound to a data-link session's state.
    /// </summary>
    /// <param name="linkContext">
    /// The data-link <see cref="Ax25SessionContext"/> whose parameters the
    /// negotiation will replace (SREJ / modulo / k / N1 / T1V / N2).
    /// </param>
    /// <param name="scheduler">
    /// The timer scheduler used for TM201. May be shared with the data-link
    /// session's scheduler - TM201 is a distinct timer name, so it does not
    /// collide with T1/T2/T3 - or a dedicated one. (In production the listener
    /// shares the session's scheduler so a single <see cref="TimeProvider"/>
    /// drives everything.)
    /// </param>
    /// <param name="sendFrame">
    /// Sink for outgoing frame bytes - the MDL uses it to put the XID command on
    /// the wire. Same shape as the data-link session's frame sink (parse / drop /
    /// deliver, or modem write).
    /// </param>
    /// <param name="offered">
    /// Our offered XID parameter set (our Rx capability / preferences) - sent in
    /// the XID command and used as the "our offer" half of the §6.3.2 merge. When
    /// <c>null</c>, <see cref="DefaultOfferFor"/> derives a sensible offer from the
    /// current <paramref name="linkContext"/>.
    /// </param>
    /// <param name="nm201">
    /// Maximum number of XID-command retries (§C5.3). Defaults to the data-link
    /// N2 value of <paramref name="linkContext"/>.
    /// </param>
    public Ax25ManagementDataLink(
        Ax25SessionContext linkContext,
        ITimerScheduler scheduler,
        Action<ReadOnlyMemory<byte>> sendFrame,
        XidParameters? offered = null,
        int? nm201 = null)
    {
        ArgumentNullException.ThrowIfNull(linkContext);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(sendFrame);

        this.linkContext = linkContext;
        this.scheduler = scheduler;
        this.explicitOffer = offered;
        this.responderSendFrame = sendFrame;

        // The MDL machine runs against its own context so its RC / NM201 / TM201
        // bookkeeping never disturbs the live data-link session. NM201 lives in
        // this context's N2; addressing mirrors the link so the XID command is
        // built with the right Local/Remote/digipeaters.
        mdlContext = new Ax25SessionContext
        {
            Local = linkContext.Local,
            Remote = linkContext.Remote,
            Digipeaters = linkContext.Digipeaters,
            N2 = nm201 ?? linkContext.N2,
            Quirks = linkContext.Quirks,
        };

        Ax25Session? selfRef = null;

        var dispatcher = new ActionDispatcher(
            onTimerExpiry: name =>
            {
                // The MDL machine only arms TM201; route its expiry to the
                // TM201_expiry event. Any other timer name is a wiring bug.
                if (name == Ax25TimerNames.TM201)
                {
                    SyncQuirks();
                    selfRef!.PostEvent(new Tm201Expiry());
                }
                else
                {
                    throw new InvalidOperationException($"MDL driver received unexpected timer expiry '{name}'");
                }
            },
            // The MDL machine emits no supervisory frames; a bare sink satisfies
            // the non-null contract. XID goes out via sendXidCommand instead.
            sendSFrame: _ => { },
            sendMdl: OnMdlSignal,
            sendXidCommand: SendXidCommand,
            retransmitXidCommand: _ => sendFrame(lastCommand),
            initiateNegotiation: InitiateNegotiation,
            completeNegotiation: CompleteNegotiation,
            respondToNegotiation: RespondNegotiation,
            sendXidResponse: SendXidResponse,
            // The FRMR path (figure C5.2) acts on the REAL link, not the MDL's own context.
            setSegmentorOff: _ => linkContext.SegmenterReassemblerEnabled = false,
            // The COMPLETE §6.3.2 version 2.0 default set, applied to the real link context.
            setVersion20Defaults: _ => XidNegotiator.ApplyVersion20Defaults(linkContext));
        // NB: TM201's duration is left at the dispatcher default (3000 ms - the
        // management analogue of T1; §C5.3 gives no numeric default). We do NOT
        // seed it from linkContext.T1V here: the MDL driver is built before the
        // data-link connects, and the figc4.x establishment resets T1V (to
        // 2*SRT) afterwards, so a value captured now would be stale. The
        // negotiation outcome is independent of the retry cadence; only the
        // give-up timing depends on TM201, and 3000 ms is the spec's T1 default.

        // The standard binding table over the MDL context: it binds AC > NM201
        // (figc5.2's TM201-expiry retry-limit diamond, with NM201 carried in the MDL
        // context's N2), F_eq_1 (the XID-response final-bit diamond, reading the MDL
        // machine's current trigger frame) and XID Rejected? (the FRMR diamond).
        var bindings = Ax25SessionBindings.CreateDefault(
            mdlContext, scheduler, () => selfRef?.CurrentTrigger);
        var guards = new GuardEvaluator(bindings);

        machine = new Ax25Session(
            mdlContext, scheduler, dispatcher, guards,
            transitionsByState: Ax25TableSurface.ManagementDataLinkTransitionsByState,
            initialState: "Ready");
        selfRef = machine;

        // Forward the MDL machine's transition-fired observability event so
        // coverage instrumentation can see the management_data_link transitions
        // (the harness subscribes here; see TwoStationHarness / TransitionCoverageTests).
        machine.TransitionFired += (_, spec) => TransitionFired?.Invoke(this, spec);
    }

    /// <summary>
    /// Start a negotiation - posts <c>MDL-NEGOTIATE Request</c>, which (from
    /// <c>Ready</c>) sends the XID command, starts TM201, and moves to
    /// <c>Negotiating</c>. This is the handler the data-link side's
    /// <see cref="MdlNegotiateRequestSignal"/> poke maps to.
    /// </summary>
    public void Negotiate()
    {
        SyncQuirks();
        machine.PostEvent(new MdlNegotiateRequest());
    }

    /// <summary>
    /// Feed an inbound XID frame to the MDL machine. The frame is routed as an
    /// <see cref="XidResponseReceived"/> event - the MDL <c>Negotiating</c> state
    /// reacts only to the XID <em>response</em> (§C5.3); an XID frame arriving in
    /// <c>Ready</c> (no command outstanding) is the error-B "unexpected XID
    /// response" path. The data-link classifier produces a single
    /// <see cref="XidReceived"/>; the listener hands the frame here when the MDL
    /// owns the exchange.
    /// </summary>
    public void OnXidReceived(Ax25Frame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        SyncQuirks();
        machine.PostEvent(new XidResponseReceived(frame));
    }

    /// <summary>
    /// Feed an inbound FRMR frame to the MDL machine (figure C5.2, FRMR Response): a pre-v2.2
    /// peer rejecting our XID command. From <c>Negotiating</c>, a FRMR that rejects the XID
    /// triggers the §6.3.2 ¶1 version-2.0 fallback and MDL-ERROR (E). A FRMR arriving in
    /// <c>Ready</c> (no command outstanding) has no MDL transition and is ignored.
    /// </summary>
    public void OnFrmrReceived(Ax25Frame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        SyncQuirks();
        machine.PostEvent(new FrmrResponseReceived(frame));
    }

    /// <summary>
    /// Stop any negotiation and return the MDL machine to <c>Ready</c>, cancelling TM201 and
    /// clearing held inputs. Called when the data link leaves the connected states
    /// (packet.net#1019): TM201 must not keep sending XID commands to a peer with no link, and
    /// a late XID response must not be merged into the link context while it is down.
    /// </summary>
    public void Stop()
    {
        scheduler.Cancel(Ax25TimerNames.TM201);
        machine.StopToState("Ready");
        scheduler.Cancel(Ax25TimerNames.TM201);
        mdlContext.RC = 0;
    }

    /// <summary>
    /// True while a negotiation is in progress (the MDL is in <c>Negotiating</c>,
    /// awaiting the peer's XID response / FRMR / a TM201 retry). The listener
    /// uses this to decide whether an inbound XID/FRMR belongs to the MDL or the
    /// data-link session.
    /// </summary>
    public bool IsNegotiating => machine.CurrentState == "Negotiating";

    /// <summary>
    /// Handle an inbound XID <em>command</em> as the <strong>responder</strong>: post it to the
    /// machine, whose Ready state (figure C5.1, XID Command) answers it when P = 1 with an XID
    /// response (F = 1) carrying the values agreed per §6.3.2, and raises MDL-ERROR (A) when
    /// P = 0. A v2.2 connection is thereby made on both sides.
    /// </summary>
    /// <remarks>
    /// Per §6.3.2 ¶7 the responder "chooses to accept the values offered, or other acceptable
    /// values, and places these values in the XID response." We place the <em>agreed</em>
    /// (post-merge) values, which guarantees both stations converge on the identical
    /// reverts-to result. In Negotiating the command is answered at once, not saved, unless
    /// <see cref="Ax25SessionQuirks.Ax25Spec132MdlAnswersXidCommandWhileNegotiating"/> is off.
    /// </remarks>
    public void RespondToXidCommand(Ax25Frame command)
    {
        ArgumentNullException.ThrowIfNull(command);
        SyncQuirks();
        machine.PostEvent(new XidCommandReceived(command));
    }

    private void OnMdlSignal(MdlSignal signal) => MdlSignalEmitted?.Invoke(this, signal);

    // The MDL's context holds the quirk set it was built with; follow the link's, which a
    // caller may replace after construction.
    private void SyncQuirks() => mdlContext.Quirks = linkContext.Quirks;

    // One of the six Initiate boxes: add that one parameter of our offer to the command
    // being built. The first box of a request starts a fresh command.
    private void InitiateNegotiation(XidParameter parameter)
    {
        if (parameter == XidParameter.ClassesOfProcedures)
        {
            commandBeingBuilt = new XidParameters();
        }

        var offer = Offered;
        commandBeingBuilt = parameter switch
        {
            XidParameter.ClassesOfProcedures => commandBeingBuilt with { ClassesOfProcedures = offer.ClassesOfProcedures },
            XidParameter.OptionalFunctions => commandBeingBuilt with { HdlcOptionalFunctions = offer.HdlcOptionalFunctions },
            XidParameter.N1 => commandBeingBuilt with { IFieldLengthRxBits = offer.IFieldLengthRxBits },
            XidParameter.Window => commandBeingBuilt with { WindowSizeRx = offer.WindowSizeRx },
            XidParameter.Retry => commandBeingBuilt with { Retries = offer.Retries },
            XidParameter.T1 => commandBeingBuilt with { AckTimerMillis = offer.AckTimerMillis },
            _ => throw new ArgumentOutOfRangeException(nameof(parameter), parameter, null),
        };
    }

    // The XID command verb: send the command built in this chain, P from the pending P/F bit
    // (P := 1 ran before it). What was sent is what the response is merged against.
    private void SendXidCommand(TransitionContext tx)
    {
        sentOffer = commandBeingBuilt;
        var command = Ax25Frame.Xid(
            destination: mdlContext.Remote,
            source: mdlContext.Local,
            info: XidInfoField.Encode(sentOffer),
            isCommand: true,
            pollFinal: tx.Pending.PfBit ?? true,
            digipeaters: mdlContext.Digipeaters);
        lastCommand = command.ToBytes();
        responderSendFrame(lastCommand);
    }

    // One of the six Complete boxes: merge that one parameter of the peer's XID response (our
    // sent offer against it, §6.3.2) into the REAL link context. A malformed or empty
    // information field means "no parameters offered", so each parameter falls to its default
    // (§4.3.3.7 ¶1024).
    private void CompleteNegotiation(XidParameter parameter, TransitionContext tx)
    {
        var frame = tx.IncomingFrame;
        XidParameters response =
            frame is { } f && !f.Info.IsEmpty && XidInfoField.TryParse(f.Info.Span, out var parsed)
                ? parsed
                : new XidParameters();

        XidNegotiator.Apply(parameter, linkContext, sentOffer, response);

        // The link's parameters are settled (see Ax25SessionContext.ParametersNegotiated).
        linkContext.ParametersNegotiated = true;
    }

    // One of the six Response boxes (figure C5.1, XID Command): merge that one parameter of the
    // received command (our offer against it, §6.3.2) into the REAL link context, and put the
    // agreed value in the response being built. The first box of a command fixes our offer and
    // reads the command's parameters; an empty or malformed information field means "no
    // parameters offered".
    private void RespondNegotiation(XidParameter parameter, TransitionContext tx)
    {
        if (parameter == XidParameter.ClassesOfProcedures)
        {
            responderOffer = Offered;
            var frame = tx.IncomingFrame;
            responderCommand =
                frame is { } f && !f.Info.IsEmpty && XidInfoField.TryParse(f.Info.Span, out var parsed)
                    ? parsed
                    : new XidParameters();
            responseBeingBuilt = new XidParameters();
        }

        XidNegotiator.Apply(parameter, linkContext, responderOffer, responderCommand);
        linkContext.ParametersNegotiated = true;

        var agreed = DefaultOfferFor(linkContext);
        responseBeingBuilt = parameter switch
        {
            XidParameter.ClassesOfProcedures => responseBeingBuilt with { ClassesOfProcedures = agreed.ClassesOfProcedures },
            XidParameter.OptionalFunctions => responseBeingBuilt with { HdlcOptionalFunctions = agreed.HdlcOptionalFunctions },
            XidParameter.N1 => responseBeingBuilt with { IFieldLengthRxBits = agreed.IFieldLengthRxBits },
            XidParameter.Window => responseBeingBuilt with { WindowSizeRx = agreed.WindowSizeRx },
            XidParameter.Retry => responseBeingBuilt with { Retries = agreed.Retries },
            XidParameter.T1 => responseBeingBuilt with { AckTimerMillis = agreed.AckTimerMillis },
            _ => throw new ArgumentOutOfRangeException(nameof(parameter), parameter, null),
        };
    }

    // The XID Response verb: send the response built in this chain. F is the pending P/F bit,
    // which P := 1 just set, so the frame goes out with F = 1 and the initiator's F = 1 diamond
    // (figure C5.2) accepts it.
    private void SendXidResponse(TransitionContext tx)
    {
        var response = Ax25Frame.Xid(
            destination: mdlContext.Remote,
            source: mdlContext.Local,
            info: XidInfoField.Encode(responseBeingBuilt),
            isCommand: false,
            pollFinal: tx.Pending.PfBit ?? true,
            digipeaters: mdlContext.Digipeaters);
        responderSendFrame(response.ToBytes());
    }

    /// <summary>
    /// Derive a sensible offered XID parameter set from a session context - our
    /// current modulo / SREJ capability, window k, N1, T1, N2. Used when the
    /// caller doesn't supply an explicit offer. We advertise our capability
    /// (mod-128 + SREJ when the context is extended/SREJ-enabled) so the §6.3.2
    /// merge can revert to the lesser against the peer.
    /// </summary>
    public static XidParameters DefaultOfferFor(Ax25SessionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new XidParameters
        {
            ClassesOfProcedures = context.HalfDuplex
                ? ClassesOfProcedures.HalfDuplexDefault
                : ClassesOfProcedures.FullDuplexCapable,
            HdlcOptionalFunctions = new HdlcOptionalFunctions
            {
                Reject = context.SrejEnabled ? RejectMode.SelectiveReject : RejectMode.ImplicitReject,
                Modulo128 = context.IsExtended,
                // Advertise SREJ-multiframe alongside SREJ. LinBPQ's XID responder
                // (L2Code.c ProcessXIDCommand case 3) REQUIRES the OPSREJMult bit in
                // the command or it rejects the whole XID (BadXID → FRMR) and never
                // negotiates SREJ; direwolf offers it as part of its SREJ "menu". We
                // recover any incoming SREJ regardless of the multi bit, so offering
                // it is the interoperable, harmless choice. Only meaningful when we
                // are actually offering SREJ.
                SrejMultiframe = context.SrejEnabled,
                SegmenterReassembler = context.SegmenterReassemblerEnabled,
            },
            IFieldLengthRxBits = XidParameters.OctetsToBits(context.N1),
            WindowSizeRx = context.K,
            AckTimerMillis = (int)context.T1V.TotalMilliseconds,
            Retries = context.N2,
        };
    }

}
