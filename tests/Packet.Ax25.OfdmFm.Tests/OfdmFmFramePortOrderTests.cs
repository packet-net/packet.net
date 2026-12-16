using AwesomeAssertions;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>
/// AX.25 needs its frames in order. The modem sends an expedited datagram ahead of ordinary ones, which would put an acknowledgement ahead of an I frame still queued to the same station: the receiver sees
/// its N(R) go backwards and resets the link (found by the AX.25 call over two stations, a banner and a request crossing on the air).
/// </summary>
public class OfdmFmFramePortOrderTests
{
    [Fact]
    public async Task An_acknowledgement_queued_behind_an_I_frame_to_the_same_station_goes_after_it()
    {
        var modem = new FakePacketModem();
        using var port = OfdmFmFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        LinkAddress destination = LinkAddress.FromAscii("M0XYZ-1");

        Task<TransmittedEvent?> iFrame = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        Task<TransmittedEvent?> ack = port.TransmitReporting(FramePortFrames.Rr("M0XYZ-1", "G4ABC-1"));

        modem.Sends.Select(s => s.Tag.Value).Should().Equal([1L, 2L], "the I frame, then the acknowledgement that follows it");
        modem.Sends.Select(s => s.Priority).Should().Equal([SendPriority.Ordinary, SendPriority.Ordinary], "nothing goes ahead of the I frame to the same station");
        port.OrdinaryWaiting.Should().Be(2, "the I frame, and the acknowledgement held to its order");

        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(1), destination, 1, null, 0, 0, 1, 0, 0));
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(2), destination, 1, null, 0, 0, 2, 0, 0));
        await Task.WhenAll(iFrame, ack);
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task An_acknowledgement_to_another_station_still_goes_first()
    {
        var modem = new FakePacketModem();
        using var port = OfdmFmFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        LinkAddress firstDestination = LinkAddress.FromAscii("M0XYZ-1");
        LinkAddress otherDestination = LinkAddress.FromAscii("M0ABC-1");

        Task<TransmittedEvent?> iFrame = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        Task<TransmittedEvent?> ack = port.TransmitReporting(FramePortFrames.Rr("M0ABC-1", "G4ABC-1"));

        modem.Sends.Select(s => s.Tag.Value).Should().Equal([1L, 2L]);
        modem.Sends.Select(s => s.Priority).Should().Equal([SendPriority.Ordinary, SendPriority.Expedited], "nothing orders frames to different stations: the acknowledgement keeps its priority");
        port.OrdinaryWaiting.Should().Be(1, "only the I frame is ordinary");

        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(1), firstDestination, 1, null, 0, 0, 1, 0, 0));
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(2), otherDestination, 1, null, 0, 0, 2, 0, 0));
        await Task.WhenAll(iFrame, ack);
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task Once_the_I_frame_has_gone_nothing_is_held_and_an_acknowledgement_keeps_its_priority()
    {
        var modem = new FakePacketModem();
        using var port = OfdmFmFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        LinkAddress destination = LinkAddress.FromAscii("M0XYZ-1");

        Task<TransmittedEvent?> iFrame = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        Task<TransmittedEvent?> ack = port.TransmitReporting(FramePortFrames.Rr("M0XYZ-1", "G4ABC-1"));
        port.OrdinaryWaiting.Should().Be(2, "the I frame, and the acknowledgement held to its order");
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(1), destination, 1, null, 0, 0, 1, 0, 0));
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(2), destination, 1, null, 0, 0, 2, 0, 0));
        await Task.WhenAll(iFrame, ack);

        port.OrdinaryWaiting.Should().Be(0);
        port.Outstanding.Should().Be(0);
        Task<TransmittedEvent?> third = port.TransmitReporting(FramePortFrames.Rr("M0XYZ-1", "G4ABC-1"));
        third.IsCompleted.Should().BeFalse();
        port.OrdinaryWaiting.Should().Be(0, "an acknowledgement with nothing ahead of it is expedited, not counted");
        modem.Sends[2].Priority.Should().Be(SendPriority.Expedited);
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(3), destination, 1, null, 0, 0, 3, 0, 0));
        await third;
        port.Outstanding.Should().Be(0);
    }
}
