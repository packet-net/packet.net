using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using M0LTE.Radio.Audio;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Packet.Node.Core.Api;
using Packet.Node.Core.Audio;
using Packet.Node.Core.Audit;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Audio;
using Packet.Node.Tests.Support;
using Packet.Node.Tests.Transports;
using Packet.SoundModem.Channel;

namespace Packet.Node.Tests.Integration;

/// <summary>The sound card levels through the real composition root, on a running <c>ofdm-fm</c> port
/// over fake audio and a fake mixer.</summary>
[Trait("Category", "Node")]
[Collection(OfdmFmPortTransportTests.DeviceStaticsCollection)]
public sealed class AudioLevelsApiTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly string directory = TestPaths.NewDirectory("audiolevels");
    private readonly FakeCard card = FakeCard.Cm108();
    private readonly Noise input = new();
    private readonly Recorder output = new();

    public AudioLevelsApiTests()
    {
        string config = Path.Combine(directory, "node.yaml");
        File.WriteAllText(config, NodeYaml.Build(ports:
        [
            """
              - id: fm-data
                enabled: true
                transport:
                  kind: ofdm-fm
                  device: plughw:CARD=Device,DEV=0
                  occupiedBandwidthKhz: 11
            """,
            NodeYaml.DisabledKissTcpPort(),
        ]));
        Environment.SetEnvironmentVariable("PACKETNET_CONFIG", config);
        Environment.SetEnvironmentVariable("PACKETNET_DB", Path.Combine(directory, "pdn.db"));
        SoundModemChannelHost.DeviceEndpoints = (_, _, _) => (input, output, output);
    }

    public void Dispose()
    {
        SoundModemChannelHost.DeviceEndpoints = null;
        Environment.SetEnvironmentVariable("PACKETNET_CONFIG", null);
        Environment.SetEnvironmentVariable("PACKETNET_DB", null);
    }

    private WebApplicationFactory<Program> Node() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        b.ConfigureTestServices(s => s.AddSingleton(new SoundCardLevelService(directory, null, null, _ => card, d => d))));

    [Fact]
    public async Task A_running_port_is_listed_set_metered_and_keyed()
    {
        await using var node = Node();
        using var client = node.CreateClient();
        var levels = node.Services.GetRequiredService<SoundCardLevelService>();
        await Wait.ForAsync(() => levels.SessionFor("plughw:CARD=Device,DEV=0") is not null, "the port runs");
        SoundCardLevels row = (await client.GetFromJsonAsync<List<SoundCardLevels>>("/api/v1/audio/levels", Web))!.Single();
        row.Running.Should().BeTrue();
        row.Id.Should().Be("port:fm-data");
        row.BandwidthKhz.Should().Be(11);
        row.BurstPeak.Should().Be(0.95);

        using HttpResponseMessage put = await client.PutAsJsonAsync("/api/v1/audio/levels/port:fm-data", new { transmitDb = -6.0, receiveDb = 3.0 });
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        card.Level("Mic", MixerDirectionCapture).Should().Be(3);
        card.Switch("Auto Gain Control").Should().BeFalse();

        using var meter = await client.GetStreamAsync("/api/v1/audio/levels/port:fm-data/meter");
        using var lines = new StreamReader(meter);
        SoundCardReading reading = await NextAsync(lines);
        reading.RmsDbfs.Should().BeApproximately(-24, 1);

        using HttpResponseMessage post = await client.PostAsJsonAsync("/api/v1/audio/levels/port:fm-data/tone", new { toneHz = 875, seconds = 60 });
        post.StatusCode.Should().Be(HttpStatusCode.Accepted);
        while ((reading = await NextAsync(lines)).Tone?.State != "sending")
        {
            reading.Tone?.State.Should().BeOneOf("waiting", "identifying");
        }

        reading.Transmitting.Should().BeTrue();
        reading.RmsDbfs.Should().BeNull();

        using HttpResponseMessage stop = await client.DeleteAsync("/api/v1/audio/levels/port:fm-data/tone");
        stop.StatusCode.Should().Be(HttpStatusCode.NoContent);
        while ((reading = await NextAsync(lines)).Transmitting)
        {
        }

        output.Keyed.Should().BeFalse();
        output.Peak.Should().BeApproximately(0.8f, 0.01f, "the card's own control makes all 6 dB");
        node.Services.GetRequiredService<IAuditLog>().Recent(50).Select(e => e.Action)
            .Should().Contain(["audio.levels", "audio.tone", "audio.tone.stop"]);
    }

    [Fact]
    public async Task What_makes_no_sense_is_refused()
    {
        await using var node = Node();
        using var client = node.CreateClient();

        (await client.PutAsJsonAsync("/api/v1/audio/levels/port:vhf", new { transmitDb = -6.0 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PutAsJsonAsync("/api/v1/audio/levels/port:fm-data", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync("/api/v1/audio/levels/nope/meter")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private const Packet.SoundModem.Audio.MixerDirection MixerDirectionCapture = Packet.SoundModem.Audio.MixerDirection.Capture;

    private static async Task<SoundCardReading> NextAsync(StreamReader lines)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await lines.ReadLineAsync(limit.Token) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                return JsonSerializer.Deserialize<SoundCardReading>(line["data: ".Length..], Web)!;
            }
        }

        throw new InvalidOperationException("the meter ended");
    }

    /// <summary>Gaussian noise at -24 dBFS rms, a little faster than real time.</summary>
    private sealed class Noise : IAudioInput
    {
        private readonly Random random = new(1);

        public int SampleRate => 48000;

        public int Read(Span<float> buffer)
        {
            Thread.Sleep(5);
            for (int i = 0; i < buffer.Length; i++)
            {
                double radius = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()));
                buffer[i] = (float)(0.0631 * radius * Math.Cos(2 * Math.PI * random.NextDouble()));
            }

            return buffer.Length;
        }
    }

    /// <summary>A card that takes as long to play audio as the audio lasts, and its PTT.</summary>
    private sealed class Recorder : IAudioOutput, IPttControl
    {
        private volatile bool keyed;

        public bool Keyed => keyed;

        public float Peak { get; private set; }

        public int SampleRate => 48000;

        public void Write(ReadOnlySpan<float> samples)
        {
            foreach (float sample in samples)
            {
                Peak = Math.Max(Peak, Math.Abs(sample));
            }

            Thread.Sleep(samples.Length / 48);
        }

        public void Drain()
        {
        }

        public void Key() => keyed = true;

        public void Unkey() => keyed = false;
    }
}
