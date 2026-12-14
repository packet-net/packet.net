using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Xunit;
using Ax25Event = Packet.Ax25.Session.Ax25Event;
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
    private sealed record Use(Ax25ActionVerb? Verb, Ax25Guard? Guard, SdlEvent? Event, string Where);

    private static readonly (string State, IReadOnlyList<TransitionSpec> Arms, IReadOnlyList<SdlEvent> Saves)[] RunStates =
    {
        ("Disconnected", DataLink_Disconnected.Transitions, DataLink_Disconnected.Saves),
        ("AwaitingConnection", DataLink_AwaitingConnection.Transitions, DataLink_AwaitingConnection.Saves),
        ("AwaitingV22Connection", DataLink_AwaitingV22Connection.Transitions, DataLink_AwaitingV22Connection.Saves),
        ("Connected", DataLink_Connected.Transitions, DataLink_Connected.Saves),
        ("AwaitingRelease", DataLink_AwaitingRelease.Transitions, DataLink_AwaitingRelease.Saves),
        ("TimerRecovery", DataLink_TimerRecovery.Transitions, DataLink_TimerRecovery.Saves),
        ("Ready", ManagementDataLink_Ready.Transitions, ManagementDataLink_Ready.Saves),
        ("Negotiating", ManagementDataLink_Negotiating.Transitions, ManagementDataLink_Negotiating.Saves),
    };

    private static string Describe(GuardTerm[]? g) => g is null || g.Length == 0
        ? string.Empty
        : " | " + string.Join(" & ", g.Select(t => (t.Negate ? "!" : "") + t.Atom));

    private static IEnumerable<Use> Uses()
    {
        foreach (var (state, arms, saves) in RunStates)
        {
            foreach (var saved in saves)
            {
                yield return new Use(null, null, saved, $"saves in {state}");
            }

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

        unbound.Should().BeEmpty(string.Join(Environment.NewLine,
            unbound.Select(v => $"Ax25ActionVerb.{v} is not bound; used by {Users(uses, u => u.Verb == v)}")));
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

        var gaps = events.Where(e => !mapped.Contains(e)).ToList();

        gaps.Should().BeEmpty(string.Join(Environment.NewLine,
            gaps.Select(e => $"Ax25Event.{e} has no runtime event; used by {Users(uses, u => u.Event == e)}")));
    }

    private static Ax25Event RuntimeEvent(SdlEvent on) => on switch
    {
        SdlEvent.DLDISCONNECTRequest => new DlDisconnectRequest(),
        SdlEvent.MDLNEGOTIATERequest => new MdlNegotiateRequest(),
        SdlEvent.XIDCommandReceived => new XidCommandReceived(Ax25Frame.Xid(
            new Packet.Core.Callsign("N0AAA", 1),
            new Packet.Core.Callsign("N0BBB", 1),
            ReadOnlySpan<byte>.Empty,
            isCommand: true,
            pollFinal: true)),
        _ => throw new InvalidOperationException(
            $"no runtime event factory for saved input Ax25Event.{on}; add one so the table-surface test covers its save"),
    };

    /// <summary>
    /// Every saved input the run tables list is in the production save surface and is actually
    /// held by <see cref="Ax25Session"/> rather than dispatched, dropped unhandled or sent to a
    /// catch-all. Runs under StrictlyFaithful so the #132 quirk, which deliberately answers an
    /// XID command received while negotiating, does not mask the table's Negotiating save list.
    /// </summary>
    [Fact]
    public void Every_saved_input_in_the_run_tables_is_held_by_the_session()
    {
        foreach (var (state, arms, saves) in RunStates)
        {
            Ax25TableSurface.SavesByState.Should().ContainKey(state,
                $"the production table surface must carry the save list of run state {state}");
            Ax25TableSurface.SavesByState[state].Should().Equal(saves,
                $"the production table surface must match the generated save list of {state}");

            foreach (var on in saves)
            {
                var (ctx, scheduler) = Rig();
                using (scheduler)
                {
                    ctx.Quirks = Ax25SessionQuirks.StrictlyFaithful;
                    var dispatcher = new ActionDispatcher(_ => { }, _ => { });
                    var guards = new GuardEvaluator(Ax25SessionBindings.CreateDefault(ctx, scheduler));
                    var unhandled = new List<Ax25Event>();
                    var fired = new List<TransitionSpec>();
                    var session = new Ax25Session(
                        ctx, scheduler, dispatcher, guards,
                        transitionsByState: new Dictionary<string, IReadOnlyList<TransitionSpec>> { [state] = arms },
                        initialState: state,
                        onUnhandledEvent: unhandled.Add);
                    session.TransitionFired += (_, t) => fired.Add(t);

                    var evt = RuntimeEvent(on);
                    session.PostEvent(evt);

                    session.CurrentState.Should().Be(state,
                        "a saved input changes nothing in the state that saves it");
                    unhandled.Should().BeEmpty($"{state} saves Ax25Event.{on}; it must not reach the unhandled path");
                    fired.Should().BeEmpty($"{state} saves Ax25Event.{on}; no arm may run for it");
                    session.HeldInputs.Should().ContainSingle(
                        $"{state} saves Ax25Event.{on}; it must be in the held-input queue")
                        .Which.Should().BeSameAs(evt);
                }
            }
        }
    }
}
