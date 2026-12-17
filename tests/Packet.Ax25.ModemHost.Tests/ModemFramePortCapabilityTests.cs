using AwesomeAssertions;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>The frame port's urgency and its answer to a frame it cannot read follow what the modem states.</summary>
public class ModemFramePortCapabilityTests
{
    private static async Task<Exception> FaultAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("the task did not fault");
    }

    [Fact]
    public async Task Without_a_first_slot_every_frame_goes_ordinary_in_order()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { ExpeditedFirstSlot = false } };
        using var port = ModemFramePort.Attach(modem);
        LinkAddress first = LinkAddress.FromAscii("M0XYZ-1");
        LinkAddress other = LinkAddress.FromAscii("M0ABC-1");

        Task<TransmittedEvent?> iFrame = port.TransmitReporting(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        Task<TransmittedEvent?> ackSameStation = port.TransmitReporting(FramePortFrames.Rr("M0XYZ-1", "G4ABC-1"));
        Task<TransmittedEvent?> ackOtherStation = port.TransmitReporting(FramePortFrames.Rr("M0ABC-1", "G4ABC-1"));
        Task<TransmittedEvent?> ua = port.TransmitReporting(FramePortFrames.Ua("M0ABC-1", "G4ABC-1"));

        modem.Sends.Select(s => s.Tag.Value).Should().Equal([1L, 2L, 3L, 4L], "in the order the stack sent them");
        modem.Sends.Select(s => s.Priority).Should().OnlyContain(p => p == SendPriority.Ordinary, "nothing jumps the modem's queue");
        port.OrdinaryWaiting.Should().Be(4);

        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(1), first, 1, null, 0, 0, 1, 0, 0));
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(2), first, 1, null, 0, 0, 2, 0, 0));
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(3), other, 1, null, 0, 0, 3, 0, 0));
        modem.RaiseTransmitted(new TransmittedEvent(new HostTag(4), other, 1, null, 0, 0, 4, 0, 0));
        await Task.WhenAll(iFrame, ackSameStation, ackOtherStation, ua);
        port.OrdinaryWaiting.Should().Be(0);
        port.Outstanding.Should().Be(0);
    }

    [Fact]
    public void A_plain_modem_sends_a_frame_it_cannot_read_to_everyone()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { Adaptive = false } };
        using var port = ModemFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        byte[] frame = [1, 2, 3];

        Task<TransmittedEvent?> sent = port.TransmitReporting(frame);

        FakePacketModem.SendCall call = modem.Sends.Should().ContainSingle().Which;
        call.Datagram.Should().Equal(frame);
        call.To.IsEveryone.Should().BeTrue();
        call.From.Should().Be(LinkAddress.FromAscii("G4ABC"));
        call.Protocol.Should().Be((byte)0x00);
        call.Priority.Should().Be(SendPriority.Ordinary);
        sent.IsCompleted.Should().BeFalse("it waits for the modem's report like any frame");
        port.Outstanding.Should().Be(1);
    }

    [Fact]
    public async Task A_plain_modem_with_no_callsign_refuses_a_frame_it_cannot_read_with_the_no_callsign_text()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { Adaptive = false } };
        using var port = ModemFramePort.Attach(modem);

        Exception fault = await FaultAsync(port.TransmitReporting([1, 2, 3]));

        fault.Should().BeOfType<ModemNoIdentityException>();
        fault.Message.Should().Be("no callsign set, not sent");
        modem.Sends.Should().BeEmpty();
        port.Outstanding.Should().Be(0);
    }

    [Fact]
    public async Task An_adaptive_modem_refuses_a_frame_it_cannot_read()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem };
        using var port = ModemFramePort.Attach(modem);
        port.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

        Exception fault = await FaultAsync(port.TransmitReporting([1, 2, 3]));

        fault.Should().BeOfType<InvalidOperationException>();
        fault.Message.Should().Be("frame addresses unreadable, not sent");
        modem.Sends.Should().BeEmpty("nothing reached the modem");
        port.Outstanding.Should().Be(0);
        port.OrdinaryWaiting.Should().Be(0);
    }
}
