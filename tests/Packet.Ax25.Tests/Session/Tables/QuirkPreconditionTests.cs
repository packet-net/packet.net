using AwesomeAssertions;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Xunit;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Tests.Session.Tables;

/// <summary>
/// Each quirk named after a packethacking/ax25spec issue declares, as data, the arm (or
/// subroutine path, or save) it patches: state, event, guard, and the action or next state it
/// corrects. This test checks that the defect the quirk corrects is still in the table. When an
/// arm the declaration names is absent the test says to re-declare it; when the arm is found and
/// the defect is gone it says to remove the quirk. The declaration is looked up by state, event
/// and guard (or by action when the counter guard is another quirk's subject), never by generated
/// arm id.
/// </summary>
public sealed class QuirkPreconditionTests
{
    private sealed record TransitionExpectation(
        string State,
        SdlEvent Event,
        GuardTerm[]? Guard = null,
        string? Next = null,
        Ax25ActionVerb[]? ContainsInOrder = null,
        Ax25ActionVerb[]? MustContain = null,
        Ax25ActionVerb[]? MustNotContain = null,
        Ax25ActionVerb? FindByAction = null,
        Ax25Guard? MustUseGuardAtom = null);

    private sealed record PathExpectation(
        string Subroutine,
        GuardTerm[]? Guard = null,
        Ax25ActionVerb[]? ContainsInOrder = null,
        Ax25ActionVerb[]? MustContain = null,
        Ax25ActionVerb[]? MustNotContain = null);

    private sealed record SaveExpectation(
        string State,
        SdlEvent Event,
        bool ExpectSaved,
        bool ExpectNoArm);

    private sealed record Declaration(
        TransitionExpectation[] Transitions,
        PathExpectation[]? Paths = null,
        SaveExpectation[]? Saves = null);

    private static GuardTerm[] G(params (Ax25Guard Atom, bool Negate)[] terms) =>
        terms.Select(t => new GuardTerm(t.Atom, t.Negate)).ToArray();

    private static Ax25ActionVerb[] A(params Ax25ActionVerb[] verbs) => verbs;

    private static readonly IReadOnlyDictionary<string, Declaration> Declarations =
        new Dictionary<string, Declaration>(StringComparer.Ordinal)
        {
            ["Ax25Spec114RepeatedConnectUaIgnored"] = new(
                [
                    new("Connected", SdlEvent.UAReceived, G((Ax25Guard.Version22, false)),
                        Next: "AwaitingV22Connection", MustContain: A(Ax25ActionVerb.DLERRORIndicationK, Ax25ActionVerb.EstablishDataLink)),
                    new("Connected", SdlEvent.UAReceived, G((Ax25Guard.Version22, true)),
                        Next: "AwaitingConnection", MustContain: A(Ax25ActionVerb.DLERRORIndicationK, Ax25ActionVerb.EstablishDataLink)),
                    new("AwaitingRelease", SdlEvent.UAReceived, G((Ax25Guard.FEq1, false)),
                        Next: "Disconnected", MustContain: A(Ax25ActionVerb.DLDISCONNECTConfirm, Ax25ActionVerb.StopT1)),
                ]),
            ["Ax25Spec114UnexpectedUaIgnored"] = new(
                [
                    new("Connected", SdlEvent.UAReceived, G((Ax25Guard.Version22, false)),
                        Next: "AwaitingV22Connection", MustContain: A(Ax25ActionVerb.DLERRORIndicationK, Ax25ActionVerb.EstablishDataLink)),
                    new("Connected", SdlEvent.UAReceived, G((Ax25Guard.Version22, true)),
                        Next: "AwaitingConnection", MustContain: A(Ax25ActionVerb.DLERRORIndicationK, Ax25ActionVerb.EstablishDataLink)),
                    new("TimerRecovery", SdlEvent.UAReceived, G(),
                        Next: "AwaitingConnection", MustContain: A(Ax25ActionVerb.DLERRORIndicationN, Ax25ActionVerb.EstablishDataLink)),
                ]),
            ["Ax25Spec50RepeatedConnectSabmReacknowledged"] = new(
                [
                    SabmReset("Connected", SdlEvent.SABMReceived, false),
                    SabmReset("Connected", SdlEvent.SABMReceived, true),
                    SabmReset("Connected", SdlEvent.SABMEReceived, false),
                    SabmReset("Connected", SdlEvent.SABMEReceived, true),
                    SabmReset("TimerRecovery", SdlEvent.SABMReceived, false),
                    SabmReset("TimerRecovery", SdlEvent.SABMReceived, true),
                    SabmReset("TimerRecovery", SdlEvent.SABMEReceived, false),
                    SabmReset("TimerRecovery", SdlEvent.SABMEReceived, true),
                ]),
            ["Ax25Spec41KarnSrtSampling"] = new(
                [],
                Paths:
                [
                    new("Select_T1", G((Ax25Guard.RCEq0, false)),
                        ContainsInOrder: A(
                            Ax25ActionVerb.SRTAssign7SRT8PlusT18RemainingTimeOnT1WhenLastStopped8,
                            Ax25ActionVerb.NextT1Assign2TimesSRT)),
                ]),
            ["Ax25Spec42SrejTargetsGap"] = new(
                [
                    new("Connected", SdlEvent.IReceived,
                        G(
                            (Ax25Guard.Command, false),
                            (Ax25Guard.InfoFieldLengthLeN1AndContentIsOctetAligned, false),
                            (Ax25Guard.VaLeNrLeVs, false),
                            (Ax25Guard.OwnReceiverBusy, true),
                            (Ax25Guard.NsEqVr, true),
                            (Ax25Guard.VrLtNsLtVrPlusK, false),
                            (Ax25Guard.RejectException, true),
                            (Ax25Guard.SREJEnabled, false),
                            (Ax25Guard.SrejectExceptionGt0, false)),
                        Next: "Connected",
                        MustContain: A(Ax25ActionVerb.NRAssignNS)),
                ]),
            ["Ax25Spec43DlFlowOffEntersBusy"] = new(
                [
                    new("Connected", SdlEvent.DLFLOWOFFRequest, G((Ax25Guard.OwnReceiverBusy, false)),
                        Next: "Connected",
                        ContainsInOrder: A(
                            Ax25ActionVerb.SetOwnReceiverBusy,
                            Ax25ActionVerb.RNRResponse,
                            Ax25ActionVerb.ClearAcknowledgePending)),
                    new("TimerRecovery", SdlEvent.DLFLOWOFFRequest, G((Ax25Guard.OwnReceiverBusy, false)),
                        Next: "TimerRecovery",
                        ContainsInOrder: A(
                            Ax25ActionVerb.SetOwnReceiverBusy,
                            Ax25ActionVerb.RNRResponseFEq0,
                            Ax25ActionVerb.ClearAcknowledgePending)),
                ]),
            ["Ax25Spec44Mod128ConnectRoutesToV22"] = new(
                [
                    new("Disconnected", SdlEvent.DLCONNECTRequest, G(),
                        Next: "AwaitingConnection",
                        ContainsInOrder: A(
                            Ax25ActionVerb.SRTAssignInitialDefault,
                            Ax25ActionVerb.T1VAssign2TimesSRT,
                            Ax25ActionVerb.EstablishDataLink,
                            Ax25ActionVerb.SetLayer3Initiated)),
                ]),
            ["Ax25Spec45FrmrFallbackReestablishesV20"] = new(
                [
                    new("AwaitingV22Connection", SdlEvent.FRMRReceived, G(),
                        Next: "AwaitingConnection",
                        ContainsInOrder: A(Ax25ActionVerb.EstablishDataLink, Ax25ActionVerb.SetVersion20)),
                ]),
            ["Ax25Spec48DmRejectionDegradesToV20"] = new(
                [
                    new("AwaitingV22Connection", SdlEvent.DMReceived, G((Ax25Guard.FEq1, false)),
                        Next: "Disconnected",
                        MustNotContain: A(Ax25ActionVerb.EstablishDataLink, Ax25ActionVerb.SetVersion20)),
                    new("AwaitingV22Connection", SdlEvent.DMReceived, G((Ax25Guard.FEq1, true)),
                        Next: "AwaitingConnection",
                        MustNotContain: A(Ax25ActionVerb.EstablishDataLink, Ax25ActionVerb.SetVersion20)),
                ]),
            ["Ax25Spec126MdlRetryCountIsOneCounter"] = new(
                [
                    new("Ready", SdlEvent.MDLNEGOTIATERequest, G(),
                        Next: "Negotiating",
                        ContainsInOrder: A(
                            Ax25ActionVerb.InitiateClassesOfProceduresNegotiation,
                            Ax25ActionVerb.InitiateOptionalFunctionsNegotiation,
                            Ax25ActionVerb.InitiateN1Negotiation,
                            Ax25ActionVerb.InitiateWindowNegotiation,
                            Ax25ActionVerb.InitiateRetryNegotiation,
                            Ax25ActionVerb.InitiateT1Negotiation,
                            Ax25ActionVerb.AVAssign0)),
                    new("Negotiating", SdlEvent.TM201Expiry,
                        FindByAction: Ax25ActionVerb.MDLERRORIndicateC,
                        MustContain: A(Ax25ActionVerb.RCAssignRCPlus1),
                        MustUseGuardAtom: Ax25Guard.ACGtNM201),
                    new("Negotiating", SdlEvent.TM201Expiry,
                        FindByAction: Ax25ActionVerb.RetransmitXIDCommand,
                        MustContain: A(Ax25ActionVerb.RCAssignRCPlus1),
                        MustUseGuardAtom: Ax25Guard.ACGtNM201),
                ]),
            ["Ax25Spec127MdlRetryStaysNegotiating"] = new(
                [
                    new("Negotiating", SdlEvent.TM201Expiry,
                        FindByAction: Ax25ActionVerb.RetransmitXIDCommand,
                        Next: "Ready",
                        ContainsInOrder: A(Ax25ActionVerb.RetransmitXIDCommand, Ax25ActionVerb.StartTM201)),
                ]),
            // Partial: detects the likely fix (StopTM201 added to either arm). A fix that stops
            // TM201 from a new subroutine called by the arm, rather than by the StopTM201 action,
            // would not be detected here and needs this declaration reviewed with the table diff.
            ["Ax25Spec128MdlFrmrStopsTm201"] = new(
                [
                    new("Negotiating", SdlEvent.FRMRResponseReceived, G((Ax25Guard.XIDRejected, false)),
                        Next: "Ready",
                        MustNotContain: A(Ax25ActionVerb.StopTM201)),
                    new("Negotiating", SdlEvent.FRMRResponseReceived, G((Ax25Guard.XIDRejected, true)),
                        Next: "Ready",
                        MustNotContain: A(Ax25ActionVerb.StopTM201)),
                ]),
            ["Ax25Spec132MdlAnswersXidCommandWhileNegotiating"] = new(
                [],
                Saves:
                [
                    new("Negotiating", SdlEvent.XIDCommandReceived, ExpectSaved: true, ExpectNoArm: true),
                ]),
            // Partial: watches the TimerRecovery partial-ack arms and the
            // Check_I_Frame_Acknowledged paths that advance V(a). A fix that resets RC in another
            // ack arm elsewhere, or adds a new decision outside these arms and paths, would not
            // be detected here.
            ["Ax25Spec9AckProgressResetsRc"] = new(
                [
                    new("TimerRecovery", SdlEvent.RRReceived,
                        G((Ax25Guard.ResponseAndFEq1, false), (Ax25Guard.VaLeNrLeVs, false), (Ax25Guard.VsEqNr, true)),
                        Next: "TimerRecovery",
                        ContainsInOrder: A(Ax25ActionVerb.VAAssignNR, Ax25ActionVerb.InvokeRetransmission),
                        MustNotContain: A(Ax25ActionVerb.RCAssign0, Ax25ActionVerb.RCAssign1, Ax25ActionVerb.RCAssignRCPlus1)),
                    new("TimerRecovery", SdlEvent.RNRReceived,
                        G((Ax25Guard.ResponseAndFEq1, false), (Ax25Guard.VaLeNrLeVs, false), (Ax25Guard.VsEqNr, true)),
                        Next: "TimerRecovery",
                        ContainsInOrder: A(Ax25ActionVerb.VAAssignNR, Ax25ActionVerb.InvokeRetransmission),
                        MustNotContain: A(Ax25ActionVerb.RCAssign0, Ax25ActionVerb.RCAssign1, Ax25ActionVerb.RCAssignRCPlus1)),
                ],
                Paths:
                [
                    new("Check_I_Frame_Acknowledged",
                        G((Ax25Guard.PeerReceiverBusy, false), (Ax25Guard.T1Running, false)),
                        MustContain: A(Ax25ActionVerb.VAAssignNR),
                        MustNotContain: A(Ax25ActionVerb.RCAssign0, Ax25ActionVerb.RCAssign1, Ax25ActionVerb.RCAssignRCPlus1)),
                    new("Check_I_Frame_Acknowledged",
                        G((Ax25Guard.PeerReceiverBusy, false), (Ax25Guard.T1Running, true)),
                        MustContain: A(Ax25ActionVerb.VAAssignNR),
                        MustNotContain: A(Ax25ActionVerb.RCAssign0, Ax25ActionVerb.RCAssign1, Ax25ActionVerb.RCAssignRCPlus1)),
                    new("Check_I_Frame_Acknowledged",
                        G((Ax25Guard.NrEqVs, false), (Ax25Guard.PeerReceiverBusy, true)),
                        MustContain: A(Ax25ActionVerb.VAAssignNR),
                        MustNotContain: A(Ax25ActionVerb.RCAssign0, Ax25ActionVerb.RCAssign1, Ax25ActionVerb.RCAssignRCPlus1)),
                    new("Check_I_Frame_Acknowledged",
                        G((Ax25Guard.NrEqVa, true), (Ax25Guard.NrEqVs, true), (Ax25Guard.PeerReceiverBusy, true)),
                        MustContain: A(Ax25ActionVerb.VAAssignNR),
                        MustNotContain: A(Ax25ActionVerb.RCAssign0, Ax25ActionVerb.RCAssign1, Ax25ActionVerb.RCAssignRCPlus1)),
                ]),
            // Partial: watches the send-window guard in both Connected and TimerRecovery and one
            // receive-window arm. A fix that changes only the EffectiveWindow arithmetic, or adds
            // the half-modulus cap outside these guard atoms and arms, would not be detected here.
            ["Ax25Spec13ClampSrejWindowToHalfModulus"] = new(
                [
                    new("Connected", SdlEvent.IFramePopsOffQueue,
                        G((Ax25Guard.PeerReceiverBusy, true), (Ax25Guard.VsEqVaPlusK, true), (Ax25Guard.T1Running, false)),
                        Next: "Connected",
                        ContainsInOrder: A(
                            Ax25ActionVerb.NSAssignVS,
                            Ax25ActionVerb.NRAssignVR,
                            Ax25ActionVerb.PAssign0,
                            Ax25ActionVerb.ICommand,
                            Ax25ActionVerb.VSAssignVSPlus1)),
                    new("TimerRecovery", SdlEvent.IFramePopsOffQueue,
                        G((Ax25Guard.PeerReceiverBusy, true), (Ax25Guard.VsEqVaPlusK, true), (Ax25Guard.T1Running, false)),
                        Next: "TimerRecovery",
                        ContainsInOrder: A(
                            Ax25ActionVerb.NSAssignVS,
                            Ax25ActionVerb.NRAssignVR,
                            Ax25ActionVerb.PAssign0,
                            Ax25ActionVerb.ICommand,
                            Ax25ActionVerb.VSAssignVSPlus1)),
                    new("Connected", SdlEvent.IReceived,
                        G(
                            (Ax25Guard.Command, false),
                            (Ax25Guard.InfoFieldLengthLeN1AndContentIsOctetAligned, false),
                            (Ax25Guard.NsEqVr, true),
                            (Ax25Guard.NsGtVrPlus1, true),
                            (Ax25Guard.OwnReceiverBusy, true),
                            (Ax25Guard.RejectException, true),
                            (Ax25Guard.SREJEnabled, false),
                            (Ax25Guard.SrejectExceptionGt0, true),
                            (Ax25Guard.VaLeNrLeVs, false),
                            (Ax25Guard.VrLtNsLtVrPlusK, false)),
                        Next: "Connected",
                        ContainsInOrder: A(
                            Ax25ActionVerb.SaveContentsOfIFrame,
                            Ax25ActionVerb.NRAssignVR,
                            Ax25ActionVerb.SREJ)),
                ]),
        };

    private static TransitionExpectation SabmReset(string state, SdlEvent ev, bool vsEqVaNegated) => new(
        state, ev, G((Ax25Guard.VsEqVa, vsEqVaNegated)),
        Next: "Connected",
        MustContain: A(
            Ax25ActionVerb.DLERRORIndicationF,
            Ax25ActionVerb.VSAssign0,
            Ax25ActionVerb.VAAssign0,
            Ax25ActionVerb.VRAssign0));

    [Fact]
    public void Every_spec_issue_quirk_declares_the_arm_it_patches()
    {
        Declarations.Keys.Should().BeEquivalentTo(Ax25SessionQuirks.SpecIssues.Keys,
            "every [Ax25SpecIssue] quirk must declare the arm its precondition test watches");
    }

    [Fact]
    public void Every_spec_issue_quirk_still_applies_to_the_tables()
    {
        var violations = new List<string>();

        foreach (var (name, declaration) in Declarations)
        {
            var attr = Ax25SessionQuirks.SpecIssues[name];
            string tracking = attr.RemovalTrackedIn > 0
                ? $"packet.net #{attr.RemovalTrackedIn}"
                : $"ax25spec #{attr.Issue}";

            foreach (var check in declaration.Transitions)
            {
                TableArm arm;
                try
                {
                    arm = check.FindByAction is { } byAction
                        ? TableArm.FindByAction(check.State, check.Event, byAction)
                        : TableArm.Find(check.State, check.Event, (IReadOnlyList<GuardTerm>?)check.Guard);
                }
                catch (Exception ex)
                {
                    string wanted = check.FindByAction is { } marker
                        ? $"{check.State} | {check.Event} containing {marker}"
                        : $"{check.State} | {check.Event} | {TableArm.DescribeGuard(check.Guard)}";
                    violations.Add(MissingArm(name, wanted, ex.Message));
                    continue;
                }

                if ((check.Next is not null && arm.Next != check.Next)
                    || (check.MustUseGuardAtom is { } atom && arm.Guard.All(t => t.Atom != atom))
                    || (check.ContainsInOrder is not null && !arm.HasActionsInOrder(check.ContainsInOrder))
                    || (check.MustContain is not null && check.MustContain.Any(v => !arm.HasAction(v)))
                    || (check.MustNotContain is not null && check.MustNotContain.Any(arm.HasAction)))
                {
                    violations.Add(Gone(name, tracking, arm.Describe()));
                }
            }

            foreach (var check in declaration.Paths ?? [])
            {
                TableArm path;
                try
                {
                    path = TableArm.FindSubroutinePath(check.Subroutine, (IReadOnlyList<GuardTerm>?)check.Guard);
                }
                catch (Exception ex)
                {
                    violations.Add(MissingPath(name,
                        $"{check.Subroutine} | {TableArm.DescribeGuard(check.Guard)}", ex.Message));
                    continue;
                }

                if ((check.ContainsInOrder is not null && !path.HasActionsInOrder(check.ContainsInOrder))
                    || (check.MustContain is not null && check.MustContain.Any(v => !path.HasAction(v)))
                    || (check.MustNotContain is not null && check.MustNotContain.Any(path.HasAction)))
                {
                    violations.Add(Gone(name, tracking, path.Describe()));
                }
            }

            foreach (var check in declaration.Saves ?? [])
            {
                var state = Ax25TableSurface.RunStates.SingleOrDefault(s => s.State == check.State);
                if (state is null)
                {
                    violations.Add(MissingArm(name, check.State, $"no state '{check.State}' in the table surface"));
                    continue;
                }

                var saved = state.Saves.Contains(check.Event);
                var armsOnEvent = state.Transitions.Where(t => t.On == check.Event).ToList();
                bool savedOk = saved == check.ExpectSaved;
                bool armOk = check.ExpectNoArm ? armsOnEvent.Count == 0 : armsOnEvent.Count > 0;
                if (!savedOk || !armOk)
                {
                    string actual = $"saves [{string.Join(", ", state.Saves)}], arms on {check.Event} " +
                                    $"[{string.Join("; ", armsOnEvent.Select(TableArm.DescribeForDiagnostic))}]";
                    violations.Add(Gone(name, tracking, actual));
                }
            }
        }

        violations.Should().BeEmpty(string.Join(Environment.NewLine, violations));
    }

    private static string MissingArm(string quirk, string wanted, string detail) =>
        $"quirk {quirk} cannot find the arm this quirk patches ({wanted}); re-declare it " +
        $"(Packet.Ax25.Sdl {TableArm.PackageVersion}: {detail})";

    private static string MissingPath(string quirk, string wanted, string detail) =>
        $"quirk {quirk} cannot find the subroutine path this quirk patches ({wanted}); re-declare it " +
        $"(Packet.Ax25.Sdl {TableArm.PackageVersion}: {detail})";

    private static string Gone(string quirk, string tracking, string reads) =>
        $"quirk {quirk} no longer applies: the defect is gone; the table now reads {reads}; " +
        $"remove this quirk ({tracking}).";
}
