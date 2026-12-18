using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Packet.Core;
using Packet.Kiss.Serial;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A serial-kiss port brought up by the real supervisor and the real factory over the driver's fake serial line. When the line faults, the
/// port's <c>ReceiveAsync</c> must fault rather than end cleanly: a clean end leaves the listener thinking it is still running, so the watchdog
/// never faults the port and never retries it.
/// </summary>
public sealed class KissSerialPortSupervisorTests
{
    private const string PortId = "serial";

    [Fact]
    public async Task A_serial_line_that_faults_stops_the_listener_faults_the_port_and_retries_it()
    {
        var clock = new FakeTimeProvider();
        var firstLine = new FakeSerialKissLine();
        var secondLine = new FakeSerialKissLine();
        int opens = 0;
        var secondOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new TransportFactory(null, (_, _, time) =>
        {
            int open = Interlocked.Increment(ref opens);
            if (open > 1)
            {
                secondOpen.TrySetResult();
                return KissSerialModem.OpenForTest(secondLine, time);
            }

            return KissSerialModem.OpenForTest(firstLine, time);
        });
        var config = new TestConfigProvider(new NodeConfig
        {
            Identity = new Identity { Callsign = "NODE-1" },
            Ports =
            [
                new PortConfig
                {
                    Id = PortId,
                    Enabled = true,
                    Transport = new SerialKissTransport { Device = "/dev/fake-kiss", Baud = 57600 },
                },
            ],
        });

        await using var supervisor = new PortSupervisor(
            config, factory, clock, NullLoggerFactory.Instance,
            stateDirectory: TestPaths.NewDirectory("serial-line-end-state"));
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

        await supervisor.StartAsync();
        await up.Task.WaitAsync(TimeSpan.FromSeconds(30));
        RunningPort running = supervisor.GetPort(PortId)!;
        running.Listener.IsRunning.Should().BeTrue();

        firstLine.FeedThrow(new IOException("device unplugged"));

        await Wait.ForAsync(() => !running.Listener.IsRunning, "the listener notices its pump faulted");
        await supervisor.SuperviseOnceAsync(CancellationToken.None);
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await retrying.Task.WaitAsync(TimeSpan.FromSeconds(30));
        supervisor.GetHealth(PortId)!.LastError.Should().Be("listener stopped");

        // The retry loop's delay runs on the fake clock and its task starts on the thread pool: nudge the clock until it dials again.
        for (int i = 0; i < 40 && !secondOpen.Task.IsCompleted; i++)
        {
            clock.Advance(PortSupervisor.RetryInitialDelay);
            await Task.Delay(25);
        }

        await secondOpen.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        supervisor.GetHealth(PortId)!.State.Should().Be(PortState.Up);
        supervisor.GetPort(PortId)!.Listener.IsRunning.Should().BeTrue();
        opens.Should().Be(2);
    }
}
