using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Kiss;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// The node-level sameness proof for a kiss-tcp port behind the host interface. One fixed stack script (connect, a payload each way with the first
/// I frame lost so that T1 runs out and it is repeated, disconnect) is run twice over a real loopback socket: with the chain the node built before
/// (<see cref="KissTcpClient"/> under <see cref="ReconnectingKissModem"/> and, with ackMode, the real <see cref="PacingKissModem"/>) and with the
/// chain the factory builds now (<see cref="KissModemPort"/> in the same place). What each side writes to its TNC, with the fake clock's time at
/// each write, must match.
/// </summary>
public sealed class KissTcpPortSamenessTests
{
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);
    private static readonly Callsign CallA = new("M0AAA", 1);
    private static readonly Callsign CallB = new("M0BBB", 2);

    [Fact]
    public async Task Default_shape_writes_the_same_bytes_at_the_same_times()
    {
        Run before = await RunScriptAsync(viaPort: false, ackMode: false, t1FromTxComplete: false);
        Run after = await RunScriptAsync(viaPort: true, ackMode: false, t1FromTxComplete: false);

        before.A.Should().Contain(w => w.Dropped, "the script loses a frame, so T1 ran out");
        before.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data);
        Show(after.A).Should().Equal(Show(before.A));
        Show(after.B).Should().Equal(Show(before.B));
        after.Counts[0].Should().Be(before.Counts[0], "nothing is repeated before the write-based deadline, on either path");
        before.Counts[1].Should().BeGreaterThan(before.Counts[0], "T1 runs from the write: the lost frame is repeated between 2.9 s and 3.5 s");
        after.Counts[1].Should().BeGreaterThan(after.Counts[0]);
    }

    [Fact]
    public async Task Ackmode_shape_writes_the_same_bytes_at_the_same_times()
    {
        Run before = await RunScriptAsync(viaPort: false, ackMode: true, t1FromTxComplete: false);
        Run after = await RunScriptAsync(viaPort: true, ackMode: true, t1FromTxComplete: false);

        before.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.AckMode, "the pacing wrapper sends every frame in ACKMODE");
        Show(after.A).Should().Equal(Show(before.A));
        Show(after.B).Should().Equal(Show(before.B));
        after.Counts[0].Should().Be(before.Counts[0], "nothing is repeated before the write-based deadline, on either path");
        before.Counts[1].Should().BeGreaterThan(before.Counts[0], "T1 runs from the write: the lost frame is repeated between 2.9 s and 3.5 s");
        after.Counts[1].Should().BeGreaterThan(after.Counts[0]);
    }

    [Fact]
    public async Task T1_from_tx_complete_alone_writes_the_same_frames_at_the_same_times_in_ackmode_framing()
    {
        Run before = await RunScriptAsync(viaPort: false, ackMode: false, t1FromTxComplete: true, holdEchoes: true, expectRepeatBy35: false);
        Run after = await RunScriptAsync(viaPort: true, ackMode: false, t1FromTxComplete: true, holdEchoes: true, expectRepeatBy35: false);

        // Accepted difference 1, named literally: every frame goes in ACKMODE framing; the node's old chain does so only for the frames that arm T1.
        after.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.AckMode);
        after.B.Should().OnlyContain(w => w.Frame.Command == KissCommand.AckMode);
        KissCommand[] beforeCommands = [.. before.A.Concat(before.B).Select(w => w.Frame.Command).Distinct()];
        beforeCommands.Should().Contain(KissCommand.Data).And.Contain(KissCommand.AckMode);

        // Apart from that, the same AX.25 frames at the same times.
        ShowAx25(after.A).Should().Equal(ShowAx25(before.A));
        ShowAx25(after.B).Should().Equal(ShowAx25(before.B));

        // The echo of the lost frame arrives a second after its write, so T1 from the echo (4 s) is told apart from T1 from the write (3 s):
        // nothing is repeated by 3.5 s, on both paths.
        after.Counts.Should().Equal(before.Counts);
        before.Counts[1].Should().Be(before.Counts[0], "T1 runs from the echo: nothing is repeated by 3.5 s");
    }

    [Fact]
    public async Task A_frame_repeated_while_its_first_copy_waits_for_an_echo_is_written_once_by_the_port_and_twice_before()
    {
        // Accepted difference 2, named literally: with ACKMODE framing for every frame the port does not write a frame again while its first copy is outstanding.
        byte[] frame = UiFrame();

        var time = new FakeTimeProvider();
        await using (var relay = new LoopbackKissRelay(time, echoAckMode: false))
        {
            using var idleB = new System.Net.Sockets.TcpClient();
            await idleB.ConnectAsync(System.Net.IPAddress.Loopback, relay.PortOf(1));
            await using NodeStation before = await NodeStation.OpenAsync(relay.PortOf(0), CallA, viaPort: false, ackMode: false, t1FromTxComplete: true, time);
            await before.Stack.SendAsync(frame);
            await before.Stack.SendAsync(frame);
            await relay.WaitForAsync(w => w.Count(x => x.Side == 0) >= 2);
            relay.WrittenBy(0).Should().HaveCount(2);
        }

        time = new FakeTimeProvider();
        await using (var relay = new LoopbackKissRelay(time, echoAckMode: false))
        {
            using var idleB = new System.Net.Sockets.TcpClient();
            await idleB.ConnectAsync(System.Net.IPAddress.Loopback, relay.PortOf(1));
            await using NodeStation after = await NodeStation.OpenAsync(relay.PortOf(0), CallA, viaPort: true, ackMode: false, t1FromTxComplete: true, time);
            await after.Stack.SendAsync(frame);
            await after.Stack.SendAsync(frame);
            await after.Stack.SendAsync(UiFrame(info: 0x22));
            await relay.WaitForAsync(w => w.Count(x => x.Side == 0) >= 2);

            // The second write is the different frame: the repeat of the first was not written.
            relay.WrittenBy(0).Take(2).Select(w => Convert.ToHexString(w.Ax25))
                .Should().Equal(Convert.ToHexString(frame), Convert.ToHexString(UiFrame(info: 0x22)));
        }
    }

    private static List<string> Show(IReadOnlyList<Entry> writes)
        => [.. writes.Select(w => $"{w.At:O} {w.Frame.Command} {Convert.ToHexString(w.Frame.Payload)} dropped={w.Dropped}")];

    private static List<string> ShowAx25(IReadOnlyList<Entry> writes)
        => [.. writes.Select(w => $"{w.At:O} {Convert.ToHexString(w.Ax25)} dropped={w.Dropped}")];

    private static byte[] UiFrame(byte info = 0x11)
    {
        var bytes = new List<byte>();
        AddAddress(bytes, "M0BBB", 2, last: false);
        AddAddress(bytes, "M0AAA", 1, last: true);
        bytes.Add(0x03);
        bytes.Add(0xF0);
        bytes.Add(info);
        return [.. bytes];
    }

    private static void AddAddress(List<byte> bytes, string call, int ssid, bool last)
    {
        foreach (char c in call.PadRight(6))
        {
            bytes.Add((byte)(c << 1));
        }

        bytes.Add((byte)(0x60 | (ssid << 1) | (last ? 1 : 0)));
    }

    private sealed record Entry(DateTimeOffset At, KissFrame Frame, byte[] Ax25, bool Dropped);

    private sealed record Run(IReadOnlyList<Entry> A, IReadOnlyList<Entry> B, IReadOnlyList<int> Counts);

    // A bounded window before a negative check ("nothing more is written"). Nothing a healthy result waits on.
    private static Task NegativeWindowAsync() => Task.Delay(TimeSpan.FromMilliseconds(250));

    // The fake clock moves only when the script says so, and the stack runs on other threads: before each step, wait (on signals, not on time) until every data
    // frame the relay delivered has been taken and fully dealt with by the stack it was delivered to, so that the step is made against a settled stack.
    private static async Task QuiesceAsync(LoopbackKissRelay relay, NodeStation a, NodeStation b)
    {
        using var cts = new CancellationTokenSource(Backstop);
        while (true)
        {
            Task[] signals = [relay.NextChange(), a.Top.NextChange(), b.Top.NextChange()];
            if (a.Top.Consumed >= relay.DeliveredTo(0) && b.Top.Consumed >= relay.DeliveredTo(1))
            {
                return;
            }

            await Task.WhenAny(signals).WaitAsync(cts.Token);
        }
    }

    private static async Task<Run> RunScriptAsync(bool viaPort, bool ackMode, bool t1FromTxComplete, bool holdEchoes = false, bool expectRepeatBy35 = true)
    {
        var time = new FakeTimeProvider();
        var counts = new List<int>();
        await using var relay = new LoopbackKissRelay(time) { HoldEchoes = holdEchoes };
        int lost = 0;
        byte[]? lostFrame = null;
        relay.Drop = (side, frame) =>
        {
            byte[] ax25 = frame.Command == KissCommand.AckMode ? frame.Payload[2..] : frame.Payload;
            bool drop = side == 0 && ax25.Length > 14 && (ax25[14] & 0x01) == 0 && Interlocked.Exchange(ref lost, 1) == 0;
            if (drop)
            {
                lostFrame = ax25;
            }

            return drop;
        };

        await using NodeStation a = await NodeStation.OpenAsync(relay.PortOf(0), CallA, viaPort, ackMode, t1FromTxComplete, time);
        await using NodeStation b = await NodeStation.OpenAsync(relay.PortOf(1), CallB, viaPort, ackMode, t1FromTxComplete, time);

        var accepted = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Listener.SessionAccepted += (_, e) => accepted.TrySetResult(e.Session);
        await a.Listener.StartAsync();
        await b.Listener.StartAsync();

        using var cts = new CancellationTokenSource(Backstop);
        Ax25Session sessionA = await a.Listener.ConnectAsync(CallB, CallA, extended: false, preConnectXidNegotiatesSrej: false, cts.Token);
        Ax25Session sessionB = await accepted.Task.WaitAsync(cts.Token);

        var gotB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sessionB.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDataIndication)
            {
                gotB.TrySetResult();
            }
        };
        sessionA.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDataIndication)
            {
                gotA.TrySetResult();
            }

            if (sig is DataLinkDisconnectConfirm or DataLinkDisconnectIndication)
            {
                closedA.TrySetResult();
            }
        };

        sessionA.PostEvent(new DlDataRequest(new byte[] { 1, 2, 3, 4, 5 }));
        await relay.WaitForAsync(w => w.Any(x => x.Dropped));

        // The lost I frame was written at the start. One second later its echo (if held) arrives. T1 (3 s) runs from the write, or from the echo
        // when the stack follows completions. Look at the writes just before and after the write-based deadline, then let the later one pass.
        time.Advance(TimeSpan.FromSeconds(1));
        if (holdEchoes)
        {
            int[] released = await relay.ReleaseEchoesAsync();
            await a.WaitForCompletionsAsync(released[0]);
            await b.WaitForCompletionsAsync(released[1]);

            // The stack re-arms T1 from each completion in a continuation the test cannot see. The checks that follow are negative ("nothing is repeated by 3.5 s"),
            // so they get a bounded window here to let the re-arm land before the clock moves on; no positive check waits on it.
            await NegativeWindowAsync();
        }

        // Nothing is repeated before the write-based deadline (3 s): a negative check, so it has a bounded window.
        await QuiesceAsync(relay, a, b);
        time.Advance(TimeSpan.FromSeconds(1.9));
        await NegativeWindowAsync();
        counts.Add(relay.WrittenBy(0).Count);

        // Up to 3.5 s: with T1 from the write the lost frame is repeated (a positive check, waited for on the relay's signal);
        // with T1 from the echo (4 s) nothing is (a negative check, settled).
        time.Advance(TimeSpan.FromSeconds(0.6));
        if (expectRepeatBy35)
        {
            await relay.WaitForAsync(w => w.Any(x => x.Side == 0 && !x.Dropped && x.Ax25.AsSpan().SequenceEqual(lostFrame)));
        }
        else
        {
            await NegativeWindowAsync();
        }

        counts.Add(relay.WrittenBy(0).Count);

        await QuiesceAsync(relay, a, b);
        time.Advance(TimeSpan.FromSeconds(0.5));

        await gotB.Task.WaitAsync(cts.Token);
        sessionB.PostEvent(new DlDataRequest(new byte[] { 9, 8, 7 }));
        await gotA.Task.WaitAsync(cts.Token);
        sessionA.PostEvent(new DlDisconnectRequest());
        await closedA.Task.WaitAsync(cts.Token);

        // The time of each frame is the time the stack handed it over (what T1 and the other timers decided); what was written, and in which order, is the relay's.
        await relay.WaitForAsync(w => w.Count(x => x.Side == 0) == a.Top.HandOffs.Count && w.Count(x => x.Side == 1) == b.Top.HandOffs.Count);
        return new Run(Entries(relay.WrittenBy(0), a.Top.HandOffs), Entries(relay.WrittenBy(1), b.Top.HandOffs), counts);
    }

    private static List<Entry> Entries(IReadOnlyList<LoopbackKissRelay.Written> written, IReadOnlyList<DateTimeOffset> handedOver)
        => [.. written.Select((w, i) => new Entry(handedOver[i], w.Frame, w.Ax25, w.Dropped))];

    /// <summary>One node port's chain over a loopback socket, built as the supervisor builds it, with the listener on top.</summary>
    private sealed class NodeStation : IAsyncDisposable
    {
        private readonly CountingTransport top;

        private NodeStation(Callsign call, CountingTransport top, FakeTimeProvider time, bool t1FromTxComplete)
        {
            this.top = top;
            Listener = new Ax25Listener(
                top,
                new Ax25ListenerOptions { MyCall = call, T1V = TimeSpan.FromSeconds(3), RestartT1OnTxComplete = t1FromTxComplete },
                time);
        }

        public Ax25Listener Listener { get; }

        internal CountingTransport Stack => top;

        internal CountingTransport Top => top;

        public static async Task<NodeStation> OpenAsync(int tcpPort, Callsign call, bool viaPort, bool ackMode, bool t1FromTxComplete, FakeTimeProvider time)
        {
            IAx25Transport initial;
            if (viaPort)
            {
                initial = await TransportFactory.Instance.CreateAsync(
                    new KissTcpTransport { Host = "127.0.0.1", Port = tcpPort },
                    new TransportOpenContext(call.Base, Path.GetTempPath(), ackMode, t1FromTxComplete),
                    time);
            }
            else
            {
                initial = await KissTcpClient.ConnectAsync("127.0.0.1", tcpPort, KissTcpClient.DefaultReadIdleTimeout, time);
            }

            var reconnecting = new ReconnectingKissModem(
                initial,
                _ => throw new IOException("no re-dial expected"),
                "kiss-tcp:test",
                NullLogger.Instance,
                time);
            ITxCompletionTransport chain = ackMode
                ? new PacingKissModem(reconnecting, PacingKissModem.DefaultPacingTimeout, null, time)
                : reconnecting;
            // Completions are counted where the TNC's echo is taken: the driver's completed sends on the old chain, the modem's Transmitted on the new one.
            var counting = new CountingTransport(chain, countsItself: initial is not KissModemPort, time);
            if (initial is KissModemPort port)
            {
                port.Modem.Transmitted += _ => counting.Increment();
            }

            return new NodeStation(call, counting, time, t1FromTxComplete);
        }

        public Task WaitForCompletionsAsync(int count) => top.AtLeastAsync(count);

        public async ValueTask DisposeAsync()
        {
            await Listener.DisposeAsync();
            await top.DisposeAsync();
        }
    }

    /// <summary>Counts the completions the stack was handed; forwards everything else.</summary>
    internal sealed class CountingTransport(ITxCompletionTransport inner, bool countsItself, TimeProvider time) : ITxCompletionTransport
    {
        private readonly object gate = new();
        private readonly List<DateTimeOffset> handOffs = [];
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int consumed;

        /// <summary>The fake-clock time of each frame the stack handed over, in order.</summary>
        public IReadOnlyList<DateTimeOffset> HandOffs
        {
            get
            {
                lock (gate)
                {
                    return [.. handOffs];
                }
            }
        }

        /// <summary>How many received frames the stack has taken and finished with (it has come back for the next).</summary>
        public int Consumed => Volatile.Read(ref consumed);

        public Task NextChange()
        {
            lock (gate)
            {
                return changed.Task;
            }
        }

        private void Pulse()
        {
            TaskCompletionSource old;
            lock (gate)
            {
                old = changed;
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            old.TrySetResult();
        }

        private void HandedOver()
        {
            lock (gate)
            {
                handOffs.Add(time.GetUtcNow());
            }

            Pulse();
        }

        private readonly List<(int Target, TaskCompletionSource Done)> waiters = [];
        private int count;

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            HandedOver();
            return inner.SendAsync(ax25, cancellationToken);
        }

        public async Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            HandedOver();
            TxCompletion done = await inner.SendAwaitingCompletionAsync(ax25, timeout, cancellationToken).ConfigureAwait(false);
            if (countsItself)
            {
                Increment();
            }

            return done;
        }

        public void Increment()
        {
            lock (gate)
            {
                count++;
                foreach ((int target, TaskCompletionSource waiter) in waiters.Where(w => w.Target <= count).ToList())
                {
                    waiter.TrySetResult();
                    waiters.Remove((target, waiter));
                }
            }
        }

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (Ax25InboundFrame frame in inner.ReceiveAsync(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return frame;

                // The stack has come back for the next: it has finished with this one, its whole reaction included.
                Interlocked.Increment(ref consumed);
                Pulse();
            }
        }

        public Task AtLeastAsync(int target)
        {
            lock (gate)
            {
                if (count >= target)
                {
                    return Task.CompletedTask;
                }

                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((target, done));
                return done.Task.WaitAsync(Backstop);
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
