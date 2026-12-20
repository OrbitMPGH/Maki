namespace Maki.Api.Tests;
public class ChapterDownloadActionsTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly DownloadBatchNotifier _batches = new(new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(), new TestUserLocaleResolver(), TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
    public void Dispose() { _batches.Dispose(); _db.Dispose(); }
    private DownloadQueueService Queue() {
        var registry = new SourceRegistry([new FakeSource { Name = "fake", OnListChapters = _ => [.. Enumerable.Range(1, 40).Select(n => new FakeSource { Name = "fake" }.Chapter(n))], }]);
        return new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, Sources.Resolver(registry), NullLogger<DownloadQueueService>.Instance);
    }
    private int SeedSeries() => _db.SeedSeries(mappings: new SourceMapping { SourceName = "fake", SourceSeriesId = "series", Url = "u", Enabled = true });
    private void SeedChapters(int seriesId, decimal[] numbers, decimal[]? unwanted = null, decimal[]? onDisk = null) {
        using var db = _db.NewContext();
        foreach (var n in numbers) {
            int? fileId = null;
            if (onDisk?.Contains(n) == true) {
                var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"ch-{n}.cbz", DateAdded = DateTime.UtcNow };
                db.ChapterFiles.Add(file); db.SaveChanges(); fileId = file.Id;
            }
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = n, Language = "en", Wanted = unwanted?.Contains(n) != true, ChapterFileId = fileId, });
        }
        db.SaveChanges();
    }
    private List<decimal?> QueuedNumbers(int seriesId) {
        using var db = _db.NewContext();
        return
        [.. db.DownloadQueue.Where(q => q.SeriesId == seriesId).Join(db.Chapters, q => q.ChapterId, c => c.Id, (q, c) => new { q.Id, c.Number }).OrderBy(x => x.Id).Select(x => x.Number)];
    }
    private SeriesController SeriesController(DownloadQueueService queue) => new(localizer: new TestLocalizer(), db: _db.NewContext(), coverService: null!, chapterSyncService: null!, cbzLinkService: null!, relinkPlanner: null!, seriesCreation: null!, seriesRename: null!, metadataRefresh: null!, downloadQueue: queue, downloadBatches: _batches, appSettings: null!, kavitaScans: null!,
        scrobbler: null!,
        stats: null!,
        mangaBakaStore: null!,
        similarSeries: null!,
        recommendationFeedback: null!,
        readingProfiles: null!,
        readingTimeEstimates: null!,
        sourceAvailability: null!,
        currentUser: new TestCurrentUser(1),
        userSettings: null!,
        notifications: null!,
        locales: null!,
        logger: NullLogger<SeriesController>.Instance);
    private ChapterController ChapterController(DownloadQueueService queue) => new(new TestLocalizer(), _db.NewContext(), queue, null!, new SourceRegistry([]), new SourceAvailability(new FakeAppSettings(), new SourceRegistry([])), new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance), _batches, new TestCurrentUser(1), NullLogger<ChapterController>.Instance);
    [Fact] public async Task Download_next_takes_the_lowest_numbered_wanted_chapters() {
        var seriesId = SeedSeries(); SeedChapters(seriesId, [5m, 1m, 3m, 2m, 4m]); var result = await SeriesController(Queue()).DownloadNext(seriesId, new Controllers.SeriesController.DownloadNextRequest(3), CancellationToken.None);
        Assert.IsType<OkObjectResult>(result); Assert.Equal([1m, 2m, 3m], QueuedNumbers(seriesId));
    }
    [Fact] public async Task Download_next_skips_unwanted_and_already_downloaded_chapters() {
        var seriesId = SeedSeries(); SeedChapters(seriesId, [1m, 2m, 3m, 4m], unwanted: [2m], onDisk: [1m]);
        await SeriesController(Queue()).DownloadNext(seriesId, new Controllers.SeriesController.DownloadNextRequest(10), CancellationToken.None); Assert.Equal([3m, 4m], QueuedNumbers(seriesId));
    }
    [Fact] public async Task Download_next_rejects_a_count_below_one() {
        var seriesId = SeedSeries(); SeedChapters(seriesId, [1m]); var result = await SeriesController(Queue()).DownloadNext(seriesId, new Controllers.SeriesController.DownloadNextRequest(0), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result); Assert.Empty(QueuedNumbers(seriesId));
    }
    [Fact] public async Task Download_next_on_a_missing_series_is_a_404() { var result = await SeriesController(Queue()).DownloadNext(9999, new Controllers.SeriesController.DownloadNextRequest(5), CancellationToken.None); Assert.IsType<NotFoundResult>(result); }
    [Fact] public async Task Bulk_download_queues_the_selection_including_unwanted_chapters() {
        var seriesId = SeedSeries(); SeedChapters(seriesId, [1m, 2m, 3m], unwanted: [2m]); int[] ids;
        using (var db = _db.NewContext()) { ids = [.. db.Chapters.Where(c => c.SeriesId == seriesId).OrderBy(c => c.Number).Select(c => c.Id)]; }
        var result = await ChapterController(Queue()).DownloadBulk(new DownloadChaptersRequest(ids), CancellationToken.None); Assert.IsType<OkObjectResult>(result); Assert.Equal([1m, 2m, 3m], QueuedNumbers(seriesId));
    }
    [Fact] public async Task Bulk_download_ignores_chapters_that_are_already_on_disk() {
        var seriesId = SeedSeries(); SeedChapters(seriesId, [1m, 2m], onDisk: [1m]); int[] ids;
        using (var db = _db.NewContext()) { ids = [.. db.Chapters.Where(c => c.SeriesId == seriesId).Select(c => c.Id)]; }
        await ChapterController(Queue()).DownloadBulk(new DownloadChaptersRequest(ids), CancellationToken.None); Assert.Equal([2m], QueuedNumbers(seriesId));
    }
    [Fact] public async Task Search_missing_queues_every_wanted_chapter_in_number_order() {
        var seriesId = SeedSeries(); SeedChapters(seriesId, [3m, 1m, 4m, 2m], unwanted: [4m], onDisk: [1m]); var result = await SeriesController(Queue()).SearchMissing(seriesId, CancellationToken.None);
        Assert.IsType<OkObjectResult>(result); Assert.Equal([2m, 3m], QueuedNumbers(seriesId));
    }
    [Fact] public async Task Bulk_download_rejects_an_empty_selection() { var result = await ChapterController(Queue()).DownloadBulk(new DownloadChaptersRequest([]), CancellationToken.None); Assert.IsType<BadRequestObjectResult>(result); }
}
