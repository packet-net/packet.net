using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.OfdmFm.Tests.Support;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Ax25.ModemHost.Tests;

/// <summary>What the stack is handed follows what the modem offers, and a modem that says it has closed ends the stream.</summary>
public class ModemAx25TransportViewsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

    private static readonly ModemCapabilities Plain = ModemCapabilities.AdaptiveModem with
    {
        Adaptive = false,
        ReceivingBracket = false,
        ChannelBusy = false,
        ExactTransmitted = false,
    };

    private static ModemAx25Transport Make(FakePacketModem modem, FakeTimeProvider? time = null) =>
        new(ModemFramePort.Attach(modem), modem, time ?? new FakeTimeProvider(Start));

    [Fact]
    public async Task A_plain_modem_offers_neither_completion_nor_advice()
    {
        var modem = new FakePacketModem { Capabilities = Plain };
        await using ModemAx25Transport transport = Make(modem);

        IAx25Transport view = transport.ForStack();

        view.Should().NotBeAssignableTo<ITxCompletionTransport>();
        view.Should().NotBeAssignableTo<ILinkAdvisor>();
        transport.OffersCompletion.Should().BeFalse();
        transport.OffersAdvice.Should().BeFalse();
    }

    [Fact]
    public async Task Exact_transmitted_alone_offers_completion_only()
    {
        var modem = new FakePacketModem { Capabilities = Plain with { ExactTransmitted = true } };
        await using ModemAx25Transport transport = Make(modem);

        IAx25Transport view = transport.ForStack();

        view.Should().BeAssignableTo<ITxCompletionTransport>();
        view.Should().NotBeAssignableTo<ILinkAdvisor>();
    }

    [Fact]
    public async Task A_bracketing_modem_without_exact_transmitted_offers_advice_only()
    {
        var modem = new FakePacketModem { Capabilities = Plain with { ReceivingBracket = true } };
        await using ModemAx25Transport transport = Make(modem);

        IAx25Transport view = transport.ForStack();

        view.Should().BeAssignableTo<ILinkAdvisor>();
        view.Should().NotBeAssignableTo<ITxCompletionTransport>();
    }

    [Fact]
    public async Task A_modem_offering_both_gets_the_transport_itself()
    {
        var modem = new FakePacketModem();
        await using ModemAx25Transport transport = Make(modem);

        transport.ForStack().Should().BeSameAs(transport);
        transport.ForStack().Should().BeSameAs(transport.ForStack());
    }

    [Fact]
    public async Task A_view_forwards_to_the_transport()
    {
        var modem = new FakePacketModem { Capabilities = Plain with { ReceivingBracket = true } };
        await using ModemAx25Transport transport = Make(modem);
        var view = (ILinkAdvisor)transport.ForStack();
        int changes = 0;
        view.BusyChanged += () => changes++;

        modem.RaiseReceiving(new ReceivingEvent(LinkAddress.FromAscii("G4ABC-1"), 100.0));

        view.Busy.Should().BeTrue();
        changes.Should().Be(1);
    }

    /// <summary>A real listener over each view: with completion offered, its first frame holds T1 until the modem reports it transmitted; without, T1 runs from the write and the frame is sent again.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task A_real_listener_handed_the_view_behaves_as_the_view_offers(bool exactTransmitted, int expectedSends)
    {
        var time = new FakeTimeProvider(Start);
        var modem = new FakePacketModem { Capabilities = Plain with { ExactTransmitted = exactTransmitted } };
        await using ModemAx25Transport transport = Make(modem, time);
        await using var listener = new Ax25Listener(
            transport.ForStack(),
            new Ax25ListenerOptions { MyCall = Packet.Core.Callsign.Parse("G4ABC-1"), RestartT1OnTxComplete = true },
            time);
        await listener.StartAsync();

        Task<Ax25Session> connecting = listener.ConnectAsync(Packet.Core.Callsign.Parse("M0XYZ-1"));
        modem.Sends.Should().HaveCount(1, "the connect request went out inside the call");

        time.Advance(TimeSpan.FromMinutes(1));

        modem.Sends.Count.Should().Be(expectedSends);
        GC.KeepAlive(connecting);
    }

    private sealed class LifetimeModem(FakePacketModem inner) : IPacketModem, IModemLifetime
    {
        private Action? closed;

        public bool IsClosed { get; set; }

        /// <summary>Raise <see cref="Closed"/> as soon as a handler subscribes, while <see cref="IsClosed"/> still reads false: a close that lands between the subscription and the read.</summary>
        public bool CloseOnSubscribe { get; set; }

        /// <summary>Close inside <see cref="Send"/>, after the datagram is accepted: a close racing the send that registers it.</summary>
        public bool CloseDuringSend { get; set; }

        public event Action? Closed
        {
            add
            {
                closed += value;
                if (CloseOnSubscribe)
                {
                    value?.Invoke();
                }
            }

            remove => closed -= value;
        }

        public void Close()
        {
            IsClosed = true;
            closed?.Invoke();
        }

        public ModemCapabilities Capabilities => inner.Capabilities;

        public double NowSeconds => inner.NowSeconds;

        public event Action<ReceivedEvent>? Received { add => inner.Received += value; remove => inner.Received -= value; }

        public event Action<ReceivingEvent>? Receiving { add => inner.Receiving += value; remove => inner.Receiving -= value; }

        public event Action<BurstFinishedEvent>? BurstFinished { add => inner.BurstFinished += value; remove => inner.BurstFinished -= value; }

        public event Action<TransmittedEvent>? Transmitted { add => inner.Transmitted += value; remove => inner.Transmitted -= value; }

        public event Action<DroppedEvent>? Dropped { add => inner.Dropped += value; remove => inner.Dropped -= value; }

        public event Action<LinkStateEvent>? LinkState { add => inner.LinkState += value; remove => inner.LinkState -= value; }

        public event Action<ChannelBusyEvent>? ChannelBusy { add => inner.ChannelBusy += value; remove => inner.ChannelBusy -= value; }

        public event Action<PathReportEvent>? PathReport { add => inner.PathReport += value; remove => inner.PathReport -= value; }

        public event Action<BurstNotDecodedEvent>? BurstNotDecoded { add => inner.BurstNotDecoded += value; remove => inner.BurstNotDecoded -= value; }

        public event Action<CongestionEvent>? Congestion { add => inner.Congestion += value; remove => inner.Congestion -= value; }

        public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported { add => inner.ChannelOccupancyReported += value; remove => inner.ChannelOccupancyReported -= value; }

        public IdentityResult SetIdentity(string callsign) => inner.SetIdentity(callsign);

        public SendResult Send(ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, byte protocol, HostTag tag, bool reportWanted = false, SendPriority priority = SendPriority.Ordinary)
        {
            SendResult result = inner.Send(datagram, to, from, protocol, tag, reportWanted, priority);
            if (CloseDuringSend)
            {
                Close();
            }

            return result;
        }

        public int Cancel(HostTag tag) => inner.Cancel(tag);

        public int Cancel(LinkAddress address) => inner.Cancel(address);

        public IReadOnlyList<LinkStateEvent> Snapshot() => inner.Snapshot();
    }

    private static async Task AtRestAsync(ModemAx25Transport transport)
    {
        while (!transport.AtRest)
        {
            Task changed = transport.Changed();
            if (transport.AtRest)
            {
                return;
            }

            await changed.WaitAsync(Backstop);
        }
    }

    [Fact]
    public async Task A_closed_modem_ends_the_receive_stream_and_refuses_sends()
    {
        var fake = new FakePacketModem();
        var modem = new LifetimeModem(fake);
        await using var transport = new ModemAx25Transport(ModemFramePort.Attach(modem), modem, new FakeTimeProvider(Start));
        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();
        ValueTask<bool> pending = frames.MoveNextAsync();
        await AtRestAsync(transport);
        transport.IsClosed.Should().BeFalse();

        modem.Close();

        (await pending.AsTask().WaitAsync(Backstop)).Should().BeFalse("the stream ends when the modem has closed");
        transport.IsClosed.Should().BeTrue();
        Exception plain = (await transport.Awaiting(t => t.SendAsync(new byte[] { 1 })).Should().ThrowAsync<InvalidOperationException>()).Which;
        plain.Message.Should().Be("modem closed");
        Exception awaiting = (await transport.Awaiting(t => t.SendAwaitingCompletionAsync(new byte[] { 1 })).Should().ThrowAsync<InvalidOperationException>()).Which;
        awaiting.Message.Should().Be("modem closed");
        fake.Sends.Should().BeEmpty("nothing reached the modem after it closed");
    }

    [Fact]
    public async Task Frames_already_handed_up_come_out_before_the_stream_ends()
    {
        var fake = new FakePacketModem();
        var modem = new LifetimeModem(fake);
        await using var transport = new ModemAx25Transport(ModemFramePort.Attach(modem), modem, new FakeTimeProvider(Start));
        byte[] frame = FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0);
        fake.RaiseReceived(new ReceivedEvent(
            frame, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.Ax25Frame, Addressing.ToThisStation, LinkAddress.FromAscii("M0XYZ-1"), -5.0));

        modem.Close();

        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();
        (await frames.MoveNextAsync().AsTask().WaitAsync(Backstop)).Should().BeTrue("the frame the modem handed up before it closed is still the stack's");
        frames.Current.Ax25.ToArray().Should().Equal(frame);
        (await frames.MoveNextAsync().AsTask().WaitAsync(Backstop)).Should().BeFalse("then the stream ends");
    }

    [Fact]
    public async Task A_close_that_lands_after_the_subscription_is_not_lost()
    {
        var modem = new LifetimeModem(new FakePacketModem()) { CloseOnSubscribe = true };

        await using var transport = new ModemAx25Transport(ModemFramePort.Attach(modem), modem, new FakeTimeProvider(Start));

        transport.IsClosed.Should().BeTrue("the constructor does not overwrite a close it was told of");
    }

    [Fact]
    public async Task A_send_racing_the_close_ends_instead_of_waiting_for_a_report_that_never_comes()
    {
        var fake = new FakePacketModem();
        var modem = new LifetimeModem(fake) { CloseDuringSend = true };
        await using var transport = new ModemAx25Transport(ModemFramePort.Attach(modem), modem, new FakeTimeProvider(Start));

        Task<TxCompletion> sent = transport.SendAwaitingCompletionAsync(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));

        Exception fault = (await sent.Awaiting(t => t.WaitAsync(Backstop)).Should().ThrowAsync<InvalidOperationException>()).Which;
        fault.Message.Should().Be("modem closed");
        fake.Sends.Should().HaveCount(1, "the datagram was accepted before the close");
        transport.Describe().Should().Contain("outstanding=0");
    }

    [Fact]
    public async Task A_send_waiting_when_the_modem_closes_ends()
    {
        var fake = new FakePacketModem();
        var modem = new LifetimeModem(fake);
        await using var transport = new ModemAx25Transport(ModemFramePort.Attach(modem), modem, new FakeTimeProvider(Start));
        Task<TxCompletion> sent = transport.SendAwaitingCompletionAsync(FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0));
        sent.IsCompleted.Should().BeFalse();

        modem.Close();

        Exception fault = (await sent.Awaiting(t => t.WaitAsync(Backstop)).Should().ThrowAsync<InvalidOperationException>()).Which;
        fault.Message.Should().Be("modem closed");
    }

    [Fact]
    public async Task A_modem_that_cannot_say_it_has_closed_is_never_closed()
    {
        var modem = new FakePacketModem();
        await using ModemAx25Transport transport = Make(modem);

        transport.IsClosed.Should().BeFalse();
        await transport.SendAsync(FramePortFrames.Ui("BEACON", "G4ABC-1"));
        modem.Sends.Should().HaveCount(1);
    }

    [Fact]
    public async Task One_frame_sent_reaches_the_modem_inside_the_send_call()
    {
        var modem = new FakePacketModem();
        await using ModemAx25Transport transport = Make(modem);
        byte[] frame = FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0);

        Task sent = transport.SendAsync(frame);

        sent.IsCompleted.Should().BeTrue();
        modem.Sends.Should().ContainSingle().Which.Datagram.Should().Equal(frame, "nothing waits for a second frame or a timer");
    }

    [Fact]
    public async Task One_received_frame_is_yielded_with_nothing_else_arriving()
    {
        var modem = new FakePacketModem();
        await using ModemAx25Transport transport = Make(modem);
        using var stop = new CancellationTokenSource();
        await using IAsyncEnumerator<Ax25InboundFrame> frames = transport.ReceiveAsync(stop.Token).GetAsyncEnumerator();
        ValueTask<bool> pending = frames.MoveNextAsync();
        await AtRestAsync(transport);
        byte[] frame = FramePortFrames.I("M0XYZ-1", "G4ABC-1", ns: 0, nr: 0);

        modem.RaiseReceived(new ReceivedEvent(
            frame, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.Ax25Frame, Addressing.ToThisStation, LinkAddress.FromAscii("M0XYZ-1"), -5.0));

        // The backstop only ends a hang under a mutation; a healthy run completes on the frame itself.
        (await pending.AsTask().WaitAsync(Backstop)).Should().BeTrue();
        frames.Current.Ax25.ToArray().Should().Equal(frame);
        stop.Cancel();
    }
}
