using System.Threading.RateLimiting;
namespace Maki.Core.Tests;
public class LazyTokenBucketTests {
    private sealed class CountingClock : FakeTimeProvider {
        public int Timers { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) { Timers++; return base.CreateTimer(callback, state, dueTime, period); }
    }
    private readonly CountingClock _time = new();
    private LazyTokenBucket Bucket(int perPeriod = 1, int limit = 2) => new(perPeriod, Secs(1), limit, _time);
    [Fact] public async Task A_full_bucket_hands_out_its_burst_at_once() {
        using var bucket = Bucket(limit: 3);
        for (var i = 0; i < 3; i++) { using var lease = await bucket.AcquireAsync(1); True(lease.IsAcquired); }
        False(bucket.AttemptAcquire(1).IsAcquired);
    }
    [Fact] public async Task Past_the_burst_requests_wait_for_the_rate_in_order() {
        using var bucket = Bucket(perPeriod: 2, limit: 2);
        await bucket.AcquireAsync(1);
        await bucket.AcquireAsync(1);
        var third = bucket.AcquireAsync(1).AsTask();
        var fourth = bucket.AcquireAsync(1).AsTask();
        Equal(2, bucket.GetStatistics()!.CurrentQueuedCount);
        _time.Advance(Ms(499));
        False(third.IsCompleted);
        _time.Advance(Ms(1));
        True((await third).IsAcquired);
        False(fourth.IsCompleted);
        _time.Advance(Ms(500));
        True((await fourth).IsAcquired);
        Equal(0, bucket.GetStatistics()!.CurrentQueuedCount);
    }
    [Fact] public async Task An_idle_bucket_refills_to_its_limit_and_no_further() {
        using var bucket = Bucket(limit: 2);
        await bucket.AcquireAsync(1);
        await bucket.AcquireAsync(1);
        Equal(0, bucket.GetStatistics()!.CurrentAvailablePermits);
        _time.Advance(Hours(1));
        Equal(2, bucket.GetStatistics()!.CurrentAvailablePermits);
        True(bucket.AttemptAcquire(1).IsAcquired);
        True(bucket.AttemptAcquire(1).IsAcquired);
        False(bucket.AttemptAcquire(1).IsAcquired);
    }
    [Fact] public async Task A_cancelled_wait_at_the_back_hands_its_permit_back() {
        using var bucket = Bucket(limit: 1);
        await bucket.AcquireAsync(1);
        using var cts = new CancellationTokenSource();
        var waiting = bucket.AcquireAsync(1, cts.Token).AsTask();
        cts.Cancel();
        await ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var next = bucket.AcquireAsync(1).AsTask();
        _time.Advance(Secs(1));
        True((await next).IsAcquired);
    }
    [Fact] public async Task Disposing_fails_the_waiters_instead_of_leaving_them_hanging() { var bucket = Bucket(limit: 1); await bucket.AcquireAsync(1); var waiting = bucket.AcquireAsync(1).AsTask(); bucket.Dispose(); False((await waiting.WaitAsync(Secs(5))).IsAcquired); }
    [Fact] public void A_refused_attempt_says_when_to_retry() { using var bucket = Bucket(limit: 1); True(bucket.AttemptAcquire(1).IsAcquired); var refused = bucket.AttemptAcquire(1); False(refused.IsAcquired); True(refused.TryGetMetadata(MetadataName.RetryAfter, out var after)); Equal(Secs(1), after); }
    [Fact] public async Task Only_a_request_that_has_to_wait_starts_a_timer() {
        using var bucket = Bucket(limit: 2);
        bucket.AttemptAcquire(1);
        await bucket.AcquireAsync(1);
        _time.Advance(Mins(5));
        Equal(0, _time.Timers);
        await bucket.AcquireAsync(1);
        await bucket.AcquireAsync(1);
        var waiting = bucket.AcquireAsync(1).AsTask();
        Equal(1, _time.Timers);
        _time.Advance(Secs(1));
        await waiting;
    }
}
