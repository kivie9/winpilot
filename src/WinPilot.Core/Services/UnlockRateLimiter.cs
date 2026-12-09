namespace WinPilot.Core.Services;

/// <summary>
/// Thread-safe brute-force protection for remote unlock passcode attempts.
/// </summary>
public sealed class UnlockRateLimiter
{
    private readonly int _maxFailures;
    private readonly TimeSpan _window;
    private readonly TimeSpan _lockoutDuration;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _gate = new();
    private readonly List<DateTimeOffset> _failureTimestamps = new();
    private DateTimeOffset? _lockedUntil;

    public UnlockRateLimiter(
        int maxFailures = 5,
        TimeSpan? window = null,
        TimeSpan? lockoutDuration = null,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _maxFailures = Math.Max(1, maxFailures);
        _window = window ?? TimeSpan.FromMinutes(10);
        _lockoutDuration = lockoutDuration ?? TimeSpan.FromMinutes(15);
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    public (bool Allowed, TimeSpan RemainingLockout) CheckAllowed()
    {
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            if (_lockedUntil.HasValue)
            {
                if (now < _lockedUntil.Value)
                {
                    return (false, _lockedUntil.Value - now);
                }

                _lockedUntil = null;
                _failureTimestamps.Clear();
            }

            PruneExpiredLocked(now);
            return (true, TimeSpan.Zero);
        }
    }

    public (bool JustLockedOut, int RemainingAttempts, TimeSpan LockoutDuration) RecordFailure()
    {
        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            if (_lockedUntil.HasValue && now < _lockedUntil.Value)
            {
                return (false, 0, _lockedUntil.Value - now);
            }

            if (_lockedUntil.HasValue && now >= _lockedUntil.Value)
            {
                _lockedUntil = null;
                _failureTimestamps.Clear();
            }

            PruneExpiredLocked(now);
            _failureTimestamps.Add(now);

            if (_failureTimestamps.Count >= _maxFailures)
            {
                _lockedUntil = now + _lockoutDuration;
                _failureTimestamps.Clear();
                return (true, 0, _lockoutDuration);
            }

            int remaining = _maxFailures - _failureTimestamps.Count;
            return (false, remaining, TimeSpan.Zero);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _lockedUntil = null;
            _failureTimestamps.Clear();
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - _window;
        _failureTimestamps.RemoveAll(ts => ts < cutoff);
    }
}
