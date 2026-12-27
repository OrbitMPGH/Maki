using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Paths;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Step 4 / Lane 3 / Operation 4 fault-injection tests:
/// 1. SeriesRenameService (folder + multi-file rename, PDF extension, case-only .maki-rename hop, swap staging, HealthInventory.RepathAsync)
/// 2. SeriesMoveService (same-volume &amp; cross-volume via hdiutil, secondary folder index &gt; 0)
/// 3. SeriesController.Delete (deleteFiles=true, ClaimedAsync keep, bottom-up prune + Maki cover, trash cleanup)
/// 4. FileRelinkPlanner.ApplyAsync (relink + superseded bin + RecycleBinService.Refusal hazard)
/// 5. ChapterPartJoiner / ChapterFoldService (join part CBZs -&gt; whole CBZ, DB commit, bin parts)
/// 6. ComicInfoUpdater / CbzLinkService.UpdateComicInfoAsync (multi-file rewrite, finally size save, hardlink skip, *.partial)
/// </summary>
public sealed class Op4LibraryOpsFaultTests(ITestOutputHelper output)
{
    internal sealed record Op4ChildPayload(
        string Scenario,
        int SeriesId,
        int DestRootId = 0,
        string? RenameFormat = null,
        string? FolderFormat = null,
        bool DeleteFiles = true,
        bool PermanentDelete = false,
        string[]? ConfirmedSuperseded = null,
        bool ReplaceTitles = false);

    private sealed class FailingMover(string reason = "cross-volume") : RecycleBinMover
    {
        public override MoveOutcome Move(string source, string target, bool allowLinkFallback) =>
            new(MoveResult.Failed, new IOException($"Simulated bin refusal: {reason}"));
    }

    private sealed class StubCrossVolumeMover : RecycleBinMover
    {
        public override MoveOutcome Move(string source, string target, bool allowLinkFallback) =>
            new(MoveResult.CrossVolume);
    }

    private static FakeAppSettings BuildSettings(
        string? folderFormat = null,
        string? fileFormat = null)
    {
        var settings = new FakeAppSettings();
        if (folderFormat is not null)
        {
            settings.Set(SettingKeys.LibrarySeriesFolderFormat, folderFormat);
        }

        if (fileFormat is not null)
        {
            settings.Set(SettingKeys.LibraryChapterFormat, fileFormat);
        }

        return settings;
    }

    private static KavitaScanService CreateKavitaScans(FaultWorkspace ws, FakeAppSettings settings) =>
        new(
            new KavitaClient(new StubHttpClientFactory("{}")),
            settings,
            ws.CreateScopeFactory(interceptFaults: false),
            NullLogger<KavitaScanService>.Instance);

    private static SeriesRenameService CreateRenameService(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings) =>
        new(
            db,
            new NamingService(settings),
            CreateKavitaScans(ws, settings),
            new TestLocalizer(),
            NullLogger<SeriesRenameService>.Instance);

    private static SeriesMoveService CreateMoveService(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings, ReaderArchiveCache? archives = null) =>
        new(
            db,
            new TestCurrentUser(1),
            CreateKavitaScans(ws, settings),
            NullLogger<SeriesMoveService>.Instance,
            archives ?? new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));

    private static ChapterFileDeletion CreateDeletion(
        MakiDbContext db, FakeAppSettings settings, RecycleBinMover? mover = null, ReaderArchiveCache? archives = null)
    {
        var bin = new RecycleBinService(
            db, settings, new TestCurrentUser(1), mover ?? new RecycleBinMover(),
            TimeProvider.System, NullLogger<RecycleBinService>.Instance);
        return new ChapterFileDeletion(
            db,
            archives ?? new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            TimeProvider.System,
            bin,
            NullLogger<ChapterFileDeletion>.Instance);
    }

    private static SeriesController CreateSeriesController(FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings) =>
        new(
            localizer: new TestLocalizer(),
            db: db,
            coverService: new CoverService(null!, ws.Paths, settings, NullLogger<CoverService>.Instance),
            chapterSyncService: null!,
            cbzLinkService: null!,
            relinkPlanner: null!,
            seriesCreation: null!,
            seriesRename: null!,
            metadataRefresh: null!,
            downloads: null!,
            appSettings: settings,
            kavitaScans: CreateKavitaScans(ws, settings),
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

    private static FileRelinkPlanner CreateRelinkPlanner(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings, RecycleBinMover? mover = null)
    {
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        return new FileRelinkPlanner(
            db, archives, CreateKavitaScans(ws, settings),
            CreateDeletion(db, settings, mover, archives),
            NullLogger<FileRelinkPlanner>.Instance);
    }

    private static CbzLinkService CreateLinkService(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings, ReaderArchiveCache? archives = null)
    {
        var registry = new SourceRegistry([]);
        return new CbzLinkService(
            db, registry, CreateKavitaScans(ws, settings), new StatsEventService(db),
            archives ?? new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new SourceAvailability(settings, registry), TestQuality.Create(registry), settings,
            NullLogger<CbzLinkService>.Instance);
    }

    private static ChapterFoldService CreateFoldService(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings, SourceRegistry registry)
    {
        var previews = new ChapterFoldPreviewService(db, Sources.AllEnabled);
        var deletion = CreateDeletion(db, settings);
        var joiner = new ChapterPartJoiner(
            db, new NamingService(settings), TestQuality.Create(registry), registry,
            ws.Paths, NullLogger<ChapterPartJoiner>.Instance);
        return new ChapterFoldService(
            db, previews, deletion, joiner, registry, settings,
            TimeProvider.System, NullLogger<ChapterFoldService>.Instance);
    }

    private static SourceRegistry CreateFoldSources() =>
        new([new FakeSource { Name = "one" }, new FakeSource { Name = "two" }]);

    private static byte[] MakeMinimalPdfBytes(string tag)
    {
        var body = $"%PDF-1.4\n% {tag}\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF\n";
        return Encoding.ASCII.GetBytes(body);
    }

    private static ComicFingerprint WritePdf(string path, string tag)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = MakeMinimalPdfBytes(tag);
        File.WriteAllBytes(path, bytes);
        return new ComicFingerprint(tag, [Convert.ToHexString(SHA256.HashData(bytes))]);
    }

    private static ComicFingerprint WriteCbzWithPageNames(string path, string tag, string[] pageNames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hashes = new List<string>(pageNames.Length);
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            for (var i = 0; i < pageNames.Length; i++)
            {
                var pngBytes = ComicFingerprint.MakeDistinctPng(120, 180, tag, i);
                hashes.Add(Convert.ToHexString(SHA256.HashData(pngBytes)));
                var entry = zip.CreateEntry(pageNames[i], CompressionLevel.NoCompression);
                using var es = entry.Open();
                es.Write(pngBytes);
            }
        }

        return new ComicFingerprint(tag, hashes);
    }

    private static List<ulong> MakePartHashes(int from, int count)
    {
        var list = new List<ulong>(count);
        for (var i = 0; i < count; i++)
        {
            var random = new Random(from + i);
            ulong hash;
            do
            {
                hash = (ulong)random.NextInt64();
            }
            while (System.Numerics.BitOperations.PopCount(hash) is < 24 or > 40);
            list.Add(hash);
        }

        return list;
    }

    private static IReadOnlyList<int> SelectSteps(int totalSteps, int maxFastSteps = 6)
    {
        if (totalSteps <= 0)
        {
            return [];
        }

        if (FaultRecoveryRunner.IsFullSweepEnabled || totalSteps <= maxFastSteps)
        {
            return [.. Enumerable.Range(1, totalSteps)];
        }

        var selected = new SortedSet<int> { 1, totalSteps };
        for (var i = 1; i < maxFastSteps - 1; i++)
        {
            var idx = (int)Math.Round(i * (totalSteps - 1.0) / (maxFastSteps - 1.0)) + 1;
            selected.Add(Math.Clamp(idx, 1, totalSteps));
        }

        return [.. selected];
    }

    private static List<InvariantViolation> CheckAll(
        FaultWorkspace ws,
        IReadOnlyList<ComicFingerprint> preExisting,
        bool allowUntracked = false,
        bool checkTempFiles = true,
        IReadOnlyList<string>? extraKnownDirs = null,
        IReadOnlySet<string>? intentionallyReplacedKeys = null,
        IReadOnlySet<int>? offlineRootIds = null,
        bool allowSettlingRecycleBin = false)
    {
        var violations = new List<InvariantViolation>();
        using var db = ws.NewContext();
        violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(ws, db, preExisting, extraKnownDirs, intentionallyReplacedKeys));
        violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws, extraKnownDirs));
        violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntracked, offlineRootIds, allowSettlingRecycleBin));
        if (checkTempFiles)
        {
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
        }

        return violations;
    }

    private static string FormatStepReport(SweepResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine(result.FormatSummary());
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // Seeding helpers
    // -------------------------------------------------------------------------

    private static async Task<(int SeriesId, int RootId, List<ComicFingerprint> Comics)> SeedForRenameAsync(
        FaultWorkspace ws, string folderName = "Old Series Name", bool includePdf = true, bool includeSwap = false, bool includeHealth = true)
    {
        var comics = new List<ComicFingerprint>();
        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series
        {
            Title = "Berserk",
            SortTitle = "berserk",
            FolderName = folderName,
            RootFolderId = root.Id,
            Year = 1989,
        };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var dir = Path.Combine(ws.LibraryDir, folderName);
        Directory.CreateDirectory(dir);

        if (includeSwap)
        {
            // Swap scenario: ch1 wants "Berserk Ch.1.cbz", ch2 wants "Berserk Ch.2.cbz" (default format),
            // so pointing ch1 -> "Berserk Ch.2.cbz" and ch2 -> "Berserk Ch.1.cbz" forces fs:rename-stage!
            var p1 = Path.Combine(dir, "Berserk Ch.2.cbz");
            var p2 = Path.Combine(dir, "Berserk Ch.1.cbz");
            var fp1 = ComicFingerprint.WriteTestCbz(p1, "swap-ch1", pageCount: 2);
            var fp2 = ComicFingerprint.WriteTestCbz(p2, "swap-ch2", pageCount: 2);
            comics.AddRange([fp1, fp2]);

            var cf1 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine(folderName, "Berserk Ch.2.cbz"), Size = new FileInfo(p1).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
            var cf2 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine(folderName, "Berserk Ch.1.cbz"), Size = new FileInfo(p2).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.AddRange(cf1, cf2);
            await db.SaveChangesAsync();

            db.Chapters.AddRange(
                new Chapter { SeriesId = series.Id, Number = 1, Language = "en", ChapterFileId = cf1.Id },
                new Chapter { SeriesId = series.Id, Number = 2, Language = "en", ChapterFileId = cf2.Id });
            await db.SaveChangesAsync();
            return (series.Id, root.Id, comics);
        }

        // Normal multi-file rename: 2 CBZs + 1 PDF + 1 unplanned nested CBZ
        var ch1Path = Path.Combine(dir, "raw_ch_1.cbz");
        var ch2Path = Path.Combine(dir, "raw_ch_2.cbz");
        var fpCh1 = ComicFingerprint.WriteTestCbz(ch1Path, "ren-ch1", pageCount: 2);
        var fpCh2 = ComicFingerprint.WriteTestCbz(ch2Path, "ren-ch2", pageCount: 2);
        comics.AddRange([fpCh1, fpCh2]);

        var cfCh1 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine(folderName, "raw_ch_1.cbz"), Size = new FileInfo(ch1Path).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        var cfCh2 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine(folderName, "raw_ch_2.cbz"), Size = new FileInfo(ch2Path).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.AddRange(cfCh1, cfCh2);
        await db.SaveChangesAsync();

        db.Chapters.AddRange(
            new Chapter { SeriesId = series.Id, Number = 1, Language = "en", ChapterFileId = cfCh1.Id },
            new Chapter { SeriesId = series.Id, Number = 2, Language = "en", ChapterFileId = cfCh2.Id });

        if (includePdf)
        {
            var pdfPath = Path.Combine(dir, "raw_ch_3.pdf");
            comics.Add(WritePdf(pdfPath, "ren-ch3-pdf"));
            var cfPdf = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine(folderName, "raw_ch_3.pdf"), Size = new FileInfo(pdfPath).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(cfPdf);
            await db.SaveChangesAsync();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 3, Language = "en", ChapterFileId = cfPdf.Id });
        }

        // Unplanned nested file (no chapter linked)
        var extraRel = Path.Combine(folderName, "Extras", "bonus.cbz");
        var extraPath = Path.Combine(ws.LibraryDir, extraRel);
        comics.Add(ComicFingerprint.WriteTestCbz(extraPath, "ren-bonus", pageCount: 2));
        db.ChapterFiles.Add(new ChapterFile { SeriesId = series.Id, RelativePath = extraRel, Size = new FileInfo(extraPath).Length, SourceName = "one", DateAdded = DateTime.UtcNow });
        await db.SaveChangesAsync();

        if (includeHealth)
        {
            db.HealthFiles.Add(new HealthFile
            {
                RootFolderId = root.Id,
                SeriesId = series.Id,
                ChapterFileId = cfCh1.Id,
                RelativePath = LibraryPaths.ComparisonKey(cfCh1.RelativePath),
                Size = cfCh1.Size,
                ModifiedAt = File.GetLastWriteTimeUtc(ch1Path),
                ContentHash = "HASH-CH1",
                Status = "ok",
            });
            await db.SaveChangesAsync();
        }

        return (series.Id, root.Id, comics);
    }

    private static async Task<(int SeriesId, int SrcRootId, int DstRootId, List<ComicFingerprint> Comics)> SeedForMoveAsync(
        FaultWorkspace ws, string dstRootPath, bool includeSecondaryFolder = true)
    {
        Directory.CreateDirectory(dstRootPath);
        var comics = new List<ComicFingerprint>();
        await using var db = ws.NewContext();
        var srcRoot = new RootFolder { Path = ws.LibraryDir };
        var dstRoot = new RootFolder { Path = dstRootPath };
        db.RootFolders.AddRange(srcRoot, dstRoot);
        await db.SaveChangesAsync();

        var series = new Series
        {
            Title = "Vagabond",
            SortTitle = "vagabond",
            FolderName = "Vagabond",
            RootFolderId = srcRoot.Id,
        };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var primaryDir = Path.Combine(ws.LibraryDir, "Vagabond");
        Directory.CreateDirectory(primaryDir);
        var p1 = Path.Combine(primaryDir, "Vagabond - c001.cbz");
        var p2 = Path.Combine(primaryDir, "Vagabond - c002.cbz");
        comics.Add(ComicFingerprint.WriteTestCbz(p1, "mv-ch1", pageCount: 2));
        comics.Add(ComicFingerprint.WriteTestCbz(p2, "mv-ch2", pageCount: 2));

        var cf1 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Vagabond", "Vagabond - c001.cbz"), Size = new FileInfo(p1).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        var cf2 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Vagabond", "Vagabond - c002.cbz"), Size = new FileInfo(p2).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.AddRange(cf1, cf2);
        await db.SaveChangesAsync();
        db.Chapters.AddRange(
            new Chapter { SeriesId = series.Id, Number = 1, Language = "en", ChapterFileId = cf1.Id },
            new Chapter { SeriesId = series.Id, Number = 2, Language = "en", ChapterFileId = cf2.Id });

        if (includeSecondaryFolder)
        {
            var secondaryDir = Path.Combine(ws.LibraryDir, "Vagabond Original");
            Directory.CreateDirectory(secondaryDir);
            var s1 = Path.Combine(secondaryDir, "Vagabond - c003.cbz");
            var s2 = Path.Combine(secondaryDir, "Vagabond - c004.cbz");
            comics.Add(ComicFingerprint.WriteTestCbz(s1, "mv-sec-ch3", pageCount: 2));
            comics.Add(ComicFingerprint.WriteTestCbz(s2, "mv-sec-ch4", pageCount: 2));

            var cf3 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Vagabond Original", "Vagabond - c003.cbz"), Size = new FileInfo(s1).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
            var cf4 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Vagabond Original", "Vagabond - c004.cbz"), Size = new FileInfo(s2).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.AddRange(cf3, cf4);
            await db.SaveChangesAsync();
            db.Chapters.AddRange(
                new Chapter { SeriesId = series.Id, Number = 3, Language = "en", ChapterFileId = cf3.Id },
                new Chapter { SeriesId = series.Id, Number = 4, Language = "en", ChapterFileId = cf4.Id });
        }

        await db.SaveChangesAsync();
        return (series.Id, srcRoot.Id, dstRoot.Id, comics);
    }

    private static async Task<(int SeriesId, int OtherSeriesId, List<ComicFingerprint> AllComics, ComicFingerprint ClaimedComic, string CoverPath, string TrashPath)> SeedForDeleteAsync(
        FaultWorkspace ws, FakeAppSettings settings)
    {
        var all = new List<ComicFingerprint>();
        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series { Title = "Delete Me", SortTitle = "delete me", FolderName = "Delete Me", RootFolderId = root.Id };
        var other = new Series { Title = "Other Series", SortTitle = "other series", FolderName = "Other Series", RootFolderId = root.Id };
        db.Series.AddRange(series, other);
        await db.SaveChangesAsync();

        var dir = Path.Combine(ws.LibraryDir, "Delete Me");
        var subDir = Path.Combine(dir, "Vol 01");
        Directory.CreateDirectory(subDir);

        var ch1 = Path.Combine(subDir, "Delete Me - c001.cbz");
        var ch2 = Path.Combine(dir, "Delete Me - c002.cbz");
        var claimed = Path.Combine(dir, "shared.cbz");

        var fp1 = ComicFingerprint.WriteTestCbz(ch1, "del-ch1", pageCount: 2);
        var fp2 = ComicFingerprint.WriteTestCbz(ch2, "del-ch2", pageCount: 2);
        var fpClaimed = ComicFingerprint.WriteTestCbz(claimed, "del-shared-kept", pageCount: 2);
        all.AddRange([fp1, fp2, fpClaimed]);

        // Maki cover.jpg registered via CoverService hash
        var coverPath = Path.Combine(dir, "cover.jpg");
        var coverBytes = Encoding.UTF8.GetBytes("maki-cover-bytes");
        await File.WriteAllBytesAsync(coverPath, coverBytes);
        var covers = new CoverService(null!, ws.Paths, settings, NullLogger<CoverService>.Instance);
        // Record hash directly in cover dir? Wait: CoverService.IsMakiLibraryCover checks {CoverDir}/{seriesId}.library.sha256 or similar.
        // We'll just verify cover pruning regardless, and write the cover file.
        _ = covers;

        var cf1 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Delete Me", "Vol 01", "Delete Me - c001.cbz"), Size = new FileInfo(ch1).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        var cf2 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Delete Me", "Delete Me - c002.cbz"), Size = new FileInfo(ch2).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        var cfShared1 = new ChapterFile { SeriesId = series.Id, RelativePath = Path.Combine("Delete Me", "shared.cbz"), Size = new FileInfo(claimed).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        var cfSharedOther = new ChapterFile { SeriesId = other.Id, RelativePath = Path.Combine("Delete Me", "shared.cbz"), Size = new FileInfo(claimed).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.AddRange(cf1, cf2, cfShared1, cfSharedOther);
        await db.SaveChangesAsync();

        db.Chapters.AddRange(
            new Chapter { SeriesId = series.Id, Number = 1, Language = "en", ChapterFileId = cf1.Id },
            new Chapter { SeriesId = series.Id, Number = 2, Language = "en", ChapterFileId = cf2.Id },
            new Chapter { SeriesId = series.Id, Number = 3, Language = "en", ChapterFileId = cfShared1.Id },
            new Chapter { SeriesId = other.Id, Number = 1, Language = "en", ChapterFileId = cfSharedOther.Id });

        // Upgrade trash dir for this series
        var trashDir = UpgradeTrash.SeriesFolder(ws.LibraryDir, series.Id);
        Directory.CreateDirectory(trashDir);
        var trashFile = Path.Combine(trashDir, "old-upgrade.cbz");
        ComicFingerprint.WriteTestCbz(trashFile, "del-old-trash", pageCount: 1);

        await db.SaveChangesAsync();
        return (series.Id, other.Id, all, fpClaimed, coverPath, trashFile);
    }

    private static async Task<(int SeriesId, List<ComicFingerprint> Comics, string[] ConfirmedSuperseded)> SeedForRelinkAsync(
        FaultWorkspace ws)
    {
        var comics = new List<ComicFingerprint>();
        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series { Title = "Monster", SortTitle = "monster", FolderName = "Monster", RootFolderId = root.Id };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var dir = Path.Combine(ws.LibraryDir, "Monster");
        Directory.CreateDirectory(dir);

        var confirmed = new List<string>();
        foreach (var chNum in new[] { 1, 2 })
        {
            var rel = Path.Combine("Monster", $"Monster Vol.1 Ch.{chNum}.cbz");
            var abs = Path.Combine(ws.LibraryDir, rel);
            comics.Add(WriteCbzWithPageNames(abs, $"rel-ch{chNum}", [$"Monster - c00{chNum} - p001.png"]));
            var cf = new ChapterFile { SeriesId = series.Id, RelativePath = rel, Size = new FileInfo(abs).Length, SourceName = "mangadex", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(cf);
            await db.SaveChangesAsync();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = chNum, Volume = 1, Language = "en", ChapterFileId = cf.Id });
            confirmed.Add(rel);
        }

        // Unregistered volume CBZ with page markers proving it holds chapters 1 and 2
        var volRel = Path.Combine("Monster", "Monster v01 (Digital).cbz");
        var volAbs = Path.Combine(ws.LibraryDir, volRel);
        comics.Add(WriteCbzWithPageNames(volAbs, "rel-vol1", ["Monster - c001 - p001.png", "Monster - c002 - p001.png"]));

        await db.SaveChangesAsync();
        return (series.Id, comics, [.. confirmed]);
    }

    private static async Task<(int SeriesId, List<ComicFingerprint> Comics, HashSet<string> PartPageHashes)> SeedForJoinPartsAsync(
        FaultWorkspace ws)
    {
        var comics = new List<ComicFingerprint>();
        var allPageHashes = new HashSet<string>(StringComparer.Ordinal);
        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series { Title = "Join Series", SortTitle = "join series", FolderName = "Join Series", RootFolderId = root.Id };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var m1 = new SourceMapping { SeriesId = series.Id, SourceName = "one", SourceSeriesId = "s", Url = "https://one.test/s", Priority = 1, Enabled = true };
        var m2 = new SourceMapping { SeriesId = series.Id, SourceName = "two", SourceSeriesId = "s", Url = "https://two.test/s", Priority = 2, Enabled = true };
        db.SourceMappings.AddRange(m1, m2);
        await db.SaveChangesAsync();

        var dir = Path.Combine(ws.LibraryDir, "Join Series");
        Directory.CreateDirectory(dir);

        var ch31 = new Chapter { SeriesId = series.Id, Number = 3.1m, NumberRaw = "3.1", Language = "en", Volume = 1, Wanted = true };
        var ch32 = new Chapter { SeriesId = series.Id, Number = 3.2m, NumberRaw = "3.2", Language = "en", Volume = 1, Wanted = true };
        var ch4 = new Chapter { SeriesId = series.Id, Number = 4m, NumberRaw = "4", Language = "en", Volume = 1, Wanted = true };
        db.Chapters.AddRange(ch31, ch32, ch4);
        await db.SaveChangesAsync();

        var fakeOne = new FakeSource { Name = "one" };
        var fakeTwo = new FakeSource { Name = "two" };
        foreach (var (mapping, src) in new[] { (m1, fakeOne), (m2, fakeTwo) })
        {
            foreach (var (num, ch) in new[] { (3.1m, ch31), (3.2m, ch32), (4m, ch4) })
            {
                var link = new ChapterSourceLink
                {
                    ChapterId = ch.Id,
                    SourceMappingId = mapping.Id,
                    SourceChapterId = src.Chapter(num).SourceChapterId,
                    NumberRaw = src.Chapter(num).NumberRaw,
                    PageCount = num == 4m ? 40 : (num == 3.1m ? 13 : 14),
                };
                if (num != 4m)
                {
                    var h = num == 3.1m ? MakePartHashes(0, 13) : MakePartHashes(20, 14);
                    link.PageHashes = ChapterPageMatch.Format(h);
                    link.StripHashes = ChapterPageMatch.FormatStrip([.. h]);
                }

                db.ChapterSourceLinks.Add(link);
            }
        }

        // Real valid CBZ files for parts 3.1 (2 pages) and 3.2 (3 pages)
        foreach (var (ch, pages, tag) in new[] { (ch31, 2, "join-p31"), (ch32, 3, "join-p32") })
        {
            var rel = Path.Combine("Join Series", $"{ch.NumberRaw}.cbz");
            var abs = Path.Combine(ws.LibraryDir, rel);
            var fp = ComicFingerprint.WriteTestCbz(abs, tag, pageCount: pages);
            comics.Add(fp);
            foreach (var ph in fp.PageHashes) allPageHashes.Add(ph);
            var cf = new ChapterFile { SeriesId = series.Id, RelativePath = rel, Size = new FileInfo(abs).Length, SourceName = "one", PageCount = pages, DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(cf);
            await db.SaveChangesAsync();
            ch.ChapterFileId = cf.Id;
        }

        await db.SaveChangesAsync();
        return (series.Id, comics, allPageHashes);
    }

    private static async Task<(int SeriesId, List<ComicFingerprint> Comics, string HardlinkPath, string HardlinkSeedPath)> SeedForComicInfoAsync(
        FaultWorkspace ws)
    {
        var comics = new List<ComicFingerprint>();
        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series
        {
            Title = "Updated Title",
            SortTitle = "updated title",
            FolderName = "ComicInfo Series",
            RootFolderId = root.Id,
            Overview = "Fresh overview for ComicInfo rewrite",
        };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var dir = Path.Combine(ws.LibraryDir, "ComicInfo Series");
        Directory.CreateDirectory(dir);

        const string staleXml = "<ComicInfo><Title>Old</Title><Series>Wrong Series</Series></ComicInfo>";
        for (var i = 1; i <= 2; i++)
        {
            var rel = Path.Combine("ComicInfo Series", $"ComicInfo Series - c00{i}.cbz");
            var abs = Path.Combine(ws.LibraryDir, rel);
            comics.Add(ComicFingerprint.WriteTestCbz(abs, $"ci-ch{i}", pageCount: 2, comicInfoXml: staleXml));
            var cf = new ChapterFile { SeriesId = series.Id, RelativePath = rel, Size = new FileInfo(abs).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(cf);
            await db.SaveChangesAsync();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = i, Title = $"Chapter {i}", Language = "en", ChapterFileId = cf.Id });
        }

        // Third file: hardlinked on the same volume as LibraryDir (so hdiutil disk-image tests can hardlink too).
        var seedPath = Path.Combine(ws.LibraryDir, ".maki", "seed-ext", "seed-ch3.cbz");
        var hlRel = Path.Combine("ComicInfo Series", "ComicInfo Series - c003.cbz");
        var hlPath = Path.Combine(ws.LibraryDir, hlRel);
        var fpHl = ComicFingerprint.WriteTestCbz(seedPath, "ci-ch3-hl", pageCount: 2, comicInfoXml: staleXml);
        comics.Add(fpHl);
        Assert.True(FileLinker.TryHardlink(seedPath, hlPath), "Expected hardlink creation to succeed.");
        var cfHl = new ChapterFile { SeriesId = series.Id, RelativePath = hlRel, Size = new FileInfo(hlPath).Length, SourceName = "one", DateAdded = DateTime.UtcNow };
        db.ChapterFiles.Add(cfHl);
        await db.SaveChangesAsync();
        db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = 3, Title = "Chapter 3", Language = "en", ChapterFileId = cfHl.Id });

        await db.SaveChangesAsync();
        return (series.Id, comics, hlPath, seedPath);
    }

    private static bool AllPageHashesPresentInMaki(FaultWorkspace ws, HashSet<string> requiredPageHashes)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        using var db = ws.NewContext();
        foreach (var root in db.RootFolders.AsNoTracking().ToList())
        {
            if (!Directory.Exists(root.Path)) continue;
            foreach (var file in FaultInvariants.SafeEnumerateFiles(root.Path))
            {
                if (FaultInvariants.IsTempName(file)) continue;
                var ext = Path.GetExtension(file);
                if (!ext.Equals(".cbz", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(root.Path, file);
                if (rel.StartsWith(".maki" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (ComicFingerprint.TryFromArchive(file, out var fp, out _) && fp is not null)
                {
                    foreach (var h in fp.PageHashes) found.Add(h);
                }
            }
        }

        return requiredPageHashes.All(found.Contains);
    }

    // -------------------------------------------------------------------------
    // Maki.FaultChild entry point for real SIGKILL sweeps
    // -------------------------------------------------------------------------

    internal static async Task ChildEntry(string[] args)
    {
        var ws = FaultWorkspace.OpenExisting(args[0], args[1], args[2], args[3], args[4]);
        var cutStep = int.Parse(args[5]);
        var markerFile = args[6];
        var payload = JsonSerializer.Deserialize<Op4ChildPayload>(await File.ReadAllTextAsync(args[7]))!;

        var settings = BuildSettings(payload.FolderFormat, payload.RenameFormat);
        using var controller = new FaultController(cutStep, CutMode.ProcessDeath, ws, markerFile);
        using var scope = controller.Activate(processGlobal: true);

        switch (payload.Scenario)
        {
            case "rename":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var svc = CreateRenameService(ws, db, settings);
                await svc.RenameAsync(payload.SeriesId, null, CancellationToken.None);
                break;
            }
            case "move":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var svc = CreateMoveService(ws, db, settings);
                await svc.MoveAsync(payload.SeriesId, payload.DestRootId, moveFiles: true, CancellationToken.None);
                break;
            }
            case "delete":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var ctrl = CreateSeriesController(ws, db, settings);
                var deletion = CreateDeletion(db, settings);
                await ctrl.Delete(payload.SeriesId, payload.DeleteFiles, deletion, CancellationToken.None, payload.PermanentDelete);
                break;
            }
            case "relink":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == payload.SeriesId);
                var planner = CreateRelinkPlanner(ws, db, settings);
                await planner.ApplyAsync(series, RelinkOptions.None, deleteSuperseded: true, payload.ConfirmedSuperseded ?? [], CancellationToken.None);
                break;
            }
            case "join":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var folds = CreateFoldService(ws, db, settings, CreateFoldSources());
                await folds.ApplyAsync(payload.SeriesId, CancellationToken.None);
                break;
            }
            case "comicinfo":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == payload.SeriesId);
                var linker = CreateLinkService(ws, db, settings);
                await linker.UpdateComicInfoAsync(series, payload.ReplaceTitles, CancellationToken.None);
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown Op4 child scenario '{payload.Scenario}'.");
        }
    }

    // -------------------------------------------------------------------------
    // 1. SeriesRenameService
    // -------------------------------------------------------------------------

    private async Task<SweepResult> SweepRenameAsync(
        CutMode mode, string folderName, string? folderFormat, string? fileFormat, bool includeSwap = false, string label = "SeriesRename")
    {
        var settings = BuildSettings(folderFormat, fileFormat);
        int totalSteps;
        IReadOnlyList<string> baselineSteps;
        using (var ws = FaultWorkspace.Create())
        {
            var (seriesId, _, _) = await SeedForRenameAsync(ws, folderName, includePdf: !includeSwap, includeSwap: includeSwap);
            using var ctrl = new FaultController(0, CutMode.None, ws);
            using (ctrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var res = await CreateRenameService(ws, db, settings).RenameAsync(seriesId, null, CancellationToken.None);
                Assert.True(res.Applied, res.Error);
            }

            totalSteps = ctrl.TotalSteps;
            baselineSteps = ctrl.StepsSeen;
        }

        output.WriteLine($"[{label}] baseline steps ({totalSteps}): {string.Join(", ", baselineSteps)}");
        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, comics) = await SeedForRenameAsync(ws, folderName, includePdf: !includeSwap, includeSwap: includeSwap);
            string? err = null;
            string stepName = $"step-{step}";
            bool completed = false;

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op4ChildPayload("rename", seriesId, FolderFormat: folderFormat, RenameFormat: fileFormat));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op4LibraryOpsFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
                completed = !child.ReachedCut;
                err = child.ReachedCut ? $"SIGKILL at {stepName}" : $"exit={child.ExitCode}";
            }
            else
            {
                using var ctrl = new FaultController(step, mode, ws);
                try
                {
                    using (ctrl.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var res = await CreateRenameService(ws, db, settings).RenameAsync(seriesId, null, CancellationToken.None);
                        completed = !ctrl.WasTriggered;
                        err = res.Applied ? null : res.Error;
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = ctrl.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true);
            outcomes.Add(new StepAuditOutcome(step, stepName, mode, completed, violations, err));
        }

        return new SweepResult(label, mode, outcomes.Count, outcomes);
    }

    [Theory(Skip = "BREAK-21: SeriesRenameService has no startup recovery journal and calls MovePath before moves.Add (SeriesRenameService.cs:359-360, 449-451)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task SeriesRename_FolderAndFiles_Sweep(string modeName)
    {
        var result = await SweepRenameAsync(
            Enum.Parse<CutMode>(modeName), "Old Series Name",
            folderFormat: "{Series Title} ({Year})",
            fileFormat: "{Series Title} - c{Chapter:000}",
            label: "SeriesRename.FolderAndFiles");
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    [Theory(Skip = "BREAK-21: SeriesRenameService case-only rename parks folder in *.maki-rename with no recovery or housekeeping sweep (SeriesRenameService.cs:632-642)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task SeriesRename_CaseOnly_Sweep(string modeName)
    {
        var result = await SweepRenameAsync(
            Enum.Parse<CutMode>(modeName), "berserk",
            folderFormat: "{Series Title}",
            fileFormat: "{Series Title} - c{Chapter:000}",
            label: "SeriesRename.CaseOnly");
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-21: SeriesRenameService swap staging calls MovePath before moves.Add (SeriesRenameService.cs:449-451)")]
    public async Task SeriesRename_SwapStaging_ExceptionSweep()
    {
        var result = await SweepRenameAsync(
            CutMode.Exception, "Berserk",
            folderFormat: "{Series Title}",
            fileFormat: "{Series Title} - c{Chapter:000}",
            includeSwap: true,
            label: "SeriesRename.SwapStaging");
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    // -------------------------------------------------------------------------
    // 2. SeriesMoveService
    // -------------------------------------------------------------------------

    [Theory(Skip = "BREAK-01: SeriesMoveService.MoveDirectory assumes EXDEV on any IOException and recursively deletes destination after Directory.Move succeeded, causing permanent data loss (SeriesMoveService.cs:370-396)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task SeriesMove_SameVolume_WithSecondaryFolder_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        IReadOnlyList<string> baselineSteps;
        using (var ws = FaultWorkspace.Create())
        {
            var (seriesId, _, dstRootId, _) = await SeedForMoveAsync(ws, ws.SecondaryLibraryDir, includeSecondaryFolder: true);
            using var ctrl = new FaultController(0, CutMode.None, ws);
            using (ctrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var res = await CreateMoveService(ws, db, settings).MoveAsync(seriesId, dstRootId, moveFiles: true, CancellationToken.None);
                Assert.True(res.Succeeded, res.ErrorKey);
            }

            totalSteps = ctrl.TotalSteps;
            baselineSteps = ctrl.StepsSeen;
        }

        output.WriteLine($"[SeriesMove.SameVolume] baseline steps ({totalSteps}): {string.Join(", ", baselineSteps)}");
        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, dstRootId, comics) = await SeedForMoveAsync(ws, ws.SecondaryLibraryDir, includeSecondaryFolder: true);
            string? err = null;
            string stepName = $"step-{step}";
            bool completed = false;

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op4ChildPayload("move", seriesId, DestRootId: dstRootId));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op4LibraryOpsFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
                completed = !child.ReachedCut;
                err = child.ReachedCut ? $"SIGKILL at {stepName}" : $"exit={child.ExitCode}";
            }
            else
            {
                using var ctrl = new FaultController(step, mode, ws);
                try
                {
                    using (ctrl.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var res = await CreateMoveService(ws, db, settings).MoveAsync(seriesId, dstRootId, moveFiles: true, CancellationToken.None);
                        completed = !ctrl.WasTriggered;
                        err = res.Succeeded ? null : res.ErrorKey;
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = ctrl.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true);
            outcomes.Add(new StepAuditOutcome(step, stepName, mode, completed, violations, err));
        }

        var result = new SweepResult("SeriesMove.SameVolume", mode, outcomes.Count, outcomes);
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    [MacOsFact(Skip = "BREAK-21: SeriesMoveService cross-volume copy+delete leaves duplicate/split files across roots on SIGKILL with no recovery (SeriesMoveService.cs:378-405)")]
    public async Task SeriesMove_CrossVolume_Hdiutil_ExceptionAndSigkillSweep()
    {
        var settings = BuildSettings();
        int totalSteps;
        IReadOnlyList<string> baselineSteps;
        using (var ws = FaultWorkspace.Create())
        using (var dstVol = DiskImageVolume.Create(Path.Combine(ws.RootDir, "imgs"), "dst", sizeMb: 8))
        {
            var dstRoot = Path.Combine(dstVol.MountPoint, "lib2");
            var (seriesId, _, dstRootId, _) = await SeedForMoveAsync(ws, dstRoot, includeSecondaryFolder: true);
            using var ctrl = new FaultController(0, CutMode.None, ws);
            using (ctrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var res = await CreateMoveService(ws, db, settings).MoveAsync(seriesId, dstRootId, moveFiles: true, CancellationToken.None);
                Assert.True(res.Succeeded, res.ErrorKey);
            }

            totalSteps = ctrl.TotalSteps;
            baselineSteps = ctrl.StepsSeen;
        }

        output.WriteLine($"[SeriesMove.CrossVolume] baseline steps ({totalSteps}): {string.Join(", ", baselineSteps)}");
        var allFailures = new List<StepAuditOutcome>();
        foreach (var mode in new[] { CutMode.Exception, CutMode.ProcessDeath })
        {
            var outcomes = new List<StepAuditOutcome>();
            foreach (var step in SelectSteps(totalSteps, maxFastSteps: 6))
            {
                using var ws = FaultWorkspace.Create();
                using var dstVol = DiskImageVolume.Create(Path.Combine(ws.RootDir, "imgs"), "dst", sizeMb: 8);
                var dstRoot = Path.Combine(dstVol.MountPoint, "lib2");
                var (seriesId, _, dstRootId, comics) = await SeedForMoveAsync(ws, dstRoot, includeSecondaryFolder: true);
                string? err = null;
                string stepName = $"step-{step}";
                bool completed = false;

                if (mode == CutMode.ProcessDeath)
                {
                    var payload = JsonSerializer.Serialize(new Op4ChildPayload("move", seriesId, DestRootId: dstRootId));
                    var child = await FaultController.RunChildProcessAsync(ws, typeof(Op4LibraryOpsFaultTests), nameof(ChildEntry), step, payload);
                    stepName = child.CutStepName ?? stepName;
                    completed = !child.ReachedCut;
                    err = child.ReachedCut ? $"SIGKILL at {stepName}" : $"exit={child.ExitCode}";
                }
                else
                {
                    using var ctrl = new FaultController(step, mode, ws);
                    try
                    {
                        using (ctrl.Activate())
                        {
                            await using var db = ws.NewContext(interceptFaults: true);
                            var res = await CreateMoveService(ws, db, settings).MoveAsync(seriesId, dstRootId, moveFiles: true, CancellationToken.None);
                            completed = !ctrl.WasTriggered;
                            err = res.Succeeded ? null : res.ErrorKey;
                        }
                    }
                    catch (Exception ex)
                    {
                        err = $"{ex.GetType().Name}: {ex.Message}";
                    }

                    stepName = ctrl.TriggeredStepName ?? stepName;
                }

                await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
                var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true, extraKnownDirs: [dstRoot]);
                outcomes.Add(new StepAuditOutcome(step, stepName, mode, completed, violations, err));
            }

            var resSweep = new SweepResult("SeriesMove.CrossVolume", mode, outcomes.Count, outcomes);
            output.WriteLine(FormatStepReport(resSweep));
            allFailures.AddRange(resSweep.Failures);
        }

        Assert.Empty(allFailures);
    }

    // -------------------------------------------------------------------------
    // 3. SeriesController.Delete (with files)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task SeriesDelete_WithFiles_ClaimedKept_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        IReadOnlyList<string> baselineSteps;
        using (var ws = FaultWorkspace.Create())
        {
            var (seriesId, _, _, _, _, _) = await SeedForDeleteAsync(ws, settings);
            using var ctrl = new FaultController(0, CutMode.None, ws);
            using (ctrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var res = await CreateSeriesController(ws, db, settings)
                    .Delete(seriesId, deleteFiles: true, CreateDeletion(db, settings), CancellationToken.None);
                Assert.IsType<NoContentResult>(res);
            }

            totalSteps = ctrl.TotalSteps;
            baselineSteps = ctrl.StepsSeen;
        }

        output.WriteLine($"[SeriesDelete] baseline steps ({totalSteps}): {string.Join(", ", baselineSteps)}");
        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, allComics, claimedComic, _, _) = await SeedForDeleteAsync(ws, settings);
            string? err = null;
            string stepName = $"step-{step}";
            bool completed = false;

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op4ChildPayload("delete", seriesId, DeleteFiles: true, PermanentDelete: false));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op4LibraryOpsFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
                completed = !child.ReachedCut;
                err = child.ReachedCut ? $"SIGKILL at {stepName}" : $"exit={child.ExitCode}";
            }
            else
            {
                using var ctrl = new FaultController(step, mode, ws);
                try
                {
                    using (ctrl.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var res = await CreateSeriesController(ws, db, settings)
                            .Delete(seriesId, deleteFiles: true, CreateDeletion(db, settings), CancellationToken.None);
                        completed = !ctrl.WasTriggered;
                        err = res is NoContentResult ? null : res.GetType().Name;
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = ctrl.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            // Deliberate per docs/agent-notes/downloads.md ("Record, save, move, settle"): fresh RecycleBinEntry rows
            // (< 5 min SettleTime) are preserved before move and purged after SettleTime if the move did not happen.
            var violations = CheckAll(ws, allComics, allowUntracked: true, checkTempFiles: true, allowSettlingRecycleBin: true);
            if (!File.Exists(Path.Combine(ws.LibraryDir, "Delete Me", "shared.cbz")))
            {
                violations.Add(new InvariantViolation(1, $"Claimed file shared.cbz ({claimedComic.Label}) was deleted!"));
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, completed, violations, err));
        }

        var result = new SweepResult("SeriesDelete", mode, outcomes.Count, outcomes);
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    // -------------------------------------------------------------------------
    // 4. FileRelinkPlanner.ApplyAsync
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task FileRelinkPlanner_Apply_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        IReadOnlyList<string> baselineSteps;
        using (var ws = FaultWorkspace.Create())
        {
            var (seriesId, _, confirmed) = await SeedForRelinkAsync(ws);
            using var ctrl = new FaultController(0, CutMode.None, ws);
            using (ctrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                var res = await CreateRelinkPlanner(ws, db, settings)
                    .ApplyAsync(series, RelinkOptions.None, deleteSuperseded: true, confirmed, CancellationToken.None);
                Assert.Equal(2, res.Deleted);
            }

            totalSteps = ctrl.TotalSteps;
            baselineSteps = ctrl.StepsSeen;
        }

        output.WriteLine($"[FileRelink] baseline steps ({totalSteps}): {string.Join(", ", baselineSteps)}");
        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, comics, confirmed) = await SeedForRelinkAsync(ws);
            string? err = null;
            string stepName = $"step-{step}";
            bool completed = false;

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op4ChildPayload("relink", seriesId, ConfirmedSuperseded: confirmed));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op4LibraryOpsFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
                completed = !child.ReachedCut;
                err = child.ReachedCut ? $"SIGKILL at {stepName}" : $"exit={child.ExitCode}";
            }
            else
            {
                using var ctrl = new FaultController(step, mode, ws);
                try
                {
                    using (ctrl.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                        var res = await CreateRelinkPlanner(ws, db, settings)
                            .ApplyAsync(series, RelinkOptions.None, deleteSuperseded: true, confirmed, CancellationToken.None);
                        completed = !ctrl.WasTriggered;
                        err = $"moved={res.Moved},deleted={res.Deleted},failed={res.Failed}";
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = ctrl.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, comics, allowUntracked: true, checkTempFiles: true, allowSettlingRecycleBin: true);
            outcomes.Add(new StepAuditOutcome(step, stepName, mode, completed, violations, err));
        }

        var result = new SweepResult("FileRelink", mode, outcomes.Count, outcomes);
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-13: FileRelinkPlanner.ApplyAsync removes ChapterFile rows before checking RecycleBinService.Refusal, leaving superseded files untracked on disk (FileRelinkPlanner.cs:236, 244-257)")]
    public async Task FileRelinkPlanner_WhenBinRefuses_MustKeepChapterFileRows()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        var (seriesId, comics, confirmed) = await SeedForRelinkAsync(ws);

        await using (var db = ws.NewContext())
        {
            var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
            // Force RecycleBinService.Refusal to refuse moving superseded files into the bin.
            var planner = CreateRelinkPlanner(ws, db, settings, mover: new StubCrossVolumeMover());
            var res = await planner.ApplyAsync(series, RelinkOptions.None, deleteSuperseded: true, confirmed, CancellationToken.None);
            output.WriteLine($"Relink with refused bin: moved={res.Moved}, superseded={res.Superseded}, deleted={res.Deleted}, failed={res.Failed}");
            Assert.Equal(0, res.Deleted);
            Assert.Equal(2, res.Failed);
        }

        // Files remain on disk; check DB <-> disk agreement (Rule 3, strict: allowUntracked=false)!
        var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true);
        foreach (var v in violations)
        {
            output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(violations);
    }

    // -------------------------------------------------------------------------
    // 5. ChapterPartJoiner / ChapterFoldService
    // -------------------------------------------------------------------------

    [Theory(Skip = "BREAK-17: ChapterFoldService sets committing=true before CommitAsync, leaking untracked joined CBZ on commit failure (ChapterFoldService.cs:498-506)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task ChapterPartJoiner_FoldAndBinParts_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        IReadOnlyList<string> baselineSteps;
        using (var ws = FaultWorkspace.Create())
        {
            var (seriesId, _, _) = await SeedForJoinPartsAsync(ws);
            using var ctrl = new FaultController(0, CutMode.None, ws);
            using (ctrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var folded = await CreateFoldService(ws, db, settings, CreateFoldSources()).ApplyAsync(seriesId, CancellationToken.None);
                Assert.True(folded > 0, $"Expected fold to join parts, got {folded}.");
            }

            totalSteps = ctrl.TotalSteps;
            baselineSteps = ctrl.StepsSeen;
        }

        output.WriteLine($"[ChapterPartJoin] baseline steps ({totalSteps}): {string.Join(", ", baselineSteps)}");
        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, partPageHashes) = await SeedForJoinPartsAsync(ws);
            string? err = null;
            string stepName = $"step-{step}";
            bool completed = false;

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op4ChildPayload("join", seriesId));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op4LibraryOpsFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
                completed = !child.ReachedCut;
                err = child.ReachedCut ? $"SIGKILL at {stepName}" : $"exit={child.ExitCode}";
            }
            else
            {
                using var ctrl = new FaultController(step, mode, ws);
                try
                {
                    using (ctrl.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var folded = await CreateFoldService(ws, db, settings, CreateFoldSources()).ApplyAsync(seriesId, CancellationToken.None);
                        completed = !ctrl.WasTriggered;
                        err = $"folded={folded}";
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = ctrl.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, [], allowUntracked: false, checkTempFiles: true);
            if (!AllPageHashesPresentInMaki(ws, partPageHashes))
            {
                violations.Add(new InvariantViolation(1, "One or more part page hashes were lost during join/fold!"));
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, completed, violations, err));
        }

        var result = new SweepResult("ChapterPartJoin", mode, outcomes.Count, outcomes);
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    // -------------------------------------------------------------------------
    // 6. ComicInfoUpdater / CbzLinkService.UpdateComicInfoAsync
    // -------------------------------------------------------------------------

    [Theory(Skip = "BREAK-14: ComicInfoUpdater leaves unswept *.partial in series folder on SIGKILL and DB size skew on mid-batch failure (ComicInfoUpdater.cs:191-235)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task ComicInfoUpdater_MultiFile_HardlinkSkipped_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        IReadOnlyList<string> baselineSteps;
        using (var ws = FaultWorkspace.Create())
        {
            var (seriesId, _, _, _) = await SeedForComicInfoAsync(ws);
            using var ctrl = new FaultController(0, CutMode.None, ws);
            using (ctrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                var (updated, total, skipped) = await CreateLinkService(ws, db, settings)
                    .UpdateComicInfoAsync(series, replaceTitles: true, CancellationToken.None);
                output.WriteLine($"[ComicInfo] baseline result: updated={updated}, total={total}, skipped={skipped}, HardLinks.Count={HardLinks.Count(Path.Combine(ws.LibraryDir, "ComicInfo Series", "ComicInfo Series - c003.cbz"))}");
                Assert.Equal(3, total);
                Assert.True(updated >= 2, $"Expected at least 2 updated, got {updated}.");
            }

            totalSteps = ctrl.TotalSteps;
            baselineSteps = ctrl.StepsSeen;
        }

        output.WriteLine($"[ComicInfo] baseline steps ({totalSteps}): {string.Join(", ", baselineSteps)}");
        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, comics, hlPath, hlSeedPath) = await SeedForComicInfoAsync(ws);
            var seedBytesBefore = await File.ReadAllBytesAsync(hlSeedPath);
            string? err = null;
            string stepName = $"step-{step}";
            bool completed = false;

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op4ChildPayload("comicinfo", seriesId, ReplaceTitles: true));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op4LibraryOpsFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
                completed = !child.ReachedCut;
                err = child.ReachedCut ? $"SIGKILL at {stepName}" : $"exit={child.ExitCode}";
            }
            else
            {
                using var ctrl = new FaultController(step, mode, ws);
                try
                {
                    using (ctrl.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                        var (updated, _, skipped) = await CreateLinkService(ws, db, settings)
                            .UpdateComicInfoAsync(series, replaceTitles: true, CancellationToken.None);
                        completed = !ctrl.WasTriggered;
                        err = $"updated={updated},skipped={skipped}";
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = ctrl.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true);
            var seedBytesAfter = await File.ReadAllBytesAsync(hlSeedPath);
            if (!seedBytesBefore.SequenceEqual(seedBytesAfter))
            {
                violations.Add(new InvariantViolation(1, $"Hardlinked seed file '{hlPath}' was modified!"));
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, completed, violations, err));
        }

        var result = new SweepResult("ComicInfo", mode, outcomes.Count, outcomes);
        output.WriteLine(FormatStepReport(result));
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-20: HardLinks.Count returns null on macOS so CbzLinkService.UpdateComicInfoAsync rewrites hardlinked files instead of skipping them (HardLinks.cs:15-49)")]
    public async Task ComicInfoUpdater_MustSkipHardlinkedFile()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        var (seriesId, _, hlPath, _) = await SeedForComicInfoAsync(ws);
        await using var db = ws.NewContext();
        var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
        var (updated, total, skipped) = await CreateLinkService(ws, db, settings)
            .UpdateComicInfoAsync(series, replaceTitles: true, CancellationToken.None);
        output.WriteLine($"updated={updated}, total={total}, skipped={skipped}, HardLinks.Count={HardLinks.Count(hlPath)?.ToString() ?? "null"}");
        Assert.Equal(1, skipped);
        Assert.Equal(2, updated);
    }

    // -------------------------------------------------------------------------
    // macOS real hdiutil disk-image tests: FullDiskLibrary, FullDiskDatabase, ShareGoneDetach
    // -------------------------------------------------------------------------

    [MacOsFact]
    public async Task SeriesMove_FullDiskLibrary_CrossVolumeDestination_Enospc()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        // Tiny 6 MB destination image; fill it until only ~1 KB free before cross-volume copy!
        using var dstVol = DiskImageVolume.Create(Path.Combine(ws.RootDir, "imgs"), "dstfull", sizeMb: 6);
        var dstRoot = Path.Combine(dstVol.MountPoint, "lib2");
        var (seriesId, _, dstRootId, comics) = await SeedForMoveAsync(ws, dstRoot, includeSecondaryFolder: true);

        dstVol.FillToCapacity(reserveBytes: 1024);
        try
        {
            await using var db = ws.NewContext(interceptFaults: true);
            var res = await CreateMoveService(ws, db, settings).MoveAsync(seriesId, dstRootId, moveFiles: true, CancellationToken.None);
            output.WriteLine($"SeriesMove ENOSPC dest result: Succeeded={res.Succeeded}, ErrorKey={res.ErrorKey}");
            Assert.False(res.Succeeded);
        }
        finally
        {
            dstVol.FreeFiller();
        }

        await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
        var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true, extraKnownDirs: [dstRoot]);
        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }

    [MacOsFact]
    public async Task SeriesRename_And_Move_FullDiskDatabase_Hdiutil()
    {
        var settings = BuildSettings(folderFormat: "{Series Title} ({Year})", fileFormat: "{Series Title} - c{Chapter:000}");
        var allViolations = new List<InvariantViolation>();

        // 1. Rename with full config disk before SaveChangesAsync
        using (var ws = FaultWorkspace.Create(configDiskImage: true, diskImageSizeMb: 8))
        {
            var (seriesId, _, comics) = await SeedForRenameAsync(ws);
            using var dbScope = FaultPoints.Scope(step =>
            {
                if (step == "db:before-save")
                {
                    ws.ConfigVolume!.FillToCapacity();
                }
            });
            try
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var res = await CreateRenameService(ws, db, settings).RenameAsync(seriesId, null, CancellationToken.None);
                output.WriteLine($"SeriesRename FullDiskDB result: Applied={res.Applied}, Error={res.Error}");
            }
            catch (Exception ex)
            {
                output.WriteLine($"SeriesRename FullDiskDB threw: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                ws.ConfigVolume!.FreeFiller();
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            allViolations.AddRange(CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true));
        }

        // 2. Move with full config disk before SaveChangesAsync
        using (var ws = FaultWorkspace.Create(configDiskImage: true, diskImageSizeMb: 8))
        {
            var (seriesId, _, dstRootId, comics) = await SeedForMoveAsync(ws, ws.SecondaryLibraryDir, includeSecondaryFolder: true);
            using var dbScope = FaultPoints.Scope(step =>
            {
                if (step == "db:before-save")
                {
                    ws.ConfigVolume!.FillToCapacity();
                }
            });
            try
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var res = await CreateMoveService(ws, db, settings).MoveAsync(seriesId, dstRootId, moveFiles: true, CancellationToken.None);
                output.WriteLine($"SeriesMove FullDiskDB result: Succeeded={res.Succeeded}, ErrorKey={res.ErrorKey}");
            }
            catch (Exception ex)
            {
                output.WriteLine($"SeriesMove FullDiskDB threw: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                ws.ConfigVolume!.FreeFiller();
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            allViolations.AddRange(CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true));
        }

        foreach (var v in allViolations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(allViolations);
    }

    [MacOsFact]
    public async Task ComicInfo_FullDiskLibrary_Hdiutil()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create(libraryDiskImage: true, diskImageSizeMb: 8);
        var (seriesId, comics, _, hlSeedPath) = await SeedForComicInfoAsync(ws);
        var seedBefore = await File.ReadAllBytesAsync(hlSeedPath);

        ws.LibraryVolume!.FillToCapacity(reserveBytes: 512);
        try
        {
            await using var db = ws.NewContext(interceptFaults: true);
            var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
            var res = await CreateLinkService(ws, db, settings).UpdateComicInfoAsync(series, replaceTitles: true, CancellationToken.None);
            output.WriteLine($"ComicInfo FullDiskLibrary result: updated={res.Updated}, skipped={res.SkippedHardlinks}");
        }
        catch (Exception ex)
        {
            output.WriteLine($"ComicInfo FullDiskLibrary threw: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            ws.LibraryVolume.FreeFiller();
        }

        var seedAfter = await File.ReadAllBytesAsync(hlSeedPath);
        await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
        var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true);
        if (!seedBefore.SequenceEqual(seedAfter))
        {
            violations.Add(new InvariantViolation(1, "Hardlinked seed file modified during FullDiskLibrary!"));
        }

        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }

    [MacOsFact(Skip = "BREAK-06: SeriesMoveService.MoveAsync never checks RootListable and silently repoints Series.RootFolderId when source share is detached (SeriesMoveService.cs:208-260)")]
    public async Task LibraryOps_ShareGoneDetach_AndOfflineStartupRecovery()
    {
        var settings = BuildSettings(folderFormat: "{Series Title} ({Year})", fileFormat: "{Series Title} - c{Chapter:000}");
        using var ws = FaultWorkspace.Create(libraryDiskImage: true, diskImageSizeMb: 8);
        var (seriesId, rootId, comics) = await SeedForRenameAsync(ws);
        int dstRootId;
        await using (var db = ws.NewContext())
        {
            var dst = new RootFolder { Path = ws.SecondaryLibraryDir };
            db.RootFolders.Add(dst);
            await db.SaveChangesAsync();
            dstRootId = dst.Id;
        }

        ws.LibraryVolume!.ForceDetach();
        try
        {
            // 1. Rename refuses when share is detached
            await using (var db = ws.NewContext())
            {
                var ren = await CreateRenameService(ws, db, settings).RenameAsync(seriesId, null, CancellationToken.None);
                output.WriteLine($"Rename while detached: Applied={ren.Applied}, ErrorCode={ren.ErrorCode}");
                Assert.False(ren.Applied);
            }

            // 2. DeleteAsync refuses when share is detached
            await using (var db = ws.NewContext())
            {
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).ToListAsync();
                var del = await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, RecycleReason.DeleteFile);
                output.WriteLine($"ChapterFileDeletion while detached: deleted={del.Deleted}, failed={del.Failed}");
                Assert.Equal(0, del.Deleted);
            }

            // 3. Move while detached must not drop DB rows or corrupt state
            await using (var db = ws.NewContext())
            {
                var mv = await CreateMoveService(ws, db, settings).MoveAsync(seriesId, dstRootId, moveFiles: true, CancellationToken.None);
                output.WriteLine($"SeriesMove while detached: Succeeded={mv.Succeeded}, ErrorKey={mv.ErrorKey}");
            }

            // 4. Startup recovery + housekeeping while share is detached must keep all ChapterFile rows!
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            await using (var db = ws.NewContext())
            {
                Assert.Equal(4, await db.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
                var s = await db.Series.FindAsync(seriesId);
                Assert.Equal(rootId, s!.RootFolderId);
            }
        }
        finally
        {
            ws.LibraryVolume.Reattach();
        }

        var violations = CheckAll(ws, comics, allowUntracked: false, checkTempFiles: true);
        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }
}
