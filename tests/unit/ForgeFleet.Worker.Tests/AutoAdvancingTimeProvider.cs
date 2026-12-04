namespace ForgeFleet.Worker.Tests;

/// <summary>
/// A clock whose timers fire at once and advance the reading, so the loop's poll and heartbeat waits
/// cost no real time and every assertion sees a clock that moved forward by exactly the interval.
/// </summary>
/// <remarks>
/// <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> waits on a timer this class
/// creates, so invoking the callback is what makes a wait complete. Invoking it on the thread pool
/// keeps the callback out of the caller's lock.
/// </remarks>
public sealed class AutoAdvancingTimeProvider(DateTimeOffset start) : TimeProvider
{
    // System.Threading.Lock rather than object: on this target framework `lock` then takes the
    // dedicated Lock.EnterScope path instead of Monitor, and it says at the field what it guards.
    private readonly Lock _gate = new();
    private DateTimeOffset _now = start;
    private int _waits;

    public int Waits
    {
        get
        {
            lock (_gate)
            {
                return _waits;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                _now += dueTime;
            }

            _waits++;
        }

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
