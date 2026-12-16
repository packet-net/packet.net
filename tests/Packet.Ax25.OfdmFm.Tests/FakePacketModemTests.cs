using AwesomeAssertions;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests;

public class FakePacketModemTests
{
    private static readonly LinkAddress Destination = LinkAddress.FromAscii("DEST");
    private static readonly LinkAddress Source = LinkAddress.FromAscii("SRC");

    [Fact]
    public void Recorded_Calls_Keep_Their_Order_Arguments_And_Answers()
    {
        var modem = new FakePacketModem
        {
            NowSeconds = 12.5,
            SendAnswer = SendResult.TooLarge,
            IdentityAnswer = IdentityResult.Different,
            CancelAnswer = 2,
        };
        var tag = new HostTag(7);
        var transmitted = new TransmittedEvent(tag, Destination, 3, 2, 2400, 0.5, 10, 0.2, 0.4);

        modem.NowSeconds.Should().Be(12.5);
        modem.SetIdentity("M0LTE-1").Should().Be(IdentityResult.Different);
        modem.Send(new byte[] { 1, 2, 3 }, Destination, Source, 0xF0, tag, reportWanted: true, SendPriority.Expedited)
            .Should().Be(SendResult.TooLarge);
        modem.Cancel(tag).Should().Be(2);
        modem.Cancel(Destination).Should().Be(2);

        modem.Calls.Should().HaveCount(4);

        modem.Calls[0].Should().Be(new FakePacketModem.SetIdentityCall("M0LTE-1", IdentityResult.Different));

        var send = modem.Calls[1].Should().BeOfType<FakePacketModem.SendCall>().Subject;
        send.Datagram.Should().Equal(1, 2, 3);
        send.To.Should().Be(Destination);
        send.From.Should().Be(Source);
        send.Protocol.Should().Be(0xF0);
        send.Tag.Should().Be(tag);
        send.ReportWanted.Should().BeTrue();
        send.Priority.Should().Be(SendPriority.Expedited);
        send.Result.Should().Be(SendResult.TooLarge);

        modem.Calls[2].Should().Be(new FakePacketModem.CancelTagCall(tag, 2));
        modem.Calls[3].Should().Be(new FakePacketModem.CancelAddressCall(Destination, 2));
        modem.Sends.Should().ContainSingle();
        modem.Cancels.Should().HaveCount(2);
        modem.Identities.Should().ContainSingle();
        modem.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public void The_Test_Raises_Every_Event_And_Reads_The_Snapshot()
    {
        var modem = new FakePacketModem();
        var received = new ReceivedEvent(new byte[] { 1, 2 }, Source, 0xF0, Addressing.ToThisStation, Destination, -5.0);
        var receiving = new ReceivingEvent(Source, 12.5);
        var burstFinished = new BurstFinishedEvent(Source, true);
        var transmitted = new TransmittedEvent(new HostTag(1), Destination, 4, 2, 2400, 0.5, 10, 0.2, 0.4);
        var dropped = new DroppedEvent(new HostTag(2), DropReason.Expired);
        var linkState = new LinkStateEvent(
            Destination, true, 2, 2400, 2400, 100, LinkKnowledge.OwnEstimate, 1.5, false, 90, 0.2, 0.4, LinkPathState.Up);
        var channelBusy = new ChannelBusyEvent(true);
        var pathReport = new PathReportEvent(Destination, 1, false);
        var burstNotDecoded = new BurstNotDecodedEvent(Destination, [new HostTag(3)]);
        var congestion = new CongestionEvent(Destination, true);
        var occupancy = new ChannelOccupancyEvent(
            1.5,
            new ChannelOccupancyShare(0.5, 0.1, 0.3, 0.1),
            new ChannelOccupancyShare(0.4, 0.1, 0.2, 0.1));

        ReceivedEvent? seenReceived = null;
        ReceivingEvent? seenReceiving = null;
        BurstFinishedEvent? seenBurstFinished = null;
        TransmittedEvent? seenTransmitted = null;
        DroppedEvent? seenDropped = null;
        LinkStateEvent? seenLinkState = null;
        ChannelBusyEvent? seenChannelBusy = null;
        PathReportEvent? seenPathReport = null;
        BurstNotDecodedEvent? seenBurstNotDecoded = null;
        CongestionEvent? seenCongestion = null;
        ChannelOccupancyEvent? seenOccupancy = null;

        modem.Received += e => seenReceived = e;
        modem.Receiving += e => seenReceiving = e;
        modem.BurstFinished += e => seenBurstFinished = e;
        modem.Transmitted += e => seenTransmitted = e;
        modem.Dropped += e => seenDropped = e;
        modem.LinkState += e => seenLinkState = e;
        modem.ChannelBusy += e => seenChannelBusy = e;
        modem.PathReport += e => seenPathReport = e;
        modem.BurstNotDecoded += e => seenBurstNotDecoded = e;
        modem.Congestion += e => seenCongestion = e;
        modem.ChannelOccupancyReported += e => seenOccupancy = e;

        modem.RaiseReceived(received);
        modem.RaiseReceiving(receiving);
        modem.RaiseBurstFinished(burstFinished);
        modem.RaiseTransmitted(transmitted);
        modem.RaiseDropped(dropped);
        modem.RaiseLinkState(linkState);
        modem.RaiseChannelBusy(channelBusy);
        modem.RaisePathReport(pathReport);
        modem.RaiseBurstNotDecoded(burstNotDecoded);
        modem.RaiseCongestion(congestion);
        modem.RaiseChannelOccupancyReported(occupancy);

        seenReceived.Should().Be(received);
        seenReceiving.Should().Be(receiving);
        seenBurstFinished.Should().Be(burstFinished);
        seenTransmitted.Should().Be(transmitted);
        seenDropped.Should().Be(dropped);
        seenLinkState.Should().Be(linkState);
        seenChannelBusy.Should().Be(channelBusy);
        seenPathReport.Should().Be(pathReport);
        seenBurstNotDecoded.Should().Be(burstNotDecoded);
        seenCongestion.Should().Be(congestion);
        seenOccupancy.Should().Be(occupancy);

        modem.SnapshotResult.Should().BeEmpty();
        modem.SnapshotResult = [linkState];
        modem.Snapshot().Should().Equal(linkState);
    }

    [Fact]
    public void Transmitted_Subscribers_Are_Recorded_And_Run_In_Subscription_Order()
    {
        var modem = new FakePacketModem();
        var ran = new List<string>();
        Action<TransmittedEvent> first = _ => ran.Add("first");
        Action<TransmittedEvent> second = _ => ran.Add("second");
        var transmitted = new TransmittedEvent(new HostTag(1), Destination, 1, null, 0, 0, 1, 0, 0);

        modem.Transmitted += first;
        modem.Transmitted += second;
        modem.TransmittedSubscribers.Should().Equal(first, second);

        modem.RaiseTransmitted(transmitted);
        ran.Should().Equal("first", "second");

        modem.Transmitted -= first;
        modem.TransmittedSubscribers.Should().Equal(second);
    }
}
