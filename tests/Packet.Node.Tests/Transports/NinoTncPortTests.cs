using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.Kiss.NinoTnc;
using Packet.Kiss.Serial;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Transports;

/// <summary>A nino-tnc port behind the host interface over the driver's scripted serial line: its shape, mode order, identity and parameters.</summary>
public sealed class NinoTncPortTests
{
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ModeSettle = TimeSpan.FromSeconds(1.5);

    private static TransportFactory FactoryFor(ScriptedNinoTncLine line, Action<string, int, TimeProvider?>? seen = null)
        => new(null, (device, baud, time) =>
        {
            seen?.Invoke(device, baud, time);
            KissSerialModem modem = KissSerialModem.OpenForTest(line, time);
            return NinoTncSerialPort.OpenForTest(modem, time);
        });

    private static async Task<IAx25Transport> CreatePortAsync(
        TransportFactory factory, ScriptedNinoTncLine line, FakeTimeProvider time, byte mode, bool ackMode = false, bool t1FromTxComplete = false)
    {
        Task<IAx25Transport> create = factory.CreateAsync(
            new NinoTncTransport { Device = "/dev/fake-nino", Baud = 57600, Mode = mode },
            new TransportOpenContext("M0AAA", Path.GetTempPath(), ackMode, t1FromTxComplete),
            time);
        await line.WaitForFramesAsync(1).WaitAsync(Backstop);
        time.Advance(ModeSettle);
        return await create.WaitAsync(Backstop);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_nino_tnc_port_is_a_kiss_modem_port_over_the_driver_with_the_kiss_tcp_ackmode_rule(bool ackMode, bool t1FromTxComplete)
    {
        var time = new FakeTimeProvider();
        var line = new ScriptedNinoTncLine();
        string? deviceSeen = null;
        int baudSeen = 0;
        TimeProvider? timeSeen = null;
        TransportFactory factory = FactoryFor(line, (device, baud, t) =>
        {
            deviceSeen = device;
            baudSeen = baud;
            timeSeen = t;
        });

        await using IAx25Transport transport = await CreatePortAsync(factory, line, time, mode: 11, ackMode, t1FromTxComplete);

        var port = transport.Should().BeAssignableTo<KissModemPort>().Subject;
        port.Driver.Should().BeOfType<NinoTncSerialPort>();
        bool exact = ackMode || t1FromTxComplete;
        port.Modem.Capabilities.Should().Be(ModemCapabilities.PlainModem with { ExactTransmitted = exact });
        (transport is ITxCompletionTransport).Should().Be(exact);
        transport.Should().NotBeAssignableTo<ILinkAdvisor>();
        (deviceSeen, baudSeen).Should().Be(("/dev/fake-nino", 57600));
        timeSeen.Should().BeSameAs(time);
        line.Mode.Should().Be(11, "the mode is written and verified before the port is returned");
        ((NinoTncSerialPort)port.Driver).CurrentMode.Should().Be((byte)11);

        byte[] frame = UiFrame();
        await transport.SendAsync(frame);
        await line.WaitForFramesAsync(3).WaitAsync(Backstop);
        KissFrame written = line.Frames[2];
        byte[] ax25 = written.Command == KissCommand.AckMode ? written.Payload[2..] : written.Payload;
        written.Port.Should().Be(0);
        ax25.Should().Equal(frame);
    }

    [Fact]
    public async Task The_mode_is_written_before_the_first_data_frame()
    {
        var time = new FakeTimeProvider();
        var line = new ScriptedNinoTncLine();
        TransportFactory factory = FactoryFor(line);

        Task<IAx25Transport> create = factory.CreateAsync(
            new NinoTncTransport { Device = "/dev/fake-nino", Baud = 57600, Mode = 11 },
            new TransportOpenContext("M0AAA", Path.GetTempPath()),
            time);

        await line.WaitForFramesAsync(1).WaitAsync(Backstop);
        line.Frames.Should().ContainSingle("the mode write is the first thing the port sends");
        line.Frames[0].Command.Should().Be(KissCommand.SetHardware);
        line.Frames[0].Payload.Should().Equal(NinoTncSetHardware.BuildPayloadByte(11, persistToFlash: false));
        line.Mode.Should().Be(11);
        create.IsCompleted.Should().BeFalse("the port waits for the GETALL readback");

        time.Advance(ModeSettle);
        await using IAx25Transport transport = await create.WaitAsync(Backstop);

        byte[] frame = UiFrame();
        await transport.SendAsync(frame);
        await line.WaitForFramesAsync(3).WaitAsync(Backstop);

        line.Frames[0].Command.Should().Be(KissCommand.SetHardware);
        line.Frames[1].Command.Should().Be((KissCommand)NinoTncCommands.GetAllCommand);
        line.Frames[2].Command.Should().Be(KissCommand.Data);
        line.Frames[2].Payload.Should().Equal(frame);
        line.Frames.Take(2).Should().NotContain(f => f.Command == KissCommand.Data, "no data frame goes before the mode is set and verified");
    }

    [Fact]
    public async Task Each_kiss_parameter_set_through_the_nino_tnc_port_writes_the_same_bytes_as_on_the_bare_driver()
    {
        var time = new FakeTimeProvider();
        var bareLine = new ScriptedNinoTncLine();
        var portLine = new ScriptedNinoTncLine();
        await using KissSerialModem bareModem = KissSerialModem.OpenForTest(bareLine, time);
        await using NinoTncSerialPort bare = NinoTncSerialPort.OpenForTest(bareModem, time);
        IAx25Transport transport = await CreatePortAsync(FactoryFor(portLine), portLine, time, mode: 11);
        await using IAx25Transport port = transport;
        ICsmaChannelParams throughPort = port.Should().BeAssignableTo<ICsmaChannelParams>().Subject;

        int portMarker = portLine.RawWrites.Count;
        await throughPort.SetTxDelayAsync(40);
        await bare.SetTxDelayAsync(40);
        await throughPort.SetPersistenceAsync(63);
        await bare.SetPersistenceAsync(63);
        await throughPort.SetSlotTimeAsync(10);
        await bare.SetSlotTimeAsync(10);
        await throughPort.SetTxTailAsync(2);
        await bare.SetTxTailAsync(2);

        portLine.RawWrites.Skip(portMarker).Select(Convert.ToHexString).Should().Equal(
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.TxDelay, [40])),
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.Persistence, [63])),
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.SlotTime, [10])),
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.TxTail, [2])));
        portLine.RawWrites.Skip(portMarker).Select(Convert.ToHexString).Should().Equal(bareLine.RawWrites.Select(Convert.ToHexString));
    }

    [Fact]
    public async Task A_refused_frame_on_a_serial_or_nino_tnc_port_is_logged_with_the_right_kind()
    {
        var time = new FakeTimeProvider();

        var serialLogs = new CapturingLoggerFactory();
        var serialLine = new FakeSerialKissLine();
        var serialFactory = new TransportFactory(serialLogs, (_, _, t) => KissSerialModem.OpenForTest(serialLine, t));
        await using IAx25Transport serial = await serialFactory.CreateAsync(
            new SerialKissTransport { Device = "/dev/fake-kiss", Baud = 9600 },
            new TransportOpenContext("M0AAA", Path.GetTempPath()),
            time);
        var serialRefused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        serial.Should().BeOfType<KissModemPort>().Which.Transport.Refused += _ => serialRefused.TrySetResult();
        await serial.SendAsync(new byte[3000]);
        await serialRefused.Task.WaitAsync(Backstop);
        serialLogs.Lines.Should().Contain(l => l.Contains("KISS port serial-kiss:/dev/fake-kiss:", StringComparison.Ordinal));
        serialLogs.Lines.Should().NotContain(l => l.Contains("kiss-tcp", StringComparison.Ordinal));

        var ninoLogs = new CapturingLoggerFactory();
        var ninoLine = new ScriptedNinoTncLine();
        var ninoFactory = new TransportFactory(ninoLogs, (_, _, t) =>
            NinoTncSerialPort.OpenForTest(KissSerialModem.OpenForTest(ninoLine, t), t));
        Task<IAx25Transport> create = ninoFactory.CreateAsync(
            new NinoTncTransport { Device = "/dev/fake-nino", Baud = 57600, Mode = 11 },
            new TransportOpenContext("M0AAA", Path.GetTempPath()),
            time);
        await ninoLine.WaitForFramesAsync(1).WaitAsync(Backstop);
        time.Advance(ModeSettle);
        await using IAx25Transport nino = await create.WaitAsync(Backstop);
        var ninoRefused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nino.Should().BeOfType<KissModemPort>().Which.Transport.Refused += _ => ninoRefused.TrySetResult();
        await nino.SendAsync(new byte[3000]);
        await ninoRefused.Task.WaitAsync(Backstop);
        ninoLogs.Lines.Should().Contain(l => l.Contains("KISS port nino-tnc:/dev/fake-nino:", StringComparison.Ordinal));
        ninoLogs.Lines.Should().NotContain(l => l.Contains("kiss-tcp", StringComparison.Ordinal));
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
