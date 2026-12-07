using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;

namespace Packet.Ax25.Tests.Session;

/// <summary>
/// <see cref="ITimerScheduler.SetHeld"/> on <see cref="SystemTimerScheduler"/> (phase B2): a hold
/// belongs to the timer name, keeps the remaining time across the hold, and leaves the name's
/// other behaviour (running state, cancel, re-arm, capture and restore) intact. All on a fake
/// clock.
/// </summary>
public class SystemTimerSchedulerHoldTests
{
    private static readonly TimeSpan Ten = TimeSpan.FromSeconds(10);

    private static (SystemTimerScheduler Scheduler, FakeTimeProvider Time) Rig()
    {
        var time = new FakeTimeProvider();
        return (new SystemTimerScheduler(time), time);
    }

    [Fact]
    public void A_held_timer_keeps_its_remaining_time_and_carries_on_when_released()
    {
        var (s, time) = Rig();
        using var _ = s;
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);

        time.Advance(TimeSpan.FromSeconds(4));
        s.SetHeld("T1", true);
        time.Advance(TimeSpan.FromHours(1));

        fired.Should().Be(0, "a held timer does not run down");
        s.TimeRemaining("T1").Should().Be(TimeSpan.FromSeconds(6));

        s.SetHeld("T1", false);
        time.Advance(TimeSpan.FromSeconds(5.9));
        fired.Should().Be(0);
        time.Advance(TimeSpan.FromSeconds(0.1));
        fired.Should().Be(1, "the six seconds that were left run from the release");
        s.IsRunning("T1").Should().BeFalse();
    }

    [Fact]
    public void Holding_twice_or_releasing_twice_changes_nothing()
    {
        var (s, time) = Rig();
        using var _ = s;
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);
        time.Advance(TimeSpan.FromSeconds(3));

        s.SetHeld("T1", true);
        time.Advance(TimeSpan.FromSeconds(5));
        s.SetHeld("T1", true);
        s.TimeRemaining("T1").Should().Be(TimeSpan.FromSeconds(7));

        s.SetHeld("T1", false);
        s.SetHeld("T1", false);
        time.Advance(TimeSpan.FromSeconds(6.9));
        fired.Should().Be(0);
        time.Advance(TimeSpan.FromSeconds(0.1));
        fired.Should().Be(1);
    }

    [Fact]
    public void A_hold_on_one_name_leaves_the_others_running()
    {
        var (s, time) = Rig();
        using var _ = s;
        var t1 = 0;
        var t2 = 0;
        s.Arm("T1", Ten, () => t1++);
        s.Arm("T2", Ten, () => t2++);

        s.SetHeld("T1", true);
        time.Advance(Ten);

        t1.Should().Be(0);
        t2.Should().Be(1);
    }

    [Fact]
    public void Arming_a_held_name_stores_the_full_duration_frozen()
    {
        var (s, time) = Rig();
        using var _ = s;
        var fired = 0;
        s.SetHeld("T1", true);

        s.Arm("T1", Ten, () => fired++);
        time.Advance(TimeSpan.FromHours(1));

        s.IsRunning("T1").Should().BeTrue("a frozen timer is still running for the guards");
        s.TimeRemaining("T1").Should().Be(Ten);
        fired.Should().Be(0);

        s.SetHeld("T1", false);
        time.Advance(Ten);
        fired.Should().Be(1);
    }

    [Fact]
    public void Re_arming_a_held_name_replaces_the_frozen_time_and_keeps_the_callback_when_rearm_if_running()
    {
        var (s, time) = Rig();
        using var _ = s;
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);
        time.Advance(TimeSpan.FromSeconds(4));
        s.SetHeld("T1", true);

        s.RearmIfRunning("T1", TimeSpan.FromSeconds(8)).Should().BeTrue();
        s.TimeRemaining("T1").Should().Be(TimeSpan.FromSeconds(8));

        s.SetHeld("T1", false);
        time.Advance(TimeSpan.FromSeconds(8));
        fired.Should().Be(1);
    }

    [Fact]
    public void Cancel_works_on_a_held_timer_and_a_later_release_starts_nothing()
    {
        var (s, time) = Rig();
        using var _ = s;
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);
        s.SetHeld("T1", true);

        s.Cancel("T1");

        s.IsRunning("T1").Should().BeFalse();
        s.TimeRemaining("T1").Should().Be(TimeSpan.Zero);
        s.SetHeld("T1", false);
        time.Advance(TimeSpan.FromHours(1));
        fired.Should().Be(0);
    }

    [Fact]
    public void RearmIfRunning_on_a_name_that_is_held_but_not_armed_does_nothing()
    {
        var (s, _) = Rig();
        using var _s = s;
        s.SetHeld("T1", true);

        s.RearmIfRunning("T1", Ten).Should().BeFalse();
        s.IsRunning("T1").Should().BeFalse();
    }

    [Fact]
    public void Capture_and_restore_keep_a_held_timer_frozen()
    {
        var (s, time) = Rig();
        using var _ = s;
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);
        time.Advance(TimeSpan.FromSeconds(4));
        s.SetHeld("T1", true);
        time.Advance(TimeSpan.FromSeconds(30));

        var captured = s.CaptureState();
        captured.Should().ContainSingle().Which.Remaining.Should().Be(TimeSpan.FromSeconds(6));

        s.Cancel("T1");
        s.RestoreState(captured);

        s.IsRunning("T1").Should().BeTrue();
        s.TimeRemaining("T1").Should().Be(TimeSpan.FromSeconds(6));
        time.Advance(TimeSpan.FromHours(1));
        fired.Should().Be(0, "the name is still held, so the restored timer is frozen");

        s.SetHeld("T1", false);
        time.Advance(TimeSpan.FromSeconds(6));
        fired.Should().Be(1);
    }

    [Fact]
    public void A_callback_already_in_flight_when_the_hold_starts_stays_silent()
    {
        var clock = new ManualTimerProvider();
        using var s = new SystemTimerScheduler(clock);
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);
        var inFlight = clock.Timers.Single();

        s.SetHeld("T1", true);
        inFlight.Fire();

        fired.Should().Be(0, "the expiry lost the race with the hold");
        s.IsRunning("T1").Should().BeTrue();

        s.SetHeld("T1", false);
        clock.Timers.Last().Should().NotBeSameAs(inFlight);
        clock.Timers.Last().Fire();
        fired.Should().Be(1);
    }

    [Fact]
    public void A_timer_frozen_with_no_time_left_fires_once_when_released()
    {
        var clock = new ManualTimerProvider();
        using var s = new SystemTimerScheduler(clock);
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);
        clock.Advance(Ten);               // deadline reached, callback not yet run
        s.SetHeld("T1", true);
        s.TimeRemaining("T1").Should().Be(TimeSpan.Zero);

        s.SetHeld("T1", false);
        clock.Timers.Last().Fire();
        clock.Timers.Last().Fire();

        fired.Should().Be(1, "a timer released at zero remaining fires, and only once");
        s.IsRunning("T1").Should().BeFalse();
    }

    [Fact]
    public void Dispose_clears_the_holds_and_the_timers()
    {
        var (s, time) = Rig();
        var fired = 0;
        s.Arm("T1", Ten, () => fired++);
        s.SetHeld("T1", true);

        s.Dispose();

        s.IsRunning("T1").Should().BeFalse();
        s.SetHeld("T1", false);
        time.Advance(TimeSpan.FromHours(1));
        fired.Should().Be(0);
    }

    [Fact]
    public void SetHeld_is_a_no_op_by_default_on_other_schedulers()
    {
        ITimerScheduler s = new NoHoldScheduler();
        s.SetHeld("T1", true);
        s.SetHeld("T1", false);
    }

    private sealed class NoHoldScheduler : ITimerScheduler
    {
        public void Arm(string name, TimeSpan duration, Action onExpiry) { }
        public void Cancel(string name) { }
        public bool IsRunning(string name) => false;
        public TimeSpan TimeRemaining(string name) => TimeSpan.Zero;
        public IReadOnlyList<ArmedTimer> CaptureState() => [];
        public void RestoreState(IReadOnlyList<ArmedTimer> state) { }
    }

    private sealed class ManualTimerProvider : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();

        public List<ManualTimer> Timers { get; } = [];

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public void Advance(TimeSpan delta) => clock.Advance(delta);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
