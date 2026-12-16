using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using M0LTE.OfdmFm.Hosting;
using Packet.Ax25;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.ModemHost;
using LinkPathState = Packet.ModemHost.LinkPathState;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>
/// The per-link tuning extracted from the tool: a link is identified by its local and remote address, so two sessions to one peer from different local calls keep their own window, timer and applied line,
/// and the methods a handler may use answer from the tuning's own state rather than calling the modem.
/// </summary>
public class OfdmFmLinkTuningTests
{
    private static readonly LinkAddress Peer = LinkAddress.FromAscii("M0XYZ-1");
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public void A_burst_or_link_state_for_everyone_is_ignored_rather_than_thrown_on()
    {
        // A UI frame to everyone (a beacon, NODES) is Transmitted with Address Everyone, which has no
        // key. Thrown inside the modem's lock, that took the hosting process down (#1047).
        var modem = new FakePacketModem();
        using var tuning = new OfdmFmLinkTuning(modem);
        var burst = new TransmittedEvent(new HostTag(1), LinkAddress.Everyone, 1, 0, 250, 1.7, 30, 1.6, 3.9);
        var state = new LinkStateEvent(LinkAddress.Everyone, false, null, null, null, 0, default, 0, false, 0, null, null, null);

        Action transmitted = () => modem.RaiseTransmitted(burst);
        Action linkState = () => modem.RaiseLinkState(state);

        transmitted.Should().NotThrow();
        linkState.Should().NotThrow();
        tuning.LinkStateFor("M0XYZ-1").Should().BeNull();
    }

    [Fact]
    public async Task Two_sessions_to_one_peer_from_different_locals_are_tuned_independently()
    {
        var modem = new FakePacketModem();
        modem.SetIdentity("G4ABC");
        using var tuning = new OfdmFmLinkTuning(modem);
        var applied = new List<(string Local, string Remote, Tuning Tuning)>();
        tuning.Applied += (local, remote, tuningApplied) => { lock (applied) { applied.Add((local, remote, tuningApplied)); } };

        var attached = new List<Ax25Session>();
        using var stop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = session =>
            {
                lock (attached)
                {
                    attached.Add(session);
                }

                tuning.Attach(session);
            },
        }, new FakeTimeProvider());
        await listener.StartAsync();

        Task<Ax25Session> first = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);
        Task<Ax25Session> second = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-2"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);

        Ax25Session[] links;
        lock (attached)
        {
            links = [.. attached];
        }

        links.Should().HaveCount(2, "the two local calls are two cached sessions to the same peer");
        Ax25Session one = links[0];
        Ax25Session two = links[1];
        one.Context.Local.ToString().Should().Be("G4ABC-1");
        two.Context.Local.ToString().Should().Be("G4ABC-2");
        one.Context.Remote.ToString().Should().Be("M0XYZ-1");
        two.Context.Remote.ToString().Should().Be("M0XYZ-1");

        LinkStateEvent narrow = State(burstRoom: 1000);
        LinkStateEvent wide = State(burstRoom: 3000);
        tuning.Apply(one, narrow);
        tuning.Apply(two, wide);

        one.Context.K.Should().Be(3);
        two.Context.K.Should().Be(10);
        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(LinkTuner.Compute(narrow, OfdmFmLinkTuning.FrameBytes));
        tuning.TuningFor("G4ABC-2", "M0XYZ-1").Should().Be(LinkTuner.Compute(wide, OfdmFmLinkTuning.FrameBytes));

        // A link-state event is per peer, so it tunes every local session to that peer, not only the last one attached.
        LinkStateEvent middle = State(burstRoom: 2000);
        modem.RaiseLinkState(middle);
        one.Context.K.Should().Be(7, "the first local session is still linked and was retuned");
        two.Context.K.Should().Be(7);
        tuning.LinkStateFor("M0XYZ-1").Should().Be(middle);
        tuning.LinkStateFor("M9ZZZ-1").Should().BeNull("an unknown peer is answered from the tuning's own state, with no call into the modem");

        lock (applied)
        {
            applied.Should().HaveCount(4, "two applies and one link-state change for each of the two links");
            applied.Count(entry => entry.Tuning.K == 7).Should().Be(2);
            applied.Select(entry => entry.Local).Should().BeEquivalentTo(["G4ABC-1", "G4ABC-1", "G4ABC-2", "G4ABC-2"], "Applied names the local call that changed");
        }

        // A link that ends is not retuned and its applied line is raised again on a reconnect.
        tuning.Detach(one);
        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().BeNull();
        tuning.TuningFor("G4ABC-2", "M0XYZ-1").Should().Be(LinkTuner.Compute(middle, OfdmFmLinkTuning.FrameBytes));
        tuning.Attach(one);
        tuning.Apply(one, narrow);
        lock (applied)
        {
            applied.Should().HaveCount(5, "a reconnect raises Applied again, because Detach forgot the old tuning");
            applied[^1].Local.Should().Be("G4ABC-1");
            applied[^1].Remote.Should().Be("M0XYZ-1");
            applied[^1].Tuning.K.Should().Be(3);
        }

        // The expiry facts are the session's own retry count and limit and the peer's path state, for a host to format its own line.
        one.Context.RC = 2;
        T1ExpiryFacts facts = tuning.ExpiryFactsFor(one);
        facts.Retry.Should().Be(2);
        facts.Retries.Should().Be(one.Context.N2);
        facts.PathState.Should().Be(LinkPathState.Up);

        await stop.CancelAsync();
        foreach (Task<Ax25Session> dial in new[] { first, second })
        {
            try
            {
                await dial;
            }
            catch (OperationCanceledException)
            {
            }
        }

        tuning.Dispose();
        Action attach = () => tuning.Attach(one);
        attach.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_tuning_made_after_the_host_learned_a_peer_tunes_the_first_attach_from_that_state()
    {
        var modem = new FakePacketModem();
        LinkStateEvent known = State(burstRoom: 4000);
        modem.SnapshotResult = [known];
        using var tuning = new OfdmFmLinkTuning(modem);
        modem.SnapshotCalls.Should().Be(1);
        LinkStateEvent? seeded = tuning.LinkStateFor("M0XYZ-1");
        seeded.Should().NotBeNull("the constructor copies the modem's link list, and the modem knows this peer");
        seeded!.Value.Should().Be(known);
        Tuning expected = LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes);
        expected.K.Should().BeGreaterThan(1, "the seeded link is past first contact, so the tuning can be told from the first-contact one");

        Ax25Session? session = null;
        using var dialStop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = LinkTuner.FirstContactT1,
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = built =>
            {
                session = built;
                tuning.Attach(built);
            },
        }, new FakeTimeProvider());
        await listener.StartAsync();
        Task<Ax25Session> dial = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, dialStop.Token);

        session.Should().NotBeNull("the link was made and attached");
        tuning.Retune(session!);
        session!.Context.K.Should().Be(expected.K, "the first attach after construction sees the state the constructor seeded");
        session.Context.T1V.Should().Be(expected.T1V);

        await dialStop.CancelAsync();
        try
        {
            await dial;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task A_retune_that_read_an_older_state_does_not_put_it_back_over_a_newer_one()
    {
        // #1055: Retune read _latest outside the lock that serialises the apply. A newer state stored and applied between that read and the lock was then overwritten by the older K and T1, and the
        // link ran on the stale tuning until the next report. The retune is held after its read, by the tuning's own compute seam, while the newer state is stored and applied.
        var modem = new FakePacketModem();
        modem.SetIdentity("G4ABC");
        using var tuning = new OfdmFmLinkTuning(modem);

        LinkStateEvent older = State(burstRoom: 1000, replyWaitUpper: 0.9);
        LinkStateEvent newer = State(burstRoom: 3000, replyWaitUpper: 1.2);
        LinkTuner.Compute(older, OfdmFmLinkTuning.FrameBytes).K.Should().Be(3);
        LinkTuner.Compute(newer, OfdmFmLinkTuning.FrameBytes).K.Should().Be(10);
        LinkTuner.Compute(older, OfdmFmLinkTuning.FrameBytes).T1V.Should().NotBe(LinkTuner.Compute(newer, OfdmFmLinkTuning.FrameBytes).T1V, "the two states differ in the timer as well as the window");

        Ax25Session? session = null;
        using var stop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = built =>
            {
                session = built;
                tuning.Attach(built);
            },
        }, new FakeTimeProvider());
        await listener.StartAsync();
        Task<Ax25Session> dial = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);
        session.Should().NotBeNull("the link was made and attached");

        modem.RaiseLinkState(older);
        tuning.Retune(session!);
        session!.Context.K.Should().Be(LinkTuner.Compute(older, OfdmFmLinkTuning.FrameBytes).K, "the link starts on the state the modem last reported");

        using var read = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        tuning.TuningOverride = state =>
        {
            if (state is { } seen && seen.BurstRoom == older.BurstRoom)
            {
                read.Set();
                release.Wait();
            }

            return state is { } known ? LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes) : LinkTuner.Compute(new LinkView(false, null, null, 0, null), OfdmFmLinkTuning.FrameBytes);
        };

        // A thread of its own, not the pool: on a busy build machine a pool task can sit unstarted for seconds.
        var retune = new Thread(() => tuning.Retune(session!)) { IsBackground = true, Name = "held retune" };
        retune.Start();
        try
        {
            read.Wait(Guard).Should().BeTrue("the retune to read the older state");

            modem.RaiseLinkState(newer);
            session!.Context.K.Should().Be(LinkTuner.Compute(newer, OfdmFmLinkTuning.FrameBytes).K, "the newer state is applied while the retune is held");
        }
        finally
        {
            release.Set();
        }

        retune.Join(Guard).Should().BeTrue("the held retune to finish");

        session!.Context.K.Should().Be(LinkTuner.Compute(newer, OfdmFmLinkTuning.FrameBytes).K, "the retune wrote the newest state, not the one it had read");
        session.Context.T1V.Should().Be(LinkTuner.Compute(newer, OfdmFmLinkTuning.FrameBytes).T1V, "nor the older timer");
        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(LinkTuner.Compute(newer, OfdmFmLinkTuning.FrameBytes));

        await stop.CancelAsync();
        try
        {
            await dial;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task A_retune_overtaken_by_a_newer_state_leaves_TuningFor_and_the_last_Applied_line_on_the_newer_one()
    {
        // #1055: the check and set of _applied ran outside the lock. After a retune wrote an older state and a newer one was applied and announced, the retune's late publish left TuningFor and the last
        // Applied line on the older tuning. The record is now made under the same lock as the write, and Applied is raised outside it.
        var modem = new FakePacketModem();
        modem.SetIdentity("G4ABC");
        using var tuning = new OfdmFmLinkTuning(modem);
        var announced = new List<Tuning>();
        tuning.Applied += (_, _, applied) => { lock (announced) { announced.Add(applied); } };

        LinkStateEvent older = State(burstRoom: 1000, replyWaitUpper: 0.9);
        LinkStateEvent newer = State(burstRoom: 3000, replyWaitUpper: 1.2);
        Tuning newerTuning = LinkTuner.Compute(newer, OfdmFmLinkTuning.FrameBytes);

        // The modem already knows the older state, and no link is attached yet, so nothing is applied from it: the held retune is the first write.
        modem.RaiseLinkState(older);

        Ax25Session? session = null;
        using var stop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = built =>
            {
                session = built;
                tuning.Attach(built);
            },
        }, new FakeTimeProvider());
        await listener.StartAsync();
        Task<Ax25Session> dial = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);
        session.Should().NotBeNull("the link was made and attached");

        using var written = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        tuning.BetweenWriteAndApplied = applied =>
        {
            if (applied == LinkTuner.Compute(older, OfdmFmLinkTuning.FrameBytes))
            {
                written.Set();
                release.Wait();
            }
        };

        var retune = new Thread(() => tuning.Retune(session!)) { IsBackground = true, Name = "held retune" };
        retune.Start();
        try
        {
            written.Wait(Guard).Should().BeTrue("the retune to write the older state");
            modem.RaiseLinkState(newer);
            tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(newerTuning, "the newer state is recorded while the retune is held");
        }
        finally
        {
            release.Set();
        }

        retune.Join(Guard).Should().BeTrue("the held retune to finish");

        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(newerTuning, "the retune did not put the older tuning back in the record");
        lock (announced)
        {
            announced[^1].Should().Be(newerTuning, "the last Applied line names the tuning the link is on");
        }

        await stop.CancelAsync();
        try
        {
            await dial;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task A_link_state_with_a_longer_T1_after_a_shorter_burst_timer_takes_the_longer_figure()
    {
        var modem = new FakePacketModem();
        using var tuning = new OfdmFmLinkTuning(modem);
        Ax25Session? session = null;
        using var dialStop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = LinkTuner.FirstContactT1,
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = built =>
            {
                session = built;
                tuning.Attach(built);
            },
        }, new FakeTimeProvider());
        await listener.StartAsync();
        Task<Ax25Session> dial = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, dialStop.Token);
        session.Should().NotBeNull("the link was made and attached");

        // A fast link and a burst with a short reply wait: the burst's figure sets the timer.
        modem.RaiseLinkState(Known(backRate: 30_000, replyWait: 0.5));
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(1), Peer, 1, 3, 1200, 1.7, 30, 1.6, 0.2));
        TimeSpan perBurst = LinkTuner.Timer(0.2, 30_000, OfdmFmLinkTuning.FrameBytes);
        session!.Context.T1V.Should().Be(perBurst);

        // A slower state needs a longer timer than the burst's: the per-burst figure only ever
        // holds a timer up, so the longer one is taken.
        LinkStateEvent slow = Known(backRate: 900, replyWait: 6.0);
        LinkTuner.Compute(slow, OfdmFmLinkTuning.FrameBytes).T1V.Should().BeGreaterThan(perBurst);
        modem.RaiseLinkState(slow);
        session.Context.T1V.Should().Be(LinkTuner.Compute(slow, OfdmFmLinkTuning.FrameBytes).T1V);

        await dialStop.CancelAsync();
        try
        {
            await dial;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static LinkStateEvent Known(double backRate, double replyWait) =>
        new(Peer, true, 3, 1200.0, backRate, 200, LinkKnowledge.Report, 1.0, false, 4000, replyWait, replyWait, LinkPathState.Up);

    private static LinkStateEvent State(int burstRoom, double replyWaitUpper = 1.2) =>
        new(Peer, true, 3, 1200.0, 900.0, 200, default, 1.0, false, burstRoom, 0.9, replyWaitUpper, LinkPathState.Up);

    /// <summary>A transport with no air: the listener builds the sessions and its dials wait for a confirm that never comes.</summary>
    private sealed class SilentTransport : IAx25Transport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
