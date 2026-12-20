namespace Maki.Api.Tests;
public class DownloadQueuePriorityTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly DownloadQueueService _queue;
    public DownloadQueuePriorityTests() { _queue = new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, Sources.SingleChapterResolver(null, "a"), NullLogger<DownloadQueueService>.Instance); }
    public void Dispose() => _db.Dispose();
    private int SeedItem(QueuePriority priority, int sortOrder, QueueStatus status = QueueStatus.Queued) {
        var seriesId = _db.SeedSeries(mappings: [new SourceMapping { SourceName = "a", SourceSeriesId = "s", Url = "https://a.test", Priority = 1 }]);
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1m, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        var item = new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapter.Id, Protocol = AcquisitionProtocol.Scraper, Status = status, SourceMappingId = db.SourceMappings.Single(m => m.SeriesId == seriesId).Id, SortOrder = sortOrder, Priority = priority, QueuedAt = DateTime.UtcNow, };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }
    private DownloadQueueItem Row(int id) { return _db.Query(db => db.DownloadQueue.Single(q => q.Id == id));}
    private (int SeriesId, List<int> ChapterIds) SeedChapters(int count) {
        var seriesId = _db.SeedSeries(mappings: [new SourceMapping { SourceName = "a", SourceSeriesId = "s", Url = "https://a.test", Priority = 1 }]);
        using var db = _db.NewContext();
        var chapters = Enumerable.Range(1, count).Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en" }).ToList();
        db.Chapters.AddRange(chapters);
        db.SaveChanges();
        return (seriesId, chapters.Select(c => c.Id).ToList());
    }
    [Theory] [InlineData(DownloadOrigin.MonitorRefresh, false, QueuePriority.High)]
    [InlineData(DownloadOrigin.SmartDownload, true, QueuePriority.High)]
    [InlineData(DownloadOrigin.Manual, false, QueuePriority.High)]
    [InlineData(DownloadOrigin.Manual, true, QueuePriority.Low)]
    [InlineData(DownloadOrigin.Upgrade, false, QueuePriority.Low)]
    [InlineData(DownloadOrigin.RequestApproval, true, QueuePriority.Normal)]
    public void Each_origin_takes_its_class(DownloadOrigin origin, bool bulk, QueuePriority expected) => Equal(expected, QueuePriorities.For(origin, bulk));
    [Fact] public async Task A_new_release_is_claimed_before_an_older_backlog() {
        var backlog = SeedItem(QueuePriority.Low, sortOrder: 1);
        var normal = SeedItem(QueuePriority.Normal, sortOrder: 2);
        Equal(SeedItem(QueuePriority.High, sortOrder: 500), await _queue.ClaimNextAsync());
        Equal(normal, await _queue.ClaimNextAsync());
        Equal(backlog, await _queue.ClaimNextAsync());
    }
    [Fact] public async Task A_bulk_manual_enqueue_is_backlog_and_a_single_one_is_not() {
        var (_, many) = SeedChapters(3);
        var (_, one) = SeedChapters(1);
        var bulk = await _queue.EnqueueChaptersAsync(many, DownloadOrigin.Manual, null);
        var single = await _queue.EnqueueChaptersAsync(one, DownloadOrigin.Manual, null);
        All(bulk.Queued, item => Equal(QueuePriority.Low, Row(item.Id).Priority));
        Equal(QueuePriority.High, Row(Single(single.Queued).Id).Priority);
    }
    private int QueueRow(int seriesId, int chapterId, QueuePriority priority) {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapterId, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Queued, Priority = priority, QueuedAt = DateTime.UtcNow, };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }
    [Fact] public async Task Clicking_a_chapter_already_in_the_backlog_raises_it() {
        var (seriesId, chapters) = SeedChapters(2);
        var other = QueueRow(seriesId, chapters[0], QueuePriority.Low);
        var target = QueueRow(seriesId, chapters[1], QueuePriority.Low);
        Null(await _queue.EnqueueChapterAsync(chapters[1], origin: DownloadOrigin.Manual));
        Equal(QueuePriority.High, Row(target).Priority);
        Equal(QueuePriority.Low, Row(other).Priority);
    }
    [Fact] public async Task A_backlog_enqueue_never_lowers_a_row_and_raises_none_above_its_class() {
        var (seriesId, chapters) = SeedChapters(3);
        var clicked = QueueRow(seriesId, chapters[0], QueuePriority.High);
        var upgrade = QueueRow(seriesId, chapters[1], QueuePriority.Low);
        await _queue.EnqueueChaptersAsync(chapters, DownloadOrigin.Manual, null);
        Equal(QueuePriority.High, Row(clicked).Priority);
        Equal(QueuePriority.Low, Row(upgrade).Priority);
    }
    [Fact] public async Task A_new_release_for_a_chapter_in_the_backlog_raises_it() { var (seriesId, chapters) = SeedChapters(2); var queued = QueueRow(seriesId, chapters[1], QueuePriority.Low); await _queue.EnqueueChaptersAsync(chapters, DownloadOrigin.MonitorRefresh, null); Equal(QueuePriority.High, Row(queued).Priority); }
    [Fact]
    public async Task Move_to_top_promotes_the_row_to_high() { var release = SeedItem(QueuePriority.High, sortOrder: 0); var backlog = SeedItem(QueuePriority.Low, sortOrder: 1); await _queue.ReorderAsync([backlog, release], movedId: backlog); Equal(QueuePriority.High, Row(backlog).Priority); Equal(backlog, await _queue.ClaimNextAsync()); }
    [Fact] public async Task A_row_moved_across_a_class_takes_the_class_of_the_row_above_it() {
        var high = SeedItem(QueuePriority.High, sortOrder: 0);
        var normal = SeedItem(QueuePriority.Normal, sortOrder: 1);
        var low = SeedItem(QueuePriority.Low, sortOrder: 2);
        await _queue.ReorderAsync([normal, high, low], movedId: high);
        Equal(QueuePriority.Normal, Row(high).Priority);
        await _queue.ReorderAsync([normal, low, high], movedId: low);
        Equal(QueuePriority.Normal, Row(low).Priority);
        Equal(normal, await _queue.ClaimNextAsync());
        Equal(low, await _queue.ClaimNextAsync());
        Equal(high, await _queue.ClaimNextAsync());
    }
    [Fact]
    public async Task A_moved_row_missing_from_a_stale_list_keeps_its_class() { var high = SeedItem(QueuePriority.High, sortOrder: 0); var normal = SeedItem(QueuePriority.Normal, sortOrder: 1); var low = SeedItem(QueuePriority.Low, sortOrder: 5); await _queue.ReorderAsync([high, normal], movedId: low); Equal(QueuePriority.Low, Row(low).Priority); }
    [Fact] public async Task A_parked_import_above_a_moved_row_does_not_lend_it_its_class() {
        var parked = SeedItem(QueuePriority.Low, sortOrder: 0, QueueStatus.AwaitingImport);
        var first = SeedItem(QueuePriority.High, sortOrder: 1);
        var second = SeedItem(QueuePriority.High, sortOrder: 2);
        await _queue.ReorderAsync([parked, second, first], movedId: second);
        Equal(QueuePriority.High, Row(second).Priority);
        Equal(second, await _queue.ClaimNextAsync());
    }
    private sealed class CompleteBeforeSecondRead(int itemId) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor {
        private int _reads;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken ct = default) {
            if (command.CommandText.Contains("\"DownloadQueue\"", Ordinal) && ++_reads == 2) {
                using var finish = command.Connection!.CreateCommand();
                finish.Transaction = command.Transaction;
                finish.CommandText = "UPDATE \"DownloadQueue\" SET \"Status\" = $status WHERE \"Id\" = $id";
                var status = finish.CreateParameter();
                status.ParameterName = "$status";
                status.Value = (int)QueueStatus.Completed;
                finish.Parameters.Add(status);
                var id = finish.CreateParameter();
                id.ParameterName = "$id";
                id.Value = itemId;
                finish.Parameters.Add(id);
                finish.ExecuteNonQuery();
            }
            return ValueTask.FromResult(result);
        }
    }
    private sealed class InterceptedScopes(TestDb db, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor interceptor) : IServiceScopeFactory {
        public IServiceScope CreateScope() => new Scope(new MakiDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<MakiDbContext>(db.Options).AddInterceptors(interceptor).Options));
        private sealed class Scope(MakiDbContext context) : IServiceScope, IServiceProvider { public IServiceProvider ServiceProvider => this; public object? GetService(Type serviceType) => serviceType == typeof(MakiDbContext) ? context : null; public void Dispose() => context.Dispose(); }
    }
    [Fact] public async Task A_shown_row_that_finishes_mid_reorder_is_left_out() {
        var first = SeedItem(QueuePriority.Normal, sortOrder: 0);
        var finishing = SeedItem(QueuePriority.Normal, sortOrder: 1);
        var last = SeedItem(QueuePriority.Normal, sortOrder: 2);
        var queue = new DownloadQueueService(new InterceptedScopes(_db, new CompleteBeforeSecondRead(finishing)), TimeProvider.System, Sources.SingleChapterResolver(null, "a"), NullLogger<DownloadQueueService>.Instance);
        await queue.ReorderAsync([last, finishing, first]);
        Equal(QueueStatus.Completed, Row(finishing).Status);
        True(Row(last).SortOrder < Row(first).SortOrder);
    }
    [Fact] public async Task A_reorder_of_the_first_page_keeps_every_row_past_it_behind() {
        var high1 = SeedItem(QueuePriority.High, sortOrder: 50);
        var high2 = SeedItem(QueuePriority.High, sortOrder: 51);
        var normal1 = SeedItem(QueuePriority.Normal, sortOrder: 1);
        var pastThePage = SeedItem(QueuePriority.Normal, sortOrder: 2);
        await _queue.ReorderAsync([high2, high1, normal1], movedId: high2);
        Equal([high2, high1, normal1, pastThePage], new[] { high1, high2, normal1, pastThePage }.OrderBy(id => Row(id).SortOrder).ToArray());
        Equal(4, new[] { high1, high2, normal1, pastThePage }.Select(id => Row(id).SortOrder).Distinct().Count());
    }
    [Fact] public async Task A_reorder_without_a_moved_row_keeps_every_class() { var high = SeedItem(QueuePriority.High, sortOrder: 0); var low = SeedItem(QueuePriority.Low, sortOrder: 1); await _queue.ReorderAsync([low, high]); Equal(QueuePriority.Low, Row(low).Priority); Equal(high, await _queue.ClaimNextAsync()); }
    [Fact] public async Task A_claim_stamps_when_the_download_started() { var id = SeedItem(QueuePriority.Normal, sortOrder: 0); Equal(id, await _queue.ClaimNextAsync()); NotNull(Row(id).StartedAt); }
}
