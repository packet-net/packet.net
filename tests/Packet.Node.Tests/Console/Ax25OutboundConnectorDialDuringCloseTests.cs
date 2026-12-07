using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Console;
using Packet.Node.Tests.Support;
using Xunit;

namespace Packet.Node.Tests.Console;

/// <summary>
/// packet.net#999: a dial to a peer within seconds of the previous link to it being closed was
/// refused as "Already connected". The previous link's owner has closed it, but the DISC waits
/// for the peer to acknowledge what was written (and, on a port whose transport has the link
/// advisor facet, for T1 to run again once the channel is quiet), and the dial waited for that
/// close but then read the link as still up, because the DISC was queued behind the transition
/// that finished the wait and had not yet been dispatched. The dial now waits for the DISC to be
/// taken, then for its release, then connects. Every test runs on a fake clock.
/// </summary>
[Trait("Category", "Node")]
public sealed class Ax25OutboundConnectorDialDuringCloseTests
{
    private static readonly Callsign NodeCall = new("M0LTE", 2);
    private static readonly Callsign PeerCall = new("M0LTE", 1);
    private static readonly TimeSpan T1V = TimeSpan.FromSeconds(1);

    // The transport the node end uses. With the facet, it also reports a busy level the test
    // sets and confirms every send at once; without, it is a plain transport.
    private sealed class NodeEnd : IAx25Transport
    {
        private readonly IAx25Transport inner;
        public NodeEnd(IAx25Transport inner) => this.inner = inner;
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
            => inner.SendAsync(ax25, cancellationToken);
        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default)
            => inner.ReceiveAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class AdvisedNodeEnd : ITxCompletionTransport, ILinkAdvisor
    {
        private readonly IAx25Transport inner;
        private volatile bool busy;
        public AdvisedNodeEnd(IAx25Transport inner) => this.inner = inner;
        public bool Busy => busy;
        public event Action? BusyChanged;
        public event Action<LinkBurstFinished>? BurstFinished { add { } remove { } }
        public event Action<LinkAdvice>? AdviceChanged { add { } remove { } }
        public LinkAdvice? AdviceFor(string peer) => null;
        public void SetBusy(bool value)
        {
            busy = value;
            BusyChanged?.Invoke();
        }
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
            => inner.SendAsync(ax25, cancellationToken);
        public async Task<TxCompletion> SendAwaitingCompletionAsync(
            ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            await inner.SendAsync(ax25, cancellationToken).ConfigureAwait(false);
            return new TxCompletion(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        }
        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default)
            => inner.ReceiveAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly List<byte[]> nodeSent = new();
        private int peerSilent;
        private int dropNextUa;

        public required FakeTimeProvider Time { get; init; }
        public required Ax25Listener Node { get; init; }
        public required Ax25Listener Peer { get; init; }
        public required Ax25Session NodeSession { get; init; }
        public required Ax25OutboundConnector Connector { get; init; }
        public AdvisedNodeEnd? Advisor { get; init; }

        /// <summary>While set, nothing the peer transmits is heard (the channel is slow).</summary>
        public bool PeerSilent
        {
            get => Volatile.Read(ref peerSilent) != 0;
            set => Volatile.Write(ref peerSilent, value ? 1 : 0);
        }

        /// <summary>Lose the next UA the peer transmits (and only that one).</summary>
        public void DropNextUa() => Volatile.Write(ref dropNextUa, 1);

        internal bool LosePeerFrame(ReadOnlyMemory<byte> bytes)
        {
            if (PeerSilent)
            {
                return true;
            }
            return Volatile.Read(ref dropNextUa) == 1
                && Ax25Frame.TryParse(bytes.Span, Ax25ParseOptions.Lenient, out var f) && f.FrameType == Ax25FrameType.Ua
                && Interlocked.Exchange(ref dropNextUa, 0) == 1;
        }

        public List<Ax25Frame> NodeFrames
        {
            get
            {
                lock (nodeSent)
                {
                    return nodeSent
                        .Select(b => Ax25Frame.TryParse(b, Ax25ParseOptions.Lenient, out var f) ? f : null)
                        .Where(f => f is not null).Select(f => f!).ToList();
                }
            }
        }

        public static async Task<Rig> ConnectAsync(bool withAdvisor)
        {
            var time = new FakeTimeProvider();
            var bus = new SharedRadioBus();
            var holder = new Rig[1];
            var nodeWire = bus.Attach();
            var peerWire = bus.Attach(loseOutbound: b => holder[0]?.LosePeerFrame(b) == true);

            IAx25Transport nodeTransport;
            AdvisedNodeEnd? advisor = null;
            if (withAdvisor)
            {
                advisor = new AdvisedNodeEnd(nodeWire);
                nodeTransport = advisor;
            }
            else
            {
                nodeTransport = new NodeEnd(nodeWire);
            }

            Ax25ListenerOptions Options(Callsign call) => new()
            {
                MyCall = call,
                T1V = T1V,
                T3 = TimeSpan.FromHours(1),
                N2 = 6,
                PreferExtendedConnect = false,
                PreConnectXidNegotiatesSrej = false,
            };
            var node = new Ax25Listener(nodeTransport, Options(NodeCall), time);
            // The peer has its own clock, which is never advanced: its delayed ack (T2) cannot fire, so
            // it answers only what it is asked (a poll), and the node's clock alone drives the test.
            var peer = new Ax25Listener(peerWire, Options(PeerCall), new FakeTimeProvider());
            node.FrameTraced += (_, e) =>
            {
                if (e.Direction == FrameDirection.Transmitted)
                {
                    lock (holder[0]?.nodeSent ?? new List<byte[]>())
                    {
                        holder[0]?.nodeSent.Add(e.Frame.ToBytes().ToArray());
                    }
                }
            };
            await node.StartAsync();
            await peer.StartAsync();
            peer.AcceptIncoming = true;

            var session = await node.ConnectAsync(PeerCall, NodeCall).WaitAsync(Wait.DefaultBudget);
            var rig = new Rig
            {
                Time = time,
                Node = node,
                Peer = peer,
                NodeSession = session,
                Advisor = advisor,
                Connector = new Ax25OutboundConnector("p1", node, timeProvider: time),
            };
            holder[0] = rig;
            return rig;
        }

        /// <summary>One T1V (and a little) on the fake clock. Called only while the pump is not
        /// held in the test's blocking handler, so a timer it fires cannot wait on the dispatch.</summary>
        public void AdvanceOneT1() => Time.Advance(TimeSpan.FromMilliseconds(1100));

        /// <summary>Let a task that is going to fail on the old code do so: yields, no wall clock.</summary>
        public static async Task GiveItAChanceAsync(Task task)
        {
            for (int i = 0; i < 2000 && !task.IsCompleted; i++)
            {
                await Task.Yield();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Node.DisposeAsync();
            await Peer.DisposeAsync();
        }
    }

    // The owner writes a line and closes, with the peer silent: the line is unacknowledged, so
    // the close is pending and the link stays up. A subscriber added after the close's own holds
    // the dispatch of the transition that completes the close, as a busy node does: the DISC is
    // then queued but not yet taken when the wait it ends is released.
    private static async Task<(ManualResetEventSlim Entered, ManualResetEventSlim Release)> CloseWithUnackedDataAsync(Rig rig)
    {
        rig.PeerSilent = true;
        var conn = new Ax25NodeConnection(rig.Node, rig.NodeSession, rig.Time);
        await conn.WriteAsync(Encoding.ASCII.GetBytes("last words\r"));
        await conn.DisposeAsync();
        rig.NodeSession.CurrentState.Should().Be("Connected", "the DISC waits for the peer's acknowledgement");
        // The write's I-frame goes out asynchronously: wait until it has, so it is lost, not acked.
        await Wait.ForAsync(() => rig.NodeFrames.Exists(f => f.FrameType == Ax25FrameType.I), "the I-frame is on the air");
        // And the peer has taken it, its acknowledgement lost (the peer is silent).
        await Wait.ForAsync(() => rig.Peer.ActiveSessions.Any(x => x.Context.VR == 1), "the peer received the I-frame");

        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        int armed = 1;
        rig.NodeSession.TransitionFired += (_, _) =>
        {
            if (Volatile.Read(ref armed) == 1 && rig.NodeSession.AllSentDataAcknowledged
                && Interlocked.Exchange(ref armed, 0) == 1)
            {
                entered.Set();
                release.Wait(Wait.DefaultBudget);
            }
        };
        return (entered, release);
    }

    private static int Count(Rig rig, params Ax25FrameType[] types)
        => rig.NodeFrames.Count(f => types.Contains(f.FrameType));

    public static TheoryData<bool> Facets => new() { false, true };

    [Theory]
    [MemberData(nameof(Facets))]
    public async Task A_dial_during_the_previous_links_close_waits_for_it_and_connects(bool withAdvisor)
    {
        await using var rig = await Rig.ConnectAsync(withAdvisor);
        var (entered, release) = await CloseWithUnackedDataAsync(rig);

        var dial = rig.Connector.ConnectAsync(PeerCall, CancellationToken.None);

        // The peer is heard again; the node's next poll draws the acknowledgement, which ends the
        // close and queues the DISC behind a transition that is still being dispatched.
        rig.PeerSilent = false;
        rig.AdvanceOneT1();
        await Wait.ForAsync(() => entered.IsSet, "the acknowledgement arrives");

        // The old code read the link as up here and refused. Give it the chance, then let go.
        await Rig.GiveItAChanceAsync(dial);
        dial.IsFaulted.Should().BeFalse("the dial is not refused while the link's DISC is being taken");
        release.Set();

        INodeConnection connection = null!;
        connection = await dial.WaitAsync(Wait.DefaultBudget);

        rig.NodeSession.CurrentState.Should().Be("Connected");
        var types = rig.NodeFrames.Select(f => f.FrameType).ToList();
        types.LastIndexOf(Ax25FrameType.Disc).Should().BeGreaterThan(-1, "the old link was closed with DISC");
        types.Skip(types.LastIndexOf(Ax25FrameType.Disc)).Should().Contain(t => t == Ax25FrameType.Sabm || t == Ax25FrameType.Sabme,
            "and the new link was dialled after it");
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_dial_during_a_close_held_by_a_busy_channel_connects_once_the_hold_ceiling_has_passed()
    {
        // Busy never clears (a third station's carrier): T1 is held, but only up to the hold
        // ceiling (4 x T1V), after which the poll goes out, so the close, and the dial behind
        // it, are bounded.
        await using var rig = await Rig.ConnectAsync(withAdvisor: true);
        rig.Advisor!.SetBusy(true);
        var (entered, release) = await CloseWithUnackedDataAsync(rig);
        var dial = rig.Connector.ConnectAsync(PeerCall, CancellationToken.None);

        rig.PeerSilent = false;
        rig.Time.Advance(TimeSpan.FromSeconds(3));
        entered.IsSet.Should().BeFalse("T1 is held while the channel is busy: " + string.Join(",", rig.NodeFrames.Select(f => f.FrameType.ToString())));

        // Past the ceiling (4 s) T1 runs again and polls. One step at a time, stopping at the poll:
        // the clock is never advanced once the reply is on its way to the blocking handler.
        await Wait.ForAsync(() =>
        {
            if (rig.NodeFrames.Exists(f => f.FrameType != Ax25FrameType.I))
            {
                return true;
            }
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            return false;
        }, "the poll goes out once the hold ceiling has passed");
        await Wait.ForAsync(() => entered.IsSet, "the hold ceiling passes and the poll is answered");
        release.Set();

        var connection = await dial.WaitAsync(Wait.DefaultBudget);
        rig.NodeSession.CurrentState.Should().Be("Connected");
        await connection.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Facets))]
    public async Task A_dial_while_the_DISC_is_unanswered_waits_for_the_release_and_connects(bool withAdvisor)
    {
        await using var rig = await Rig.ConnectAsync(withAdvisor);
        rig.Advisor?.SetBusy(true);
        rig.DropNextUa();

        // Nothing outstanding: the close sends DISC at once, and the peer's UA is lost.
        var conn = new Ax25NodeConnection(rig.Node, rig.NodeSession, rig.Time);
        await conn.DisposeAsync();
        await Wait.ForAsync(() => rig.NodeSession.CurrentState == "AwaitingRelease", "the node is releasing");

        var dial = rig.Connector.ConnectAsync(PeerCall, CancellationToken.None);
        rig.Advisor?.SetBusy(false);
        // One T1 expiry repeats the DISC once; the peer, which has already released, answers DM.
        rig.Time.Advance(TimeSpan.FromMilliseconds(1100));

        var connection = await dial.WaitAsync(Wait.DefaultBudget);
        rig.NodeSession.CurrentState.Should().Be("Connected");
        await connection.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Facets))]
    public async Task The_connect_command_during_the_previous_links_close_connects(bool withAdvisor)
    {
        await using var rig = await Rig.ConnectAsync(withAdvisor);
        var (entered, release) = await CloseWithUnackedDataAsync(rig);

        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "M0LTE-2", Alias = "PDN" },
            Ports = [],
        });
        var env = new NodeConsoleEnvironment(config, outboundConnector: rig.Connector);
        var service = new NodeCommandService(env, NullLogger<NodeCommandService>.Instance, rig.Time);
        var console = new ScriptedConnection(["C M0LTE-1", "B"]);

        var run = service.RunAsync(console);

        rig.PeerSilent = false;
        rig.AdvanceOneT1();
        await Wait.ForAsync(() => entered.IsSet, "the acknowledgement arrives");
        await Rig.GiveItAChanceAsync(run);
        release.Set();

        await run.WaitAsync(Wait.DefaultBudget);

        console.Text.Should().Contain("Connected to M0LTE-1");
        console.Text.Should().NotContain("failed");
        console.Text.Should().NotContain("Already connected");
    }

    // One CR-terminated line per read, then EOF.
    private sealed class ScriptedConnection(string[] lines) : INodeConnection
    {
        private readonly StringBuilder output = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int read;

        public string Text { get { lock (output) { return output.ToString(); } } }
        public string PeerId => "G7XYZ-7";
        public NodeTransportKind TransportKind => NodeTransportKind.Ax25;
        public Task Completion => completion.Task;

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (read >= lines.Length)
            {
                completion.TrySetResult();
                return new ValueTask<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>.Empty);
            }
            var bytes = Encoding.UTF8.GetBytes(lines[read] + "\r");
            read++;
            return new ValueTask<ReadOnlyMemory<byte>>(bytes);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            lock (output)
            {
                output.Append(Encoding.UTF8.GetString(bytes.Span));
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            completion.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
