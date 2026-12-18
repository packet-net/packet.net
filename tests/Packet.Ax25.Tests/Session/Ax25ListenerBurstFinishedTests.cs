using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Packet.Core;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// Story 2.5 (phase B4): with a transport that has the <see cref="Packet.Ax25.Transport.ILinkAdvisor"/>
/// facet, a finished burst cancels T2 and posts the seize confirm at once for every session with an
/// acknowledgement pending, so the cumulative RR goes when the burst ends instead of T2 later. T2
/// stays as the backstop. Fake clock only; sends record synchronously and the burst handler runs on
/// the pump thread, so after waiting for the handler to return the counts are exact.
/// </summary>
public class Ax25ListenerBurstFinishedTests
{
    private static readonly Callsign LocalCall = new("M9YYY", 0);
    private static readonly Callsign PeerCall = new("GB7BPQ", 1);
    private static readonly Callsign OtherPeer = new("G4ABC", 2);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan T2 = TimeSpan.FromSeconds(3);

    private sealed class Rig : IAsyncDisposable
    {
        public required AdvisorModem Modem { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required Ax25Listener Listener { get; init; }
        public required Dictionary<Callsign, Ax25Session> Sessions { get; init; }

        public Ax25Session Session => Sessions[PeerCall];

        public int Sent => Modem.SentFrames.Count;

        public static async Task<Rig> Connect(params Callsign[] peers)
        {
            var modem = new AdvisorModem();
            var time = new FakeTimeProvider();
            var listener = new Ax25Listener(modem, new Ax25ListenerOptions
            {
                MyCall = LocalCall,
                T1V = TimeSpan.FromSeconds(30),
                T2 = T2,
                T3 = TimeSpan.FromHours(1),
            }, time);

            var sessions = new Dictionary<Callsign, Ax25Session>();
            listener.SessionAccepted += (_, e) => sessions[e.Session.Context.Remote] = e.Session;
            await listener.StartAsync();

            foreach (var (peer, index) in (peers.Length == 0 ? [PeerCall] : peers).Select((p, i) => (p, i)))
            {
                modem.Inject(Ax25Frame.Sabm(LocalCall, peer));
                await modem.SentFrames.WaitForCountAsync(index + 1, Budget);   // the UA
                await ListenerTestSupport.WaitFor(
                    () => sessions.TryGetValue(peer, out var s) && s.CurrentState == "Connected", Budget);
            }
            return new Rig { Modem = modem, Time = time, Listener = listener, Sessions = sessions };
        }

        public static Ax25Frame IFrame(Callsign from, int ns)
            => Ax25Frame.I(LocalCall, from, nr: 0, ns: (byte)ns, info: new[] { (byte)ns }, pollBit: false);

        /// <summary>Inject a burst and wait until the listener has handled its finish.</summary>
        public async Task BurstAsync(IEnumerable<Ax25Frame> frames, bool decoded = true)
        {
            var before = Modem.BurstsHandled;
            Modem.InjectBurst(frames, decoded);
            await ListenerTestSupport.WaitFor(() => Modem.BurstsHandled == before + 1, Budget);
        }

        public ValueTask DisposeAsync() => Listener.DisposeAsync();

        public IEnumerable<Ax25Frame> SentParsed(int skip = 0)
            => Modem.SentFrames.SnapshotList().Skip(skip).Select(b =>
            {
                Ax25Frame.TryParse(b.Span, out var f).Should().BeTrue();
                return f!;
            });
    }

    private static bool IsRr(Ax25Frame f) => (f.Control & 0x0F) == 0x01;

    private static int Nr(Ax25Frame f) => f.Control >> 5;

    [Fact]
    public async Task The_RR_goes_when_the_burst_finishes_and_T2_is_stopped()
    {
        await using var rig = await Rig.Connect();
        var start = rig.Time.GetUtcNow();

        await rig.BurstAsync([Rig.IFrame(PeerCall, 0)]);

        rig.Sent.Should().Be(2, "the UA and the RR, with no time having passed");
        rig.Time.GetUtcNow().Should().Be(start);
        rig.SentParsed(1).Single().Should().Match<Ax25Frame>(f => IsRr(f) && Nr(f) == 1);

        rig.Time.Advance(T2 * 2);
        rig.Sent.Should().Be(2, "T2 was stopped, so it sends nothing later");
    }

    [Fact]
    public async Task Several_I_frames_then_one_signal_give_one_RR_with_the_last_NR()
    {
        await using var rig = await Rig.Connect();

        await rig.BurstAsync(Enumerable.Range(0, 4).Select(i => Rig.IFrame(PeerCall, i)));

        rig.Sent.Should().Be(2);
        rig.SentParsed(1).Single().Should().Match<Ax25Frame>(f => IsRr(f) && Nr(f) == 4);
        rig.Time.Advance(T2 * 2);
        rig.Sent.Should().Be(2);
    }

    [Fact]
    public async Task A_signal_with_nothing_pending_sends_nothing()
    {
        await using var rig = await Rig.Connect();

        await rig.BurstAsync([]);
        await rig.BurstAsync([], decoded: false);

        rig.Sent.Should().Be(1, "only the UA");
        rig.Time.Advance(T2 * 2);
        rig.Sent.Should().Be(1);
    }

    [Fact]
    public async Task A_burst_that_failed_to_decode_still_flushes_what_is_pending()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.Inject(Rig.IFrame(PeerCall, 0));
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VR == 1, Budget);
        rig.Sent.Should().Be(1, "T2 has not run and no burst has finished");

        rig.Modem.InjectBurstMarker(decoded: false);
        await ListenerTestSupport.WaitFor(() => rig.Modem.BurstsHandled == 1, Budget);

        rig.Sent.Should().Be(2);
        rig.SentParsed(1).Single().Should().Match<Ax25Frame>(f => IsRr(f) && Nr(f) == 1);
    }

    [Fact]
    public async Task The_signal_after_T2_has_already_acknowledged_sends_nothing_more()
    {
        await using var rig = await Rig.Connect();

        // Wait for the transition to commit, not for V(r) alone: V(r) moves inside the action
        // chain, before the LM-SEIZE action arms T2, so advancing then can miss the timer.
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<TransitionSpec> handler = (_, t) =>
        {
            if (t.On == SdlEvent.IReceived)
            {
                received.TrySetResult();
            }
        };
        rig.Session.TransitionFired += handler;
        try
        {
            rig.Modem.Inject(Rig.IFrame(PeerCall, 0));
            await received.Task.WaitAsync(Budget);
        }
        finally
        {
            rig.Session.TransitionFired -= handler;
        }
        rig.Session.Context.VR.Should().Be(1);

        rig.Time.Advance(T2 + TimeSpan.FromMilliseconds(1));
        rig.Sent.Should().Be(2, "the backstop: with no signal, T2 acknowledges as before");

        await rig.BurstAsync([]);
        rig.Sent.Should().Be(2, "one RR, not two");
    }

    [Fact]
    public async Task The_signal_then_T2_expiry_gives_one_RR()
    {
        await using var rig = await Rig.Connect();
        await rig.BurstAsync([Rig.IFrame(PeerCall, 0)]);
        rig.Sent.Should().Be(2);

        rig.Time.Advance(T2 * 2);

        rig.Sent.Should().Be(2);
    }

    [Fact]
    public async Task Every_session_with_an_acknowledgement_pending_is_flushed()
    {
        await using var rig = await Rig.Connect(PeerCall, OtherPeer);

        await rig.BurstAsync([Rig.IFrame(PeerCall, 0), Rig.IFrame(OtherPeer, 0), Rig.IFrame(OtherPeer, 1)]);

        rig.Sent.Should().Be(4, "two UAs and one RR for each session");
        var rrs = rig.SentParsed(2).ToList();
        rrs.Should().OnlyContain(f => IsRr(f));
        rrs.Single(f => f.Destination.Callsign.Equals(PeerCall)).Should().Match<Ax25Frame>(f => Nr(f) == 1);
        rrs.Single(f => f.Destination.Callsign.Equals(OtherPeer)).Should().Match<Ax25Frame>(f => Nr(f) == 2);
    }

    [Fact]
    public async Task Queued_data_carries_the_acknowledgement_and_no_RR_follows()
    {
        await using var rig = await Rig.Connect();
        rig.Modem.Inject(Rig.IFrame(PeerCall, 0));
        rig.Modem.Inject(Rig.IFrame(PeerCall, 1));
        await ListenerTestSupport.WaitFor(() => rig.Session.Context.VR == 2, Budget);

        rig.Listener.SendData(rig.Session, new byte[] { 0x55 });
        rig.Sent.Should().Be(2, "the UA and our I frame, which carries N(R)=2");
        Nr(rig.SentParsed(1).Single()).Should().Be(2);

        rig.Modem.InjectBurstMarker(decoded: true);
        await ListenerTestSupport.WaitFor(() => rig.Modem.BurstsHandled == 1, Budget);

        rig.Sent.Should().Be(2, "the I frame already acknowledged, so the signal sends nothing");
    }

    [Fact]
    public async Task A_second_burst_acknowledges_again_with_the_newer_NR()
    {
        await using var rig = await Rig.Connect();

        await rig.BurstAsync([Rig.IFrame(PeerCall, 0)]);
        await rig.BurstAsync([Rig.IFrame(PeerCall, 1), Rig.IFrame(PeerCall, 2)]);

        rig.Sent.Should().Be(3);
        rig.SentParsed(1).Select(Nr).Should().Equal(1, 3);
    }
}
