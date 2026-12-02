using Xunit;
namespace BeanCode.Tests;

/// <summary>
/// A deterministic <see cref="TimeProvider"/>: the monotonic clock (1000 ticks per second, so one tick is one
/// millisecond) and every timer only move when <see cref="Advance"/> is called. The wall clock is deliberately
/// unusable: code that must be monotonic fails loudly if it reads it.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private long _nowMs;

    public override long TimestampFrequency => 1000;

    public long NowMs
    {
        get
        {
            lock (_gate)
            {
                return _nowMs;
            }
        }
    }

    public override long GetTimestamp() => NowMs;

    /// <summary>The number of armed (not yet fired or disposed) timers.</summary>
    public int TimerCount
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count;
            }
        }
    }

    /// <summary>Waits (bounded, real time) until at least <paramref name="count"/> timers are armed.</summary>
    public async Task WaitForTimerAsync(int count = 1)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (TimerCount < count)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Expected {count} armed timer(s), found {TimerCount}.");
            }

            await Task.Delay(1);
        }
    }

    public override DateTimeOffset GetUtcNow() =>
        throw new InvalidOperationException("The wall clock must not be read by monotonic code.");

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock forward, firing due timers in due-time order (callbacks run outside the lock).</summary>
    public void Advance(int milliseconds)
    {
        long target;
        lock (_gate)
        {
            target = _nowMs + milliseconds;
        }

        while (true)
        {
            ManualTimer? next = null;
            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (timer.DueMs is { } due && due <= target && (next is null || due < next.DueMs))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    _nowMs = target;
                    return;
                }

                _nowMs = Math.Max(_nowMs, next.DueMs!.Value);
                next.Fired();
            }

            next.Invoke();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public long? DueMs { get; private set; }

        private long _periodMs = -1;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    DueMs = null;
                    return true;
                }

                DueMs = owner._nowMs + (long)dueTime.TotalMilliseconds;
                _periodMs = period == Timeout.InfiniteTimeSpan ? -1 : (long)period.TotalMilliseconds;
                owner._timers.Add(this);
                return true;
            }
        }

        // Called under the owner's lock when the timer is about to fire.
        public void Fired()
        {
            owner._timers.Remove(this);
            if (_periodMs > 0)
            {
                DueMs = owner._nowMs + _periodMs;
                owner._timers.Add(this);
            }
            else
            {
                DueMs = null;
            }
        }

        public void Invoke() => callback(state);

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
                DueMs = null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}