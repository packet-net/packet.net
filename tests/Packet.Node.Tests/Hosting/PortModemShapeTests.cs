using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Hosting;

/// <summary>The supervisor reads what the modem transport offers, not the kind of port: a modem that advises is not paced.</summary>
[Trait("Category", "Node")]
public sealed class PortModemShapeTests
{
    private const string Endpoint = "kiss-tcp:mem:1";

    private class Completing : ITxCompletionTransport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private class Sensing : Completing, ICarrierSense
    {
        public bool? ChannelBusy => false;
    }

    private sealed class Advising : Sensing, ILinkAdvisor
    {
        public bool Busy => false;

        public event Action? BusyChanged { add { } remove { } }

        public event Action<LinkBurstFinished>? BurstFinished { add { } remove { } }

        public event Action<LinkAdvice>? AdviceChanged { add { } remove { } }

        public LinkAdvice? AdviceFor(string peer) => null;
    }

    private static async Task<PortSupervisor> StartAsync(IAx25Transport given)
    {
        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "NODE-1" },
            Ports =
            [
                new PortConfig
                {
                    Id = "a",
                    Transport = new KissTcpTransport { Host = "mem", Port = 1 },
                    Kiss = new KissParams { AckMode = true },
                    Ax25 = new Ax25PortParams { N2 = TestAx25Timing.NodeN2 },
                },
            ],
        });
        var transports = new FakeTransportFactory().Provide(Endpoint, given);
        var supervisor = new PortSupervisor(config, transports, new FakeTimeProvider(), NullLoggerFactory.Instance);
        await supervisor.StartAsync();
        return supervisor;
    }

    [Fact]
    public async Task A_modem_that_does_not_advise_is_paced()
    {
        PortSupervisor supervisor = await StartAsync(new Sensing());
        await using (supervisor)
        {
            supervisor.GetPort("a")!.Transport.Should().BeOfType<PacingKissModem>("the ACKMODE pacing wrapper goes round a modem that does not advise");
        }
    }

    [Fact]
    public async Task A_modem_that_advises_is_not_paced_or_gated()
    {
        PortSupervisor supervisor = await StartAsync(new Advising());
        await using (supervisor)
        {
            supervisor.GetPort("a")!.Transport.Should().NotBeOfType<PacingKissModem>("a modem that advises keeps its own pacing, so no pacing wrapper goes round it");
            supervisor.GetPort("a")!.CarrierSense.Should().BeNull("a modem that advises senses the channel itself, so the stack has no gate");
        }
    }
}
