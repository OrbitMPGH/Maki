using System.Threading.RateLimiting;

namespace Maki.Core.Http;

public sealed class LazyTokenBucket : RateLimiter {
    static readonly Lease Acquired = new(true);
    readonly TimeProvider _time;
    readonly long _origin;
    readonly long _interval;
    readonly long _capacity;
    readonly int _tokenLimit;
    readonly CancellationTokenSource _disposed = new();
    readonly Lock _lock = new();

    long _due;
    long _queued;
    long _successful;
    long _failed;
    public LazyTokenBucket(int tokensPerPeriod, TimeSpan period, int tokenLimit, TimeProvider? time = null) {
        ArgumentOutOfRangeException.ThrowIfLessThan(tokensPerPeriod, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(tokenLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(period, TimeSpan.Zero);
        _time = time ?? TimeProvider.System;
        _origin = _time.GetTimestamp();
        _interval = Max(1, period.Ticks / tokensPerPeriod);
        _tokenLimit = tokenLimit;
        _capacity = _interval * tokenLimit;
    }

    long Now => _time.GetElapsedTime(_origin).Ticks;
    public override TimeSpan? IdleDuration {
        get {
            lock (_lock) {
                var now = Now;
                return _queued == 0 && _due <= now ? TimeSpan.FromTicks(now - _due) : null;
            }
        }
    }

    public override RateLimiterStatistics? GetStatistics() {
        lock (_lock) {
            var now = Now;
            return new RateLimiterStatistics {
                CurrentAvailablePermits = Max(0, (_capacity - (Max(_due, now) - now)) / _interval),
                CurrentQueuedCount = _queued, TotalSuccessfulLeases = _successful, TotalFailedLeases = _failed};
        }
    }

    protected override RateLimitLease AttemptAcquireCore(int permitCount) {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(permitCount, _tokenLimit);
        lock (_lock) {
            var now = Now;
            var due = Max(_due, now) + permitCount * _interval;
            var wait = due - now - _capacity;
            if (_disposed.IsCancellationRequested || wait > 0) {
                _failed++;
                return new Lease(false, TimeSpan.FromTicks(Max(0, wait)));
            }
            _due = due;
            _successful++;
            return Acquired;
        }
    }

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken ct) {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(permitCount, _tokenLimit);
        long due;
        long wait;
        lock (_lock) {
            if (_disposed.IsCancellationRequested) {
                _failed++;
                return new Lease(false);
            }
            var now = Now;
            due = Max(_due, now) + permitCount * _interval;
            wait = due - now - _capacity;
            _due = due;
            if (wait <= 0) {
                _successful++;
                return Acquired;
            }
            _queued++;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposed.Token);
        try { await Task.Delay(TimeSpan.FromTicks(wait), _time, linked.Token); } catch (OperationCanceledException) {
            lock (_lock) {
                _queued--;

                if (_due == due) _due -= permitCount * _interval;
                if (!ct.IsCancellationRequested) {
                    _failed++;
                    return new Lease(false);
                }
            }
            ct.ThrowIfCancellationRequested();
        }
        lock (_lock) {
            _queued--;
            _successful++;
        }
        return Acquired;
    }

    protected override void Dispose(bool disposing) {
        if (disposing) _disposed.Cancel();
        base.Dispose(disposing);
    }

    class Lease(bool acquired, TimeSpan? retryAfter = null) : RateLimitLease {
        public override bool IsAcquired => acquired;
        public override IEnumerable<string> MetadataNames => retryAfter is null ? [] : [MetadataName.RetryAfter.Name];
        public override bool TryGetMetadata(string metadataName, out object? metadata) {
            if (retryAfter is { } after && metadataName == MetadataName.RetryAfter.Name) {
                metadata = after;
                return true;
            }
            metadata = null;
            return false;
        }
    }
}
