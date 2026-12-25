using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.Ax25.Transport;
using Packet.ModemHost;
using FacetPathState = Packet.Ax25.Transport.LinkPathState;
using ModemPathState = Packet.ModemHost.LinkPathState;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>
/// The transport's contract on a fake modem and a fake clock: the receive bracket, its bound, the advice and completion it offers the stack, the one outstanding copy of a frame and the refusal it reports.
/// Nothing here waits on real time; every wait is on an event or a completed task, under a bounded guard.
/// </summary>
public class ModemAx25TransportTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private const string Caller = "G4ABC-1";

    private sealed class Rig : IAsyncDisposable
    {
        public Rig(Action<FakePacketModem>? configure = null)
        {
            Time = new FakeTimeProvider(Start);
            Modem = new FakePacketModem { NowSeconds = 100.0 };
            configure?.Invoke(Modem);
            Port = ModemFramePort.Attach(Modem);
            Transport = new ModemAx25Transport(Port, Modem, Time);
        }

        public FakePacketModem Modem { get; }

        public FakeTimeProvider Time { get; }

        public ModemFramePort Port { get; }

        public ModemAx25Transport Transport { get; }

        public static LinkAddress CallerAddress => LinkAddress.FromAscii(Caller);

        public static byte[] DataFrame(int ns, int infoLength = 20) =>
            FramePortFrames.I("M0XYZ-1", Caller, ns: (byte)ns, nr: 0, infoLength: infoLength);

        public void ReceiveFrame(byte[] frame)
        {
            Modem.RaiseReceived(new ReceivedEvent(
                frame,
                CallerAddress,
                LinkProtocol.Ax25Frame,
                Addressing.ToThisStation,
                LinkAddress.FromAscii("M0XYZ-1"),
                -5.0));
        }

        public async ValueTask DisposeAsync()
        {
            await Transport.DisposeAsync();
            Port.Dispose();
        }
    }

    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(Guard);

    private static async Task<bool> NextAsync(IAsyncEnumerator<Ax25InboundFrame> frames) =>
        await frames.MoveNextAsync().AsTask().WaitAsync(Guard);

    private static async Task<Exception> FaultAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Guard);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("the task did not fault within the guard");
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("the task did not fault");
    }

    private static async Task<bool> StopPendingAsync(ValueTask<bool> pending, CancellationTokenSource stop)
    {
        stop.Cancel();
        return await pending.AsTask().WaitAsync(Guard);
    }

    [Fact]
    public async Task A_close_is_raised_after_the_bursts_frames_with_busy_falling_first()
    {
        await using var rig = new Rig();
        var log = new List<string>();
        rig.Transport.BusyChanged += () => log.Add(rig.Transport.Busy ? "busy" : "idle");
        rig.Transport.BurstFinished += finished => log.Add($"finished {finished.From} {finished.Decoded}");
        byte[] first = Rig.DataFrame(0);
        byte[] second = Rig.DataFrame(1);

        rig.Modem.RaiseChannelBusy(new ChannelBusyEvent(true));
        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 100.0));
        rig.ReceiveFrame(first);
        rig.ReceiveFrame(second);
        rig.Modem.RaiseBurstFinished(new BurstFinishedEvent(Rig.CallerAddress, true));
        rig.Modem.RaiseChannelBusy(new ChannelBusyEvent(false));

        rig.Transport.Busy.Should().BeTrue("the burst's frames are still with the stack");
        log.Should().Equal(["busy"], "the channel's busy and the burst's bracket are one level");

        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = rig.Transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();

        (await NextAsync(frames)).Should().BeTrue();
        frames.Current.Ax25.ToArray().Should().Equal(first);
        frames.Current.PortId.Should().Be((byte)0);
        frames.Current.ReceivedAt.Should().Be(Start);
        log.Add("frame 1");

        (await NextAsync(frames)).Should().BeTrue();
        frames.Current.Ax25.ToArray().Should().Equal(second);
        log.Add("frame 2");
        rig.Transport.Busy.Should().BeTrue("the stack has not come back for the next frame after the burst's last");
        log.Should().Equal(["busy", "frame 1", "frame 2"]);

        ValueTask<bool> pending = frames.MoveNextAsync();
        log.Should().Equal(["busy", "frame 1", "frame 2", "idle", "finished G4ABC-1 True"], "busy falls before the close, and both only after the burst's frames");
        rig.Transport.Busy.Should().BeFalse();
        (await StopPendingAsync(pending, stop)).Should().BeFalse();
    }

    [Fact]
    public async Task With_the_pump_held_the_close_and_busy_wait_for_the_stack_to_come_back()
    {
        await using var rig = new Rig();
        var log = new List<string>();
        rig.Transport.BusyChanged += () => log.Add(rig.Transport.Busy ? "busy" : "idle");
        int finished = 0;
        rig.Transport.BurstFinished += _ => finished++;

        rig.Modem.RaiseChannelBusy(new ChannelBusyEvent(true));
        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 100.0));
        rig.ReceiveFrame(Rig.DataFrame(0));
        rig.ReceiveFrame(Rig.DataFrame(1));
        rig.Modem.RaiseBurstFinished(new BurstFinishedEvent(Rig.CallerAddress, true));
        rig.Modem.RaiseChannelBusy(new ChannelBusyEvent(false));

        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = rig.Transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();

        (await NextAsync(frames)).Should().BeTrue();
        rig.Transport.Busy.Should().BeTrue();
        finished.Should().Be(0, "the stack has not been through the burst's frames");
        rig.Transport.Describe().Should().Be("started=True parked=False queued=1 closes=1 brackets=1 heardByHost=2 consumed=0 reported=0 completed=0 outstanding=0");

        (await NextAsync(frames)).Should().BeTrue();
        rig.Transport.Busy.Should().BeTrue("the channel is quiet and the burst is closed, but the stack is still inside the second frame");
        finished.Should().Be(0);
        rig.Transport.Describe().Should().Be("started=True parked=False queued=0 closes=1 brackets=1 heardByHost=2 consumed=1 reported=0 completed=0 outstanding=0");

        ValueTask<bool> pending = frames.MoveNextAsync();
        rig.Transport.Busy.Should().BeFalse();
        finished.Should().Be(1, "one close, once the stack came back for the next frame");
        log.Should().Equal(["busy", "idle"]);
        rig.Transport.AtRest.Should().BeTrue();
        rig.Transport.Describe().Should().Be("started=True parked=True queued=0 closes=0 brackets=0 heardByHost=2 consumed=2 reported=0 completed=0 outstanding=0");
        (await StopPendingAsync(pending, stop)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_the_pump_parked_the_frames_of_two_bursts_reach_the_stack_before_each_close(bool stackHeldInFirstFrame)
    {
        await using var rig = new Rig();
        LinkAddress other = LinkAddress.FromAscii("G4DEF-2");
        var log = new List<string>();
        var gate = new Lock();
        void Add(string entry)
        {
            lock (gate)
            {
                log.Add(entry);
            }
        }

        int closes = 0;
        var bothClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Transport.BurstFinished += finished =>
        {
            Add($"finished {finished.From}");
            if (Interlocked.Increment(ref closes) == 2)
            {
                bothClosed.TrySetResult();
            }
        };

        using var release = new SemaphoreSlim(0);
        using var stop = new CancellationTokenSource();
        Task<bool> parked = AtRestAsync(rig.Transport);
        Task pump = Task.Run(async () =>
        {
            bool first = true;
            await foreach (Ax25InboundFrame frame in rig.Transport.ReceiveAsync(stop.Token))
            {
                Add($"frame {frame.Ax25.Span[^1]}");
                if (stackHeldInFirstFrame && first)
                {
                    first = false;
                    await release.WaitAsync(Guard);
                }
            }
        });
        (await parked).Should().BeTrue("the pump parks before the burst arrives");

        // The modem's order: the header, the burst's datagrams, its close, all on the modem's thread; then a second station's burst straight after.
        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 100.5));
        rig.ReceiveFrame(Tagged(1));
        rig.ReceiveFrame(Tagged(2));
        rig.ReceiveFrame(Tagged(3));
        rig.Modem.RaiseBurstFinished(new BurstFinishedEvent(Rig.CallerAddress, true));
        rig.Modem.RaiseReceiving(new ReceivingEvent(other, 101.0));
        rig.Modem.RaiseReceived(new ReceivedEvent(Tagged(4), other, LinkProtocol.Ax25Frame, Addressing.ToThisStation, LinkAddress.FromAscii("M0XYZ-1"), -5.0));
        rig.Modem.RaiseBurstFinished(new BurstFinishedEvent(other, true));
        release.Release();

        await bothClosed.Task.WaitAsync(Guard);
        (await AtRestAsync(rig.Transport)).Should().BeTrue();
        string[] seen;
        lock (gate)
        {
            seen = [.. log];
        }

        seen.Should().Equal(["frame 1", "frame 2", "frame 3", "finished G4ABC-1", "frame 4", "finished G4DEF-2"], "each close follows every frame of its burst, and comes once");
        rig.Transport.Busy.Should().BeFalse();
        rig.Transport.Describe().Should().Be("started=True parked=True queued=0 closes=0 brackets=0 heardByHost=4 consumed=4 reported=0 completed=0 outstanding=0");
        stop.Cancel();
        await pump.WaitAsync(Guard);

        static byte[] Tagged(byte last)
        {
            byte[] frame = Rig.DataFrame(last);
            frame[^1] = last;
            return frame;
        }
    }

    /// <summary>Waits on the transport's change signal, never on time, until it is at rest; false if the guard runs out first.</summary>
    private static async Task<bool> AtRestAsync(ModemAx25Transport transport)
    {
        using var guard = new CancellationTokenSource(Guard);
        while (true)
        {
            Task changed = transport.Changed();
            if (transport.AtRest)
            {
                return true;
            }

            try
            {
                await changed.WaitAsync(guard.Token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    [Fact]
    public async Task The_bound_is_measured_to_the_millisecond_and_releases_busy_with_one_warning()
    {
        await using var rig = new Rig();
        var warnings = new List<string>();
        rig.Transport.Warning += warnings.Add;
        var log = new List<string>();
        rig.Transport.BusyChanged += () => log.Add(rig.Transport.Busy ? "busy" : "idle");

        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 101.25));

        rig.Transport.Busy.Should().BeTrue();
        log.Should().Equal(["busy"]);
        rig.Time.Advance(TimeSpan.FromSeconds(16) + TimeSpan.FromMilliseconds(249));
        rig.Transport.Busy.Should().BeTrue("one millisecond before the bound");
        warnings.Should().BeEmpty();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        rig.Transport.Busy.Should().BeFalse("at the bound");
        warnings.Should().Equal(["1 received burst(s) not finished 15 s after their end: timers released, the acknowledgement timer will answer"]);
        log.Should().Equal(["busy", "idle"]);

        rig.Time.Advance(TimeSpan.FromSeconds(60));
        warnings.Should().HaveCount(1);
        log.Should().Equal(["busy", "idle"]);
    }

    [Fact]
    public async Task A_bound_timer_that_fires_early_is_pointed_at_what_is_left()
    {
        await using var rig = new Rig();
        var warnings = new List<string>();
        rig.Transport.Warning += warnings.Add;
        int busyChanges = 0;
        rig.Transport.BusyChanged += () => busyChanges++;

        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 100.0));
        rig.Transport.Busy.Should().BeTrue();
        busyChanges.Should().Be(1);

        rig.Time.AdjustTime(Start - TimeSpan.FromSeconds(5));
        rig.Time.Advance(TimeSpan.FromSeconds(15));
        rig.Time.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(10));
        rig.Transport.Busy.Should().BeTrue("the bound fired 5 s early by the transport's clock and was pointed at what was left");
        warnings.Should().BeEmpty();
        busyChanges.Should().Be(1);

        rig.Time.Advance(TimeSpan.FromSeconds(4) + TimeSpan.FromMilliseconds(999));
        rig.Transport.Busy.Should().BeTrue("one millisecond before the deadline");
        warnings.Should().BeEmpty();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        rig.Transport.Busy.Should().BeFalse("at the deadline the re-armed bound releases the burst");
        warnings.Should().Equal(["1 received burst(s) not finished 15 s after their end: timers released, the acknowledgement timer will answer"]);
        busyChanges.Should().Be(2);
    }

    [Fact]
    public async Task A_late_close_after_the_bound_is_ignored()
    {
        await using var rig = new Rig();
        var finished = new List<LinkBurstFinished>();
        rig.Transport.BurstFinished += finished.Add;
        var warnings = new List<string>();
        rig.Transport.Warning += warnings.Add;

        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 100.0));
        rig.Time.Advance(TimeSpan.FromSeconds(15));
        warnings.Should().ContainSingle();
        rig.Transport.Busy.Should().BeFalse();

        rig.Modem.RaiseBurstFinished(new BurstFinishedEvent(Rig.CallerAddress, true));

        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = rig.Transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();
        ValueTask<bool> pending = frames.MoveNextAsync();
        finished.Should().BeEmpty("the close belonged to a burst the bound had already dropped");
        (await StopPendingAsync(pending, stop)).Should().BeFalse();
    }

    [Fact]
    public async Task A_burst_opened_after_the_bound_is_not_mistaken_for_the_dropped_one()
    {
        await using var rig = new Rig();
        var finished = new List<LinkBurstFinished>();
        rig.Transport.BurstFinished += finished.Add;
        var warnings = new List<string>();
        rig.Transport.Warning += warnings.Add;

        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 100.0));
        rig.Time.Advance(TimeSpan.FromSeconds(15));
        rig.Transport.Busy.Should().BeFalse();
        warnings.Should().ContainSingle();

        rig.Modem.RaiseReceiving(new ReceivingEvent(Rig.CallerAddress, 100.0));
        rig.Transport.Busy.Should().BeTrue("a newer burst is open");

        rig.Modem.RaiseBurstFinished(new BurstFinishedEvent(Rig.CallerAddress, true));
        rig.Transport.Busy.Should().BeTrue("the late close of the older dropped burst is ignored and does not release the newer burst");
        finished.Should().BeEmpty();

        rig.Modem.RaiseBurstFinished(new BurstFinishedEvent(Rig.CallerAddress, true));
        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = rig.Transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();
        ValueTask<bool> pending = frames.MoveNextAsync();
        finished.Should().Equal([new LinkBurstFinished(Caller, true)]);
        rig.Transport.Busy.Should().BeFalse();
        (await StopPendingAsync(pending, stop)).Should().BeFalse();
    }

    [Fact]
    public async Task Advice_is_copied_from_the_snapshot_and_follows_link_state_with_every_field_mapped()
    {
        LinkAddress peer = LinkAddress.FromAscii("M0XYZ-1");
        LinkStateEvent snapshot = new(
            peer, true, 2, 2400.0, 1200.0, 150, LinkKnowledge.OwnEstimate, 1.5, false, 100, 0.2, 0.4, ModemPathState.BeingQueried);
        await using var rig = new Rig(modem => modem.SnapshotResult = [snapshot]);

        LinkAdvice expectedSnapshot = new(
            "M0XYZ-1", true, 2400.0, 1200.0, 150, 100, 0.2, 0.4, FacetPathState.BeingQueried);
        rig.Transport.AdviceFor("M0XYZ-1").Should().Be(expectedSnapshot);
        rig.Transport.AdviceFor("m0xyz-1").Should().Be(expectedSnapshot, "the peer is looked up by its key");
        rig.Transport.AdviceFor("NOBODY-9").Should().BeNull();
        rig.Transport.AdviceFor("").Should().BeNull();

        var raised = new List<LinkAdvice>();
        rig.Transport.AdviceChanged += raised.Add;
        raised.Should().BeEmpty("the constructor's copy from the snapshot is not a change");

        rig.Modem.RaiseLinkState(snapshot with { PathState = ModemPathState.Up, BurstRoom = 110 });
        LinkAdvice up = new("M0XYZ-1", true, 2400.0, 1200.0, 150, 110, 0.2, 0.4, FacetPathState.Up);
        raised.Should().Equal([up]);
        rig.Transport.AdviceFor("M0XYZ-1").Should().Be(up);

        rig.Modem.RaiseLinkState(snapshot with { PathState = ModemPathState.Up, BurstRoom = 110 });
        raised.Should().HaveCount(1, "unchanged advice is not raised again");

        rig.Modem.RaiseLinkState(snapshot with { PathState = ModemPathState.Gone, BurstRoom = 111 });
        rig.Modem.RaiseLinkState(snapshot with { PathState = null, Gone = true, BurstRoom = 112 });
        rig.Modem.RaiseLinkState(snapshot with { PathState = null, Gone = false, BurstRoom = 113 });
        raised.Should().Equal(
            up,
            new LinkAdvice("M0XYZ-1", true, 2400.0, 1200.0, 150, 111, 0.2, 0.4, FacetPathState.Gone),
            new LinkAdvice("M0XYZ-1", true, 2400.0, 1200.0, 150, 112, 0.2, 0.4, FacetPathState.Gone),
            new LinkAdvice("M0XYZ-1", true, 2400.0, 1200.0, 150, 113, 0.2, 0.4, FacetPathState.Unknown));

        rig.Modem.RaiseLinkState(snapshot with { Address = LinkAddress.Everyone, BurstRoom = 114 });
        rig.Modem.RaiseLinkState(snapshot with { Address = LinkAddress.FromKey(0x12345678), BurstRoom = 115 });
        raised.Should().HaveCount(4, "an address with no peer behind it gives no advice");
    }

    [Fact]
    public async Task A_completion_carries_the_reply_wait_upper_of_its_burst_and_the_times_from_the_clock()
    {
        await using var rig = new Rig();
        byte[] frame = Rig.DataFrame(0);
        rig.Time.Advance(TimeSpan.FromSeconds(3));
        Task<TxCompletion> completion = rig.Transport.SendAwaitingCompletionAsync(frame);

        rig.Modem.Sends.Should().ContainSingle();
        FakePacketModem.SendCall call = rig.Modem.Sends[0];
        call.Datagram.Should().Equal(frame);
        call.To.Should().Be(LinkAddress.FromAscii("M0XYZ-1"));
        call.From.Should().Be(LinkAddress.FromAscii(Caller));
        call.Protocol.Should().Be((byte)0x00);
        call.Tag.Should().Be(new HostTag(1));
        call.ReportWanted.Should().BeFalse();
        call.Priority.Should().Be(SendPriority.Ordinary);
        completion.IsCompleted.Should().BeFalse();

        rig.Time.Advance(TimeSpan.FromSeconds(2));
        rig.Modem.RaiseTransmitted(new TransmittedEvent(
            new HostTag(1), LinkAddress.FromAscii("M0XYZ-1"), 4, 2, 2400, 0.5, 10, 0.2, 0.75));

        TxCompletion done = await Within(completion);
        done.Queued.Should().Be(Start + TimeSpan.FromSeconds(3));
        done.Completed.Should().Be(Start + TimeSpan.FromSeconds(5));
        done.Elapsed.Should().Be(TimeSpan.FromSeconds(2));
        done.ReplyWaitUpper.Should().Be(TimeSpan.FromSeconds(0.75));
    }

    [Fact]
    public async Task A_frame_equal_to_one_still_outstanding_is_not_sent_again()
    {
        await using var rig = new Rig();
        byte[] frame = Rig.DataFrame(0);
        byte[] other = Rig.DataFrame(1);

        Task<TxCompletion> first = rig.Transport.SendAwaitingCompletionAsync(frame);
        Task<TxCompletion> repeat = rig.Transport.SendAwaitingCompletionAsync(frame);
        Task<TxCompletion> different = rig.Transport.SendAwaitingCompletionAsync(other);

        rig.Modem.Sends.Should().HaveCount(2, "one datagram for the two equal frames and one for the other");
        rig.Modem.Sends.Select(s => s.Tag.Value).Should().Equal([1L, 2L]);
        rig.Modem.Sends[0].Datagram.Should().Equal(frame);
        rig.Modem.Sends[1].Datagram.Should().Equal(other);
        rig.Transport.Describe().Should().Contain("outstanding=2");

        rig.Modem.RaiseTransmitted(new TransmittedEvent(
            new HostTag(2), LinkAddress.FromAscii("M0XYZ-1"), 2, null, 0, 0, 2, 0.1, 0.3));
        rig.Modem.RaiseTransmitted(new TransmittedEvent(
            new HostTag(1), LinkAddress.FromAscii("M0XYZ-1"), 1, null, 0, 0, 1, 0.2, 0.4));

        TxCompletion firstDone = await Within(first);
        TxCompletion repeatDone = await Within(repeat);
        TxCompletion otherDone = await Within(different);
        firstDone.ReplyWaitUpper.Should().Be(TimeSpan.FromSeconds(0.4));
        repeatDone.ReplyWaitUpper.Should().Be(TimeSpan.FromSeconds(0.4));
        firstDone.Completed.Should().Be(Start);
        repeatDone.Completed.Should().Be(firstDone.Completed, "the repeat ends with the original");
        firstDone.Queued.Should().Be(Start);
        repeatDone.Queued.Should().Be(Start);
        otherDone.ReplyWaitUpper.Should().Be(TimeSpan.FromSeconds(0.3));

        Task<TxCompletion> again = rig.Transport.SendAwaitingCompletionAsync(frame);
        rig.Modem.Sends.Should().HaveCount(3, "after the original went, an equal frame is a new frame");
        rig.Modem.Sends[2].Tag.Value.Should().Be(3L);
        rig.Modem.RaiseTransmitted(new TransmittedEvent(
            new HostTag(3), LinkAddress.FromAscii("M0XYZ-1"), 3, null, 0, 0, 3, 0.2, 0.4));
        (await Within(again)).ReplyWaitUpper.Should().Be(TimeSpan.FromSeconds(0.4));
    }

    [Fact]
    public async Task A_refused_frame_faults_its_task_and_raises_Refused_with_the_ports_text()
    {
        LinkAddress destination = LinkAddress.FromAscii("M0XYZ-1");
        await using var rig = new Rig(modem =>
        {
            modem.SendAnswer = SendResult.TooLarge;
            modem.SnapshotResult =
            [
                new LinkStateEvent(
                    destination, true, 2, 2400.0, 2400.0, 150, LinkKnowledge.OwnEstimate, 1.5, false, 100, 0.2, 0.4, ModemPathState.Up),
            ];
        });
        const string ExpectedText = "frame too large for one burst to M0XYZ-1 now (150 bytes room), not sent";
        var reasons = new List<string>();
        var refused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Transport.Refused += reason =>
        {
            reasons.Add(reason);
            refused.TrySetResult(reason);
        };

        Task<TxCompletion> sent = rig.Transport.SendAwaitingCompletionAsync(Rig.DataFrame(0));

        Exception fault = await FaultAsync(sent);
        fault.Should().BeOfType<InvalidOperationException>();
        await refused.Task.WaitAsync(Guard);
        fault.Message.Should().Be(ExpectedText);
        reasons.Should().Equal([ExpectedText]);
        rig.Modem.Sends.Should().ContainSingle();
        rig.Transport.Describe().Should().Contain("outstanding=0");
    }

    [Fact]
    public async Task A_bad_argument_faults_the_send_and_raises_Refused_with_the_library_one_line_message_and_keeps_the_inner_exception()
    {
        const string LibraryMessage = "The datagram is empty.";
        var refusal = new ArgumentException(LibraryMessage, "datagram");
        await using var rig = new Rig(modem => modem.SendException = refusal);
        var reasons = new List<string>();
        var refused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Transport.Refused += reason =>
        {
            reasons.Add(reason);
            refused.TrySetResult(reason);
        };

        Task<TxCompletion> sent = rig.Transport.SendAwaitingCompletionAsync(Rig.DataFrame(0));

        Exception fault = await FaultAsync(sent);
        fault.Should().BeOfType<InvalidOperationException>();
        fault.Message.Should().Be(LibraryMessage);
        fault.InnerException.Should().BeSameAs(refusal);
        await refused.Task.WaitAsync(Guard);
        reasons.Should().Equal([LibraryMessage]);
        rig.Transport.Describe().Should().Contain("outstanding=0");
    }
}
