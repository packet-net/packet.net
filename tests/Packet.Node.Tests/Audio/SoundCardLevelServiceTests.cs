using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.Node.Core.Api;
using Packet.Node.Core.Audio;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Channel;

namespace Packet.Node.Tests.Audio;

/// <summary>The sound card levels the node holds: the mixer arithmetic, what is kept off, putting back
/// what something else moved, the meter and the test tone.</summary>
public sealed class SoundCardLevelServiceTests : IDisposable
{
    private const string Device = "plughw:CARD=Device,DEV=0";

    private readonly string directory = Directory.CreateTempSubdirectory("pdn-levels").FullName;
    private readonly FakeTimeProvider clock = new();
    private readonly FakeCard card = FakeCard.Cm108();

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private SoundCardLevelService Service(Func<string, string>? key = null, Func<string, IAlsaMixer?>? open = null) =>
        new(directory, null, clock, open ?? (_ => card), key ?? (d => d));

    [Fact]
    public void A_card_with_no_level_set_is_left_exactly_as_found()
    {
        using var service = Service();

        using var session = service.Open(Device);
        clock.Advance(SoundCardLevelService.CheckEvery);

        card.Switch("Auto Gain Control").Should().BeTrue();
        card.Switch("Mic Boost").Should().BeTrue();
        card.PlaybackSwitch("Mic").Should().BeTrue();
        card.Level("Speaker", MixerDirection.Playback).Should().Be(-10);
    }

    [Fact]
    public void A_second_user_that_fails_to_open_the_card_does_not_lose_the_first_ones_session()
    {
        using var service = Service();
        using var first = service.Open(Device)!;
        first.Attach(new SoundModemChannel(12000), _ => { }, 0.95);

        service.Open(Device)!.Dispose();

        service.SessionFor(Device).Should().BeSameAs(first);
    }

    [Fact]
    public async Task A_level_goes_to_the_card_that_is_open_even_if_its_name_changes()
    {
        string name = "card";
        using var service = Service(_ => name);
        using var session = service.Open(Device)!;
        name = "card at usb 1-2"; // another like it was plugged in

        await service.SetAsync(Device, 12, null);
        clock.Advance(SoundCardLevelService.CheckEvery);

        card.Level("Mic", MixerDirection.Capture).Should().Be(12);
    }

    [Fact]
    public async Task Setting_one_level_switches_off_what_alters_the_audio_and_leaves_the_other_alone()
    {
        using var service = Service();

        await service.SetAsync(Device, 8, null);

        card.Switch("Auto Gain Control").Should().BeFalse();
        card.Switch("Mic Boost").Should().BeFalse();
        card.Switch("Loudness").Should().BeFalse();
        card.PlaybackSwitch("Mic").Should().BeFalse("the microphone must not be fed back to the transmitter");
        card.CaptureSwitch("Mic").Should().BeTrue();
        card.Level("Bass", MixerDirection.Playback).Should().Be(0);
        card.Level("Mic", MixerDirection.Capture).Should().Be(8);
        card.Level("Speaker", MixerDirection.Playback).Should().Be(-10);
    }

    [Theory]
    [InlineData(-10.0, -10, 0)]
    [InlineData(-10.3, -10, -0.3)]
    [InlineData(-9.9, -9, -0.9)]
    [InlineData(-50.0, -37, -13)]
    [InlineData(5.0, 0, 0)]
    public async Task Transmit_is_the_quietest_card_step_at_or_above_with_software_making_up_the_rest(
        double asked, double onCard, double trim)
    {
        using var service = Service();

        SoundCardState state = await service.SetAsync(Device, null, asked);

        state.Problem.Should().BeNull();
        card.Level("Speaker", MixerDirection.Playback).Should().Be(onCard);
        state.Transmit!.TrimDb.Should().BeApproximately(trim, 0.001);
        state.Transmit.Db.Should().BeApproximately(Math.Min(asked, 0), 0.001);
        state.Transmit.Set.Should().BeTrue();
    }

    [Fact]
    public async Task The_software_part_is_on_the_transmitted_audio_at_once()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        var sink = new Sink();
        IAudioOutput output = session.Wrap(sink);

        await service.SetAsync(Device, null, -10.5);
        output.Write([1f]);

        sink.Written.Should().ContainSingle().Which.Should().BeApproximately((float)Math.Pow(10, -0.5 / 20), 1e-4f);
    }

    [Fact]
    public async Task Going_up_a_card_step_turns_the_software_down_first()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        var sink = new Sink();
        IAudioOutput output = session.Wrap(sink);
        await service.SetAsync(Device, null, -10.0);

        Task<SoundCardState> up = service.SetAsync(Device, null, -9.9);

        // The card has not moved, and the software already has: nothing is louder than asked.
        up.IsCompleted.Should().BeFalse();
        card.Level("Speaker", MixerDirection.Playback).Should().Be(-10);
        output.Write([1f]);
        sink.Written[^1].Should().BeApproximately((float)Math.Pow(10, -0.9 / 20), 1e-4f);

        clock.Advance(SoundCardLevelService.Settle);
        await up;
        card.Level("Speaker", MixerDirection.Playback).Should().Be(-9);
    }

    [Theory]
    [InlineData(9, 9)]
    [InlineData(8.4, 9)] // less than a step, and still moves
    [InlineData(7.6, 7)]
    [InlineData(12.4, 12)]
    [InlineData(99, 23)]
    public async Task Receive_moves_in_card_steps(double asked, double expected)
    {
        using var service = Service();

        SoundCardState state = await service.SetAsync(Device, asked, null);

        state.Receive!.Db.Should().Be(expected);
        state.Receive.Set.Should().BeTrue();
        state.Transmit!.Set.Should().BeFalse();
    }

    [Fact]
    public async Task Levels_are_put_back_at_the_next_start()
    {
        using (var service = Service())
        {
            await service.SetAsync(Device, 12, -14.3);
        }

        card.Set("Mic", MixerDirection.Capture, 0);
        card.Set("Speaker", MixerDirection.Playback, 0);
        using var restarted = Service();
        using var session = restarted.Open(Device)!;
        var sink = new Sink();
        session.Wrap(sink).Write([1f]);

        card.Level("Mic", MixerDirection.Capture).Should().Be(12);
        card.Level("Speaker", MixerDirection.Playback).Should().Be(-14);
        sink.Written[0].Should().BeApproximately((float)Math.Pow(10, -0.3 / 20), 1e-4f);
    }

    [Fact]
    public async Task Another_card_does_not_get_this_ones_levels()
    {
        string plugged = "card one";
        using var service = Service(_ => plugged);
        await service.SetAsync(Device, 12, -14.3);

        plugged = "card two";
        SoundCardState state = await service.ReadAsync(Device);

        state.Receive!.Set.Should().BeFalse();
        state.Transmit!.Set.Should().BeFalse();
    }

    [Fact]
    public async Task Something_else_moving_the_mixer_is_undone_while_the_card_is_open()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        await service.SetAsync(Device, 12, -14);
        card.Set("Mic", MixerDirection.Capture, 20);
        card.Set("Speaker", MixerDirection.Playback, 0);
        card.Set("Auto Gain Control", true);

        clock.Advance(SoundCardLevelService.CheckEvery);

        card.Level("Mic", MixerDirection.Capture).Should().Be(12);
        card.Level("Speaker", MixerDirection.Playback).Should().Be(-14);
        card.Switch("Auto Gain Control").Should().BeFalse();
    }

    [Fact]
    public async Task A_card_nobody_has_open_is_not_touched_by_the_check()
    {
        using var service = Service();
        await service.SetAsync(Device, 12, -14);
        service.Open(Device)!.Dispose();
        card.Set("Mic", MixerDirection.Capture, 20);

        clock.Advance(SoundCardLevelService.CheckEvery);

        card.Level("Mic", MixerDirection.Capture).Should().Be(20);
    }

    [Fact]
    public async Task A_card_without_a_mixer_still_has_a_transmit_level()
    {
        using var service = Service(open: _ => null);
        using var session = service.Open(Device)!;
        var sink = new Sink();
        IAudioOutput output = session.Wrap(sink);

        SoundCardState state = await service.SetAsync(Device, null, -6);
        output.Write([1f]);

        state.Receive.Should().BeNull();
        state.Transmit!.Db.Should().Be(-6);
        sink.Written[0].Should().BeApproximately(0.501f, 0.001f);
    }

    [Fact]
    public async Task A_card_that_is_not_there_says_so()
    {
        using var service = Service(open: _ => null);

        (await service.SetAsync(Device, 3, -6)).Problem.Should().NotBeNull();
    }

    [Fact]
    public async Task An_unreadable_levels_file_does_not_stop_the_node()
    {
        await File.WriteAllTextAsync(Path.Combine(directory, "audio-levels.json"), "{ nope");
        using var service = Service();

        (await service.ReadAsync(Device)).Receive!.Set.Should().BeFalse();
    }

    [Fact]
    public void A_flex_radio_is_not_a_sound_card()
    {
        using var service = Service();

        service.Open("flex:192.168.1.10").Should().BeNull();
    }

    [Fact]
    public void The_meter_reads_noise_without_its_offset_and_sees_clipping()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        var heard = new List<SoundCardReading>();
        using IDisposable watching = session.Watch(heard.Add);

        // Half scale peak to peak about an offset: -6.02 dBFS rms once the offset is off.
        var block = new float[48000];
        for (int i = 0; i < block.Length; i++)
        {
            block[i] = 0.1f + (i % 2 == 0 ? 0.5f : -0.5f);
        }

        session.Hear(block, 48000);
        heard.Should().HaveCount(3, "the first 0.3 s are left out");
        heard[0].RmsDbfs.Should().BeApproximately(-6.0, 0.1);
        heard[0].PeakDbfs.Should().BeApproximately(-4.4, 0.1);
        heard[0].Clipped.Should().BeFalse();

        Array.Fill(block, 1f);
        session.Hear(block, 48000);
        heard[^1].Clipped.Should().BeTrue();
    }

    [Fact]
    public async Task The_tone_identifies_first_is_steady_and_takes_the_transmit_level()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        var sink = new Sink();
        var channel = new SoundModemChannel(12000);
        TimeSpan allowed = default;
        session.Attach(channel, limit => allowed = limit, 0.95);
        using var stopping = new CancellationTokenSource();
        Task transmitter = Transmitter(channel, session.Wrap(sink), stopping.Token);

        session.StartTone(1040, 2, "M0LTE-1").Should().BeNull();
        session.StartTone(1040, 2, "M0LTE-1").Should().NotBeNull("one is already on its way");
        await Ended(session);

        session.Tone!.State.Should().Be("done");
        allowed.Should().BeGreaterThan(TimeSpan.FromSeconds(2));
        int first = sink.Written.Count;
        first.Should().BeGreaterThan(3 * 12000, "the callsign goes out in front of two seconds of tone");
        sink.Written.Max().Should().BeApproximately(0.8f, 0.01f);

        // Identified a moment ago, so this one is the tone alone.
        session.StartTone(1040, 2, "M0LTE-1").Should().BeNull();
        await Ended(session);
        (sink.Written.Count - first).Should().BeLessThan(first);

        await stopping.CancelAsync();
        await transmitter;
    }

    [Fact]
    public async Task A_stopped_tone_ends_early()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        var sink = new Sink { OnWrite = written => { if (written > 12000) { session.StopTone(); } } };
        var channel = new SoundModemChannel(12000);
        session.Attach(channel, _ => { }, 0.95);
        using var stopping = new CancellationTokenSource();
        Task transmitter = Transmitter(channel, session.Wrap(sink), stopping.Token);

        session.StartTone(1040, 60, "M0LTE");
        await Ended(session);

        sink.Written.Count.Should().BeLessThan(3 * 12000);
        session.Tone!.State.Should().Be("done");
        await stopping.CancelAsync();
        await transmitter;
    }

    [Fact]
    public async Task Stopping_part_way_through_the_callsign_sends_it_again_next_time()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        bool stopAtOnce = true;
        var sink = new Sink { OnWrite = _ => { if (stopAtOnce) { session.StopTone(); } } };
        var channel = new SoundModemChannel(12000);
        session.Attach(channel, _ => { }, 0.95);
        using var stopping = new CancellationTokenSource();
        Task transmitter = Transmitter(channel, session.Wrap(sink), stopping.Token);
        session.StartTone(1040, 1, "M0LTE");
        await Ended(session);
        int first = sink.Written.Count;
        stopAtOnce = false;

        session.StartTone(1040, 1, "M0LTE");
        await Ended(session);

        (sink.Written.Count - first).Should().BeGreaterThan(3 * 12000, "the callsign is in front again");
        await stopping.CancelAsync();
        await transmitter;
    }

    [Fact]
    public async Task A_tone_waits_while_the_modem_hears_something()
    {
        using var service = new SoundCardLevelService(directory, null, null, _ => card, d => d);
        using var session = service.Open(Device)!;
        bool busy = true;
        var sink = new Sink();
        var channel = new SoundModemChannel(12000);
        session.Attach(channel, _ => { }, 0.95);
        session.ListenTo(() => Volatile.Read(ref busy));
        using var stopping = new CancellationTokenSource();
        Task transmitter = Transmitter(channel, session.Wrap(sink), stopping.Token);

        session.StartTone(1040, 1, "M0LTE");
        await Task.Delay(1000);
        sink.Written.Should().BeEmpty();
        session.Tone!.State.Should().Be("waiting");

        Volatile.Write(ref busy, false);
        await Ended(session);
        session.Tone.State.Should().Be("done");
        sink.Written.Should().NotBeEmpty();
        await stopping.CancelAsync();
        await transmitter;
    }

    [Fact]
    public async Task A_tone_that_never_gets_a_clear_channel_gives_up()
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        session.Attach(new SoundModemChannel(12000), _ => { }, 0.95); // nothing transmits from it

        session.StartTone(1040, 60, "M0LTE").Should().BeNull();
        session.Tone!.State.Should().Be("waiting");
        clock.Advance(SoundCardSession.ChannelWait);
        await Ended(session);

        session.Tone.State.Should().Be("failed");
        session.Tone.Message.Should().Contain("not clear");
    }

    [Fact]
    public async Task Closing_the_card_ends_a_waiting_tone()
    {
        using var service = Service();
        var session = service.Open(Device)!;
        session.Attach(new SoundModemChannel(12000), _ => { }, 0.95);
        session.StartTone(1040, 60, "M0LTE");

        session.Dispose();
        await Ended(session);

        session.Tone!.State.Should().Be("failed");
        service.SessionFor(Device).Should().BeNull();
    }

    [Theory]
    [InlineData(50, 10)]
    [InlineData(double.NaN, 10)]
    [InlineData(9000, 10)]
    [InlineData(1000, 0)]
    [InlineData(1000, 61)]
    public void A_tone_out_of_range_is_refused(double hz, int seconds)
    {
        using var service = Service();
        using var session = service.Open(Device)!;
        session.Attach(new SoundModemChannel(12000), _ => { }, 0.95);

        session.StartTone(hz, seconds, "M0LTE").Should().NotBeNull();
        session.Tone.Should().BeNull();
    }

    private static async Task Transmitter(SoundModemChannel channel, IAudioOutput output, CancellationToken stop)
    {
        try
        {
            await channel.RunTransmitterAsync(output, new NullPtt(), stop);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task Ended(SoundCardSession session)
    {
        for (int i = 0; i < 500 && session.Tone?.State is not ("done" or "failed"); i++)
        {
            await Task.Delay(20);
        }
    }

    private sealed class NullPtt : IPttControl
    {
        public void Key()
        {
        }

        public void Unkey()
        {
        }
    }

    private sealed class Sink : IAudioOutput
    {
        public List<float> Written { get; } = [];

        public Action<int>? OnWrite { get; init; }

        public int SampleRate => 12000;

        public void Write(ReadOnlySpan<float> samples)
        {
            Written.AddRange(samples.ToArray());
            OnWrite?.Invoke(Written.Count);
        }

        public void Drain()
        {
        }
    }
}
