namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A clock the test can move. The expiry behaviour under test is a comparison against
/// <see cref="TimeProvider.GetUtcNow"/>, so a test that waited on the wall clock would be slow and
/// flaky; advancing this proves the same path deterministically.
/// </summary>
/// <remarks>
/// A background loop waits with <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/>, which
/// uses <see cref="TimeProvider.CreateTimer"/>. Constructed with <c>autoAdvanceTimers: true</c>, this clock
/// fires each timer at once and moves its reading forward by the requested delay, so a test of the loop
/// costs no real time and every pass sees a clock that advanced by exactly the interval. The default keeps
/// the base provider's real timers, so a host booted by <see cref="ControlPlaneFactory"/> behaves normally.
/// </remarks>
public sealed class MutableTimeProvider(DateTimeOffset start, bool autoAdvanceTimers = false) : TimeProvider
{
    private readonly Lock _gate = new();
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan delta)
    {
        lock (_gate)
        {
            _now = _now.Add(delta);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (!autoAdvanceTimers)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
        {
            Advance(dueTime);
        }

        // Outside the caller's turn, the way the base provider delivers one: a callback must not run
        // while the code that created the timer still holds a lock.
        _ = Task.Run(() => callback(state));
        return new NoopTimer();
    }

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
