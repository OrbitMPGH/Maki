using System.Data.Common; using Microsoft.EntityFrameworkCore.Diagnostics;
namespace Maki.Api.Tests;
public class DownloadQueueRecoveryTests : IDisposable {
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly TestDb _db = new();
    private readonly DownloadQueueService _queue;
    public DownloadQueueRecoveryTests() => _queue = new DownloadQueueService(_db.ScopeFactory(), new StoppedClock(T0), Sources.SingleChapterResolver(null, "fake"), NullLogger<DownloadQueueService>.Instance);
    public void Dispose() => _db.Dispose();
    private int SeedItem(QueueStatus status, bool withMapping, string sourceName = "fake", int sortOrder = 0) {
        var seriesId = _db.SeedSeries(mappings: withMapping ? [new SourceMapping { SourceName = sourceName, SourceSeriesId = "s", Url = $"https://{sourceName}.test", Priority = 1 }] : []);
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1m, Language = "en" };
        db.Chapters.Add(chapter); db.SaveChanges();
        var item = new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapter.Id, Protocol = AcquisitionProtocol.Scraper, Status = status, SourceMappingId = withMapping ? db.SourceMappings.Single(m => m.SeriesId == seriesId).Id : null, SortOrder = sortOrder, QueuedAt = T0.UtcDateTime };
        db.DownloadQueue.Add(item); db.SaveChanges(); return item.Id;
    }
    [Fact] public async Task A_queued_item_with_no_mapping_is_claimable_rather_than_fatal() { var id = SeedItem(QueueStatus.Queued, withMapping: false); var claimed = await _queue.ClaimNextAsync(); Assert.Equal(id, claimed); using var db = _db.NewContext(); Assert.Equal(QueueStatus.FetchingPages, db.DownloadQueue.Single(q => q.Id == id).Status); }
    [Fact] public async Task A_mappingless_item_does_not_stop_later_items_being_claimed() {
        SeedItem(QueueStatus.Queued, withMapping: false); var withMapping = SeedItem(QueueStatus.Queued, withMapping: true); var first = await _queue.ClaimNextAsync(); var second = await _queue.ClaimNextAsync(); Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Contains(withMapping, new[] { first!.Value, second!.Value });
    }
    [Fact] public async Task A_cooling_down_source_is_skipped_in_favour_of_a_later_item_on_another_source() {
        SeedItem(QueueStatus.Queued, withMapping: true, sourceName: "cooling", sortOrder: 0); var other = SeedItem(QueueStatus.Queued, withMapping: true, sourceName: "warm", sortOrder: 1);
        _queue.EnterRateLimitCooldown("cooling", TimeSpan.FromMinutes(5)); Assert.Equal(other, await _queue.ClaimNextAsync());
    }
    [Fact] public async Task A_rate_limited_item_is_claimable_once_its_cooldown_lifts() {
        var clock = new StoppedClock(T0); var queue = new DownloadQueueService(_db.ScopeFactory(), clock, Sources.SingleChapterResolver(null, "cooling"), NullLogger<DownloadQueueService>.Instance);
        var id = SeedItem(QueueStatus.RateLimited, withMapping: true, sourceName: "cooling"); queue.EnterRateLimitCooldown("cooling", TimeSpan.FromMinutes(5)); Assert.Null(await queue.ClaimNextAsync()); clock.Now = T0.AddMinutes(6);
        Assert.Equal(id, await queue.ClaimNextAsync());
    }
    [Fact] public async Task A_chapter_waiting_out_early_access_is_claimed_again_once_it_should_unlock() {
        var clock = new StoppedClock(T0); var queue = new DownloadQueueService(_db.ScopeFactory(), clock, Sources.SingleChapterResolver(null, "fake"), NullLogger<DownloadQueueService>.Instance);
        var id = SeedItem(QueueStatus.Waiting, withMapping: true);
        using (var db = _db.NewContext()) { var row = db.DownloadQueue.Single(q => q.Id == id); row.NextAttempt = T0.UtcDateTime.AddHours(4); row.ErrorKey = ChapterDownloadProcessor.EarlyAccessKey; db.SaveChanges(); }
        Assert.Null(await queue.ClaimNextAsync()); clock.Now = T0.AddHours(5); Assert.Equal(id, await queue.ClaimNextAsync());
    }
    [Theory] [InlineData(QueueStatus.FetchingPages)]
    [InlineData(QueueStatus.Downloading)]
    [InlineData(QueueStatus.Validating)]
    [InlineData(QueueStatus.Packaging)]
    [InlineData(QueueStatus.Importing)]
    public async Task Sweep_requeues_an_in_flight_row_that_no_worker_owns(QueueStatus stranded) {
        var id = SeedItem(stranded, withMapping: true); var swept = await _queue.SweepOrphanedAsync(); Assert.Equal(1, swept);
        using var db = _db.NewContext();
        Assert.Equal(QueueStatus.Queued, db.DownloadQueue.Single(q => q.Id == id).Status); Assert.True(_queue.Reader.TryRead(out var signalled)); Assert.Equal(id, signalled);
    }
    [Fact] public async Task Sweep_leaves_a_row_a_worker_still_owns_alone() {
        SeedItem(QueueStatus.Queued, withMapping: true); var claimed = await _queue.ClaimNextAsync(); var swept = await _queue.SweepOrphanedAsync(); Assert.Equal(0, swept);
        using var db = _db.NewContext();
        Assert.Equal(QueueStatus.FetchingPages, db.DownloadQueue.Single(q => q.Id == claimed).Status);
    }
    [Fact] public async Task Sweep_leaves_a_row_completed_between_snapshot_and_update_completed() {
        var id = SeedItem(QueueStatus.Downloading, withMapping: true);
        var queue = new DownloadQueueService(ScopeFactoryWith(new CompleteBeforeUpdate(id)), new StoppedClock(T0), Sources.SingleChapterResolver(null, "fake"), NullLogger<DownloadQueueService>.Instance);
        var swept = await queue.SweepOrphanedAsync(); Assert.Equal(0, swept);
        using var db = _db.NewContext();
        Assert.Equal(QueueStatus.Completed, db.DownloadQueue.Single(q => q.Id == id).Status);
    }
    private IServiceScopeFactory ScopeFactoryWith(IInterceptor interceptor) {
        var options = new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(interceptor).Options; var services = new ServiceCollection(); services.AddScoped(_ => new MakiDbContext(options));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }
    private sealed class CompleteBeforeUpdate(int id) : DbCommandInterceptor {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) {
            if (command.CommandText.TrimStart().StartsWith("UPDATE \"DownloadQueue\"")) {
                await using var worker = command.Connection!.CreateCommand();
                worker.Transaction = command.Transaction;
                worker.CommandText = $"UPDATE \"DownloadQueue\" SET \"Status\" = {(int)QueueStatus.Completed} WHERE \"Id\" = {id}";
                await worker.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }
    [Fact] public async Task CancelWork_racing_the_claim_flip_is_not_lost() {
        var id = SeedItem(QueueStatus.Queued, withMapping: true); DownloadQueueService? queue = null;
        queue = new DownloadQueueService(ScopeFactoryWith(new CancelDuringFlip(id, () => queue!)), new StoppedClock(T0), Sources.SingleChapterResolver(null, "fake"), NullLogger<DownloadQueueService>.Instance);
        var claimed = await queue.ClaimNextAsync(); Assert.Equal(id, claimed); Assert.True(queue.WorkCancellationToken(id).IsCancellationRequested);
    }
    private sealed class CancelDuringFlip(int id, Func<DownloadQueueService> queue) : DbCommandInterceptor {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) {
            if (command.CommandText.TrimStart().StartsWith("UPDATE \"DownloadQueue\"")) { queue().CancelWork(id); }
            return ValueTask.FromResult(result);
        }
    }
    [Fact] public async Task A_row_is_not_claimed_before_its_NextAttempt_even_with_no_cooldown_in_memory() {
        var clock = new StoppedClock(T0); var queue = new DownloadQueueService(_db.ScopeFactory(), clock, Sources.SingleChapterResolver(null, "fake"), NullLogger<DownloadQueueService>.Instance);
        var id = SeedItem(QueueStatus.RateLimited, withMapping: true); SetNextAttempt(id, T0.AddMinutes(10).UtcDateTime); Assert.Null(await queue.ClaimNextAsync()); clock.Now = T0.AddMinutes(11);
        Assert.Equal(id, await queue.ClaimNextAsync());
    }
    [Fact] public async Task Startup_recovery_keeps_a_rate_limited_row_parked_until_its_NextAttempt() {
        var clock = new StoppedClock(T0); var queue = new DownloadQueueService(_db.ScopeFactory(), clock, Sources.SingleChapterResolver(null, "cooling"), NullLogger<DownloadQueueService>.Instance);
        var id = SeedItem(QueueStatus.RateLimited, withMapping: true, sourceName: "cooling"); var other = SeedItem(QueueStatus.Queued, withMapping: true, sourceName: "cooling", sortOrder: 1);
        SetNextAttempt(id, T0.AddMinutes(10).UtcDateTime);
        var worker = new DownloadWorkerHostedService(queue, new DownloadBatchNotifier(new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(), clock, NullLogger<DownloadBatchNotifier>.Instance), _db.ScopeFactory(), NullLogger<DownloadWorkerHostedService>.Instance);
        await worker.RecoverAsync(CancellationToken.None);
        using (var db = _db.NewContext()) { Assert.Equal(QueueStatus.RateLimited, db.DownloadQueue.Single(q => q.Id == id).Status); }
        Assert.NotNull(queue.CooldownUntil("cooling")); Assert.Null(await queue.ClaimNextAsync()); clock.Now = T0.AddMinutes(11); Assert.Equal(id, await queue.ClaimNextAsync()); Assert.Equal(other, await queue.ClaimNextAsync());
    }
    private void SetNextAttempt(int id, DateTime at) { using var db = _db.NewContext(); db.DownloadQueue.Single(q => q.Id == id).NextAttempt = at; db.SaveChanges(); }
    [Fact] public async Task Releasing_a_claim_makes_the_row_sweepable_again() { SeedItem(QueueStatus.Queued, withMapping: true); var claimed = await _queue.ClaimNextAsync(); _queue.ReleaseClaim(claimed!.Value); Assert.Equal(1, await _queue.SweepOrphanedAsync()); }
    [Fact] public async Task Sweep_ignores_torrent_items() {
        var seriesId = _db.SeedSeries(); int id;
        using (var db = _db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = seriesId, Protocol = AcquisitionProtocol.Torrent, Status = QueueStatus.Downloading, QueuedAt = T0.UtcDateTime };
            db.DownloadQueue.Add(item); db.SaveChanges(); id = item.Id;
        }
        Assert.Equal(0, await _queue.SweepOrphanedAsync());
        using var check = _db.NewContext();
        Assert.Equal(QueueStatus.Downloading, check.DownloadQueue.Single(q => q.Id == id).Status);
    }
    [Fact] public async Task Sweep_fails_a_resolving_row_with_nothing_to_resolve() {
        var seriesId = _db.SeedSeries(); int id;
        using (var db = _db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = seriesId, ChapterId = null, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Resolving, QueuedAt = T0.UtcDateTime };
            db.DownloadQueue.Add(item); db.SaveChanges(); id = item.Id;
        }
        await _queue.SweepOrphanedAsync();
        using var check = _db.NewContext();
        Assert.Equal(QueueStatus.Failed, check.DownloadQueue.Single(q => q.Id == id).Status); Assert.Equal(0, await _queue.SweepOrphanedAsync());
    }
}
