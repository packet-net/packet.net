using System.Collections.Concurrent;
using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.Tests.Shared;
using Air = Packet.Node.Tests.Transports.OfdmFmPortTransportTests.Air;
using Pipe = Packet.Node.Tests.Transports.OfdmFmPortTransportTests.Pipe;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// Slice 22b of epic #1052, whole: two stations on real DSP across an in-memory air, a listener on each, one connected link. The next data burst from the sender has its payload replaced by noise, so the far end
/// reads the header, fails the payload and sends a failed report. With the report acted on, the sender's stack runs T1 out at once and the data arrives in the time of a poll and a resend; with the report hidden from
/// the stack (as for a modem that does not state it) the same loss waits out T1. A link that loses nothing gets no extra frame. The clock is the audio's.
/// </summary>
[Collection(OfdmFmPortTransportTests.DeviceStaticsCollection)]
public class OfdmFmBurstNotDecodedTransferTests
{
    private const int Rate = 48_000;
    private const int ReadBlock = Rate / 50;
    private const int ReadsPerBlock = 5;
    private static readonly TimeSpan ReadTime = TimeSpan.FromMilliseconds(20);
    private static readonly float[] Silence = new float[ReadBlock];
    private static readonly TimeSpan T1V = TimeSpan.FromSeconds(20);
    private static readonly Callsign Sender = Callsign.Parse("M0LTE-1");
    private static readonly Callsign Receiver = Callsign.Parse("G4ABC-2");

    /// <summary>Forwards the sender's port to its listener without the report, as a modem that does not state it would be.</summary>
    private sealed class WithoutReport(OfdmFmPortTransport inner) : IAx25Transport, ITxCompletionTransport, ILinkAdvisor
    {
        public bool Busy => inner.Busy;

        public event Action? BusyChanged
        {
            add => inner.BusyChanged += value;
            remove => inner.BusyChanged -= value;
        }

        public event Action<LinkBurstFinished>? BurstFinished
        {
            add => inner.BurstFinished += value;
            remove => inner.BurstFinished -= value;
        }

        public event Action<LinkAdvice>? AdviceChanged
        {
            add => inner.AdviceChanged += value;
            remove => inner.AdviceChanged -= value;
        }

        public LinkAdvice? AdviceFor(string peer) => inner.AdviceFor(peer);

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => inner.SendAsync(ax25, cancellationToken);

        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            inner.SendAwaitingCompletionAsync(ax25, timeout, cancellationToken);

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default) => inner.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed record Outcome(TimeSpan Delivery, TimeSpan Acknowledged, int IFramesSent, int Early, int Polls, bool Garbled, int RrAgain);

    private static readonly System.Reflection.FieldInfo FramesField =
        typeof(OfdmFmPortTransport).GetField("_frames", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    private static Packet.Ax25.ModemHost.ModemAx25Transport Frames(OfdmFmPortTransport port) =>
        (Packet.Ax25.ModemHost.ModemAx25Transport)FramesField.GetValue(port)!;

    /// <summary>
    /// Like the shared pump, but deterministic under load. Before each 20 ms read it waits out any
    /// transmission the channel is staging or keying, because rendering and writing a burst happen
    /// in real time while the channel counts receive blocks as keyed; letting the fake clock advance
    /// then made the burst's apparent airtime depend on how fast the box was. Each read lets each
    /// receiver hear exactly 20 ms, from a paced pipe: a burst takes its airtime on the clock, and
    /// none of it is left queued to make everything after it late. After the read it
    /// waits for both stacks to be at rest, so every decoded frame, failed-burst report and early T1
    /// expiry has been acted on before the clock moves again.
    /// </summary>
    private static async Task PumpAsync(
        FakeTimeProvider clock, OfdmFmPortTransport a, Pipe aAudio, OfdmFmPortTransport b, Pipe bAudio,
        Air aAir, Air bAir, Func<bool> until, int blocks)
    {
        for (int i = 0; i < blocks && !until(); i++)
        {
            for (int read = 0; read < ReadsPerBlock; read++)
            {
                await WaitForTransmittersAsync(a, aAir, b, bAir);
                Task aProcessed = a.NextBlockProcessed();
                Task bProcessed = b.NextBlockProcessed();
                aAudio.FeedBlock(Silence);
                bAudio.FeedBlock(Silence);
                clock.Advance(ReadTime);
                await Task.WhenAll(aProcessed, bProcessed).WaitAsync(TestWait.DefaultBudget);
                await SettleStacksAsync(a, b);
            }
        }

        if (!until())
        {
            throw new TimeoutException($"the exchange did not happen within {blocks} blocks of audio");
        }
    }

    private static async Task WaitForTransmittersAsync(
        OfdmFmPortTransport a, Air aAir, OfdmFmPortTransport b, Air bAir)
    {
        while (a.Channel.TransmitQueued || b.Channel.TransmitQueued || aAir.Keyed || bAir.Keyed)
        {
            var unkeyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<bool> onChanged = transmitting =>
            {
                if (!transmitting)
                {
                    unkeyed.TrySetResult();
                }
            };
            a.Channel.TransmittingChanged += onChanged;
            b.Channel.TransmittingChanged += onChanged;
            try
            {
                if (!(a.Channel.TransmitQueued || b.Channel.TransmitQueued || aAir.Keyed || bAir.Keyed))
                {
                    return;
                }

                await unkeyed.Task.WaitAsync(TestWait.DefaultBudget);
            }
            finally
            {
                a.Channel.TransmittingChanged -= onChanged;
                b.Channel.TransmittingChanged -= onChanged;
            }
        }
    }

    private static async Task SettleStacksAsync(OfdmFmPortTransport a, OfdmFmPortTransport b)
    {
        while (true)
        {
            Task changedA = a.StateChanged();
            Task changedB = b.StateChanged();
            if (Frames(a).AtRest && Frames(b).AtRest)
            {
                return;
            }

            await Task.WhenAny(changedA, changedB).WaitAsync(TestWait.DefaultBudget);
        }
    }

    private static async Task<Outcome> RunAsync(bool garble, bool report, bool garbleAcknowledgement = false)
    {
        var clock = new FakeTimeProvider();
        var aAudio = new Pipe(paced: true);
        var bAudio = new Pipe(paced: true);
        using var aAir = new Air(bAudio);
        using var bAir = new Air(aAudio);
        var options = new OfdmFmStationHostOptions { RunJobsInline = true, LastIdentification = clock.GetUtcNow(), MorseIdentificationInterval = TimeSpan.Zero };
        await using var a = new OfdmFmPortTransport(aAudio, aAir, aAir, clock, options, random: new Random(11));
        await using var b = new OfdmFmPortTransport(bAudio, bAir, bAir, clock, options, random: new Random(12));
        foreach (OfdmFmPortTransport port in new[] { a, b })
        {
            port.Channel.Csma.Persistence = 255;
            port.Channel.Csma.TxDelayMilliseconds = 100;
            port.Channel.Csma.TxTailMilliseconds = 20;
        }

        a.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
        b.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

        var notices = new ConcurrentQueue<LinkBurstNotDecoded>();
        a.BurstNotDecoded += notices.Enqueue;
        var receiverNotices = new ConcurrentQueue<LinkBurstNotDecoded>();
        b.BurstNotDecoded += receiverNotices.Enqueue;

        IAx25Transport aStack = report ? a : new WithoutReport(a);
        IAx25Transport bStack = report || !garbleAcknowledgement ? b : new WithoutReport(b);
        await using var listenerA = new Ax25Listener(aStack, new Ax25ListenerOptions { MyCall = Sender, T1V = T1V, T2 = TimeSpan.FromSeconds(10), T3 = TimeSpan.FromSeconds(300), N2 = 10, K = 4 }, clock);
        await using var listenerB = new Ax25Listener(bStack, new Ax25ListenerOptions { MyCall = Receiver, T1V = T1V, T2 = TimeSpan.FromSeconds(10), T3 = TimeSpan.FromSeconds(300), N2 = 10, K = 4 }, clock);
        var deliveredAt = new ConcurrentQueue<DateTimeOffset>();
        listenerB.SessionAccepted += (_, e) => e.Session.DataLinkSignalEmitted += (_, signal) =>
        {
            if (signal is DataLinkDataIndication)
            {
                deliveredAt.Enqueue(clock.GetUtcNow());
            }
        };
        int iFrames = 0;
        int polls = 0;
        listenerA.FrameTraced += (_, e) =>
        {
            if (e.Direction != FrameDirection.Transmitted)
            {
                return;
            }

            if (e.Frame.FrameType == Ax25FrameType.I)
            {
                Interlocked.Increment(ref iFrames);
            }
            else if (e.Frame.FrameType == Ax25FrameType.Rr && e.Frame.PollFinal)
            {
                Interlocked.Increment(ref polls);
            }
        };
        await listenerA.StartAsync();
        await listenerB.StartAsync();

        try
        {
            Task<Ax25Session> connecting = listenerA.ConnectAsync(Receiver, Sender);
            await PumpAsync(clock, a, aAudio, b, bAudio, aAir, bAir, () => connecting.IsCompleted, 600);
            Ax25Session session = await connecting;

            // Quiet for a moment, so the link is idle and each station knows the other before the data goes.
            int settle = 0;
            await PumpAsync(clock, a, aAudio, b, bAudio, aAir, bAir, () => ++settle > 150, 300);
            iFrames = 0;
            polls = 0;

            if (garble)
            {
                aAir.GarbleNextBurst(keepSamples: 11_000);
            }

            if (garbleAcknowledgement)
            {
                // The receiver's next burst is its RR for the data: the header gets through, the payload does not.
                bAir.GarbleNextBurst(keepSamples: 11_000);
            }

            DateTimeOffset start = clock.GetUtcNow();
            listenerA.SendData(session, new byte[100]);
            await PumpAsync(clock, a, aAudio, b, bAudio, aAir, bAir, () => !deliveredAt.IsEmpty, 2500);
            TimeSpan delivery = deliveredAt.First() - start;
            await PumpAsync(clock, a, aAudio, b, bAudio, aAir, bAir, () => session.AllSentDataAcknowledged, 2500);
            TimeSpan acknowledged = clock.GetUtcNow() - start;

            // Let the acknowledgements and any later frame settle, so a resend that was not needed would show.
            settle = 0;
            await PumpAsync(clock, a, aAudio, b, bAudio, aAir, bAir, () => ++settle > 600, 700);
            return new Outcome(delivery, acknowledged, iFrames, notices.Count(n => n.Acted), polls, garbleAcknowledgement ? bAir.Garbled : aAir.Garbled, receiverNotices.Count(n => n.Acted));
        }
        finally
        {
            aAudio.Dispose();
            bAudio.Dispose();
            await listenerA.StopAsync();
            await listenerB.StopAsync();
        }
    }

    [Fact]
    public async Task A_lost_data_burst_is_recovered_in_the_time_of_a_poll_not_T1()
    {
        Outcome with = await RunAsync(garble: true, report: true);

        with.Garbled.Should().BeTrue("the data burst really lost its payload");
        with.Early.Should().Be(1, "T1 was run out once, on the report");
        with.Delivery.Should().BeLessThan(T1V / 4, "recovery is a poll and a resend, with T1 at 20 s");
        with.IFramesSent.Should().Be(2, "the burst that was lost and one resend");
    }

    [Fact]
    public async Task The_same_loss_without_the_report_waits_out_T1()
    {
        Outcome without = await RunAsync(garble: true, report: false);

        without.Garbled.Should().BeTrue();
        without.Early.Should().Be(0);
        without.Delivery.Should().BeGreaterThanOrEqualTo(T1V, "nothing tells the stack, so T1 runs its whole time");
        without.IFramesSent.Should().Be(2);
    }

    [Fact]
    public async Task A_link_that_loses_nothing_gets_no_extra_frame()
    {
        Outcome clean = await RunAsync(garble: false, report: true);

        clean.Garbled.Should().BeFalse();
        clean.Early.Should().Be(0);
        clean.Polls.Should().Be(0);
        clean.IFramesSent.Should().Be(1, "one I frame, sent once");
        clean.Delivery.Should().BeLessThan(T1V / 4);
    }

    [Fact]
    public async Task A_lost_acknowledgement_is_sent_again_at_once_and_the_sender_does_not_wait_out_T1()
    {
        Outcome with = await RunAsync(garble: false, report: true, garbleAcknowledgement: true);

        with.Garbled.Should().BeTrue("the receiver's RR really lost its payload");
        with.RrAgain.Should().Be(1, "the receiver sent its RR again once, on the report");
        with.Polls.Should().Be(0, "the sender never had to poll");
        with.Acknowledged.Should().BeLessThan(T1V / 4, "the sender has its acknowledgement in the time of one more RR, with T1 at 20 s");
        with.IFramesSent.Should().Be(1, "the data went once");
    }

    [Fact]
    public async Task The_same_lost_acknowledgement_without_the_report_waits_out_the_sender_s_T1()
    {
        Outcome without = await RunAsync(garble: false, report: false, garbleAcknowledgement: true);

        without.Garbled.Should().BeTrue();
        without.RrAgain.Should().Be(0);
        without.Polls.Should().Be(1, "the sender's T1 ran out and it polled");
        without.Acknowledged.Should().BeGreaterThanOrEqualTo(T1V, "nothing tells the receiver, so the sender's T1 runs its whole time");
        without.IFramesSent.Should().Be(1);
    }
}
