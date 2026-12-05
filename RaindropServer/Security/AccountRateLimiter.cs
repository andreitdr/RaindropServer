using System.Collections.Concurrent;

namespace RaindropServer.Security;

/// <summary>
/// Limits how often one signed-in account may make each class of call (<see cref="RateLimitOptions"/>):
/// a token bucket per account and class, so a member can send a burst and then carries on at the
/// refill rate. Without it, one member could flood messages, uploads or new channels for as long as
/// their session lasts. Calls made before signing in are limited per address by
/// <see cref="RequestThrottle"/> instead.
/// </summary>
/// <remarks>
/// Held in memory — a Raindrop server is a single process, the same assumption the session store makes —
/// and refilled lazily from <see cref="TimeProvider"/> when a bucket is next touched, so no timer runs.
/// A bucket left alone long enough to be full again is forgotten by an occasional sweep.
/// </remarks>
public sealed class AccountRateLimiter
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    private readonly RateLimitOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<(Guid UserId, string Policy), Bucket> _buckets = new();
    private long _nextSweepTicks;

    public AccountRateLimiter(RateLimitOptions options, TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
        _nextSweepTicks = _time.GetUtcNow().UtcTicks + SweepInterval.Ticks;
    }

    /// <summary>How many accounts' allowances are held right now, across every class.</summary>
    public int TrackedBuckets => _buckets.Count;

    /// <summary>
    /// Spends one of <paramref name="userId"/>'s calls of class <paramref name="policy"/>, refusing with
    /// <c>rate_limited</c> (and how long to wait) when there is none left.
    /// </summary>
    public void Acquire(Guid userId, string policy)
    {
        if (!_options.Enabled)
            return;

        var limit = _options.For(policy);
        if (!limit.IsLimited)
            return;

        var now = _time.GetUtcNow().UtcTicks;
        SweepIfDue(now);

        var bucket = _buckets.GetOrAdd((userId, policy), _ => new Bucket(limit.Burst, now));
        var wait = bucket.TryTake(limit, now);

        if (wait > TimeSpan.Zero)
            throw ApiException.RateLimited(wait,
                $"You are doing that too often. Wait {Math.Ceiling(wait.TotalSeconds):0} second(s) and try again.");
    }

    private void SweepIfDue(long now)
    {
        var due = Interlocked.Read(ref _nextSweepTicks);
        if (now < due || Interlocked.CompareExchange(ref _nextSweepTicks, now + SweepInterval.Ticks, due) != due)
            return;

        foreach (var (key, bucket) in _buckets)
        {
            if (bucket.IsFullAt(_options.For(key.Policy), now))
                _buckets.TryRemove(key, out _);
        }
    }

    private sealed class Bucket(double tokens, long updatedTicks)
    {
        private readonly Lock _gate = new();
        private double _tokens = tokens;
        private long _updatedTicks = updatedTicks;

        /// <summary>Takes a token, or answers how long until there is one.</summary>
        public TimeSpan TryTake(RateLimit limit, long now)
        {
            lock (_gate)
            {
                Refill(limit, now);

                if (_tokens >= 1)
                {
                    _tokens -= 1;
                    return TimeSpan.Zero;
                }

                var ticksPerToken = TimeSpan.TicksPerMinute / (double)limit.PerMinute;
                return TimeSpan.FromTicks((long)Math.Ceiling((1 - _tokens) * ticksPerToken));
            }
        }

        public bool IsFullAt(RateLimit limit, long now)
        {
            lock (_gate)
            {
                Refill(limit, now);
                return _tokens >= limit.Burst;
            }
        }

        private void Refill(RateLimit limit, long now)
        {
            if (now > _updatedTicks)
            {
                var refilled = (now - _updatedTicks) * limit.PerMinute / (double)TimeSpan.TicksPerMinute;
                _tokens = Math.Min(limit.Burst, _tokens + refilled);
                _updatedTicks = now;
            }

            // A limit lowered while the server runs takes effect on the next call.
            _tokens = Math.Min(_tokens, limit.Burst);
        }
    }
}
