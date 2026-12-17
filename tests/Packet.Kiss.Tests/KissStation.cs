using Packet.Core;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.ModemHost;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Kiss;

namespace Packet.Kiss.Tests;

/// <summary>One AX.25 station over a KISS TNC: the listener straight on the KISS driver (today's path), or over the shim and the modem-neutral transport.</summary>
internal sealed class KissStation : IAsyncDisposable
{
    private readonly KissTcpClient client;
    private readonly OneAtATimeAckModeTransport? pacing;
    private readonly KissPacketModem? modem;
    private readonly ModemFramePort? port;
    private readonly ModemAx25Transport? transport;

    private KissStation(Callsign call, Stream stream, FakeTimeProvider time, KissPacketModemOptions? shim, bool pace, bool restartT1)
    {
        Call = call;
        client = new KissTcpClient(stream, null, time);
        IAx25Transport stack;
        if (shim is not null)
        {
            modem = new KissPacketModem(client, shim, time);
            modem.SetIdentity(call.ToString());
            port = ModemFramePort.Attach(modem);
            port.SetIdentity(call.ToString());
            transport = new ModemAx25Transport(port, modem, time);
            stack = transport.ForStack();
        }
        else if (pace)
        {
            pacing = new OneAtATimeAckModeTransport(client);
            stack = pacing;
        }
        else
        {
            stack = client;
        }

        Stack = stack;
        Listener = new Ax25Listener(stack, new Ax25ListenerOptions { MyCall = call, T1V = TimeSpan.FromSeconds(3), RestartT1OnTxComplete = restartT1 }, time);
    }

    public Callsign Call { get; }

    public Ax25Listener Listener { get; }

    /// <summary>What the listener was handed.</summary>
    public IAx25Transport Stack { get; }

    public KissPacketModem? Modem => modem;

    public ModemAx25Transport? Transport => transport;

    public static KissStation OnDriver(Callsign call, Stream stream, FakeTimeProvider time, bool restartT1 = false)
        => new(call, stream, time, shim: null, pace: false, restartT1);

    /// <summary>The listener on a driver that sends every frame in ACKMODE, one at a time, as the node's pacing wrapper does.</summary>
    public static KissStation OnPacedDriver(Callsign call, Stream stream, FakeTimeProvider time, bool restartT1 = false)
        => new(call, stream, time, shim: null, pace: true, restartT1);

    public static KissStation OnShim(Callsign call, Stream stream, FakeTimeProvider time, KissPacketModemOptions options, bool restartT1 = false)
        => new(call, stream, time, options, pace: false, restartT1);

    public async ValueTask DisposeAsync()
    {
        await Listener.DisposeAsync();
        if (transport is not null)
        {
            await transport.DisposeAsync();
        }

        port?.Dispose();
        if (modem is not null)
        {
            await modem.DisposeAsync();
        }

        if (pacing is not null)
        {
            await pacing.DisposeAsync();
        }

        await client.DisposeAsync();
    }

    /// <summary>
    /// A copy of the rule the node's pacing wrapper keeps: every frame goes in ACKMODE, one at a time, and the next waits for the echo (or a timeout).
    /// </summary>
    private sealed class OneAtATimeAckModeTransport : ITxCompletionTransport
    {
        private readonly KissTcpClient inner;
        private readonly System.Threading.Channels.Channel<(byte[] Frame, TaskCompletionSource<TxCompletion>? Receipt)> queue =
            System.Threading.Channels.Channel.CreateUnbounded<(byte[], TaskCompletionSource<TxCompletion>?)>(new() { SingleReader = true });
        private readonly CancellationTokenSource stop = new();
        private readonly Task pump;

        public OneAtATimeAckModeTransport(KissTcpClient inner)
        {
            this.inner = inner;
            pump = Task.Run(PumpAsync);
        }

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            queue.Writer.TryWrite((ax25.ToArray(), null));
            return Task.CompletedTask;
        }

        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            var receipt = new TaskCompletionSource<TxCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Writer.TryWrite((ax25.ToArray(), receipt));
            return receipt.Task;
        }

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default)
            => ((IAx25Transport)inner).ReceiveAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            queue.Writer.TryComplete();
            await stop.CancelAsync();
            try
            {
                await pump;
            }
            catch (OperationCanceledException)
            {
            }

            stop.Dispose();
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (var (frame, receipt) in queue.Reader.ReadAllAsync(stop.Token))
                {
                    try
                    {
                        TxCompletion done = await inner.SendAwaitingCompletionAsync(frame, TimeSpan.FromSeconds(5), stop.Token);
                        receipt?.TrySetResult(done);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        receipt?.TrySetCanceled();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        receipt?.TrySetException(ex);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
