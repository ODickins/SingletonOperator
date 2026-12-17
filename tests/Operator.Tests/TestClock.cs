namespace SingletonOperator.Tests;

/// <summary>
/// A clock the tests move by hand. Timers fire at once (on the thread pool) instead of after their
/// due time, and the requested due times are recorded, so code that waits (the watcher's reconnect
/// delay) runs without real sleeps and the tests can still check how long it asked to wait.
/// A deadline (a <see cref="CancellationTokenSource"/> created with this clock) is the exception:
/// firing it at once would cancel what it bounds before it starts, so it fires when
/// <see cref="Advance"/> moves the clock past its due time, and it is not recorded in
/// <see cref="Delays"/>.
/// The monotonic timestamp (<see cref="GetTimestamp"/>) moves only with <see cref="Advance"/>, so
/// <see cref="StepWallClock"/> can model a wall-clock step (NTP correction, VM resume) that the
/// monotonic clock does not see. Deadlines are kept on the monotonic clock, as real
/// CancellationTokenSource timers are, so a wall-clock step neither delays nor fires them.
/// </summary>
internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly List<Deadline> _deadlines = [];
    private DateTimeOffset _now = start;
    private long _elapsedTicks;

    public TestClock()
        : this(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero))
    {
    }

    /// <summary>Due times of every wait (timer that is not a deadline) created so far, in creation order.</summary>
    public IReadOnlyList<TimeSpan> Delays
    {
        get
        {
            lock (_gate)
            {
                return [.. _delays];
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

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _elapsedTicks;
        }
    }

    /// <summary>Moves the wall clock only (forward or back), as a clock correction would; the monotonic timestamp and deadlines stay put.</summary>
    public void StepWallClock(TimeSpan by)
    {
        lock (_gate)
        {
            _now += by;
        }
    }

    public void Advance(TimeSpan by)
    {
        List<Deadline> due;
        lock (_gate)
        {
            _now += by;
            _elapsedTicks += by.Ticks;
            due = _deadlines.FindAll(d => d.Due <= _elapsedTicks);
            _deadlines.RemoveAll(due.Contains);
        }

        foreach (var deadline in due)
        {
            deadline.Callback(deadline.State);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (state is CancellationTokenSource)
        {
            lock (_gate)
            {
                var deadline = new Deadline(this, _elapsedTicks + dueTime.Ticks, callback, state);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _deadlines.Add(deadline);
                }

                return deadline;
            }
        }

        lock (_gate)
        {
            _delays.Add(dueTime);
        }

        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        return new NoopTimer();
    }

    /// <summary>A pending deadline; <see cref="Due"/> is in monotonic ticks (<see cref="GetTimestamp"/>).</summary>
    private sealed class Deadline(TestClock clock, long due, TimerCallback callback, object? state) : ITimer
    {
        public long Due { get; private set; } = due;

        public TimerCallback Callback => callback;

        public object? State => state;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                clock._deadlines.Remove(this);
                Due = clock._elapsedTicks + dueTime.Ticks;
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    clock._deadlines.Add(this);
                }
            }

            return true;
        }

        public void Dispose()
        {
            lock (clock._gate)
            {
                clock._deadlines.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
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
