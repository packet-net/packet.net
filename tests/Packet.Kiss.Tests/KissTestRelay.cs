using System.IO.Pipelines;
using Microsoft.Extensions.Time.Testing;
using Packet.Kiss;

namespace Packet.Kiss.Tests;

/// <summary>
/// Two KISS TNC ends joined back to back: what a client writes on one side is decoded, recorded with the fake clock's time, echoed if it was an
/// ACKMODE frame (when asked to) and delivered to the other side as a plain data frame. A drop rule can lose a frame on the way.
/// </summary>
#pragma warning disable CA1001 // Stopped explicitly by StopAsync.
internal sealed class KissTestRelay
{
    private readonly object gate = new();
    private readonly FakeTimeProvider time;
    private readonly List<Written> written = [];
    private readonly List<(int Side, byte[] Bytes)> heldEchoes = [];
    private readonly Pipe[] toTnc = [new Pipe(), new Pipe()];
    private readonly Pipe[] fromTnc = [new Pipe(), new Pipe()];
    private readonly Stream[] tncRead = new Stream[2];
    private readonly Stream[] tncWrite = new Stream[2];
    private readonly CancellationTokenSource stop = new();
    private readonly Task[] pumps = new Task[2];
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public KissTestRelay(FakeTimeProvider time, bool echoAckMode = true)
    {
        this.time = time;
        EchoAckMode = echoAckMode;
        for (int side = 0; side < 2; side++)
        {
            Clients[side] = new DuplexStream(fromTnc[side].Reader.AsStream(), toTnc[side].Writer.AsStream());
            tncRead[side] = toTnc[side].Reader.AsStream();
            tncWrite[side] = fromTnc[side].Writer.AsStream();
        }

        for (int side = 0; side < 2; side++)
        {
            int s = side;
            pumps[s] = Task.Run(() => PumpAsync(s));
        }
    }

    /// <summary>The streams the two clients are made over: index 0 is side A, 1 is side B.</summary>
    public Stream[] Clients { get; } = new Stream[2];

    public bool EchoAckMode { get; set; }

    /// <summary>Hold each ACKMODE echo until <see cref="ReleaseEchoes"/>, so a frame's echo arrives later than its write.</summary>
    public bool HoldEchoes { get; set; }

    /// <summary>Sends every held echo to the side that wrote the frame, and says how many each side was sent.</summary>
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
            await WriteAsync(side, bytes);
            counts[side]++;
        }

        return counts;
    }

    /// <summary>Ends the KISS stream the client on <paramref name="side"/> reads from, as a TNC link that goes away does.</summary>
    public async Task EndStreamAsync(int side)
    {
        await fromTnc[side].Writer.CompleteAsync();
    }

    /// <summary>Return true to lose a frame written on <c>side</c> instead of delivering it. Frames lost are still recorded.</summary>
    public Func<int, KissFrame, bool>? Drop { get; set; }

    public IReadOnlyList<Written> WrittenBy(int side)
    {
        lock (gate)
        {
            return [.. written.Where(w => w.Side == side)];
        }
    }

    /// <summary>Waits, on a signal the relay raises for every frame, until <paramref name="condition"/> holds.</summary>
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

    public async Task StopAsync()
    {
        await stop.CancelAsync();
        foreach (Task p in pumps)
        {
            try
            {
                await p;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task PumpAsync(int side)
    {
        var decoder = new KissDecoder();
        var buf = new byte[1024];
        try
        {
            while (true)
            {
                int n = await tncRead[side].ReadAsync(buf, stop.Token);
                if (n == 0)
                {
                    return;
                }

                foreach (KissFrame frame in decoder.Push(buf.AsSpan(0, n)))
                {
                    await HandleAsync(side, frame);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleAsync(int side, KissFrame frame)
    {
        bool dropped = Drop?.Invoke(side, frame) ?? false;
        lock (gate)
        {
            written.Add(new Written(side, time.GetUtcNow(), frame, dropped));
            var old = changed;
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
                    await WriteAsync(side, echo);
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
            await WriteAsync(1 - side, KissEncoder.Encode(0, KissCommand.Data, ax25));
        }
    }

    private async Task WriteAsync(int side, byte[] bytes)
    {
        await tncWrite[side].WriteAsync(bytes, stop.Token);
        await tncWrite[side].FlushAsync(stop.Token);
    }

    internal sealed record Written(int Side, DateTimeOffset At, KissFrame Frame, bool Dropped)
    {
        public byte[] Ax25 => Frame.Command == KissCommand.AckMode ? Frame.Payload[2..] : Frame.Payload;
    }
}
