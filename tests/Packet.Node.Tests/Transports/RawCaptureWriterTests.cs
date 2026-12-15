using Microsoft.Extensions.Time.Testing;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;
using Packet.SoundModem.Audio;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// The ofdm-fm port's raw capture writer: 48 kHz 16-bit mono chunks, keyed blocks as zero
/// samples of the true length, and the same roll and patch path as pdn-soundmodem's daemon
/// <c>rawCapture</c>.
/// </summary>
public class RawCaptureWriterTests
{
    private const int Rate = 48_000;

    private static float[] Tone(int samples)
    {
        var audio = new float[samples];
        for (int i = 0; i < samples; i++)
        {
            audio[i] = 0.5f * MathF.Sin(2 * MathF.PI * 1000 * i / Rate);
        }

        return audio;
    }

    [Fact]
    public void A_Keyed_Block_Is_Silence_Of_The_Same_Length_At_48_kHz()
    {
        string directory = TestPaths.NewDirectory("raw-capture-48k");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        const int before = 4800;
        const int keyed = 9600;
        const int after = 4800;
        using var writer = new RawCaptureWriter(
            directory, maxBytes: long.MaxValue, chunkMinutes: 5, Rate, time);
        float[] pre = Tone(before);
        float[] post = Tone(after);

        writer.Process(pre);
        writer.ProcessKeyed(keyed);
        writer.Process(post);
        time.Advance(TimeSpan.FromMinutes(1));
        writer.Dispose();

        string chunk = Directory.GetFiles(directory, "raw-*.wav").Should().ContainSingle().Which;
        (float[] samples, int readRate) = WavFile.ReadMono(chunk);
        readRate.Should().Be(48_000, "an ofdm-fm channel's capture is 48 kHz mono");
        samples.Should().HaveCount(before + keyed + after, "the keyed block keeps its sample positions");

        for (int i = 0; i < before; i++)
        {
            samples[i].Should().BeApproximately(pre[i], 0.001f, "audio before the keyup is unchanged");
        }

        samples[before..(before + keyed)].Should().OnlyContain(s => s == 0, "the keyed block is silence");

        for (int i = 0; i < after; i++)
        {
            samples[before + keyed + i].Should().BeApproximately(
                post[i], 0.001f, "audio after the keyup stays on time and is unchanged");
        }
    }

    [Fact]
    public void Keyed_Silence_Rolls_And_Patches_Like_Audio()
    {
        string directory = TestPaths.NewDirectory("raw-capture-roll");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        using var writer = new RawCaptureWriter(
            directory, maxBytes: long.MaxValue, chunkMinutes: 1, Rate, time);

        writer.ProcessKeyed(60 * Rate);
        time.Advance(TimeSpan.FromMinutes(1));
        writer.ProcessKeyed(Rate);
        writer.Dispose();

        string[] chunks = Directory.GetFiles(directory, "raw-*.wav");
        Array.Sort(chunks, StringComparer.Ordinal);
        chunks.Should().HaveCount(2, "keyed samples count toward the chunk boundary");
        Path.GetFileName(chunks[0]).Should().Be("raw-20261215T120000Z.wav");
        (float[] first, int rate1) = WavFile.ReadMono(chunks[0]);
        (float[] second, int rate2) = WavFile.ReadMono(chunks[1]);
        rate1.Should().Be(Rate);
        rate2.Should().Be(Rate);
        first.Should().HaveCount(60 * Rate);
        second.Should().HaveCount(Rate);
        first.Should().OnlyContain(s => s == 0);
        second.Should().OnlyContain(s => s == 0);
    }
}
