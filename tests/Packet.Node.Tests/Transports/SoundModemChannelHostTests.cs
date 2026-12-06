using Microsoft.Extensions.Time.Testing;
using M0LTE.Radio.Audio;
using Packet.Node.Core.Transports;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// <see cref="SoundModemChannelHost"/>'s prepare path: building over a device leaves the host
/// unstarted, so a consumer that has more construction to do (the OFDM-FM transport) can finish
/// it and start the pumps exactly once. If <c>PrepareAsync</c> were <c>OpenAsync</c> the host
/// would already be running here and the transport's own <c>Start</c> would throw "the channel
/// host is already running", so this test fails on that swap (plan-962 A5, from the A4 review).
/// </summary>
[Trait("Category", "Node")]
public sealed class SoundModemChannelHostTests
{
    private const int Rate = 48_000;

    [Fact]
    public async Task PrepareAsync_leaves_the_host_unstarted_and_the_consumer_starts_it_once()
    {
        var clock = new FakeTimeProvider();
        var input = new CountingInput(Rate);
        var output = new CountedOutput(Rate);
        SoundModemChannelHost.DeviceEndpoints = (_, _, _) => (input, output, output);
        SoundModemChannelHost? host = null;
        try
        {
            host = await SoundModemChannelHost.PrepareAsync(
                "test", Rate, Rate, string.Empty, flex: null, flexPacketBuffer: 0,
                CancellationToken.None, clock);

            input.Reads.Should().Be(0, "a prepared host has no receive pump until it is started");

            Action first = host.Start;
            first.Should().NotThrow("a prepared host is the consumer's to start");
            await Wait.ForAsync(() => input.Reads > 0, "the receive pump runs once started");

            Action second = host.Start;
            second.Should().Throw<InvalidOperationException>(
                "a host that has already started is never started a second time");
        }
        finally
        {
            SoundModemChannelHost.DeviceEndpoints = null;
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
    }

    /// <summary>A capture device with nothing on it: every read reports no samples.</summary>
    private sealed class CountingInput(int rate) : IAudioInput
    {
        private int reads;

        public int SampleRate => rate;

        public int Reads => Volatile.Read(ref reads);

        public int Read(Span<float> destination)
        {
            Interlocked.Increment(ref reads);
            return 0;
        }
    }

    /// <summary>A playback device that takes everything and keys nothing.</summary>
    private sealed class CountedOutput(int rate) : IAudioOutput, IPttControl
    {
        public int SampleRate => rate;

        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }

        public void Key()
        {
        }

        public void Unkey()
        {
        }
    }
}
