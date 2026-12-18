using System.Net;
using System.Net.Sockets;
using Packet.Kiss;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A KISS TNC end on a real loopback socket: it accepts connections one after another, decodes what each client writes and tells the owner
/// about every frame. The test releases everything that happens, so nothing here waits on a clock.
/// </summary>
internal sealed class LoopbackTnc : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly object gate = new();
    private readonly List<TaskCompletionSource<Connection>> connections = [];
    private readonly CancellationTokenSource stop = new();
    private readonly Task acceptLoop;

    public LoopbackTnc()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    /// <summary>Called for each frame a client writes, on that connection's reader. Set before the first client connects.</summary>
    public Func<Connection, KissFrame, Task>? OnFrame { get; set; }

    /// <summary>The nth connection (0 is the first), once it has been accepted.</summary>
    public Task<Connection> ConnectionAsync(int index)
    {
        lock (gate)
        {
            while (connections.Count <= index)
            {
                connections.Add(new TaskCompletionSource<Connection>(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            return connections[index].Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        try
        {
            await acceptLoop;
        }
        catch (Exception)
        {
        }

        Task<Connection>[] all;
        lock (gate)
        {
            all = [.. connections.Where(c => c.Task.IsCompletedSuccessfully).Select(c => c.Task)];
        }

        foreach (Task<Connection> c in all)
        {
            await c.Result.DisposeAsync();
        }
    }

    private async Task AcceptLoopAsync()
    {
        int next = 0;
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            client.NoDelay = true;
            var connection = new Connection(this, client);
            TaskCompletionSource<Connection> slot;
            lock (gate)
            {
                while (connections.Count <= next)
                {
                    connections.Add(new TaskCompletionSource<Connection>(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                slot = connections[next++];
            }

            slot.TrySetResult(connection);
            connection.StartReading();
        }
    }

    internal sealed class Connection(LoopbackTnc owner, TcpClient client) : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly List<KissFrame> frames = [];
        private readonly NetworkStream stream = client.GetStream();
        private readonly SemaphoreSlim write = new(1, 1);
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? reader;

        public IReadOnlyList<KissFrame> Frames
        {
            get
            {
                lock (gate)
                {
                    return [.. frames];
                }
            }
        }

        /// <summary>True once the client has closed its end (or the connection was closed here).</summary>
        public bool Ended { get; private set; }

        public void StartReading() => reader = Task.Run(ReadLoopAsync);

        public async Task WriteAsync(byte[] bytes)
        {
            await write.WaitAsync();
            try
            {
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
            }
            finally
            {
                write.Release();
            }
        }

        /// <summary>Waits on a signal raised for each frame and each end until the condition holds. The 30 s is a hang backstop.</summary>
        public async Task WaitForAsync(Func<IReadOnlyList<KissFrame>, bool> condition)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                Task signal;
                lock (gate)
                {
                    if (condition(frames))
                    {
                        return;
                    }

                    signal = changed.Task;
                }

                await signal.WaitAsync(cts.Token);
            }
        }

        /// <summary>Ends the link from the TNC's side, as a TNC that goes away does.</summary>
        public void Close()
        {
            client.Close();
        }

        public async ValueTask DisposeAsync()
        {
            client.Close();
            if (reader is not null)
            {
                try
                {
                    await reader;
                }
                catch (Exception)
                {
                }
            }
        }

        private async Task ReadLoopAsync()
        {
            var decoder = new KissDecoder();
            var buf = new byte[1024];
            try
            {
                while (true)
                {
                    int n = await stream.ReadAsync(buf);
                    if (n == 0)
                    {
                        break;
                    }

                    foreach (KissFrame frame in decoder.Push(buf.AsSpan(0, n)))
                    {
                        lock (gate)
                        {
                            frames.Add(frame);
                        }

                        Signal();
                        if (owner.OnFrame is { } handler)
                        {
                            await handler(this, frame);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            Ended = true;
            Signal();
        }

        private void Signal()
        {
            TaskCompletionSource old;
            lock (gate)
            {
                old = changed;
                changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            old.TrySetResult();
        }
    }
}
