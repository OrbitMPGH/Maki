namespace Maki.Api.Tests;
public sealed class KavitaReadImportTests : IDisposable {
    private const int TestUser = 1;
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private ExternalReadSyncService Service() => new(_db.ScopeFactory());
    private static KavitaProgress.KavitaChapterDto Chapter(double number, int pages, int pagesRead, bool special = false) => new(number, number, pages, pagesRead, special);
    private static List<KavitaProgress.KavitaVolumeDto> Volume(params KavitaProgress.KavitaChapterDto[] chapters) => [new(1, 1, chapters.Sum(c => c.Pages), chapters.Sum(c => c.PagesRead), chapters.ToList())];
    private static KavitaProgress.SeriesProgress Read(params decimal[] numbers) => KavitaProgress.Compute(Volume(numbers.Select(n => Chapter((double)n, 20, 20)).ToArray()));
    [Fact] public void OnlyFullyReadChaptersCount() { var progress = KavitaProgress.Compute(Volume(Chapter(1, 20, 20), Chapter(2, 20, 19), Chapter(3, 20, 0))); Equal([(1m, 1m)], progress.Chapters); }
    [Fact] public void SpecialsAndSentinelNumbersAreSkipped() { var progress = KavitaProgress.Compute(Volume(Chapter(5, 10, 10), Chapter(6, 10, 10, special: true), Chapter(100_000, 10, 10))); Equal([(5m, 5m)], progress.Chapters); }
    [Fact] public void ZeroPageChaptersAreNotRead() { Empty(KavitaProgress.Compute(Volume(Chapter(1, 0, 0))).Chapters); }
    [Fact] public async Task MarksOnlyDownloadedChaptersWithMatchingNumbers() {
        var seriesId = Seed((1m, true), (2m, true), (3m, false), (4m, true));
        Equal(2, await Service().MarkAsync(TestUser, seriesId, Read(1m, 2m, 3m), default));
        using var db = _db.NewContext();
        var rows = db.ChapterProgress.ToList();
        Equal(2, rows.Count);
        All(rows, r => True(r.Completed));
        All(rows, r => True(r.External));
    }
    [Fact] public async Task ImportIsIdempotent() {
        var seriesId = Seed((1m, true), (2m, true));
        Equal(2, await Service().MarkAsync(TestUser, seriesId, Read(1m, 2m), default));
        Equal(0, await Service().MarkAsync(TestUser, seriesId, Read(1m, 2m), default));
        using var db = _db.NewContext();
        Equal(2, db.ChapterProgress.Count());
    }
    [Fact] public async Task ImportCompletesAnInProgressChapterButKeepsItsPosition() {
        var seriesId = Seed((1m, true));
        _db.Do(db =>
{
db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = db.Chapters.Single().Id, PageIndex = 4, PageCount = 20, Completed = false, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
});
        await Service().MarkAsync(TestUser, seriesId, Read(1m), default);
        using var after = _db.NewContext();
        var row = after.ChapterProgress.Single();
        True(row.Completed);
        Equal(4, row.PageIndex);
        Equal(20, row.PageCount);
        False(row.External);
    }
    [Fact] public async Task ChaptersMarkedUnreadInMakiAreNotReMarked() {
        var seriesId = Seed((1m, true));
        _db.Do(db =>
{
db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = db.Chapters.Single().Id, PageIndex = 0, PageCount = 20, Completed = false, UnreadAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
});
        Equal(0, await Service().MarkAsync(TestUser, seriesId, Read(1m), default));
        using var after = _db.NewContext();
        False(after.ChapterProgress.Single().Completed);
    }
    [Fact] public async Task A_fully_read_volume_marks_every_chapter_in_its_archive() {
        var seriesId = SeedFiles(("Series/Series Vol. 01.cbz", [1m, 2m, 3m]), ("Series/Series Ch. 004.cbz", [4m]));
        Equal(3, await Service().MarkAsync(TestUser, seriesId, KavitaProgress.Compute([new KavitaProgress.KavitaVolumeDto(1, 1, 60, 60, [new(-100000, -100000, 60, 60, false)]), new KavitaProgress.KavitaVolumeDto(2, 2, 20, 0, [new(4, 4, 20, 0, false)]),]), default));
        using var db = _db.NewContext();
        var markedIds = db.ChapterProgress.Select(p => p.ChapterId).ToList();
        var marked = db.Chapters.Where(c => markedIds.Contains(c.Id)).Select(c => c.Number).OrderBy(n => n).ToList();
        Equal([1m, 2m, 3m], marked);
    }
    [Fact] public void A_half_read_volume_archive_counts_the_chapters_already_finished() {
        var boundaries = new Dictionary<int, Maki.Core.Scrobbling.VolumeChapterProgress.ChapterFileBoundaries> { [1] = new(60, [(1m, 0), (2m, 20), (3m, 40)]), };
        var read = KavitaProgress.Compute([new KavitaProgress.KavitaVolumeDto(1, 1, 60, 25, [new(-100000, -100000, 60, 25, false)])], boundaries);
        True(read.CoversChapter(1m));
        False(read.CoversChapter(2m));
        Empty(read.Volumes);
        Equal(1, read.MaxChapter);
    }
    [Fact]
    public async Task A_fully_read_chapter_range_marks_every_chapter_in_it() { var seriesId = Seed((1m, true), (2m, true), (2.5m, true), (3m, true), (4m, true)); var read = KavitaProgress.Compute(Volume(new KavitaProgress.KavitaChapterDto(1, 3, 60, 60, false))); Equal(4, await Service().MarkAsync(TestUser, seriesId, read, default)); }
    private sealed class KavitaFakeHandler : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("Plugin/authenticate")) {
                return Json(OK, """{"token":"jwt"}""");
            }
            if (path.Contains("Series/all-v2")) {
                return Json(OK, """[{"id":10,"name":"Imported Series","localizedName":null,"libraryId":1,"pages":10,"pagesRead":5}]""");
            }
            if (path.Contains("Series/volumes")) { return FromResult(new HttpResponseMessage(InternalServerError)); }
            return FromResult(new HttpResponseMessage(NotFound));
        }
        private static Task<HttpResponseMessage> Json(HttpStatusCode status, string json) => FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, UTF8, "application/json"), });
    }
    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private KavitaReadImportService BuildService(IServiceScopeFactory scopeFactory) {
        var settings = new SettingsService(scopeFactory);
        var kavita = new KavitaClient(new FakeHttpClientFactory(new KavitaFakeHandler()));
        return new KavitaReadImportService(scopeFactory, settings, kavita, new ExternalReadSyncService(scopeFactory), new VolumeBoundaryService(scopeFactory), new KavitaUserResolver(scopeFactory, settings), NullLogger<KavitaReadImportService>.Instance);
    }
    [Fact] public async Task A_series_whose_volume_fetch_fails_is_reported_rather_than_silently_skipped() {
        _db.SeedUser("admin", MakiPermission.Admin);
        _db.SeedSeries("Imported Series");
        _db.SetConfig(("kavita.url", "http://kavita.test"), ("kavita.apikey", "secret"));
        var service = BuildService(_db.ScopeFactory());
        True(service.Start());
        await Wait.UntilAsync(() => !service.State.Running, "the import never finished");
        var result = service.State.Result;
        NotNull(result);
        Equal(0, result!.SeriesMatched);
        Equal(0, result.SeriesUnmatched);
        Equal(1, result.SeriesFailed);
        Equal(["Imported Series"], result.FailedTitles);
    }
    [Fact] public async Task Start_clears_the_previous_runs_result_and_finished_time() {
        var service = BuildService(_db.ScopeFactory());
        var staleResult = new KavitaReadImportService.ImportResult(1, 2, 0, 0, []);
        var staleFinishedAt = DateTime.UtcNow.AddDays(-1);
        service.State.Result = staleResult;
        service.State.FinishedAt = staleFinishedAt;
        True(service.Start());
        NotSame(staleResult, service.State.Result);
        NotEqual(staleFinishedAt, service.State.FinishedAt);
        await Wait.UntilAsync(() => !service.State.Running, "the import never finished");
    }
    private int Seed(params (decimal Number, bool Downloaded)[] chapters) {
        var seriesId = _db.SeedSeries("Imported Series");
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = "x.cbz", SourceName = "Test", DateAdded = DateTime.UtcNow, };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        db.Chapters.AddRange(chapters.Select(c => new Chapter { SeriesId = seriesId, Number = c.Number, Language = "en", ChapterFileId = c.Downloaded ? file.Id : null, }));
        db.SaveChanges();
        return seriesId;
    }
    private int SeedFiles(params (string Path, decimal[] Chapters)[] files) {
        var seriesId = _db.SeedSeries("Series");
        using var db = _db.NewContext();
        foreach (var (path, numbers) in files) {
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = path, SourceName = "Test", DateAdded = DateTime.UtcNow, };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.AddRange(numbers.Select(n => new Chapter { SeriesId = seriesId, Number = n, Language = "en", ChapterFileId = file.Id, }));
        }
        db.SaveChanges();
        return seriesId;
    }
}
