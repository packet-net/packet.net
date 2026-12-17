using AwesomeAssertions;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>What the shell adds to the frame port's tests: a drop reason the port does not know, and the no-callsign refusal handed back already faulted.</summary>
public class OfdmFmFramePortShellTests
{
    [Fact]
    public async Task A_drop_reason_the_port_does_not_know_faults_with_the_number()
    {
        var modem = new FakePacketModem();
        using var port = OfdmFmFramePort.Attach(modem);
        Task<TransmittedEvent?> sent = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));

        modem.RaiseDropped(new DroppedEvent(new HostTag(1), (DropReason)99));

        (await sent.Awaiting(t => t).Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("frame dropped (99)");
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }

    [Fact]
    public async Task A_send_with_no_callsign_returns_a_task_that_is_already_faulted()
    {
        var modem = new FakePacketModem { SendAnswer = SendResult.NoIdentity };
        using var port = OfdmFmFramePort.Attach(modem);

        Task<TransmittedEvent?> sent = port.TransmitReporting(FramePortFrames.Ui("BEACON", "G4ABC-1"));

        sent.IsFaulted.Should().BeTrue("the refusal is on the task when the call returns, before anything is awaited");
        (await sent.Awaiting(t => t).Should().ThrowExactlyAsync<OfdmFmNoIdentityException>()).WithMessage("no callsign set, not sent");
    }
}
