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
    private static TableUse[] Uses => Ax25TableSurface.Uses.ToArray();

    private static string Users(IEnumerable<TableUse> uses, Func<TableUse, bool> pick)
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
        var uses = Uses;
        var verbs = uses.Where(u => u.Verb is not null).Select(u => u.Verb!.Value).Distinct().ToList();

        var unbound = verbs.Where(IsUnbound).ToList();

        unbound.Should().BeEmpty(string.Join(Environment.NewLine,
            unbound.Select(v => $"Ax25ActionVerb.{v} is not bound; used by {Users(uses, u => u.Verb == v)}")));
    }

    [Fact]
    public void Every_guard_the_run_tables_use_is_bound()
    {
        var uses = Uses;
        var atoms = uses.Where(u => u.Guard is not null).Select(u => u.Guard!.Value).Distinct().ToList();

        var gaps = atoms.Where(IsUnbound).ToList();

        gaps.Should().BeEmpty(string.Join(Environment.NewLine,
            gaps.Select(a => $"Ax25Guard.{a} is not bound; used by {Users(uses, u => u.Guard == a)}")));
    }

    [Fact]
    public void Every_event_the_run_tables_use_has_a_runtime_event()
    {
        var uses = Uses;
        var mapped = Ax25Session.SdlEventByType.Values.ToHashSet();
        var events = uses.Where(u => u.Event is not null).Select(u => u.Event!.Value).Distinct().ToList();

        var gaps = events.Where(e => !mapped.Contains(e)).ToList();

        gaps.Should().BeEmpty(string.Join(Environment.NewLine,
            gaps.Select(e => $"Ax25Event.{e} has no runtime event; used by {Users(uses, u => u.Event == e)}")));
    }

    private static IEnumerable<(Ax25ActionVerb Verb, string Where)> SubroutineCalls()
    {
        foreach (var state in Ax25TableSurface.RunStates)
        {
            foreach (var arm in state.Transitions)
            {
                foreach (var step in arm.Actions.Where(a => a.Kind == ActionKind.Subroutine))
                {
                    var where = $"{state.State} [{arm.OnLabel ?? arm.On.ToString()}{TableArm.DescribeGuard(arm.Guard)}]";
                    yield return (step.Verb, where);
                }
            }
        }

        foreach (var sub in Ax25TableSurface.DataLinkSubroutinesPage.Subroutines)
        {
            foreach (var path in sub.Paths)
            {
                foreach (var step in path.Actions.Where(a => a.Kind == ActionKind.Subroutine))
                {
                    yield return (step.Verb, $"subroutine {sub.Name} [{TableArm.DescribeGuard(path.Guard)}]");
                }
            }
        }
    }

    /// <summary>
    /// Every action step of kind Subroutine in the run tables either resolves through the
    /// generated DataLink_Subroutines registry (aliases included) or is one of the eighteen
    /// management data-link calls declared hand bound in Ax25TableSurface, each with the
    /// ax25spec issue that explains why. A new call with neither fails naming the verb, the arms
    /// that use it, and the error from the registry.
    /// </summary>
    [Fact]
    public void Every_subroutine_call_resolves_to_a_generated_subroutine_or_a_declared_hand_binding()
    {
        var calls = SubroutineCalls().ToList();
        var handBound = Ax25TableSurface.HandBoundSubroutines.ToDictionary(h => h.Verb);
        var gaps = new List<string>();

        foreach (var verb in calls.Select(c => c.Verb).Distinct())
        {
            if (handBound.ContainsKey(verb))
            {
                continue;
            }

            var (ctx, scheduler) = Rig();
            using (scheduler)
            {
                var dispatcher = new ActionDispatcher(_ => { }, _ => { }, subroutines: new DefaultSubroutineRegistry());
                try
                {
                    dispatcher.Execute(verb, ctx, scheduler);
                }
                catch (InvalidOperationException ex) when (ex is not SdlVerbNotBoundException)
                {
                    var where = string.Join("; ", calls.Where(c => c.Verb == verb).Select(c => c.Where).Distinct().Take(3));
                    gaps.Add($"Ax25ActionVerb.{verb} invokes no generated subroutine ({ex.Message}); used by {where}");
                }
                catch (SdlVerbNotBoundException)
                {
                    var where = string.Join("; ", calls.Where(c => c.Verb == verb).Select(c => c.Where).Distinct().Take(3));
                    gaps.Add($"Ax25ActionVerb.{verb} is not bound; used by {where}");
                }
                catch (Exception)
                {
                    // Bound and resolved: it exercised a generated/alias subroutine.
                }
            }
        }

        gaps.Should().BeEmpty(string.Join(Environment.NewLine, gaps));

        var declaredVerbs = handBound.Keys.ToHashSet();
        var usedSubroutineCalls = calls.Select(c => c.Verb).ToHashSet();
        declaredVerbs.Should().BeSubsetOf(usedSubroutineCalls,
            "every hand-bound subroutine declaration must still be used by a run table");
        Ax25TableSurface.HandBoundSubroutines.Should().OnlyContain(h =>
            h.SpecIssues.Count > 0 && !string.IsNullOrWhiteSpace(h.Reason),
            "every hand-bound subroutine must carry the ax25spec issue and reason it is bound by hand");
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
        foreach (var state in Ax25TableSurface.RunStates)
        {
            Ax25TableSurface.SavesByState.Should().ContainKey(state.State,
                $"the production table surface must carry the save list of run state {state.State}");
            Ax25TableSurface.SavesByState[state.State].Should().Equal(state.Saves,
                $"the production table surface must match the generated save list of {state.State}");

            foreach (var on in state.Saves)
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
                        transitionsByState: Ax25TableSurface.TransitionsByState,
                        initialState: state.State,
                        onUnhandledEvent: unhandled.Add);
                    session.TransitionFired += (_, t) => fired.Add(t);

                    var evt = RuntimeEvent(on);
                    session.PostEvent(evt);

                    session.CurrentState.Should().Be(state.State,
                        "a saved input changes nothing in the state that saves it");
                    unhandled.Should().BeEmpty($"{state.State} saves Ax25Event.{on}; it must not reach the unhandled path");
                    fired.Should().BeEmpty($"{state.State} saves Ax25Event.{on}; no arm may run for it");
                    session.HeldInputs.Should().ContainSingle(
                        $"{state.State} saves Ax25Event.{on}; it must be in the held-input queue")
                        .Which.Should().BeSameAs(evt);
                }
            }
        }
    }
}
