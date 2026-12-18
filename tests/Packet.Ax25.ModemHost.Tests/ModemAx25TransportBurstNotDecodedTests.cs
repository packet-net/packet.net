using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Core;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>A modem that states BurstNotDecoded is listened to, and each report becomes one plain line for the host. Nothing is resent or timed differently.</summary>
public class ModemAx25TransportBurstNotDecodedTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly LinkAddress Far = LinkAddress.FromAscii("M0XYZ-1");

    private sealed class Rig : IAsyncDisposable
    {
        public Rig(ModemCapabilities? capabilities = null)
        {
            Modem = new FakePacketModem();
            if (capabilities is { } stated)
            {
                Modem.Capabilities = stated;
            }

            Port = ModemFramePort.Attach(Modem);
            Transport = new ModemAx25Transport(Port, Modem, new FakeTimeProvider(Start));
            Transport.BurstNotDecodedReported += Lines.Add;
        }

        public FakePacketModem Modem { get; }

        public ModemFramePort Port { get; }

        public ModemAx25Transport Transport { get; }

        public List<string> Lines { get; } = [];

        public HostTag Send(byte[] frame)
        {
            _ = Transport.SendAsync(frame);
            return Modem.Sends[^1].Tag;
        }

        /// <summary>Sends the call and its answer, so that the link's control-field width is known.</summary>
        public void Link(bool extended)
        {
            Send(extended
                ? Ax25Frame.Sabme(FramePortFrames.Call("M0XYZ-1"), FramePortFrames.Call("G4ABC-1")).ToBytes()
                : FramePortFrames.Sabm("M0XYZ-1", "G4ABC-1"));
            Send(FramePortFrames.Ua("M0XYZ-1", "G4ABC-1"));
        }

        public void Report(params HostTag[] tags) => Modem.RaiseBurstNotDecoded(new BurstNotDecodedEvent(Far, tags));

        public async ValueTask DisposeAsync()
        {
            await Transport.DisposeAsync();
            Port.Dispose();
        }
    }

    [Fact]
    public async Task A_burst_of_I_frames_is_reported_with_their_send_numbers()
    {
        await using var rig = new Rig();
        rig.Link(extended: false);
        HostTag one = rig.Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", 3, 0));
        HostTag two = rig.Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", 4, 0));

        rig.Report(one, two);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: I N(S)=3, I N(S)=4");
        rig.Modem.Sends.Should().HaveCount(4, "the call, its answer and the two I frames; a report resends nothing");
    }

    [Fact]
    public async Task A_burst_with_an_RR_is_reported_with_its_receive_number()
    {
        await using var rig = new Rig();
        rig.Link(extended: false);
        HostTag rr = rig.Send(FramePortFrames.Rr("M0XYZ-1", "G4ABC-1"));

        rig.Report(rr);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: RR N(R)=3");
    }

    [Fact]
    public async Task Other_frames_are_named_by_type()
    {
        await using var rig = new Rig();
        rig.Link(extended: false);
        HostTag rnr = rig.Send(FramePortFrames.Rnr("M0XYZ-1", "G4ABC-1"));
        HostTag rej = rig.Send(FramePortFrames.Rej("M0XYZ-1", "G4ABC-1"));
        HostTag dm = rig.Send(FramePortFrames.Dm("M0XYZ-1", "G4ABC-1"));

        rig.Report(rnr, rej, dm);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: RNR N(R)=3, REJ N(R)=3, other DM");
    }

    [Fact]
    public async Task Tags_the_transport_does_not_know_are_unknown()
    {
        await using var rig = new Rig();
        HostTag known = rig.Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", 1, 0));

        rig.Report(new HostTag(9_999));
        rig.Report(known, new HostTag(9_998));

        rig.Lines.Should().Equal(
            "burst to M0XYZ-1 not decoded: unknown tags",
            "burst to M0XYZ-1 not decoded: I control 02F0 (modulo unknown), 1 unknown");
    }

    [Fact]
    public async Task A_repeated_report_is_said_again_and_marked()
    {
        await using var rig = new Rig();
        rig.Link(extended: false);
        HostTag tag = rig.Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", 2, 0));

        rig.Report(tag);
        rig.Report(tag);

        rig.Lines.Should().Equal(
            "burst to M0XYZ-1 not decoded: I N(S)=2",
            "burst to M0XYZ-1 not decoded: I N(S)=2 (repeat report)");
    }

    [Fact]
    public async Task A_report_for_a_frame_already_transmitted_still_knows_it()
    {
        await using var rig = new Rig();
        rig.Link(extended: false);
        HostTag tag = rig.Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", 5, 0));
        rig.Modem.RaiseTransmitted(new TransmittedEvent(tag, Far, 1, null, 0, 1.0, 1.0, 0, 0));

        rig.Report(tag);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: I N(S)=5");
    }

    [Fact]
    public async Task On_a_modulo_128_link_an_I_frame_shows_all_seven_bits_of_its_send_number()
    {
        await using var rig = new Rig();
        rig.Link(extended: true);
        HostTag tag = rig.Send(Ax25Frame.I(FramePortFrames.Call("M0XYZ-1"), FramePortFrames.Call("G4ABC-1"), nr: 77, ns: 100, Array.Empty<byte>(), extended: true).ToBytes());

        rig.Report(tag);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: I N(S)=100");
    }

    [Fact]
    public async Task On_a_modulo_128_link_supervisory_frames_show_their_receive_number()
    {
        await using var rig = new Rig();
        rig.Link(extended: true);
        Callsign to = FramePortFrames.Call("M0XYZ-1");
        Callsign from = FramePortFrames.Call("G4ABC-1");
        HostTag rr = rig.Send(Ax25Frame.Rr(to, from, 100, isCommand: false, extended: true).ToBytes());
        HostTag rnr = rig.Send(Ax25Frame.Rnr(to, from, 101, isCommand: false, extended: true).ToBytes());
        HostTag rej = rig.Send(Ax25Frame.Rej(to, from, 102, isCommand: false, extended: true).ToBytes());

        rig.Report(rr, rnr, rej);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: RR N(R)=100, RNR N(R)=101, REJ N(R)=102");
    }

    [Fact]
    public async Task A_link_whose_width_is_not_known_shows_the_control_octets_and_no_number()
    {
        await using var rig = new Rig();
        Callsign to = FramePortFrames.Call("M0XYZ-1");
        Callsign from = FramePortFrames.Call("G4ABC-1");
        HostTag rr = rig.Send(Ax25Frame.Rr(to, from, 100, isCommand: false, extended: true).ToBytes());

        rig.Report(rr);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: RR control 01C8 (modulo unknown)");
    }

    [Fact]
    public async Task A_call_that_is_refused_leaves_the_width_unknown()
    {
        await using var rig = new Rig();
        rig.Link(extended: true);
        rig.Send(FramePortFrames.Dm("M0XYZ-1", "G4ABC-1"));
        HostTag tag = rig.Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", 3, 0));

        rig.Report(tag);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: I control 06F0 (modulo unknown)");
    }

    [Fact]
    public async Task The_width_is_learned_from_an_answer_heard_as_well_as_one_sent()
    {
        await using var rig = new Rig();
        rig.Send(Ax25Frame.Sabme(FramePortFrames.Call("M0XYZ-1"), FramePortFrames.Call("G4ABC-1")).ToBytes());
        rig.Modem.RaiseReceived(new ReceivedEvent(
            FramePortFrames.Ua("G4ABC-1", "M0XYZ-1"),
            Far,
            LinkProtocol.Ax25Frame,
            Addressing.ToThisStation,
            LinkAddress.FromAscii("G4ABC-1"),
            -5.0));
        HostTag tag = rig.Send(Ax25Frame.I(FramePortFrames.Call("M0XYZ-1"), FramePortFrames.Call("G4ABC-1"), nr: 1, ns: 99, Array.Empty<byte>(), extended: true).ToBytes());

        rig.Report(tag);

        rig.Lines.Should().Equal("burst to M0XYZ-1 not decoded: I N(S)=99");
    }

    [Fact]
    public async Task A_modem_without_the_capability_is_not_subscribed_to()
    {
        await using var rig = new Rig(ModemCapabilities.AdaptiveModem with { BurstNotDecoded = false });
        HostTag tag = rig.Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", 2, 0));

        rig.Report(tag);

        rig.Modem.BurstNotDecodedSubscriberCount.Should().Be(0);
        rig.Lines.Should().BeEmpty();
        rig.Port.SentKind(tag.Value).Should().BeNull("nothing is remembered for a modem that never reports");
    }

    [Fact]
    public async Task The_subscription_ends_when_the_transport_is_disposed()
    {
        var rig = new Rig();
        rig.Modem.BurstNotDecodedSubscriberCount.Should().Be(1);

        await rig.DisposeAsync();

        rig.Modem.BurstNotDecodedSubscriberCount.Should().Be(0);
    }
}
