using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Packet.Ax25;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Rhp;
using Packet.Node.Tests.Support;
using Packet.Rhp2;
using Packet.Rhp2.Server;

namespace Packet.Node.Tests.Integration;

/// <summary>
/// packet.net#856, the shape DAPPS found it in: two pdn nodes on one channel, each with an
/// RHPv2 client that opens a stream to the other's app callsign at the same moment. One UA of
/// the crossing is lost on the air, so node A connects while node B is still waiting, and A's
/// client, told <c>"crossed":true</c>, sends at once. B's retried SABM(E) then reached a
/// connected A, which reset the link (figc4.4) and threw that data away. With
/// <c>Ax25Spec50RepeatedConnectSabmReacknowledged</c> A answers the retry with UA again and the data gets
/// through.
/// </summary>
[Trait("Category", "Node")]
public sealed class RhpCrossedCallLostUaTests
{
    private static readonly Callsign NodeA = new("N0AAA", 1);
    private static readonly Callsign AppA = new("N0AAA", 3);
    private static readonly Callsign NodeB = new("N0BBB", 1);
    private static readonly Callsign AppB = new("N0BBB", 3);

    private static NodeConfig Config(Callsign node) => new()
    {
        Identity = new Identity { Callsign = node.ToString(), Alias = node.Base },
        Ports =
        [
            new PortConfig
            {
                Id = "p1",
                Enabled = true,
                Transport = new KissTcpTransport { Host = node.Base, Port = 1 },
                Ax25 = new Ax25PortParams { T1Ms = 600 },
            },
        ],
    };

    [Fact]
    public async Task Data_sent_on_crossed_true_arrives_when_the_other_node_retries_its_SABM()
    {
        var bus = new SharedRadioBus();

        // The crossing must happen, not be assumed: two TCP writes do not order the two opens,
        // and if A's SABME is answered before B dials there is no crossing to lose a UA in. So
        // neither wire delivers the other's SABME until both dials have sent one. A's is then
        // delivered first, and B's is held until A has answered it with the UA this bus drops.
        // Both dials are outstanding every run, A connects with its UA lost and B is still
        // waiting, which is the shape #856 was reported in.
        var uaLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aDialled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bDialled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task bothDialled = Task.WhenAll(aDialled.Task, bDialled.Task);
        var lostOne = 0;
        var wireA = new CrossingWire(
            bus.Attach(frame =>
            {
                if (!Ax25Frame.TryParse(frame.Span, Ax25ParseOptions.Lenient, out var f)
                    || f.FrameType != Ax25FrameType.Ua
                    || Interlocked.Exchange(ref lostOne, 1) != 0)
                {
                    return false;
                }

                uaLost.TrySetResult();
                return true;
            }),
            holdInboundDialUntil: bothDialled,
            onDial: () => aDialled.TrySetResult());

        await using var a = await Node.StartAsync(NodeA, wireA);
        await using var b = await Node.StartAsync(NodeB, new CrossingWire(
            bus.Attach(),
            holdInboundDialUntil: uaLost.Task,
            onDial: () => bDialled.TrySetResult()));

        // Both clients open at once, as the two DAPPS daemons do.
        await Task.WhenAll(
            a.Client.SendRawAsync("""{"type":"open","id":7,"pfam":"ax25","mode":"stream","port":"p1","local":"N0AAA-3","remote":"N0BBB-3","flags":128}"""),
            b.Client.SendRawAsync("""{"type":"open","id":7,"pfam":"ax25","mode":"stream","port":"p1","local":"N0BBB-3","remote":"N0AAA-3","flags":128}"""));

        var replyA = await a.Client.ReadUntilAsync("openReply");
        replyA.Should().Contain("\"errCode\":0");
        replyA.Should().Contain("\"crossed\":true", "A's open found the link B's call brought up");
        Volatile.Read(ref lostOne).Should().Be(1, "node A's UA to node B was lost, so B is still dialling");

        // What DAPPS does on crossed:true: speak at once.
        int handleA = JsonInt(replyA, "handle");
        await a.Client.SendRawAsync($$"""{"type":"send","id":8,"handle":{{handleA}},"data":"exchange\r"}""");

        var replyB = await b.Client.ReadUntilAsync("openReply");
        replyB.Should().Contain("\"errCode\":0");

        var recv = await b.Client.ReadUntilAsync("recv");
        recv.Should().Contain("exchange", "the data A sent before B connected reaches B's client");
    }

    private static int JsonInt(string json, string key)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty(key).GetInt32();
    }

    /// <summary>
    /// A bus endpoint that holds a SABM(E) it is given until <paramref name="holdInboundDialUntil"/>
    /// completes, and reports each SABM(E) it sends through <paramref name="onDial"/>. A signal,
    /// not a delay: the crossing is forced by ordering, not by timing.
    /// </summary>
    private sealed class CrossingWire : IAx25Transport, ICsmaChannelParams
    {
        private readonly IAx25Transport inner;
        private readonly Task? holdInboundDialUntil;
        private readonly Action? onDial;

        public CrossingWire(
            IAx25Transport inner,
            Task? holdInboundDialUntil = null,
            Action? onDial = null)
        {
            this.inner = inner;
            this.holdInboundDialUntil = holdInboundDialUntil;
            this.onDial = onDial;
        }

        public async Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            if (IsDial(ax25.Span))
            {
                onDial?.Invoke();
            }

            await inner.SendAsync(ax25, cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (Ax25InboundFrame frame in inner.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                if (holdInboundDialUntil is not null && IsDial(frame.Ax25.Span))
                {
                    await holdInboundDialUntil.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                yield return frame;
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public Task SetTxDelayAsync(byte tenMsUnits, CancellationToken cancellationToken = default) =>
            Forward(csma => csma.SetTxDelayAsync(tenMsUnits, cancellationToken));

        public Task SetPersistenceAsync(byte value, CancellationToken cancellationToken = default) =>
            Forward(csma => csma.SetPersistenceAsync(value, cancellationToken));

        public Task SetSlotTimeAsync(byte tenMsUnits, CancellationToken cancellationToken = default) =>
            Forward(csma => csma.SetSlotTimeAsync(tenMsUnits, cancellationToken));

        public Task SetTxTailAsync(byte tenMsUnits, CancellationToken cancellationToken = default) =>
            Forward(csma => csma.SetTxTailAsync(tenMsUnits, cancellationToken));

        private Task Forward(Func<ICsmaChannelParams, Task> apply) =>
            inner is ICsmaChannelParams csma ? apply(csma) : Task.CompletedTask;

        private static bool IsDial(ReadOnlySpan<byte> ax25) =>
            Ax25Frame.TryParse(ax25, Ax25ParseOptions.Lenient, out var frame)
            && frame.FrameType is Ax25FrameType.Sabm or Ax25FrameType.Sabme;
    }

    // A node on the shared channel with an RHPv2 server over its real gateway and a raw client.
    private sealed class Node : IAsyncDisposable
    {
        private readonly NodeHostedService host;
        private readonly RhpServer server;

        private Node(NodeHostedService host, RhpServer server, RawClient client)
        {
            this.host = host;
            this.server = server;
            Client = client;
        }

        public RawClient Client { get; }

        public static async Task<Node> StartAsync(Callsign call, Packet.Ax25.Transport.IAx25Transport wire)
        {
            var config = new TestConfigProvider(Config(call));
            var factory = new FakeTransportFactory().Provide($"kiss-tcp:{call.Base}:1", wire);
            var host = new NodeHostedService(config, factory, TimeProvider.System, NullLoggerFactory.Instance);
            await host.StartAsync(CancellationToken.None);
            await Wait.ForAsync(() => host.Supervisor?.RunningPortIds.Contains("p1") == true, $"{call} port p1 comes up");

            var server = new RhpServer(new RhpServerOptions { Bind = IPAddress.Loopback, Port = 0 }, new SupervisorRhpGateway(host, config));
            await server.StartAsync();
            var client = await RawClient.ConnectAsync(server.BoundEndpoint!);
            return new Node(host, server, client);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await server.DisposeAsync();
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }
    }

    private sealed class RawClient : IAsyncDisposable
    {
        private readonly TcpClient tcp;
        private readonly NetworkStream stream;

        private RawClient(TcpClient tcp)
        {
            this.tcp = tcp;
            stream = tcp.GetStream();
        }

        public static async Task<RawClient> ConnectAsync(IPEndPoint endpoint)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(endpoint);
            return new RawClient(tcp);
        }

        public Task SendRawAsync(string json) => RhpFraming.WriteFrameAsync(stream, Encoding.UTF8.GetBytes(json));

        // Skips other messages until one of the wanted type arrives.
        public async Task<string> ReadUntilAsync(string type)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                var frame = await RhpFraming.ReadFrameAsync(stream, cts.Token)
                    ?? throw new InvalidOperationException("The server closed the connection.");
                if (RhpJson.Deserialize(frame).Type == type)
                {
                    return Encoding.UTF8.GetString(frame);
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
