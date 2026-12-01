namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// A clock the test moves by hand, so token expiry and lease heartbeat are deterministic without
/// waiting. Timers fire only when <see cref="Advance"/> crosses their due time, which is what makes
/// the lease heartbeat testable: a test decides exactly when a beat happens.
/// </summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];

    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta)
    {
        _now = _now.Add(delta);

        // Snapshot: a timer callback may schedule or remove timers while this loop runs.
        foreach (var timer in _timers.ToArray())
        {
            timer.FireIfDue(_now);
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state, _now, dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    private void Remove(ManualTimer timer) => _timers.Remove(timer);

    private sealed class ManualTimer(
        ManualTimeProvider owner,
        TimerCallback callback,
        object? state,
        DateTimeOffset created,
        TimeSpan dueTime,
        TimeSpan period) : ITimer
    {
        private DateTimeOffset? _due = DueFrom(created, dueTime);
        private TimeSpan _period = period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _due = DueFrom(owner.GetUtcNow(), dueTime);
            _period = period;
            return true;
        }

        public void FireIfDue(DateTimeOffset now)
        {
            if (_due is not { } due || now < due)
            {
                return;
            }

            _due = _period > TimeSpan.Zero ? DueFrom(now, _period) : null;
            callback(state);
        }

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private static DateTimeOffset? DueFrom(DateTimeOffset now, TimeSpan delay) =>
            delay == Timeout.InfiniteTimeSpan ? null : now + delay;
    }
}
