using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests;

/// <summary>What the transport shell keeps from 0.57.0 that the transport itself no longer says.</summary>
public class OfdmFmAx25TransportShellTests
{
    [Fact]
    public async Task A_send_with_no_callsign_faults_with_the_OFDM_FM_no_identity_exception_already_on_return()
    {
        var modem = new FakePacketModem { SendAnswer = SendResult.NoIdentity };
        using var port = OfdmFmFramePort.Attach(modem);
        await using var transport = new OfdmFmAx25Transport(port, modem, new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero)));
        string? refused = null;
        transport.Refused += reason => refused = reason;

        Task<TxCompletion> sent = transport.SendAwaitingCompletionAsync(FramePortFrames.Ui("BEACON", "G4ABC-1"));

        sent.IsFaulted.Should().BeTrue("the refusal is on the task when the call returns");
        (await sent.Awaiting(t => t).Should().ThrowExactlyAsync<OfdmFmNoIdentityException>()).WithMessage("no callsign set, not sent");
        refused.Should().Be("no callsign set, not sent");
    }
}
