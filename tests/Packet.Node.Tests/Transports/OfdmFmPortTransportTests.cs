using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using M0LTE.OfdmFm;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Logging;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.Node.Tests.Support;
using Packet.Tests.Shared;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// <see cref="OfdmFmPortTransport"/> over real DSP, two stations cross-connected through an
/// in-memory audio pair on a sample clock: one short exchange with decode inline.
/// </summary>
/// <remarks>
/// The audio is sample-for-sample: each station's output is the other station's input. The clock
/// is a <see cref="FakeTimeProvider"/> that moves only when the pump has fed a block of audio
/// <em>and both stations have finished processing it</em>, so the run's timeline is the audio's
/// and not the wall clock's. Without that second half the test can run the clock far ahead of the
/// DSP, exhaust its block budget while the stations still have audio queued, and report a missing
/// exchange that was only late. Nothing here overlaps two transmitters: each send is waited out
/// before the next is started, and a port's stack is given until it is idle before the next frame
/// is offered. The DSP is real, so this is one exchange, not a seed sweep; the sweeps belong
/// beside the modem in pdn-soundmodem (plan-962 A3).
/// </remarks>
[Collection(DeviceStaticsCollection)]
public class OfdmFmPortTransportTests
{
    /// <summary>The tests that set the static device-open seams of the channel host and the
    /// transport share this collection, so one never reads the other's fake.</summary>
    internal const string DeviceStaticsCollection = "device-open statics";

    private const int Rate = 48_000;

    /// <summary>The unit the tests count in: 100 ms at 48 kHz. A feed of one block is five of the
    /// channel host's own reads.</summary>
    private const int Block = Rate / 10;

    private static readonly TimeSpan BlockTime = TimeSpan.FromMilliseconds(100);

    /// <summary>The channel host's read size for an ofdm-fm port: 20 ms at 48 kHz.</summary>
    private const int ReadBlock = Rate / 50;

    private static readonly TimeSpan ReadTime = TimeSpan.FromMilliseconds(20);

    private const int ReadsPerBlock = Block / ReadBlock;

    private static readonly float[] Silence = new float[ReadBlock];

    [Fact]
    public async Task The_Tuning_Subscribes_To_Transmitted_Before_The_Frame_Port()
    {
        // The timer for a burst must be set before the port's report of that burst completes the
        // send the stack awaits, so the tuning's handler has to come first in the host's invocation
        // list (handlers run in subscription order).
        var clock = new FakeTimeProvider();
        using var aAudio = new Pipe();
        using var bAudio = new Pipe();
        using var aAir = new Air(bAudio);

        await using var a = new OfdmFmPortTransport(
            aAudio, aAir, aAir, clock, Options(clock), random: new Random(11));

        System.Reflection.FieldInfo field = typeof(OfdmFmStationHost).GetField(
            nameof(OfdmFmStationHost.Transmitted),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.Should().NotBeNull("the host's Transmitted event is a field-like event");
        var handlers = ((Delegate)field.GetValue(a.Station)!).GetInvocationList();
        int tuning = Array.FindIndex(handlers, d => ReferenceEquals(d.Target, a.Tuning));
        // The node's port holds the modem-neutral frame port itself, so it is the handler's target.
        int port = Array.FindIndex(handlers, d => ReferenceEquals(d.Target, a.FramePort));

        tuning.Should().BeGreaterThanOrEqualTo(0, "the tuning listens for transmitted bursts");
        port.Should().BeGreaterThanOrEqualTo(0, "the frame port listens for transmitted bursts");
        tuning.Should().BeLessThan(port, "the tuning must hear a burst before the port reports it");
    }

    [Fact]
    public async Task The_Station_States_Every_Capability_The_Transport_Reads()
    {
        // The modem-neutral transport, frame port and tuning branch on these; if the station ever stopped stating one,
        // the ofdm-fm port would silently move onto the plain-modem path.
        var clock = new FakeTimeProvider();
        using var aAudio = new Pipe();
        using var bAudio = new Pipe();
        using var aAir = new Air(bAudio);

        await using var a = new OfdmFmPortTransport(
            aAudio, aAir, aAir, clock, Options(clock), random: new Random(11));

        Packet.ModemHost.ModemCapabilities stated = a.Station.Capabilities;
        (string Name, bool Value)[] read =
        [
            (nameof(stated.Adaptive), stated.Adaptive),
            (nameof(stated.ReplyWait), stated.ReplyWait),
            (nameof(stated.ExactTransmitted), stated.ExactTransmitted),
            (nameof(stated.ChannelBusy), stated.ChannelBusy),
            (nameof(stated.ReceivingBracket), stated.ReceivingBracket),
            (nameof(stated.ExpeditedFirstSlot), stated.ExpeditedFirstSlot),
        ];
        read.Where(c => !c.Value).Select(c => c.Name).Should().BeEmpty("the station states every capability the transport reads");
    }

    [Fact]
    public async Task Two_Cross_Connected_Ports_Exchange_A_Frame_Each_Way()
    {
        var clock = new FakeTimeProvider();
        using var aAudio = new Pipe();
        using var bAudio = new Pipe();
        using var aAir = new Air(bAudio);
        using var bAir = new Air(aAudio);

        await using var a = new OfdmFmPortTransport(
            aAudio, aAir, aAir, clock, Options(clock), random: new Random(11));
        await using var b = new OfdmFmPortTransport(
            bAudio, bAir, bAir, clock, Options(clock), random: new Random(12));

        // The station owns the channel-access rules; these are only the pacing every test rig sets
        // so a burst does not wait a random roll or a default tail.
        foreach (OfdmFmPortTransport port in new[] { a, b })
        {
            port.Channel.Csma.Persistence = 255;
            port.Channel.Csma.TxDelayMilliseconds = 100;
            port.Channel.Csma.TxTailMilliseconds = 20;
        }

        var receivedByA = new ConcurrentQueue<byte[]>();
        var receivedByB = new ConcurrentQueue<byte[]>();
        int transmittedByA = 0;
        a.Station.Transmitted += _ => Interlocked.Increment(ref transmittedByA);
        using var stop = new CancellationTokenSource();
        Task drainA = Task.Run(() => DrainAsync(a, receivedByA, stop.Token));
        Task drainB = Task.Run(() => DrainAsync(b, receivedByB, stop.Token));

        byte[] toB = Frame(to: "G4ABC-2", from: "M0LTE-1", text: "hello from A");
        byte[] toA = Frame(to: "M0LTE-1", from: "G4ABC-2", text: "hello from B");

        try
        {
            // 1. Nothing goes on air before the station has a callsign, and the send says why.
            Func<Task> unidentifiedSend = () => a.SendAwaitingCompletionAsync(toB);
            InvalidOperationException unidentified =
                (await unidentifiedSend.Should().ThrowAsync<InvalidOperationException>()).Which;
            unidentified.Message.Should().Contain("no callsign set");
            await FeedAsync(clock, a, aAudio, b, bAudio, blocks: 5);
            aAir.KeyAttempts.Should().Be(0, "the station only listens until it is given a callsign");

            // 2. With callsigns, an oversize frame faults the send and keys nothing.
            a.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
            b.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
            Func<Task> oversizeSend =
                () => a.SendAwaitingCompletionAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", new byte[1000]));
            InvalidOperationException oversize =
                (await oversizeSend.Should().ThrowAsync<InvalidOperationException>()).Which;
            oversize.Message.Should().Contain("too large");
            aAir.KeyAttempts.Should().Be(0, "a refused frame never reaches the transmitter");

            // 3. Completion follows the burst: hold the audio of A's first burst in the sound card
            //    and show the send is still incomplete while the stations have not reported it.
            aAir.HoldNextBurst();
            Task<TxCompletion> sending = a.SendAwaitingCompletionAsync(toB);
            await PumpAsync(clock, a, aAudio, b, bAudio, until: () => aAir.HeldReached, blocks: 300);
            sending.IsCompleted.Should().BeFalse("the send completes at the end of its burst, not when it is queued");
            Volatile.Read(ref transmittedByA).Should().Be(0, "the modem has not reported the burst yet");
            aAir.Unkeys.Should().Be(0, "the burst has not finished while its audio is still being written");
            aAir.ReleaseHeld();
            await PumpAsync(
                clock, a, aAudio, b, bAudio,
                until: () => !aAir.Keyed,
                blocks: 600);
            await PumpAsync(
                clock, a, aAudio, b, bAudio,
                until: () => sending.IsCompleted && receivedByB.Any(f => f.SequenceEqual(toB)),
                blocks: 600);
            TxCompletion completion = await sending;
            completion.Completed.Should().BeOnOrAfter(completion.Queued);
            aAir.Unkeys.Should().BeGreaterThan(0, "the burst finished before its completion resolved");
            Volatile.Read(ref transmittedByA).Should().BeGreaterThan(0, "completion follows the modem's Transmitted report");
            receivedByB.Count(f => f.SequenceEqual(toB)).Should().Be(1, "A's frame reaches B exactly once");

            // 4. And the other way: B sends once nothing is keyed or queued anywhere, so the two
            //    transmitters never overlap.
            await PumpAsync(
                clock, a, aAudio, b, bAudio,
                until: () => Quiet(a, aAir, b, bAir),
                blocks: 300);
            Task<TxCompletion> reply = b.SendAwaitingCompletionAsync(toA);
            await PumpAsync(
                clock, a, aAudio, b, bAudio,
                until: () => reply.IsCompleted && receivedByA.Any(f => f.SequenceEqual(toA)),
                blocks: 300);
            await reply;
            receivedByA.Count(f => f.SequenceEqual(toA)).Should().Be(1, "B's frame reaches A exactly once");

            // 5. Neither frame turns up a second time while the channel is quiet.
            await FeedAsync(clock, a, aAudio, b, bAudio, blocks: 30);
            receivedByB.Count(f => f.SequenceEqual(toB)).Should().Be(1);
            receivedByA.Count(f => f.SequenceEqual(toA)).Should().Be(1);
        }
        finally
        {
            stop.Cancel();
            // Close the audio pipes before the transports are disposed: their receive pumps are
            // blocked in Pipe.Read, and disposing a transport joins those threads. Closing wakes
            // them, where otherwise each join waits out its timeout (about 4 s per run).
            aAudio.Dispose();
            bAudio.Dispose();
            await Task.WhenAll(drainA, drainB).WaitAsync(TestWait.DefaultBudget);
            // Disposed here rather than left to the implicit `await using`, so the wait for the
            // transport's threads to stop is bounded by the repo's hang guard too. A second
            // disposal at the end of the scope finds the flag already set and returns at once.
            await Task.WhenAll(a.DisposeAsync().AsTask(), b.DisposeAsync().AsTask())
                .WaitAsync(TestWait.DefaultBudget);
        }
    }

    /// <summary>Two cross-connected ports, built and paced as in the exchange above.</summary>
    private sealed class Pair : IAsyncDisposable
    {
        public FakeTimeProvider Clock { get; } = new();

        public Pipe AAudio { get; } = new();

        public Pipe BAudio { get; } = new();

        public Air AAir { get; }

        public Air BAir { get; }

        public OfdmFmPortTransport A { get; }

        public OfdmFmPortTransport B { get; }

        public Pair(Microsoft.Extensions.Logging.ILogger? bLogger = null, Microsoft.Extensions.Logging.ILogger? aLogger = null)
        {
            AAir = new Air(BAudio);
            BAir = new Air(AAudio);
            A = new OfdmFmPortTransport(AAudio, AAir, AAir, Clock, Options(Clock), random: new Random(11), logger: aLogger);
            B = new OfdmFmPortTransport(BAudio, BAir, BAir, Clock, Options(Clock), random: new Random(12), logger: bLogger);
            foreach (OfdmFmPortTransport port in new[] { A, B })
            {
                Pace(port);
            }

            A.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
            B.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        }

        /// <summary>Feeds quiet audio and moves the clock by each block only once both stations
        /// have processed it.</summary>
        public Task PumpAsync(Func<bool> until, int blocks = 600) =>
            OfdmFmPortTransportTests.PumpAsync(Clock, A, AAudio, B, BAudio, until, blocks);

        /// <summary>Waits, on the ports' own signals, until neither stack has a frame in hand:
        /// nothing queued for the air, no report outstanding, and both receive pumps parked. This
        /// is the condition the fixed settle block was standing in for.</summary>
        public async Task IdleAsync()
        {
            while (true)
            {
                Task changedA = A.StateChanged();
                Task changedB = B.StateChanged();
                if (A.Idle && B.Idle)
                {
                    return;
                }

                await Task.WhenAny(changedA, changedB)
                    .WaitAsync(TestWait.DefaultBudget);
            }
        }

        public bool Quiet => OfdmFmPortTransportTests.Quiet(A, AAir, B, BAir);

        public async ValueTask DisposeAsync()
        {
            AAudio.Dispose();
            BAudio.Dispose();
            await Task.WhenAll(A.DisposeAsync().AsTask(), B.DisposeAsync().AsTask())
                .WaitAsync(TestWait.DefaultBudget);
            AAir.Dispose();
            BAir.Dispose();
        }
    }

    [Fact]
    public async Task The_port_forwards_the_link_advisor_busy_comes_first_and_the_close_follows_the_frame()
    {
        await using var pair = new Pair();
        ((IAx25Transport)pair.B).Should().BeAssignableTo<ILinkAdvisor>("the listener probes the transport it is given for the facet");
        var log = new ConcurrentQueue<string>();
        pair.B.BusyChanged += () => log.Enqueue(pair.B.Busy ? "busy" : "idle");
        pair.B.BurstFinished += _ => log.Enqueue("finished");
        using var stop = new CancellationTokenSource();
        Task drain = Task.Run(async () =>
        {
            try
            {
                await foreach (Ax25InboundFrame frame in pair.B.ReceiveAsync(stop.Token))
                {
                    log.Enqueue("frame");
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        try
        {
            await pair.A.SendAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", text: "advisor"));
            await pair.PumpAsync(() => log.Contains("finished"));
            string[] seen = [.. log];
            seen.Should().Equal("busy", "frame", "idle", "finished");
            pair.B.Busy.Should().BeFalse();
        }
        finally
        {
            stop.Cancel();
            pair.AAudio.Dispose();
            pair.BAudio.Dispose();
            await drain.WaitAsync(TestWait.DefaultBudget);
        }
    }

    [Fact]
    public async Task A_listener_on_the_port_acknowledges_when_the_burst_has_finished_not_when_T2_runs_out()
    {
        await using var pair = new Pair();
        Callsign node = Callsign.Parse("G4ABC-2");
        Callsign peer = Callsign.Parse("M0LTE-1");
        var options = new Ax25ListenerOptions
        {
            MyCall = node,
            T1V = TimeSpan.FromSeconds(60),
            T2 = TimeSpan.FromSeconds(10),
            T3 = TimeSpan.FromSeconds(300),
            N2 = 10,
            K = 4,
        };
        await using var listener = new Ax25Listener(pair.B, options, pair.Clock);
        await listener.StartAsync();

        var finishedAt = new ConcurrentQueue<DateTimeOffset>();
        pair.B.BurstFinished += _ => finishedAt.Enqueue(pair.Clock.GetUtcNow());
        var heardByA = new ConcurrentQueue<(Ax25Frame Frame, DateTimeOffset At)>();
        using var stop = new CancellationTokenSource();
        Task drain = Task.Run(async () =>
        {
            try
            {
                await foreach (Ax25InboundFrame received in pair.A.ReceiveAsync(stop.Token))
                {
                    if (Ax25Frame.TryParse(received.Ax25.ToArray(), Ax25ParseOptions.Lenient, extended: false, out Ax25Frame? frame) && frame is not null)
                    {
                        heardByA.Enqueue((frame, pair.Clock.GetUtcNow()));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        try
        {
            await pair.A.SendAsync(Ax25Frame.Sabm(node, peer).ToBytes());
            await pair.PumpAsync(() => heardByA.Any(h => h.Frame.FrameType == Ax25FrameType.Ua) && pair.Quiet);

            // The stack is done with the connection before the next frame goes, proved by its own
            // idle signal rather than by a settle block that guesses.
            await pair.IdleAsync();
            await pair.A.SendAsync(Ax25Frame.I(node, peer, nr: 0, ns: 0, new byte[100]).ToBytes());
            await pair.PumpAsync(() => heardByA.Any(h => h.Frame.FrameType == Ax25FrameType.Rr && h.Frame.Nr == 1), blocks: 600);

            DateTimeOffset rrAt = heardByA.First(h => h.Frame.FrameType == Ax25FrameType.Rr && h.Frame.Nr == 1).At;
            DateTimeOffset lastClose = finishedAt.Where(t => t <= rrAt).Max();
            (rrAt - lastClose).Should().BeLessThan(TimeSpan.FromSeconds(8), "the acknowledgement went when the burst finished; T2 was 10 s");
        }
        finally
        {
            stop.Cancel();
            await StopAsync(listener);
            pair.AAudio.Dispose();
            pair.BAudio.Dispose();
            await drain.WaitAsync(TestWait.DefaultBudget);
        }
    }

    [Fact]
    public async Task A_burst_the_stack_never_finishes_releases_busy_at_the_bound_and_logs_one_line()
    {
        var logs = new CapturingLoggerFactory();
        await using var pair = new Pair(logs.CreateLogger("ofdm"));
        int changes = 0;
        pair.B.BusyChanged += () => Interlocked.Increment(ref changes);

        // Nothing takes the receive stream, so the burst's frames are never consumed.
        await pair.A.SendAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", text: "unread"));
        await pair.PumpAsync(() => pair.B.Busy && pair.Quiet);

        // Let the channel go quiet: what is left holding busy is the burst whose frames nobody takes.
        int quietBlocks = 0;
        await pair.PumpAsync(() => ++quietBlocks > 100);
        pair.B.Busy.Should().BeTrue("the frames are waiting for a stack that has not come");

        pair.Clock.Advance(TimeSpan.FromSeconds(30));
        pair.B.Busy.Should().BeFalse("the bound let the stack's timers go");
        logs.Lines.Count(l => l.Contains("not finished", StringComparison.Ordinal)).Should().Be(1);
        changes.Should().Be(2, "busy came on once and went off once");
    }

    [Fact]
    public async Task The_stations_per_burst_trace_reaches_the_log_at_debug()
    {
        var logs = new CapturingLoggerFactory();
        await using var pair = new Pair(logs.CreateLogger("ofdm"));

        await pair.A.SendAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", text: "traced"));
        await pair.PumpAsync(() => logs.Messages.Any(m => m.Text.Contains(": trace ", StringComparison.Ordinal)));

        var traced = logs.Messages.Where(m => m.Text.Contains(": trace ", StringComparison.Ordinal)).ToList();
        traced.Should().NotBeEmpty("the station says what it heard, per burst");
        traced.Should().OnlyContain(m => m.Level == Microsoft.Extensions.Logging.LogLevel.Debug, "normal operation stays quiet");
        traced.Should().OnlyContain(m => m.Text.StartsWith("ofdm-fm:test: trace ", StringComparison.Ordinal));
        traced.Should().OnlyContain(m => m.Text.All(c => c < 128), "plain ASCII in the journal");
    }

    [Fact]
    public async Task A_burst_the_far_end_could_not_decode_is_logged_with_what_it_carried()
    {
        var logs = new CapturingLoggerFactory();
        await using var pair = new Pair(aLogger: logs.CreateLogger("ofdm"));

        // One exchange each way first, so that each station knows the other: a burst to a station not yet heard goes to everyone, and nothing is reported about those.
        Task<TxCompletion> hello = pair.A.SendAwaitingCompletionAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", text: "hello"));
        await pair.PumpAsync(() => hello.IsCompleted);
        int settle = 0;
        await pair.PumpAsync(() => ++settle > 150);
        Task<TxCompletion> back = pair.B.SendAwaitingCompletionAsync(Frame(to: "M0LTE-1", from: "G4ABC-2", text: "hi back"));
        await pair.PumpAsync(() => back.IsCompleted);
        settle = 0;
        await pair.PumpAsync(() => ++settle > 150);

        // The next burst from A keeps its start and has the rest of its audio replaced by noise: B reads the header, fails the payload and says so, and A raises BurstNotDecoded for real.
        pair.AAir.GarbleNextBurst(keepSamples: 11_000);
        await pair.A.SendAsync(Ax25Frame.Sabm(Callsign.Parse("G4ABC-2"), Callsign.Parse("M0LTE-1")).ToBytes());
        await pair.PumpAsync(() => logs.Messages.Any(m => m.Text.Contains(": burst to ", StringComparison.Ordinal)), 1500);

        pair.AAir.Garbled.Should().BeTrue();
        logs.Messages.Should().ContainSingle(m => m.Text == "ofdm-fm:test: burst to G4ABC-2 not decoded: other SABM")
            .Which.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Information);
    }

    [Fact]
    public async Task Behind_the_rssi_wrapper_and_the_inbound_tap_the_port_still_gives_the_listener_busy_the_close_and_completions()
    {
        await using var pair = new Pair();
        await using var radio = new Packet.Node.Tests.Support.FakeRadioControl();
        var tagging = Packet.Ax25.Radio.RssiTaggingTransport.Wrap(pair.B, radio, timeProvider: pair.Clock);
        var tap = Packet.Node.Core.Telemetry.InboundRadioTap.Wrap(tagging);
        ((object)tagging).Should().BeAssignableTo<ILinkAdvisor>().And.BeAssignableTo<ITxCompletionTransport>();
        ((object)tap).Should().BeAssignableTo<ILinkAdvisor>().And.BeAssignableTo<ITxCompletionTransport>();

        // A listener over the wrapped chain, with T2 at 10 s: an acknowledgement inside that is the close, forwarded.
        Callsign node = Callsign.Parse("G4ABC-2");
        Callsign peer = Callsign.Parse("M0LTE-1");
        var options = new Ax25ListenerOptions
        {
            MyCall = node,
            T1V = TimeSpan.FromSeconds(60),
            T2 = TimeSpan.FromSeconds(10),
            T3 = TimeSpan.FromSeconds(300),
            N2 = 10,
            K = 4,
        };
        await using var listener = new Ax25Listener(tap, options, pair.Clock);
        var busy = new ConcurrentQueue<bool>();
        var finishedAt = new ConcurrentQueue<DateTimeOffset>();
        ((ILinkAdvisor)tap).BusyChanged += () => busy.Enqueue(((ILinkAdvisor)tap).Busy);
        ((ILinkAdvisor)tap).BurstFinished += _ => finishedAt.Enqueue(pair.Clock.GetUtcNow());
        await listener.StartAsync();

        var heardByA = new ConcurrentQueue<(Ax25Frame Frame, DateTimeOffset At)>();
        using var stop = new CancellationTokenSource();
        Task drain = Task.Run(async () =>
        {
            try
            {
                await foreach (Ax25InboundFrame received in pair.A.ReceiveAsync(stop.Token))
                {
                    if (Ax25Frame.TryParse(received.Ax25.ToArray(), Ax25ParseOptions.Lenient, extended: false, out Ax25Frame? frame) && frame is not null)
                    {
                        heardByA.Enqueue((frame, pair.Clock.GetUtcNow()));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        try
        {
            await pair.A.SendAsync(Ax25Frame.Sabm(node, peer).ToBytes());
            await pair.PumpAsync(() => heardByA.Any(h => h.Frame.FrameType == Ax25FrameType.Ua) && pair.Quiet);

            // The node's stack is done with the connection before the next frame goes: wait on its
            // own idle signal. Two transmitters on one channel lose both bursts, and a fixed
            // settle only guesses when the stack has nothing left to say.
            await pair.IdleAsync();

            await pair.A.SendAsync(Ax25Frame.I(node, peer, nr: 0, ns: 0, new byte[100]).ToBytes());
            await pair.PumpAsync(() => heardByA.Any(h => h.Frame.FrameType == Ax25FrameType.Rr && h.Frame.Nr == 1), blocks: 600);

            busy.Should().Contain(true).And.Contain(false, "busy reached the listener's side of the wrappers");
            DateTimeOffset rrAt = heardByA.First(h => h.Frame.FrameType == Ax25FrameType.Rr && h.Frame.Nr == 1).At;
            (rrAt - finishedAt.Where(t => t <= rrAt).Max()).Should().BeLessThan(TimeSpan.FromSeconds(8), "the close crossed both wrappers and the acknowledgement went at it, not at T2");

            // And a completion: a frame sent through the wrappers completes when it has left.
            await pair.PumpAsync(() => pair.Quiet);
            Task<TxCompletion> completing = ((ITxCompletionTransport)tap).SendAwaitingCompletionAsync(Frame(to: "M0LTE-1", from: "G4ABC-2", text: "completes"));
            await pair.PumpAsync(() => completing.IsCompleted);
            TxCompletion done = await completing;
            done.Completed.Should().BeOnOrAfter(done.Queued);
        }
        finally
        {
            stop.Cancel();
            await StopAsync(listener);
            pair.AAudio.Dispose();
            pair.BAudio.Dispose();
            await drain.WaitAsync(TestWait.DefaultBudget);
        }
    }

    [Fact]
    public async Task The_wrappers_claim_the_facets_only_when_the_transport_behind_them_has_them()
    {
        await using var radio = new Packet.Node.Tests.Support.FakeRadioControl();
        var plain = new PlainTransport();
        var tagging = Packet.Ax25.Radio.RssiTaggingTransport.Wrap(plain, radio);
        var tap = Packet.Node.Core.Telemetry.InboundRadioTap.Wrap(tagging);
        ((object)tagging).Should().NotBeAssignableTo<ILinkAdvisor>().And.NotBeAssignableTo<ITxCompletionTransport>();
        ((object)tap).Should().NotBeAssignableTo<ILinkAdvisor>().And.NotBeAssignableTo<ITxCompletionTransport>();
        await tap.DisposeAsync();
        await tagging.DisposeAsync();

        var completing = new CompletingTransport();
        var onlyCompletion = Packet.Node.Core.Telemetry.InboundRadioTap.Wrap(completing);
        ((object)onlyCompletion).Should().BeAssignableTo<ITxCompletionTransport>().And.NotBeAssignableTo<ILinkAdvisor>();
    }

    private class PlainTransport : IAx25Transport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CompletingTransport : PlainTransport, ITxCompletionTransport
    {
        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task OpenAsync_accepts_a_prepared_device_and_sets_the_identity()
    {
        var clock = new FakeTimeProvider();
        var input = new Pipe();
        var audio = new Sink();
        string directory = TestPaths.NewDirectory("ofdm-open");
        var config = new OfdmFmTransportConfig { Device = "test" };
        OfdmFmPortTransport? port = null;
        try
        {
            // The production open path, with the device open replaced by this fake. It returns a
            // host that has NOT been started, exactly as the real prepared open does; a transport
            // that started it again would throw "the channel host is already running".
            OfdmFmPortTransport.DeviceOpener = (_, _, carrier, _) => Task.FromResult(
                SoundModemChannelHost.Prepare(Rate, input, audio, audio, clock, busySource: carrier));
            port = await OfdmFmPortTransport.OpenAsync(config, "M0LTE", directory, clock);

            port.Note.Should().NotBeNull();
            port.SetIdentity("G4ABC").Should().Be(
                IdentityResult.Different,
                "the open path gave the station the node callsign; a different one is refused");
            clock.Advance(BlockTime);
        }
        finally
        {
            OfdmFmPortTransport.DeviceOpener = null;
            input.Dispose();
            if (port is not null)
            {
                await port.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);
            }
        }
    }

    [Fact]
    public async Task OpenAsync_turns_raw_capture_on_from_the_port_config()
    {
        var clock = new FakeTimeProvider();
        var input = new Pipe();
        var audio = new Sink();
        string directory = TestPaths.NewDirectory("ofdm-open-capture");
        string capture = Path.Combine(directory, "raw");
        var config = new OfdmFmTransportConfig
        {
            Device = "test",
            RawCapture = new OfdmFmRawCaptureConfig
            {
                Path = capture,
                ChunkMinutes = 5,
                MaxBytes = 17179869184,
            },
        };
        var logs = new CapturingLoggerFactory();
        OfdmFmPortTransport? port = null;
        try
        {
            OfdmFmPortTransport.DeviceOpener = (_, _, carrier, _) => Task.FromResult(
                SoundModemChannelHost.Prepare(Rate, input, audio, audio, clock, busySource: carrier));
            port = await OfdmFmPortTransport.OpenAsync(
                config, "M0LTE", directory, clock, logs.CreateLogger("ofdm"));

            var block = new float[Block];
            Array.Fill(block, 0.25f);
            Task processed = port.NextBlockProcessed();
            input.Feed(block);
            clock.Advance(BlockTime);
            await processed.WaitAsync(TestWait.DefaultBudget);

            logs.Lines.Should().Contain(line =>
                line.Contains($"raw capture: {capture}, 5 min chunks at 48000 Hz", StringComparison.Ordinal));
            input.Dispose();
            await port.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);
            port = null;

            string chunk = Directory.GetFiles(capture, "raw-*.wav").Should().ContainSingle().Which;
            (float[] samples, int rate) = Packet.SoundModem.Audio.WavFile.ReadMono(chunk);
            rate.Should().Be(48_000);
            samples.Should().HaveCount(Block);
            samples.Should().OnlyContain(s => Math.Abs(s - 0.25f) < 0.001f);
        }
        finally
        {
            OfdmFmPortTransport.DeviceOpener = null;
            input.Dispose();
            if (port is not null)
            {
                await port.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);
            }
        }
    }

    [Fact]
    public async Task Raw_capture_records_keyed_blocks_as_silence_of_the_same_length()
    {
        var clock = new FakeTimeProvider();
        using var input = new Pipe();
        using var sinkPipe = new Pipe();
        using var air = new Air(sinkPipe);
        string directory = TestPaths.NewDirectory("ofdm-raw-capture");
        string stateDirectory = TestPaths.NewDirectory("ofdm-raw-state");
        var port = new OfdmFmPortTransport(
            input, air, air, clock, Options(clock), random: new Random(5),
            callsign: "M0LTE", stateDirectory: stateDirectory,
            rawCapture: new OfdmFmRawCaptureConfig
            {
                Path = directory,
                ChunkMinutes = 5,
                MaxBytes = long.MaxValue,
            });
        try
        {
            port.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
            Pace(port);
            int fed = 0;
            async Task FeedLevelAsync(float level)
            {
                await OfdmFmPortTransportTests.FeedLevelAsync(clock, port, input, level);
                fed++;
            }

            for (int i = 0; i < 2; i++)
            {
                await FeedLevelAsync(0.25f);
            }

            air.HoldNextBurst();
            Task<TxCompletion> sending =
                port.SendAwaitingCompletionAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", text: "capture"));
            int guard = 0;
            while (!air.HeldReached && guard++ < 300)
            {
                await FeedLevelAsync(0.25f);
            }

            air.HeldReached.Should().BeTrue("the frame keyed the transmitter");
            int keyedFrom = fed;
            for (int i = 0; i < 3; i++)
            {
                await FeedLevelAsync(0.25f);
            }

            air.ReleaseHeld();
            guard = 0;
            while ((!sending.IsCompleted || air.Keyed) && guard++ < 600)
            {
                await FeedLevelAsync(0.25f);
            }

            await sending.WaitAsync(TestWait.DefaultBudget);
            air.Keyed.Should().BeFalse();
            for (int i = 0; i < 2; i++)
            {
                await FeedLevelAsync(0.25f);
            }

            input.Dispose();
            await port.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);

            string chunk = Directory.GetFiles(directory, "raw-*.wav").Should().ContainSingle().Which;
            (float[] samples, int rate) = Packet.SoundModem.Audio.WavFile.ReadMono(chunk);
            rate.Should().Be(48_000, "an ofdm-fm channel captures at 48 kHz");
            samples.Should().HaveCount(fed * Block, "no block is dropped while the station transmits");
            samples[..(2 * Block)].Should().OnlyContain(s => Math.Abs(s - 0.25f) < 0.001f,
                "heard audio before the keyup is unchanged");
            samples[(keyedFrom * Block)..((keyedFrom + 3) * Block)].Should().OnlyContain(s => s == 0,
                "the blocks that arrived while keyed are silence of the right length");
            samples[^(2 * Block)..].Should().OnlyContain(s => Math.Abs(s - 0.25f) < 0.001f,
                "heard audio after the keyup is unchanged and on time");
        }
        finally
        {
            input.Dispose();
            if (port is not null)
            {
                await port.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);
            }
        }
    }

    [Fact]
    public async Task A_recent_identification_note_stops_the_first_identification()
    {
        var clock = new FakeTimeProvider();
        var input = new Pipe();
        var audio = new Sink();
        string callsign = "M0LTE";
        string directory = TestPaths.NewDirectory("ofdm-note");
        string notePath = Path.Combine(directory, "ofdm-fm", IdentificationNote.FileName(callsign, "test"));
        new IdentificationNote(notePath, clock, _ => { }).Write(clock.GetUtcNow());

        var port = new OfdmFmPortTransport(
            input, audio, audio, clock, NoteOptions(clock), random: new Random(3),
            callsign: callsign, stateDirectory: directory);
        try
        {
            port.SetIdentity(callsign).Should().Be(IdentityResult.Accepted);
            Pace(port);
            int identifications = 0;
            port.Station.IdentificationStarted += _ => Interlocked.Increment(ref identifications);

            Task send = port.SendAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", text: "note"));
            await PumpOneAsync(clock, port, input, until: () => send.IsCompleted && audio.Keys > 0, blocks: 200);
            await send;

            identifications.Should().Be(0, "the note is inside the fifteen-minute interval");
            audio.Keys.Should().BeGreaterThan(0, "the frame went out, so the run is not vacuous");
        }
        finally
        {
            input.Dispose();
            await port.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);
        }
    }

    [Fact]
    public async Task An_identification_writes_the_note_and_never_sends_morse()
    {
        var clock = new FakeTimeProvider();
        var input = new Pipe();
        var audio = new Sink();
        string callsign = "M0LTE";
        string directory = TestPaths.NewDirectory("ofdm-ident");
        string notePath = Path.Combine(directory, "ofdm-fm", IdentificationNote.FileName(callsign, "test"));

        // The caller asks for Morse once an hour: the transport must still never send it.
        var port = new OfdmFmPortTransport(
            input, audio, audio, clock, NoteOptions(clock, TimeSpan.FromHours(1)), random: new Random(4),
            callsign: callsign, stateDirectory: directory);
        try
        {
            port.SetIdentity(callsign).Should().Be(IdentityResult.Accepted);
            Pace(port);
            var starts = new ConcurrentQueue<DateTimeOffset>();
            int morses = 0;
            port.Station.IdentificationStarted += starts.Enqueue;
            port.Station.MorseIdentSent += _ => Interlocked.Increment(ref morses);

            Task send = port.SendAsync(Frame(to: "G4ABC-2", from: "M0LTE-1", text: "identify"));
            await PumpOneAsync(
                clock, port, input, until: () => !starts.IsEmpty && send.IsCompleted && audio.Unkeys >= 2, blocks: 400);
            await send;
            // A Morse, were one queued, would follow the identification's keyup; give it room to go.
            await FeedOneAsync(clock, port, input, blocks: 300);

            starts.Should().NotBeEmpty("an empty note means the station identifies before its first frame");
            DateTimeOffset written = await port.NoteWritten.WaitAsync(TestWait.DefaultBudget);
            written.Should().Be(starts.First());
            new IdentificationNote(notePath, clock, _ => { }).Read().Should().Be(written);
            morses.Should().Be(0, "the node identifies in band only");
        }
        finally
        {
            input.Dispose();
            await port.DisposeAsync().AsTask().WaitAsync(TestWait.DefaultBudget);
        }
    }

    /// <summary>The station's settings with no identification record and no seeded Morse.</summary>
    private static OfdmFmStationHostOptions NoteOptions(FakeTimeProvider clock, TimeSpan? morse = null) => new()
    {
        RunJobsInline = true,
        MorseIdentificationInterval = morse ?? TimeSpan.Zero,
        TimeProvider = clock,
    };

    /// <summary>The channel-access pacing every test rig sets so a burst does not wait a random
    /// roll or a default tail.</summary>
    private static void Pace(OfdmFmPortTransport port)
    {
        port.Channel.Csma.Persistence = 255;
        port.Channel.Csma.TxDelayMilliseconds = 100;
        port.Channel.Csma.TxTailMilliseconds = 20;
    }

    private static async Task FeedOneAsync(
        FakeTimeProvider clock, OfdmFmPortTransport port, Pipe input, int blocks)
    {
        for (int i = 0; i < blocks; i++)
        {
            await FeedOneBlockAsync(clock, port, input);
        }
    }

    private static async Task PumpOneAsync(
        FakeTimeProvider clock, OfdmFmPortTransport port, Pipe input, Func<bool> until, int blocks)
    {
        for (int i = 0; i < blocks && !until(); i++)
        {
            await FeedOneBlockAsync(clock, port, input);
        }

        if (!until())
        {
            throw new TimeoutException($"the station did not reach the expected state within {blocks} blocks of audio");
        }
    }

    private static async Task FeedOneBlockAsync(FakeTimeProvider clock, OfdmFmPortTransport port, Pipe input)
    {
        for (int i = 0; i < ReadsPerBlock; i++)
        {
            Task processed = port.NextBlockProcessed();
            input.Feed(Silence);
            clock.Advance(ReadTime);
            await processed.WaitAsync(TestWait.DefaultBudget);
        }
    }

    private static async Task FeedLevelAsync(
        FakeTimeProvider clock, OfdmFmPortTransport port, Pipe input, float level)
    {
        var read = new float[ReadBlock];
        Array.Fill(read, level);
        for (int i = 0; i < ReadsPerBlock; i++)
        {
            Task processed = port.NextBlockProcessed();
            input.Feed(read);
            clock.Advance(ReadTime);
            await processed.WaitAsync(TestWait.DefaultBudget);
        }
    }

    /// <summary>Nothing keyed and nothing queued on either station.</summary>
    internal static bool Quiet(OfdmFmPortTransport a, Air aAir, OfdmFmPortTransport b, Air bAir) =>
        !a.Channel.TransmitQueued && !b.Channel.TransmitQueued && !aAir.Keyed && !bAir.Keyed;

    /// <summary>The station's settings for this test: every decode on the receive thread, no
    /// identification burst before the first frame, no Morse.</summary>
    private static OfdmFmStationHostOptions Options(FakeTimeProvider clock) => new()
    {
        RunJobsInline = true,
        LastIdentification = clock.GetUtcNow(),
        MorseIdentificationInterval = TimeSpan.Zero,
    };

    /// <summary>A UI frame with an ASCII payload, as the node's stack hands one to a transport.</summary>
    private static byte[] Frame(string to, string from, string text) =>
        Frame(to, from, System.Text.Encoding.ASCII.GetBytes(text));

    private static byte[] Frame(string to, string from, byte[] info) =>
        Ax25Frame.Ui(Callsign.Parse(to), Callsign.Parse(from), info).ToBytes();

    private static Task StopAsync(Ax25Listener listener) =>
        listener.StopAsync().AsTask().WaitAsync(TestWait.DefaultBudget);

    private static async Task DrainAsync(OfdmFmPortTransport port, ConcurrentQueue<byte[]> received, CancellationToken stop)
    {
        try
        {
            await foreach (Ax25InboundFrame frame in port.ReceiveAsync(stop))
            {
                received.Enqueue(frame.Ax25.ToArray());
            }
        }
        catch (OperationCanceledException)
        {
            // The test is over.
        }
    }

    /// <summary>Feeds a fixed number of blocks of quiet audio, each one waited out before the
    /// next, with no outcome to wait for.</summary>
    private static async Task FeedAsync(
        FakeTimeProvider clock,
        OfdmFmPortTransport a,
        Pipe aAudio,
        OfdmFmPortTransport b,
        Pipe bAudio,
        int blocks)
    {
        for (int i = 0; i < blocks; i++)
        {
            await FeedBlockAsync(clock, a, aAudio, b, bAudio);
        }
    }

    /// <summary>
    /// Feeds one block of quiet audio to each station, moves the sample clock by that block, and
    /// then waits until both stations have finished processing it. The wait is on the host's own
    /// block-processed signal, bounded by the repo's hang guard, so the fake clock advances only
    /// as far as the DSP has run: a loaded machine makes each block take longer, not the run
    /// longer than its budget, and a station that stops processing fails rather than hangs.
    /// </summary>
    private static async Task FeedBlockAsync(
        FakeTimeProvider clock,
        OfdmFmPortTransport a,
        Pipe aAudio,
        OfdmFmPortTransport b,
        Pipe bAudio)
    {
        for (int i = 0; i < ReadsPerBlock; i++)
        {
            Task aProcessed = a.NextBlockProcessed();
            Task bProcessed = b.NextBlockProcessed();
            aAudio.Feed(Silence);
            bAudio.Feed(Silence);
            clock.Advance(ReadTime);
            await Task.WhenAll(aProcessed, bProcessed)
                .WaitAsync(TestWait.DefaultBudget);
        }
    }

    /// <summary>
    /// Feeds blocks of quiet audio, each waited out before the next, until <paramref name="until"/>
    /// holds or the block budget runs out. Decode is inline, so a burst is decoded inside the
    /// receive call its last block arrives on, and the clock is moved only once that call has
    /// returned.
    /// </summary>
    internal static async Task PumpAsync(
        FakeTimeProvider clock,
        OfdmFmPortTransport a,
        Pipe aAudio,
        OfdmFmPortTransport b,
        Pipe bAudio,
        Func<bool> until,
        int blocks)
    {
        for (int i = 0; i < blocks && !until(); i++)
        {
            await FeedBlockAsync(clock, a, aAudio, b, bAudio);
        }

        if (!until())
        {
            throw new TimeoutException($"the exchange did not happen within {blocks} blocks of audio");
        }
    }

    /// <summary>
    /// A mono 48 kHz audio pipe: the sound card's capture stream, which the transport's receive
    /// pump reads in blocks of <see cref="ReadBlock"/> and into which the other station's output
    /// writes samples. Deliberately unbounded: a write that waited for room would block the
    /// transmitter until the receiving station's own thread had drained the queue, so a starved
    /// receive pump could hold up a burst or the test's own feeder. The air is a wire here, not a
    /// sound card. By default a burst is readable as soon as it is written, so the receiver reads it as
    /// fast as the machine allows while the test's clock stands still or moves one block at a time;
    /// what it has not read by the next feed stays queued, and later audio is heard that much late. A test that
    /// measures time on its clock uses a paced pipe and <see cref="FeedBlock"/>.
    /// </summary>
    /// <param name="paced">True: written audio waits on the air, and only <see cref="FeedBlock"/> makes it readable.</param>
    internal sealed class Pipe(bool paced = false) : IAudioInput, IDisposable
    {
        private readonly object _gate = new();
        private readonly Queue<float[]> _pending = new();
        private readonly Queue<float> _onAir = new();
        private int _offset;
        private bool _closed;

        public int SampleRate => Rate;

        /// <summary>Queues samples for the receive pump, or puts them on the air of a paced pipe; never blocks.</summary>
        public void Feed(ReadOnlySpan<float> samples)
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                if (paced)
                {
                    foreach (float sample in samples)
                    {
                        _onAir.Enqueue(sample);
                    }

                    return;
                }

                _pending.Enqueue(samples.ToArray());
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>Lets a paced pipe's receiver hear one block: what is on the air, then <paramref name="quiet"/> for the rest. Called once for each block's length the clock moves, so a burst takes its airtime to arrive.</summary>
        public void FeedBlock(ReadOnlySpan<float> quiet)
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                float[] block = quiet.ToArray();
                for (int i = 0; i < block.Length && _onAir.Count > 0; i++)
                {
                    block[i] = _onAir.Dequeue();
                }

                _pending.Enqueue(block);
                Monitor.PulseAll(_gate);
            }
        }

        public int Read(Span<float> destination)
        {
            lock (_gate)
            {
                // Never blocks for good: a port being disposed waits, on its own clock, for the
                // pump to come back from the read and see the stop.
                if (_pending.Count == 0 && !_closed)
                {
                    Monitor.Wait(_gate, 200);
                }

                if (_closed || _pending.Count == 0)
                {
                    return 0;
                }

                int taken = 0;
                while (taken < destination.Length && _pending.Count > 0)
                {
                    float[] head = _pending.Peek();
                    int count = Math.Min(head.Length - _offset, destination.Length - taken);
                    head.AsSpan(_offset, count).CopyTo(destination[taken..]);
                    taken += count;
                    _offset += count;
                    if (_offset == head.Length)
                    {
                        _pending.Dequeue();
                        _offset = 0;
                    }
                }

                Monitor.PulseAll(_gate);
                return taken;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true;
                _pending.Clear();
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>One station's radio with nothing on the other end: the output is dropped, the PTT
    /// is counted, and the capture is fed silence by the test.</summary>
    private sealed class Sink : IAudioOutput, IPttControl, IDisposable
    {
        private int _keys;
        private int _unkeys;

        public int SampleRate => Rate;

        /// <summary>Key-ups asked for.</summary>
        public int Keys => Volatile.Read(ref _keys);

        /// <summary>Key-ups released.</summary>
        public int Unkeys => Volatile.Read(ref _unkeys);

        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }

        public void Key() => Interlocked.Increment(ref _keys);

        public void Unkey() => Interlocked.Increment(ref _unkeys);

        public void Dispose()
        {
        }
    }

    /// <summary>One station's radio: writes to the other station's input (the air), and keys the
    /// PTT. A test can hold the next burst's first write, to show what the send was waiting for.</summary>
    internal sealed class Air(Pipe peer) : IAudioOutput, IPttControl, IDisposable
    {
        private readonly ManualResetEventSlim _held = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private int _hold;
        private int _garble;
        private int _garbled;
        private int _keep;
        private int _sinceKey;
        private uint _noise = 12345;
        private int _keyed;
        private int _keys;
        private int _unkeys;

        public int SampleRate => Rate;

        /// <summary>Key-ups asked for, counting ones that had nothing to write.</summary>
        public int KeyAttempts => Volatile.Read(ref _keys);

        /// <summary>Key-ups that have been released.</summary>
        public int Unkeys => Volatile.Read(ref _unkeys);

        public bool Keyed => Volatile.Read(ref _keyed) != 0;

        /// <summary>True once the held write has been reached.</summary>
        public bool HeldReached => _held.IsSet;

        /// <summary>Holds the first write of the next burst until <see cref="ReleaseHeld"/>.</summary>
        public void HoldNextBurst()
        {
            _held.Reset();
            _release.Reset();
            Interlocked.Exchange(ref _hold, 1);
        }

        public void ReleaseHeld() => _release.Set();

        /// <summary>Lets the first <paramref name="keepSamples"/> of the next burst through and replaces the rest with noise of the same level, so the far end reads the header and fails the payload.</summary>
        public void GarbleNextBurst(int keepSamples)
        {
            Volatile.Write(ref _garbled, 0);
            Volatile.Write(ref _keep, keepSamples);
            Interlocked.Exchange(ref _garble, 1);
        }

        /// <summary>True once a burst has had its tail replaced.</summary>
        public bool Garbled => Volatile.Read(ref _garbled) != 0;

        public void Write(ReadOnlySpan<float> samples)
        {
            if (Interlocked.Exchange(ref _hold, 0) == 1)
            {
                _held.Set();
                if (!_release.Wait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("the test never released the held burst");
                }
            }

            if (Volatile.Read(ref _garble) == 1)
            {
                float[] copy = samples.ToArray();
                float peak = copy.Length == 0 ? 0f : copy.Max(Math.Abs);
                for (int i = 0; i < copy.Length; i++)
                {
                    if (_sinceKey++ >= _keep)
                    {
                        _noise = (_noise * 1664525u) + 1013904223u;
                        copy[i] = (((_noise >> 8) / (float)(1 << 24)) * 2f - 1f) * Math.Max(peak, 0.1f);
                        Volatile.Write(ref _garbled, 1);
                    }
                }

                peer.Feed(copy);
                return;
            }

            peer.Feed(samples);
        }

        public void Drain()
        {
        }

        public void Key()
        {
            _sinceKey = 0;
            if (Volatile.Read(ref _garbled) != 0)
            {
                Interlocked.Exchange(ref _garble, 0);
            }

            Interlocked.Increment(ref _keys);
            Volatile.Write(ref _keyed, 1);
        }

        public void Unkey()
        {
            Volatile.Write(ref _keyed, 0);
            Interlocked.Increment(ref _unkeys);
        }

        public void Dispose()
        {
            _held.Dispose();
            _release.Dispose();
        }
    }
}
