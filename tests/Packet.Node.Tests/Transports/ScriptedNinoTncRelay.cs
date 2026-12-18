using Microsoft.Extensions.Time.Testing;
using Packet.Kiss;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// Two scripted NinoTNCs joined back to back: an air frame written on one side is recorded with the fake clock's time and
/// delivered to the other side as plain KISS data, unless the drop rule loses it. Queries and mode writes stay with the TNC.
/// </summary>
internal sealed class ScriptedNinoTncRelay : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly FakeTimeProvider time;
    private readonly ScriptedNinoTncLine[] lines = [new(), new()];
    private readonly List<Written> written = [];
    private readonly int[] delivered = new int[2];
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ScriptedNinoTncRelay(FakeTimeProvider time)
    {
        this.time = time;
        for (int side = 0; side < 2; side++)
        {
            int s = side;
            lines[s].FrameWritten += (frame, raw) => Handle(s, frame, raw);
        }
    }

    /// <summary>The scripted serial line for one side: index 0 is side A, 1 is side B.</summary>
    public ScriptedNinoTncLine LineOf(int side) => lines[side];

    /// <summary>Return true to lose an air frame written on <c>side</c> instead of delivering it. Frames lost are still recorded.</summary>
    public Func<int, KissFrame, bool>? Drop { get; set; }

    public bool HoldEchoes
    {
        get => lines[0].HoldEchoes;
        set
        {
            lines[0].HoldEchoes = value;
            lines[1].HoldEchoes = value;
        }
    }

    /// <summary>Release held echoes and let later echoes return at once. Returns how many were released per side.</summary>
    public int[] ReleaseEchoes()
    {
        HoldEchoes = false;
        return [lines[0].ReleaseEchoes(), lines[1].ReleaseEchoes()];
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

            await signal.WaitAsync(cts.Token);
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (ScriptedNinoTncLine line in lines)
        {
            line.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private void Handle(int side, KissFrame frame, byte[] raw)
    {
        byte[] ax25;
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
            return;
        }

        bool dropped = Drop?.Invoke(side, frame) ?? false;
        lock (gate)
        {
            written.Add(new Written(side, time.GetUtcNow(), frame, raw, dropped));
            TaskCompletionSource old = changed;
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            old.TrySetResult();
        }

        if (!dropped)
        {
            lines[1 - side].FeedBytes(KissEncoder.Encode(0, KissCommand.Data, ax25));
            lock (gate)
            {
                delivered[1 - side]++;
                TaskCompletionSource old = changed;
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                old.TrySetResult();
            }
        }
    }

    internal sealed record Written(int Side, DateTimeOffset At, KissFrame Frame, byte[] Raw, bool Dropped)
    {
        public byte[] Ax25 => Frame.Command == KissCommand.AckMode ? Frame.Payload[2..] : Frame.Payload;
    }
}
