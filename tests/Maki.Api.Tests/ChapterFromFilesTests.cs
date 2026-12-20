namespace Maki.Api.Tests;
public class ChapterFromFilesTests : IDisposable {
    private const int Reader = 1;
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Combine(GetTempPath(), "maki-fromfiles-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() {
        _db.Dispose();
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    private CbzLinkService Service(MakiDbContext db) {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(db, registry, new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance), new StatsEventService(db), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new SourceAvailability(_settings, registry), TestQuality.Create(registry), _settings,
            NullLogger<CbzLinkService>.Instance,
            new ChapterFromFilesService(db, new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance), _settings, NullLogger<ChapterFromFilesService>.Instance));
    }
    private Series SeedSeries() {
        using var db = _db.NewContext();
        var rootFolder = new RootFolder { Path = _root };
        db.RootFolders.Add(rootFolder);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "Berserk", FolderName = "Berserk", RootFolderId = rootFolder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        Directory.CreateDirectory(Combine(_root, "Berserk"));
        return series;
    }
    private string WriteFile(string fileName, params int[] markers) {
        var path = Combine(_root, "Berserk", fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var pages = markers.Length == 0 ? ["001.png"] : markers.Select(m => $"Berserk - c{m:000} - p001 [Oak].png");
        foreach (var page in pages) { using var writer = new StreamWriter(archive.CreateEntry(page).Open()); writer.Write("page"); }
        return path;
    }
    private async Task LinkAsync(Series series, params string[] paths) { using var db = _db.NewContext(); await Service(db).LinkFilesAsync(db.Series.Single(s => s.Id == series.Id), Combine(_root, "Berserk"), paths, "import", updateComicInfo: false, ct: CancellationToken.None); }
    private async Task RescanAsync(Series series) { using var db = _db.NewContext(); await Service(db).RescanSeriesAsync(db.Series.Include(s => s.RootFolder).Single(s => s.Id == series.Id)); }
    private List<Chapter> ChaptersOf(Series series) { return _db.Query(db => db.Chapters.Where(c => c.SeriesId == series.Id).ToList().OrderBy(c => c.Number).ThenBy(c => c.Volume).ToList());}
    private void SeedSourceListed(Series series, decimal number, int? volume = null) {
        using var db = _db.NewContext();
        var mapping = db.SourceMappings.FirstOrDefault(m => m.SeriesId == series.Id);
        if (mapping is null) {
            mapping = new SourceMapping { SeriesId = series.Id, SourceName = "fake", SourceSeriesId = "s", Url = "u", Enabled = true };
            db.SourceMappings.Add(mapping);
        }
        var chapter = new Chapter { SeriesId = series.Id, Number = number, Volume = volume, Language = "en" };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        db.ChapterSourceLinks.Add(new ChapterSourceLink { ChapterId = chapter.Id, SourceMappingId = mapping.Id, SourceChapterId = $"c{number}" });
        db.SaveChanges();
    }
    [Fact] public async Task Chapter_files_with_no_chapter_become_chapters_under_their_number() {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk Ch.001.cbz"), WriteFile("Berserk Ch.002.5.cbz"));
        var chapters = ChaptersOf(series);
        Equal([1m, 2.5m], chapters.Select(c => c.Number!.Value));
        All(chapters, c => NotNull(c.ChapterFileId));
        All(chapters, c => False(c.IsOneShot));
    }
    [Fact] public async Task Chapter_zero_and_unnumbered_files_get_no_chapter() { var series = SeedSeries(); await LinkAsync(series, WriteFile("Berserk Ch.000.cbz"), WriteFile("Berserk Artbook.cbz")); Empty(ChaptersOf(series)); }
    [Fact] public async Task A_number_the_series_already_has_is_not_built_twice() { var series = SeedSeries(); await LinkAsync(series, WriteFile("Berserk Ch.001.cbz")); await LinkAsync(series, WriteFile("Berserk Ch.001 (v2).cbz")); Single(ChaptersOf(series)); }
    [Fact] public async Task A_volume_with_chapter_markers_becomes_its_chapters() {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk v01.cbz", 1, 2, 3));
        var chapters = ChaptersOf(series);
        Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        All(chapters, c => Equal(1, c.Volume));
        Single(chapters.Select(c => c.ChapterFileId).Distinct());
    }
    [Fact] public async Task A_volume_without_markers_becomes_one_entry_per_volume() {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk v01.cbz"), WriteFile("Berserk v02-03.cbz"));
        var chapters = ChaptersOf(series);
        Equal([1, 2, 3], chapters.Select(c => c.Volume!.Value));
        All(chapters, c => True(Chapter.IsVolumeEntry(c)));
        All(chapters, c => False(c.Wanted));
        Equal(chapters[1].ChapterFileId, chapters[2].ChapterFileId);
    }
    [Fact] public async Task A_volume_past_every_listed_volume_becomes_an_entry_beside_the_listed_chapters() {
        var series = SeedSeries();
        SeedSourceListed(series, 1, volume: 1);
        SeedSourceListed(series, 9, volume: 2);
        await LinkAsync(series, WriteFile("Berserk v03.cbz"), WriteFile("Berserk v04-05.cbz"));
        Equal([3, 4, 5], ChaptersOf(series).Where(Chapter.IsVolumeEntry).Select(c => c.Volume!.Value).Order());
    }
    [Fact] public async Task A_volume_inside_the_listed_volumes_stays_unlinked() { var series = SeedSeries(); SeedSourceListed(series, 1, volume: 1); SeedSourceListed(series, 30, volume: 4); await LinkAsync(series, WriteFile("Berserk v02.cbz")); DoesNotContain(ChaptersOf(series), Chapter.IsVolumeEntry); }
    [Fact] public async Task A_volume_without_markers_stays_unlinked_while_listed_chapters_carry_no_volume() { var series = SeedSeries(); SeedSourceListed(series, 1); await LinkAsync(series, WriteFile("Berserk v05.cbz")); DoesNotContain(ChaptersOf(series), Chapter.IsVolumeEntry); }
    [Fact] public async Task A_source_listed_chapter_takes_a_numbered_row_over_without_duplicating_it() { var series = SeedSeries(); await LinkAsync(series, WriteFile("Berserk Ch.001.cbz")); var built = ChaptersOf(series).Single(); True(ChapterIdentity.Matches(built, new SourceChapter("fake", "s", "c1", "1", 1m, null, null, "en", null))); }
    [Fact] public async Task Chapters_listed_for_a_volume_take_its_entry_and_its_reads_over() {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk v01.cbz"));
        var entry = ChaptersOf(series).Single();
        _db.Do(db =>
{
db.ChapterProgress.Add(new ChapterProgress { UserId = Reader, SeriesId = series.Id, ChapterId = entry.Id, Completed = true, PageCount = 200, StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow });
            db.ChapterNotes.Add(new ChapterNote { AuthorId = Reader, SeriesId = series.Id, ChapterId = entry.Id, PageIndex = 120, Body = "volume note", CreatedAt = DateTime.UtcNow, });
            db.Chapters.AddRange(Enumerable.Range(1, 3).Select(n => new Chapter { SeriesId = series.Id, Number = n, Volume = 1, Language = "en" }));
});
        await RescanAsync(series);
        var chapters = ChaptersOf(series);
        Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        All(chapters, c => Equal(entry.ChapterFileId, c.ChapterFileId));
        using var check = _db.NewContext();
        var progress = check.ChapterProgress.Where(p => p.SeriesId == series.Id).ToList();
        Equal(3, progress.Count);
        All(progress, p => True(p.Completed));
        Equal(3, check.ReadingStates.Single(r => r.SeriesId == series.Id).MaxChapter);
        var note = check.ChapterNotes.Single();
        Equal(chapters[0].Id, note.ChapterId);
        Null(note.PageIndex);
    }
    [Fact] public async Task A_sync_that_lists_a_volumes_chapters_hands_them_its_file_before_anything_queues_them() {
        var series = SeedSeries();
        await LinkAsync(series, WriteFile("Berserk v01.cbz"));
        var fileId = ChaptersOf(series).Single().ChapterFileId;
        _db.Do(seed =>
{
seed.SourceMappings.Add(new SourceMapping { SeriesId = series.Id, SourceName = "fake", SourceSeriesId = "s", Url = "u", Enabled = true });
});
        var source = new FakeSource {
            Name = "fake",
            OnListChapters = _ => Enumerable.Range(1, 3).Select(n => new SourceChapter("fake", "s", $"c{n}", n.ToString(), n, 1, null, "en", null)).ToList()
        };
        var registry = new SourceRegistry([source]);
        using var db = _db.NewContext();
        var sync = new ChapterSyncService(db, registry, new DownloadQueueService(null!, TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance), new SourceAvailability(_settings, registry), new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance), _settings, NullLogger<ChapterSyncService>.Instance, cbzLinks: Service(db));
        await sync.SyncSeriesAsync(series.Id);
        var chapters = ChaptersOf(series);
        Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        All(chapters, c => Equal(fileId, c.ChapterFileId));
    }
    [Fact] public async Task A_volume_entry_with_no_listed_chapters_keeps_its_file_on_rescan() { var series = SeedSeries(); await LinkAsync(series, WriteFile("Berserk v01.cbz")); await RescanAsync(series); var entry = Single(ChaptersOf(series)); True(Chapter.IsVolumeEntry(entry)); NotNull(entry.ChapterFileId); }
}
