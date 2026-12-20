namespace Maki.Api.Tests;
public class DownloadQueueServiceTests : IDisposable {
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly TestDb _db = new();
    private readonly StoppedClock _clock = new(T0);
    private readonly DownloadQueueService _queue;
    public DownloadQueueServiceTests() => _queue = new DownloadQueueService(_db.ScopeFactory(), _clock, Sources.SingleChapterResolver(null, "fake", "low", "high"), NullLogger<DownloadQueueService>.Instance);
    public void Dispose() => _db.Dispose();
    private (int SeriesId, int ChapterId) SeedChapter(params SourceMapping[] mappings) {
        var seriesId = _db.SeedSeries(mappings: mappings);
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1m, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return (seriesId, chapter.Id);
    }
    private static SourceMapping Mapping(string source, int priority = 1, bool enabled = true) => new() {
        SourceName = source,
        SourceSeriesId = "s",
        Url = $"https://{source}.test",
        Priority = priority,
        Enabled = enabled
    };
    private DownloadQueueItem SeedResolvingItem(int seriesId, int chapterId) {
        using var db = _db.NewContext();
        var item = new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapterId, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Resolving, QueuedAt = T0.UtcDateTime };
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item;
    }
    [Fact] public async Task Enqueue_creates_a_resolving_item_and_does_not_signal_the_channel_yet() {
        var (_, chapterId) = SeedChapter(Mapping("fake"));
        var item = await _queue.EnqueueChapterAsync(chapterId);
        NotNull(item);
        Equal(QueueStatus.Resolving, item!.Status);
        Null(item.SourceMappingId);
        Equal(AcquisitionProtocol.Scraper, item.Protocol);
        Equal(T0.UtcDateTime, item.QueuedAt);
    }
    [Fact] public void Cancel_work_cancels_an_active_item_token() { var cancellation = _queue.WorkCancellationToken(42); _queue.CancelWork(42); True(cancellation.IsCancellationRequested); }
    [Fact] public async Task Resolve_flips_a_resolving_item_to_queued_and_signals_the_channel() {
        var (seriesId, chapterId) = SeedChapter(Mapping("fake"));
        var item = SeedResolvingItem(seriesId, chapterId);
        await _queue.ResolveAndActivateAsync(item.Id, chapterId, default);
        using var db = _db.NewContext();
        var updated = db.DownloadQueue.Single(q => q.Id == item.Id);
        Equal(QueueStatus.Queued, updated.Status);
        NotNull(updated.SourceMappingId);
        True(_queue.Reader.TryRead(out var signalledId));
        Equal(item.Id, signalledId);
    }
    [Fact] public async Task Resolve_picks_the_lowest_priority_value_enabled_mapping() {
        var (seriesId, chapterId) = SeedChapter(Mapping("low", priority: 5), Mapping("high", priority: 1));
        var item = SeedResolvingItem(seriesId, chapterId);
        await _queue.ResolveAndActivateAsync(item.Id, chapterId, default);
        using var db = _db.NewContext();
        var updated = db.DownloadQueue.Single(q => q.Id == item.Id);
        var chosen = db.SourceMappings.Single(m => m.Id == updated.SourceMappingId);
        Equal("high", chosen.SourceName);
    }
    [Fact] public async Task Enqueue_is_idempotent_while_an_item_is_active() {
        var (_, chapterId) = SeedChapter(Mapping("fake"));
        var first = await _queue.EnqueueChapterAsync(chapterId);
        var second = await _queue.EnqueueChapterAsync(chapterId);
        NotNull(first);
        Null(second);
        using var db = _db.NewContext();
        Equal(1, db.DownloadQueue.Count(q => q.ChapterId == chapterId));
    }
    [Fact] public async Task A_finished_prior_attempt_does_not_block_re_enqueue() {
        var (seriesId, chapterId) = SeedChapter(Mapping("fake"));
        _db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = seriesId, ChapterId = chapterId, Status = QueueStatus.Completed, QueuedAt = T0.UtcDateTime });
});
        NotNull(await _queue.EnqueueChapterAsync(chapterId));
        using var check = _db.NewContext();
        Equal(2, check.DownloadQueue.Count(q => q.ChapterId == chapterId));
    }
    [Fact] public async Task Enqueuing_a_missing_chapter_throws() { var ex = await ThrowsAsync<EnqueueRefusedException>(() => _queue.EnqueueChapterAsync(999)); Equal("error.download.chapterGone", ex.Key); }
    [Fact] public async Task Enqueuing_with_no_enabled_mapping_throws() { var (_, chapterId) = SeedChapter(Mapping("fake", enabled: false)); var ex = await ThrowsAsync<EnqueueRefusedException>(() => _queue.EnqueueChapterAsync(chapterId)); Equal("error.download.noEnabledMapping", ex.Key); }
    [Fact] public async Task Globally_disabled_source_is_skipped_in_favour_of_the_next_mapping() {
        var (seriesId, chapterId) = SeedChapter(Mapping("off", priority: 1), Mapping("on", priority: 2));
        var item = SeedResolvingItem(seriesId, chapterId);
        var queue = new DownloadQueueService(_db.ScopeFactory(), _clock, Sources.SingleChapterResolver(Sources.Disabled("off"), "off", "on"), NullLogger<DownloadQueueService>.Instance);
        await queue.ResolveAndActivateAsync(item.Id, chapterId, default);
        using var check = _db.NewContext();
        var updated = check.DownloadQueue.Single(q => q.Id == item.Id);
        Equal("on", check.SourceMappings.Single(m => m.Id == updated.SourceMappingId).SourceName);
    }
    [Fact] public async Task Enqueuing_throws_when_every_mapping_is_globally_disabled() {
        var (_, chapterId) = SeedChapter(Mapping("off"));
        var queue = new DownloadQueueService(_db.ScopeFactory(), _clock, Sources.SingleChapterResolver(Sources.Disabled("off"), "off", "on"), NullLogger<DownloadQueueService>.Instance);
        await ThrowsAsync<EnqueueRefusedException>(() => queue.EnqueueChapterAsync(chapterId));
    }
    [Fact] public async Task Resolving_a_whole_series_lists_its_source_once() {
        var source = new FakeSource { Name = "fake", OnListChapters = _ => Enumerable.Range(1, 60).Select(n => new SourceChapter("fake", "s", n.ToString(), n.ToString(), n, null, null, "en", null)).ToList() };
        var queue = new DownloadQueueService(_db.ScopeFactory(), _clock, Sources.Resolver(new SourceRegistry([source])), NullLogger<DownloadQueueService>.Instance);
        var seriesId = _db.SeedSeries(mappings: [Mapping("fake")]);
        List<int> chapterIds;
        using (var db = _db.NewContext()) {
            var chapters = Enumerable.Range(1, 60).Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en" }).ToList();
            db.Chapters.AddRange(chapters);
            db.SaveChanges();
            chapterIds = chapters.Select(c => c.Id).ToList();
        }
        var items = chapterIds.Select(id => SeedResolvingItem(seriesId, id)).ToList();
        await WhenAll(items.Select((item, i) => queue.ResolveAndActivateAsync(item.Id, chapterIds[i], default)));
        Equal(1, source.ListCalls);
        using var check = _db.NewContext();
        All(check.DownloadQueue.Where(q => q.SeriesId == seriesId).ToList(), q => Equal(QueueStatus.Queued, q.Status));
    }
}
