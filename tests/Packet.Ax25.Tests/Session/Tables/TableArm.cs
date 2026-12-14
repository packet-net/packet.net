using System.Reflection;
using System.Runtime.CompilerServices;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Tests.Session.Tables;

/// <summary>
/// A generated transition arm or subroutine path found by its table identity (state, event and
/// guard, or subroutine name and guard), never by its generated id. A lookup miss fails naming
/// the Packet.Ax25.Sdl version, so a renumbered or changed table version says what it now holds.
/// </summary>
internal sealed class TableArm : IEquatable<TableArm>
{
    private TableArm(string machine, string state, TransitionSpec transition)
    {
        Machine = machine;
        State = state;
        Transition = transition;
    }

    private TableArm(string machine, string subroutine, SubroutinePath path)
    {
        Machine = machine;
        State = subroutine;
        Path = path;
    }

    public string Machine { get; }

    /// <summary>The state name, or the subroutine name for a subroutine path.</summary>
    public string State { get; }

    public TransitionSpec? Transition { get; }

    public SubroutinePath? Path { get; }

    public SdlEvent? Event => Transition?.On;

    public IReadOnlyList<GuardTerm> Guard =>
        (IReadOnlyList<GuardTerm>?)Transition?.Guard ?? Path?.Guard ?? Array.Empty<GuardTerm>();

    public IReadOnlyList<ActionStep> Actions => Transition?.Actions ?? Path?.Actions ?? Array.Empty<ActionStep>();

    public IReadOnlyList<LoopRange> Loops => Transition?.Loops ?? Path?.Loops ?? Array.Empty<LoopRange>();

    public string? Next => Transition?.Next;

    public static string PackageVersion
    {
        get
        {
            var assembly = typeof(DataLink_Disconnected).Assembly;
            string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(informational))
            {
                int plus = informational.IndexOf('+', StringComparison.Ordinal);
                return plus >= 0 ? informational[..plus] : informational;
            }

            return assembly.GetName().Version?.ToString() ?? "unknown";
        }
    }

    public static TableArm At(string state, int index)
    {
        var table = Ax25TableSurface.DataLinkStates.SingleOrDefault(s => s.State == state)
            ?? throw new InvalidOperationException(
                $"no data-link state '{state}' in Packet.Ax25.Sdl {PackageVersion}");
        if (index < 0 || index >= table.Transitions.Count)
        {
            throw new InvalidOperationException(
                $"no arm {index} in {state} of Packet.Ax25.Sdl {PackageVersion} ({table.Transitions.Count} arms)");
        }

        return new TableArm(table.Machine, state, table.Transitions[index]);
    }

    public static TableArm FindByAction(string state, SdlEvent on, Ax25ActionVerb action)
    {
        var table = Ax25TableSurface.RunStates.SingleOrDefault(s => s.State == state)
            ?? throw new InvalidOperationException(
                $"no table surface state '{state}' in Packet.Ax25.Sdl {PackageVersion}");
        var matches = table.Transitions
            .Where(t => t.On == on && t.Actions.Any(a => a.Verb == action))
            .Select(t => new TableArm(table.Machine, state, t))
            .ToList();
        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"no arm in Packet.Ax25.Sdl {PackageVersion} for {state} | {on} containing {action}; " +
                $"the table has: {string.Join("; ", table.Transitions.Where(t => t.On == on).Select(t => Describe(t)))}");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"more than one arm in Packet.Ax25.Sdl {PackageVersion} for {state} | {on} containing {action}: " +
                string.Join("; ", matches.Select(m => m.Describe())));
        }

        return matches[0];
    }

    public static TableArm FromTransition(TransitionSpec transition)
    {
        foreach (var state in Ax25TableSurface.RunStates)
        {
            if (state.Transitions.Any(t => ReferenceEquals(t, transition)))
            {
                return new TableArm(state.Machine, state.State, transition);
            }
        }

        throw new InvalidOperationException(
            $"transition from '{transition.From}' on Ax25Event.{transition.On} is not in the table surface " +
            $"of Packet.Ax25.Sdl {PackageVersion}");
    }

    public static TableArm Find(string state, SdlEvent on, params GuardTerm[] guard) =>
        Find(state, on, (IReadOnlyList<GuardTerm>)guard);

    public static TableArm Find(string state, SdlEvent on, IReadOnlyList<GuardTerm>? guard)
    {
        var table = Ax25TableSurface.RunStates.SingleOrDefault(s => s.State == state)
            ?? throw new InvalidOperationException(
                $"no table surface state '{state}' in Packet.Ax25.Sdl {PackageVersion}");
        var matches = table.Transitions
            .Where(t => t.On == on && SameGuard(t.Guard, guard))
            .Select(t => new TableArm(table.Machine, state, t))
            .ToList();
        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"no arm in Packet.Ax25.Sdl {PackageVersion} for {state} | {on} | {DescribeGuard(guard)}; " +
                $"the table has: {string.Join("; ", table.Transitions.Where(t => t.On == on).Select(t => Describe(t)))}");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"more than one arm in Packet.Ax25.Sdl {PackageVersion} for {state} | {on} | {DescribeGuard(guard)}: " +
                string.Join("; ", matches.Select(m => m.Describe())));
        }

        return matches[0];
    }

    public static TableArm FindSubroutinePath(string subroutine, params GuardTerm[] guard) =>
        FindSubroutinePath(subroutine, (IReadOnlyList<GuardTerm>)guard);

    public static TableArm FindSubroutinePath(string subroutine, IReadOnlyList<GuardTerm>? guard)
    {
        var spec = Ax25TableSurface.DataLinkSubroutinesPage.Subroutines.SingleOrDefault(s => s.Name == subroutine)
            ?? throw new InvalidOperationException(
                $"no data-link subroutine '{subroutine}' in Packet.Ax25.Sdl {PackageVersion}; " +
                $"the table has: {string.Join(", ", Ax25TableSurface.DataLinkSubroutinesPage.Subroutines.Select(s => s.Name))}");
        var matches = spec.Paths
            .Where(p => SameGuard(p.Guard, guard))
            .Select(p => new TableArm(Ax25TableSurface.DataLinkSubroutinesPage.Machine, subroutine, p))
            .ToList();
        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"no path in Packet.Ax25.Sdl {PackageVersion} subroutine {subroutine} with guard {DescribeGuard(guard)}; " +
                $"the subroutine has: {string.Join("; ", spec.Paths.Select(p => Describe(p)))}");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"more than one path in Packet.Ax25.Sdl {PackageVersion} subroutine {subroutine} with guard {DescribeGuard(guard)}: " +
                string.Join("; ", matches.Select(m => m.Describe())));
        }

        return matches[0];
    }

    public bool HasAction(Ax25ActionVerb verb) => Actions.Any(a => a.Verb == verb);

    public bool HasActionsInOrder(params Ax25ActionVerb[] verbs)
    {
        int index = 0;
        foreach (var action in Actions)
        {
            if (index < verbs.Length && action.Verb == verbs[index])
            {
                index++;
            }
        }

        return index == verbs.Length;
    }

    public string Describe() => Transition is not null
        ? Describe(Transition)
        : $"subroutine {State} | {DescribeGuard(Guard)} | {DescribeActions(Actions)} | {DescribeLoops(Loops)}";

    public static string DescribeForDiagnostic(TransitionSpec transition) => Describe(transition);

    private static string Describe(TransitionSpec t) =>
        $"{t.From} | {t.On} | {DescribeGuard(t.Guard)} | {DescribeActions(t.Actions)} | {t.Next}";

    private static string Describe(SubroutinePath p) =>
        $"{DescribeGuard(p.Guard)} | {DescribeActions(p.Actions)} | {DescribeLoops(p.Loops)}";

    public static string DescribeGuard(IReadOnlyList<GuardTerm>? guard) => guard is null || guard.Count == 0
        ? "-"
        : string.Join(" & ", guard.Select(t => (t.Negate ? "!" : "") + t.Atom));

    public static string DescribeActions(IReadOnlyList<ActionStep> actions) => actions.Count == 0
        ? "-"
        : string.Join(", ", actions.Select(a => a.Verb.ToString()));

    public static string DescribeLoops(IReadOnlyList<LoopRange> loops) => loops.Count == 0
        ? "-"
        : string.Join(", ", loops.Select(l =>
            $"{l.Start}+{l.Length}:{(l.Predicate.Negate ? "!" : "")}{l.Predicate.Atom}:{(l.TestAtEnd ? "tail" : "head")}"));

    public bool Equals(TableArm? other) =>
        other is not null
        && ReferenceEquals(Transition, other.Transition)
        && ReferenceEquals(Path, other.Path);

    public override bool Equals(object? obj) => obj is TableArm other && Equals(other);

    public override int GetHashCode()
    {
        object? key = (object?)Transition ?? Path;
        return key is null ? 0 : RuntimeHelpers.GetHashCode(key);
    }

    private static bool SameGuard(IReadOnlyList<GuardTerm>? left, IReadOnlyList<GuardTerm>? right)
    {
        var a = left ?? Array.Empty<GuardTerm>();
        var b = right ?? Array.Empty<GuardTerm>();
        if (a.Count != b.Count)
        {
            return false;
        }

        return a.OrderBy(t => t.Atom).ThenBy(t => t.Negate)
            .SequenceEqual(b.OrderBy(t => t.Atom).ThenBy(t => t.Negate));
    }
}
