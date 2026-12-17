using System.Threading.Channels;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Kiss;

/// <summary>
/// A KISS TNC behind the modem host interface: <see cref="IPacketModem"/> over an <see cref="IAx25Transport"/> KISS driver
/// (<see cref="KissTcpClient"/> and the like). Plain mode: every datagram is one KISS data frame, written with the driver's
/// <see cref="IAx25Transport.SendAsync"/>, so framing and escaping are the driver's own.
/// </summary>
/// <remarks>
/// The capabilities are <see cref="ModemCapabilities.PlainModem"/>. <c>Send</c> ignores both addresses, <c>reportWanted</c> and the
/// priority (frames go out in call order, which keeps the bytes to the TNC identical to a driver used directly).
/// <see cref="Transmitted"/> is raised when the write completes, so it is approximate; with ACKMODE it follows the TNC's echo and a missed echo is a drop. Each address gets one
/// <see cref="LinkKnowledge.Configured"/> link state at its first send, raised from the writer just before that address's first write. Events are raised outside any lock a host call takes.
/// The shim does not own the driver and does not dispose it.
/// </remarks>
public sealed class KissPacketModem : IPacketModem, IModemLifetime, IAsyncDisposable
{
    private readonly IAx25Transport kiss;
    private readonly KissPacketModemOptions options;
    private readonly TimeProvider time;
    private readonly long startTimestamp;
    private readonly object gate = new();
    private readonly List<LinkAddress> sentTo = [];
    private readonly Channel<Pending> queue = Channel.CreateUnbounded<Pending>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource stop = new();
    private readonly Task writer;
    private readonly HashSet<Pending> waiting = [];
    private readonly HashSet<Task> outcomeTasks = [];
    private Task? pump;
    private string? callsign;
    private int nextBurst;
    private readonly object receiveLock = new();
    private bool receiving = true;
    private readonly object emitGate = new();
    private bool closed;
    private bool closedRaised;
    private Task? closeTask;
    private Action? closedHandlers;
    private Action<ReceivedEvent>? received;

    /// <summary>Makes a modem over a KISS driver. The driver stays the caller's to dispose.</summary>
    /// <exception cref="ArgumentException"><see cref="KissPacketModemOptions.AckMode"/> is set and the driver is not an <see cref="ITxCompletionTransport"/>.</exception>
    public KissPacketModem(IAx25Transport kiss, KissPacketModemOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(kiss);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        if (options.AckMode && kiss is not ITxCompletionTransport)
        {
            throw new ArgumentException("ACKMODE needs a KISS driver that is an ITxCompletionTransport.", nameof(kiss));
        }

        if (!double.IsFinite(options.RateBitsPerSecond) || options.RateBitsPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RateBitsPerSecond must be positive.");
        }

        if (options.DatagramRoom is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DatagramRoom must be 1 to 65535.");
        }

        if (options.AckTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "AckTimeout must be positive.");
        }

        this.kiss = kiss;
        this.options = options;
        this.time = time;
        startTimestamp = time.GetTimestamp();
        Capabilities = ModemCapabilities.PlainModem with { ExactTransmitted = options.AckMode };
        writer = Task.Run(WriteLoopAsync);
        if (options.AckMode)
        {
            // The drivers take ACKMODE echoes off the receive path, so it must run whether or not anyone subscribes to Received.
            pump = Task.Run(PumpAsync);
        }
    }

    // Outcome tasks still running, for the tests that check finished ones are not kept.
    internal int OutcomesInFlight
    {
        get
        {
            lock (gate)
            {
                return outcomeTasks.Count;
            }
        }
    }

    /// <inheritdoc />
    public bool IsClosed
    {
        get
        {
            lock (gate)
            {
                return closed;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>Raised once, after every datagram still waiting has been dropped with <see cref="DropReason.LinkClosed"/>; nothing follows it. The receive pump starts with the first subscriber.</remarks>
    public event Action? Closed
    {
        add
        {
            lock (gate)
            {
                closedHandlers += value;
                EnsurePump();
            }
        }
        remove
        {
            lock (gate)
            {
                closedHandlers -= value;
            }
        }
    }

    /// <inheritdoc />
    public ModemCapabilities Capabilities { get; }

    /// <inheritdoc />
    public double NowSeconds => time.GetElapsedTime(startTimestamp).TotalSeconds;

    /// <inheritdoc />
    /// <remarks>
    /// Without ACKMODE the receive pump starts with the first subscriber, so no frame arrives before a handler is there to see it. Under ACKMODE it starts at construction, because the drivers take
    /// the TNC's echoes off the receive path; a frame that arrives before anyone has subscribed is discarded. Under ACKMODE <see cref="Transmitted"/> and <see cref="Dropped"/> are raised on pool threads and
    /// may come in a different order from the echoes.
    /// </remarks>
    public event Action<ReceivedEvent>? Received
    {
        add
        {
            lock (gate)
            {
                received += value;
                EnsurePump();
            }
        }
        remove
        {
            lock (gate)
            {
                received -= value;
            }
        }
    }

    /// <inheritdoc />
    public event Action<TransmittedEvent>? Transmitted;

    /// <inheritdoc />
    public event Action<DroppedEvent>? Dropped;

    /// <inheritdoc />
    public event Action<LinkStateEvent>? LinkState;

#pragma warning disable CS0067 // A plain modem declares the interface's events and never raises these.
    /// <inheritdoc />
    public event Action<ReceivingEvent>? Receiving;

    /// <inheritdoc />
    public event Action<BurstFinishedEvent>? BurstFinished;

    /// <inheritdoc />
    public event Action<ChannelBusyEvent>? ChannelBusy;

    /// <inheritdoc />
    public event Action<PathReportEvent>? PathReport;

    /// <inheritdoc />
    public event Action<BurstNotDecodedEvent>? BurstNotDecoded;

    /// <inheritdoc />
    public event Action<CongestionEvent>? Congestion;

    /// <inheritdoc />
    public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported;
#pragma warning restore CS0067

    /// <inheritdoc />
    public IdentityResult SetIdentity(string callsign)
    {
        if (!IsValidCallsign(callsign))
        {
            return IdentityResult.Invalid;
        }

        lock (gate)
        {
            if (this.callsign is null)
            {
                this.callsign = callsign;
                return IdentityResult.Accepted;
            }

            return this.callsign == callsign ? IdentityResult.Accepted : IdentityResult.Different;
        }
    }

    /// <inheritdoc />
    public SendResult Send(ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, byte protocol, HostTag tag, bool reportWanted = false, SendPriority priority = SendPriority.Ordinary)
    {
        if (datagram.IsEmpty || datagram.Length > 65535)
        {
            throw new ArgumentException("A datagram is 1 to 65535 bytes.", nameof(datagram));
        }

        if (to.IsEmpty)
        {
            throw new ArgumentException("A datagram needs an address to go to.", nameof(to));
        }

        if (from.IsEmpty || from.IsEveryone)
        {
            throw new ArgumentException("A datagram needs one of the host's own addresses to be sent from.", nameof(from));
        }

        LinkStateEvent? first = null;
        lock (gate)
        {
            if (closed)
            {
                throw new InvalidOperationException("modem closed");
            }

            if (callsign is null)
            {
                return SendResult.NoIdentity;
            }

            if (datagram.Length > options.DatagramRoom)
            {
                return SendResult.TooLarge;
            }

            if (!to.IsEveryone)
            {
                // One station per key: a key-only address reaches the station first sent to by its full address.
                int known = sentTo.FindIndex(a => a.Key == to.Key);
                if (known < 0)
                {
                    sentTo.Add(to);
                    first = ConfiguredLinkState(to);
                }
                else
                {
                    to = sentTo[known];
                }
            }

            queue.Writer.TryWrite(new Pending(datagram.ToArray(), to, tag, first));
        }

        return SendResult.Accepted;
    }

    /// <inheritdoc />
    public int Cancel(HostTag tag) => 0;

    /// <inheritdoc />
    public int Cancel(LinkAddress address) => 0;

    /// <inheritdoc />
    public IReadOnlyList<LinkStateEvent> Snapshot()
    {
        lock (gate)
        {
            return [.. sentTo.Select(ConfiguredLinkState)];
        }
    }

    /// <summary>Closes the shim. Datagrams still waiting end in a <see cref="DropReason.LinkClosed"/> drop, then <see cref="Closed"/> is raised once. The driver is left open.</summary>
    public async ValueTask DisposeAsync()
    {
        await CloseAsync(fromPump: false).ConfigureAwait(false);
        Task? pumpTask;
        lock (gate)
        {
            pumpTask = pump;
        }

        if (pumpTask is not null)
        {
            await pumpTask.ConfigureAwait(false);
        }

        stop.Dispose();
    }

    private void EnsurePump()
    {
        // Called with the gate held.
        if (pump is null && !closed)
        {
            pump = Task.Run(PumpAsync);
        }
    }

    // Closing is one task for every cause (the receive stream ending or faulting, or the host disposing): shut the receive door, stop the driver calls,
    // end the receive pump, let the writer drop everything that waits, and only then raise Closed.
    private Task CloseAsync(bool fromPump)
    {
        // First of all: from here no frame is raised, so a frame cannot follow the drops that the cancel below starts.
        lock (receiveLock)
        {
            receiving = false;
        }

        lock (gate)
        {
            if (closeTask is null)
            {
                closed = true;
                queue.Writer.TryComplete();
                closeTask = Task.Run(() => RunCloseAsync(fromPump));
            }

            return closeTask;
        }
    }

    private async Task RunCloseAsync(bool fromPump)
    {
        await stop.CancelAsync().ConfigureAwait(false);
        Task? pumpTask;
        lock (gate)
        {
            pumpTask = pump;
        }

        if (!fromPump && pumpTask is not null)
        {
            await pumpTask.ConfigureAwait(false);
        }

        await writer.ConfigureAwait(false);
        Action? handlers;
        lock (gate)
        {
            handlers = closedHandlers;
        }

        lock (emitGate)
        {
            closedRaised = true;
            handlers?.Invoke();
        }
    }

    // Every event goes through here, so nothing follows Closed.
    private void Emit(Action raise)
    {
        lock (emitGate)
        {
            if (!closedRaised)
            {
                raise();
            }
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (Pending item in queue.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                if (item.FirstLinkState is { } configured)
                {
                    Emit(() => LinkState?.Invoke(configured));
                }

                if (options.AckMode)
                {
                    StartAckModeWrite(item);
                    continue;
                }

                try
                {
                    await kiss.SendAsync(item.Datagram, stop.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A failed write is the datagram's end; the link ending is reported by a later slice.
                    // During dispose a driver may turn the cancellation into any exception, so stop on that, not on the type.
                    Emit(() => Dropped?.Invoke(new DroppedEvent(item.Tag, DropReason.LinkClosed)));
                    if (stop.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                RaiseTransmitted(item);
            }
        }
        catch (OperationCanceledException)
        {
        }

        while (queue.Reader.TryRead(out Pending? left))
        {
            Emit(() => Dropped?.Invoke(new DroppedEvent(left.Tag, DropReason.LinkClosed)));
        }

        if (options.AckMode)
        {
            Pending[] unresolved;
            Task[] running;
            lock (gate)
            {
                unresolved = [.. waiting];
                running = [.. outcomeTasks];
            }

            foreach (Pending item in unresolved)
            {
                Resolve(item, DropReason.LinkClosed);
            }

            // An outcome that was already being raised on another thread ends before the writer does, so nothing follows a dispose.
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    // ACKMODE: the driver call is started in call order and not awaited here, so the next write does not wait for this echo.
    // The timeout timer is created before the call, on the injected clock, so it exists by the time the driver sees the frame.
    private void StartAckModeWrite(Pending item)
    {
        lock (gate)
        {
            waiting.Add(item);
        }

        var timerCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        Task timeout = Task.Delay(options.AckTimeout, time, timerCts.Token);
        Task echo;
        try
        {
            echo = ((ITxCompletionTransport)kiss).SendAwaitingCompletionAsync(item.Datagram, options.AckTimeout, stop.Token);
        }
        catch (Exception ex)
        {
            echo = Task.FromException(ex);
        }

        Task outcome = AwaitOutcomeAsync(item, echo, timeout, timerCts);
        lock (gate)
        {
            outcomeTasks.Add(outcome);
        }

        // Finished outcomes are not kept: each holds its datagram's bytes.
        _ = outcome.ContinueWith(
            t =>
            {
                lock (gate)
                {
                    outcomeTasks.Remove(t);
                }
            },
            TaskContinuationOptions.ExecuteSynchronously);
    }

    private async Task AwaitOutcomeAsync(Pending item, Task echo, Task timeout, CancellationTokenSource timerCts)
    {
        DropReason? drop;
        try
        {
            Task first = await Task.WhenAny(echo, timeout).ConfigureAwait(false);
            if (first == echo)
            {
                try
                {
                    await echo.ConfigureAwait(false);
                    drop = null;
                }
                catch (TimeoutException)
                {
                    drop = DropReason.Expired;
                }
                catch (Exception)
                {
                    drop = DropReason.LinkClosed;
                }
            }
            else
            {
                drop = stop.IsCancellationRequested ? DropReason.LinkClosed : DropReason.Expired;
                _ = echo.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            }
        }
        finally
        {
            await timerCts.CancelAsync().ConfigureAwait(false);
            timerCts.Dispose();
        }

        Resolve(item, drop);
    }

    // Exactly one outcome per datagram: the first caller wins. Removal and raising are one step under the emit lock,
    // so a close that finds nothing left to drop has also seen every outcome raised.
    private void Resolve(Pending item, DropReason? drop)
    {
        lock (emitGate)
        {
            lock (gate)
            {
                if (!waiting.Remove(item))
                {
                    return;
                }
            }

            if (drop is null)
            {
                RaiseTransmitted(item);
            }
            else
            {
                Emit(() => Dropped?.Invoke(new DroppedEvent(item.Tag, drop.Value)));
            }
        }
    }

    private void RaiseTransmitted(Pending item)
    {
        int burst = Interlocked.Increment(ref nextBurst) - 1 & 0x0F;
        var raised = new TransmittedEvent(
            item.Tag,
            item.To,
            burst,
            0,
            options.RateBitsPerSecond,
            item.Datagram.Length * 8.0 / options.RateBitsPerSecond,
            NowSeconds,
            0,
            0);
        Emit(() => Transmitted?.Invoke(raised));
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (Ax25InboundFrame frame in kiss.ReceiveAsync(stop.Token).ConfigureAwait(false))
            {
                Action<ReceivedEvent>? handlers;
                lock (gate)
                {
                    handlers = closed ? null : received;
                }

                // Raised under a lock of its own (no host call takes it), with the flag checked under it, so dispose can close the door.
                lock (receiveLock)
                {
                    if (receiving)
                    {
                        if (handlers is not null)
                        {
                            var raised = new ReceivedEvent(
                                frame.Ax25,
                                From: null,
                                Protocol: LinkProtocol.Ax25Frame,
                                Addressing: Addressing.Unknown,
                                For: null,
                                QualityDb: null);
                            Emit(() => handlers(raised));
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // A faulted receive stream ends the link, like one that simply ends.
        }

        // The receive stream ended or faulted, or this modem was closed: the link is over.
        _ = CloseAsync(fromPump: true);
    }

    private LinkStateEvent ConfiguredLinkState(LinkAddress address) => new(
        Address: address,
        Located: true,
        Format: 0,
        RateBitsPerSecond: options.RateBitsPerSecond,
        RecommendedRateBitsPerSecond: null,
        DatagramRoom: options.DatagramRoom,
        Knowledge: LinkKnowledge.Configured,
        AgeSeconds: 0,
        Gone: false,
        BurstRoom: options.DatagramRoom,
        ReplyWaitTypicalSeconds: null,
        ReplyWaitUpperSeconds: null,
        PathState: null);

    private static bool IsValidCallsign(string? callsign)
    {
        if (string.IsNullOrEmpty(callsign) || callsign.Length > 16)
        {
            return false;
        }

        foreach (char c in callsign)
        {
            if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '/' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class Pending(byte[] datagram, LinkAddress to, HostTag tag, LinkStateEvent? firstLinkState)
    {
        public byte[] Datagram { get; } = datagram;

        public LinkAddress To { get; } = to;

        public HostTag Tag { get; } = tag;

        public LinkStateEvent? FirstLinkState { get; } = firstLinkState;
    }
}
