namespace Maki.Api.Tests;
public class SeriesDeleteTrashTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-delete-trash-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    public SeriesDeleteTrashTests() { _root = Path.Combine(_configDir, "library"); Directory.CreateDirectory(_root); }
    public void Dispose() {
        _db.Dispose();
        try { Directory.Delete(_configDir, recursive: true); }
        catch (IOException) {
        }
    }
    private SeriesController Controller(Maki.Data.MakiDbContext db) => new(localizer: new TestLocalizer(), db: db, coverService: new CoverService(null!, new AppPaths(_configDir), new FakeAppSettings(), NullLogger<CoverService>.Instance), chapterSyncService: null!, cbzLinkService: null!, relinkPlanner: null!, seriesCreation: null!, seriesRename: null!, metadataRefresh: null!, downloadQueue: null!,
        downloadBatches: null!,
        appSettings: null!,
        kavitaScans: null!,
        scrobbler: null!,
        stats: new StatsEventService(db),
        mangaBakaStore: null!,
        similarSeries: null!,
        recommendationFeedback: null!,
        readingProfiles: null!,
        readingTimeEstimates: null!,
        sourceAvailability: null!,
        currentUser: new TestCurrentUser(1),
        userSettings: null!,
        notifications: new RecordingNotifications(),
        locales: new TestUserLocaleResolver(),
        logger: NullLogger<SeriesController>.Instance);
    private (int SeriesId, string Trashed, string Kept) Seed() {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root); db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "berserk", FolderName = "Berserk", RootFolderId = root.Id };
        db.Series.Add(series); db.SaveChanges(); var kept = Path.Combine(_root, "Berserk", "Berserk v01.cbz"); Directory.CreateDirectory(Path.GetDirectoryName(kept)!); File.WriteAllText(kept, "cbz");
        db.ChapterFiles.Add(new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Berserk", "Berserk v01.cbz"), DateAdded = DateTime.UtcNow });
        db.SaveChanges(); var trashed = Path.Combine(UpgradeTrash.SeriesFolder(_root, series.Id), "7-Berserk c001.cbz"); Directory.CreateDirectory(Path.GetDirectoryName(trashed)!); File.WriteAllText(trashed, "original");
        return (series.Id, trashed, kept);
    }
    [Fact] public async Task Delete_keeping_files_leaves_the_trashed_originals() {
        var (seriesId, trashed, kept) = Seed();
        using (var db = _db.NewContext()) { Assert.IsType<NoContentResult>(await Controller(db).Delete(seriesId, deleteFiles: false, TestDeletion.For(db), default)); }
        Assert.True(File.Exists(trashed)); Assert.True(File.Exists(kept));
    }
    [Fact] public async Task Delete_with_files_removes_the_trash_too() {
        var (seriesId, trashed, kept) = Seed();
        using (var db = _db.NewContext()) { Assert.IsType<NoContentResult>(await Controller(db).Delete(seriesId, deleteFiles: true, TestDeletion.For(db), default)); }
        Assert.False(File.Exists(trashed)); Assert.False(File.Exists(kept));
    }
}
