namespace Maki.Api.Host.Tests;
[Collection(ConfigDirCollection.Name)]
public class ChapterDownloadProcessorGhostChapterTests : IDisposable {
    private readonly UpgradeWorld _world = new();
    private readonly int _chapterId;
    private readonly Pages _official = new();
    private int _aggregatorCalls;
    public ChapterDownloadProcessorGhostChapterTests() {
        _world.Seed();
        Directory.CreateDirectory(_world.Library);
        using (var db = _world.Db.NewContext()) { db.SourceMappings.Single(m => m.Id == _world.OfficialMappingId).Priority = 1; db.SourceMappings.Single(m => m.Id == _world.AggMappingId).Priority = 2; db.SaveChanges(); }
        (_chapterId, _) = _world.Chapter(1, withFile: false);
        _world.OfficialListing = id => [new SourceChapter(UpgradeWorld.Official, id, "o1", "1", 1m, null, null, "en", null)];
        _world.OfficialPages = UpgradeWorld.UrlPages(20);
        _world.PageHttp = _official;
        var pages = UpgradeWorld.InlinePages(12, 700);
        _world.AggListing = id => [new SourceChapter(UpgradeWorld.Agg, id, "a1", "1", 1m, null, null, "en", null)];
        _world.AggPages = chapter => { Interlocked.Increment(ref _aggregatorCalls); return pages(chapter); };
    }
    public void Dispose() => _world.Dispose();
    private sealed class Pages : IHttpClientFactory {
        public HttpStatusCode Status { get; set; } = Forbidden;
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(Pages owner) : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
                Interlocked.Increment(ref owner.Requests);
                return FromResult(new HttpResponseMessage(owner.Status) { Content = new ByteArrayContent(new byte[5051]) });
            }
        }
    }
    [Fact] public async Task A_placeholder_moves_to_the_next_source_on_the_first_attempt() {
        var id = Enqueue();
        await _world.ProcessAsync(id);
        using var check = _world.Db.NewContext();
        var row = check.DownloadQueue.Single(q => q.Id == id);
        True(row.Status == QueueStatus.Completed, $"{row.Status} {row.ErrorKey} {row.ErrorMessage}");
        Equal(_world.AggMappingId, row.SourceMappingId);
        Equal(0, row.RetryCount);
        Equal(1, _aggregatorCalls);
        InRange(_official.Requests, Maki.Core.Download.GhostChapter.MaxFailures, Maki.Core.Download.GhostChapter.MaxFailures + 4);
        var failure = Single(check.SourceFailures);
        Equal(_world.OfficialMappingId, failure.SourceMappingId);
        Equal(DownloadFailureReason.GhostChapter, failure.ErrorKey);
    }
    [Fact] public async Task A_source_this_download_already_left_does_not_count_as_listing_the_chapter() {
        _world.AggPages = UpgradeWorld.UrlPages(3);
        var id = Enqueue();
        await _world.ProcessAsync(id);
        using var check = _world.Db.NewContext();
        var row = check.DownloadQueue.Single(q => q.Id == id);
        Equal(QueueStatus.Failed, row.Status);
        Equal(DownloadFailureReason.GhostChapter, row.ErrorKey);
        Equal(_world.AggMappingId, row.SourceMappingId);
        Equal(2, check.SourceFailures.Count(f => f.ErrorKey == DownloadFailureReason.GhostChapter));
    }
    [Fact] public async Task A_fallback_that_does_not_list_the_chapter_keeps_the_placeholder_reason() {
        _world.AggListing = _ => [];
        var id = Enqueue();
        await _world.ProcessAsync(id);
        using var check = _world.Db.NewContext();
        var row = check.DownloadQueue.Single(q => q.Id == id);
        Equal(QueueStatus.Failed, row.Status);
        Equal(DownloadFailureReason.GhostChapter, row.ErrorKey);
        StartsWith("HTTP 403, 5051 B, ", row.ErrorMessage);
        Equal(0, _aggregatorCalls);
    }
    [Fact] public async Task With_no_other_source_the_row_fails_as_a_placeholder() {
        DisableAggregator();
        var id = Enqueue();
        await _world.ProcessAsync(id);
        using var check = _world.Db.NewContext();
        var row = check.DownloadQueue.Single(q => q.Id == id);
        Equal(QueueStatus.Failed, row.Status);
        Equal(DownloadFailureReason.GhostChapter, row.ErrorKey);
        Contains("HTTP 403", row.ErrorMessage);
        NotNull(row.NextAttempt);
    }
    [Fact] public async Task Three_pages_are_a_placeholder_only_when_no_other_source_lists_the_chapter() {
        _world.OfficialPages = UpgradeWorld.UrlPages(3);
        var listedElsewhere = Enqueue();
        await _world.ProcessAsync(listedElsewhere);
        DisableAggregator();
        using (var db = _world.Db.NewContext()) { db.DownloadQueue.Single(q => q.Id == listedElsewhere).Status = QueueStatus.Cancelled; db.SaveChanges(); }
        var soleSource = Enqueue();
        await _world.ProcessAsync(soleSource);
        using var check = _world.Db.NewContext();
        var first = check.DownloadQueue.Single(q => q.Id == listedElsewhere);
        Equal(DownloadFailureReason.SourceRejected, first.ErrorKey);
        Equal(_world.OfficialMappingId, first.SourceMappingId);
        Equal(0, _aggregatorCalls);
        Equal(DownloadFailureReason.GhostChapter, check.DownloadQueue.Single(q => q.Id == soleSource).ErrorKey);
    }
    [Fact] public async Task A_uniform_5xx_stays_on_its_source() {
        _official.Status = InternalServerError;
        var id = Enqueue();
        await _world.ProcessAsync(id);
        using var check = _world.Db.NewContext();
        var row = check.DownloadQueue.Single(q => q.Id == id);
        Equal(QueueStatus.Failed, row.Status);
        Equal(DownloadFailureReason.SourceError, row.ErrorKey);
        Equal(_world.OfficialMappingId, row.SourceMappingId);
        Equal(0, _aggregatorCalls);
        InRange(_official.Requests, 1, 4);
    }
    public static TheoryData<string> ProtectedDownloads => new() { "pinned", "health repair", "upgrade" };
    [Theory] [MemberData(nameof(ProtectedDownloads))]
    public async Task A_download_tied_to_its_source_is_not_moved_to_another_one(string kind) {
        var id = Enqueue(item => { switch (kind) { case "pinned": item.PreferredMappingId = _world.OfficialMappingId; break; case "health repair": item.HealthOperationId = SeedHealthRepair(); item.SourceMappingId = _world.OfficialMappingId; item.SourceChapterId = "o1"; break; default: item.UpgradeInfoJson = "{}"; break; } });
        await _world.ProcessAsync(id);
        using var check = _world.Db.NewContext();
        var row = check.DownloadQueue.Single(q => q.Id == id);
        Equal(QueueStatus.Failed, row.Status);
        Equal(DownloadFailureReason.GhostChapter, row.ErrorKey);
        Equal(0, _aggregatorCalls);
    }
    private void DisableAggregator() { using var db = _world.Db.NewContext(); db.SourceMappings.Single(m => m.Id == _world.AggMappingId).Enabled = false; db.SaveChanges(); }
    private int Enqueue(Action<DownloadQueueItem>? configure = null) {
        using var db = _world.Db.NewContext();
        var item = new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = _chapterId, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Queued, QueuedAt = DateTime.UtcNow };
        configure?.Invoke(item);
        db.DownloadQueue.Add(item);
        db.SaveChanges();
        return item.Id;
    }
    private int SeedHealthRepair() {
        using var db = _world.Db.NewContext();
        var file = new HealthFile { RootFolderId = db.Series.Single(s => s.Id == _world.SeriesId).RootFolderId, SeriesId = _world.SeriesId, RelativePath = "repair.cbz" };
        db.HealthFiles.Add(file);
        db.SaveChanges();
        var operation = new HealthOperation { Kind = "repair", Status = "downloading", FileId = file.Id, Version = file.Version, UserId = 1 };
        db.HealthOperations.Add(operation);
        db.SaveChanges();
        return operation.Id;
    }
}
