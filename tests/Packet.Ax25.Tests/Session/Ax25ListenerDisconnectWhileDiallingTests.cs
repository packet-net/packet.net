using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// AX.25 2.3 fix E (figures C4.2 and C4.6 save DL-DISCONNECT Request while connecting): a
/// disconnect asked for while a dial is outstanding is held and honoured once the dial settles.
/// Where it used to be lost, a dial that succeeds now ends with a DISC, and one that fails is
/// answered by a DL-DISCONNECT confirm from Disconnected.
/// </summary>
public sealed class Ax25ListenerDisconnectWhileDiallingTests
{
    private static readonly Callsign LocalCall = new("N0AAA", 4);
    private static readonly Callsign PeerCall = new("N0BBB", 4);

    private static List<Ax25Frame> Sent(LoopbackModem modem) => modem.SentFrames.SnapshotList()
        .Select(b => Ax25Frame.TryParse(b.Span, Ax25ParseOptions.Lenient, out var f) ? f : null)
        .Where(f => f is not null).Select(f => f!).ToList();

    private static (Ax25Listener Listener, LoopbackModem Modem) NewListener()
    {
        var modem = new LoopbackModem();
        var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            PreConnectXidNegotiatesSrej = false,
        }, new FakeTimeProvider());
        return (listener, modem);
    }

    [Theory]
    [InlineData(false, "AwaitingConnection")]
    [InlineData(true, "AwaitingV22Connection")]
    public async Task A_disconnect_asked_for_while_dialling_goes_out_as_a_DISC_once_the_UA_arrives(bool extended, string dialState)
    {
        var (listener, modem) = NewListener();
        await using var _ = listener;
        await listener.StartAsync();

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABM(E)
        var session = listener.ActiveSessions.Single();
        session.CurrentState.Should().Be(dialState);

        session.PostEvent(new DlDisconnectRequest());
        session.CurrentState.Should().Be(dialState, "the request is held while the dial is outstanding");
        session.HeldInputs.Should().ContainSingle();
        Sent(modem).Should().ContainSingle("nothing but the SABM(E) has gone out");

        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));
        await dial.WithTimeout(TimeSpan.FromSeconds(5));

        // SABM(E), then the DISC the held request became. (A v2.2 link may put an XID between.)
        await ListenerTestSupport.WaitFor(() => Sent(modem).Any(f => f.FrameType == Ax25FrameType.Disc),
            TimeSpan.FromSeconds(5), "the held disconnect is sent once the link is up");
        Sent(modem).Last().FrameType.Should().Be(Ax25FrameType.Disc);
        session.CurrentState.Should().Be("AwaitingRelease");
        session.HeldInputs.Should().BeEmpty();

        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));
        await ListenerTestSupport.WaitFor(() => session.CurrentState == "Disconnected", TimeSpan.FromSeconds(5), "the DISC is answered");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disconnect_asked_for_while_dialling_is_confirmed_from_Disconnected_when_the_dial_fails(bool extended)
    {
        var (listener, modem) = NewListener();
        await using var _ = listener;
        await listener.StartAsync();
        var signals = new List<DataLinkSignal>();

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABM(E)
        var session = listener.ActiveSessions.Single();
        session.DataLinkSignalEmitted += (_, s) => { lock (signals) { signals.Add(s); } };
        session.PostEvent(new DlDisconnectRequest());

        // The peer refuses. A DM to a SABME falls back to a SABM (the disconnect stays held across
        // the fallback, both states save it); the next DM ends the dial.
        modem.InjectInbound(Ax25Frame.Dm(LocalCall, PeerCall, finalBit: true));
        if (extended)
        {
            await modem.SentFrames.WaitForCountAsync(2, TimeSpan.FromSeconds(2));   // SABM
            session.HeldInputs.Should().ContainSingle();
            modem.InjectInbound(Ax25Frame.Dm(LocalCall, PeerCall, finalBit: true));
        }

        var act = async () => await dial.WithTimeout(TimeSpan.FromSeconds(5));
        (await act.Should().ThrowAsync<Ax25ConnectFailedException>()).Which
            .Failure.Should().Be(Ax25ConnectFailure.Refused);

        await ListenerTestSupport.WaitFor(() => { lock (signals) { return signals.OfType<DataLinkDisconnectConfirm>().Any(); } },
            TimeSpan.FromSeconds(5), "Disconnected answers the held request");
        session.CurrentState.Should().Be("Disconnected");
        session.HeldInputs.Should().BeEmpty();
        Sent(modem).Should().NotContain(f => f.FrameType == Ax25FrameType.Disc, "there was no link to release");
    }

    /// <summary>Fix E: figure C5.2 saves a second MDL-NEGOTIATE Request while negotiating, so one offered
    /// to a negotiating MDL would be held and opened as a second XID exchange once the first ends. The
    /// listener does not offer it: a silent peer's probe is still open when the UA arrives and the
    /// data link raises its post-UA request.</summary>
    [Fact]
    public async Task A_post_UA_negotiate_request_during_an_open_probe_does_not_start_a_second_exchange()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            T1V = TimeSpan.FromMilliseconds(200),   // the probe waits 1.5 s, TM201 is 3 s
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: true, preConnectXidNegotiatesSrej: true);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(5));   // the XID probe
        var xid = Sent(modem).Single();
        xid.FrameType.Should().Be(Ax25FrameType.Xid);

        // The probe's budget runs out on the listener's clock, and the SABM goes on the air with the
        // XID exchange still open (TM201 has not run out).
        await ListenerTestSupport.WaitFor(() =>
        {
            time.Advance(TimeSpan.FromMilliseconds(50));   // 1.5 s is 30 steps; TM201 (3 s) is 60
            return Sent(modem).Any(f => f.FrameType == Ax25FrameType.Sabme);
        }, TimeSpan.FromSeconds(10), "the probe gives up and the SABM goes on the air");

        Sent(modem).Should().Contain(f => f.FrameType == Ax25FrameType.Sabme, "the probe gave up waiting and dialled");
        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));
        var session = await dial.WithTimeout(TimeSpan.FromSeconds(5));
        session.Context.ParametersNegotiated.Should().BeFalse("nothing was settled, so the data link asks for a negotiation");

        // The peer answers the probe at last: the exchange ends. A held second request would now
        // open another.
        modem.InjectInbound(Ax25Frame.Xid(LocalCall, PeerCall, xid.Info.Span, isCommand: false, pollFinal: true));
        await ListenerTestSupport.WaitFor(() => session.Context.ParametersNegotiated, TimeSpan.FromSeconds(5), "the response is merged");

        Sent(modem).Count(f => f.FrameType == Ax25FrameType.Xid).Should().Be(1, "one exchange, not a second");
    }
}
