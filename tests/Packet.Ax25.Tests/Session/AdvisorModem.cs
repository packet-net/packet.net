using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Packet.Ax25.Transport;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// In-memory transport with the optional <see cref="ILinkAdvisor"/> and
/// <see cref="ITxCompletionTransport"/> facets, driven entirely by the test. Busy is a level the
/// test sets; a burst is injected as frames followed by a marker that raises
/// <see cref="ILinkAdvisor.BurstFinished"/> on the enumerating thread once the consumer has come
/// back for the next item, as the facet's contract requires. Sends are recorded synchronously, and
/// each confirmed-TX send stays pending until the test completes or faults it (or
/// <see cref="AutoComplete"/> is on).
/// </summary>
internal sealed class AdvisorModem : ITxCompletionTransport, ILinkAdvisor
{
    private readonly record struct Item(Ax25InboundFrame? Frame, LinkBurstFinished? Burst);

    private readonly Channel<Item> rx = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    private int burstsHandled;
    private volatile bool busy;
    private readonly object gate = new();
    private readonly List<TaskCompletionSource<TxCompletion>> pending = new();

    /// <summary>Frames handed to the transport, by either send path, in order.</summary>
    public ObservableList<ReadOnlyMemory<byte>> SentFrames { get; } = new();

    /// <summary>When true (default) confirmed-TX sends complete at once.</summary>
    public bool AutoComplete { get; set; } = true;

    /// <summary>Bursts whose <see cref="BurstFinished"/> handlers have returned.</summary>
    public int BurstsHandled => Volatile.Read(ref burstsHandled);

    /// <inheritdoc/>
    public bool Busy => busy;

    /// <inheritdoc/>
    public event Action? BusyChanged;

    /// <inheritdoc/>
    public event Action<LinkBurstFinished>? BurstFinished;

    /// <inheritdoc/>
    public event Action<LinkAdvice>? AdviceChanged;

    /// <inheritdoc/>
    public LinkAdvice? AdviceFor(string peer) => null;

    /// <summary>Raise <see cref="AdviceChanged"/> (for tests of the contract).</summary>
    public void RaiseAdvice(LinkAdvice advice) => AdviceChanged?.Invoke(advice);

    /// <summary>Set the busy level and raise <see cref="BusyChanged"/>.</summary>
    public void SetBusy(bool value)
    {
        busy = value;
        BusyChanged?.Invoke();
    }

    /// <summary>Push one inbound frame with no burst marker.</summary>
    public void Inject(Ax25Frame frame)
        => rx.Writer.TryWrite(new Item(new Ax25InboundFrame(frame.ToBytes().ToArray(), 0, DateTimeOffset.UtcNow), null));

    /// <summary>Push a burst: the frames, then its finished marker.</summary>
    public void InjectBurst(IEnumerable<Ax25Frame> frames, bool decoded = true, string? from = null)
    {
        foreach (var f in frames)
        {
            Inject(f);
        }
        rx.Writer.TryWrite(new Item(null, new LinkBurstFinished(from, decoded)));
    }

    /// <summary>Push a burst marker with no frames (for example a burst that failed to decode).</summary>
    public void InjectBurstMarker(bool decoded = false, string? from = null)
        => rx.Writer.TryWrite(new Item(null, new LinkBurstFinished(from, decoded)));

    /// <inheritdoc/>
    public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
    {
        SentFrames.Add(ax25.ToArray());
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await rx.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (rx.Reader.TryRead(out var item))
            {
                if (item.Frame is { } frame)
                {
                    yield return frame;
                }
                else if (item.Burst is { } burst)
                {
                    BurstFinished?.Invoke(burst);
                    Interlocked.Increment(ref burstsHandled);
                }
            }
        }
    }

    /// <inheritdoc/>
    public Task<TxCompletion> SendAwaitingCompletionAsync(
        ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        SentFrames.Add(ax25.ToArray());
        lock (gate)
        {
            Timeouts.Add(timeout);
        }
        if (AutoComplete)
        {
            return Task.FromResult(new TxCompletion(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        }
        // Continuations run inline on the thread that completes or faults the send, so a test that
        // calls CompleteOldest or FaultOldest sees the listener's reaction before the call returns.
        var tcs = new TaskCompletionSource<TxCompletion>(TaskCreationOptions.None);
        lock (gate)
        {
            pending.Add(tcs);
        }
        return tcs.Task;
    }

    /// <summary>The timeout each confirmed-TX send was given, in order.</summary>
    public List<TimeSpan?> Timeouts { get; } = new();

    /// <summary>Cancel the oldest pending confirmed-TX send, as a transport does on shutdown.</summary>
    public void CancelOldest() => Take()?.TrySetCanceled();

    /// <summary>Number of confirmed-TX sends not yet completed or faulted.</summary>
    public int PendingCount
    {
        get { lock (gate)
            {
                return pending.Count(p => !p.Task.IsCompleted);
            }
        }
    }

    /// <summary>Complete the oldest pending confirmed-TX send: the frame has left.</summary>
    public void CompleteOldest() => Take()?.TrySetResult(new TxCompletion(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    /// <summary>Fault the oldest pending confirmed-TX send: the frame will not go.</summary>
    public void FaultOldest() => Take()?.TrySetException(new InvalidOperationException("send refused"));

    private TaskCompletionSource<TxCompletion>? Take()
    {
        lock (gate)
        {
            var tcs = pending.FirstOrDefault(p => !p.Task.IsCompleted);
            return tcs;
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Logger that keeps formatted messages for assertions.</summary>
internal sealed class CapturingLogger : ILogger
{
    private readonly List<string> lines = new();

    public IReadOnlyList<string> Lines
    {
        get { lock (lines)
            {
                return lines.ToList();
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (lines)
        {
            lines.Add(formatter(state, exception));
        }
    }
}
