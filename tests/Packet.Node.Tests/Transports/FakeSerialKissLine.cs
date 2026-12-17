using System.Collections.Concurrent;
using Packet.Kiss.Serial;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// The driver's fake serial line for node-level serial-kiss tests: scripted blocking reads
/// (bytes, timeout, zero-read, or a throw) and recorded writes with a change signal.
/// </summary>
internal sealed class FakeSerialKissLine : ISerialPortIo
{
    private readonly BlockingCollection<ReadStep> steps = new();
    private readonly object gate = new();
    private readonly List<byte[]> writes = [];
    private readonly Action<byte[]>? onWrite;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;

    public FakeSerialKissLine(Action<byte[]>? onWrite = null)
    {
        this.onWrite = onWrite;
    }

    public string PortName => "FAKE-SERIAL";

    public IReadOnlyList<byte[]> Writes
    {
        get
        {
            lock (gate)
            {
                return [.. writes.Select(w => (byte[])w.Clone())];
            }
        }
    }

    public void FeedBytes(byte[] data)
    {
        if (Volatile.Read(ref disposed) == 0)
        {
            try
            {
                steps.Add(new ReadStep(Data: data));
            }
            catch (InvalidOperationException)
            {
                // The line was disposed while a frame was still on its way.
            }
        }
    }

    public void FeedTimeout() => steps.Add(new ReadStep(Timeout: true));

    public void FeedZeroRead() => steps.Add(new ReadStep(ZeroRead: true));

    public void FeedThrow(Exception ex) => steps.Add(new ReadStep(Throw: ex));

    public int Read(byte[] buffer, int offset, int count)
    {
        if (!steps.TryTake(out ReadStep? step, Timeout.Infinite))
        {
            throw new IOException("port closed");
        }

        if (step.Throw is not null)
        {
            throw step.Throw;
        }

        if (step.Timeout)
        {
            throw new TimeoutException();
        }

        if (step.ZeroRead || step.Data is null)
        {
            return 0;
        }

        int n = Math.Min(count, step.Data.Length);
        Array.Copy(step.Data, 0, buffer, offset, n);
        return n;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        byte[] bytes = buffer[offset..(offset + count)];
        TaskCompletionSource old;
        lock (gate)
        {
            writes.Add(bytes);
            old = changed;
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        old.TrySetResult();
        onWrite?.Invoke(bytes);
    }

    /// <summary>Waits on a signal raised for each write until <paramref name="condition"/> holds. The 30 s is a hang backstop.</summary>
    public async Task WaitForWriteAsync(Func<IReadOnlyList<byte[]>, bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            Task signal;
            lock (gate)
            {
                if (condition(Writes))
                {
                    return;
                }

                signal = changed.Task;
            }

            await signal.WaitAsync(cts.Token);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            steps.CompleteAdding();
        }
    }

    private sealed record ReadStep(byte[]? Data = null, bool Timeout = false, bool ZeroRead = false, Exception? Throw = null);
}
