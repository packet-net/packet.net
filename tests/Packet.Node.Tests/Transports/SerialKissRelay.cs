using Microsoft.Extensions.Time.Testing;
using Packet.Kiss;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// Two fake serial KISS lines joined back to back: what a station writes on one side is decoded, recorded with the fake clock's time,
/// and delivered to the other side as a plain data frame. A drop rule can lose a frame on the way.
/// </summary>
internal sealed class SerialKissRelay : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly FakeTimeProvider time;
    private readonly List<Written> written = [];
    private readonly FakeSerialKissLine[] lines;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SerialKissRelay(FakeTimeProvider time)
    {
        this.time = time;
        lines =
        [
            new FakeSerialKissLine(bytes => Handle(0, bytes)),
            new FakeSerialKissLine(bytes => Handle(1, bytes)),
        ];
    }

    /// <summary>Return true to lose a frame written on <c>side</c> instead of delivering it. Frames lost are still recorded.</summary>
    public Func<int, KissFrame, bool>? Drop { get; set; }

    /// <summary>The fake serial line for one side: index 0 is side A, 1 is side B.</summary>
    public FakeSerialKissLine LineOf(int side) => lines[side];

    public IReadOnlyList<Written> WrittenBy(int side)
    {
        lock (gate)
        {
            return [.. written.Where(w => w.Side == side)];
        }
    }

    /// <summary>Waits, on a signal the relay raises for every frame, until <paramref name="condition"/> holds. The 30 s is a hang backstop.</summary>
    public async Task WaitForAsync(Func<IReadOnlyList<Written>, bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            Task signal;
            lock (gate)
            {
                if (condition(written))
                {
                    return;
                }

                signal = changed.Task;
            }

            await signal.WaitAsync(cts.Token);
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (FakeSerialKissLine line in lines)
        {
            line.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private void Handle(int side, byte[] bytes)
    {
        var decoder = new KissDecoder();
        foreach (KissFrame frame in decoder.Push(bytes))
        {
            bool dropped = Drop?.Invoke(side, frame) ?? false;
            lock (gate)
            {
                written.Add(new Written(side, time.GetUtcNow(), frame, dropped));
                TaskCompletionSource old = changed;
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                old.TrySetResult();
            }

            if (!dropped && frame.Command == KissCommand.Data)
            {
                lines[1 - side].FeedBytes(KissEncoder.Encode(0, KissCommand.Data, frame.Payload));
            }
        }
    }

    internal sealed record Written(int Side, DateTimeOffset At, KissFrame Frame, bool Dropped);
}
