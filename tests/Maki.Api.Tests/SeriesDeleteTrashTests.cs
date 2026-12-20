namespace Maki.Api.Tests;
public class SeriesDeleteTrashTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _configDir = new();
    private readonly string _root;
    public SeriesDeleteTrashTests() { _root = Combine(_configDir, "library"); Directory.CreateDirectory(_root); }
    public void Dispose() {
        _db.Dispose();
        _configDir.Dispose();}
    private SeriesController Controller(MakiDbContext db) => new(localizer: Loc, db: db, coverService: new CoverService(null!, new AppPaths(_configDir), new FakeAppSettings(), NullLogger<CoverService>.Instance), chapterSyncService: null!, cbzLinkService: null!, relinkPlanner: null!, seriesCreation: null!, seriesRename: null!, metadataRefresh: null!, downloadQueue: null!,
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
        locales: LocaleRes,
        logger: NullLogger<SeriesController>.Instance);
    private (int SeriesId, string Trashed, string Kept) Seed() {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "berserk", FolderName = "Berserk", RootFolderId = root.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var kept = Combine(_root, "Berserk", "Berserk v01.cbz");
        Directory.CreateDirectory(GetDirectoryName(kept)!);
        File.WriteAllText(kept, "cbz");
        db.ChapterFiles.Add(new ChapterFile { SeriesId = series.Id, RelativePath = Combine("Berserk", "Berserk v01.cbz"), DateAdded = DateTime.UtcNow });
        db.SaveChanges();
        var trashed = Combine(UpgradeTrash.SeriesFolder(_root, series.Id), "7-Berserk c001.cbz");
        Directory.CreateDirectory(GetDirectoryName(trashed)!);
        File.WriteAllText(trashed, "original");
        return (series.Id, trashed, kept);
    }
    [Fact] public async Task Delete_keeping_files_leaves_the_trashed_originals() {
        var (seriesId, trashed, kept) = Seed();
        using (var db = _db.NewContext()) { NoContentRes(await Controller(db).Delete(seriesId, deleteFiles: false, TestDeletion.For(db), default)); }
        True(File.Exists(trashed));
        True(File.Exists(kept));
    }
    [Fact] public async Task Delete_with_files_removes_the_trash_too() {
        var (seriesId, trashed, kept) = Seed();
        using (var db = _db.NewContext()) { NoContentRes(await Controller(db).Delete(seriesId, deleteFiles: true, TestDeletion.For(db), default)); }
        False(File.Exists(trashed));
        False(File.Exists(kept));
    }
}
