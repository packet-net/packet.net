using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using static Packet.Ax25.Tests.Session.ListenerTestSupport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// Figure C5.2 Negotiating saves MDL-NEGOTIATE Request, so offering a second request while the
/// MDL is already negotiating would start a second XID exchange when the first ends. The
/// listener keeps the old drop by not posting a request to a negotiating MDL (the post-UA
/// internal signal and the pre-connect probe both guard). A link reset now stops the old MDL
/// when the data link leaves the connected states (packet.net#1019), so the first test checks
/// that the old TM201 is stopped and the reconnected link runs one fresh exchange. The second
/// starts a dial with the pre-connect probe on while the cached session's connected MDL is
/// still negotiating: no second request may be posted.
/// </summary>
public sealed class Ax25ListenerXidGuardTests
{
    private static readonly Callsign Local = new("N0AAA", 3);
    private static readonly Callsign Peer = new("N0BBB", 3);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private static List<Ax25Frame> Sent(LoopbackModem modem) =>
        modem.SentFrames.SnapshotList()
            .Select(b => Ax25Frame.TryParse(b.Span, Ax25ParseOptions.Lenient, out var f) ? f : null)
            .Where(f => f is not null)
            .Select(f => f!)
            .ToList();

    [Fact]
    public async Task A_link_reset_stops_the_old_XID_exchange_and_the_reconnected_link_runs_one_fresh_one()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            N2 = 2,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(Peer, Local, extended: true, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget); // SABME
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;

        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        var connected = await dial.WithTimeout(Budget);
        connected.Should().BeSameAs(session);
        await modem.SentFrames.WaitForCountAsync(2, Budget); // post-UA XID command
        session.CurrentState.Should().Be("Connected");
        Sent(modem)[1].FrameType.Should().Be(Ax25FrameType.Xid);

        // Reset the link from Connected: SABME goes out and the state is AwaitingV22Connection.
        // Leaving the connected states stops the old MDL, so the old exchange's TM201 is gone.
        session.PostEvent(new DlConnectRequest());
        await modem.SentFrames.WaitForCountAsync(3, Budget);
        session.CurrentState.Should().Be("AwaitingV22Connection");
        time.Advance(TimeSpan.FromMilliseconds(3050));
        Sent(modem).Count(f => f.FrameType == Ax25FrameType.Xid).Should().Be(1,
            "the old exchange stopped with the link, so its TM201 did not retry");

        // Its UA runs the post-UA MDL-NEGOTIATE Request on the new link. Wait for the transition
        // to finish (after its actions).
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TransitionFired += (_, t) =>
        {
            if (t.From == "AwaitingV22Connection" && t.Next == "Connected")
            {
                reconnected.TrySetResult();
            }
        };
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        await reconnected.Task.WaitAsync(Budget);

        session.CurrentState.Should().Be("Connected");
        Sent(modem).Count(f => f.FrameType == Ax25FrameType.Xid).Should().Be(2,
            "the reconnected link opens one fresh XID exchange");

        // Exhaust the fresh negotiation on the fake clock: its initial command plus NM201 = 2
        // retries, then give-up. No second exchange starts behind it.
        for (int i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(3050));
        }

        var commands = Sent(modem).Where(f => f.FrameType == Ax25FrameType.Xid).ToList();
        commands.Should().HaveCount(4, "one old command plus one fresh exchange of 1 + NM201 = 2 retries");
        commands.Should().OnlyContain(f => f.IsCommand);
    }

    [Fact]
    public async Task A_pre_connect_probe_does_not_start_a_second_negotiation_while_the_cached_MDL_is_negotiating()
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            N2 = 2,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        // First dial without the probe: after the UA the MDL starts its post-UA XID exchange.
        var firstDial = listener.ConnectAsync(Peer, Local, extended: true, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget); // SABME
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;
        modem.InjectInbound(Ax25Frame.Ua(Local, Peer, finalBit: true));
        var connected = await firstDial.WithTimeout(Budget);
        connected.Should().BeSameAs(session);
        await modem.SentFrames.WaitForCountAsync(2, Budget); // post-UA XID command
        session.CurrentState.Should().Be("Connected");
        Sent(modem)[1].FrameType.Should().Be(Ax25FrameType.Xid);

        // Second dial with the pre-connect probe on, while the cached session's MDL is still
        // negotiating the first exchange. It must not offer another MDL-NEGOTIATE Request.
        using var cancel = new CancellationTokenSource();
        var probeDial = listener.ConnectAsync(
            Peer, Local, extended: true, preConnectXidNegotiatesSrej: true, cancel.Token);
        Sent(modem).Count(f => f.FrameType == Ax25FrameType.Xid).Should().Be(1,
            "the cached MDL is already negotiating, so the probe must not post a second request");

        // Exhaust the first negotiation on the fake clock: the initial command plus NM201 = 2
        // retries, then give-up. A request wrongly posted by the probe would be saved and would
        // start a second exchange from Ready.
        for (int i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(3050));
        }

        Sent(modem).Count(f => f.FrameType == Ax25FrameType.Xid).Should().Be(3,
            "one XID command and NM201 = 2 retries; the probe's duplicate request did not start a second exchange");

        cancel.Cancel();
        var act = async () => await probeDial;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
