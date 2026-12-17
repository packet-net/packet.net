using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>The transport follows the modem's own statement of what it raises: no subscription to an event the modem says it never raises.</summary>
public class ModemAx25TransportCapabilityTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly LinkAddress Caller = LinkAddress.FromAscii("G4ABC-1");

    private static async Task AtRestAsync(ModemAx25Transport transport)
    {
        while (!transport.AtRest)
        {
            Task changed = transport.Changed();
            if (transport.AtRest)
            {
                return;
            }

            await changed.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task A_modem_without_brackets_is_never_busy_and_raises_no_burst_finished()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { ReceivingBracket = false } };
        using var port = ModemFramePort.Attach(modem);
        await using var transport = new ModemAx25Transport(port, modem, new FakeTimeProvider(Start));
        int busyChanges = 0;
        int finished = 0;
        transport.BusyChanged += () => busyChanges++;
        transport.BurstFinished += _ => finished++;

        modem.RaiseReceiving(new ReceivingEvent(Caller, 100.0));
        modem.RaiseBurstFinished(new BurstFinishedEvent(Caller, true));

        // BurstFinished is raised only from inside the receive loop: run it until the stack has nothing in hand, then look.
        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();
        ValueTask<bool> pending = frames.MoveNextAsync();
        await AtRestAsync(transport);
        stop.Cancel();
        (await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse();

        modem.ReceivingSubscriberCount.Should().Be(0, "the modem says it brackets no burst");
        modem.BurstFinishedSubscriberCount.Should().Be(0);
        transport.Busy.Should().BeFalse();
        busyChanges.Should().Be(0);
        finished.Should().Be(0);
        modem.ChannelBusySubscriberCount.Should().Be(1, "the other capability is still on");
    }

    [Fact]
    public async Task A_modem_without_channel_busy_does_not_hold_the_stack()
    {
        var modem = new FakePacketModem { Capabilities = ModemCapabilities.AdaptiveModem with { ChannelBusy = false } };
        using var port = ModemFramePort.Attach(modem);
        await using var transport = new ModemAx25Transport(port, modem, new FakeTimeProvider(Start));
        int busyChanges = 0;
        transport.BusyChanged += () => busyChanges++;

        modem.RaiseChannelBusy(new ChannelBusyEvent(true));

        modem.ChannelBusySubscriberCount.Should().Be(0, "the modem says it never raises a channel busy");
        transport.Busy.Should().BeFalse();
        busyChanges.Should().Be(0);
        modem.ReceivingSubscriberCount.Should().Be(1, "the other capability is still on");
        modem.BurstFinishedSubscriberCount.Should().Be(1);
    }

    [Fact]
    public async Task A_modem_that_states_both_is_followed_for_both()
    {
        var modem = new FakePacketModem();
        using var port = ModemFramePort.Attach(modem);
        await using var transport = new ModemAx25Transport(port, modem, new FakeTimeProvider(Start));

        modem.RaiseChannelBusy(new ChannelBusyEvent(true));

        transport.Busy.Should().BeTrue();
        modem.ReceivingSubscriberCount.Should().Be(1);
        modem.BurstFinishedSubscriberCount.Should().Be(1);
        modem.ChannelBusySubscriberCount.Should().Be(1);
    }
}
