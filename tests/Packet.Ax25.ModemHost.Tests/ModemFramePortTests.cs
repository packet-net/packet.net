using AwesomeAssertions;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

public class ModemFramePortTests
{
    private static async Task<Exception> FaultAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("the task did not fault");
    }

    [Fact]
    public async Task A_transmitted_report_completes_the_send_for_its_own_tag()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        byte[] frame = FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 3, nr: 5);

        Task<TransmittedEvent?> sent = port.TransmitReporting(frame);

        modem.Sends.Should().ContainSingle();
        FakePacketModem.SendCall call = modem.Sends[0];
        call.Datagram.Should().Equal(frame);
        call.To.Should().Be(LinkAddress.FromAscii("M0XYZ-1"));
        call.From.Should().Be(LinkAddress.FromAscii("G4ABC-1"));
        call.Protocol.Should().Be((byte)0x00);
        call.Tag.Should().Be(new HostTag(1));
        call.ReportWanted.Should().BeFalse();
        call.Priority.Should().Be(SendPriority.Ordinary);
        call.Result.Should().Be(SendResult.Accepted);
        sent.IsCompleted.Should().BeFalse("the modem has not reported the transmission yet");
        port.Outstanding.Should().Be(1);
        port.OrdinaryWaiting.Should().Be(1);

        var report = new TransmittedEvent(new HostTag(1), LinkAddress.FromAscii("M0XYZ-1"), 4, 2, 2400, 0.5, 10, 0.2, 0.4);
        modem.RaiseTransmitted(report);

        (await sent).Should().Be(report);
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task Each_frame_completes_alone_when_its_own_report_arrives()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

        Task<TransmittedEvent?> first = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        Task<TransmittedEvent?> second = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 1, nr: 0));
        modem.Sends.Select(s => s.Tag.Value).Should().Equal([1L, 2L]);
        port.Outstanding.Should().Be(2);
        port.OrdinaryWaiting.Should().Be(2);

        var secondReport = new TransmittedEvent(new HostTag(2), LinkAddress.FromAscii("M0XYZ-1"), 2, null, 0, 0, 2, 0, 0);
        modem.RaiseTransmitted(secondReport);

        (await second).Should().Be(secondReport);
        first.IsCompleted.Should().BeFalse("only the second frame has been reported");
        port.Outstanding.Should().Be(1);
        port.OrdinaryWaiting.Should().Be(1);

        var firstReport = new TransmittedEvent(new HostTag(1), LinkAddress.FromAscii("M0XYZ-1"), 1, 2, 2400, 0.5, 1, 0.2, 0.4);
        modem.RaiseTransmitted(firstReport);

        (await first).Should().Be(firstReport);
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    public static TheoryData<DropReason, string> Drops => new()
    {
        { DropReason.Cancelled, "frame cancelled before it was sent" },
        { DropReason.Expired, "frame expired in the queue" },
        { DropReason.NoLongerFits, "frame no longer fits one burst at the link's present format" },
        { DropReason.LinkClosed, "frame dropped: modem closed" },
        { (DropReason)99, "frame dropped (99)" },
    };

    [Theory]
    [MemberData(nameof(Drops))]
    public async Task A_dropped_frame_faults_its_send_with_the_reason_text(DropReason reason, string message)
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        Task<TransmittedEvent?> sent = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        modem.Sends.Should().ContainSingle();

        modem.RaiseDropped(new DroppedEvent(new HostTag(1), reason));

        Exception fault = await FaultAsync(sent);
        fault.Should().BeOfType<InvalidOperationException>();
        fault.Message.Should().Be(message);
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task A_frame_that_does_not_read_is_refused_with_todays_text_and_sends_nothing()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);

        Exception nonEmpty = await FaultAsync(port.TransmitReporting([1, 2, 3]));
        nonEmpty.Should().BeOfType<InvalidOperationException>();
        nonEmpty.Message.Should().Be("frame addresses unreadable, not sent");

        Exception empty = await FaultAsync(port.TransmitReporting([]));
        empty.Should().BeOfType<InvalidOperationException>();
        empty.Message.Should().Be("frame addresses unreadable, not sent");

        modem.Sends.Should().BeEmpty("nothing reached the modem");
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);

        _ = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        modem.Sends.Should().ContainSingle().Which.Tag.Value.Should().Be(1L, "an unreadable frame takes no tag");
    }

    [Fact]
    public async Task No_callsign_faults_with_the_no_identity_exception_and_todays_text()
    {
        var modem = new FakePacketModem { SendAnswer = SendResult.NoIdentity };
        using var port = ModemFramePort.Attach(modem);

        Task<TransmittedEvent?> sent = port.TransmitReporting(FramePortFrames.Ui("BEACON", "G4ABC-1"));

        Exception fault = await FaultAsync(sent);
        fault.Should().BeOfType<ModemNoIdentityException>();
        fault.Should().BeAssignableTo<InvalidOperationException>();
        fault.Message.Should().Be("no callsign set, not sent");
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task A_full_queue_refuses_with_todays_text_for_an_address_or_everyone()
    {
        var modem = new FakePacketModem { SendAnswer = SendResult.QueueFull };
        using var port = ModemFramePort.Attach(modem);

        Exception addressed = await FaultAsync(port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0)));
        addressed.Should().BeOfType<InvalidOperationException>();
        addressed.Message.Should().Be("queue to M0XYZ-1 full, not sent");

        Exception everyone = await FaultAsync(port.TransmitReporting(FramePortFrames.Ui("BEACON", "G4ABC-1")));
        everyone.Should().BeOfType<InvalidOperationException>();
        everyone.Message.Should().Be("queue to everyone full, not sent");

        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task A_frame_too_large_refuses_with_the_room_note_from_the_snapshot()
    {
        var destination = LinkAddress.FromAscii("M0XYZ-1");
        var modem = new FakePacketModem
        {
            SendAnswer = SendResult.TooLarge,
            SnapshotResult =
            [
                new LinkStateEvent(
                    destination, true, 2, 2400, 2400, 150, LinkKnowledge.OwnEstimate, 1.5, false, 100, 0.2, 0.4, LinkPathState.Up),
            ],
        };
        using var port = ModemFramePort.Attach(modem);

        Exception fault = await FaultAsync(port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0)));

        fault.Should().BeOfType<InvalidOperationException>();
        fault.Message.Should().Be("frame too large for one burst to M0XYZ-1 now (150 bytes room), not sent");
        modem.SnapshotCalls.Should().Be(1);
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task A_frame_too_large_with_no_known_room_refuses_without_the_room_note()
    {
        var modem = new FakePacketModem { SendAnswer = SendResult.TooLarge };
        using var port = ModemFramePort.Attach(modem);

        Exception fault = await FaultAsync(port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0)));

        fault.Should().BeOfType<InvalidOperationException>();
        fault.Message.Should().Be("frame too large for one burst to M0XYZ-1 now, not sent");
        modem.SnapshotCalls.Should().Be(1);
    }

    [Fact]
    public async Task An_unknown_send_result_refuses_with_todays_text()
    {
        var modem = new FakePacketModem { SendAnswer = (SendResult)99 };
        using var port = ModemFramePort.Attach(modem);

        Exception fault = await FaultAsync(port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0)));

        fault.Should().BeOfType<InvalidOperationException>();
        fault.Message.Should().Be("refused (99), not sent");
    }

    [Fact]
    public async Task A_bad_argument_from_the_modem_faults_the_send_with_the_library_one_line_message_and_keeps_the_inner_exception()
    {
        const string LibraryMessage = "The datagram is empty.";
        var refusal = new ArgumentException(LibraryMessage, "datagram");
        var modem = new FakePacketModem { SendException = refusal };
        using var port = ModemFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

        Task<TransmittedEvent?> sent = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));

        Exception fault = await FaultAsync(sent);
        fault.Should().BeOfType<InvalidOperationException>();
        fault.Message.Should().Be(LibraryMessage);
        fault.InnerException.Should().BeSameAs(refusal);
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);

        modem.SendException = null;
        Task<TransmittedEvent?> next = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 1, nr: 0));
        modem.Sends.Should().ContainSingle().Which.Tag.Value.Should().Be(2L, "the refused frame took its tag and released its place");
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(2), LinkAddress.FromAscii("M0XYZ-1"), 1, null, 0, 0, 1, 0, 0));
        await next;
    }

    [Fact]
    public async Task A_send_the_modem_refuses_releases_its_place_in_the_order()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        var destination = LinkAddress.FromAscii("M0XYZ-1");
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

        Task<TransmittedEvent?> accepted = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        modem.SendAnswer = SendResult.QueueFull;
        Exception fault = await FaultAsync(port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 1, nr: 0)));

        fault.Message.Should().Be("queue to M0XYZ-1 full, not sent");
        port.Outstanding.Should().Be(1, "only the accepted frame is waiting");
        port.OrdinaryWaiting.Should().Be(1, "the refused frame is not still ahead of anything");

        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(1), destination, 1, null, 0, 0, 1, 0, 0));
        await accepted;
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public void A_datagram_of_another_protocol_is_counted_and_not_raised_as_a_frame()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        int counted = 0;
        long? seenAtEvent = null;
        var frames = new List<byte[]>();
        port.NonAx25Counted += () =>
        {
            counted++;
            seenAtEvent = port.NonAx25Datagrams;
        };
        port.FrameReceived += frames.Add;

        modem.RaiseReceived(new ReceivedEvent(
            new byte[30], LinkAddress.FromAscii("G4ABC-1"), 0xF0, Addressing.ToThisStation, LinkAddress.FromAscii("M0XYZ-1"), -5.0));

        port.NonAx25Datagrams.Should().Be(1);
        counted.Should().Be(1);
        seenAtEvent.Should().Be(1L, "NonAx25Counted is raised after the count has moved");
        frames.Should().BeEmpty("a datagram of another protocol is not a frame");
    }

    [Fact]
    public void A_received_AX25_datagram_is_raised_inside_the_handler_with_a_copy_of_its_bytes()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        byte[] datagram = FramePortFrames.Ui("BEACON", "G4ABC-1", 30);
        byte[] expected = (byte[])datagram.Clone();
        byte[]? received = null;
        bool insideHandler = false;
        port.FrameReceived += frame =>
        {
            received = frame;
            insideHandler = true;
        };

        modem.RaiseReceived(new ReceivedEvent(
            datagram, LinkAddress.FromAscii("G4ABC-1"), 0x00, Addressing.ToThisStation, LinkAddress.FromAscii("BEACON"), -5.0));

        insideHandler.Should().BeTrue("the event is raised from the modem's Received handler");
        received.Should().NotBeNull();
        received.Should().NotBeSameAs(datagram);
        received.Should().Equal(expected);
        port.NonAx25Datagrams.Should().Be(0);

        datagram[0] ^= 0xFF;
        received.Should().Equal(expected, "the raised bytes are a copy, not the modem's memory");
    }

    [Fact]
    public async Task Disposing_the_port_faults_what_is_still_waiting_and_stops_listening()
    {
        var modem = new FakePacketModem();
        var port = ModemFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        Task<TransmittedEvent?> first = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        Task<TransmittedEvent?> second = port.TransmitReporting(FramePortFrames.Rr("M0XYZ-1", "G4ABC-1"));
        port.Outstanding.Should().Be(2);
        port.OrdinaryWaiting.Should().Be(2);
        int frames = 0;
        int counted = 0;
        port.FrameReceived += _ => frames++;
        port.NonAx25Counted += () => counted++;

        port.Dispose();

        foreach (Task<TransmittedEvent?> waiting in new[] { first, second })
        {
            Exception fault = await FaultAsync(waiting);
            fault.Should().BeOfType<InvalidOperationException>();
            fault.Message.Should().Be("frame port closed");
        }

        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);

        Exception after = await FaultAsync(port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0)));
        after.Should().BeOfType<InvalidOperationException>();
        after.Message.Should().Be("frame port closed");
        port.Outstanding.Should().Be(0);

        modem.RaiseReceived(new ReceivedEvent(
            new byte[] { 1, 2, 3 }, null, 0x00, Addressing.Unknown, null, null));
        modem.RaiseReceived(new ReceivedEvent(
            new byte[] { 1, 2, 3 }, null, 0xF0, Addressing.Unknown, null, null));
        frames.Should().Be(0, "the disposed port no longer listens to Received");
        counted.Should().Be(0);
        port.NonAx25Datagrams.Should().Be(0);

        port.Dispose();
    }

    [Fact]
    public void SetIdentity_keeps_the_callsign_the_port_last_set_and_passes_the_answer_through()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        port.Callsign.Should().BeNull();

        modem.IdentityAnswer = IdentityResult.Invalid;
        port.SetIdentity("not a callsign").Should().Be(IdentityResult.Invalid);
        port.Callsign.Should().BeNull();

        modem.IdentityAnswer = IdentityResult.Accepted;
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        port.Callsign.Should().Be("G4ABC");

        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        port.Callsign.Should().Be("G4ABC");

        modem.IdentityAnswer = IdentityResult.Different;
        port.SetIdentity("M0XYZ").Should().Be(IdentityResult.Different);
        port.Callsign.Should().Be("G4ABC", "a refused callsign does not replace the one in use");

        modem.Identities.Select(i => i.Callsign).Should().Equal(["not a callsign", "G4ABC", "G4ABC", "M0XYZ"]);
        modem.Identities.Select(i => i.Result).Should().Equal(
            [IdentityResult.Invalid, IdentityResult.Accepted, IdentityResult.Accepted, IdentityResult.Different]);
    }
}
