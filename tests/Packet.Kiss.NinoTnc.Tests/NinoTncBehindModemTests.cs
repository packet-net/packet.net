using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss.Serial;
using Packet.ModemHost;

namespace Packet.Kiss.NinoTnc.Tests;

/// <summary>
/// The NinoTNC driver under the modem host shim, against a scripted TNC: the bytes to the TNC are the bare driver's, nothing but AX.25 data frames
/// becomes Received, a missed echo is one Expired drop, and the driver's own commands still work while the shim reads its stream.
/// </summary>
public sealed class NinoTncBehindModemTests
{
    private static readonly LinkAddress Me = LinkAddress.FromAscii("M0LTE-1");
    private static readonly LinkAddress Peer = LinkAddress.FromAscii("G9XYZ");

    // Hang backstop only: a healthy run never waits on it.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

    // Frames whose bytes need KISS escaping, so the sameness checks cover the encoder.
    private static readonly byte[][] Frames =
    [
        [0x01, 0x02, 0x03],
        [0xC0, 0xDB, 0xC0, 0xDC, 0xDD],
        [.. Enumerable.Range(0, 120).Select(i => (byte)i)],
    ];

    [Fact]
    public async Task Default_mode_writes_the_bytes_the_bare_driver_writes()
    {
        await using var bare = new Rig();
        foreach (byte[] frame in Frames)
        {
            await bare.Driver.SendAsync(frame);
        }

        await using var shim = new Rig(new KissPacketModemOptions());
        foreach ((byte[] frame, int i) in Frames.Select((f, i) => (f, i)))
        {
            shim.Send(frame, i);
        }

        await shim.Tnc.WaitForFramesAsync(Frames.Length).WaitAsync(Backstop);
        await shim.Outcomes.NextAsync(Frames.Length);

        bare.Tnc.Frames.Should().OnlyContain(f => f.Command == KissCommand.Data);
        shim.Tnc.RawWrites.Should().HaveCount(Frames.Length);
        shim.Tnc.RawWrites.Select(Convert.ToHexString).Should().Equal(bare.Tnc.RawWrites.Select(Convert.ToHexString));
    }

    [Fact]
    public async Task Ackmode_writes_the_bytes_the_bare_driver_writes_one_frame_at_a_time()
    {
        await using var bare = new Rig();
        foreach (byte[] frame in Frames)
        {
            // The pacing wrapper's shape: every frame in ACKMODE, one at a time.
            await bare.Driver.SendAwaitingCompletionAsync(frame, TimeSpan.FromSeconds(5)).WaitAsync(Backstop);
        }

        await using var shim = new Rig(new KissPacketModemOptions { AckMode = true, AckTimeout = TimeSpan.FromSeconds(5) });
        foreach ((byte[] frame, int i) in Frames.Select((f, i) => (f, i)))
        {
            shim.Send(frame, i);
        }

        List<Outcome> outcomes = await shim.Outcomes.NextAsync(Frames.Length);

        outcomes.Should().OnlyContain(o => o.Drop == null, "every echo came");
        bare.Tnc.Frames.Should().OnlyContain(f => f.Command == KissCommand.AckMode);
        shim.Tnc.RawWrites.Select(Convert.ToHexString).Should().Equal(bare.Tnc.RawWrites.Select(Convert.ToHexString));
    }

    [Fact]
    public async Task Ackmode_with_the_default_timeout_writes_the_bare_drivers_bytes_without_waiting_for_echoes()
    {
        await using var bare = new Rig { HoldEchoes = true };
        Task<TxCompletion>[] completions = [.. Frames.Select(f => bare.Driver.SendAwaitingCompletionAsync(f))];

        await using var shim = new Rig(new KissPacketModemOptions { AckMode = true }) { HoldEchoes = true };
        foreach ((byte[] frame, int i) in Frames.Select((f, i) => (f, i)))
        {
            shim.Send(frame, i);
        }

        await bare.Tnc.WaitForFramesAsync(Frames.Length).WaitAsync(Backstop);
        await shim.Tnc.WaitForFramesAsync(Frames.Length).WaitAsync(Backstop);

        shim.Tnc.RawWrites.Select(Convert.ToHexString).Should().Equal(bare.Tnc.RawWrites.Select(Convert.ToHexString), "all three go out before any echo, on both paths");
        shim.Outcomes.Pending.Should().Be(0, "nothing has ended before its echo");
        completions.Should().OnlyContain(c => !c.IsCompleted);

        bare.Tnc.ReleaseEchoes();
        shim.Tnc.ReleaseEchoes();
        await Task.WhenAll(completions).WaitAsync(Backstop);
        (await shim.Outcomes.NextAsync(Frames.Length)).Should().OnlyContain(o => o.Drop == null);
    }

    [Fact]
    public async Task A_status_or_test_frame_between_data_frames_is_the_drivers_and_never_received()
    {
        await using var rig = new Rig(new KissPacketModemOptions());
        byte[] before = Ax25("BEFORE");
        byte[] after = Ax25("AFTER");

        rig.Tnc.InjectData(before);
        rig.Tnc.InjectStatusReport();
        rig.Tnc.InjectTxTestFrame();
        rig.Tnc.InjectRssiReading();
        rig.Tnc.InjectVersionReply();
        rig.Tnc.InjectData(after);

        (await rig.Received.ReadAsync(Backstop)).Should().Equal(before);
        (await rig.Received.ReadAsync(Backstop)).Should().Equal(after, "the frames between were the driver's");

        // The driver sees frames one at a time in order, and the data frame after them has gone through, so these have all been raised.
        rig.Events.Select(e => e.GetType()).Should().Equal(
            typeof(Ax25FrameReceivedEvent),
            typeof(NinoTncStatusFrameReceivedEvent),
            typeof(NinoTncTxTestFrameReceivedEvent),
            typeof(NinoTncRssiReadingReceivedEvent),
            typeof(UnknownInboundEvent),
            typeof(Ax25FrameReceivedEvent));
        rig.Received.Pending.Should().Be(0);
    }

    [Theory]
    [InlineData("Departs T=00:15 from the station")]
    [InlineData("=FirmwareVr:3.44=BrdSwchMod:040F0002 pasted from a TNC")]
    [InlineData("=00:3.44=06:00000002 a register run in someone's text")]
    public async Task A_heard_frame_whose_text_looks_like_the_firmwares_is_still_received(string text)
    {
        await using var rig = new Rig(new KissPacketModemOptions());
        byte[] heard = Ax25(text);
        byte[] plain = Ax25("PLAIN");

        rig.Tnc.InjectData(heard);
        rig.Tnc.InjectData(plain);

        (await rig.Received.ReadAsync(Backstop)).Should().Equal(heard, "it is another station's frame, whatever its info says");
        (await rig.Received.ReadAsync(Backstop)).Should().Equal(plain);
    }

    [Fact]
    public async Task An_over_air_test_frame_is_a_heard_frame_and_arrives_in_order_with_the_drivers_event()
    {
        await using var rig = new Rig(new KissPacketModemOptions());
        byte[] before = Ax25("BEFORE");
        byte[] after = Ax25("AFTER");

        rig.Tnc.InjectData(before);
        rig.Tnc.InjectAirTestFrame();
        rig.Tnc.InjectData(after);

        (await rig.Received.ReadAsync(Backstop)).Should().Equal(before);
        (await rig.Received.ReadAsync(Backstop)).Should().Equal(ScriptedNinoTnc.AirTestFrame(), "it is an AX.25 frame off the air, as it is on the bare driver");
        (await rig.Received.ReadAsync(Backstop)).Should().Equal(after);
        rig.Events.Select(e => e.GetType()).Should().Equal(typeof(Ax25FrameReceivedEvent), typeof(NinoTncAirTestFrameReceivedEvent), typeof(Ax25FrameReceivedEvent));
    }

    [Fact]
    public async Task A_tnc_that_never_echoes_gives_one_expired_drop_and_the_next_frame_still_goes()
    {
        await using var rig = new Rig(new KissPacketModemOptions { AckMode = true, AckTimeout = TimeSpan.FromMinutes(10) }) { Silent = true };

        rig.Send([1, 2, 3], 1);
        await rig.Tnc.WaitForFramesAsync(1).WaitAsync(Backstop);
        rig.Clock.Advance(TimeSpan.FromMinutes(10));
        (await rig.Outcomes.NextAsync(1)).Should().Equal(new Outcome(new HostTag(1), DropReason.Expired));

        rig.Tnc.Silent = false;
        rig.Send([4, 5, 6], 2);
        (await rig.Outcomes.NextAsync(1)).Should().Equal(new Outcome(new HostTag(2), null));

        rig.Tnc.Frames.Should().HaveCount(2);
        rig.Outcomes.Pending.Should().Be(0, "exactly one outcome for each frame");
    }

    [Fact]
    public async Task The_keep_alive_still_runs_with_the_shim_reading_the_stream()
    {
        await using var rig = new Rig(new KissPacketModemOptions(), new NinoTncSerialPortOptions { KeepAliveInterval = TimeSpan.FromMinutes(2) });
        Task probe = rig.Tnc.WaitForFramesAsync(1);

        // The probe loop checks every minute; the first advance may land before its timer exists, so step until it is written.
        for (int i = 0; i < 20 && !probe.IsCompleted; i++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.WhenAny(probe, Task.Delay(TimeSpan.FromMilliseconds(50)));
        }

        await probe.WaitAsync(Backstop);
        KissEncoder.Encode(rig.Tnc.Frames[0].Port, rig.Tnc.Frames[0].Command, rig.Tnc.Frames[0].Payload).Should().Equal(NinoTncCommands.BuildGetVersionKissFrame());

        // The shim is still reading: the probe's reply was not a Received, and a data frame after it is.
        byte[] data = Ax25("DATA");
        rig.Tnc.InjectData(data);
        (await rig.Received.ReadAsync(Backstop)).Should().Equal(data);
        rig.Received.Pending.Should().Be(0);
    }

    [Fact]
    public async Task Getall_getversion_and_getrssi_get_their_answers_while_the_shim_reads()
    {
        await using var rig = new Rig(new KissPacketModemOptions());

        NinoTncStatusFrame status = await rig.Driver.GetAllAsync(Backstop);
        (await rig.Driver.GetVersionAsync(Backstop)).Should().Be("3.44");
        (await rig.Driver.GetRssiAsync(Backstop)).Should().BeApproximately(-62.54f, 1e-4f);

        status.RunningMode!.Value.Mode.Should().Be(rig.Tnc.Mode);

        byte[] data = Ax25("DATA");
        rig.Tnc.InjectData(data);
        (await rig.Received.ReadAsync(Backstop)).Should().Equal(data, "the replies were the driver's, and the stream carries on");
        rig.Received.Pending.Should().Be(0);
    }

    [Fact]
    public async Task The_mode_is_set_and_verified_with_the_shim_reading()
    {
        await using var rig = new Rig(new KissPacketModemOptions());

        await rig.Driver.SetModeAsync(11, persistToFlash: false, new NinoTncModeVerification { SettleTime = TimeSpan.Zero, Attempts = 1, ReadBackTimeout = Backstop }).WaitAsync(Backstop);

        rig.Tnc.Mode.Should().Be(11);
        rig.Driver.CurrentMode.Should().Be((byte)11);
        rig.Tnc.RawWrites[0].Should().Equal(NinoTncSetHardware.BuildKissFrame(11, persistToFlash: false));
        rig.Received.Pending.Should().Be(0);
    }

    private static byte[] Ax25(string text) => Packet.Ax25.Ax25Frame.Ui(
        destination: new Packet.Core.Callsign("CQ"),
        source: new Packet.Core.Callsign("M0LTE", 1),
        info: System.Text.Encoding.ASCII.GetBytes(text)).ToBytes();

    private sealed record Outcome(HostTag Tag, DropReason? Drop);

    private sealed class Queue<T>
    {
        private readonly Channel<T> channel = Channel.CreateUnbounded<T>();

        public int Pending => channel.Reader.Count;

        public void Add(T item) => channel.Writer.TryWrite(item);

        public async Task<T> ReadAsync(TimeSpan backstop) => await channel.Reader.ReadAsync().AsTask().WaitAsync(backstop);

        public async Task<List<T>> NextAsync(int count)
        {
            var items = new List<T>();
            for (int i = 0; i < count; i++)
            {
                items.Add(await ReadAsync(Backstop));
            }

            return items;
        }
    }

    // The scripted TNC, the driver over it and, when options are given, the shim over the driver with its events collected.
    private sealed class Rig : IAsyncDisposable
    {
        private readonly KissSerialModem modem;
        private readonly System.Collections.Concurrent.ConcurrentQueue<KissInboundEvent> events = new();

        public Rig(KissPacketModemOptions? options = null, NinoTncSerialPortOptions? driverOptions = null)
        {
            Tnc = new ScriptedNinoTnc();
            modem = KissSerialModem.OpenForTest(Tnc, Clock);
            Driver = NinoTncSerialPort.OpenForTest(modem, Clock, driverOptions);
            Driver.InboundEvent += (_, e) => events.Enqueue(e);
            if (options is not null)
            {
                Shim = new KissPacketModem(Driver, options, Clock);
                Shim.SetIdentity("M0LTE-1");
                Shim.Received += e => Received.Add(e.Datagram.ToArray());
                Shim.Transmitted += e => Outcomes.Add(new Outcome(e.Tag, null));
                Shim.Dropped += e => Outcomes.Add(new Outcome(e.Tag, e.Reason));
            }
        }

        public FakeTimeProvider Clock { get; } = new();

        public ScriptedNinoTnc Tnc { get; }

        public NinoTncSerialPort Driver { get; }

        public KissPacketModem? Shim { get; }

        public Queue<byte[]> Received { get; } = new();

        public Queue<Outcome> Outcomes { get; } = new();

        public IReadOnlyList<KissInboundEvent> Events => [.. events];

        public bool Silent
        {
            init => Tnc.Silent = value;
        }

        public bool HoldEchoes
        {
            init => Tnc.HoldEchoes = value;
        }

        public void Send(byte[] datagram, int tag) =>
            Shim!.Send(datagram, Peer, Me, LinkProtocol.Ax25Frame, new HostTag(tag)).Should().Be(SendResult.Accepted);

        public async ValueTask DisposeAsync()
        {
            if (Shim is not null)
            {
                await Shim.DisposeAsync();
            }

            await Driver.DisposeAsync();
            await modem.DisposeAsync();
        }
    }
}
