using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Core;
using Xunit;
using static Packet.Ax25.Tests.Session.ListenerTestSupport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// packet.net#1020 (packethacking/ax25spec#99): in the saves scenario a held DL-DISCONNECT
/// Request takes the link from Awaiting Connection to Connected and straight on to Awaiting
/// Release in one dispatch, so a duplicated copy of the connecting UA arrives while the session
/// is waiting for the DISC's answer. figc4.3's UA arm (F=1) would take that copy as the answer
/// and go Disconnected even if the DISC was lost and the peer is still connected. The
/// connecting-UA window stays open into that Awaiting Release so the duplicate is dropped.
/// </summary>
public sealed class Ax25ListenerDuplicateConnectUaReleaseTests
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_duplicate_connecting_UA_in_AwaitingRelease_does_not_answer_the_held_disconnect(bool extended)
    {
        var time = new FakeTimeProvider();
        var modem = new LoopbackModem();
        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = Local,
            PreConnectXidNegotiatesSrej = false,
        }, time);
        await listener.StartAsync();

        var dial = listener.ConnectAsync(Peer, Local, extended, preConnectXidNegotiatesSrej: false);
        await modem.SentFrames.WaitForCountAsync(1, Budget);
        var session = listener.ActiveSessions.Should().ContainSingle().Subject;
        session.CurrentState.Should().Be(extended ? "AwaitingV22Connection" : "AwaitingConnection");

        var signals = new ConcurrentQueue<DataLinkSignal>();
        session.DataLinkSignalEmitted += (_, sig) => signals.Enqueue(sig);

        session.PostEvent(new DlDisconnectRequest());
        session.HeldInputs.Should().ContainSingle("AwaitingConnection saves DL-DISCONNECT Request");

        var connectingUa = Ax25Frame.Ua(Local, Peer, finalBit: true);
        modem.InjectInbound(connectingUa);

        // The UA connects the link and the held disconnect sends DISC at once. On mod-128 the
        // post-UA XID command also goes out before DISC in this branch.
        await modem.SentFrames.WaitForCountAsync(extended ? 3 : 2, Budget);
        var connected = await dial.WithTimeout(Budget);
        connected.Should().BeSameAs(session);
        session.CurrentState.Should().Be("AwaitingRelease");
        Sent(modem)[^1].FrameType.Should().Be(Ax25FrameType.Disc);

        // A duplicate of the UA that connected the link cannot answer the DISC.
        var before = Sent(modem).Count;
        modem.InjectInbound(connectingUa);

        // A peer DISC sentinel is always answered with one frame: UA while AwaitingRelease,
        // DM if the session wrongly fell to Disconnected on the duplicate.
        modem.InjectInbound(Ax25Frame.Disc(Local, Peer));
        await modem.SentFrames.WaitForCountAsync(before + 1, Budget);

        session.CurrentState.Should().Be("AwaitingRelease",
            "the duplicate connecting UA is dropped, not taken as the DISC's answer");
        signals.OfType<DataLinkDisconnectConfirm>().Should().BeEmpty();

        // The release still completes on a real answer to the DISC.
        var confirmed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDisconnectConfirm)
            {
                confirmed.TrySetResult(session.CurrentState);
            }
        };
        modem.InjectInbound(Ax25Frame.Dm(Local, Peer, finalBit: true));
        var stateAtConfirm = await confirmed.Task.WaitAsync(Budget);
        stateAtConfirm.Should().Be("Disconnected");
        session.CurrentState.Should().Be("Disconnected");
    }
}
