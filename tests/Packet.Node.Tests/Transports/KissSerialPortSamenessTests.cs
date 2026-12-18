using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Kiss;
using Packet.Kiss.Serial;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// The node-level sameness proof for a serial-kiss port behind the host interface. One fixed stack script (connect, a payload each way with
/// the first I frame lost so that T1 runs out and it is repeated, disconnect) is run twice over the driver's fake serial line: with the chain
/// the node built before (<see cref="KissSerialModem"/> straight under the listener) and with the chain the factory builds now
/// (<see cref="KissModemPort"/> in the same place). What each side writes to its serial line, with the fake clock's time at each write, must
/// match in the empty-settings and ackMode plus t1FromTxComplete shapes: serial KISS is plain KISS in both.
/// </summary>
public sealed class KissSerialPortSamenessTests
{
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);
    private static readonly Callsign CallA = new("M0AAA", 1);
    private static readonly Callsign CallB = new("M0BBB", 2);

    [Fact]
    public async Task Empty_kiss_settings_write_the_same_bytes_at_the_same_times()
    {
        Run before = await RunScriptAsync(viaPort: false, ackMode: false, t1FromTxComplete: false);
        Run after = await RunScriptAsync(viaPort: true, ackMode: false, t1FromTxComplete: false);

        before.A.Should().Contain(w => w.Dropped, "the script loses a frame, so T1 ran out");
        before.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data);
        after.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data);
        Show(after.A).Should().Equal(Show(before.A));
        Show(after.B).Should().Equal(Show(before.B));
        after.Counts[0].Should().Be(before.Counts[0], "nothing is repeated before the write-based deadline, on either path");
        before.Counts[1].Should().BeGreaterThan(before.Counts[0], "T1 runs from the write: the lost frame is repeated between 2.9 s and 3.5 s");
        after.Counts[1].Should().BeGreaterThan(after.Counts[0]);
    }

    [Fact]
    public async Task Ackmode_and_t1_from_tx_complete_settings_still_write_the_same_plain_kiss_bytes_at_the_same_times()
    {
        Run before = await RunScriptAsync(viaPort: false, ackMode: true, t1FromTxComplete: true);
        Run after = await RunScriptAsync(viaPort: true, ackMode: true, t1FromTxComplete: true);

        before.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data, "serial KISS never uses ACKMODE framing");
        before.B.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data);
        after.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data);
        after.B.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data);
        Show(after.A).Should().Equal(Show(before.A));
        Show(after.B).Should().Equal(Show(before.B));
        after.Counts[0].Should().Be(before.Counts[0], "nothing is repeated before the write-based deadline, on either path");
        before.Counts[1].Should().BeGreaterThan(before.Counts[0], "T1 runs from the write, as today");
        after.Counts[1].Should().BeGreaterThan(after.Counts[0]);
    }

    private static List<string> Show(IReadOnlyList<SerialKissRelay.Written> writes)
        => [.. writes.Select(w => $"{w.At:O} {w.Frame.Command} {Convert.ToHexString(w.Frame.Payload)} dropped={w.Dropped}")];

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

    private sealed record Run(IReadOnlyList<SerialKissRelay.Written> A, IReadOnlyList<SerialKissRelay.Written> B, IReadOnlyList<int> Counts);

    // The fake clock is frozen between steps and the stack runs on other threads: give what a step set going time to finish writing, so that the
    // next look at the writes is of a settled stack. A bounded window before a negative check, not something a healthy result waits on.
    private static async Task SettleAsync()
    {
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(40);
        }
    }

    private static async Task<Run> RunScriptAsync(bool viaPort, bool ackMode, bool t1FromTxComplete)
    {
        var time = new FakeTimeProvider();
        var counts = new List<int>();
        await using var relay = new SerialKissRelay(time);
        int lost = 0;
        relay.Drop = (side, frame) =>
            side == 0 && frame.Command == KissCommand.Data && frame.Payload.Length > 14
                && (frame.Payload[14] & 0x01) == 0 && Interlocked.Exchange(ref lost, 1) == 0;

        await using NodeStation a = await NodeStation.OpenAsync(relay, 0, CallA, viaPort, ackMode, t1FromTxComplete, time);
        await using NodeStation b = await NodeStation.OpenAsync(relay, 1, CallB, viaPort, ackMode, t1FromTxComplete, time);

        var accepted = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Listener.SessionAccepted += (_, e) => accepted.TrySetResult(e.Session);
        await a.Listener.StartAsync();
        await b.Listener.StartAsync();

        using var cts = new CancellationTokenSource(Backstop);
        Ax25Session sessionA = await a.Listener.ConnectAsync(CallB, CallA, extended: false, preConnectXidNegotiatesSrej: false, cts.Token);
        Ax25Session sessionB = await accepted.Task.WaitAsync(cts.Token);

        var gotB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sessionB.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDataIndication)
            {
                gotB.TrySetResult();
            }
        };
        sessionA.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDataIndication)
            {
                gotA.TrySetResult();
            }

            if (sig is DataLinkDisconnectConfirm or DataLinkDisconnectIndication)
            {
                closedA.TrySetResult();
            }
        };

        sessionA.PostEvent(new DlDataRequest(new byte[] { 1, 2, 3, 4, 5 }));
        await relay.WaitForAsync(w => w.Any(x => x.Dropped));

        // The lost I frame was written at the start. T1 (3 s) runs from the write. Look at the writes just before and after the write-based deadline.
        time.Advance(TimeSpan.FromSeconds(1));
        await SettleAsync();
        time.Advance(TimeSpan.FromSeconds(1.9));
        await SettleAsync();
        counts.Add(relay.WrittenBy(0).Count);

        time.Advance(TimeSpan.FromSeconds(0.6));
        await relay.WaitForAsync(w => w.Count(x => x.Side == 0) > counts[0]);
        counts.Add(relay.WrittenBy(0).Count);

        await SettleAsync();
        time.Advance(TimeSpan.FromSeconds(0.5));

        await gotB.Task.WaitAsync(cts.Token);
        sessionB.PostEvent(new DlDataRequest(new byte[] { 9, 8, 7 }));
        await gotA.Task.WaitAsync(cts.Token);
        sessionA.PostEvent(new DlDisconnectRequest());
        await closedA.Task.WaitAsync(cts.Token);

        return new Run(relay.WrittenBy(0), relay.WrittenBy(1), counts);
    }

    /// <summary>One node port's serial chain over the fake line, built as the supervisor builds it, with the listener on top.</summary>
    private sealed class NodeStation : IAsyncDisposable
    {
        private NodeStation(Callsign call, IAx25Transport transport, FakeTimeProvider time, bool t1FromTxComplete)
        {
            Transport = transport;
            Listener = new Ax25Listener(
                transport,
                new Ax25ListenerOptions { MyCall = call, T1V = TimeSpan.FromSeconds(3), RestartT1OnTxComplete = t1FromTxComplete },
                time);
        }

        public Ax25Listener Listener { get; }

        public IAx25Transport Transport { get; }

        public static async Task<NodeStation> OpenAsync(
            SerialKissRelay relay, int side, Callsign call, bool viaPort, bool ackMode, bool t1FromTxComplete, FakeTimeProvider time)
        {
            FakeSerialKissLine line = relay.LineOf(side);
            IAx25Transport initial;
            if (viaPort)
            {
                var factory = new TransportFactory(null, (_, _, t) => KissSerialModem.OpenForTest(line, t));
                initial = await factory.CreateAsync(
                    new SerialKissTransport { Device = $"FAKE{side}", Baud = 57600 },
                    new TransportOpenContext(call.Base, Path.GetTempPath(), ackMode, t1FromTxComplete),
                    time);
            }
            else
            {
                initial = KissSerialModem.OpenForTest(line, time);
            }

            return new NodeStation(call, initial, time, t1FromTxComplete);
        }

        public async ValueTask DisposeAsync()
        {
            await Listener.DisposeAsync();
            await Transport.DisposeAsync();
        }
    }
}
