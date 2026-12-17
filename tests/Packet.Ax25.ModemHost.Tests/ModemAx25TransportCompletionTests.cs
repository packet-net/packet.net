using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>Completion, the one outstanding copy of a frame and the reply wait follow what the modem states.</summary>
public class ModemAx25TransportCompletionTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private static readonly LinkAddress Peer = LinkAddress.FromAscii("M0XYZ-1");

    private static byte[] Frame(int ns) => FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: (byte)ns, nr: 0);

    private static TransmittedEvent Report(long tag) => new(new HostTag(tag), Peer, 1, null, 0, 0, tag, 0.2, 0.4);

    [Fact]
    public async Task Exact_transmitted_alone_offers_completion_and_a_modem_without_it_does_not()
    {
        var exact = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem };
        var plain = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { ExactTransmitted = false } };
        using var exactPort = ModemFramePort.Attach(exact);
        using var plainPort = ModemFramePort.Attach(plain);
        await using var exactTransport = new ModemAx25Transport(exactPort, exact, new FakeTimeProvider(Start));
        await using var plainTransport = new ModemAx25Transport(plainPort, plain, new FakeTimeProvider(Start));

        exactTransport.OffersCompletion.Should().BeTrue();
        plainTransport.OffersCompletion.Should().BeFalse();
    }

    [Fact]
    public async Task Without_exact_transmitted_a_repeated_frame_is_sent_again()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { ExactTransmitted = false } };
        using var port = ModemFramePort.Attach(modem);
        await using var transport = new ModemAx25Transport(port, modem, new FakeTimeProvider(Start));
        byte[] frame = Frame(0);

        Task<TxCompletion> first = transport.SendAwaitingCompletionAsync(frame);
        Task<TxCompletion> repeat = transport.SendAwaitingCompletionAsync(frame);

        modem.Sends.Should().HaveCount(2, "each send is its own datagram");
        modem.Sends.Select(s => s.Tag.Value).Should().Equal([1L, 2L]);
        modem.Sends[1].Datagram.Should().Equal(frame);
        transport.Describe().Should().Contain("outstanding=2");

        modem.RaiseTransmitted(Report(2));
        modem.RaiseTransmitted(Report(1));

        await first.WaitAsync(Guard);
        await repeat.WaitAsync(Guard);
        transport.Describe().Should().Contain("outstanding=0");
        transport.Idle.Should().BeFalse("the stack has not started its pump");
    }

    [Fact]
    public async Task Without_reply_wait_a_completion_carries_no_reply_wait()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { ReplyWait = false } };
        using var port = ModemFramePort.Attach(modem);
        await using var transport = new ModemAx25Transport(port, modem, new FakeTimeProvider(Start));

        Task<TxCompletion> sent = transport.SendAwaitingCompletionAsync(Frame(0));
        modem.RaiseTransmitted(Report(1));

        TxCompletion done = await sent.WaitAsync(Guard);
        done.ReplyWaitUpper.Should().BeNull("the modem does not state a reply wait, so none is passed on (null, not zero)");
    }
}
