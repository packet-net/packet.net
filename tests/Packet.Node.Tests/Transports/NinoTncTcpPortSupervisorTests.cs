using Microsoft.Extensions.Logging.Abstractions;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Kiss;
using Packet.Kiss.NinoTnc;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.HeadEnd;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A nino-tnc-tcp port brought up by the real supervisor and factory over a loopback pipe with the scripted NinoTNC: the supervisor
/// captures the driver under the shim for the node's tools, and a pipe that drops with nothing queued is redialled through the factory,
/// which sets and verifies the mode again before any data frame on the new connection.
/// </summary>
public sealed class NinoTncTcpPortSupervisorTests
{
    private const string PortId = "vhf";
    private const string HeadEndId = "pi-shack";
    private const string DeviceId = "nino0";
    private const byte Mode = 11;
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ModeSettle = TimeSpan.FromSeconds(1.5);

    private static NodeConfig Config(string headEndAddress, KissParams? kiss = null) => new()
    {
        Identity = new Identity { Callsign = "NODE-1" },
        HeadEnds = [new HeadEndConfig { Id = HeadEndId, Address = headEndAddress }],
        Ports =
        [
            new PortConfig
            {
                Id = PortId,
                Enabled = true,
                Transport = new NinoTncTcpTransport { HeadEndId = HeadEndId, DeviceId = DeviceId, Mode = Mode },
                Kiss = kiss,
            },
        ],
    };

    private static LoopbackHeadEndServer HeadEndFor(LoopbackNinoTncPipe pipe) => new(() => new HeadEndInventory
    {
        InstanceId = HeadEndId,
        Ports = [new HeadEndPortInfo { Id = DeviceId, TcpPort = pipe.Port, Baud = 57600 }],
    });

    // The driver awaits the fake-clock settle between SETHW and GETALL: wait on the clock's signal that the driver created its
    // settle timer, then advance; wait on the GETALL frame signal rather than assuming a scheduling order.
    private static async Task WaitForModeReadbackAsync(LoopbackNinoTncPipe.Connection connection, SignallingTestClock time)
    {
        Task readback = connection.WaitForFramesAsync(2);
        await time.WaitForTimerAsync(ModeSettle).WaitAsync(Backstop);
        time.Advance(ModeSettle);
        await readback.WaitAsync(Backstop);
    }

    [Fact]
    public async Task A_nino_tnc_tcp_port_is_a_kiss_modem_port_over_the_driver_and_exposes_it_to_the_nodes_tools()
    {
        var clock = new SignallingTestClock();
        await using var pipe = new LoopbackNinoTncPipe();
        await using var headEnd = HeadEndFor(pipe);
        var config = new TestConfigProvider(Config(headEnd.Address));

        await using var supervisor = new PortSupervisor(
            config, TransportFactory.Instance, clock, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("nino-tnc-tcp-tools-state"));
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.PortStateChanged += change =>
        {
            if (change.PortId == PortId && change.To == PortState.Up)
            {
                up.TrySetResult();
            }
        };

        Task start = supervisor.StartAsync();
        LoopbackNinoTncPipe.Connection connection = await pipe.ConnectionAsync(0).WaitAsync(Backstop);
        await connection.WaitForFramesAsync(1).WaitAsync(Backstop);
        await WaitForModeReadbackAsync(connection, clock);
        await start.WaitAsync(Backstop);
        await up.Task.WaitAsync(Backstop);
        await connection.WaitForFramesAsync(3).WaitAsync(Backstop);

        RunningPort running = supervisor.GetPort(PortId)!;
        var reconnecting = running.ModemTransport.Should().BeOfType<ReconnectingKissModem>("nino-tnc-tcp stays under the reconnect wrapper").Subject;
        var modemPort = reconnecting.CurrentInner.Should().BeAssignableTo<KissModemPort>().Subject;
        var driver = running.NinoTnc.Should().BeOfType<NinoTncSerialPort>().Subject;
        running.NinoTnc.Should().BeSameAs(modemPort.Driver, "the supervisor resolves the NinoTNC from the port's driver under the shim");
        driver.CurrentMode.Should().Be(Mode);
        driver.CurrentBitRateHz.Should().Be(NinoTncCatalog.TryGetByMode(Mode)!.Value.BitRateHz, "the RSSI wrapper's bit-rate provider reads this same object");
        running.Listener.IsRunning.Should().BeTrue();
        connection.Frames.Should().Contain(f => f.Command == KissCommand.TxTail, "the KISS parameters go through the port to the driver on bring-up");
        headEnd.LineCalls.Should().ContainSingle(call => call.DeviceId == DeviceId && call.Body.Contains("\"baud\":57600", StringComparison.Ordinal),
            "bring-up clocks the head-end line to the NinoTNC's fixed KISS baud");
    }

    [Fact]
    public async Task A_pipe_that_drops_with_nothing_queued_is_redialled_and_the_mode_is_written_again_before_any_data_frame()
    {
        var clock = new SignallingTestClock();
        await using var pipe = new LoopbackNinoTncPipe();
        await using var headEnd = HeadEndFor(pipe);
        var config = new TestConfigProvider(Config(headEnd.Address));

        await using var supervisor = new PortSupervisor(
            config, TransportFactory.Instance, clock, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("nino-tnc-tcp-redial-state"));
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.PortStateChanged += change =>
        {
            if (change.PortId == PortId && change.To == PortState.Up)
            {
                up.TrySetResult();
            }
        };

        Task start = supervisor.StartAsync();
        LoopbackNinoTncPipe.Connection first = await pipe.ConnectionAsync(0).WaitAsync(Backstop);
        await first.WaitForFramesAsync(1).WaitAsync(Backstop);
        await WaitForModeReadbackAsync(first, clock);
        await start.WaitAsync(Backstop);
        await up.Task.WaitAsync(Backstop);
        await first.WaitForFramesAsync(3).WaitAsync(Backstop);
        RunningPort running = supervisor.GetPort(PortId)!;
        first.Frames.Should().Contain(f => f.Command == KissCommand.TxTail, "the initial bring-up finished applying the KISS parameters");
        NinoTncSerialPort initialDriver = running.NinoTnc.Should().BeOfType<NinoTncSerialPort>().Subject;

        // The pipe drops with nothing queued: no send is in flight, so only the modem's own closed report starts the re-dial.
        first.Close();

        LoopbackNinoTncPipe.Connection second = await pipe.ConnectionAsync(1).WaitAsync(Backstop);
        await second.WaitForFramesAsync(1).WaitAsync(Backstop);
        second.Frames.Should().ContainSingle("the mode write is the first thing the new connection sends");
        second.Frames[0].Command.Should().Be(KissCommand.SetHardware);
        second.Frames[0].Payload.Should().Equal(NinoTncSetHardware.BuildPayloadByte(Mode, persistToFlash: false));

        // The verified mode waits for the GETALL readback on the fake clock, then the reconnect finishes and replays TXTAIL.
        await WaitForModeReadbackAsync(second, clock);
        await second.WaitForFramesAsync(3).WaitAsync(Backstop);
        second.Frames[1].Command.Should().Be((KissCommand)NinoTncCommands.GetAllCommand);
        second.Frames[2].Command.Should().Be(KissCommand.TxTail);
        second.Frames.Take(2).Should().NotContain(f => f.Command == KissCommand.Data, "no data frame goes before the mode is set and verified on the new connection");

        NinoTncSerialPort liveDriver = running.NinoTnc.Should().BeOfType<NinoTncSerialPort>().Subject;
        liveDriver.Should().NotBeSameAs(initialDriver, "the node's tools see the new connection's driver after the re-dial");
        var reconnecting = running.LinkState.Should().BeOfType<ReconnectingKissModem>().Subject;
        var livePort = reconnecting.CurrentInner.Should().BeAssignableTo<KissModemPort>().Subject;
        livePort.Driver.Should().BeSameAs(liveDriver, "RunningPort.NinoTnc reads through the reconnect wrapper's current inner port");
        liveDriver.CurrentMode.Should().Be(Mode);

        byte[] frame = UiFrame();
        await running.Transport.SendAsync(frame);
        await second.WaitForFramesAsync(4).WaitAsync(Backstop);
        second.Frames[3].Command.Should().Be(KissCommand.Data);
        second.Frames[3].Payload.Should().Equal(frame);

        // The live driver really is the one on the new connection: a driver query reaches the second pipe and gets its answer.
        (await liveDriver.GetVersionAsync(Backstop)).Should().Be("3.44");
        await second.WaitForFramesAsync(5).WaitAsync(Backstop);
        second.Frames[4].Command.Should().Be((KissCommand)NinoTncCommands.GetVersionCommand);
    }

    [Fact]
    public async Task A_nino_tnc_tcp_port_with_kiss_ackmode_is_paced_over_a_completion_capable_modem_port_and_sends_ackmode()
    {
        var clock = new SignallingTestClock();
        await using var pipe = new LoopbackNinoTncPipe();
        await using var headEnd = HeadEndFor(pipe);
        var config = new TestConfigProvider(Config(headEnd.Address, new KissParams { AckMode = true }));

        await using var supervisor = new PortSupervisor(
            config, TransportFactory.Instance, clock, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("nino-tnc-tcp-ackmode-state"));
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.PortStateChanged += change =>
        {
            if (change.PortId == PortId && change.To == PortState.Up)
            {
                up.TrySetResult();
            }
        };

        Task start = supervisor.StartAsync();
        LoopbackNinoTncPipe.Connection connection = await pipe.ConnectionAsync(0).WaitAsync(Backstop);
        await connection.WaitForFramesAsync(1).WaitAsync(Backstop);
        await WaitForModeReadbackAsync(connection, clock);
        await start.WaitAsync(Backstop);
        await up.Task.WaitAsync(Backstop);
        await connection.WaitForFramesAsync(3).WaitAsync(Backstop);

        RunningPort running = supervisor.GetPort(PortId)!;
        running.Transport.Should().BeOfType<PacingKissModem>(
            "a nino-tnc-tcp port with kiss.ackMode is paced over its completion-capable modem port");
        var reconnecting = running.LinkState.Should().BeOfType<ReconnectingKissModem>().Subject;
        var modemPort = reconnecting.CurrentInner.Should().BeAssignableTo<KissModemPort>().Subject;
        reconnecting.CurrentInner.Should().BeAssignableTo<ITxCompletionTransport>("the port asks the factory for ACKMODE, so the inner port offers completion");
        modemPort.Modem.Capabilities.ExactTransmitted.Should().BeTrue();
        modemPort.Driver.Should().BeSameAs(running.NinoTnc);

        byte[] frame = UiFrame();
        await running.Transport.SendAsync(frame);
        await connection.WaitForFramesAsync(4).WaitAsync(Backstop);
        KissFrame sent = connection.Frames[3];
        sent.Command.Should().Be(KissCommand.AckMode, "the pacing wrapper sends every frame in ACKMODE framing");
        sent.Port.Should().Be(0);
        sent.Payload[2..].Should().Equal(frame);
    }

    private static byte[] UiFrame(byte info = 0x11)
    {
        var bytes = new List<byte>();
        AddAddress(bytes, "M0BBB", 2, last: false);
        AddAddress(bytes, "NODE", 1, last: true);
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
}
