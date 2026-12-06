using Microsoft.Extensions.Logging.Abstractions;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Integration;

/// <summary>
/// The supervisor's <c>ofdm-fm</c> wiring: the transport is given the node identity, the
/// listener runs the modem's fixed options whatever the operator's <c>ax25:</c>, <c>kiss:</c>,
/// <c>profile:</c> or <c>link:</c> blocks say, and the KISS, pacing and carrier-sense paths a
/// KISS-speaking transport takes are skipped. A callsign edit restarts the port (the station
/// refuses a different identity), and the factory is given the base callsign for the note.
/// </summary>
[Trait("Category", "Node")]
public sealed class OfdmFmSupervisorTests
{
    private const string Endpoint = "ofdm-fm:/dev/pty-ofdm";

    private static PortConfig Port(Ax25PortParams? ax25 = null, KissParams? kiss = null) => new()
    {
        Id = "ofdm",
        Enabled = true,
        Transport = new OfdmFmTransportConfig { Device = "/dev/pty-ofdm" },
        Ax25 = ax25,
        Kiss = kiss,
    };

    private static NodeConfig Config(string callsign, PortConfig port) => new()
    {
        Identity = new Identity { Callsign = callsign },
        Ports = [port],
    };

    [Fact]
    public async Task The_supervisor_forces_the_modems_options_and_skips_gate_pacing_and_kiss()
    {
        var config = new TestConfigProvider(Config(
            "NODE-1",
            Port(
                ax25: new Ax25PortParams { T1Ms = 1000, T2Ms = 2000, T3Ms = 4000, N2 = 3, WindowSize = 7, N1 = 80 },
                kiss: new KissParams { AckMode = true, T1FromTxComplete = false, TxDelay = 30, TxTail = 5 })));
        var modem = new ManagedModem(new SharedRadioBus().Attach());
        var transports = new FakeTransportFactory().Provide(Endpoint, modem);
        string stateDirectory = TestPaths.NewDirectory("ofdm-state");

        await using var supervisor = new PortSupervisor(
            config, transports, TimeProvider.System, NullLoggerFactory.Instance,
            stateDirectory: stateDirectory);
        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Count == 1, "the ofdm-fm port is up");

        RunningPort running = supervisor.GetPort("ofdm")!;
        running.Should().NotBeNull("the ofdm-fm port is up");
        running.Transport.Should().BeSameAs(modem, "there is no ACKMODE pacing wrapper on this kind");
        running.CarrierSense.Should().BeNull("the modem owns channel access, so the stack has no gate");
        modem.KissWrites.Should().Be(0, "no KISS parameter reaches an ofdm-fm modem");
        Fixed(running.Listener.CurrentSessionParameters);
        transports.Contexts.Should().ContainSingle()
            .Which.Should().Be(new TransportOpenContext("NODE", stateDirectory),
                "the node's own state directory, not a packaged path");

        // A config reseed that changes ax25: and kiss: must not put the operator's values back,
        // and must not start driving the modem's KISS knobs.
        var after = Config(
            "NODE-1",
            Port(
                ax25: new Ax25PortParams { T1Ms = 200, WindowSize = 7, N2 = 1 },
                kiss: new KissParams { AckMode = true, T1FromTxComplete = false, TxDelay = 10, TxTail = 0 }));
        (await supervisor.ApplyAsync(ReconcilePlanner.Plan(config.Current, after), after))
            .WasRefused.Should().BeFalse();

        RunningPort again = supervisor.GetPort("ofdm")!;
        again.Should().NotBeNull("the ofdm-fm port is up");
        again.Should().BeSameAs(running, "a parameter reseed never rebuilds the port");
        Fixed(again.Listener.CurrentSessionParameters);
        modem.KissWrites.Should().Be(0);
    }

    [Fact]
    public async Task A_callsign_edit_restarts_the_port_with_the_new_identity()
    {
        var before = Config("NODE-1", Port());
        var config = new TestConfigProvider(before);
        var first = new ManagedModem(new SharedRadioBus().Attach());
        var second = new ManagedModem(new SharedRadioBus().Attach());
        var transports = new FakeTransportFactory().Provide(Endpoint, first, second);

        await using var supervisor = new PortSupervisor(
            config, transports, TimeProvider.System, NullLoggerFactory.Instance);
        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Count == 1, "the ofdm-fm port is up");

        var after = Config("G4ABC-2", Port());
        (await supervisor.ApplyAsync(ReconcilePlanner.Plan(before, after), after))
            .WasRefused.Should().BeFalse();
        await Wait.ForAsync(
            () => ReferenceEquals(supervisor.GetPort("ofdm")?.Transport, second),
            "the station is rebuilt for a different callsign");

        first.DisposeCount.Should().Be(1, "the old station is torn down before the new one");
        transports.Contexts.Select(c => c.Callsign).Should().Equal("NODE", "G4ABC");
        supervisor.GetPort("ofdm")!.Listener.MyCall.ToString().Should().Be("G4ABC-2");
    }

    [Fact]
    public async Task A_link_block_on_an_ofdm_fm_port_never_reaches_a_dial()
    {
        PortConfig ofdm = Port() with
        {
            Link = new PortLinkConfig { Dial = LinkDialPreference.V20, PreConnectXid = LinkPreConnectXid.On },
        };
        var serial = new PortConfig
        {
            Id = "serial",
            Enabled = true,
            Transport = new SerialKissTransport { Device = "/dev/pty-a" },
            Link = new PortLinkConfig { Dial = LinkDialPreference.V22, PreConnectXid = LinkPreConnectXid.Off },
        };
        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "NODE-1" },
            Ports = [ofdm, serial],
        });
        var transports = new FakeTransportFactory()
            .Provide(Endpoint, new ManagedModem(new SharedRadioBus().Attach()))
            .Provide("serial-kiss:/dev/pty-a", new SharedRadioBus().Attach());

        await using var supervisor = new PortSupervisor(
            config, transports, TimeProvider.System, NullLoggerFactory.Instance);
        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Count == 2, "both ports are up");

        supervisor.LinkPolicyOf("ofdm").Should().BeNull(
            "the station owns the link, so a link: block cannot change its dials");
        PortLinkConfig? serialPolicy = supervisor.LinkPolicyOf("serial");
        serialPolicy.Should().NotBeNull("another kind still honours its declared policy");
        serialPolicy!.Dial.Should().Be(LinkDialPreference.V22);
    }

    private static void Fixed(Ax25SessionParameters p)
    {
        p.T1V.Should().Be(TimeSpan.FromSeconds(30));
        p.T2.Should().Be(TimeSpan.FromSeconds(1));
        p.T3.Should().Be(TimeSpan.FromSeconds(120));
        p.N2.Should().Be(10);
        p.K.Should().Be(1);
        p.N1.Should().Be(256);
        p.PreferExtendedConnect.Should().BeTrue("the fixed set dials SABME first");
        p.PreConnectXidNegotiatesSrej.Should().BeFalse("the fixed set dials without a pre-connect XID");
    }

    /// <summary>
    /// An in-memory modem that offers every facet the supervisor feature-detects - a TX
    /// completion, CSMA parameters and a carrier-sense source - so the test can prove the
    /// ofdm-fm branch never uses any of them. It counts every KISS setter call.
    /// </summary>
    private sealed class ManagedModem(IAx25Transport inner) : ITxCompletionTransport, ICsmaChannelParams, ICarrierSense
    {
        private int kissWrites;
        private int disposeCount;

        public int KissWrites => Volatile.Read(ref kissWrites);

        public int DisposeCount => Volatile.Read(ref disposeCount);

        public bool? ChannelBusy => false;

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
            => inner.SendAsync(ax25, cancellationToken);

        public Task<TxCompletion> SendAwaitingCompletionAsync(
            ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(
            CancellationToken cancellationToken = default)
            => inner.ReceiveAsync(cancellationToken);

        public Task SetTxDelayAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
            => Counted();

        public Task SetPersistenceAsync(byte value, CancellationToken cancellationToken = default)
            => Counted();

        public Task SetSlotTimeAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
            => Counted();

        public Task SetTxTailAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
            => Counted();

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposeCount);
            return inner.DisposeAsync();
        }

        private Task Counted()
        {
            Interlocked.Increment(ref kissWrites);
            return Task.CompletedTask;
        }
    }
}
