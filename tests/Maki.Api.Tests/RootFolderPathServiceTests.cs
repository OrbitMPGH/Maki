namespace Maki.Api.Tests;
public sealed class RootFolderPathServiceTests : IDisposable {
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly string _tmp = Combine(GetTempPath(), "maki-rootpath-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _old;
    private readonly string _new;
    public RootFolderPathServiceTests() { _old = Combine(_tmp, "old"); _new = Combine(_tmp, "new"); Directory.CreateDirectory(_old); Directory.CreateDirectory(_new); }
    public void Dispose() {
        _db.Dispose();
        try { Directory.Delete(_tmp, recursive: true); }
        catch (IOException) {
        }
    }
    private RootFolderPathService Service(MakiDbContext db, IAppSettings? settings = null) => new(db, new SeriesBulkOperations(), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), settings ?? new FakeAppSettings());
    private int SeedRoot(string path) {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = path };
        db.RootFolders.Add(root);
        db.SaveChanges();
        return root.Id;
    }
    private int SeedSeriesIn(int rootId, string folder, bool archived = false) => _db.SeedSeries(folder, configure: s => { s.RootFolderId = rootId; s.FolderName = folder; if (archived) { s.ArchivedAt = DateTime.UtcNow; } });
    [Fact] public async Task The_dry_run_counts_series_folders_found_and_missing_under_the_new_path() {
        var root = SeedRoot(_old);
        SeedSeriesIn(root, "Berserk");
        SeedSeriesIn(root, "Vagabond", archived: true);
        SeedSeriesIn(root, "Monster");
        Directory.CreateDirectory(Combine(_new, "Berserk"));
        Directory.CreateDirectory(Combine(_new, "vagabond"));
        using var db = _db.NewContext();
        var check = (await Service(db).CheckAsync(root, _new + Path.DirectorySeparatorChar, default)).Check!;
        Equal(_new, check.Path);
        Equal(3, check.Series);
        Equal(2, check.FoldersFound);
        Equal(["Monster"], check.MissingFolders);
        Empty(check.Busy);
        Equal(_old, db.RootFolders.Single(r => r.Id == root).Path);
    }
    [Fact] public async Task A_path_that_does_not_exist_is_refused() { var root = SeedRoot(_old); using var db = _db.NewContext(); var outcome = await Service(db).CheckAsync(root, Combine(_tmp, "gone"), default); Equal("error.rootFolder.doesNotExist", outcome.Refusal?.Key); }
    [Fact] public async Task Another_root_folders_path_is_refused_as_a_conflict() {
        var root = SeedRoot(_old);
        SeedRoot(_new);
        using var db = _db.NewContext();
        var outcome = await Service(db).ApplyAsync(root, _new, default);
        Equal("error.rootFolder.alreadyExists", outcome.Refusal?.Key);
        True(outcome.Refusal?.Conflict);
        Equal(_old, db.RootFolders.Single(r => r.Id == root).Path);
    }
    [Fact] public async Task An_active_download_in_the_root_blocks_the_save() {
        var root = SeedRoot(_old);
        var series = SeedSeriesIn(root, "Berserk");
        _db.Do(seed =>
{
var chapter = new Chapter { SeriesId = series, Number = 1, Language = "en" };
            seed.Chapters.Add(chapter);
            seed.SaveChanges();
            seed.DownloadQueue.Add(new DownloadQueueItem { SeriesId = series, ChapterId = chapter.Id, Protocol = AcquisitionProtocol.Scraper, Status = QueueStatus.Downloading, QueuedAt = DateTime.UtcNow, });
});
        using var db = _db.NewContext();
        var outcome = await Service(db).ApplyAsync(root, _new, default);
        Equal(["downloads"], outcome.Check!.Busy);
        using var check = _db.NewContext();
        Equal(_old, check.RootFolders.Single(r => r.Id == root).Path);
    }
    [Fact] public async Task A_page_conversion_running_on_a_file_in_the_root_blocks_the_save() {
        var root = SeedRoot(_old);
        var elsewhere = SeedRoot(Combine(_tmp, "other"));
        var series = SeedSeriesIn(root, "Berserk");
        var other = SeedSeriesIn(elsewhere, "Monster");
        int FileIn(int seriesId) {
            using var seed = _db.NewContext();
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = "x/v01.cbz", Size = 1 };
            seed.ChapterFiles.Add(file);
            seed.SaveChanges();
            return file.Id;
        }
        var converting = FileIn(series);
        var unrelated = FileIn(other);
        using var db = _db.NewContext();
        var idle = await Service(db).CheckAsync(root, _new, default);
        Empty(idle.Check!.Busy);
        var withConversion = new RootFolderPathService(db, new SeriesBulkOperations(), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new FakeAppSettings()) { ConvertingFileId = () => converting };
        var outcome = await withConversion.ApplyAsync(root, _new, default);
        Equal(["conversions"], outcome.Check!.Busy);
        Equal(_old, db.RootFolders.AsNoTracking().Single(r => r.Id == root).Path);
        var elsewhereOnly = new RootFolderPathService(db, new SeriesBulkOperations(), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new FakeAppSettings()) { ConvertingFileId = () => unrelated };
        Empty((await elsewhereOnly.CheckAsync(root, _new, default)).Check!.Busy);
    }
    [Fact] public async Task Saving_rewrites_the_root_and_its_recycle_bin_entries_only() {
        var root = SeedRoot(_old);
        var other = SeedRoot(Combine(_tmp, "other"));
        _db.Do(seed =>
{
seed.RecycleBin.Add(new RecycleBinEntry { RootFolderId = root, RootPath = _old, RelativePath = "Berserk/c1.cbz", OriginalPath = Combine(_old, "Berserk", "c1.cbz"), BinPath = ".maki-trash/bin/1/c1.cbz", });
            seed.RecycleBin.Add(new RecycleBinEntry { RootFolderId = other, RootPath = Combine(_tmp, "other"), RelativePath = "X/c1.cbz", OriginalPath = Combine(_tmp, "other", "X", "c1.cbz"), BinPath = ".maki-trash/bin/2/c1.cbz", });
});
        using (var db = _db.NewContext()) { var outcome = await Service(db).ApplyAsync(root, _new, default); NotNull(outcome.Check); }
        using var check = _db.NewContext();
        Equal(_new, check.RootFolders.Single(r => r.Id == root).Path);
        var moved = check.RecycleBin.Single(e => e.RootFolderId == root);
        Equal(_new, moved.RootPath);
        Equal(Combine(_new, "Berserk", "c1.cbz"), moved.OriginalPath);
        var untouched = check.RecycleBin.Single(e => e.RootFolderId == other);
        Equal(Combine(_tmp, "other"), untouched.RootPath);
    }
    [Fact] public async Task A_kavita_mapping_under_the_old_path_is_flagged() { var root = SeedRoot(_old); var settings = new FakeAppSettings().Set(SettingKeys.KavitaPathMapFrom, _old); using var db = _db.NewContext(); var check = (await Service(db, settings).CheckAsync(root, _new, default)).Check!; Contains("kavitaPathMap", check.Warnings); }
    [Theory] [InlineData("old/Berserk/c1.cbz", "new/Berserk/c1.cbz")]
    [InlineData("old", "new")]
    [InlineData("older/c1.cbz", null)]
    public void Rebase_only_moves_paths_inside_the_old_root(string path, string? expected) { string Full(string p) => Combine(_tmp, p.Replace('/', Path.DirectorySeparatorChar)); Equal(expected is null ? null : Full(expected), RootFolderPathService.Rebase(Full(path), _old, _new)); }
}
