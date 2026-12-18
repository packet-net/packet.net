using System.Net;
using System.Net.Sockets;
using Packet.Kiss;
using Packet.Kiss.NinoTnc.Tests;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A loopback TCP pipe standing in for a head-end's raw NinoTNC bridge: every accepted connection gets its own
/// <see cref="ScriptedNinoTnc"/> from the driver tests on the far end, bridged byte-for-byte to the socket. Tests inspect the
/// scripted TNC per connection (frames, mode, injected replies) and can drop the pipe from the head-end side.
/// </summary>
internal sealed class LoopbackNinoTncPipe : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly List<TaskCompletionSource<Connection>> waiters = [];
    private readonly List<Connection> connections = [];
    private readonly Task acceptLoop;

    public LoopbackNinoTncPipe()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    /// <summary>Called for every KISS frame a client writes, in order, with its canonical encoded bytes. Set before the first client connects.</summary>
    public Func<Connection, KissFrame, byte[], Task>? OnFrame { get; set; }

    /// <summary>ACKMODE echoes are kept back on every connection until <see cref="ReleaseEchoes"/> (also applies to later connections).</summary>
    public bool HoldEchoes
    {
        get
        {
            lock (gate)
            {
                return holdEchoes;
            }
        }
        set
        {
            lock (gate)
            {
                holdEchoes = value;
                foreach (Connection connection in connections)
                {
                    connection.Tnc.HoldEchoes = value;
                }
            }
        }
    }

    /// <summary>The TNC never echoes ACKMODE frames on any connection.</summary>
    public bool Silent
    {
        get
        {
            lock (gate)
            {
                return silent;
            }
        }
        set
        {
            lock (gate)
            {
                silent = value;
                foreach (Connection connection in connections)
                {
                    connection.Tnc.Silent = value;
                }
            }
        }
    }

    private bool holdEchoes;
    private bool silent;

    /// <summary>The nth connection (0 is the first), once it has been accepted. The 30 s is a hang backstop.</summary>
    public Task<Connection> ConnectionAsync(int index)
    {
        lock (gate)
        {
            while (waiters.Count <= index)
            {
                waiters.Add(new TaskCompletionSource<Connection>(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            if (index < connections.Count)
            {
                return Task.FromResult(connections[index]);
            }

            return waiters[index].Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    public int ConnectionCount
    {
        get
        {
            lock (gate)
            {
                return connections.Count;
            }
        }
    }

    /// <summary>The nth connection already accepted, or null when it has not arrived yet.</summary>
    public Connection? TryConnection(int index)
    {
        lock (gate)
        {
            return index < connections.Count ? connections[index] : null;
        }
    }

    /// <summary>Completes once at least <paramref name="count"/> connections have been accepted.</summary>
    public async Task WaitForConnectionsAsync(int count)
    {
        for (int i = 0; i < count; i++)
        {
            _ = await ConnectionAsync(i).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        listener.Stop();
        try
        {
            await acceptLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        Connection[] all;
        lock (gate)
        {
            all = [.. connections];
        }

        foreach (Connection connection in all)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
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
                client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            client.NoDelay = true;
            var connection = new Connection(this, client);
            connection.Tnc.HoldEchoes = HoldEchoes;
            connection.Tnc.Silent = Silent;
            TaskCompletionSource<Connection> slot;
            lock (gate)
            {
                while (waiters.Count <= next)
                {
                    waiters.Add(new TaskCompletionSource<Connection>(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                connections.Add(connection);
                slot = waiters[next++];
            }

            slot.TrySetResult(connection);
            connection.Start();
        }
    }

    internal sealed class Connection : IAsyncDisposable
    {
        private readonly LoopbackNinoTncPipe owner;
        private readonly TcpClient client;
        private readonly NetworkStream stream;
        private readonly KissDecoder decoder = new();
        private readonly CancellationTokenSource stop = new();
        private Task? reader;
        private Task? writer;
        private int closed;

        public Connection(LoopbackNinoTncPipe owner, TcpClient client)
        {
            this.owner = owner;
            this.client = client;
            stream = client.GetStream();
            Tnc = new ScriptedNinoTnc();
        }

        public ScriptedNinoTnc Tnc { get; }

        public IReadOnlyList<KissFrame> Frames => Tnc.Frames;

        public bool Ended { get; private set; }

        public Task WaitForFramesAsync(int count) => Tnc.WaitForFramesAsync(count);

        public void Start()
        {
            reader = Task.Run(ReadSocketAsync);
            writer = Task.Factory.StartNew(
                WriteSocketLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        /// <summary>Ends the pipe from the head-end side, as a head-end that goes away does.</summary>
        public void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
            {
                return;
            }

            try
            {
                client.Close();
            }
            catch (Exception)
            {
            }

            try
            {
                Tnc.Dispose();
            }
            catch (Exception)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            Close();
            if (reader is not null)
            {
                try
                {
                    await reader.ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            if (writer is not null)
            {
                try
                {
                    await writer.ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            await stop.CancelAsync().ConfigureAwait(false);
            stop.Dispose();
        }

        private async Task ReadSocketAsync()
        {
            byte[] buffer = new byte[4096];
            try
            {
                while (true)
                {
                    int n = await stream.ReadAsync(buffer, stop.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    // The scripted TNC decodes and reacts to the write first (mode, echoes, query replies), then the owner observes the decoded frames.
                    Tnc.Write(buffer, 0, n);
                    foreach (KissFrame frame in decoder.Push(buffer.AsSpan(0, n)))
                    {
                        byte[] raw = KissEncoder.Encode(frame.Port, frame.Command, frame.Payload);
                        if (owner.OnFrame is { } handler)
                        {
                            await handler(this, frame, raw).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            Ended = true;
            try
            {
                client.Close();
            }
            catch (Exception)
            {
            }

            try
            {
                Tnc.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private void WriteSocketLoop()
        {
            byte[] buffer = new byte[4096];
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    int n = Tnc.Read(buffer, 0, buffer.Length);
                    if (n <= 0)
                    {
                        continue;
                    }

                    stream.Write(buffer, 0, n);
                    stream.Flush();
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
