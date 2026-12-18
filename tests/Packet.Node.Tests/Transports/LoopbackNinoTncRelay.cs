using Packet.Kiss;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// Two loopback NinoTNC head-end pipes joined back to back, each far end a <see cref="Packet.Kiss.NinoTnc.Tests.ScriptedNinoTnc"/>: an air
/// frame written on one side is recorded with the fake clock's time, echoed if it was an ACKMODE frame, and delivered to the other side as
/// plain KISS data unless the drop rule loses it. Queries and mode writes stay with their own TNC.
/// </summary>
internal sealed class LoopbackNinoTncRelay : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly TimeProvider time;
    private readonly LoopbackNinoTncPipe[] pipes = [new(), new()];
    private readonly List<Written> written = [];
    private readonly int[] delivered = new int[2];
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LoopbackNinoTncRelay(TimeProvider time)
    {
        this.time = time;
        for (int side = 0; side < 2; side++)
        {
            int s = side;
            pipes[s].OnFrame = (_, frame, raw) => HandleAsync(s, frame, raw);
        }
    }

    /// <summary>The loopback pipe for one side: index 0 is side A, 1 is side B.</summary>
    public LoopbackNinoTncPipe PipeOf(int side) => pipes[side];

    public int PortOf(int side) => pipes[side].Port;

    /// <summary>Return true to lose an air frame written on <c>side</c> instead of delivering it. Frames lost are still recorded.</summary>
    public Func<int, KissFrame, bool>? Drop { get; set; }

    public bool HoldEchoes
    {
        get => pipes[0].HoldEchoes;
        set
        {
            pipes[0].HoldEchoes = value;
            pipes[1].HoldEchoes = value;
        }
    }

    public bool Silent
    {
        get => pipes[0].Silent;
        set
        {
            pipes[0].Silent = value;
            pipes[1].Silent = value;
        }
    }

    /// <summary>Release held echoes on both sides and let later echoes return at once. Returns how many were released per side.</summary>
    public async Task<int[]> ReleaseEchoesAsync()
    {
        LoopbackNinoTncPipe.Connection[] connections =
        [
            await pipes[0].ConnectionAsync(0).ConfigureAwait(false),
            await pipes[1].ConnectionAsync(0).ConfigureAwait(false),
        ];
        HoldEchoes = false;
        return [connections[0].Tnc.ReleaseEchoes(), connections[1].Tnc.ReleaseEchoes()];
    }

    /// <summary>How many air frames have been delivered to a side's client so far.</summary>
    public int DeliveredTo(int side)
    {
        lock (gate)
        {
            return delivered[side];
        }
    }

    /// <summary>A task that completes at the next air frame recorded or delivered. Take it before looking at the state it signals.</summary>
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

    /// <summary>Waits, on a signal the relay raises for every air frame, until <paramref name="condition"/> holds. The 30 s is a hang backstop.</summary>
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

            await signal.WaitAsync(cts.Token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (LoopbackNinoTncPipe pipe in pipes)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task HandleAsync(int side, KissFrame frame, byte[] raw)
    {
        byte[]? ax25;
        if (frame.Command == KissCommand.AckMode && frame.Payload.Length > 2)
        {
            ax25 = frame.Payload[2..];
        }
        else if (frame.Command == KissCommand.Data && frame.Port == 0)
        {
            ax25 = frame.Payload;
        }
        else
        {
            return Task.CompletedTask;
        }

        bool dropped = Drop?.Invoke(side, frame) ?? false;
        lock (gate)
        {
            written.Add(new Written(side, time.GetUtcNow(), frame, raw, dropped));
            Pulse();
        }

        if (dropped)
        {
            return Task.CompletedTask;
        }

        if (pipes[1 - side].TryConnection(0) is { } other)
        {
            other.Tnc.InjectData(ax25);
            lock (gate)
            {
                delivered[1 - side]++;
                Pulse();
            }
        }

        return Task.CompletedTask;
    }

    // Called with the gate held.
    private void Pulse()
    {
        TaskCompletionSource old = changed;
        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    internal sealed record Written(int Side, DateTimeOffset At, KissFrame Frame, byte[] Raw, bool Dropped)
    {
        public byte[] Ax25 => Frame.Command == KissCommand.AckMode ? Frame.Payload[2..] : Frame.Payload;
    }
}
