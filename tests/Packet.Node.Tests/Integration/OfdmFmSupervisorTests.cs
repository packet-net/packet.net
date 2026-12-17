using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using M0LTE.Radio.Audio;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Node.Core.Api;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.NetRom;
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

        PortLinkConfig? ofdmPolicy = supervisor.LinkPolicyOf("ofdm");
        ofdmPolicy.Should().NotBeNull(
            "the modem's fixed policy is handed to the diallers rather than the all-auto default");
        ofdmPolicy!.Dial.Should().Be(LinkDialPreference.V22,
            "the station's proven path is extended connect, so the operator's v20 is ignored");
        ofdmPolicy.PreConnectXid.Should().Be(LinkPreConnectXid.Off,
            "the station's proven path dials without a pre-connect XID, so the operator's on is ignored");
        ofdmPolicy.PrefersExtendedConnect.Should().BeTrue(
            "resolved, the policy dials SABME first");
        ofdmPolicy.PreConnectXidNegotiatesSrej.Should().BeFalse(
            "resolved, the policy dials with no pre-connect XID");
        PortLinkConfig? serialPolicy = supervisor.LinkPolicyOf("serial");
        serialPolicy.Should().NotBeNull("another kind still honours its declared policy");
        serialPolicy!.Dial.Should().Be(LinkDialPreference.V22);
    }

    [Fact]
    public async Task A_live_ofdm_fm_port_has_the_link_monitor_and_the_fixed_policy()
    {
        var clock = new FakeTimeProvider();
        var input = new SilentInput(OfdmFmPortTransport.SampleRate);
        var output = new SilentOutput(OfdmFmPortTransport.SampleRate);
        await using var port = new OfdmFmPortTransport(input, output, output, clock, random: new Random(3));

        // One real transport on the in-memory media, adopted by the supervisor's factory: the
        // monitor it builds must read this transport's own tuner.
        var config = new TestConfigProvider(Config("NODE-1", Port() with
        {
            Link = new PortLinkConfig { Dial = LinkDialPreference.V20, PreConnectXid = LinkPreConnectXid.On },
        }));
        var transports = new FakeTransportFactory().Provide(Endpoint, port);
        await using var netRom = new NetRomService(
            new NetRomConfig { Enabled = true, Connect = true }, clock, NullLogger<NetRomService>.Instance);
        await using var supervisor = new PortSupervisor(
            config, transports, clock, NullLoggerFactory.Instance, netRom);

        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Count == 1, "the ofdm-fm port is up");
        RunningPort running = supervisor.GetPort("ofdm")!;

        running.OfdmFm.Should().NotBeNull("the port's sessions are attached to its tuner");
        running.OfdmFm!.Tuning.Should().BeSameAs(port.Tuning,
            "the monitor reads the transport's own tuner");
        netRom.RateSourceForTest("ofdm").Should().BeSameAs(port,
            "the transport's link figures reach NET/ROM as this port's rate source (plan-962 A7)");

        supervisor.LinkPolicyOf("ofdm")!.Dial.Should().Be(LinkDialPreference.V22);
        supervisor.LinkPolicyOf("ofdm")!.PreConnectXid.Should().Be(LinkPreConnectXid.Off);

        // A dial makes a session through the listener's ConfigureSession hook, so the link
        // reaches the monitor without a second piece of wiring on the supervisor's side.
        using var stop = new CancellationTokenSource();
        Task<Ax25Session> dial = running.Listener.ConnectAsync(Callsign.Parse("G4ABC-2"), stop.Token);
        await Wait.ForAsync(() => running.OfdmFm.Links().Count == 1, "the dialling link is attached");

        var status = PortStatusProjector.Project(supervisor, config.Current.Ports[0], telemetry: null);
        status.OfdmFmLinks.Should().ContainSingle("the status projection carries the port's links");
        status.OfdmFmLinks![0].Local.Should().Be("NODE-1");
        status.OfdmFmLinks[0].Remote.Should().Be("G4ABC-2");
        status.IgnoredSettingsCount.Should().Be(2,
            "this port's link block sets dial and preConnectXid, and the station ignores both");
        status.AudioLostCount.Should().Be(0, "the serving station has lost no audio");
        status.BurstsDropped.Should().Be(0, "the serving station has dropped no bursts");
        await stop.CancelAsync();
        try
        {
            await dial.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
            // No identity: the station refuses the dial's frame; the session was built and
            // attached all the same, which is what this test is about.
        }
    }

    [Fact]
    public async Task Ignored_settings_are_logged_once_per_port_start_and_a_live_edit_names_what_it_adds()
    {
        PortConfig before = Port(
            ax25: new Ax25PortParams { T1Ms = 1000, WindowSize = 4 },
            kiss: new KissParams { TxDelay = 30, T1FromTxComplete = true }) with
        {
            Profile = "slow-afsk1200",
            Link = new PortLinkConfig { Dial = LinkDialPreference.V20, PreConnectXid = LinkPreConnectXid.On },
        };
        var config = new TestConfigProvider(Config("NODE-1", before));
        var log = new CapturingLoggerFactory();
        var transports = new FakeTransportFactory()
            .Provide(
                Endpoint,
                new ManagedModem(new SharedRadioBus().Attach()),
                new ManagedModem(new SharedRadioBus().Attach()));   // the restart below takes the second

        await using var supervisor = new PortSupervisor(
            config, transports, TimeProvider.System, log);
        await supervisor.StartAsync();
        await Wait.ForAsync(() => supervisor.RunningPortIds.Count == 1, "the ofdm-fm port is up");

        var lines = log.Messages.Where(m => m.Category == "ofdm-fm.ofdm").ToList();
        lines.Select(l => l.Text).Should().Equal(
            "ofdm-fm ofdm: frack ignored, set by the modem",
            "ofdm-fm ofdm: maxframe ignored, set by the modem",
            "ofdm-fm ofdm: txdelay ignored, set by the modem",
            "ofdm-fm ofdm: profile ignored, set by the modem",
            "ofdm-fm ofdm: dial ignored, set by the modem",
            "ofdm-fm ofdm: preconnectxid ignored, set by the modem");
        lines.Should().OnlyContain(l => l.Level == LogLevel.Warning);
        // t1FromTxComplete is honoured by this kind (T1 starts at Transmitted), so it is not named.

        // A reconcile that reseeds the port live - an ax25: edit, not a restart - with the same
        // settings says nothing more: each is named once per port start.
        PortConfig reseeded = before with { Ax25 = new Ax25PortParams { T1Ms = 2000, WindowSize = 8 } };
        NodeConfig reseededConfig = Config("NODE-1", reseeded);
        (await supervisor.ApplyAsync(ReconcilePlanner.Plan(config.Current, reseededConfig), reseededConfig))
            .WasRefused.Should().BeFalse();
        supervisor.GetPort("ofdm").Should().NotBeNull("the port was reseeded, not restarted");
        log.Messages.Count(m => m.Category == "ofdm-fm.ofdm").Should().Be(lines.Count);

        // A live edit that ADDS an ignored setting names just the new ones, here paclen and
        // compat; the settings already said stay quiet.
        PortConfig added = reseeded with
        {
            Ax25 = new Ax25PortParams { T1Ms = 2000, WindowSize = 8, N1 = 80 },
            Compat = new PortCompatConfig { Preset = "bpq" },
        };
        NodeConfig addedConfig = Config("NODE-1", added);
        (await supervisor.ApplyAsync(ReconcilePlanner.Plan(reseededConfig, addedConfig), addedConfig))
            .WasRefused.Should().BeFalse();
        List<string> afterAdd = Lines();
        afterAdd.Should().Equal(
            lines.Select(l => l.Text).Concat(
            [
                "ofdm-fm ofdm: paclen ignored, set by the modem",
                "ofdm-fm ofdm: compat ignored, set by the modem",
            ]));

        // Removing a setting says nothing; adding it back names it again.
        PortConfig withoutPaclen = added with { Ax25 = new Ax25PortParams { T1Ms = 2000, WindowSize = 8 } };
        NodeConfig withoutPaclenConfig = Config("NODE-1", withoutPaclen);
        (await supervisor.ApplyAsync(
            ReconcilePlanner.Plan(addedConfig, withoutPaclenConfig), withoutPaclenConfig)).WasRefused.Should().BeFalse();
        Lines().Should().Equal(afterAdd, "a setting taken away has nothing to say");

        NodeConfig backConfig = Config("NODE-1", added);
        (await supervisor.ApplyAsync(
            ReconcilePlanner.Plan(withoutPaclenConfig, backConfig), backConfig)).WasRefused.Should().BeFalse();
        Lines().Should().Equal(afterAdd.Concat(["ofdm-fm ofdm: paclen ignored, set by the modem"]));

        // A restart names the whole current set again (once per port start).
        NodeConfig restarted = Config("G4ABC-2", added);
        (await supervisor.ApplyAsync(
            ReconcilePlanner.Plan(backConfig, restarted), restarted)).WasRefused.Should().BeFalse();
        await Wait.ForAsync(() => supervisor.GetPort("ofdm") is not null, "the port is up again");

        Lines().Should().Equal(afterAdd
            .Concat(["ofdm-fm ofdm: paclen ignored, set by the modem"])
            .Concat(
            [
                "ofdm-fm ofdm: frack ignored, set by the modem",
                "ofdm-fm ofdm: maxframe ignored, set by the modem",
                "ofdm-fm ofdm: paclen ignored, set by the modem",
                "ofdm-fm ofdm: txdelay ignored, set by the modem",
                "ofdm-fm ofdm: profile ignored, set by the modem",
                "ofdm-fm ofdm: compat ignored, set by the modem",
                "ofdm-fm ofdm: dial ignored, set by the modem",
                "ofdm-fm ofdm: preconnectxid ignored, set by the modem",
            ]));

        List<string> Lines() => [.. log.Messages.Where(m => m.Category == "ofdm-fm.ofdm").Select(m => m.Text)];
    }

    [Fact]
    public async Task The_status_counts_the_ignored_settings_while_the_port_is_down()
    {
        PortConfig port = Port(ax25: new Ax25PortParams { T1Ms = 1000, N1 = 80 }) with { Enabled = false };
        var config = new TestConfigProvider(Config("NODE-1", port));
        await using var supervisor = new PortSupervisor(
            config, new FakeTransportFactory(), TimeProvider.System, NullLoggerFactory.Instance);
        await supervisor.StartAsync();

        PortStatus status = PortStatusProjector.Project(supervisor, config.Current.Ports[0], telemetry: null);

        status.IgnoredSettingsCount.Should().Be(2, "frack and paclen are set and cannot reach the stack");
        status.AudioLostCount.Should().BeNull("there is no station to have lost audio");
        status.BurstsDropped.Should().BeNull("there is no station to have dropped bursts");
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
    private sealed class ManagedModem(IAx25Transport inner) : ITxCompletionTransport, ILinkAdvisor, ICsmaChannelParams, ICarrierSense
    {
        public bool Busy => false;

        public event Action? BusyChanged { add { } remove { } }

        public event Action<LinkBurstFinished>? BurstFinished { add { } remove { } }

        public event Action<LinkAdvice>? AdviceChanged { add { } remove { } }

        public LinkAdvice? AdviceFor(string peer) => null;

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

    /// <summary>A capture device with nothing on it, for the real transport's receive pump.</summary>
    private sealed class SilentInput(int rate) : IAudioInput
    {
        public int SampleRate => rate;

        public int Read(Span<float> destination) => 0;
    }

    /// <summary>A playback device that takes everything and keys nothing.</summary>
    private sealed class SilentOutput(int rate) : IAudioOutput, IPttControl
    {
        public int SampleRate => rate;

        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }

        public void Key()
        {
        }

        public void Unkey()
        {
        }
    }
}
