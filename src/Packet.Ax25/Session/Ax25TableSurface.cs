using Packet.Ax25.Sdl;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Session;

/// <summary>One generated state table packet.net runs, with its saved inputs.</summary>
internal sealed record TableState(
    string Machine,
    string State,
    IReadOnlyList<TransitionSpec> Transitions,
    IReadOnlyList<SdlEvent> Saves);

/// <summary>One generated subroutines page (machine, generated class name and bodies).</summary>
internal sealed record SubroutinePage(
    string Machine,
    string ClassName,
    IReadOnlyList<SubroutineSpec> Subroutines);

/// <summary>
/// A subroutine call action verb bound by hand in <see cref="ActionDispatcher"/> rather than
/// resolved through <see cref="DefaultSubroutineRegistry"/>, with the ax25spec issues that explain
/// why the generated subroutine pages cannot be run.
/// </summary>
internal sealed record HandBoundSubroutine(
    Ax25ActionVerb Verb,
    IReadOnlyList<int> SpecIssues,
    string Reason);

/// <summary>One verb, guard or event the run tables use, and a readable place it is used.</summary>
internal sealed record TableUse(
    Ax25ActionVerb? Verb,
    Ax25Guard? Guard,
    SdlEvent? Event,
    string Where);

/// <summary>
/// The generated tables packet.net runs, as far as the session core needs them: the six
/// data-link states, the figure C4.7 subroutines, and the management data-link states Ready and
/// Negotiating, each with its transitions and saved inputs (the figure's Save symbol,
/// "Requeue"). This is the single place that names those generated classes; the listener, the
/// MDL driver, the session save path and the tests all read it here.
/// </summary>
/// <remarks>
/// <para>
/// A state's save list is part of its transition table: an input the state saves is held in
/// arrival order and consumed in the first state entered (the same state included) that does not
/// save it (docs/explorer.md pinned semantic 19; AX.25 2.2 C1.2).
/// </para>
/// <para>
/// The surface also computes, from the package at start-up, every verb, guard and event those
/// tables use, including the paths of the generated C4.7 subroutines they call. The list of
/// subroutine calls bound by hand names the ax25spec issues that make each a deliberate hand
/// binding (#130: the generated per-parameter MDL bodies test the wrong value; #131: 15 of the
/// 18 call names do not match the generated subroutine names).
/// </para>
/// </remarks>
internal static class Ax25TableSurface
{
    /// <summary>The six AX.25 data-link states (figures C4.1 to C4.6).</summary>
    public static IReadOnlyList<TableState> DataLinkStates { get; } =
    [
        new("data_link", "Disconnected", DataLink_Disconnected.Transitions, DataLink_Disconnected.Saves),
        new("data_link", "AwaitingConnection", DataLink_AwaitingConnection.Transitions, DataLink_AwaitingConnection.Saves),
        new("data_link", "AwaitingV22Connection", DataLink_AwaitingV22Connection.Transitions, DataLink_AwaitingV22Connection.Saves),
        new("data_link", "Connected", DataLink_Connected.Transitions, DataLink_Connected.Saves),
        new("data_link", "AwaitingRelease", DataLink_AwaitingRelease.Transitions, DataLink_AwaitingRelease.Saves),
        new("data_link", "TimerRecovery", DataLink_TimerRecovery.Transitions, DataLink_TimerRecovery.Saves),
    ];

    /// <summary>The two management data-link states packet.net runs (figures C5.1 and C5.2).</summary>
    public static IReadOnlyList<TableState> ManagementDataLinkStates { get; } =
    [
        new("management_data_link", "Ready", ManagementDataLink_Ready.Transitions, ManagementDataLink_Ready.Saves),
        new("management_data_link", "Negotiating", ManagementDataLink_Negotiating.Transitions, ManagementDataLink_Negotiating.Saves),
    ];

    /// <summary>Every state table packet.net runs: the data link and the management data link.</summary>
    public static IReadOnlyList<TableState> RunStates { get; } =
        DataLinkStates.Concat(ManagementDataLinkStates).ToArray();

    /// <summary>Data-link state tables by state name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<TransitionSpec>> DataLinkTransitionsByState { get; } =
        DataLinkStates.ToDictionary(s => s.State, s => s.Transitions, StringComparer.Ordinal);

    /// <summary>Management data-link state tables by state name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<TransitionSpec>> ManagementDataLinkTransitionsByState { get; } =
        ManagementDataLinkStates.ToDictionary(s => s.State, s => s.Transitions, StringComparer.Ordinal);

    /// <summary>Every run state table by state name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<TransitionSpec>> TransitionsByState { get; } =
        RunStates.ToDictionary(s => s.State, s => s.Transitions, StringComparer.Ordinal);

    /// <summary>Saved inputs per run state, by state name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<SdlEvent>> SavesByState { get; } =
        RunStates.ToDictionary(s => s.State, s => s.Saves, StringComparer.Ordinal);

    /// <summary>True when <paramref name="state"/> saves <paramref name="on"/>.</summary>
    public static bool Saves(string state, SdlEvent on) =>
        SavesByState.TryGetValue(state, out var saves) && saves.Contains(on);

    /// <summary>The figure C4.7 generated subroutines packet.net walks through its registry.</summary>
    public static SubroutinePage DataLinkSubroutinesPage { get; } =
        new("data_link", nameof(DataLink_Subroutines), DataLink_Subroutines.Subroutines);

    /// <summary>
    /// The six management data-link per-parameter subroutine pages (figures C5.3 to C5.8). They
    /// are watched by the snapshot test but not run: their bodies test the wrong value (#130) and
    /// most call names do not resolve (#131), so the eighteen calls are bound by hand in
    /// <see cref="ActionDispatcher"/>.
    /// </summary>
    public static IReadOnlyList<SubroutinePage> WatchedMdlSubroutinePages { get; } =
    [
        new("management_data_link", nameof(ManagementDataLink_ClassesOfProceduresNegotiationSubroutines),
            ManagementDataLink_ClassesOfProceduresNegotiationSubroutines.Subroutines),
        new("management_data_link", nameof(ManagementDataLink_OptionalFunctionsSubroutines),
            ManagementDataLink_OptionalFunctionsSubroutines.Subroutines),
        new("management_data_link", nameof(ManagementDataLink_N1NegotiationSubroutines),
            ManagementDataLink_N1NegotiationSubroutines.Subroutines),
        new("management_data_link", nameof(ManagementDataLink_WindowNegotiationSubroutines),
            ManagementDataLink_WindowNegotiationSubroutines.Subroutines),
        new("management_data_link", nameof(ManagementDataLink_RetryNotificationSubroutines),
            ManagementDataLink_RetryNotificationSubroutines.Subroutines),
        new("management_data_link", nameof(ManagementDataLink_T1NegotiationSubroutines),
            ManagementDataLink_T1NegotiationSubroutines.Subroutines),
    ];

    /// <summary>The eighteen management data-link subroutine calls bound by hand in the dispatcher.</summary>
    public static IReadOnlyList<HandBoundSubroutine> HandBoundSubroutines { get; } =
    [
        new(Ax25ActionVerb.InitiateClassesOfProceduresNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.InitiateOptionalFunctionsNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.InitiateN1Negotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.InitiateWindowNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.InitiateRetryNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.InitiateT1Negotiation, [130],
            "per-parameter MDL body tests the wrong value (#130)"),
        new(Ax25ActionVerb.CompleteClassesOfProceduresNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.CompleteOptionalFunctionsNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.CompleteN1Negotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.CompleteWindowNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.CompleteRetryNegotiation, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.CompleteT1Negotiation, [130],
            "per-parameter MDL body tests the wrong value (#130)"),
        new(Ax25ActionVerb.ClassesOfProceduresNegotiationResponse, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.OptionalFunctionsNegotiationResponse, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.N1NegotiationResponse, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.WindowNegotiationResponse, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.RetryNegotiationResponse, [130, 131],
            "per-parameter MDL body tests the wrong value (#130) and its caller names no subroutine (#131)"),
        new(Ax25ActionVerb.T1NegotiationResponse, [130],
            "per-parameter MDL body tests the wrong value (#130)"),
    ];

    private static readonly Lazy<IReadOnlyList<TableUse>> UsesLazy = new(BuildUses);

    /// <summary>
    /// Every verb, guard and event the run tables use, with the table place that uses them.
    /// Computed lazily from the generated tables for the table-surface tests: state transitions
    /// and saves, plus every path of the C4.7 subroutines the data-link tables call through the
    /// registry. Nothing in production reads it.
    /// </summary>
    public static IReadOnlyList<TableUse> Uses => UsesLazy.Value;

    private static List<TableUse> BuildUses()
    {
        var uses = new List<TableUse>();

        void AddGuard(IReadOnlyList<GuardTerm>? guard, string where)
        {
            foreach (var term in guard ?? Array.Empty<GuardTerm>())
            {
                uses.Add(new TableUse(null, term.Atom, null, where));
            }
        }

        void AddActions(IReadOnlyList<ActionStep> actions, string where)
        {
            foreach (var step in actions)
            {
                uses.Add(new TableUse(step.Verb, null, null, where));
            }
        }

        void AddLoops(IReadOnlyList<LoopRange> loops, string where)
        {
            foreach (var loop in loops)
            {
                uses.Add(new TableUse(null, loop.Predicate.Atom, null, where));
            }
        }

        foreach (var state in RunStates)
        {
            foreach (var saved in state.Saves)
            {
                uses.Add(new TableUse(null, null, saved, $"saves in {state.State}"));
            }

            foreach (var arm in state.Transitions)
            {
                var where = $"{state.State} [{arm.OnLabel ?? arm.On.ToString()}{DescribeGuard(arm.Guard)}]";
                uses.Add(new TableUse(null, null, arm.On, where));
                AddGuard(arm.Guard, where);
                AddActions(arm.Actions, where);
                AddLoops(arm.Loops, where);
            }
        }

        foreach (var sub in DataLinkSubroutinesPage.Subroutines)
        {
            foreach (var path in sub.Paths)
            {
                var where = $"subroutine {sub.Name} [{DescribeGuard(path.Guard)}]";
                AddGuard(path.Guard, where);
                AddActions(path.Actions, where);
                AddLoops(path.Loops, where);
            }
        }

        return uses;
    }

    private static string DescribeGuard(IReadOnlyList<GuardTerm>? guard) => guard is null || guard.Count == 0
        ? string.Empty
        : " | " + string.Join(" & ", guard.Select(t => (t.Negate ? "!" : "") + t.Atom));
}
