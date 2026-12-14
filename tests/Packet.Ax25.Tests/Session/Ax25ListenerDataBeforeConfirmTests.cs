using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using static Packet.Ax25.Tests.Session.ListenerTestSupport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// AX.25 2.3, figure C4.2 (Awaiting Connection): data offered while a Layer 3 connect is
/// outstanding is dropped, not queued (Packet.Ax25.Sdl 0.13.0, fix B; Tom's ruling on
/// packet-net/packet.net#969 is that there is no quirk to keep the old queuing). Callers send
/// only on a session that has confirmed; this pins what a caller that does not gets.
/// </summary>
public sealed class Ax25ListenerDataBeforeConfirmTests
{
    private static readonly Callsign LocalCall = new("N0AAA", 3);
    private static readonly Callsign PeerCall = new("N0BBB", 3);

    [Fact]
    public async Task Data_sent_on_a_mod8_dial_before_the_ua_is_not_sent_and_nothing_throws()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: false, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABM
        var session = listener.ActiveSessions.Single();
        session.CurrentState.Should().Be("AwaitingConnection");

        var early = () => listener.SendData(session, new byte[] { 0xE1, 0xE2 });
        early.Should().NotThrow();

        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));
        await dial.WithTimeout(TimeSpan.FromSeconds(5));

        session.CurrentState.Should().Be("Connected");
        session.Context.IFrameQueue.Count.Should().Be(0, "the early data was dropped, not queued behind the connect");
        modem.SentFrames.Count.Should().Be(1, "nothing but the SABM went out");

        // A send after the confirm goes out as an I frame carrying only that payload.
        listener.SendData(session, new byte[] { 0xA1 });
        await modem.SentFrames.WaitForCountAsync(2, TimeSpan.FromSeconds(2));
        Ax25Frame.TryParse(modem.SentFrames[1].Span, out var sent).Should().BeTrue();
        sent!.Info.ToArray().Should().Equal(new byte[] { 0xA1 });
    }

    /// <summary>A FRMR that does not reject our XID, arriving while the post-UA negotiation is open,
    /// is the data link's, not the MDL's (figure C5.2 takes the XID Rejected? = No arm, which does
    /// nothing): the link re-establishes with a SABME as it does for any FRMR on an up link.</summary>
    [Fact]
    public async Task A_frmr_that_does_not_reject_the_xid_reaches_the_data_link_during_negotiation()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(PeerCall, LocalCall, extended: true, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, TimeSpan.FromSeconds(2));   // SABME
        modem.InjectInbound(Ax25Frame.Ua(LocalCall, PeerCall, finalBit: true));
        await dial.WithTimeout(TimeSpan.FromSeconds(5));
        await modem.SentFrames.WaitForCountAsync(2, TimeSpan.FromSeconds(2));   // XID command: the MDL is negotiating
        Ax25Frame.TryParse(modem.SentFrames[1].Span, out var xid).Should().BeTrue();
        (xid!.Control & 0xEF).Should().Be(0xAF);

        // A FRMR of an I frame (control 0x00), not of the XID.
        modem.InjectInbound(Ax25Frame.Frmr(LocalCall, PeerCall, info: new byte[] { 0x00, 0x00, 0x01 }));

        await modem.SentFrames.WaitForCountAsync(3, TimeSpan.FromSeconds(5));
        Ax25Frame.TryParse(modem.SentFrames[2].Span, out var again).Should().BeTrue();
        (again!.Control & 0xEF).Should().Be(0x6F, "the data link handled the FRMR and re-established with a SABME");
    }
}
