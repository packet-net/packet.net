using System.IO.Pipelines;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.ModemHost;

namespace Packet.Kiss.Tests;

/// <summary>Plain-mode KissPacketModem: the plain-modem contract, the configured link state and the bytes a real KISS driver writes.</summary>
public sealed class KissPacketModemTests
{
    private static readonly LinkAddress Alice = LinkAddress.FromAscii("M0LTE-1");
    private static readonly LinkAddress Bob = LinkAddress.FromAscii("G9XYZ");
    private static readonly LinkAddress Carol = LinkAddress.FromAscii("M0ABC");

    // Hang backstop only: a healthy run never waits on it.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

    [Fact]
    public void Capabilities_are_all_false()
    {
        using var rig = new Rig();
        rig.Modem.Capabilities.Should().Be(ModemCapabilities.PlainModem);
    }

    [Fact]
    public void SetIdentity_checks_and_keeps_the_callsign_and_no_identity_refuses_sends_first()
    {
        using var rig = new Rig(new KissPacketModemOptions { DatagramRoom = 4 });
        var modem = rig.Modem;

        modem.SetIdentity("").Should().Be(IdentityResult.Invalid);
        modem.SetIdentity("M0LTE1234567890AB").Should().Be(IdentityResult.Invalid);
        modem.SetIdentity("m0lte-1").Should().Be(IdentityResult.Invalid);

        modem.Send(new byte[5], Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)).Should().Be(SendResult.NoIdentity);

        modem.SetIdentity("M0LTE-1").Should().Be(IdentityResult.Accepted);
        modem.SetIdentity("M0LTE-1").Should().Be(IdentityResult.Accepted);
        modem.SetIdentity("M0LTE-2").Should().Be(IdentityResult.Different);

        modem.Send(new byte[5], Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2)).Should().Be(SendResult.TooLarge);
        rig.Driver.Written.Should().BeEmpty();
        rig.Outcomes.Pending.Should().Be(0);
    }

    [Fact]
    public void Send_refuses_malformed_arguments()
    {
        using var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");
        var modem = rig.Modem;

        ((Action)(() => modem.Send(ReadOnlyMemory<byte>.Empty, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)))).Should().Throw<ArgumentException>();
        ((Action)(() => modem.Send(new byte[65536], Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)))).Should().Throw<ArgumentException>();
        ((Action)(() => modem.Send(new byte[] { 1 }, default, Alice, LinkProtocol.Ax25Frame, new HostTag(1)))).Should().Throw<ArgumentException>();
        ((Action)(() => modem.Send(new byte[] { 1 }, Bob, default, LinkProtocol.Ax25Frame, new HostTag(1)))).Should().Throw<ArgumentException>();
        ((Action)(() => modem.Send(new byte[] { 1 }, Bob, LinkAddress.Everyone, LinkProtocol.Ax25Frame, new HostTag(1)))).Should().Throw<ArgumentException>();
        rig.Driver.Written.Should().BeEmpty();
    }

    [Fact]
    public async Task The_datagram_is_copied_and_written_as_given()
    {
        using var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");
        byte[] datagram = [1, 2, 3];
        rig.Modem.Send(datagram, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2)).Should().Be(SendResult.Accepted);
        datagram[0] = 99;

        (await rig.Outcomes.NextAsync()).Should().Be(new Outcome(new HostTag(2), null));
        rig.Driver.Written.Should().HaveCount(1);
        rig.Driver.Written[0].Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Every_accepted_datagram_ends_in_exactly_one_transmitted_event()
    {
        using var rig = new Rig(new KissPacketModemOptions { DatagramRoom = 4 });
        rig.Modem.SetIdentity("M0LTE-1");
        var sent = new (HostTag Tag, LinkAddress To)[]
        {
            (new HostTag(10), Bob),
            (new HostTag(11), Carol),
            (new HostTag(12), Bob),
            (new HostTag(13), LinkAddress.Everyone),
        };
        foreach ((HostTag tag, LinkAddress to) in sent)
        {
            rig.Modem.Send(new byte[] { 1, 2, 3, 4 }, to, Alice, LinkProtocol.Ax25Frame, tag).Should().Be(SendResult.Accepted);
        }

        rig.Modem.Send(new byte[] { 1, 2, 3, 4, 5 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(14)).Should().Be(SendResult.TooLarge);

        var seen = new List<Outcome>();
        for (int i = 0; i < sent.Length; i++)
        {
            seen.Add(await rig.Outcomes.NextAsync());
        }

        seen.Select(o => o.Tag).Should().Equal(sent.Select(s => s.Tag), "outcomes follow call order");
        seen.Should().OnlyContain(o => o.DropReason == null);
        rig.Transmitted.Select(e => e.Address).Should().Equal(sent.Select(s => s.To));
        rig.Outcomes.Pending.Should().Be(0, "nothing beyond one outcome per accepted datagram");
    }

    [Fact]
    public async Task Transmitted_is_raised_when_the_write_completes_with_configured_details()
    {
        using var rig = new Rig(new KissPacketModemOptions { RateBitsPerSecond = 4800 });
        rig.Modem.SetIdentity("M0LTE-1");
        rig.Driver.HoldWrites = true;
        rig.Time.Advance(TimeSpan.FromSeconds(12.5));

        rig.Modem.Send(new byte[] { 1, 2, 3 }, Bob, Alice, LinkProtocol.Ip, new HostTag(7)).Should().Be(SendResult.Accepted);
        await rig.Driver.WaitForWriteStartedAsync();
        rig.Outcomes.Pending.Should().Be(0, "nothing is transmitted before the write completes");

        rig.Time.Advance(TimeSpan.FromSeconds(0.5));
        rig.Driver.ReleaseNextWrite();
        (await rig.Outcomes.NextAsync()).Tag.Should().Be(new HostTag(7));

        TransmittedEvent e = rig.Transmitted.Single();
        e.Address.Should().Be(Bob);
        e.RateBitsPerSecond.Should().Be(4800);
        e.TimeOutSeconds.Should().Be(13.0);
        e.ReplyWaitTypicalSeconds.Should().Be(0);
        e.ReplyWaitUpperSeconds.Should().Be(0);
    }

    [Fact]
    public async Task Writes_go_out_in_call_order_whatever_the_priority_and_cancel_removes_nothing()
    {
        using var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");
        rig.Driver.HoldWrites = true;

        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 3 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(3), priority: SendPriority.Expedited).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 4 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(4), reportWanted: true).Should().Be(SendResult.Accepted);

        rig.Modem.Cancel(new HostTag(2)).Should().Be(0);
        rig.Modem.Cancel(Bob).Should().Be(0);
        rig.Modem.Snapshot().Should().HaveCount(1);

        for (int i = 0; i < 4; i++)
        {
            await rig.Driver.WaitForWriteStartedAsync();
            rig.Driver.ReleaseNextWrite();
            await rig.Outcomes.NextAsync();
        }

        rig.Driver.Written.Select(w => w[0]).Should().Equal(new byte[] { 1, 2, 3, 4 });
        rig.Transmitted.Select(e => e.Tag).Should().Equal(new HostTag(1), new HostTag(2), new HostTag(3), new HostTag(4));
        rig.Dropped.Should().BeEmpty();
    }

    [Fact]
    public void Received_is_a_whole_frame_with_no_sender_addressee_or_quality()
    {
        using var rig = new Rig();
        var received = new List<(byte[] Bytes, ReceivedEvent Event)>();
        var got = new SemaphoreSlim(0);
        rig.Modem.Received += e =>
        {
            received.Add((e.Datagram.ToArray(), e));
            got.Release();
        };

        rig.Driver.Receive(new byte[] { 0xAA, 0xBB, 0xCC, 0x00 });
        got.Wait(Backstop).Should().BeTrue();

        received.Should().HaveCount(1);
        received[0].Bytes.Should().Equal(0xAA, 0xBB, 0xCC, 0x00);
        ReceivedEvent e = received[0].Event;
        e.From.Should().BeNull();
        e.For.Should().BeNull();
        e.QualityDb.Should().BeNull();
        e.Protocol.Should().Be(LinkProtocol.Ax25Frame);
        e.Protocol.Should().Be(0x00);
        e.Addressing.Should().Be(Addressing.Unknown);
        rig.Silent.Should().BeEmpty();
    }

    [Fact]
    public async Task The_first_send_to_an_address_raises_one_configured_link_state()
    {
        using var rig = new Rig(new KissPacketModemOptions { RateBitsPerSecond = 4800, DatagramRoom = 300 });
        rig.Modem.SetIdentity("M0LTE-1");

        rig.Driver.Receive(new byte[] { 5, 6 });
        rig.LinkStates.Should().BeEmpty();

        rig.Modem.Send(new byte[] { 1, 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1), reportWanted: true).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 3 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2), priority: SendPriority.Expedited).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 4 }, LinkAddress.Everyone, Alice, LinkProtocol.Ax25Frame, new HostTag(3)).Should().Be(SendResult.Accepted);
        rig.Modem.Cancel(new HostTag(1)).Should().Be(0);
        for (int i = 0; i < 3; i++)
        {
            await rig.Outcomes.NextAsync();
        }

        rig.LinkStates.Should().HaveCount(1, "one configured answer for Bob on the first send, none for a second send or for everyone");
        LinkStateEvent link = rig.LinkStates[0];
        link.Address.Should().Be(Bob);
        link.Located.Should().BeTrue();
        link.RateBitsPerSecond.Should().Be(4800);
        link.RecommendedRateBitsPerSecond.Should().BeNull();
        link.DatagramRoom.Should().Be(300);
        link.BurstRoom.Should().Be(300);
        link.Knowledge.Should().Be(LinkKnowledge.Configured);
        link.AgeSeconds.Should().Be(0);
        link.Gone.Should().BeFalse();
        link.PathState.Should().BeNull();
        link.ReplyWaitTypicalSeconds.Should().BeNull();
        link.ReplyWaitUpperSeconds.Should().BeNull();
        rig.Silent.Should().BeEmpty();
    }

    [Fact]
    public async Task Snapshot_gives_the_same_configured_answer_for_every_address_sent_to()
    {
        using var rig = new Rig(new KissPacketModemOptions { RateBitsPerSecond = 9600, DatagramRoom = 300 });
        rig.Modem.SetIdentity("M0LTE-1");
        rig.Modem.Snapshot().Should().BeEmpty();

        rig.Modem.Send(new byte[] { 42 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 42 }, Carol, Alice, LinkProtocol.Ax25Frame, new HostTag(2)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 42 }, LinkAddress.Everyone, Alice, LinkProtocol.Ax25Frame, new HostTag(3)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 42 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(4)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[301], LinkAddress.FromAscii("M0XYZ"), Alice, LinkProtocol.Ax25Frame, new HostTag(5)).Should().Be(SendResult.TooLarge);
        for (int i = 0; i < 4; i++)
        {
            await rig.Outcomes.NextAsync();
        }

        IReadOnlyList<LinkStateEvent> snapshot = rig.Modem.Snapshot();
        snapshot.Select(e => e.Address).Should().Equal(Bob, Carol);
        snapshot.Should().Equal(rig.LinkStates);
        snapshot.Should().OnlyContain(e => e.Knowledge == LinkKnowledge.Configured && e.RecommendedRateBitsPerSecond == null && e.RateBitsPerSecond == 9600);
    }

    [Fact]
    public async Task An_address_and_its_key_only_form_are_one_station_and_events_carry_the_first_address_given()
    {
        using var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");

        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 2 }, LinkAddress.FromKey(Bob.Key), LinkAddress.FromKey(Alice.Key), LinkProtocol.Ax25Frame, new HostTag(2)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 3 }, LinkAddress.FromKey(Carol.Key), Alice, LinkProtocol.Ax25Frame, new HostTag(3)).Should().Be(SendResult.Accepted);
        for (int i = 0; i < 3; i++)
        {
            await rig.Outcomes.NextAsync();
        }

        rig.LinkStates.Select(e => e.Address).Should().Equal(Bob, LinkAddress.FromKey(Carol.Key));
        rig.Transmitted.Select(e => e.Address).Should().Equal(Bob, Bob, LinkAddress.FromKey(Carol.Key));
    }

    [Fact]
    public async Task A_failed_write_ends_that_datagram_in_one_drop_and_the_next_still_goes()
    {
        using var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");
        rig.Driver.FailNextWrite = true;

        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1));
        rig.Modem.Send(new byte[] { 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2));

        (await rig.Outcomes.NextAsync()).Should().Be(new Outcome(new HostTag(1), DropReason.LinkClosed));
        (await rig.Outcomes.NextAsync()).Should().Be(new Outcome(new HostTag(2), null));
    }

    [Fact]
    public async Task Disposing_drops_what_is_waiting_with_link_closed_and_refuses_further_sends()
    {
        var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");
        rig.Driver.HoldWrites = true;
        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1));
        rig.Modem.Send(new byte[] { 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2));
        await rig.Driver.WaitForWriteStartedAsync();

        await rig.Modem.DisposeAsync();

        rig.Dropped.Select(d => (d.Tag, d.Reason)).Should().BeEquivalentTo(new[]
        {
            (new HostTag(1), DropReason.LinkClosed),
            (new HostTag(2), DropReason.LinkClosed),
        });
        rig.Transmitted.Should().BeEmpty();
        ((Action)(() => rig.Modem.Send(new byte[] { 3 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(3)))).Should().Throw<InvalidOperationException>();
        rig.Dispose();
    }

    [Fact]
    public async Task Disposing_when_the_driver_turns_cancellation_into_an_io_error_still_gives_every_datagram_an_outcome()
    {
        var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");
        rig.Driver.HoldWrites = true;
        rig.Driver.CancelAsIoError = true;
        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1));
        rig.Modem.Send(new byte[] { 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2));
        await rig.Driver.WaitForWriteStartedAsync();

        await rig.Modem.DisposeAsync();

        rig.Dropped.Select(d => (d.Tag, d.Reason)).Should().BeEquivalentTo(new[]
        {
            (new HostTag(1), DropReason.LinkClosed),
            (new HostTag(2), DropReason.LinkClosed),
        });
        rig.Transmitted.Should().BeEmpty();
        rig.Dispose();
    }

    [Fact]
    public async Task The_configured_link_state_comes_before_the_first_transmitted_for_its_address()
    {
        using var rig = new Rig();
        rig.Modem.SetIdentity("M0LTE-1");
        var sequence = new List<string>();
        rig.Driver.Log = s => { lock (sequence) { sequence.Add(s); } };
        rig.Modem.LinkState += e => { lock (sequence) { sequence.Add($"LinkState:{e.Address}"); } };
        rig.Modem.Transmitted += e => { lock (sequence) { sequence.Add($"Transmitted:{e.Tag.Value}"); } };
        rig.Driver.HoldWrites = true;

        rig.Modem.Send(new byte[] { 1 }, Carol, Alice, LinkProtocol.Ax25Frame, new HostTag(1));
        await rig.Driver.WaitForWriteStartedAsync();
        rig.Modem.Send(new byte[] { 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2));
        rig.Driver.ReleaseNextWrite();
        await rig.Outcomes.NextAsync();
        await rig.Driver.WaitForWriteStartedAsync();
        rig.Driver.ReleaseNextWrite();
        await rig.Outcomes.NextAsync();

        lock (sequence)
        {
            sequence.Should().Equal($"LinkState:{Carol}", "Write:1", "Transmitted:1", $"LinkState:{Bob}", "Write:2", "Transmitted:2");
        }
    }

    [Fact]
    public async Task Nothing_is_received_after_the_drops_when_the_modem_is_disposed()
    {
        var rig = new Rig();
        rig.Driver.ReceiveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Modem.SetIdentity("M0LTE-1");
        var sequence = new List<string>();
        rig.Modem.Received += _ => { lock (sequence) { sequence.Add("Received"); } };
        rig.Modem.Dropped += e =>
        {
            lock (sequence)
            {
                sequence.Add($"Dropped:{e.Tag.Value}");
            }

            // The driver is slow to notice it is being torn down: only now does it yield a frame.
            rig.Driver.ReceiveGate!.TrySetResult();
        };
        rig.Driver.HoldWrites = true;
        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1));
        await rig.Driver.WaitForWriteStartedAsync();

        await rig.Modem.DisposeAsync();

        lock (sequence)
        {
            sequence.Should().Equal("Dropped:1");
        }

        rig.Dispose();
    }

    [Fact]
    public void Options_are_checked()
    {
        var driver = new FakeDriver();
        ((Action)(() => new KissPacketModem(driver, new KissPacketModemOptions { AckMode = true }, TimeProvider.System))).Should().Throw<NotSupportedException>();
        ((Action)(() => new KissPacketModem(driver, new KissPacketModemOptions { RateBitsPerSecond = 0 }, TimeProvider.System))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => new KissPacketModem(driver, new KissPacketModemOptions { DatagramRoom = 0 }, TimeProvider.System))).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Bytes_written_through_a_real_kiss_tcp_client_are_plain_kiss_data_frames()
    {
        var clientToPeer = new Pipe();
        var peerToClient = new Pipe();
        var clientStream = new DuplexStream(peerToClient.Reader.AsStream(), clientToPeer.Writer.AsStream());
        var peer = clientToPeer.Reader.AsStream();
        using var client = new KissTcpClient(clientStream);
        await using var modem = new KissPacketModem(client, new KissPacketModemOptions(), new FakeTimeProvider());
        var outcomes = new OutcomeLog(modem);
        modem.SetIdentity("M0LTE-1");

        byte[] withEscapes = [0x01, 0xC0, 0x02, 0xDB, 0x03];
        byte[] plain = [0x10, 0x20, 0x30];
        modem.Send(withEscapes, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)).Should().Be(SendResult.Accepted);
        modem.Send(plain, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2), priority: SendPriority.Expedited).Should().Be(SendResult.Accepted);
        await outcomes.NextAsync();
        await outcomes.NextAsync();

        var decoder = new KissDecoder();
        var frames = new List<KissFrame>();
        var buf = new byte[256];
        using var cts = new CancellationTokenSource(Backstop);
        while (frames.Count < 2)
        {
            int n = await peer.ReadAsync(buf, cts.Token);
            n.Should().BeGreaterThan(0);
            frames.AddRange(decoder.Push(buf.AsSpan(0, n)));
        }

        frames.Should().HaveCount(2);
        frames.Should().OnlyContain(f => f.Command == KissCommand.Data && f.Port == 0);
        frames[0].Payload.Should().Equal(withEscapes);
        frames[1].Payload.Should().Equal(plain);
        frames.Should().NotContain(f => f.Command == KissCommand.AckMode);
    }

    private sealed class Rig : IDisposable
    {
        private readonly OutcomeLog log;

        public Rig(KissPacketModemOptions? options = null)
        {
            Time = new FakeTimeProvider();
            Driver = new FakeDriver();
            Modem = new KissPacketModem(Driver, options ?? new KissPacketModemOptions(), Time);
            log = new OutcomeLog(Modem);
            Outcomes = log;
            Modem.LinkState += LinkStates.Add;
            Modem.Receiving += _ => Silent.Add("Receiving");
            Modem.BurstFinished += _ => Silent.Add("BurstFinished");
            Modem.ChannelBusy += _ => Silent.Add("ChannelBusy");
            Modem.PathReport += _ => Silent.Add("PathReport");
            Modem.BurstNotDecoded += _ => Silent.Add("BurstNotDecoded");
            Modem.Congestion += _ => Silent.Add("Congestion");
            Modem.ChannelOccupancyReported += _ => Silent.Add("ChannelOccupancyReported");
        }

        public FakeTimeProvider Time { get; }

        public FakeDriver Driver { get; }

        public KissPacketModem Modem { get; }

        public OutcomeLog Outcomes { get; }

        public List<LinkStateEvent> LinkStates { get; } = [];

        public List<string> Silent { get; } = [];

        public IReadOnlyList<TransmittedEvent> Transmitted => log.TransmittedEvents;

        public IReadOnlyList<DroppedEvent> Dropped => log.DroppedEvents;

        public void Dispose() => Modem.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed record Outcome(HostTag Tag, DropReason? DropReason);

    private sealed class OutcomeLog
    {
        private readonly Channel<Outcome> channel = Channel.CreateUnbounded<Outcome>();
        private readonly List<TransmittedEvent> transmitted = [];
        private readonly List<DroppedEvent> dropped = [];
        private int pending;

        public OutcomeLog(KissPacketModem modem)
        {
            modem.Transmitted += e =>
            {
                lock (transmitted)
                {
                    transmitted.Add(e);
                }

                Post(new Outcome(e.Tag, null));
            };
            modem.Dropped += e =>
            {
                lock (dropped)
                {
                    dropped.Add(e);
                }

                Post(new Outcome(e.Tag, e.Reason));
            };
        }

        public int Pending => Volatile.Read(ref pending);

        public IReadOnlyList<TransmittedEvent> TransmittedEvents
        {
            get
            {
                lock (transmitted)
                {
                    return [.. transmitted];
                }
            }
        }

        public IReadOnlyList<DroppedEvent> DroppedEvents
        {
            get
            {
                lock (dropped)
                {
                    return [.. dropped];
                }
            }
        }

        public async Task<Outcome> NextAsync()
        {
            using var cts = new CancellationTokenSource(Backstop);
            Outcome o = await channel.Reader.ReadAsync(cts.Token);
            Interlocked.Decrement(ref pending);
            return o;
        }

        private void Post(Outcome o)
        {
            Interlocked.Increment(ref pending);
            channel.Writer.TryWrite(o);
        }
    }

    private sealed class FakeDriver : IAx25Transport
    {
        private readonly object gate = new();
        private readonly List<byte[]> written = [];
        private readonly Channel<TaskCompletionSource> started = Channel.CreateUnbounded<TaskCompletionSource>();
        private readonly Queue<TaskCompletionSource> held = new();
        private readonly Channel<Ax25InboundFrame> inbound = Channel.CreateUnbounded<Ax25InboundFrame>();

        public bool HoldWrites { get; set; }

        public bool FailNextWrite { get; set; }

        public bool CancelAsIoError { get; set; }

        public Action<string>? Log { get; set; }

        public TaskCompletionSource? ReceiveGate { get; set; }

        public IReadOnlyList<byte[]> Written
        {
            get
            {
                lock (gate)
                {
                    return [.. written];
                }
            }
        }

        public async Task WaitForWriteStartedAsync()
        {
            using var cts = new CancellationTokenSource(Backstop);
            TaskCompletionSource tcs = await started.Reader.ReadAsync(cts.Token);
            lock (gate)
            {
                held.Enqueue(tcs);
            }
        }

        public void ReleaseNextWrite()
        {
            TaskCompletionSource tcs;
            lock (gate)
            {
                tcs = held.Dequeue();
            }

            tcs.SetResult();
        }

        public void Receive(byte[] frame)
            => inbound.Writer.TryWrite(new Ax25InboundFrame(frame, 0, DateTimeOffset.UnixEpoch));

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            if (FailNextWrite)
            {
                FailNextWrite = false;
                return Task.FromException(new IOException("write failed"));
            }

            lock (gate)
            {
                written.Add(ax25.ToArray());
            }

            Log?.Invoke($"Write:{ax25.Span[0]}");

            if (!HoldWrites)
            {
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            started.Writer.TryWrite(tcs);
            return CancelAsIoError ? HeldAsIoErrorAsync(tcs.Task, cancellationToken) : tcs.Task.WaitAsync(cancellationToken);
        }

        private static async Task HeldAsIoErrorAsync(Task held, CancellationToken cancellationToken)
        {
            try
            {
                await held.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new IOException("socket torn down");
            }
        }

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (ReceiveGate is { } gate)
            {
                // Deliberately ignores cancellation: a driver that is slow to notice it is being torn down.
                await gate.Task;
                yield return new Ax25InboundFrame(new byte[] { 9 }, 0, DateTimeOffset.UnixEpoch);
            }

            while (await inbound.Reader.WaitToReadAsync(cancellationToken))
            {
                while (inbound.Reader.TryRead(out Ax25InboundFrame f))
                {
                    yield return f;
                }
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
