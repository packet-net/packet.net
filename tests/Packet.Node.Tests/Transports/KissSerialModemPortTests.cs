using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.Kiss.Serial;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;

namespace Packet.Node.Tests.Transports;

/// <summary>A serial-kiss port behind the host interface over the driver's fake serial line: its shape, identity, parameters and a line that ends.</summary>
public sealed class KissSerialModemPortTests
{
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

    private static TransportFactory FactoryFor(FakeSerialKissLine line, Action<string, int, TimeProvider?>? seen = null)
        => new(null, (device, baud, time) =>
        {
            seen?.Invoke(device, baud, time);
            return KissSerialModem.OpenForTest(line, time);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_serial_kiss_port_never_uses_ackmode_whatever_its_settings(bool ackMode, bool t1FromTxComplete)
    {
        var time = new FakeTimeProvider();
        var line = new FakeSerialKissLine();
        string? deviceSeen = null;
        int baudSeen = 0;
        TimeProvider? timeSeen = null;
        TransportFactory factory = FactoryFor(line, (device, baud, t) =>
        {
            deviceSeen = device;
            baudSeen = baud;
            timeSeen = t;
        });

        await using IAx25Transport transport = await factory.CreateAsync(
            new SerialKissTransport { Device = "/dev/fake-kiss", Baud = 9600 },
            new TransportOpenContext("M0AAA", Path.GetTempPath(), ackMode, t1FromTxComplete),
            time);

        var port = transport.Should().BeOfType<KissModemPort>().Subject;
        port.Driver.Should().BeOfType<KissSerialModem>();
        port.Modem.Capabilities.Should().Be(ModemCapabilities.PlainModem);
        transport.Should().NotBeAssignableTo<ITxCompletionTransport>();
        transport.Should().NotBeAssignableTo<ILinkAdvisor>();
        (deviceSeen, baudSeen).Should().Be(("/dev/fake-kiss", 9600));
        timeSeen.Should().BeSameAs(time);

        await transport.SendAsync(UiFrame());
        await line.WaitForWriteAsync(w => w.Count == 1);
        line.Writes.Should().ContainSingle().Which.Should().Equal(KissEncoder.Encode(0, KissCommand.Data, UiFrame()));
    }

    [Fact]
    public async Task The_node_callsign_is_the_serial_modems_identity_and_frames_are_sent()
    {
        var time = new FakeTimeProvider();
        var line = new FakeSerialKissLine();
        await using IAx25Transport transport = await FactoryFor(line).CreateAsync(
            new SerialKissTransport { Device = "/dev/fake-kiss" },
            new TransportOpenContext("M0AAA", Path.GetTempPath()),
            time);

        await transport.SendAsync(UiFrame());
        await line.WaitForWriteAsync(w => w.Count == 1);

        line.Writes.Single().Should().Equal(KissEncoder.Encode(0, KissCommand.Data, UiFrame()));
    }

    [Fact]
    public async Task Each_kiss_parameter_set_through_the_serial_port_writes_the_same_bytes_as_on_the_bare_driver()
    {
        var time = new FakeTimeProvider();
        var bareLine = new FakeSerialKissLine();
        var portLine = new FakeSerialKissLine();
        await using KissSerialModem bare = KissSerialModem.OpenForTest(bareLine, time);
        await using IAx25Transport transport = await FactoryFor(portLine).CreateAsync(
            new SerialKissTransport { Device = "/dev/fake-kiss" },
            new TransportOpenContext("M0AAA", Path.GetTempPath()),
            time);
        ICsmaChannelParams throughPort = transport.Should().BeAssignableTo<ICsmaChannelParams>().Subject;

        await throughPort.SetTxDelayAsync(40);
        await bare.SetTxDelayAsync(40);
        await throughPort.SetPersistenceAsync(63);
        await bare.SetPersistenceAsync(63);
        await throughPort.SetSlotTimeAsync(10);
        await bare.SetSlotTimeAsync(10);
        await throughPort.SetTxTailAsync(2);
        await bare.SetTxTailAsync(2);

        portLine.Writes.Select(w => Convert.ToHexString(w)).Should().Equal(
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.TxDelay, [40])),
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.Persistence, [63])),
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.SlotTime, [10])),
            Convert.ToHexString(KissEncoder.Encode(0, KissCommand.TxTail, [2])));
        portLine.Writes.Select(w => Convert.ToHexString(w)).Should().Equal(bareLine.Writes.Select(w => Convert.ToHexString(w)));
    }

    [Fact]
    public async Task A_serial_line_that_ends_closes_the_port_as_it_does_today()
    {
        var time = new FakeTimeProvider();
        var line = new FakeSerialKissLine();
        await using IAx25Transport transport = await FactoryFor(line).CreateAsync(
            new SerialKissTransport { Device = "/dev/fake-kiss" },
            new TransportOpenContext("M0AAA", Path.GetTempPath()),
            time);
        var port = transport.Should().BeOfType<KissModemPort>().Subject;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        port.Modem.Closed += () => closed.TrySetResult();

        await using IAsyncEnumerator<Ax25InboundFrame> receive = port.ReceiveAsync().GetAsyncEnumerator();
        Task<bool> moving = receive.MoveNextAsync().AsTask();

        line.FeedThrow(new IOException("device unplugged"));

        await closed.Task.WaitAsync(Backstop);
        var receiveFault = async () =>
        {
            await moving.WaitAsync(Backstop);
        };
        await receiveFault.Should().ThrowAsync<KissLinkClosedException>().WithMessage("KISS link closed");
        port.Transport.IsClosed.Should().BeTrue();
        var act = async () => await transport.SendAsync(UiFrame());
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("modem closed");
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
