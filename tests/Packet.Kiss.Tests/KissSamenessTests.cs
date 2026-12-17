using Packet.Core;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Kiss;

namespace Packet.Kiss.Tests;

/// <summary>
/// One fixed stack script, run with the listener straight on the KISS driver (today's path) and again through the shim and the modem-neutral transport.
/// The script: connect, a payload each way with the first I frame lost (so T1 runs out and the frame is repeated), disconnect.
/// What each side writes to its TNC, with the fake clock's time at each write (the T1 deadline shows as the time of the repeat), must match.
/// </summary>
public sealed class KissSamenessTests
{
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);
    private static readonly Callsign CallA = new("M0AAA", 1);
    private static readonly Callsign CallB = new("M0BBB", 2);

    [Fact]
    public async Task Default_mode_writes_the_same_bytes_at_the_same_times()
    {
        Run direct = await RunScriptAsync((s, t) => (KissStation.OnDriver(CallA, s[0], t), KissStation.OnDriver(CallB, s[1], t)));
        Run shim = await RunScriptAsync((s, t) => (
            KissStation.OnShim(CallA, s[0], t, new KissPacketModemOptions()),
            KissStation.OnShim(CallB, s[1], t, new KissPacketModemOptions())));

        direct.A.Should().Contain(w => w.Dropped, "the script loses a frame, so T1 ran out");
        direct.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.Data);
        Show(shim.A).Should().Equal(Show(direct.A));
        Show(shim.B).Should().Equal(Show(direct.B));
        shim.Counts[0].Should().Be(direct.Counts[0], "nothing is repeated before the write-based deadline, on either path");
        direct.Counts[1].Should().BeGreaterThan(direct.Counts[0], "T1 runs from the write: the lost frame is repeated between 2.9 s and 3.5 s");
        shim.Counts[1].Should().BeGreaterThan(shim.Counts[0]);
    }

    [Fact]
    public async Task Ackmode_writes_the_same_bytes_at_the_same_times()
    {
        var options = new KissPacketModemOptions { AckMode = true, AckTimeout = TimeSpan.FromSeconds(5) };
        Run paced = await RunScriptAsync((s, t) => (KissStation.OnPacedDriver(CallA, s[0], t), KissStation.OnPacedDriver(CallB, s[1], t)));
        Run shim = await RunScriptAsync((s, t) => (KissStation.OnShim(CallA, s[0], t, options), KissStation.OnShim(CallB, s[1], t, options)));

        paced.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.AckMode, "the pacing wrapper sends every frame in ACKMODE");
        Show(shim.A).Should().Equal(Show(paced.A));
        Show(shim.B).Should().Equal(Show(paced.B));
        shim.Counts[0].Should().Be(paced.Counts[0], "nothing is repeated before the write-based deadline, on either path");
        paced.Counts[1].Should().BeGreaterThan(paced.Counts[0], "T1 runs from the write: the lost frame is repeated between 2.9 s and 3.5 s");
        shim.Counts[1].Should().BeGreaterThan(shim.Counts[0]);
    }

    [Fact]
    public async Task T1_from_tx_complete_alone_writes_the_same_frames_at_the_same_times_in_ackmode_framing()
    {
        var options = new KissPacketModemOptions { AckMode = true };
        Run direct = await RunScriptAsync((s, t) => (
            KissStation.OnDriver(CallA, s[0], t, restartT1: true),
            KissStation.OnDriver(CallB, s[1], t, restartT1: true)), holdEchoes: true, expectRepeatBy35: false);
        Run shim = await RunScriptAsync((s, t) => (
            KissStation.OnShim(CallA, s[0], t, options, restartT1: true),
            KissStation.OnShim(CallB, s[1], t, options, restartT1: true)), holdEchoes: true, expectRepeatBy35: false);

        // Accepted difference 1: the shim writes every frame in ACKMODE framing; the driver used directly does so only for the frames that arm T1.
        shim.A.Should().OnlyContain(w => w.Frame.Command == KissCommand.AckMode);
        shim.B.Should().OnlyContain(w => w.Frame.Command == KissCommand.AckMode);
        KissCommand[] directCommands = [.. direct.A.Concat(direct.B).Select(w => w.Frame.Command).Distinct()];
        directCommands.Should().Contain(KissCommand.Data).And.Contain(KissCommand.AckMode);

        // Apart from that, the same AX.25 frames at the same times.
        ShowAx25(shim.A).Should().Equal(ShowAx25(direct.A));
        ShowAx25(shim.B).Should().Equal(ShowAx25(direct.B));

        // The echo of the lost frame arrives a second after its write, so T1 from the echo (4 s) is told apart from T1 from the write (3 s):
        // nothing is repeated by 3.5 s, and the repeat comes after 4 s, on both paths.
        shim.Counts.Should().Equal(direct.Counts);
        direct.Counts[1].Should().Be(direct.Counts[0], "T1 runs from the echo: nothing is repeated by 3.5 s");
        shim.Counts.Should().Equal(direct.Counts);
    }

    [Fact]
    public async Task Without_echoes_the_shim_still_writes_what_the_direct_path_writes()
    {
        var options = new KissPacketModemOptions { AckMode = true };
        Run direct = await RunScriptAsync(
            (s, t) => (KissStation.OnDriver(CallA, s[0], t, restartT1: true), KissStation.OnDriver(CallB, s[1], t, restartT1: true)),
            echo: false,
            lose: false);
        Run shim = await RunScriptAsync(
            (s, t) => (KissStation.OnShim(CallA, s[0], t, options, restartT1: true), KissStation.OnShim(CallB, s[1], t, options, restartT1: true)),
            echo: false,
            lose: false);

        ShowAx25(shim.A).Should().Equal(ShowAx25(direct.A));
        ShowAx25(shim.B).Should().Equal(ShowAx25(direct.B));
    }

    [Fact]
    public async Task A_frame_repeated_while_its_first_copy_waits_for_an_echo_is_written_once_by_the_shim_and_twice_directly()
    {
        // Accepted difference 2, named literally: under ACKMODE the shim's frame port does not write a frame again while its first copy is outstanding.
        byte[] frame = UiFrame();

        var time = new FakeTimeProvider();
        var relay = new KissTestRelay(time, echoAckMode: false);
        await using (var direct = KissStation.OnDriver(CallA, relay.Clients[0], time, restartT1: true))
        {
            await direct.Stack.SendAsync(frame);
            await direct.Stack.SendAsync(frame);
            await relay.WaitForAsync(w => w.Count(x => x.Side == 0) >= 2);
        }

        relay.WrittenBy(0).Should().HaveCount(2);
        await relay.StopAsync();

        time = new FakeTimeProvider();
        relay = new KissTestRelay(time, echoAckMode: false);
        await using (var shim = KissStation.OnShim(CallA, relay.Clients[0], time, new KissPacketModemOptions { AckMode = true }, restartT1: true))
        {
            await shim.Stack.SendAsync(frame);
            await shim.Stack.SendAsync(frame);
            await shim.Stack.SendAsync(UiFrame(info: 0x22));
            await relay.WaitForAsync(w => w.Count(x => x.Side == 0) >= 2);
        }

        // The second write is the different frame: the repeat of the first was not written.
        relay.WrittenBy(0).Take(2).Select(w => Convert.ToHexString(w.Ax25)).Should().Equal(Convert.ToHexString(frame), Convert.ToHexString(UiFrame(info: 0x22)));
        await relay.StopAsync();
    }

    private static List<string> Show(IReadOnlyList<KissTestRelay.Written> writes)
        => [.. writes.Select(w => $"{w.At:O} {w.Frame.Command} {Convert.ToHexString(w.Frame.Payload)} dropped={w.Dropped}")];

    private static List<string> ShowAx25(IReadOnlyList<KissTestRelay.Written> writes)
        => [.. writes.Select(w => $"{w.At:O} {Convert.ToHexString(w.Ax25)} dropped={w.Dropped}")];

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

    private sealed record Run(IReadOnlyList<KissTestRelay.Written> A, IReadOnlyList<KissTestRelay.Written> B, IReadOnlyList<int> Counts);

    // The fake clock is frozen between steps and the stack runs on other threads: give what a step set going time to finish writing,
    // so that the next look at the writes is of a settled stack. This is a pause for a negative check, not something a healthy result waits on.
    private static async Task SettleAsync()
    {
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(40);
        }
    }

    private static async Task<Run> RunScriptAsync(Func<Stream[], FakeTimeProvider, (KissStation A, KissStation B)> build, bool echo = true, bool lose = true, bool holdEchoes = false, bool expectRepeatBy35 = true)
    {
        var time = new FakeTimeProvider();
        var counts = new List<int>();
        var relay = new KissTestRelay(time, echo) { HoldEchoes = holdEchoes };
        int lost = 0;
        relay.Drop = (side, frame) =>
        {
            byte[] ax25 = frame.Command == KissCommand.AckMode ? frame.Payload[2..] : frame.Payload;
            return lose && side == 0 && ax25.Length > 14 && (ax25[14] & 0x01) == 0 && Interlocked.Exchange(ref lost, 1) == 0;
        };
        (KissStation a, KissStation b) = build(relay.Clients, time);
        await using (a)
        await using (b)
        {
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
            if (lose)
            {
                await relay.WaitForAsync(w => w.Any(x => x.Dropped));

                // The lost I frame was written at the start. One second later its echo (if held) arrives. T1 (3 s) runs from the write, or from the echo
                // when the stack follows completions. Look at the writes just before and after the write-based deadline, then let the later one pass.
                time.Advance(TimeSpan.FromSeconds(1));
                if (holdEchoes)
                {
                    int[] released = await relay.ReleaseEchoesAsync();
                    await a.WaitForCompletionsAsync(released[0]);
                    await b.WaitForCompletionsAsync(released[1]);
                }

                // Nothing is repeated before the write-based deadline (3 s): a negative check, so it settles first.
                await SettleAsync();
                time.Advance(TimeSpan.FromSeconds(1.9));
                await SettleAsync();
                counts.Add(relay.WrittenBy(0).Count);

                // Up to 3.5 s: with T1 from the write the lost frame is repeated (a positive check, waited for on the relay's signal);
                // with T1 from the echo (4 s) nothing is (a negative check, settled).
                time.Advance(TimeSpan.FromSeconds(0.6));
                if (expectRepeatBy35)
                {
                    await relay.WaitForAsync(w => w.Count(x => x.Side == 0) > counts[0]);
                }
                else
                {
                    await SettleAsync();
                }

                counts.Add(relay.WrittenBy(0).Count);

                await SettleAsync();
                time.Advance(TimeSpan.FromSeconds(0.5));
            }

            await gotB.Task.WaitAsync(cts.Token);
            sessionB.PostEvent(new DlDataRequest(new byte[] { 9, 8, 7 }));
            await gotA.Task.WaitAsync(cts.Token);

            // Without echoes the script stops once data has gone both ways: the disconnect adds nothing to the comparison.
            if (echo)
            {
                sessionA.PostEvent(new DlDisconnectRequest());
                await closedA.Task.WaitAsync(cts.Token);
            }
        }

        await relay.StopAsync();
        return new Run(relay.WrittenBy(0), relay.WrittenBy(1), counts);
    }
}
