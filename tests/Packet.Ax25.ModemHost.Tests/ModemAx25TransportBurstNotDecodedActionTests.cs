using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>
/// Slice 22b of epic #1052: what the transport passes to the stack (<see cref="ILinkAdvisor.BurstNotDecoded"/>) and what it says it did (<see cref="ModemAx25Transport.BurstNotDecodedActed"/>). It passes a report
/// on only when the modem states the capability, the tags are its own, the burst carried I frames of a link whose width it knows, and it is neither a repeat nor older than one already acted on. The stack's
/// own judging is in the listener's tests. Nothing waits on real time: the stack's pump is a task that parks on the transport's own signal.
/// </summary>
public class ModemAx25TransportBurstNotDecodedActionTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private static readonly LinkAddress Far = LinkAddress.FromAscii("M0XYZ-1");

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _pump;

        public Rig(ModemCapabilities? capabilities = null, bool act = true, bool listen = true)
        {
            Modem = new FakePacketModem();
            if (capabilities is { } stated)
            {
                Modem.Capabilities = stated;
            }

            Port = ModemFramePort.Attach(Modem);
            Transport = new ModemAx25Transport(Port, Modem, new FakeTimeProvider(Start));
            if (listen)
            {
                Transport.BurstNotDecoded += notice =>
            {
                lock (Passed)
                {
                    Passed.Add($"{notice.Local}>{notice.Remote} N(S)={string.Join(",", notice.SendNumbers)}{(notice.Extended ? " ext" : string.Empty)}");
                }

                if (act)
                {
                    notice.Acted = true;
                    notice.Outcome = "T1 expired early";
                }
                };
            }

            Transport.BurstNotDecodedActed += line =>
            {
                lock (Said)
                {
                    Said.Add(line);
                }
            };
            _pump = Task.Run(async () =>
            {
                try
                {
                    await foreach (Ax25InboundFrame frame in Transport.ReceiveAsync(_stop.Token))
                    {
                        lock (Passed)
                        {
                            Passed.Add("frame");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        public FakePacketModem Modem { get; }

        public ModemFramePort Port { get; }

        public ModemAx25Transport Transport { get; }

        public List<string> Passed { get; } = [];

        public List<string> Said { get; } = [];

        public HostTag Send(byte[] frame)
        {
            _ = Transport.SendAsync(frame);
            return Modem.Sends[^1].Tag;
        }

        public void Link(bool extended = false)
        {
            Send(extended
                ? Ax25Frame.Sabme(FramePortFrames.Call("M0XYZ-1"), FramePortFrames.Call("G4ABC-1")).ToBytes()
                : FramePortFrames.Sabm("M0XYZ-1", "G4ABC-1"));
            Send(FramePortFrames.Ua("M0XYZ-1", "G4ABC-1"));
        }

        public HostTag SendI(int ns) => Send(FramePortFrames.I("M0XYZ-1", "G4ABC-1", (byte)ns, 0));

        public void Report(params HostTag[] tags) => Modem.RaiseBurstNotDecoded(new BurstNotDecodedEvent(Far, tags));

        /// <summary>Waits, on the transport's own signal, until the pump has been through everything handed to it.</summary>
        public async Task SettleAsync()
        {
            while (true)
            {
                Task changed = Transport.Changed();
                if (Transport.AtRest)
                {
                    return;
                }

                await changed.WaitAsync(Guard);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _pump.WaitAsync(Guard);
            await Transport.DisposeAsync();
            Port.Dispose();
        }
    }

    [Fact]
    public async Task I_frames_in_the_burst_go_to_the_stack_with_their_send_numbers_and_the_link()
    {
        await using var rig = new Rig();
        rig.Link();
        HostTag one = rig.SendI(3);
        HostTag two = rig.SendI(4);

        rig.Report(one, two);
        await rig.SettleAsync();

        rig.Passed.Should().Equal("G4ABC-1>M0XYZ-1 N(S)=3,4");
        rig.Said.Should().Equal("burst to M0XYZ-1 not decoded: T1 expired early");
    }

    [Fact]
    public async Task On_a_modulo_128_link_the_stack_is_told_so()
    {
        await using var rig = new Rig();
        rig.Link(extended: true);
        HostTag tag = rig.Send(Ax25Frame.I(FramePortFrames.Call("M0XYZ-1"), FramePortFrames.Call("G4ABC-1"), nr: 1, ns: 100, Array.Empty<byte>(), extended: true).ToBytes());

        rig.Report(tag);
        await rig.SettleAsync();

        rig.Passed.Should().Equal("G4ABC-1>M0XYZ-1 N(S)=100 ext");
    }

    [Fact]
    public async Task Unknown_tags_are_logged_and_nothing_goes_to_the_stack()
    {
        await using var rig = new Rig();
        rig.Link();
        rig.SendI(3);

        rig.Report(new HostTag(9_999));
        await rig.SettleAsync();

        rig.Passed.Should().BeEmpty();
        rig.Said.Should().Equal("burst to M0XYZ-1 not decoded: log only: unknown tags");
    }

    [Fact]
    public async Task A_report_with_no_tags_is_logged_only()
    {
        await using var rig = new Rig();

        rig.Report();
        await rig.SettleAsync();

        rig.Passed.Should().BeEmpty();
        rig.Said.Should().Equal("burst to M0XYZ-1 not decoded: log only: no tags");
    }

    [Fact]
    public async Task A_duplicate_report_goes_to_the_stack_once()
    {
        await using var rig = new Rig();
        rig.Link();
        HostTag tag = rig.SendI(2);

        rig.Report(tag);
        rig.Report(tag);
        await rig.SettleAsync();

        rig.Passed.Should().Equal("G4ABC-1>M0XYZ-1 N(S)=2");
        rig.Said.Should().Equal(
            "burst to M0XYZ-1 not decoded: log only: repeat report",
            "burst to M0XYZ-1 not decoded: T1 expired early");
    }

    [Fact]
    public async Task A_report_for_a_burst_sent_before_one_already_acted_on_is_logged_only()
    {
        await using var rig = new Rig();
        rig.Link();
        HostTag early = rig.SendI(3);
        HostTag later = rig.SendI(4);
        rig.Report(later);
        await rig.SettleAsync();

        rig.Report(early);
        await rig.SettleAsync();

        rig.Passed.Should().Equal("G4ABC-1>M0XYZ-1 N(S)=4");
        rig.Said.Should().Equal(
            "burst to M0XYZ-1 not decoded: T1 expired early",
            "burst to M0XYZ-1 not decoded: log only: report older than one already acted on");
    }

    [Fact]
    public async Task A_burst_sent_after_the_one_acted_on_is_passed_on_again()
    {
        await using var rig = new Rig();
        rig.Link();
        HostTag first = rig.SendI(3);
        rig.Report(first);
        await rig.SettleAsync();
        rig.Modem.RaiseTransmitted(new TransmittedEvent(first, Far, 1, null, 0, 1.0, 1.0, 0, 0));
        await rig.SettleAsync();
        HostTag resend = rig.SendI(3);

        rig.Report(resend);
        await rig.SettleAsync();

        rig.Passed.Should().Equal("G4ABC-1>M0XYZ-1 N(S)=3", "G4ABC-1>M0XYZ-1 N(S)=3");
    }

    [Fact]
    public async Task A_report_the_stack_did_not_act_on_does_not_make_an_older_one_late()
    {
        await using var rig = new Rig(act: false);
        rig.Link();
        HostTag early = rig.SendI(3);
        HostTag later = rig.SendI(4);
        rig.Report(later);
        await rig.SettleAsync();

        rig.Report(early);
        await rig.SettleAsync();

        rig.Passed.Should().Equal("G4ABC-1>M0XYZ-1 N(S)=4", "G4ABC-1>M0XYZ-1 N(S)=3");
        rig.Said.Should().Equal(
            "burst to M0XYZ-1 not decoded: log only: nothing on the stack acts on it",
            "burst to M0XYZ-1 not decoded: log only: nothing on the stack acts on it");
    }

    [Fact]
    public async Task A_burst_of_only_an_RR_is_logged_only()
    {
        await using var rig = new Rig();
        rig.Link();
        HostTag rr = rig.Send(FramePortFrames.Rr("M0XYZ-1", "G4ABC-1"));

        rig.Report(rr);
        await rig.SettleAsync();

        rig.Passed.Should().BeEmpty();
        rig.Said.Should().Equal("burst to M0XYZ-1 not decoded: log only: no I frame in the burst");
    }

    [Fact]
    public async Task An_I_frame_on_a_link_of_unknown_width_is_logged_only()
    {
        await using var rig = new Rig();
        HostTag tag = rig.SendI(3);

        rig.Report(tag);
        await rig.SettleAsync();

        rig.Passed.Should().BeEmpty();
        rig.Said.Should().Equal("burst to M0XYZ-1 not decoded: log only: link width not known");
    }

    [Fact]
    public async Task The_stack_is_given_the_report_after_the_frames_already_handed_up()
    {
        await using var rig = new Rig();
        rig.Link();
        HostTag tag = rig.SendI(3);
        rig.Modem.RaiseReceived(new ReceivedEvent(FramePortFrames.Rr("G4ABC-1", "M0XYZ-1"), Far, LinkProtocol.Ax25Frame, Addressing.ToThisStation, LinkAddress.FromAscii("G4ABC-1"), -5.0));

        rig.Report(tag);
        await rig.SettleAsync();

        rig.Passed.Should().Equal("frame", "G4ABC-1>M0XYZ-1 N(S)=3");
    }

    [Fact]
    public async Task A_modem_without_the_capability_passes_nothing_on()
    {
        await using var rig = new Rig(ModemCapabilities.AdaptiveModem with { BurstNotDecoded = false });
        HostTag tag = rig.SendI(3);

        rig.Report(tag);
        await rig.SettleAsync();

        rig.Passed.Should().BeEmpty();
        rig.Said.Should().BeEmpty();
    }

    [Fact]
    public async Task With_nothing_on_the_stack_listening_the_line_says_so()
    {
        await using var rig = new Rig(listen: false);
        rig.Link();
        HostTag tag = rig.SendI(3);

        rig.Report(tag);
        await rig.SettleAsync();

        rig.Said.Should().Equal("burst to M0XYZ-1 not decoded: log only: nothing on the stack acts on it");
    }

    [Fact]
    public async Task The_advice_view_forwards_the_report()
    {
        await using var rig = new Rig();
        rig.Link();
        var heard = new List<LinkBurstNotDecoded>();
        ((ILinkAdvisor)rig.Transport.ForStack()).BurstNotDecoded += heard.Add;

        rig.Report(rig.SendI(3));
        await rig.SettleAsync();

        heard.Should().ContainSingle().Which.SendNumbers.Should().Equal(3);
    }
}
