namespace Packet.Ax25.Session;

/// <summary>
/// <see cref="ITimerScheduler"/> backed by a <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// <para>
/// Pass <see cref="TimeProvider.System"/> for production - timers fire off
/// real wall-clock time. Pass a <c>FakeTimeProvider</c> (from
/// <c>Microsoft.Extensions.TimeProvider.Testing</c>) for tests - virtual
/// time advances only when the test harness calls <c>Advance</c>, making
/// timer-expiry transitions deterministic without sleeping.
/// </para>
/// <para>
/// One implementation covers both cases - the <see cref="TimeProvider"/>
/// abstraction handles the real-vs-fake distinction without us needing
/// parallel schedulers.
/// </para>
/// </remarks>
public sealed class SystemTimerScheduler : ITimerScheduler, IDisposable
{
    private readonly TimeProvider time;
    private readonly object gate = new();

    // One entry per armed name. A running entry owns an ITimer and an absolute deadline
    // (on TimeProvider's clock, so it ticks correctly under FakeTimeProvider too). A frozen
    // entry, one armed or running while its name is held, has no ITimer and keeps its
    // remaining time instead.
    private sealed class Entry
    {
        public ITimer? Timer;
        public DateTimeOffset Deadline;
        public TimeSpan Frozen;
        public required Action OnExpiry;
        public long Generation;
    }

    private readonly Dictionary<string, Entry> timers = new(StringComparer.Ordinal);

    // Names currently held (see SetHeld). A hold belongs to the name, not to an armed entry.
    private readonly HashSet<string> held = new(StringComparer.Ordinal);

    // Monotonic arming counter, guarded by `gate`. Each armed timer captures its
    // own generation in its callback closure so a callback that was already in
    // flight when its timer was cancelled and the name re-armed can recognise that
    // the entry under that name is no longer its own, and stay silent.
    private long generationCursor;

    /// <summary>
    /// Create a scheduler. <paramref name="time"/> controls how durations are
    /// interpreted - pass <see cref="TimeProvider.System"/> for production,
    /// a fake for tests.
    /// </summary>
    public SystemTimerScheduler(TimeProvider time)
    {
        this.time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <inheritdoc/>
    public void Arm(string name, TimeSpan duration, Action onExpiry)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(onExpiry);

        lock (gate)
        {
            ArmLocked(name, duration, onExpiry);
        }
    }

    /// <inheritdoc/>
    public void Cancel(string name)
    {
        lock (gate)
        {
            if (timers.TryGetValue(name, out var entry))
            {
                entry.Timer?.Dispose();
                timers.Remove(name);
            }
        }
    }

    /// <inheritdoc/>
    public bool IsRunning(string name)
    {
        lock (gate)
        {
            return timers.ContainsKey(name);
        }
    }

    /// <inheritdoc/>
    public bool RearmIfRunning(string name, TimeSpan duration)
    {
        lock (gate)
        {
            if (!timers.TryGetValue(name, out var entry))
            {
                return false;
            }
            ArmLocked(name, duration, entry.OnExpiry);
            return true;
        }
    }

    /// <inheritdoc/>
    public bool ExpireNow(string name)
    {
        Action onExpiry;
        lock (gate)
        {
            if (!timers.Remove(name, out var entry))
            {
                return false;
            }
            entry.Timer?.Dispose();
            onExpiry = entry.OnExpiry;
        }
        onExpiry();
        return true;
    }

    /// <inheritdoc/>
    public TimeSpan TimeRemaining(string name)
    {
        lock (gate)
        {
            if (!timers.TryGetValue(name, out var entry))
            {
                return TimeSpan.Zero;
            }

            return RemainingLocked(entry, time.GetUtcNow());
        }
    }

    /// <inheritdoc/>
    public void SetHeld(string name, bool held)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (gate)
        {
            if (held)
            {
                if (!this.held.Add(name))
                {
                    return;
                }
                if (timers.TryGetValue(name, out var entry) && entry.Timer is not null)
                {
                    // Freeze: keep the remaining time, drop the ITimer. A new generation makes a
                    // callback already waiting on the gate stay silent.
                    entry.Frozen = RemainingLocked(entry, time.GetUtcNow());
                    entry.Timer.Dispose();
                    entry.Timer = null;
                    entry.Generation = ++generationCursor;
                }
            }
            else
            {
                if (!this.held.Remove(name))
                {
                    return;
                }
                if (timers.TryGetValue(name, out var entry) && entry.Timer is null)
                {
                    // A timer released at zero remaining still fires, once and promptly.
                    var duration = entry.Frozen > TimeSpan.Zero ? entry.Frozen : TimeSpan.FromTicks(1);
                    StartLocked(name, entry, duration);
                }
            }
        }
    }

    private static TimeSpan RemainingLocked(Entry entry, DateTimeOffset now)
    {
        if (entry.Timer is null)
        {
            return entry.Frozen;
        }
        var remaining = entry.Deadline - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ArmedTimer> CaptureState()
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            return timers.Select(kv =>
                new ArmedTimer(kv.Key, RemainingLocked(kv.Value, now), kv.Value.OnExpiry)).ToList();
        }
    }

    /// <inheritdoc/>
    public void RestoreState(IReadOnlyList<ArmedTimer> state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (gate)
        {
            foreach (var entry in timers.Values)
            {
                entry.Timer?.Dispose();
            }
            timers.Clear();
            foreach (var t in state)
            {
                // Clamp to a minimal positive duration so a timer captured at
                // (or past) its deadline still re-arms and fires promptly,
                // rather than being silently dropped.
                var duration = t.Remaining > TimeSpan.Zero ? t.Remaining : TimeSpan.FromTicks(1);
                ArmLocked(t.Name, duration, t.OnExpiry);
            }
        }
    }

    // Arm body without taking the gate - caller already holds it. A name that is held is stored
    // frozen with the full duration and starts when the hold is released.
    private void ArmLocked(string name, TimeSpan duration, Action onExpiry)
    {
        if (timers.TryGetValue(name, out var existing))
        {
            existing.Timer?.Dispose();
            timers.Remove(name);
        }
        var entry = new Entry { OnExpiry = onExpiry };
        if (held.Contains(name))
        {
            entry.Frozen = duration;
            entry.Generation = ++generationCursor;
        }
        else
        {
            StartLocked(name, entry, duration);
        }
        timers[name] = entry;
    }

    // Create the ITimer for an entry that has none, with `duration` left to run.
    private void StartLocked(string name, Entry entry, TimeSpan duration)
    {
        entry.Deadline = time.GetUtcNow() + duration;
        var generation = ++generationCursor;
        entry.Generation = generation;
        var onExpiry = entry.OnExpiry;
        entry.Timer = time.CreateTimer(_ =>
        {
            lock (gate)
            {
                // Identity check, not just presence. Disposing an ITimer suppresses a
                // merely-queued callback, but a callback already past that check and
                // waiting on `gate` still runs, and by then the dispatch thread may
                // have done Stop T1 + Start T1 (the SDL does exactly that, e.g. on
                // an I-frame send), or a hold may have frozen this timer. Without this
                // test the stale callback removed the FRESHLY armed entry and posted its
                // own expiry: the SDL saw a spurious T1 expiry, the new timer was
                // orphaned (IsRunning false, TimeRemaining zero, Cancel unable to
                // dispose it) and fired later while the figures believed T1 was
                // stopped (packet-net/packet.net#696).
                if (!timers.TryGetValue(name, out var current) || current.Generation != generation)
                {
                    return;
                }
                timers.Remove(name);
            }
            onExpiry();
        }, state: null, dueTime: duration, period: Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (gate)
        {
            foreach (var entry in timers.Values)
            {
                entry.Timer?.Dispose();
            }
            timers.Clear();
            held.Clear();
        }
    }
}
