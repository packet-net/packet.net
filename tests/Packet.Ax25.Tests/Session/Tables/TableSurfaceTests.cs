using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Xunit;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Tests.Session.Tables;

/// <summary>
/// The bound surface of the tables packet.net runs: the six data-link states, the figure C4.7
/// subroutines and the management data-link states. Every verb, guard atom and event those
/// tables use must have a binding, or the test fails naming the item and the arms that use it.
/// The package also carries about 140 verbs, 38 guards and 33 events of machines packet.net
/// does not run (physical layer, link multiplexer, reassembler, management data-link
/// subroutine bodies); those are not looked at, so a new package version is not blocked by
/// them, and a new one in a table packet.net runs is not missed. Nothing here names a
/// transition id, so a renumbered package does not move it.
/// </summary>
public sealed class TableSurfaceTests
{
    // Bound by slice 3 of the AX.25 2.3 move (the XID responder on the figure C5.1 Ready
    // arms); until then the XID command is answered by the hand-written responder and the
    // event is never posted. Each entry is checked to still be unbound, so this list can only shrink.
    private static readonly Ax25ActionVerb[] UnboundVerbsAllowed =
    {
        Ax25ActionVerb.ClassesOfProceduresNegotiationResponse,
        Ax25ActionVerb.OptionalFunctionsNegotiationResponse,
        Ax25ActionVerb.N1NegotiationResponse,
        Ax25ActionVerb.WindowNegotiationResponse,
        Ax25ActionVerb.RetryNegotiationResponse,
        Ax25ActionVerb.T1NegotiationResponse,
        Ax25ActionVerb.XIDResponse,
    };

    private static readonly SdlEvent[] UnmappedEventsAllowed = { SdlEvent.XIDCommandReceived };

    private sealed record Use(Ax25ActionVerb? Verb, Ax25Guard? Guard, SdlEvent? Event, string Where);

    private static readonly (string State, IReadOnlyList<TransitionSpec> Arms)[] RunStates =
    {
        ("Disconnected", DataLink_Disconnected.Transitions),
        ("AwaitingConnection", DataLink_AwaitingConnection.Transitions),
        ("AwaitingV22Connection", DataLink_AwaitingV22Connection.Transitions),
        ("Connected", DataLink_Connected.Transitions),
        ("AwaitingRelease", DataLink_AwaitingRelease.Transitions),
        ("TimerRecovery", DataLink_TimerRecovery.Transitions),
        ("Ready", ManagementDataLink_Ready.Transitions),
        ("Negotiating", ManagementDataLink_Negotiating.Transitions),
    };

    private static string Describe(GuardTerm[]? g) => g is null || g.Length == 0
        ? string.Empty
        : " | " + string.Join(" & ", g.Select(t => (t.Negate ? "!" : "") + t.Atom));

    private static IEnumerable<Use> Uses()
    {
        foreach (var (state, arms) in RunStates)
        {
            foreach (var arm in arms)
            {
                var where = $"{state} [{arm.OnLabel ?? arm.On.ToString()}{Describe(arm.Guard?.ToArray())}]";
                yield return new Use(null, null, arm.On, where);
                foreach (var term in arm.Guard ?? Array.Empty<GuardTerm>())
                {
                    yield return new Use(null, term.Atom, null, where);
                }

                foreach (var step in arm.Actions)
                {
                    yield return new Use(step.Verb, null, null, where);
                }

                foreach (var loop in arm.Loops)
                {
                    yield return new Use(null, loop.Predicate.Atom, null, where);
                }
            }
        }

        foreach (var sub in DataLink_Subroutines.Subroutines)
        {
            foreach (var path in sub.Paths)
            {
                var where = $"subroutine {sub.Name} [{path.Id}]";
                foreach (var term in path.Guard ?? Array.Empty<GuardTerm>())
                {
                    yield return new Use(null, term.Atom, null, where);
                }

                foreach (var step in path.Actions)
                {
                    yield return new Use(step.Verb, null, null, where);
                }

                foreach (var loop in path.Loops)
                {
                    yield return new Use(null, loop.Predicate.Atom, null, where);
                }
            }
        }
    }

    private static string Users(IEnumerable<Use> uses, Func<Use, bool> pick)
        => string.Join("; ", uses.Where(pick).Select(u => u.Where).Distinct().Take(3));

    private static (Ax25SessionContext Ctx, SystemTimerScheduler Scheduler) Rig()
    {
        var ctx = new Ax25SessionContext
        {
            Local = new Packet.Core.Callsign("N0AAA", 1),
            Remote = new Packet.Core.Callsign("N0BBB", 1),
        };
        return (ctx, new SystemTimerScheduler(new FakeTimeProvider()));
    }

    private static bool IsUnbound(Ax25ActionVerb verb)
    {
        var (ctx, scheduler) = Rig();
        using (scheduler)
        {
            var dispatcher = new ActionDispatcher(_ => { }, _ => { });
            try
            {
                dispatcher.Execute(verb, ctx, scheduler);
            }
            catch (SdlVerbNotBoundException)
            {
                return true;
            }
            catch (Exception)
            {
                // Bound: it ran and needed something the throwaway rig does not have.
            }

            return false;
        }
    }

    private static bool IsUnbound(Ax25Guard atom)
    {
        var (ctx, scheduler) = Rig();
        using (scheduler)
        {
            var bindings = Ax25SessionBindings.CreateDefault(ctx, scheduler);
            try
            {
                bindings[atom]();
            }
            catch (SdlGuardNotBoundException)
            {
                return true;
            }
            catch (Exception)
            {
                // Bound: it ran and needed a frame the throwaway rig does not have.
            }

            return false;
        }
    }

    [Fact]
    public void Every_verb_the_run_tables_use_is_bound()
    {
        var uses = Uses().ToList();
        var verbs = uses.Where(u => u.Verb is not null).Select(u => u.Verb!.Value).Distinct().ToList();

        var unbound = verbs.Where(IsUnbound).ToList();

        var gaps = unbound.Where(v => !UnboundVerbsAllowed.Contains(v)).ToList();
        gaps.Should().BeEmpty(string.Join(Environment.NewLine,
            gaps.Select(v => $"Ax25ActionVerb.{v} is not bound; used by {Users(uses, u => u.Verb == v)}")));

        var stale = UnboundVerbsAllowed.Where(v => !unbound.Contains(v)).ToList();
        stale.Should().BeEmpty("a verb that is now bound comes off the allow-list: " + string.Join(", ", stale));
    }

    [Fact]
    public void Every_guard_the_run_tables_use_is_bound()
    {
        var uses = Uses().ToList();
        var atoms = uses.Where(u => u.Guard is not null).Select(u => u.Guard!.Value).Distinct().ToList();

        var gaps = atoms.Where(IsUnbound).ToList();

        gaps.Should().BeEmpty(string.Join(Environment.NewLine,
            gaps.Select(a => $"Ax25Guard.{a} is not bound; used by {Users(uses, u => u.Guard == a)}")));
    }

    [Fact]
    public void Every_event_the_run_tables_use_has_a_runtime_event()
    {
        var uses = Uses().ToList();
        var mapped = Ax25Session.SdlEventByType.Values.ToHashSet();
        var events = uses.Where(u => u.Event is not null).Select(u => u.Event!.Value).Distinct().ToList();

        var unmapped = events.Where(e => !mapped.Contains(e)).ToList();

        var gaps = unmapped.Where(e => !UnmappedEventsAllowed.Contains(e)).ToList();
        gaps.Should().BeEmpty(string.Join(Environment.NewLine,
            gaps.Select(e => $"Ax25Event.{e} has no runtime event; used by {Users(uses, u => u.Event == e)}")));

        var stale = UnmappedEventsAllowed.Where(e => !unmapped.Contains(e)).ToList();
        stale.Should().BeEmpty("an event that now has a runtime event comes off the allow-list: " + string.Join(", ", stale));
    }
}
