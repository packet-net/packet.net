using System.Collections.Concurrent;
using Packet.Node.Core.Tuning;
using Packet.Tune.Core;

namespace Packet.Node.Tests.Tuning;

/// <summary>
/// The node-side TXDELAY-minimisation session wrapper (<see cref="TxDelayMinPortSession"/>): the
/// sweep steps project into the same <see cref="Packet.Node.Core.Api.TuningEvent"/> feed the
/// deviation sessions use, an <c>ended</c> carries the recommendation, an apply persists only when
/// verified - and, above all, the port-restore callback fires <b>exactly once on every exit path</b>.
/// Driven over an in-memory link pair against the real <see cref="TxDelayMinResponder"/> meter loop
/// plus a fake station, so the wire protocol runs end to end with no hardware.
/// </summary>
[Trait("Category", "Node")]
public sealed class TxDelayMinPortSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static TxDelayMinOptions FastOptions(int start = 500, int step = 40, int min = 20) => new()
    {
        StartTxDelayMs = start,
        StepMs = step,
        MinTxDelayMs = min,
        ProbesPerStep = 5,
        ConfirmTimeout = TimeSpan.FromSeconds(5),
        ReportTimeout = TimeSpan.FromSeconds(5),
        PreKeyDelay = TimeSpan.Zero,
        ArrivalGrace = TimeSpan.Zero,
        MeterIdleTimeout = TimeSpan.FromSeconds(30),
    };

    [Fact]
    public async Task Sweep_coordinator_streams_steps_ends_with_a_recommendation_and_restores_once()
    {
        var ether = new FakeEther { DecodedAt = ms => ms >= 300 ? 5 : 2 };
        var (nodeLink, peerLink) = InMemoryTuningLink.CreatePair();
        var options = FastOptions();

        var restore = new RestoreProbe();
        var coordinatorStation = new FakeStation(ether);
        var session = new TxDelayMinPortSession(
            "s1", "vhf-1", "12345678", TxDelayMinMode.SweepCoordinator, nodeLink, coordinatorStation, options,
            restore: restore.OnRestoreAsync);

        var peerRun = RunMeter(peerLink, new FakeStation(ether), options, out var meterCts);
        var sub = session.Subscribe(out var reader);
        session.Start();

        var events = await CollectAsync(reader);
        (await peerRun.WaitAsync(Timeout)).Should().Be(0);
        sub.Dispose();
        await restore.Restored.WaitAsync(Timeout);

        events[0].Kind.Should().Be("armed");
        var rounds = events.Where(e => e.Kind == "round").ToList();
        rounds.Select(r => r.TxDelayMs).Should().Equal(500, 460, 420, 380, 340, 300, 260);
        rounds[0].Total.Should().Be(5);
        rounds.Last().Decoded.Should().Be(2, "the 260 ms step is the drop step");

        var ended = events.Last();
        ended.Kind.Should().Be("ended");
        ended.RecommendedTxDelayMs.Should().Be(380);
        restore.Count.Should().Be(1, "the port is restored exactly once");
        meterCts.Dispose();
    }

    [Fact]
    public async Task A_verified_apply_persists_and_a_missing_persist_hook_leaves_it_transient()
    {
        var ether = new FakeEther { DecodedAt = ms => ms >= 300 ? 5 : 0 };
        var (nodeLink, peerLink) = InMemoryTuningLink.CreatePair();
        var options = FastOptions();

        int? persisted = null;
        var session = new TxDelayMinPortSession(
            "s2", "vhf-1", "12345678", TxDelayMinMode.Apply, nodeLink, new FakeStation(ether), options,
            restore: _ => ValueTask.CompletedTask,
            applyTxDelayMs: 380,
            persist: (ms, _) => { persisted = ms; return Task.FromResult(true); });

        var peerRun = RunMeter(peerLink, new FakeStation(ether), options, out var meterCts);
        var sub = session.Subscribe(out var reader);
        session.Start();

        var events = await CollectAsync(reader);
        (await peerRun.WaitAsync(Timeout)).Should().Be(0);
        sub.Dispose();

        persisted.Should().Be(380, "a verified apply persists the value");
        var ended = events.Last();
        ended.Kind.Should().Be("ended");
        ended.Note.Should().Contain("persisted to the port's KISS params");
        meterCts.Dispose();
    }

    [Fact]
    public async Task A_failed_apply_verify_does_not_persist_and_restores()
    {
        var ether = new FakeEther { DecodedAt = ms => ms >= 500 ? 5 : 1 };   // 380 will not verify
        var (nodeLink, peerLink) = InMemoryTuningLink.CreatePair();
        var options = FastOptions();

        int persistCalls = 0;
        var restore = new RestoreProbe();
        var session = new TxDelayMinPortSession(
            "s3", "vhf-1", "12345678", TxDelayMinMode.Apply, nodeLink, new FakeStation(ether), options,
            restore: restore.OnRestoreAsync,
            applyTxDelayMs: 380,
            persist: (_, _) => { Interlocked.Increment(ref persistCalls); return Task.FromResult(true); });

        var peerRun = RunMeter(peerLink, new FakeStation(ether), options, out var meterCts);
        var sub = session.Subscribe(out var reader);
        session.Start();

        var events = await CollectAsync(reader);
        (await peerRun.WaitAsync(Timeout)).Should().Be(0);
        sub.Dispose();
        await restore.Restored.WaitAsync(Timeout);

        persistCalls.Should().Be(0, "a failed verify never persists");
        events.Last().Kind.Should().Be("error");
        restore.Count.Should().Be(1, "the port is restored exactly once");
        meterCts.Dispose();
    }

    [Fact]
    public async Task The_event_stream_does_not_end_until_the_port_is_restored()
    {
        var restoreEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRestore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int restores = 0;
        async ValueTask Restore(CancellationToken _)
        {
            Interlocked.Increment(ref restores);
            restoreEntered.TrySetResult();
            await allowRestore.Task.ConfigureAwait(false);
        }

        var (nodeLink, _) = InMemoryTuningLink.CreatePair();
        var session = new TxDelayMinPortSession(
            "s5", "vhf-1", "12345678", TxDelayMinMode.Meter, nodeLink, new FakeStation(new FakeEther()),
            FastOptions(), restore: Restore);

        var sub = session.Subscribe(out var reader);
        session.Start();
        ValueTask stopping = default;
        try
        {
            stopping = session.StopAsync();
            await restoreEntered.Task.WaitAsync(Timeout);
            var events = new List<Packet.Node.Core.Api.TuningEvent>();
            while (reader.TryRead(out var e))
            {
                events.Add(e);
            }
            events[^1].Kind.Should().Be("ended");
            reader.Completion.IsCompleted.Should().BeFalse(
                "the event stream must not end while the port restore is still running");

            var lateSub = session.Subscribe(out var lateReader);
            using (lateSub)
            {
                var replayed = new List<Packet.Node.Core.Api.TuningEvent>();
                while (lateReader.TryRead(out var e))
                {
                    replayed.Add(e);
                }
                replayed.Should().ContainSingle(e => e.Kind == "ended");
                lateReader.Completion.IsCompleted.Should().BeFalse(
                    "a subscriber joining during the restore must wait for the restore too");
                restores.Should().Be(1);
            }

            allowRestore.TrySetResult();
            await reader.Completion.WaitAsync(Timeout);
            restores.Should().Be(1, "the port is restored exactly once");
            await stopping.AsTask().WaitAsync(Timeout);
        }
        finally
        {
            allowRestore.TrySetResult();
            sub.Dispose();
        }
    }

    [Fact]
    public async Task Stopping_a_meter_session_restores_the_port_once()
    {
        var ether = new FakeEther();
        var (nodeLink, peerLink) = InMemoryTuningLink.CreatePair();
        _ = peerLink;
        var options = FastOptions();

        var restore = new RestoreProbe();
        var session = new TxDelayMinPortSession(
            "s4", "vhf-1", "12345678", TxDelayMinMode.Meter, nodeLink, new FakeStation(ether), options,
            restore: restore.OnRestoreAsync);
        session.Start();

        await session.StopAsync();
        await restore.Restored.WaitAsync(Timeout);
        restore.Count.Should().Be(1, "the port is restored exactly once");
    }

    private static Task<int> RunMeter(
        InMemoryTuningLink link, FakeStation station, TxDelayMinOptions options, out CancellationTokenSource cts)
    {
        var responder = new TxDelayMinResponder(link, station, options);
        var meterCts = new CancellationTokenSource();
        cts = meterCts;
        return Task.Run(() => responder.RunAsync(meterCts.Token));
    }

    private static async Task<List<Packet.Node.Core.Api.TuningEvent>> CollectAsync(
        System.Threading.Channels.ChannelReader<Packet.Node.Core.Api.TuningEvent> reader)
    {
        var events = new List<Packet.Node.Core.Api.TuningEvent>();
        using var cts = new CancellationTokenSource(Timeout);
        try
        {
            await foreach (var e in reader.ReadAllAsync(cts.Token))
            {
                events.Add(e);
            }
        }
        catch (OperationCanceledException)
        {
        }
        return events;
    }

    /// <summary>
    /// Observes the session's port-restore callback so a test can <b>await</b> it instead of
    /// racing it. The session's teardown completes the event-stream subscribers FIRST and calls
    /// <c>restore</c> afterwards, so a counter read straight off the back of
    /// <see cref="CollectAsync"/> is inherently racy: it passed locally and failed on a loaded
    /// CI runner ("expected 1, found 0"), where the restore continuation had not been scheduled
    /// yet. <see cref="Restored"/> completes on the first restore; <see cref="Count"/> still
    /// proves "exactly once", so no assertion is weakened.
    /// </summary>
    private sealed class RestoreProbe
    {
        private readonly TaskCompletionSource restored =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int count;

        /// <summary>How many times the restore callback has run (the "exactly once" assertion).</summary>
        public int Count => Volatile.Read(ref count);

        /// <summary>Completes once the restore callback has run at least once.</summary>
        public Task Restored => restored.Task;

        /// <summary>The delegate to hand the session as its port-restore hook.</summary>
        public ValueTask OnRestoreAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            restored.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    // ─── shared fake rig (a trimmed twin of the Tune.Core protocol test's) ──────

    private sealed class FakeEther
    {
        private readonly object gate = new();
        private readonly Dictionary<int, FakeCounter> counters = [];
        private readonly Dictionary<int, (int Decoded, double? PreMs)> pending = [];

        public Func<int, int> DecodedAt { get; set; } = _ => 5;

        public int CoordinatorTxDelayMs { get; set; } = -1;

        public void Register(int tag, FakeCounter counter)
        {
            lock (gate)
            {
                counters[tag] = counter;
                if (pending.Remove(tag, out var d))
                {
                    counter.Deliver(d.Decoded, d.PreMs);
                }
            }
        }

        public void Propagate(int tag, int count)
        {
            int decoded = Math.Min(DecodedAt(CoordinatorTxDelayMs), count);
            double? pre = decoded > 0 ? CoordinatorTxDelayMs + 55.0 : null;
            lock (gate)
            {
                if (counters.TryGetValue(tag, out var counter))
                {
                    counter.Deliver(decoded, pre);
                }
                else
                {
                    pending[tag] = (decoded, pre);
                }
            }
        }
    }

    private sealed class FakeStation(FakeEther ether) : ITxDelayMinStation
    {
        public Task PinChannelAccessAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RestoreChannelAccessAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetTxDelayAsync(int txDelayMs, CancellationToken cancellationToken = default)
        {
            ether.CoordinatorTxDelayMs = txDelayMs;
            return Task.CompletedTask;
        }

        public Task<ModeProbeTxStats> TransmitProbesAsync(int stepTag, int count, CancellationToken cancellationToken = default)
        {
            ether.Propagate(stepTag, count);
            return Task.FromResult(new ModeProbeTxStats(count, count, 42.0));
        }

        public ITxDelayProbeCount BeginProbeCount(int stepTag)
        {
            var counter = new FakeCounter();
            ether.Register(stepTag, counter);
            return counter;
        }
    }

    private sealed class FakeCounter : ITxDelayProbeCount
    {
        private int count;
        private double? preMs;

        public int Count => Volatile.Read(ref count);

        public double? MedianPreDataCarrierMs => preMs;

        public void Deliver(int decoded, double? pre)
        {
            Interlocked.Add(ref count, decoded);
            preMs = pre;
        }

        public void Dispose()
        {
        }
    }
}
