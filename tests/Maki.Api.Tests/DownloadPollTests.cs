namespace Maki.Api.Tests;
public class DownloadPollTests : IDisposable {
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    private readonly TestDb _db = new();
    private readonly DownloadPauseService _pauses;
    private readonly DownloadQueueService _queue;
    private readonly DownloadWorkerHostedService _worker;
    public DownloadPollTests() {
        var clock = new Clock(T0);
        _pauses = new DownloadPauseService(new FakeAppSettings(), clock);
        _queue = new DownloadQueueService(_db.ScopeFactory(), clock, Sources.SingleChapterResolver(null, "fake"), NullLogger<DownloadQueueService>.Instance, _pauses);
        _worker = new DownloadWorkerHostedService(_queue, new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), Loc, LocaleRes, clock, NullLogger<DownloadBatchNotifier>.Instance), _db.ScopeFactory(), NullLogger<DownloadWorkerHostedService>.Instance, _pauses);
    }
    public void Dispose() => _db.Dispose();
    [Fact] public async Task Before_any_claim_has_come_back_empty_the_poll_stays_short() { True(_queue.Busy); Equal(Secs(5), await _worker.NextPollDelayAsync(default)); }
    [Fact] public async Task An_empty_queue_sleeps_for_a_minute() { Null(await _queue.ClaimNextAsync()); False(_queue.Busy); Equal(Mins(1), await _worker.NextPollDelayAsync(default)); }
    [Fact] public async Task An_idle_poll_wakes_when_a_cooldown_lifts() { _queue.RestoreCooldown("fake", T0.UtcDateTime.AddSeconds(20)); Null(await _queue.ClaimNextAsync()); Equal(Secs(20), await _worker.NextPollDelayAsync(default)); }
    [Fact] public async Task An_idle_poll_wakes_when_a_pause_reaches_its_resume_time() { await _pauses.PauseAsync(null, T0.UtcDateTime.AddSeconds(30)); Null(await _queue.ClaimNextAsync()); Equal(Secs(30), await _worker.NextPollDelayAsync(default)); }
    [Fact] public async Task A_cooldown_lifting_sooner_than_the_short_tick_still_waits_the_short_tick() { _queue.RestoreCooldown("fake", T0.UtcDateTime.AddSeconds(1)); Null(await _queue.ClaimNextAsync()); Equal(Secs(5), await _worker.NextPollDelayAsync(default)); }
    [Fact] public async Task Work_handed_out_by_an_idle_queue_wakes_the_poll() {
        Null(await _queue.ClaimNextAsync());
        var wake = _queue.PollWake;
        var seriesId = _db.SeedSeries();
        _db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Queued, QueuedAt = T0.UtcDateTime });
});
        Equal(0, _queue.HandedOut);
        NotNull(await _queue.ClaimNextAsync());
        True(wake.IsCompleted);
        Equal(1, _queue.HandedOut);
        Equal(Secs(5), await _worker.NextPollDelayAsync(default));
    }
    [Fact] public async Task A_busy_queue_handing_out_more_work_does_not_wake_the_poll_again() {
        var seriesId = _db.SeedSeries();
        _db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Queued, QueuedAt = T0.UtcDateTime });
});
        var wake = _queue.PollWake;
        NotNull(await _queue.ClaimNextAsync());
        False(wake.IsCompleted);
    }
}
