using Microsoft.Extensions.Logging.Abstractions;
using Packet.Core;
using Packet.Kiss.NinoTnc;
using Packet.Kiss.Serial;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A nino-tnc port brought up by the real supervisor and the real factory over the scripted TNC. The supervisor has to capture the
/// driver from the port's <see cref="KissModemPort.Driver"/> where it used to cast the transport, so every node tool that asks the
/// running port for its NinoTNC gets the driver under the shim; and a serial line that faults must stop the listener, fault the port
/// and retry it.
/// </summary>
public sealed class NinoTncPortSupervisorTests
{
    private const string PortId = "vhf";
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ModeSettle = TimeSpan.FromSeconds(1.5);
    private const byte Mode = 11;

    private static TransportFactory FactoryFor(Func<int, ScriptedNinoTncLine> lineForOpen)
    {
        int opens = 0;
        return new TransportFactory(null, (_, _, time) =>
        {
            int open = Interlocked.Increment(ref opens);
            ScriptedNinoTncLine line = lineForOpen(open);
            KissSerialModem modem = KissSerialModem.OpenForTest(line, time);
            return NinoTncSerialPort.OpenForTest(modem, time);
        });
    }

    private static NodeConfig Config(KissParams? kiss = null) => new()
    {
        Identity = new Identity { Callsign = "NODE-1" },
        Ports =
        [
            new PortConfig
            {
                Id = PortId,
                Enabled = true,
                Transport = new NinoTncTransport { Device = "/dev/fake-nino", Baud = 57600, Mode = Mode },
                Kiss = kiss,
            },
        ],
    };

    [Fact]
    public async Task A_nino_tnc_port_exposes_its_driver_to_the_nodes_tools()
    {
        var clock = new SignallingTestClock();
        var line = new ScriptedNinoTncLine();
        TransportFactory factory = FactoryFor(_ => line);
        var config = new TestConfigProvider(Config());

        await using var supervisor = new PortSupervisor(
            config, factory, clock, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("nino-tnc-tools-state"));
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.PortStateChanged += change =>
        {
            if (change.PortId == PortId && change.To == PortState.Up)
            {
                up.TrySetResult();
            }
        };

        Task start = supervisor.StartAsync();
        await line.WaitForFramesAsync(1).WaitAsync(Backstop);
        await clock.WaitForCreationCountAsync(ModeSettle, 1).WaitAsync(Backstop);
        clock.Advance(ModeSettle);
        await start.WaitAsync(Backstop);
        await up.Task.WaitAsync(Backstop);

        RunningPort running = supervisor.GetPort(PortId)!;
        var port = running.ModemTransport.Should().BeOfType<KissModemPort>().Subject;
        var driver = running.NinoTnc.Should().BeOfType<NinoTncSerialPort>().Subject;
        running.NinoTnc.Should().BeSameAs(port.Driver, "the supervisor captures the NinoTNC from the port's driver, not by casting the transport");
        driver.CurrentMode.Should().Be(Mode);
        driver.CurrentBitRateHz.Should().Be(NinoTncCatalog.TryGetByMode(Mode)!.Value.BitRateHz, "the RSSI wrapper's bit-rate provider reads this same object");
        running.Listener.IsRunning.Should().BeTrue();
        line.Frames.Should().Contain(f => f.Command == Packet.Kiss.KissCommand.TxTail, "the KISS parameters go through the port to the driver on bring-up");
    }

    [Fact]
    public async Task A_nino_tnc_port_with_kiss_ackmode_is_paced_over_a_completion_capable_modem_port_and_sends_ackmode()
    {
        var clock = new SignallingTestClock();
        var line = new ScriptedNinoTncLine();
        TransportFactory factory = FactoryFor(_ => line);
        var config = new TestConfigProvider(Config(new KissParams { AckMode = true }));

        await using var supervisor = new PortSupervisor(
            config, factory, clock, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("nino-tnc-ackmode-state"));
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.PortStateChanged += change =>
        {
            if (change.PortId == PortId && change.To == PortState.Up)
            {
                up.TrySetResult();
            }
        };

        Task start = supervisor.StartAsync();
        await line.WaitForFramesAsync(1).WaitAsync(Backstop);
        await clock.WaitForCreationCountAsync(ModeSettle, 1).WaitAsync(Backstop);
        clock.Advance(ModeSettle);
        await start.WaitAsync(Backstop);
        await up.Task.WaitAsync(Backstop);

        RunningPort running = supervisor.GetPort(PortId)!;
        var paced = running.Transport.Should().BeOfType<PacingKissModem>(
            "a nino-tnc port with kiss.ackMode is paced over its completion-capable modem port").Subject;
        System.Reflection.FieldInfo innerField = typeof(PacingKissModem).GetField(
            "inner", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        KissModemPort modemPort = innerField.GetValue(paced).Should().BeAssignableTo<KissModemPort>().Subject;
        modemPort.Modem.Capabilities.ExactTransmitted.Should().BeTrue(
            "the port asks the factory for ACKMODE, so the KISS shim offers completion");
        modemPort.Driver.Should().BeSameAs(running.NinoTnc);

        byte[] frame = UiFrame();
        int before = line.Frames.Count;
        await running.Transport.SendAsync(frame);
        await line.WaitForFramesAsync(before + 1).WaitAsync(Backstop);
        Packet.Kiss.KissFrame sent = line.Frames[before];
        sent.Command.Should().Be(Packet.Kiss.KissCommand.AckMode, "the pacing wrapper sends every frame in ACKMODE framing");
        sent.Port.Should().Be(0);
        sent.Payload[2..].Should().Equal(frame);
    }

    [Fact]
    public async Task A_nino_tnc_whose_serial_line_throws_ends_with_the_listener_stopped_the_port_faulted_and_retried()
    {
        var clock = new SignallingTestClock();
        var firstLine = new ScriptedNinoTncLine();
        var secondLine = new ScriptedNinoTncLine();
        var secondOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TransportFactory factory = FactoryFor(open =>
        {
            if (open > 1)
            {
                secondOpen.TrySetResult();
                return secondLine;
            }

            return firstLine;
        });
        var config = new TestConfigProvider(Config());

        await using var supervisor = new PortSupervisor(
            config, factory, clock, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("nino-tnc-line-throw-state"));
        int ups = 0;
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.PortStateChanged += change =>
        {
            if (change.PortId != PortId)
            {
                return;
            }

            switch (change.To)
            {
                case PortState.Up:
                    if (Interlocked.Increment(ref ups) == 1)
                    {
                        up.TrySetResult();
                    }
                    else
                    {
                        recovered.TrySetResult();
                    }

                    break;
                case PortState.Faulted:
                    faulted.TrySetResult();
                    break;
                case PortState.Retrying:
                    retrying.TrySetResult();
                    break;
            }
        };

        Task start = supervisor.StartAsync();
        await firstLine.WaitForFramesAsync(1).WaitAsync(Backstop);
        await clock.WaitForCreationCountAsync(ModeSettle, 1).WaitAsync(Backstop);
        clock.Advance(ModeSettle);
        await start.WaitAsync(Backstop);
        await up.Task.WaitAsync(Backstop);
        RunningPort running = supervisor.GetPort(PortId)!;
        running.Listener.IsRunning.Should().BeTrue();

        // Wait for the supervision watchdog to arm its first timer before taking the count: on a
        // loaded box that timer can be created after bring-up reports Up, and counting early
        // would leave the retry wait satisfied by the watchdog timer instead of the retry loop's.
        await clock.WaitForTimerAsync(PortSupervisor.SupervisionInterval).WaitAsync(Backstop);
        int retryTimers = clock.CreatedCount(PortSupervisor.RetryInitialDelay);
        firstLine.FeedThrow(new IOException("device unplugged"));

        await Wait.ForAsync(() => !running.Listener.IsRunning, "the listener notices its pump faulted");
        await supervisor.SuperviseOnceAsync(CancellationToken.None);
        await faulted.Task.WaitAsync(Backstop);
        await retrying.Task.WaitAsync(Backstop);
        supervisor.GetHealth(PortId)!.LastError.Should().Be("listener stopped");

        // The retry loop arms its delay on the fake clock: wait for that timer to be created, then advance once.
        await clock.WaitForCreationCountAsync(PortSupervisor.RetryInitialDelay, retryTimers + 1).WaitAsync(Backstop);
        clock.Advance(PortSupervisor.RetryInitialDelay);
        await secondOpen.Task.WaitAsync(Backstop);
        await secondLine.WaitForFramesAsync(1).WaitAsync(Backstop);
        await clock.WaitForCreationCountAsync(ModeSettle, 2).WaitAsync(Backstop);
        clock.Advance(ModeSettle);
        await recovered.Task.WaitAsync(Backstop);
        supervisor.GetHealth(PortId)!.State.Should().Be(PortState.Up);
        supervisor.GetPort(PortId)!.Listener.IsRunning.Should().BeTrue();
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
