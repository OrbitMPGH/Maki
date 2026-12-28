using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Naming;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The three user deletes send files to the bin rather than deleting them, a restore puts them
/// back, and nothing along the way can leave a file in neither place.
/// </summary>
public class RecycleBinTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-recycle-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly FakeAppSettings _settings = new();

    public RecycleBinTests()
    {
        _root = Path.Combine(_configDir, "library");
        Directory.CreateDirectory(Path.Combine(_root, "Berserk"));
    }

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_configDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class ScriptedMover(Func<string, string, MoveOutcome?> script) : RecycleBinMover
    {
        public override MoveOutcome Move(string source, string target, bool allowLinkFallback) =>
            script(source, target) ?? base.Move(source, target, allowLinkFallback);
    }

    private static RecycleBinMover CrossVolume() => new ScriptedMover((_, _) => new MoveOutcome(MoveResult.CrossVolume));

    /// <summary>Probes go through; any move of a real comic fails, as a locked file would.</summary>
    private static RecycleBinMover FailingMoves() => new ScriptedMover((source, _) =>
        Path.GetFileName(source).StartsWith(".maki-bin-probe", StringComparison.Ordinal)
            ? null
            : new MoveOutcome(MoveResult.Failed, new IOException("locked")));

    private RecycleBinService Bin(MakiDbContext db, RecycleBinMover? mover = null) =>
        TestRecycleBin.For(db, _settings, mover);

    private static ReadingProgressService Progress(MakiDbContext db) =>
        new(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance);

    private ChapterFileDeletion Deletion(MakiDbContext db, RecycleBinMover? mover = null) => new(
        db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), TimeProvider.System,
        Bin(db, mover), NullLogger<ChapterFileDeletion>.Instance);

    private ChapterController Chapters(MakiDbContext db) => new(
        new TestLocalizer(),
        db,
        new DownloadQueueService(_db.ScopeFactory(), TimeProvider.System, null!, NullLogger<DownloadQueueService>.Instance),
        new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
        new SourceRegistry([]),
        new SourceAvailability(new FakeAppSettings(), new SourceRegistry([])),
        new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
        new DownloadBatchNotifier(
            new RecordingNotifications(), new RecordingInbox(), new TestLocalizer(),
            new TestUserLocaleResolver(), TimeProvider.System,
            NullLogger<DownloadBatchNotifier>.Instance),
        new TestCurrentUser(1),
        NullLogger<ChapterController>.Instance);

    private SeriesController SeriesApi(MakiDbContext db) => new(
        localizer: new TestLocalizer(),
        db: db,
        coverService: new CoverService(null!, new AppPaths(_configDir), new FakeAppSettings(), NullLogger<CoverService>.Instance),
        chapterSyncService: null!,
        cbzLinkService: null!,
        relinkPlanner: null!,
        seriesCreation: null!,
        seriesRename: null!,
        metadataRefresh: null!,
        downloads: null!,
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

    private sealed record Seeded(int SeriesId, int ChapterId, int SecondChapterId, int FileId, string RelativePath, string Absolute);

    /// <summary>A series with a volume file backing two chapters.</summary>
    private Seeded Seed()
    {
        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Berserk", SortTitle = "berserk", FolderName = "Berserk", RootFolderId = root.Id };
        db.Series.Add(series);
        db.SaveChanges();

        var relative = Path.Combine("Berserk", "Berserk v01.cbz");
        var absolute = Path.Combine(_root, relative);
        File.WriteAllText(absolute, "volume one");
        var file = new ChapterFile
        {
            SeriesId = series.Id, RelativePath = relative, Size = 10, SourceName = "Manual", Group = "lfp",
            Trusted = true, PageCount = 200, DateAdded = DateTime.UtcNow.AddDays(-30)
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var first = new Chapter { SeriesId = series.Id, Number = 1, NumberRaw = "1", Volume = 1, ChapterFileId = file.Id };
        var second = new Chapter { SeriesId = series.Id, Number = 2, NumberRaw = "2", Volume = 1, ChapterFileId = file.Id };
        db.Chapters.AddRange(first, second);
        db.SaveChanges();
        return new Seeded(series.Id, first.Id, second.Id, file.Id, relative, absolute);
    }

    private string BinFile(RecycleBinEntry entry) => Path.Combine(_root, entry.BinPath);

    private static string? Code(IActionResult result) =>
        (result as ObjectResult)?.Value?.GetType().GetProperty("code")?.GetValue(((ObjectResult)result).Value) as string;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Moves_link_then_unlink_only_where_the_roots_tmp_probe_says_hardlinks_hold_up(bool holdUp)
    {
        var s = Seed();
        if (!holdUp)
        {
            // A file where .maki should be: the probe cannot make its scratch folder and says no.
            File.WriteAllText(Path.Combine(_root, ".maki"), "");
        }

        var fallbacks = new List<(string Source, bool Allowed)>();
        var mover = new RecordingMover(fallbacks);
        using (var db = _db.NewContext())
        {
            Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default));
        }

        Assert.False(File.Exists(s.Absolute));
        Assert.Contains((s.Absolute, holdUp), fallbacks);
        Assert.All(fallbacks, f => Assert.Equal(holdUp, f.Allowed));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Berserk")));
    }

    private sealed class RecordingMover(List<(string Source, bool Allowed)> calls) : RecycleBinMover
    {
        public override MoveOutcome Move(string source, string target, bool allowLinkFallback)
        {
            calls.Add((source, allowLinkFallback));
            return base.Move(source, target, allowLinkFallback);
        }
    }

    [Fact]
    public async Task Delete_file_moves_the_file_into_the_bin_and_records_it()
    {
        var s = Seed();

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default));
            Assert.Equal(1, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Deleted);
        }

        Assert.False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        var entry = Assert.Single(check.RecycleBin);
        Assert.Equal("volume one", File.ReadAllText(BinFile(entry)));
        Assert.StartsWith(".maki-trash/bin/", entry.BinPath);
        Assert.Equal(RecycleReason.DeleteFile, entry.Reason);
        Assert.Equal(s.RelativePath, entry.RelativePath);
        Assert.Equal(s.Absolute, entry.OriginalPath);
        Assert.Equal("Berserk", entry.SeriesTitle);
        Assert.Equal(s.FileId, entry.ChapterFileId);
        Assert.Equal(1, entry.DeletedByUserId);
        Assert.Contains("\"group\":\"lfp\"", entry.FileJson);
        Assert.Equal([s.ChapterId, s.SecondChapterId], RecycleBinService.Chapters(entry).Select(c => c.Id).Order());
        Assert.Empty(check.ChapterFiles);
        Assert.All(check.Chapters, c => Assert.NotNull(c.FileRemovedAt));
    }

    [Fact]
    public async Task Remove_chapter_moves_the_file_into_the_bin_and_records_it()
    {
        var s = Seed();

        using (var db = _db.NewContext())
        {
            Assert.IsType<OkObjectResult>(await Chapters(db).Delete([s.ChapterId, s.SecondChapterId], Deletion(db), Progress(db), default));
        }

        Assert.False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        var entry = Assert.Single(check.RecycleBin);
        Assert.True(File.Exists(BinFile(entry)));
        Assert.Equal(RecycleReason.RemoveChapter, entry.Reason);
        Assert.Equal(2, RecycleBinService.Chapters(entry).Count);
        Assert.Empty(check.Chapters);
        Assert.Empty(check.ChapterFiles);
    }

    [Fact]
    public async Task Series_delete_with_files_bins_every_file_whatever_its_extension()
    {
        var s = Seed();
        var folder = Path.Combine(_root, "Berserk");
        // A linked chapter Maki did not name, the original a repack keeps, a plain zip, a note and a
        // subfolder: none of them is a .cbz, and every one is the user's.
        var others = new[]
        {
            Path.Combine(folder, "Extra c999.cbz"),
            Path.Combine(folder, "Berserk v02.cbr"),
            Path.Combine(folder, "scans.zip"),
            Path.Combine(folder, "notes.txt"),
            Path.Combine(folder, "Extras", "Art", "poster.png"),
            // No hash record and not the poster, so the user put it there. Maki never writes a
            // folder-level ComicInfo.xml.
            Path.Combine(folder, "cover.jpg"),
            Path.Combine(folder, "ComicInfo.xml"),
        };
        foreach (var path in others)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Path.GetFileName(path));
        }

        using (var db = _db.NewContext())
        {
            Assert.IsType<NoContentResult>(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default));
        }

        Assert.False(Directory.Exists(folder));
        using var check = _db.NewContext();
        Assert.Empty(check.Series);
        var entries = check.RecycleBin.OrderBy(e => e.Id).ToList();
        Assert.Equal(others.Length + 1, entries.Count);
        Assert.All(entries, e =>
        {
            Assert.Equal(RecycleReason.SeriesDelete, e.Reason);
            Assert.True(File.Exists(BinFile(e)));
        });
        Assert.Equal(
            others.Select(p => Path.GetRelativePath(_root, p)).Append(s.RelativePath).Order(),
            entries.Select(e => e.RelativePath).Order());
        Assert.NotNull(Assert.Single(entries, e => e.ChapterFileId == s.FileId).FileJson);
    }

    [Fact]
    public async Task Series_delete_removes_a_cover_maki_wrote_instead_of_binning_it()
    {
        var s = Seed();
        var folder = Path.Combine(_root, "Berserk");
        var cover = Path.Combine(folder, "cover.jpg");
        File.WriteAllText(cover, "maki cover");
        var record = Path.Combine(new AppPaths(_configDir).MediaCoverDir, s.SeriesId.ToString(), "library-cover.sha256");
        Directory.CreateDirectory(Path.GetDirectoryName(record)!);
        File.WriteAllText(record, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(cover))));

        using (var db = _db.NewContext())
        {
            Assert.IsType<NoContentResult>(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default));
        }

        Assert.False(Directory.Exists(folder));
        using var check = _db.NewContext();
        Assert.Equal(s.RelativePath, Assert.Single(check.RecycleBin).RelativePath);
    }

    [Fact]
    public async Task Series_delete_keeps_the_folder_when_a_file_arrives_mid_delete()
    {
        var s = Seed();
        var late = Path.Combine(_root, "Berserk", "Berserk v03.cbz");
        var mover = new ScriptedMover((source, _) =>
        {
            if (source == s.Absolute)
            {
                File.WriteAllText(late, "late");
            }

            return null;
        });

        using (var db = _db.NewContext())
        {
            Assert.IsType<NoContentResult>(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db, mover), default));
        }

        Assert.Equal("late", File.ReadAllText(late));
        using var check = _db.NewContext();
        Assert.True(File.Exists(BinFile(Assert.Single(check.RecycleBin))));
    }

    [Fact]
    public async Task Series_delete_leaves_a_file_another_series_claims()
    {
        var s = Seed();
        using (var seed = _db.NewContext())
        {
            var other = new Series
            {
                Title = "Other", SortTitle = "other", FolderName = "Other", RootFolderId = seed.RootFolders.Single().Id
            };
            seed.Series.Add(other);
            seed.SaveChanges();
            seed.ChapterFiles.Add(new ChapterFile
            {
                SeriesId = other.Id, RelativePath = s.RelativePath, SourceName = "Manual", DateAdded = DateTime.UtcNow
            });
            seed.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            Assert.IsType<NoContentResult>(await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default));
        }

        Assert.Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task Restore_puts_the_file_back_and_relinks_its_chapters()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        int entryId;
        using (var db = _db.NewContext())
        {
            entryId = db.RecycleBin.Single().Id;
            var result = await Bin(db).RestoreAsync(entryId, default);
            Assert.Equal(RecycleBinService.RestoreStatus.Linked, result.Status);
            Assert.Equal(2, result.ChaptersLinked);
        }

        Assert.Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
        var file = Assert.Single(check.ChapterFiles);
        Assert.Equal(s.RelativePath, file.RelativePath);
        Assert.Equal("lfp", file.Group);
        Assert.True(file.Trusted);
        Assert.Equal(200, file.PageCount);
        Assert.All(check.Chapters, c =>
        {
            Assert.Equal(file.Id, c.ChapterFileId);
            Assert.Null(c.FileRemovedAt);
        });
        var scan = Assert.Single(check.HealthScans);
        Assert.Equal(s.SeriesId, scan.SeriesId);
    }

    [Fact]
    public async Task A_restore_whose_entry_a_purge_takes_mid_move_still_relinks()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        var mover = new ScriptedMover((_, _) =>
        {
            using var other = _db.NewContext();
            other.RecycleBin.ExecuteDelete();
            return null;
        });
        using (var db = _db.NewContext())
        {
            var result = await Bin(db, mover).RestoreAsync(db.RecycleBin.Single().Id, default);
            Assert.Equal(RecycleBinService.RestoreStatus.Linked, result.Status);
        }

        Assert.Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
        var file = Assert.Single(check.ChapterFiles);
        Assert.All(check.Chapters, c => Assert.Equal(file.Id, c.ChapterFileId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_after_a_rename_goes_into_the_series_current_folder(bool nameReused)
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        var renamed = Path.Combine(_root, "Berserk (1989)");
        Directory.Move(Path.Combine(_root, "Berserk"), renamed);
        using (var db = _db.NewContext())
        {
            db.Series.Single().FolderName = "Berserk (1989)";
            if (nameReused)
            {
                db.Series.Add(new Series
                {
                    Title = "Berserk Remake", SortTitle = "berserk remake", FolderName = "Berserk",
                    RootFolderId = db.RootFolders.Single().Id
                });
                Directory.CreateDirectory(Path.Combine(_root, "Berserk"));
            }

            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default);
            Assert.Equal(RecycleBinService.RestoreStatus.Linked, result.Status);
        }

        Assert.Equal("volume one", File.ReadAllText(Path.Combine(renamed, "Berserk v01.cbz")));
        Assert.Equal(nameReused, Directory.Exists(Path.Combine(_root, "Berserk")));
        Assert.False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Equal(Path.Combine("Berserk (1989)", "Berserk v01.cbz"), Assert.Single(check.ChapterFiles).RelativePath);
    }

    [Fact]
    public async Task Restore_after_a_rename_falls_back_to_the_stored_path_when_the_new_name_is_taken()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        var renamed = Path.Combine(_root, "Berserk (1989)");
        Directory.Move(Path.Combine(_root, "Berserk"), renamed);
        File.WriteAllText(Path.Combine(renamed, "Berserk v01.cbz"), "a new download");
        using (var db = _db.NewContext())
        {
            db.Series.Single().FolderName = "Berserk (1989)";
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default);
            Assert.Equal(RecycleBinService.RestoreStatus.Linked, result.Status);
        }

        Assert.Equal("volume one", File.ReadAllText(s.Absolute));
        Assert.Equal("a new download", File.ReadAllText(Path.Combine(renamed, "Berserk v01.cbz")));
        using var check = _db.NewContext();
        Assert.Equal(s.RelativePath, Assert.Single(check.ChapterFiles).RelativePath);
    }

    [Maki.Core.Tests.FileSymlinkFact]
    public async Task A_binned_link_whose_target_is_gone_can_still_be_restored()
    {
        var s = Seed();
        var target = Path.Combine(_configDir, "elsewhere.cbz");
        File.WriteAllText(target, "elsewhere");
        File.Delete(s.Absolute);
        Assert.True(Maki.Core.Tests.TestLinks.TryLinkFile(s.Absolute, target));

        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        File.Delete(target);
        using (var db = _db.NewContext())
        {
            var list = Assert.IsType<OkObjectResult>(
                await new RecycleBinController(db, Bin(db), _settings, new TestLocalizer()).List(default));
            Assert.False(Assert.Single(Assert.IsType<RecycleBinController.BinDto>(list.Value).Entries).Missing);
            var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default);
            Assert.NotEqual(RecycleBinService.RestoreStatus.FileMissing, result.Status);
        }

        Assert.NotNull(new FileInfo(s.Absolute).LinkTarget);
    }

    [Fact]
    public async Task Restore_refuses_when_something_now_sits_at_the_original_path()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        File.WriteAllText(s.Absolute, "a new download");
        using (var db = _db.NewContext())
        {
            var api = new RecycleBinController(db, Bin(db), _settings, new TestLocalizer());
            var result = await api.Restore(db.RecycleBin.Single().Id, default);
            Assert.IsType<ConflictObjectResult>(result);
            Assert.Equal("error.recycleBin.targetExists", Code(result));
        }

        Assert.Equal("a new download", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        var entry = Assert.Single(check.RecycleBin);
        Assert.Equal("volume one", File.ReadAllText(BinFile(entry)));
    }

    [Fact]
    public async Task Restore_of_a_removed_chapter_puts_the_file_back_unlinked()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).Delete([s.ChapterId, s.SecondChapterId], Deletion(db), Progress(db), default);
        }

        using (var db = _db.NewContext())
        {
            var result = await Bin(db).RestoreAsync(db.RecycleBin.Single().Id, default);
            Assert.Equal(RecycleBinService.RestoreStatus.Unlinked, result.Status);
        }

        Assert.True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.ChapterFiles);
        Assert.Empty(check.RecycleBin);
        // A root scan is what turns the file into an unlinked finding Health can import.
        Assert.Null(Assert.Single(check.HealthScans).SeriesId);
    }

    [Fact]
    public async Task Restore_after_the_series_is_gone_recreates_the_folder_and_leaves_the_file_unlinked()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default);
        }

        Assert.False(File.Exists(s.Absolute));
        using (var db = _db.NewContext())
        {
            var entry = db.RecycleBin.Single();
            Assert.Equal(RecycleBinService.RestoreStatus.Unlinked, (await Bin(db).RestoreAsync(entry.Id, default)).Status);
        }

        Assert.Equal("volume one", File.ReadAllText(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.ChapterFiles);
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task Housekeeping_purges_bin_entries_past_retention()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        var freshPath = Path.Combine(_root, "Berserk", "Berserk v02.cbz");
        File.WriteAllText(freshPath, "volume two");
        File.SetLastWriteTimeUtc(freshPath, DateTime.UtcNow.AddYears(-2));
        string oldBin, freshBin;
        using (var db = _db.NewContext())
        {
            var old = db.RecycleBin.Single();
            old.DeletedAtUtc = DateTime.UtcNow.AddDays(-15);
            oldBin = BinFile(old);
            var series = db.Series.Include(x => x.RootFolder).Single();
            var bin = Bin(db);
            var fresh = bin.Record(series, _root, Path.Combine("Berserk", "Berserk v02.cbz"), freshPath, null, [],
                RecycleReason.DeleteFile);
            db.SaveChanges();
            Assert.True(await bin.MoveInAsync(fresh, default));
            freshBin = BinFile(fresh);
        }

        using (var db = _db.NewContext())
        {
            var job = new HousekeepingJob(db, new AppPaths(_configDir),
                new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance),
                new Maki.Api.Services.Upscaling.UpscaleCache(new AppPaths(_configDir), _settings, NullLogger<Maki.Api.Services.Upscaling.UpscaleCache>.Instance),
                NullLogger<HousekeepingJob>.Instance);
            await job.Execute(new TestJobContext());
        }

        Assert.False(File.Exists(oldBin));
        // Two years old on disk, but deleted today: retention runs from the deletion.
        Assert.True(File.Exists(freshBin));
        using var check = _db.NewContext();
        Assert.Equal(freshBin, BinFile(Assert.Single(check.RecycleBin)));
    }

    [Fact]
    public async Task A_move_reported_as_failed_that_happened_counts_as_binned()
    {
        var s = Seed();
        var mover = new ScriptedMover((source, target) =>
        {
            if (Path.GetFileName(source).StartsWith(".maki-bin-probe", StringComparison.Ordinal))
            {
                return null;
            }

            File.Move(source, target);
            return new MoveOutcome(MoveResult.Failed, new IOException("retransmitted"));
        });

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default));
            Assert.Equal(1, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Deleted);
        }

        using var check = _db.NewContext();
        Assert.True(File.Exists(BinFile(Assert.Single(check.RecycleBin))));
        Assert.Empty(check.ChapterFiles);
    }

    [Fact]
    public async Task A_move_that_could_not_tell_whether_the_source_went_is_not_counted_as_binned()
    {
        var s = Seed();
        var mover = new ScriptedMover((source, target) =>
        {
            if (Path.GetFileName(source).StartsWith(".maki-bin-probe", StringComparison.Ordinal))
            {
                return null;
            }

            // The link was made and the outage that failed the unlink also hides the source from a second look.
            File.Move(source, target);
            return new MoveOutcome(MoveResult.Failed, new IOException("lstat failed with errno 5"), Indeterminate: true);
        });

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default));
            Assert.Equal(0, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Deleted);
        }

        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
        Assert.Single(check.ChapterFiles);
    }

    [Fact]
    public async Task The_orphan_sweep_keeps_a_bin_file_whose_entry_spells_its_path_differently()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        string binFile;
        using (var db = _db.NewContext())
        {
            var entry = db.RecycleBin.Single();
            binFile = BinFile(entry);
            // Same tag, the name in another Unicode form: the exact path no longer matches.
            entry.BinPath = entry.BinPath[..(entry.BinPath.LastIndexOf('-') + 1)] + "Berserk v01\u0301.cbz";
            db.SaveChanges();
        }

        File.SetLastWriteTimeUtc(binFile, DateTime.UtcNow.AddYears(-2));
        using (var db = _db.NewContext())
        {
            await new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default);
        }

        Assert.True(File.Exists(binFile));
    }

    [Theory]
    [InlineData(14)]
    [InlineData(0)]
    public async Task A_bin_file_whose_entry_a_restored_backup_lacks_goes_only_after_its_time_from_then(int retention)
    {
        _settings.Set(SettingKeys.RecycleBinRetentionDays, retention.ToString());
        var s = Seed();
        File.SetLastWriteTimeUtc(s.Absolute, DateTime.UtcNow.AddYears(-2));
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        string binFile;
        using (var db = _db.NewContext())
        {
            binFile = BinFile(db.RecycleBin.Single());
            db.RecycleBin.ExecuteDelete();
        }

        async Task PurgeAsync()
        {
            using var db = _db.NewContext();
            await new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default);
        }

        async Task SeenAsync(int days) => await _settings.SetAsync(UpgradeTrashService.UnnamedInBinKey,
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, DateTime> { [Path.GetFullPath(binFile)] = DateTime.UtcNow.AddDays(-days) }));

        await PurgeAsync();
        Assert.True(File.Exists(binFile));
        Assert.Equal(DateTime.UtcNow.AddYears(-2), File.GetLastWriteTimeUtc(binFile), TimeSpan.FromHours(1));

        await SeenAsync(Math.Max(retention, 7) - 1);
        await PurgeAsync();
        Assert.True(File.Exists(binFile));

        // Seen away for one run, which must not start the count again.
        await SeenAsync(Math.Max(retention, 7) + 1);
        Directory.Move(_root, _root + "-away");
        Directory.CreateDirectory(_root);
        await PurgeAsync();
        Directory.Delete(_root);
        Directory.Move(_root + "-away", _root);
        Assert.True(File.Exists(binFile));

        await PurgeAsync();
        Assert.False(File.Exists(binFile));
        Assert.Equal("{}", await _settings.GetAsync(UpgradeTrashService.UnnamedInBinKey));
    }

    [Fact]
    public async Task A_delete_while_the_share_is_away_is_refused_and_leaves_nothing_behind()
    {
        var s = Seed();
        Directory.Delete(_root, recursive: true);
        Directory.CreateDirectory(_root);

        using (var db = _db.NewContext())
        {
            var result = await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
            Assert.Equal("error.series.rootUnavailable", Code(result));
            Assert.False(OffersPermanent(result));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        using var check = _db.NewContext();
        Assert.Single(check.ChapterFiles);
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task A_read_only_file_leaves_the_bin_when_it_is_emptied()
    {
        var s = Seed();
        File.SetAttributes(s.Absolute, FileAttributes.ReadOnly);
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        using (var db = _db.NewContext())
        {
            Assert.Equal((1, 0), await Bin(db).EmptyAsync(default));
        }
    }

    [Fact]
    public async Task A_bin_folder_a_purge_removes_before_the_move_is_made_again()
    {
        var s = Seed();
        var swept = false;
        var mover = new ScriptedMover((source, target) =>
        {
            if (source == s.Absolute && !swept)
            {
                swept = true;
                Directory.Delete(Path.GetDirectoryName(target)!);
            }

            return null;
        });

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default));
            Assert.Equal(0, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Failed);
        }

        Assert.True(swept);
        Assert.False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Equal("volume one", File.ReadAllText(BinFile(Assert.Single(check.RecycleBin))));
    }

    [Fact]
    public async Task A_purge_with_retention_zero_leaves_an_entry_that_was_just_recorded()
    {
        var s = Seed();
        _settings.Set(SettingKeys.RecycleBinRetentionDays, "0");
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        using (var db = _db.NewContext())
        {
            await new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default);
        }

        using (var db = _db.NewContext())
        {
            var entry = Assert.Single(db.RecycleBin);
            entry.DeletedAtUtc = DateTime.UtcNow.AddMinutes(-10);
            db.SaveChanges();
            await new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default);
        }

        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task A_failed_move_whose_entry_a_purge_already_took_still_keeps_the_rows()
    {
        var s = Seed();
        var mover = new ScriptedMover((source, _) =>
        {
            if (Path.GetFileName(source).StartsWith(".maki-bin-probe", StringComparison.Ordinal))
            {
                return null;
            }

            using var other = _db.NewContext();
            other.RecycleBin.ExecuteDelete();
            return new MoveOutcome(MoveResult.Failed, new IOException("locked"));
        });

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, mover), default));
            Assert.Equal(1, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Failed);
        }

        Assert.True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
        Assert.Single(check.ChapterFiles);
        Assert.All(check.Chapters, c => Assert.Equal(s.FileId, c.ChapterFileId));
    }

    [Fact]
    public async Task A_file_with_a_name_at_the_length_limit_still_bins_and_restores_under_its_name()
    {
        var s = Seed();
        var name = new string('x', 247) + ".cbz";
        var relative = Path.Combine("Berserk", name);
        var absolute = Path.Combine(_root, relative);
        File.WriteAllText(absolute, "long");
        using (var seed = _db.NewContext())
        {
            var file = new ChapterFile { SeriesId = s.SeriesId, RelativePath = relative, SourceName = "Manual", DateAdded = DateTime.UtcNow };
            seed.ChapterFiles.Add(file);
            seed.SaveChanges();
            seed.Chapters.Single(c => c.Id == s.SecondChapterId).ChapterFileId = file.Id;
            seed.Chapters.Single(c => c.Id == s.ChapterId).ChapterFileId = null;
            seed.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.SecondChapterId], Deletion(db), default));
            Assert.Equal(1, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Deleted);
        }

        Assert.False(File.Exists(absolute));
        using (var db = _db.NewContext())
        {
            var entry = db.RecycleBin.Single();
            var binName = Path.GetFileName(entry.BinPath);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(binName) <= 255);
            Assert.EndsWith(".cbz", binName);
            Assert.Equal(relative, entry.RelativePath);
            Assert.Equal("long", File.ReadAllText(BinFile(entry)));
            await Bin(db).RestoreAsync(entry.Id, default);
        }

        Assert.Equal("long", File.ReadAllText(absolute));
    }

    [Theory]
    [InlineData("short.cbz", 20, "short.cbz")]
    [InlineData("abcdefghij.cbz", 10, "abcdef.cbz")]
    [InlineData("éééé.cbz", 9, "éé.cbz")]
    public void Fit_shortens_the_stem_by_utf8_bytes_and_keeps_the_extension(string name, int max, string expected) =>
        Assert.Equal(expected, FileNameSanitizer.Fit(name, max));

    [Fact]
    public async Task A_bin_on_another_volume_refuses_the_delete_and_touches_nothing()
    {
        var s = Seed();

        using (var db = _db.NewContext())
        {
            var result = await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, CrossVolume()), default);
            Assert.Equal("error.recycleBin.crossVolume", Code(result));
            Assert.True(OffersPermanent(result));
        }

        using (var db = _db.NewContext())
        {
            var result = await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db, CrossVolume()), default);
            Assert.Equal("error.recycleBin.crossVolume", Code(result));
        }

        Assert.True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Single(check.Series);
        Assert.Single(check.ChapterFiles);
        Assert.Empty(check.RecycleBin);
        Assert.All(check.Chapters, c => Assert.Null(c.FileRemovedAt));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "Berserk"), ".maki-bin-probe*"));
    }

    private static bool OffersPermanent(IActionResult result) =>
        (result as ObjectResult)?.Value?.GetType().GetProperty("permanentDeleteAvailable")?.GetValue(((ObjectResult)result).Value) is true;

    [Fact]
    public async Task A_refused_bin_offers_a_permanent_delete_that_works()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            var refused = await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, CrossVolume()), default);
            Assert.True(OffersPermanent(refused));
        }

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(
                await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, CrossVolume()), default, permanent: true));
            Assert.Equal(1, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Deleted);
        }

        Assert.False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
        Assert.Empty(check.ChapterFiles);
        Assert.All(check.Chapters, c => Assert.NotNull(c.FileRemovedAt));
    }

    [Fact]
    public async Task A_series_delete_can_go_permanent_when_the_bin_is_unavailable()
    {
        var s = Seed();
        var extra = Path.Combine(_root, "Berserk", "notes.txt");
        File.WriteAllText(extra, "notes");
        // A file where the bin folder should be: it cannot be created.
        Directory.CreateDirectory(Path.Combine(_root, ".maki-trash"));
        File.WriteAllText(Path.Combine(_root, ".maki-trash", "bin"), "in the way");

        using (var db = _db.NewContext())
        {
            var refused = await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default);
            Assert.Equal("error.recycleBin.unavailable", Code(refused));
            Assert.True(OffersPermanent(refused));
        }

        Assert.True(File.Exists(s.Absolute));
        using (var db = _db.NewContext())
        {
            Assert.IsType<NoContentResult>(
                await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db), default, permanent: true));
        }

        Assert.False(Directory.Exists(Path.Combine(_root, "Berserk")));
        using var check = _db.NewContext();
        Assert.Empty(check.Series);
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task A_move_that_fails_leaves_the_file_and_its_rows_where_they_were()
    {
        var s = Seed();

        using (var db = _db.NewContext())
        {
            var result = Assert.IsType<OkObjectResult>(await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db, FailingMoves()), default));
            Assert.Equal(1, Assert.IsType<ChapterFileDeletion.Result>(result.Value).Failed);
        }

        Assert.True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
        Assert.Single(check.ChapterFiles);
        Assert.All(check.Chapters, c => Assert.Equal(s.FileId, c.ChapterFileId));
    }

    [Fact]
    public async Task A_series_delete_whose_move_fails_keeps_the_file_and_its_folder()
    {
        var s = Seed();

        using (var db = _db.NewContext())
        {
            var result = await SeriesApi(db).Delete(s.SeriesId, deleteFiles: true, Deletion(db, FailingMoves()), default);
            Assert.Equal(1, Assert.IsType<SeriesController.SeriesRemovedDto>(Assert.IsType<OkObjectResult>(result).Value).FailedFiles);
        }

        Assert.True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
    }

    /// <summary>Lets the first <c>n</c> saves through and fails the rest.</summary>
    private sealed class SaveBudgetDbContext(DbContextOptions<MakiDbContext> options, int saves) : MakiDbContext(options)
    {
        private int _left = saves;

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            _left-- > 0
                ? base.SaveChangesAsync(cancellationToken)
                : throw new InvalidOperationException("Simulated save failure");
    }

    [Fact]
    public async Task A_save_failing_after_the_move_leaves_the_file_recorded_in_the_bin_and_restorable()
    {
        var s = Seed();

        using (var failing = new SaveBudgetDbContext(_db.Options, saves: 1))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => Chapters(failing).DeleteFiles([s.ChapterId], Deletion(failing), default));
        }

        RecycleBinEntry entry;
        using (var db = _db.NewContext())
        {
            entry = db.RecycleBin.Single();
            Assert.True(File.Exists(BinFile(entry)));
            Assert.False(File.Exists(s.Absolute));
            // The row was never removed, so the file reads as missing until it is restored.
            Assert.Single(db.ChapterFiles);
            Assert.Equal(RecycleBinService.RestoreStatus.Linked, (await Bin(db).RestoreAsync(entry.Id, default)).Status);
        }

        Assert.True(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.Equal(s.FileId, Assert.Single(check.ChapterFiles).Id);
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task A_restore_whose_move_fails_keeps_the_file_in_the_bin()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        using (var db = _db.NewContext())
        {
            var result = await Bin(db, FailingMoves()).RestoreAsync(db.RecycleBin.Single().Id, default);
            Assert.Equal(RecycleBinService.RestoreStatus.Failed, result.Status);
        }

        Assert.False(File.Exists(s.Absolute));
        using var check = _db.NewContext();
        Assert.True(File.Exists(BinFile(Assert.Single(check.RecycleBin))));
    }

    [Fact]
    public async Task Delete_and_empty_leave_a_fresh_entry_whose_file_is_still_moving()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            var series = db.Series.Include(x => x.RootFolder).Single();
            Bin(db).Record(series, _root, s.RelativePath, s.Absolute, null, [], RecycleReason.DeleteFile);
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            var entry = db.RecycleBin.Single();
            var api = new RecycleBinController(db, Bin(db), _settings, new TestLocalizer());
            var deleted = await api.Delete(entry.Id, default);
            Assert.IsType<ConflictObjectResult>(deleted);
            Assert.Equal("error.recycleBin.stillMoving", Code(deleted));
            var emptied = Assert.IsType<OkObjectResult>(await api.EmptyBin(default));
            Assert.Equal(1, emptied.Value?.GetType().GetProperty("failed")?.GetValue(emptied.Value));
        }

        using var check = _db.NewContext();
        Assert.Single(check.RecycleBin);
    }

    [Fact]
    public async Task A_bin_delete_whose_entry_a_restore_already_took_is_no_error()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).DeleteFiles([s.ChapterId], Deletion(db), default);
        }

        using (var db = _db.NewContext())
        {
            var entry = db.RecycleBin.Single();
            entry.DeletedAtUtc = DateTime.UtcNow.AddMinutes(-10);
            db.SaveChanges();
            using (var other = _db.NewContext())
            {
                other.RecycleBin.ExecuteDelete();
            }

            Assert.Equal(RecycleBinService.DeleteStatus.Deleted, await Bin(db).DeleteAsync(entry, default));
        }

        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
    }

    [Fact]
    public async Task Delete_permanently_and_empty_remove_the_files()
    {
        var s = Seed();
        using (var db = _db.NewContext())
        {
            await Chapters(db).Delete([s.ChapterId, s.SecondChapterId], Deletion(db), Progress(db), default);
        }

        string binFile;
        using (var db = _db.NewContext())
        {
            var entry = db.RecycleBin.Single();
            binFile = BinFile(entry);
            var api = new RecycleBinController(db, Bin(db), _settings, new TestLocalizer());
            Assert.IsType<NoContentResult>(await api.Delete(entry.Id, default));
            Assert.IsType<OkObjectResult>(await api.EmptyBin(default));
        }

        Assert.False(File.Exists(binFile));
        using var check = _db.NewContext();
        Assert.Empty(check.RecycleBin);
    }
}
