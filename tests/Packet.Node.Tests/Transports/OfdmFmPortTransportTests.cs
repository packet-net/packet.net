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

namespace Packet.Node.Tests.Transports;

/// <summary>
/// <see cref="OfdmFmPortTransport"/> over real DSP, two stations cross-connected through an
/// in-memory audio pair on a sample clock: one short exchange with decode inline.
/// </summary>
/// <remarks>
/// The audio is sample-for-sample: each station's output is the other station's input. The clock
/// is a <see cref="FakeTimeProvider"/> that moves only when the pump feeds a block of audio, so the
/// run's timeline is the audio's and not the wall clock's. Nothing here overlaps two transmitters:
/// each send is waited out before the next is started. The DSP is real, so this is one exchange,
/// not a seed sweep; the sweeps belong beside the modem in pdn-soundmodem (plan-962 A3).
/// </remarks>
public class OfdmFmPortTransportTests
{
    private const int Rate = 48_000;

    /// <summary>The channel host's read size: 100 ms at 48 kHz.</summary>
    private const int Block = Rate / 10;

    private static readonly TimeSpan BlockTime = TimeSpan.FromMilliseconds(100);

    private static readonly float[] Silence = new float[Block];

    [Fact]
    public async Task Two_Cross_Connected_Ports_Exchange_A_Frame_Each_Way()
    {
        var clock = new FakeTimeProvider();
        using var aAudio = new Pipe(capacitySamples: 4 * Rate);
        using var bAudio = new Pipe(capacitySamples: 4 * Rate);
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
            await FeedAsync(clock, aAudio, bAudio, blocks: 5);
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
            await PumpAsync(clock, aAudio, bAudio, until: () => aAir.HeldReached, blocks: 300);
            sending.IsCompleted.Should().BeFalse("the send completes at the end of its burst, not when it is queued");
            Volatile.Read(ref transmittedByA).Should().Be(0, "the modem has not reported the burst yet");
            aAir.Unkeys.Should().Be(0, "the burst has not finished while its audio is still being written");
            aAir.ReleaseHeld();
            // A's burst is written into B's capture pipe in one go. While that write is in
            // flight the test must not feed B's pipe itself, or the two waiters on the pipe's
            // lock can starve the burst; feed A's capture only until the transmitter unkeys.
            await PumpAsync(
                clock, aAudio, bAudio,
                until: () => !aAir.Keyed,
                blocks: 600,
                feedB: false);
            await PumpAsync(
                clock, aAudio, bAudio,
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
                clock, aAudio, bAudio,
                until: () => Quiet(a, aAir, b, bAir),
                blocks: 300);
            Task<TxCompletion> reply = b.SendAwaitingCompletionAsync(toA);
            await PumpAsync(
                clock, aAudio, bAudio,
                until: () => reply.IsCompleted && receivedByA.Any(f => f.SequenceEqual(toA)),
                blocks: 300);
            await reply;
            receivedByA.Count(f => f.SequenceEqual(toA)).Should().Be(1, "B's frame reaches A exactly once");

            // 5. Neither frame turns up a second time while the channel is quiet.
            await FeedAsync(clock, aAudio, bAudio, blocks: 30);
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
            try
            {
                await Task.WhenAll(drainA, drainB).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Two cross-connected ports, built and paced as in the exchange above.</summary>
    private sealed class Pair : IAsyncDisposable
    {
        public FakeTimeProvider Clock { get; } = new();

        public Pipe AAudio { get; } = new(capacitySamples: 4 * Rate);

        public Pipe BAudio { get; } = new(capacitySamples: 4 * Rate);

        public Air AAir { get; }

        public Air BAir { get; }

        public OfdmFmPortTransport A { get; }

        public OfdmFmPortTransport B { get; }

        public Pair(Microsoft.Extensions.Logging.ILogger? bLogger = null)
        {
            AAir = new Air(BAudio);
            BAir = new Air(AAudio);
            A = new OfdmFmPortTransport(AAudio, AAir, AAir, Clock, Options(Clock), random: new Random(11));
            B = new OfdmFmPortTransport(BAudio, BAir, BAir, Clock, Options(Clock), random: new Random(12), logger: bLogger);
            foreach (OfdmFmPortTransport port in new[] { A, B })
            {
                Pace(port);
            }

            A.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
            B.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        }

        /// <summary>Feeds quiet audio and moves the clock by each block, but not into a pipe whose station is being written to by the other's burst: two feeders on one pipe can starve the burst.</summary>
        public async Task PumpAsync(Func<bool> until, int blocks = 600)
        {
            for (int i = 0; i < blocks && !until(); i++)
            {
                if (!BAir.Keyed)
                {
                    AAudio.Feed(Silence);
                }

                if (!AAir.Keyed)
                {
                    BAudio.Feed(Silence);
                }

                Clock.Advance(BlockTime);
                await Task.Yield();
            }

            if (!until())
            {
                throw new TimeoutException($"the exchange did not happen within {blocks} blocks of audio");
            }
        }

        public bool Quiet => OfdmFmPortTransportTests.Quiet(A, AAir, B, BAir);

        public async ValueTask DisposeAsync()
        {
            AAudio.Dispose();
            BAudio.Dispose();
            await A.DisposeAsync();
            await B.DisposeAsync();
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
            await drain;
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

            // Let the node's stack finish with the connection before the next frame goes: two transmitters on one channel lose both bursts.
            int settle = 0;
            await pair.PumpAsync(() => ++settle > 50);
            await pair.PumpAsync(() => pair.Quiet);

            await pair.A.SendAsync(Ax25Frame.I(node, peer, nr: 0, ns: 0, new byte[100]).ToBytes());
            await pair.PumpAsync(() => heardByA.Any(h => h.Frame.FrameType == Ax25FrameType.Rr && h.Frame.Nr == 1), blocks: 600);

            DateTimeOffset rrAt = heardByA.First(h => h.Frame.FrameType == Ax25FrameType.Rr && h.Frame.Nr == 1).At;
            DateTimeOffset lastClose = finishedAt.Where(t => t <= rrAt).Max();
            (rrAt - lastClose).Should().BeLessThan(TimeSpan.FromSeconds(8), "the acknowledgement went when the burst finished; T2 was 10 s");
        }
        finally
        {
            stop.Cancel();
            pair.AAudio.Dispose();
            pair.BAudio.Dispose();
            await drain;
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

            // Let the node's stack finish with the connection before the next frame goes: two transmitters on one channel lose both bursts.
            int settle = 0;
            await pair.PumpAsync(() => ++settle > 50);
            await pair.PumpAsync(() => pair.Quiet);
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
            pair.AAudio.Dispose();
            pair.BAudio.Dispose();
            await drain;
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
        var input = new Pipe(capacitySamples: 4 * Rate);
        var audio = new Sink();
        string directory = TestPaths.NewDirectory("ofdm-open");
        var config = new OfdmFmTransportConfig { Device = "test" };
        OfdmFmPortTransport? port = null;
        try
        {
            // The production open path, with the device open replaced by this fake. It returns a
            // host that has NOT been started, exactly as the real prepared open does; a transport
            // that started it again would throw "the channel host is already running".
            OfdmFmPortTransport.DeviceOpener = (_, _, _) => Task.FromResult(
                SoundModemChannelHost.Prepare(Rate, input, audio, audio, clock));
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
                await port.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_recent_identification_note_stops_the_first_identification()
    {
        var clock = new FakeTimeProvider();
        var input = new Pipe(capacitySamples: 4 * Rate);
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
            await PumpOneAsync(clock, input, until: () => send.IsCompleted && audio.Keys > 0, blocks: 200);
            await send;

            identifications.Should().Be(0, "the note is inside the fifteen-minute interval");
            audio.Keys.Should().BeGreaterThan(0, "the frame went out, so the run is not vacuous");
        }
        finally
        {
            input.Dispose();
            await port.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_identification_writes_the_note_and_never_sends_morse()
    {
        var clock = new FakeTimeProvider();
        var input = new Pipe(capacitySamples: 4 * Rate);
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
                clock, input, until: () => !starts.IsEmpty && send.IsCompleted && audio.Unkeys >= 2, blocks: 400);
            await send;
            // A Morse, were one queued, would follow the identification's keyup; give it room to go.
            await FeedOneAsync(clock, input, blocks: 300);

            starts.Should().NotBeEmpty("an empty note means the station identifies before its first frame");
            DateTimeOffset written = await port.NoteWritten.WaitAsync(TimeSpan.FromSeconds(10));
            written.Should().Be(starts.First());
            new IdentificationNote(notePath, clock, _ => { }).Read().Should().Be(written);
            morses.Should().Be(0, "the node identifies in band only");
        }
        finally
        {
            input.Dispose();
            await port.DisposeAsync();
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

    private static async Task FeedOneAsync(FakeTimeProvider clock, Pipe input, int blocks)
    {
        for (int i = 0; i < blocks; i++)
        {
            input.Feed(Silence);
            clock.Advance(BlockTime);
            await Task.Yield();
        }
    }

    private static async Task PumpOneAsync(FakeTimeProvider clock, Pipe input, Func<bool> until, int blocks)
    {
        for (int i = 0; i < blocks && !until(); i++)
        {
            input.Feed(Silence);
            clock.Advance(BlockTime);
            await Task.Yield();
        }

        if (!until())
        {
            throw new TimeoutException($"the station did not reach the expected state within {blocks} blocks of audio");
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

    /// <summary>Feeds a fixed number of blocks of quiet audio and moves the clock by each, with
    /// no outcome to wait for.</summary>
    private static async Task FeedAsync(FakeTimeProvider clock, Pipe a, Pipe b, int blocks)
    {
        for (int i = 0; i < blocks; i++)
        {
            a.Feed(Silence);
            b.Feed(Silence);
            clock.Advance(BlockTime);
            await Task.Yield();
        }
    }

    /// <summary>
    /// Feeds one block of quiet audio to each station and moves the sample clock by that block,
    /// until <paramref name="until"/> holds or the block budget runs out. Decode is inline, so a
    /// burst is decoded inside the receive call its last block arrives on; no wall-clock wait is
    /// involved beyond the pipe's own back-pressure.
    /// </summary>
    internal static async Task PumpAsync(
        FakeTimeProvider clock, Pipe a, Pipe b, Func<bool> until, int blocks, bool feedB = true)
    {
        for (int i = 0; i < blocks && !until(); i++)
        {
            a.Feed(Silence);
            if (feedB)
            {
                b.Feed(Silence);
            }

            clock.Advance(BlockTime);
            await Task.Yield();
        }

        if (!until())
        {
            throw new TimeoutException($"the exchange did not happen within {blocks} blocks of audio");
        }
    }

    /// <summary>
    /// A mono 48 kHz audio pipe: a blocking, source-paced input with back-pressure, as a sound
    /// card is. The transport's receive pump reads blocks of <see cref="Block"/> from it; the other
    /// station's output writes samples into it.
    /// </summary>
    internal sealed class Pipe(int capacitySamples) : IAudioInput, IDisposable
    {
        private readonly object _gate = new();
        private readonly Queue<float[]> _pending = new();
        private int _queued;
        private int _offset;
        private bool _closed;

        public int SampleRate => Rate;

        /// <summary>Queues samples, waiting while the pipe is full.</summary>
        public void Feed(ReadOnlySpan<float> samples)
        {
            lock (_gate)
            {
                while (!_closed && _queued + samples.Length > capacitySamples)
                {
                    if (!Monitor.Wait(_gate, TimeSpan.FromSeconds(30)))
                    {
                        throw new TimeoutException("the receive pump did not drain its audio");
                    }
                }

                if (_closed)
                {
                    return;
                }

                _pending.Enqueue(samples.ToArray());
                _queued += samples.Length;
                Monitor.PulseAll(_gate);
            }
        }

        public int Read(Span<float> destination)
        {
            lock (_gate)
            {
                while (_queued == 0 && !_closed)
                {
                    Monitor.Wait(_gate);
                }

                if (_closed)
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
                    _queued -= count;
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
                _queued = 0;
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

            peer.Feed(samples);
        }

        public void Drain()
        {
        }

        public void Key()
        {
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
