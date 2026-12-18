using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.Kiss.NinoTnc;
using Packet.Kiss.Serial;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.HeadEnd;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A nino-tnc-tcp port behind the host interface over a loopback pipe with the scripted NinoTNC: its shape, the mode bytes before
/// any data frame, the keep-alive poll on an idle pipe, refusal logging with its own endpoint kind, and every KISS factory arm wrapped.
/// </summary>
public sealed class NinoTncTcpPortTests
{
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ModeSettle = TimeSpan.FromSeconds(1.5);
    private const string HeadEndId = "pi-shack";
    private const string DeviceId = "nino0";
    private const byte Mode = 11;

    private static HeadEndDeviceResolver ResolverFor(int tcpPort, StubHeadEndHandler? handler = null)
    {
        handler ??= new StubHeadEndHandler(new HeadEndInventory
        {
            InstanceId = HeadEndId,
            Ports = [new HeadEndPortInfo { Id = DeviceId, TcpPort = tcpPort, Baud = 57600 }],
        });
        return new HeadEndDeviceResolver(
            [new HeadEndConfig { Id = HeadEndId, Address = "127.0.0.1:7300" }],
            _ => new HeadEndClient(new Uri("http://127.0.0.1:7300/"), new HttpClient(handler)));
    }

    private static Task<IAx25Transport> StartCreateAsync(
        TransportFactory factory, int tcpPort, SignallingTestClock time, byte mode,
        bool ackMode = false, bool t1FromTxComplete = false, string callsign = "M0AAA")
        => factory.CreateAsync(
            new NinoTncTcpTransport { HeadEndId = HeadEndId, DeviceId = DeviceId, Mode = mode },
            new TransportOpenContext(callsign, Path.GetTempPath(), ackMode, t1FromTxComplete),
            time,
            ResolverFor(tcpPort));

    // The driver awaits the fake-clock settle between SETHW and GETALL: wait on the clock's signal that the driver created its
    // settle timer, then advance; wait on the GETALL frame signal rather than assuming a scheduling order.
    private static async Task WaitForModeReadbackAsync(Func<int, Task> waitForFramesAsync, SignallingTestClock time)
    {
        Task readback = waitForFramesAsync(2);
        await time.WaitForTimerAsync(ModeSettle).WaitAsync(Backstop);
        time.Advance(ModeSettle);
        await readback.WaitAsync(Backstop);
    }

    private static async Task<(IAx25Transport Transport, LoopbackNinoTncPipe.Connection Connection)> CreatePortAsync(
        TransportFactory factory, LoopbackNinoTncPipe pipe, SignallingTestClock time, byte mode = Mode,
        bool ackMode = false, bool t1FromTxComplete = false, string callsign = "M0AAA")
    {
        Task<IAx25Transport> create = StartCreateAsync(factory, pipe.Port, time, mode, ackMode, t1FromTxComplete, callsign);
        LoopbackNinoTncPipe.Connection connection = await pipe.ConnectionAsync(0).WaitAsync(Backstop);
        await connection.WaitForFramesAsync(1).WaitAsync(Backstop);
        await WaitForModeReadbackAsync(connection.WaitForFramesAsync, time);
        IAx25Transport transport = await create.WaitAsync(Backstop);
        return (transport, connection);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_nino_tnc_tcp_port_is_a_kiss_modem_port_over_the_driver_with_the_kiss_tcp_ackmode_rule(bool ackMode, bool t1FromTxComplete)
    {
        var time = new SignallingTestClock();
        await using var pipe = new LoopbackNinoTncPipe();
        (IAx25Transport transport, LoopbackNinoTncPipe.Connection connection) =
            await CreatePortAsync(TransportFactory.Instance, pipe, time, ackMode: ackMode, t1FromTxComplete: t1FromTxComplete);
        await using IAx25Transport owned = transport;

        var port = transport.Should().BeAssignableTo<KissModemPort>().Subject;
        port.Driver.Should().BeOfType<NinoTncSerialPort>();
        bool exact = ackMode || t1FromTxComplete;
        port.Modem.Capabilities.Should().Be(ModemCapabilities.PlainModem with { ExactTransmitted = exact });
        (transport is ITxCompletionTransport).Should().Be(exact);
        transport.Should().NotBeAssignableTo<ILinkAdvisor>();
        connection.Tnc.Mode.Should().Be(Mode, "the mode is written and verified before the port is returned");
        ((NinoTncSerialPort)port.Driver).CurrentMode.Should().Be(Mode);

        byte[] frame = UiFrame();
        await transport.SendAsync(frame);
        await connection.WaitForFramesAsync(3).WaitAsync(Backstop);
        KissFrame written = connection.Frames[2];
        KissCommand expectedCommand = exact ? KissCommand.AckMode : KissCommand.Data;
        written.Command.Should().Be(expectedCommand);
        written.Port.Should().Be(0);
        byte[] ax25 = written.Command == KissCommand.AckMode ? written.Payload[2..] : written.Payload;
        ax25.Should().Equal(frame);
    }

    [Fact]
    public async Task The_mode_is_written_before_the_first_data_frame()
    {
        var time = new SignallingTestClock();
        await using var pipe = new LoopbackNinoTncPipe();
        Task<IAx25Transport> create = StartCreateAsync(TransportFactory.Instance, pipe.Port, time, Mode);
        LoopbackNinoTncPipe.Connection connection = await pipe.ConnectionAsync(0).WaitAsync(Backstop);

        await connection.WaitForFramesAsync(1).WaitAsync(Backstop);
        connection.Frames.Should().ContainSingle("the mode write is the first thing the port sends");
        connection.Frames[0].Command.Should().Be(KissCommand.SetHardware);
        connection.Frames[0].Payload.Should().Equal(NinoTncSetHardware.BuildPayloadByte(Mode, persistToFlash: false));
        connection.Tnc.Mode.Should().Be(Mode);
        create.IsCompleted.Should().BeFalse("the port waits for the GETALL readback");

        await WaitForModeReadbackAsync(connection.WaitForFramesAsync, time);
        await using IAx25Transport transport = await create.WaitAsync(Backstop);

        byte[] frame = UiFrame();
        await transport.SendAsync(frame);
        await connection.WaitForFramesAsync(3).WaitAsync(Backstop);

        connection.Frames[0].Command.Should().Be(KissCommand.SetHardware);
        connection.Frames[1].Command.Should().Be((KissCommand)NinoTncCommands.GetAllCommand);
        connection.Frames[2].Command.Should().Be(KissCommand.Data);
        connection.Frames[2].Payload.Should().Equal(frame);
        connection.Frames.Take(2).Should().NotContain(f => f.Command == KissCommand.Data, "no data frame goes before the mode is set and verified");
    }

    [Fact]
    public async Task The_keep_alive_poll_is_seen_on_an_idle_pipe()
    {
        var time = new SignallingTestClock();
        await using var pipe = new LoopbackNinoTncPipe();
        (IAx25Transport transport, LoopbackNinoTncPipe.Connection connection) =
            await CreatePortAsync(TransportFactory.Instance, pipe, time);
        await using IAx25Transport owned = transport;

        connection.Frames.Should().HaveCount(2, "bring-up wrote SETHW and GETALL, nothing else");
        Task poll = connection.WaitForFramesAsync(3);
        TimeSpan oneMinute = TimeSpan.FromMinutes(1);

        // The keep-alive loop checks every minute on the fake clock: wait for each one-minute timer it creates, advance that
        // minute, and stop as soon as the GETVER frame signal arrives.
        while (true)
        {
            Task nextTimer = time.WaitForTimerAsync(oneMinute);
            Task completed = await Task.WhenAny(poll, nextTimer).WaitAsync(Backstop);
            if (completed == poll)
            {
                break;
            }

            time.Advance(oneMinute);
        }

        await poll.WaitAsync(Backstop);
        KissFrame probe = connection.Frames[2];
        probe.Command.Should().Be((KissCommand)NinoTncCommands.GetVersionCommand);
        KissEncoder.Encode(probe.Port, probe.Command, probe.Payload).Should().Equal(NinoTncCommands.BuildGetVersionKissFrame());
    }

    [Fact]
    public async Task A_refused_frame_on_a_nino_tnc_tcp_port_is_logged_with_the_right_kind()
    {
        var time = new SignallingTestClock();
        await using var pipe = new LoopbackNinoTncPipe();
        var logs = new CapturingLoggerFactory();
        var factory = new TransportFactory(logs);

        (IAx25Transport transport, _) = await CreatePortAsync(factory, pipe, time);
        await using IAx25Transport owned = transport;

        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var port = transport.Should().BeOfType<KissModemPort>().Which;
        port.Transport.Refused += _ => refused.TrySetResult();
        await transport.SendAsync(new byte[3000]);
        await refused.Task.WaitAsync(Backstop);

        logs.Lines.Should().Contain(l => l.Contains($"KISS port nino-tnc-tcp:{HeadEndId}/{DeviceId}:", StringComparison.Ordinal));
        logs.Lines.Should().NotContain(l => l.Contains("kiss-tcp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_factory_arm_for_a_kiss_kind_returns_a_bare_driver()
    {
        var time = new SignallingTestClock();
        var opened = new List<string>();
        foreach (string kind in KissKinds())
        {
            await using OpenedArm arm = await OpenKissArmAsync(kind, time);
            AssertWrapped(arm.Transport, arm.DriverType);
            opened.Add(kind);
        }

        opened.Should().NotBeEmpty("TransportKinds carries the KISS kinds the factory arms must wrap");
    }

    // Every KISS kind in TransportKinds: serial-kiss, nino-tnc, nino-tnc-tcp (the nino-tnc family) and kiss-tcp.
    private static IEnumerable<string> KissKinds()
        => typeof(TransportKinds)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(kind => kind.Contains("kiss", StringComparison.Ordinal) || kind.StartsWith(TransportKinds.NinoTnc, StringComparison.Ordinal));

    private static async Task<OpenedArm> OpenKissArmAsync(string kind, SignallingTestClock time)
    {
        var context = new TransportOpenContext("M0AAA", Path.GetTempPath());
        switch (kind)
        {
            case TransportKinds.KissTcp:
                {
                    var tcp = new LoopbackTnc();
                    IAx25Transport transport = await TransportFactory.Instance.CreateAsync(
                        new KissTcpTransport { Host = "127.0.0.1", Port = tcp.Port }, context, time);
                    return new OpenedArm(transport, typeof(KissTcpClient), tcp);
                }

            case TransportKinds.SerialKiss:
                {
                    var line = new FakeSerialKissLine();
                    var factory = new TransportFactory(null, (_, _, t) => KissSerialModem.OpenForTest(line, t));
                    IAx25Transport transport = await factory.CreateAsync(
                        new SerialKissTransport { Device = "/dev/fake-kiss", Baud = 9600 }, context, time);
                    return new OpenedArm(transport, typeof(KissSerialModem));
                }

            case TransportKinds.NinoTnc:
                {
                    var line = new ScriptedNinoTncLine();
                    var factory = new TransportFactory(null, (_, _, t) =>
                        NinoTncSerialPort.OpenForTest(KissSerialModem.OpenForTest(line, t), t));
                    Task<IAx25Transport> create = factory.CreateAsync(
                        new NinoTncTransport { Device = "/dev/fake-nino", Baud = 57600, Mode = Mode }, context, time);
                    await line.WaitForFramesAsync(1).WaitAsync(Backstop);
                    await WaitForModeReadbackAsync(line.WaitForFramesAsync, time);
                    return new OpenedArm(await create.WaitAsync(Backstop), typeof(NinoTncSerialPort));
                }

            case TransportKinds.NinoTncTcp:
                {
                    var pipe = new LoopbackNinoTncPipe();
                    Task<IAx25Transport> create = StartCreateAsync(TransportFactory.Instance, pipe.Port, time, Mode);
                    LoopbackNinoTncPipe.Connection connection = await pipe.ConnectionAsync(0).WaitAsync(Backstop);
                    await connection.WaitForFramesAsync(1).WaitAsync(Backstop);
                    await WaitForModeReadbackAsync(connection.WaitForFramesAsync, time);
                    return new OpenedArm(await create.WaitAsync(Backstop), typeof(NinoTncSerialPort), pipe);
                }

            default:
                throw new InvalidOperationException($"the no-bare-driver test has no arm for KISS kind '{kind}'");
        }
    }

    private static void AssertWrapped(IAx25Transport transport, Type driverType)
    {
        var port = transport.Should().BeAssignableTo<KissModemPort>().Subject;
        port.Driver.Should().BeOfType(driverType);
    }

    private sealed class OpenedArm(IAx25Transport transport, Type driverType, IAsyncDisposable? extra = null) : IAsyncDisposable
    {
        public IAx25Transport Transport { get; } = transport;

        public Type DriverType { get; } = driverType;

        public async ValueTask DisposeAsync()
        {
            await Transport.DisposeAsync().ConfigureAwait(false);
            if (extra is not null)
            {
                await extra.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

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
}
