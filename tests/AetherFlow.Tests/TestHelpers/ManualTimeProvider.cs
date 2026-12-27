namespace AetherFlow.Tests;

/// <summary>
/// Zero-dependency deterministic TimeProvider supporting Advance(), GetTimestamp(),
/// CreateTimer(), and deterministic waiter synchronization for async timer tests.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly List<(int MinCount, TaskCompletionSource<bool> Tcs)> _timerWaiters = [];
    private DateTimeOffset _utcNow;
    private long _ticks;

    public ManualTimeProvider(DateTimeOffset? startUtc = null)
    {
        _utcNow = startUtc ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _ticks = _utcNow.UtcTicks;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _utcNow;
    }

    public override long GetTimestamp()
    {
        lock (_gate) return _ticks;
    }

    public int ActiveTimerCount
    {
        get
        {
            lock (_gate)
                return _timers.Count(static t => t.IsArmed);
        }
    }

    public long TimerMutations
    {
        get
        {
            lock (_gate)
                return _timerMutations;
        }
    }

    public TimeSpan? GetNextTimerDelay()
    {
        lock (_gate)
        {
            long earliest = long.MaxValue;
            foreach (var timer in _timers)
            {
                if (timer.IsArmed && timer.DueTicks < earliest)
                    earliest = timer.DueTicks;
            }

            if (earliest == long.MaxValue)
                return null;

            return TimeSpan.FromTicks(Math.Max(0, earliest - _ticks));
        }
    }

    private long _timerMutations;

    /// <summary>
    /// Waits deterministically until at least <paramref name="minCount"/> active timers are scheduled.
    /// Eliminates wall-clock sleeps before calling <see cref="Advance"/> in async tests.
    /// </summary>
    public Task WaitForActiveTimersAsync(int minCount = 1, TimeSpan? timeout = null)
    {
        TaskCompletionSource<bool> tcs;
        lock (_gate)
        {
            if (_timers.Count(static t => t.IsArmed) >= minCount)
                return Task.CompletedTask;

            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _timerWaiters.Add((minCount, tcs));
        }

        return tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
    }

    public void Advance(TimeSpan delta) => _ = AdvanceAndCountFired(delta);

    public int AdvanceAndCountFired(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta), "Cannot advance time backwards.");

        long targetTicks;
        lock (_gate)
        {
            targetTicks = _ticks + delta.Ticks;
        }

        var fired = 0;
        while (true)
        {
            ManualTimer? nextDue = null;
            TimerCallback? callback = null;
            object? state = null;

            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (!timer.IsArmed || timer.DueTicks > targetTicks)
                        continue;

                    if (nextDue is null || timer.DueTicks < nextDue.DueTicks)
                        nextDue = timer;
                }

                if (nextDue is null)
                {
                    _ticks = targetTicks;
                    _utcNow = new DateTimeOffset(_ticks, TimeSpan.Zero);
                    return fired;
                }

                if (nextDue.DueTicks > _ticks)
                {
                    _ticks = nextDue.DueTicks;
                    _utcNow = new DateTimeOffset(_ticks, TimeSpan.Zero);
                }

                callback = nextDue.Callback;
                state = nextDue.State;

                if (nextDue.PeriodTicks > 0)
                {
                    nextDue.DueTicks = _ticks + nextDue.PeriodTicks;
                }
                else
                {
                    nextDue.WasFired = true;
                    nextDue.Disarm();
                }
            }

            fired++;
            callback?.Invoke(state);
        }
    }

    public void AdvanceMilliseconds(double milliseconds)
        => Advance(TimeSpan.FromMilliseconds(milliseconds));

    public int AdvanceMillisecondsAndCountFired(double milliseconds)
        => AdvanceAndCountFired(TimeSpan.FromMilliseconds(milliseconds));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            _timerMutations++;
        }
        timer.Change(dueTime, period);
        return timer;
    }

    private void NotifyTimerWaitersLocked()
    {
        if (_timerWaiters.Count == 0)
            return;

        var active = _timers.Count(static t => t.IsArmed);
        for (var i = _timerWaiters.Count - 1; i >= 0; i--)
        {
            if (active >= _timerWaiters[i].MinCount)
            {
                _timerWaiters[i].Tcs.TrySetResult(true);
                _timerWaiters.RemoveAt(i);
            }
        }
    }

    private void RemoveTimer(ManualTimer timer)
    {
        lock (_gate)
        {
            var wasFired = timer.WasFired;
            timer.Disarm();
            _timers.Remove(timer);
            if (!wasFired)
                _timerMutations++;
        }
    }

    private bool ChangeTimer(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        var fireImmediately = false;
        lock (_gate)
        {
            if (timer.IsDisposed)
                return false;

            _timerMutations++;
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                timer.Disarm();
                return true;
            }

            var periodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero
                ? 0
                : period.Ticks;

            if (dueTime <= TimeSpan.Zero)
            {
                if (periodTicks > 0)
                {
                    timer.Arm(_ticks + periodTicks, periodTicks);
                }
                else
                {
                    timer.WasFired = true;
                    timer.Disarm();
                }

                fireImmediately = true;
            }
            else
            {
                timer.Arm(_ticks + dueTime.Ticks, periodTicks);
            }

            NotifyTimerWaitersLocked();
        }

        if (fireImmediately)
        {
            ThreadPool.UnsafeQueueUserWorkItem(
                static s =>
                {
                    var (cb, st) = ((TimerCallback, object?))s!;
                    cb(st);
                },
                (timer.Callback, timer.State));
        }

        return true;
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public bool IsArmed { get; private set; }
        public bool IsDisposed { get; private set; }
        public bool WasFired { get; set; }
        public long DueTicks { get; set; }
        public long PeriodTicks { get; private set; }

        public void Arm(long dueTicks, long periodTicks)
        {
            IsArmed = true;
            WasFired = false;
            DueTicks = dueTicks;
            PeriodTicks = periodTicks;
        }

        public void Disarm()
        {
            IsArmed = false;
            DueTicks = long.MaxValue;
            PeriodTicks = 0;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
            => owner.ChangeTimer(this, dueTime, period);

        public void Dispose()
        {
            IsDisposed = true;
            owner.RemoveTimer(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
