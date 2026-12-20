using Maki.Api.Localization;
namespace Maki.Api.Tests;
public sealed class ReaderPdfPageTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly string _configDir;
    private readonly AppPaths _paths;
    private readonly string _root =
        Combine(GetTempPath(), "maki-reader-pdf-" + Guid.NewGuid().ToString("N")[..8]);
    public ReaderPdfPageTests() { Directory.CreateDirectory(_root); _configDir = Combine(GetTempPath(), "maki-reader-pdf-config", Guid.NewGuid().ToString("N")); _paths = new AppPaths(_configDir); }
    public void Dispose() { _db.Dispose(); if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); if (Directory.Exists(_configDir)) Directory.Delete(_configDir, recursive: true); }
    private int _chapterFileId;
    private int SeedPdfChapter() {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Look Back", SortTitle = "look back", FolderName = "Look Back", RootFolderId = root.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var pdfPath = Combine(_root, "Look Back.pdf");
        PdfFixture.Write(pdfPath, count: 3);
        var file = new ChapterFile { SeriesId = series.Id, RelativePath = "Look Back.pdf", Size = new FileInfo(pdfPath).Length, SourceName = "test", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        _chapterFileId = file.Id;
        var chapter = new Chapter { SeriesId = series.Id, Number = 1, IsOneShot = true, ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }
    private readonly RecordingAchievementQueue _queue = new();
    private sealed class RecordingAchievementQueue() : AchievementEvaluationQueue(null!, NullLogger<AchievementEvaluationQueue>.Instance) {
        public List<int> Enqueued { get; } = [];
        public override void Enqueue(int userId) => Enqueued.Add(userId);
    }
    private static ReaderService Reader(MakiDbContext db) => new(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!, new ReadingSessionService(db), NullLogger<ReaderService>.Instance);
    private ReaderController Controller(MakiDbContext db) => new(Loc, db, Reader(db), new ReaderThumbnailCache(_paths, Reader(db), NullLogger<ReaderThumbnailCache>.Instance), null!, null!, null!, _queue, _paths, null!, null!, null!) {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };
    [Fact] public async Task PageOneOfAPdfChapterRendersAsAnImage() { var chapterId = SeedPdfChapter(); using var db = _db.NewContext(); var result = await Controller(db).Page(chapterId, 0, default); var file = IsAssignableFrom<FileResult>(result); Equal("image/jpeg", file.ContentType); }
    [Fact] public async Task ACompletingSaveFromAStaleManifestEchoesThePageThatWasStored() {
        var chapterId = SeedPdfChapter();
        using var db = _db.NewContext(1);
        var result = await Controller(db).SaveProgress(chapterId, new SaveProgressRequest(PageIndex: 99, Completed: true, Seconds: null, Final: null), default);
        var ok = IsType<OkObjectResult>(result);
        Equal(2, ok.Value!.GetType().GetProperty("pageIndex")!.GetValue(ok.Value));
    }
    [Fact] public async Task ACompletingSaveQueuesTheAchievementCheckInsteadOfRunningItInline() {
        var chapterId = SeedPdfChapter();
        using var db = _db.NewContext(1);
        var result = await Controller(db).SaveProgress(chapterId, new SaveProgressRequest(PageIndex: 2, Completed: true, Seconds: null, Final: null), default);
        var ok = IsType<OkObjectResult>(result);
        Null(ok.Value!.GetType().GetProperty("unlocked"));
        Equal([1], _queue.Enqueued);
    }
    [Fact] public async Task APositionSaveThatDoesNotFinishTheChapterQueuesNothing() { var chapterId = SeedPdfChapter(); using var db = _db.NewContext(1); await Controller(db).SaveProgress(chapterId, new SaveProgressRequest(PageIndex: 0, Completed: null, Seconds: null, Final: null), default); Empty(_queue.Enqueued); }
    [Fact] public async Task APageIndexPastTheDocumentsPageCountIsNotFound() { var chapterId = SeedPdfChapter(); using var db = _db.NewContext(); var result = await Controller(db).Page(chapterId, 8, default); NotFoundRes(result); }
    [Fact] public async Task APageRequestCachesTheFullRenderOnDisk() {
        var chapterId = SeedPdfChapter();
        using var db = _db.NewContext();
        await Controller(db).Page(chapterId, 0, default);
        var dir = Combine(_paths.ReaderCacheDir, _chapterFileId.ToString());
        Single(Directory.Exists(dir) ? Directory.GetFiles(dir, "*.full.jpg") : []);
    }
    [Fact] public async Task AThumbnailRequestAfterAPageRequestDoesNotTouchTheCachedFullRender() {
        var chapterId = SeedPdfChapter();
        using var db = _db.NewContext();
        var controller = Controller(db);
        await controller.Page(chapterId, 0, default);
        var dir = Combine(_paths.ReaderCacheDir, _chapterFileId.ToString());
        var cached = Directory.GetFiles(dir, "*.full.jpg").Single();
        var before = new FileInfo(cached);
        var beforeWrite = before.LastWriteTimeUtc;
        var beforeLength = before.Length;
        await controller.Thumbnail(chapterId, 0, default);
        var after = new FileInfo(cached);
        Equal(beforeWrite, after.LastWriteTimeUtc);
        Equal(beforeLength, after.Length);
    }
    [Fact] public async Task ConcurrentRequestsForTheSamePageAllSucceed() {
        var chapterId = SeedPdfChapter();
        var results = await WhenAll(Enumerable.Range(0, 8).Select(async _ => { using var db = _db.NewContext(); return await Controller(db).Page(chapterId, 0, default); }));
        foreach (var result in results) { var file = IsAssignableFrom<FileResult>(result); Equal("image/jpeg", file.ContentType); }
    }
}
