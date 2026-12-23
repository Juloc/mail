namespace Mail.Tests.Fakes;

/// <summary>
/// A clock that only moves when told to, with its timers: <c>Task.Delay(…, clock)</c> and <c>new CancellationTokenSource(…, clock)</c> end when <see cref="Advance"/> passes their time. The base's <c>ManualTime</c>
/// moves only the time of day and leaves timers to the real clock, so a test of waits needs this one.
/// </summary>
internal sealed class FakeClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>How many timers wait now that were set for a time between these two (both included).</summary>
    public int Waits(TimeSpan from, TimeSpan to) { lock (_gate) return _timers.Count(t => t.Length >= from && t.Length <= to); }

    public int Waits(TimeSpan exactly) => Waits(exactly, exactly);

    /// <summary>Moves the time on and ends every timer that is due by then.</summary>
    public void Advance(TimeSpan by)
    {
        Timer[] due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(t => t.Due <= _now)];
            foreach (var t in due) _timers.Remove(t);
        }
        foreach (var t in due)
        {
            if (t.Period > TimeSpan.Zero) t.Change(t.Period, t.Period);          // a periodic timer waits for its next turn
            t.Fire();
        }
    }

    private sealed class Timer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset Due { get; private set; }
        public TimeSpan Length { get; private set; }
        public TimeSpan Period { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                Period = period;
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                (Length, Due) = (dueTime, clock._now + dueTime);
                clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose() { lock (clock._gate) clock._timers.Remove(this); }

        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
