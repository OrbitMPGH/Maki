using System.Security.Cryptography;
using Maki.Core.Tests;
namespace Maki.Api.Tests;
public class CbzLinkSymlinkTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly FakeAppSettings _settings = new();
    private readonly string _root =
        Combine(GetTempPath(), "maki-symlink-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _outside =
        Combine(GetTempPath(), "maki-symlink-outside-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() {
        _db.Dispose();
        TestLinks.UnlinkDirectory(Combine(_root, "Berserk", "linked"));
        foreach (var dir in new[] { _root, _outside }) {
            if (Directory.Exists(dir)) { Directory.Delete(dir, recursive: true); }
        }
    }
    private CbzLinkService Service(MakiDbContext db) {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(db, registry, new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _settings, _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance), new StatsEventService(db), new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new SourceAvailability(_settings, registry), TestQuality.Create(registry), _settings,
            NullLogger<CbzLinkService>.Instance);
    }
    private static void WriteComic(string path) { Directory.CreateDirectory(GetDirectoryName(path)!); using var archive = ZipFile.Open(path, ZipArchiveMode.Create); using var writer = new StreamWriter(archive.CreateEntry("001.png").Open()); writer.Write("page"); }
    [Fact] public async Task Rescan_does_not_adopt_or_rewrite_an_archive_behind_a_directory_symlink() {
        int seriesId;
        using (var db = _db.NewContext()) {
            var rootFolder = new RootFolder { Path = _root };
            db.RootFolders.Add(rootFolder);
            db.SaveChanges();
            var series = new Series { Title = "Berserk", SortTitle = "Berserk", FolderName = "Berserk", RootFolderId = rootFolder.Id };
            db.Series.Add(series);
            db.SaveChanges();
            db.Chapters.AddRange(Enumerable.Range(1, 2).Select(n => new Chapter { SeriesId = series.Id, Number = n, Language = "en" }));
            db.SaveChanges();
            seriesId = series.Id;
        }
        WriteComic(Combine(_root, "Berserk", "Berserk c002.cbz"));
        var external = Combine(_outside, "Berserk c001.cbz");
        WriteComic(external);
        var before = SHA256.HashData(await File.ReadAllBytesAsync(external));
        var writtenBefore = File.GetLastWriteTimeUtc(external);
        True(TestLinks.TryLinkDirectory(Combine(_root, "Berserk", "linked"), _outside));
        using (var db = _db.NewContext()) { await Service(db).RescanSeriesAsync(await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId)); }
        using var check = _db.NewContext();
        Equal(new[] { Combine("Berserk", "Berserk c002.cbz") }, await check.ChapterFiles.Select(f => f.RelativePath).ToListAsync());
        Null((await check.Chapters.SingleAsync(c => c.SeriesId == seriesId && c.Number == 1)).ChapterFileId);
        Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(external)));
        Equal(writtenBefore, File.GetLastWriteTimeUtc(external));
    }
    private int SeedRootLevelRow(string fileName) {
        using var db = _db.NewContext();
        var rootFolder = new RootFolder { Path = _root };
        db.RootFolders.Add(rootFolder);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "Berserk", FolderName = "Berserk", RootFolderId = rootFolder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var file = new ChapterFile { SeriesId = series.Id, RelativePath = fileName, DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 1, Language = "en", ChapterFileId = file.Id });
        db.SaveChanges();
        return series.Id;
    }
    private async Task RescanAsync(int seriesId) { using var db = _db.NewContext(); await Service(db).RescanSeriesAsync(await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId)); }
    [Fact] public async Task Rescan_keeps_a_root_level_row_when_the_root_lists_empty() {
        Directory.CreateDirectory(_root);
        var seriesId = SeedRootLevelRow("Berserk c001.cbz");
        await RescanAsync(seriesId);
        using var check = _db.NewContext();
        Single(check.ChapterFiles);
        NotNull((await check.Chapters.SingleAsync(c => c.SeriesId == seriesId)).ChapterFileId);
    }
    [FileSymlinkFact]
    public async Task Rescan_keeps_a_root_level_row_whose_file_is_a_symlink() {
        var external = Combine(_outside, "Berserk c001.cbz");
        WriteComic(external);
        Directory.CreateDirectory(_root);
        True(TestLinks.TryLinkFile(Combine(_root, "Berserk c001.cbz"), external));
        var seriesId = SeedRootLevelRow("Berserk c001.cbz");
        await RescanAsync(seriesId);
        using var check = _db.NewContext();
        Single(check.ChapterFiles);
        NotNull((await check.Chapters.SingleAsync(c => c.SeriesId == seriesId)).ChapterFileId);
    }
}
