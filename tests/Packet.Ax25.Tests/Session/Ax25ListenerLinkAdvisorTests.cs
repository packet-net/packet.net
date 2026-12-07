using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// The optional <see cref="ILinkAdvisor"/> facet is detected by the listener and changes nothing
/// by itself (phase B1): the same exchange puts the same frames on the wire at the same virtual
/// instants with and without the facet.
/// </summary>
public class Ax25ListenerLinkAdvisorTests
{
    private static readonly Callsign LocalCall = new("M9YYY", 0);
    private static readonly Callsign PeerCall = new("GB7BPQ", 1);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task The_same_frames_go_out_at_the_same_virtual_instants_with_and_without_the_facet()
    {
        var without = await InstantsAsync(withFacet: false);
        var with = await InstantsAsync(withFacet: true);

        with.Should().Equal(without);
        with.Count.Should().BeGreaterThan(3, "the acknowledgement and at least one retry must have been sent");
    }

    /// <summary>Each frame sent after the connect, with the 100 ms step at which it appeared.</summary>
    private static async Task<List<(int Step, string Hex)>> InstantsAsync(bool withFacet)
    {
        var time = new FakeTimeProvider();
        ObservableList<ReadOnlyMemory<byte>> sent;
        Action<Ax25Frame> inject;
        IAx25Transport modem;
        if (withFacet)
        {
            var m = new AdvisorModem();
            (modem, sent, inject) = (m, m.SentFrames, m.Inject);
        }
        else
        {
            var m = new LoopbackModem();
            (modem, sent, inject) = (m, m.SentFrames, m.InjectInbound);
        }

        await using var listener = new Ax25Listener(modem, new Ax25ListenerOptions
        {
            MyCall = LocalCall,
            T1V = TimeSpan.FromSeconds(2),
            T2 = TimeSpan.FromMilliseconds(500),
            T3 = TimeSpan.FromSeconds(20),
        }, time);

        var accepted = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionAccepted += (_, e) => accepted.TrySetResult(e.Session);
        await listener.StartAsync();

        inject(Ax25Frame.Sabm(LocalCall, PeerCall));
        var session = await accepted.Task.WithTimeout(Budget);
        await sent.WaitForCountAsync(1, Budget);
        await ListenerTestSupport.WaitFor(() => session.CurrentState == "Connected", Budget);

        inject(Ax25Frame.I(LocalCall, PeerCall, nr: 0, ns: 0, info: new byte[] { 1 }, pollBit: false));
        await ListenerTestSupport.WaitFor(() => session.Context.VR == 1, Budget);
        listener.SendData(session, new byte[] { 0xAA });

        var instants = new List<(int, string)>();
        var seen = sent.Count;
        for (var step = 1; step <= 400; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            var now = sent.Count;
            for (; seen < now; seen++)
            {
                instants.Add((step, Convert.ToHexString(sent[seen].Span)));
            }
        }
        return instants;
    }

    [Fact]
    public async Task The_listener_logs_one_line_when_it_finds_the_facet_and_none_without()
    {
        var withLogger = new CapturingLogger();
        await using (new Ax25Listener(new AdvisorModem(), new Ax25ListenerOptions { MyCall = LocalCall }, new FakeTimeProvider(), withLogger))
        {
        }
        withLogger.Lines.Count(l => l.Contains("link advice")).Should().Be(1);

        var withoutLogger = new CapturingLogger();
        await using (new Ax25Listener(new LoopbackModem(), new Ax25ListenerOptions { MyCall = LocalCall }, new FakeTimeProvider(), withoutLogger))
        {
        }
        withoutLogger.Lines.Count(l => l.Contains("link advice")).Should().Be(0);
    }

    [Fact]
    public void TxCompletion_carries_an_optional_reply_wait_upper_that_defaults_to_null()
    {
        var t = DateTimeOffset.UnixEpoch;
        new TxCompletion(t, t).ReplyWaitUpper.Should().BeNull();
        new TxCompletion(t, t) { ReplyWaitUpper = TimeSpan.FromSeconds(4) }.ReplyWaitUpper
            .Should().Be(TimeSpan.FromSeconds(4));
    }
}
