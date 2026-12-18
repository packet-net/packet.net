using Microsoft.Extensions.Time.Testing;
using Packet.Kiss;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// Two loopback KISS TNC ends joined back to back: what a client writes on one side is decoded, recorded with the fake clock's time, echoed if it
/// was an ACKMODE frame (when asked to) and delivered to the other side as a plain data frame. A drop rule can lose a frame on the way.
/// </summary>
internal sealed class LoopbackKissRelay : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly FakeTimeProvider time;
    private readonly List<Written> written = [];
    private readonly List<(int Side, byte[] Bytes)> heldEchoes = [];
    private readonly LoopbackTnc[] tncs = [new LoopbackTnc(), new LoopbackTnc()];
    private readonly int[] delivered = new int[2];
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LoopbackKissRelay(FakeTimeProvider time, bool echoAckMode = true)
    {
        this.time = time;
        EchoAckMode = echoAckMode;
        for (int side = 0; side < 2; side++)
        {
            int s = side;
            tncs[s].OnFrame = (_, frame) => HandleAsync(s, frame);
        }
    }

    /// <summary>The TCP ports the two sides listen on: index 0 is side A, 1 is side B.</summary>
    public int PortOf(int side) => tncs[side].Port;

    public bool EchoAckMode { get; set; }

    /// <summary>Hold each ACKMODE echo until <see cref="ReleaseEchoesAsync"/>, so a frame's echo arrives later than its write.</summary>
    public bool HoldEchoes { get; set; }

    /// <summary>Return true to lose a frame written on <c>side</c> instead of delivering it. Frames lost are still recorded.</summary>
    public Func<int, KissFrame, bool>? Drop { get; set; }

    public async Task<int[]> ReleaseEchoesAsync()
    {
        List<(int Side, byte[] Bytes)> held;
        lock (gate)
        {
            held = [.. heldEchoes];
            heldEchoes.Clear();
        }

        var counts = new int[2];
        foreach ((int side, byte[] bytes) in held)
        {
            await (await tncs[side].ConnectionAsync(0)).WriteAsync(bytes);
            counts[side]++;
        }

        return counts;
    }

    /// <summary>How many data frames have been delivered to a side's client so far.</summary>
    public int DeliveredTo(int side)
    {
        lock (gate)
        {
            return delivered[side];
        }
    }

    /// <summary>A task that completes at the next frame recorded or delivered. Take it before looking at the state it signals.</summary>
    public Task NextChange()
    {
        lock (gate)
        {
            return changed.Task;
        }
    }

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

    public async ValueTask DisposeAsync()
    {
        foreach (LoopbackTnc tnc in tncs)
        {
            await tnc.DisposeAsync();
        }
    }

    private async Task HandleAsync(int side, KissFrame frame)
    {
        bool dropped = Drop?.Invoke(side, frame) ?? false;
        lock (gate)
        {
            written.Add(new Written(side, time.GetUtcNow(), frame, dropped));
            TaskCompletionSource old = changed;
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            old.TrySetResult();
        }

        byte[] ax25;
        if (frame.Command == KissCommand.AckMode)
        {
            if (EchoAckMode)
            {
                byte[] echo = KissEncoder.Encode(0, KissCommand.AckMode, frame.Payload.AsSpan(0, 2));
                if (HoldEchoes)
                {
                    lock (gate)
                    {
                        heldEchoes.Add((side, echo));
                    }
                }
                else
                {
                    await (await tncs[side].ConnectionAsync(0)).WriteAsync(echo);
                }
            }

            ax25 = frame.Payload[2..];
        }
        else if (frame.Command == KissCommand.Data)
        {
            ax25 = frame.Payload;
        }
        else
        {
            return;
        }

        if (!dropped)
        {
            await (await tncs[1 - side].ConnectionAsync(0)).WriteAsync(KissEncoder.Encode(0, KissCommand.Data, ax25));
            lock (gate)
            {
                delivered[1 - side]++;
                TaskCompletionSource old = changed;
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                old.TrySetResult();
            }
        }
    }

    internal sealed record Written(int Side, DateTimeOffset At, KissFrame Frame, bool Dropped)
    {
        public byte[] Ax25 => Frame.Command == KissCommand.AckMode ? Frame.Payload[2..] : Frame.Payload;
    }
}
