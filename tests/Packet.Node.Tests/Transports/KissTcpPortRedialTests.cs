using Microsoft.Extensions.Logging.Abstractions;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Connection = Packet.Node.Tests.Transports.LoopbackTnc.Connection;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A kiss-tcp port brought up by the real supervisor and the real factory over a loopback socket, with the far end then dropping. The modem
/// behind the host interface has to say its link is gone even with nothing queued, or the node's re-dial never starts, and the new port has to be
/// built with the node callsign or it refuses every frame.
/// </summary>
public sealed class KissTcpPortRedialTests
{
    private const string PortId = "kiss";

    private static byte[] UiFrame()
    {
        var bytes = new List<byte>();
        foreach ((string call, int ssid, bool last) in new[] { ("M0BBB", 2, false), ("NODE", 1, true) })
        {
            foreach (char c in call.PadRight(6))
            {
                bytes.Add((byte)(c << 1));
            }

            bytes.Add((byte)(0x60 | (ssid << 1) | (last ? 1 : 0)));
        }

        bytes.Add(0x03);
        bytes.Add(0xF0);
        bytes.Add(0x11);
        return [.. bytes];
    }

    [Fact]
    public async Task A_far_end_that_drops_with_nothing_queued_is_redialled()
    {
        await using var tnc = new LoopbackTnc();
        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "NODE-1" },
            Ports =
            [
                new PortConfig
                {
                    Id = PortId,
                    Enabled = true,
                    Transport = new KissTcpTransport { Host = "127.0.0.1", Port = tnc.Port },
                },
            ],
        });

        await using var supervisor = new PortSupervisor(
            config, TransportFactory.Instance, TimeProvider.System, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("kiss-redial-state"));
        await supervisor.StartAsync();
        Connection first = await tnc.ConnectionAsync(0);
        await Wait.ForAsync(() => supervisor.RunningPortIds.Count == 1, "the kiss-tcp port is up");
        RunningPort running = supervisor.GetPort(PortId)!;

        // The TNC goes away with nothing queued: no send is in flight, so only the modem's own "closed" tells the node.
        first.Close();

        // The re-dial is the second connection; the swap to it follows, and the link flag is down again once it has happened.
        Connection second = await tnc.ConnectionAsync(1);
        await Wait.ForAsync(() => running.LinkState is { IsReconnecting: false }, "the port has swapped to the new connection");

        // The port built by the re-dial has the node callsign, so a frame goes out on the new connection.
        await running.Transport.SendAsync(UiFrame());
        await second.WaitForAsync(f => f.Any(x => x.Payload.AsSpan().SequenceEqual(UiFrame())));
    }

    private static bool EndsWith(byte[] payload, byte[] tail)
        => payload.Length >= tail.Length && payload.AsSpan(payload.Length - tail.Length).SequenceEqual(tail);

    [Fact]
    public async Task An_ackmode_frame_in_flight_when_the_tnc_drops_is_resent_on_the_new_link()
    {
        await using var tnc = new LoopbackTnc();
        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "NODE-1" },
            Ports =
            [
                new PortConfig
                {
                    Id = PortId,
                    Enabled = true,
                    Transport = new KissTcpTransport { Host = "127.0.0.1", Port = tnc.Port },
                    Kiss = new KissParams { AckMode = true },
                },
            ],
        });
        await using var supervisor = new PortSupervisor(
            config, TransportFactory.Instance, TimeProvider.System, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("kiss-ack-retry-state"));
        await supervisor.StartAsync();
        Connection first = await tnc.ConnectionAsync(0);
        await Wait.ForAsync(() => supervisor.RunningPortIds.Count == 1, "the kiss-tcp port is up");
        RunningPort running = supervisor.GetPort(PortId)!;

        // The frame is on the first link and its echo has not come (the TNC says nothing); then the TNC drops (#664).
        await running.Transport.SendAsync(UiFrame());
        await first.WaitForAsync(f => f.Any(x => EndsWith(x.Payload, UiFrame())));
        first.Close();

        Connection second = await tnc.ConnectionAsync(1);
        await second.WaitForAsync(f => f.Any(x => EndsWith(x.Payload, UiFrame())));
    }
}
