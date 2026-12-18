using Microsoft.Extensions.Time.Testing;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A <see cref="FakeTimeProvider"/> wrapper that signals when a timer of a given due time is created, so a test can wait for the
/// product to register its timer and only then advance the clock. No fixed real-time attempt counts: a slow healthy run waits on
/// the timer creation itself, with the caller's hang backstop as the only bound.
/// </summary>
internal sealed class SignallingTestClock : TimeProvider
{
    private readonly FakeTimeProvider inner = new();
    private readonly object gate = new();
    private readonly Dictionary<TimeSpan, int> pending = [];
    private readonly Dictionary<TimeSpan, int> createdCounts = [];
    private readonly Dictionary<TimeSpan, Queue<TaskCompletionSource>> waiters = [];
    private readonly Dictionary<TimeSpan, List<CountWaiter>> countWaiters = [];

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ITimer timer = inner.CreateTimer(callback, state, dueTime, period);
        if (dueTime > TimeSpan.Zero)
        {
            RecordCreation(dueTime);
            Signal(dueTime);
        }

        return timer;
    }

    public void Advance(TimeSpan delta) => inner.Advance(delta);

    /// <summary>How many timers with <paramref name="dueTime"/> have been created so far.</summary>
    public int CreatedCount(TimeSpan dueTime)
    {
        lock (gate)
        {
            return createdCounts.TryGetValue(dueTime, out int count) ? count : 0;
        }
    }

    /// <summary>
    /// Completes once at least <paramref name="count"/> timers with <paramref name="dueTime"/> have been created.
    /// Unlike <see cref="WaitForTimerAsync"/> this ignores any pre-existing timer on the same cadence, so a caller
    /// can take <see cref="CreatedCount"/> before an action and wait for the timer that action creates.
    /// </summary>
    public Task WaitForCreationCountAsync(TimeSpan dueTime, int count)
    {
        lock (gate)
        {
            if ((createdCounts.TryGetValue(dueTime, out int created) ? created : 0) >= count)
            {
                return Task.CompletedTask;
            }

            if (!countWaiters.TryGetValue(dueTime, out List<CountWaiter>? list))
            {
                list = [];
                countWaiters[dueTime] = list;
            }

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            list.Add(new CountWaiter(count, waiter));
            return waiter.Task;
        }
    }

    /// <summary>Completes when a timer with <paramref name="dueTime"/> has been created (or at once if one was created before the call).</summary>
    public Task WaitForTimerAsync(TimeSpan dueTime)
    {
        lock (gate)
        {
            if (pending.TryGetValue(dueTime, out int count) && count > 0)
            {
                pending[dueTime] = count - 1;
                return Task.CompletedTask;
            }

            if (!waiters.TryGetValue(dueTime, out Queue<TaskCompletionSource>? queue))
            {
                queue = new Queue<TaskCompletionSource>();
                waiters[dueTime] = queue;
            }

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Enqueue(waiter);
            return waiter.Task;
        }
    }

    private void RecordCreation(TimeSpan dueTime)
    {
        lock (gate)
        {
            int count = (createdCounts.TryGetValue(dueTime, out int existing) ? existing : 0) + 1;
            createdCounts[dueTime] = count;
            if (countWaiters.TryGetValue(dueTime, out List<CountWaiter>? list) && list.Count > 0)
            {
                list.RemoveAll(waiter =>
                {
                    if (waiter.Target > count)
                    {
                        return false;
                    }

                    waiter.Completion.TrySetResult();
                    return true;
                });
            }
        }
    }

    private void Signal(TimeSpan dueTime)
    {
        lock (gate)
        {
            if (waiters.TryGetValue(dueTime, out Queue<TaskCompletionSource>? queue) && queue.Count > 0)
            {
                queue.Dequeue().TrySetResult();
                return;
            }

            pending[dueTime] = (pending.TryGetValue(dueTime, out int count) ? count : 0) + 1;
        }
    }

    private sealed record CountWaiter(int Target, TaskCompletionSource Completion);
}
