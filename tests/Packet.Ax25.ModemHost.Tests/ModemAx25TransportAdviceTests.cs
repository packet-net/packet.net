using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>Advice follows what the modem states: link states advise only from an adaptive modem, and a configured answer never is.</summary>
public class ModemAx25TransportAdviceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly LinkAddress Peer = LinkAddress.FromAscii("M0XYZ-1");

    private static LinkStateEvent State(LinkKnowledge knowledge) =>
        new(Peer, true, 2, 2400.0, 2400.0, 150, knowledge, 1.5, false, 100, 0.2, 0.4, Packet.ModemHost.LinkPathState.Up);

    private static async Task<(FakePacketModem Modem, ModemFramePort Port, ModemAx25Transport Transport)> MakeAsync(ModemCapabilities capabilities, params LinkStateEvent[] known)
    {
        await Task.CompletedTask;
        var modem = new FakePacketModem { Capabilities = capabilities, SnapshotResult = known };
        ModemFramePort port = ModemFramePort.Attach(modem);
        return (modem, port, new ModemAx25Transport(port, modem, new FakeTimeProvider(Start)));
    }

    [Fact]
    public async Task A_configured_link_state_gives_no_advice()
    {
        (FakePacketModem modem, ModemFramePort port, ModemAx25Transport transport) = await MakeAsync(ModemCapabilities.AdaptiveModem, State(LinkKnowledge.Configured));
        using (port)
        {
            await using (transport)
            {
                int changes = 0;
                transport.AdviceChanged += _ => changes++;

                transport.AdviceFor("M0XYZ-1").Should().BeNull("a configured answer in the snapshot is not advice");
                modem.RaiseLinkState(State(LinkKnowledge.Configured));

                transport.AdviceFor("M0XYZ-1").Should().BeNull();
                changes.Should().Be(0);

                modem.RaiseLinkState(State(LinkKnowledge.OwnEstimate));
                transport.AdviceFor("M0XYZ-1").Should().NotBeNull("the same peer, once the modem has learned the path, is advised");
                changes.Should().Be(1);
            }
        }
    }

    [Fact]
    public async Task A_modem_that_is_not_adaptive_gives_no_advice_whatever_its_link_state_says()
    {
        (FakePacketModem modem, ModemFramePort port, ModemAx25Transport transport) = await MakeAsync(
            ModemCapabilities.AdaptiveModem with { Adaptive = false }, State(LinkKnowledge.OwnEstimate));
        using (port)
        {
            await using (transport)
            {
                int changes = 0;
                transport.AdviceChanged += _ => changes++;

                modem.RaiseLinkState(State(LinkKnowledge.OwnEstimate));

                transport.AdviceFor("M0XYZ-1").Should().BeNull();
                changes.Should().Be(0);
            }
        }
    }

    [Fact]
    public async Task Advice_is_offered_when_the_modem_brackets_or_states_channel_busy_or_is_adaptive_and_not_otherwise()
    {
        ModemCapabilities none = ModemCapabilities.AdaptiveModem with { Adaptive = false, ReceivingBracket = false, ChannelBusy = false };
        foreach ((ModemCapabilities capabilities, bool expected) in new[]
        {
            (none, false),
            (none with { Adaptive = true }, true),
            (none with { ReceivingBracket = true }, true),
            (none with { ChannelBusy = true }, true),
        })
        {
            (FakePacketModem _, ModemFramePort port, ModemAx25Transport transport) = await MakeAsync(capabilities);
            using (port)
            {
                await using (transport)
                {
                    transport.OffersAdvice.Should().Be(expected);
                }
            }
        }
    }
}
