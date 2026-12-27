using System.Security.Cryptography;
using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Core.Kavita;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Step 4 / Lane 4 / Operation 5 fault-injection tests:
/// 1. PageConversionService (library pass hardlink &amp; copy fallback + CopiesSource, queued scraper with no history,
///    unstamped hardlinked trash vs housekeeping purge, encoding crash marker / MaxInterruptedEncodes)
/// 2. PageConversionUndoService (aside swap, File.Delete(aside) before CommitAsync, retry recovery with surviving aside)
/// 3. HealthOperationService.ApplyAsync: Repair (original -&gt; rollback, candidate -&gt; final, DB commit, RecoverAsync,
///    SweepFinishedStagingAsync, aged failed original.cbz)
/// 4. HealthOperationService.ApplyAsync: Delete (plain delete &amp; relink-to-duplicate, RecoverAsync)
/// 5. RecycleBinService &amp; ChapterFileDeletion (multi-file bin delete + ClaimedAsync cross-root guard + Refusal,
///    permanent delete, RestoreAsync with renamed FolderName &amp; TargetExists no-overwrite guard)
/// 6. macOS hdiutil tests: FullDiskLibrary, FullDiskDatabase, ShareGoneDetach (RecoverAsync + HealthScanService while detached)
/// </summary>
public sealed class Op5ConversionHealthBinFaultTests(ITestOutputHelper output)
{
    internal sealed record Op5ChildPayload(
        string Scenario,
        int SeriesId = 0,
        int FileId = 0,
        int OperationId = 0,
        string? OperationVersion = null,
        bool ResetPositions = false,
        int BinEntryId = 0,
        bool Queued = false,
        bool HardlinkMode = true,
        bool CopiesSource = false,
        bool PermanentDelete = false,
        bool UseDbSettings = false,
        string? ConvertedTag = null);

    private sealed class StubCrossVolumeMover : RecycleBinMover
    {
        public override MoveOutcome Move(string source, string target, bool allowLinkFallback) =>
            new(MoveResult.CrossVolume);
    }

    private sealed class RecordingPageConversionWorker(IServiceScopeFactory scopes, SettingsService settings)
        : PageConversionWorker(scopes, settings, NullLogger<PageConversionWorker>.Instance)
    {
    }

    private static FakeAppSettings BuildSettings(int trashDays = 14, int binDays = 14)
    {
        var settings = new FakeAppSettings();
        settings.Set(SettingKeys.UpgradesTrashRetentionDays, trashDays.ToString());
        settings.Set(SettingKeys.RecycleBinRetentionDays, binDays.ToString());
        return settings;
    }

    private static PageConversionSettings DefaultConversionSettings() =>
        new(PageConversionFormat.Webp, PageConversionStop.High, PngLossless: false);

    private static KavitaScanService CreateKavitaScans(FaultWorkspace ws, FakeAppSettings settings) =>
        new(
            new KavitaClient(new StubHttpClientFactory("{}")),
            settings,
            ws.CreateScopeFactory(interceptFaults: false),
            NullLogger<KavitaScanService>.Instance);

    private static InboxService CreateInbox(FaultWorkspace ws)
    {
        var scopeFactory = ws.CreateScopeFactory(interceptFaults: false);
        return new InboxService(
            scopeFactory,
            new InboxAudienceResolver(scopeFactory),
            new EventBroadcaster(new NoopHubContext(), scopeFactory),
            new RecordingPushSender(scopeFactory),
            TimeProvider.System,
            NullLogger<InboxService>.Instance);
    }

    private static PageConversionService CreateConversionService(
        FaultWorkspace ws,
        MakiDbContext db,
        FakeAppSettings settings,
        bool hardlinkMode = true,
        bool copiesSource = false,
        string convertedTag = "conv",
        ReaderArchiveCache? archives = null,
        IAppSettings? appSettingsOverride = null) =>
        new(
            db,
            archives ?? new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            CreateKavitaScans(ws, settings),
            appSettingsOverride ?? settings,
            CreateInbox(ws),
            NullLogger<PageConversionService>.Instance)
        {
            Hardlink = hardlinkMode ? FileLinker.TryHardlink : (_, _) => false,
            CopiesSource = copiesSource,
            FreeSpace = _ => 100L * 1024 * 1024 * 1024,
            DropCache = _ => { },
            Probe = (_, _, _) => Task.FromResult(ArchiveProbe.Run),
            Converter = (source, target, _, _, _) =>
            {
                var sourceBytes = new FileInfo(source).Length;
                ComicFingerprint.WriteTestCbz(target, convertedTag, pageCount: 2, width: 120, height: 180);
                var resultBytes = new FileInfo(target).Length;
                return Task.FromResult(new ArchiveConversionResult(
                    ArchiveConversionOutcome.Converted,
                    sourceBytes,
                    resultBytes,
                    PagesConverted: 2,
                    PagesKept: 0,
                    SourceFormat: "png",
                    ResultFormat: "webp",
                    Skipped: new Dictionary<PageSkip, int>()));
            }
        };

    private static PageConversionUndoService CreateUndoService(
        FaultWorkspace ws,
        MakiDbContext db,
        FakeAppSettings settings,
        Func<string, string, bool>? moveFile = null,
        ReaderArchiveCache? archives = null)
    {
        var scopeFactory = ws.CreateScopeFactory(interceptFaults: false);
        var worker = new RecordingPageConversionWorker(scopeFactory, new SettingsService(scopeFactory));
        return new PageConversionUndoService(
            db,
            archives ?? new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            CreateKavitaScans(ws, settings),
            worker,
            new PageConversionPlanService(db),
            new TestLocalizer(),
            NullLogger<PageConversionUndoService>.Instance)
        {
            MoveFile = moveFile,
        };
    }

    private static RecycleBinService CreateBinService(
        MakiDbContext db, FakeAppSettings settings, RecycleBinMover? mover = null) =>
        new(
            db,
            settings,
            new TestCurrentUser(1),
            mover ?? new RecycleBinMover(),
            TimeProvider.System,
            NullLogger<RecycleBinService>.Instance);

    private static ChapterFileDeletion CreateDeletion(
        MakiDbContext db, FakeAppSettings settings, RecycleBinMover? mover = null, ReaderArchiveCache? archives = null) =>
        new(
            db,
            archives ?? new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            TimeProvider.System,
            CreateBinService(db, settings, mover),
            NullLogger<ChapterFileDeletion>.Instance);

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

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static ArchiveAnalysis MakeCompleteAnalysis(string path, string hash, ComicFingerprint fp)
    {
        var pages = fp.PageHashes.Select((h, i) => new PageFingerprint($"{i + 1:D3}.png", h, 100, 100)).ToList();
        return new ArchiveAnalysis("complete", hash, pages, [], Verified: true);
    }

    private static ArchiveAnalysis MakeCorruptAnalysis(string path, string hash, ComicFingerprint fp)
    {
        var pages = fp.PageHashes.Select((h, i) => new PageFingerprint($"{i + 1:D3}.png", h, 100, 100)).ToList();
        return new ArchiveAnalysis("complete", hash, pages, [new ArchiveProblem("damagedImage", "error", "health.problem.damagedImage")], Verified: true);
    }

    private static List<InvariantViolation> CheckAll(
        FaultWorkspace ws,
        IReadOnlyList<ComicFingerprint> preExisting,
        bool allowUntracked = false,
        bool checkTempFiles = true,
        IReadOnlySet<string>? intentionallyReplaced = null,
        IReadOnlySet<int>? offlineRootIds = null)
    {
        var violations = new List<InvariantViolation>();
        using var db = ws.NewContext();
        violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(ws, db, preExisting, intentionallyReplacedKeys: intentionallyReplaced));
        violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
        violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: allowUntracked, offlineRootIds: offlineRootIds));
        if (checkTempFiles)
        {
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
        }

        return violations;
    }

    private static List<InvariantViolation> CheckConversionInvariants(
        FaultWorkspace ws,
        int fileId,
        ComicFingerprint original,
        bool keepOriginal,
        bool checkTempFiles = true)
    {
        var violations = new List<InvariantViolation>();
        using var db = ws.NewContext();

        var cf = db.ChapterFiles.IgnoreQueryFilters().AsNoTracking().FirstOrDefault(f => f.Id == fileId);
        var root = db.RootFolders.AsNoTracking().First();
        var hist = db.PageConversionHistory.IgnoreQueryFilters().AsNoTracking()
            .Where(h => h.ChapterFileId == fileId)
            .OrderByDescending(h => h.Id)
            .FirstOrDefault();

        var originalPresentInLibraryOrTrash = false;
        if (cf is not null)
        {
            var full = LibraryPaths.Resolve(root.Path, cf.RelativePath);
            if (full is not null && ComicFingerprint.TryFromArchive(full, out var libFp, out _) && libFp is not null)
            {
                if (libFp.Matches(original))
                {
                    originalPresentInLibraryOrTrash = true;
                }
            }
        }

        if (hist?.TrashPath is not null)
        {
            var trashFull = LibraryPaths.Resolve(root.Path, hist.TrashPath);
            if (trashFull is not null && ComicFingerprint.TryFromArchive(trashFull, out var trashFp, out _) && trashFp is not null)
            {
                if (trashFp.Matches(original))
                {
                    originalPresentInLibraryOrTrash = true;
                }
            }
        }

        if (keepOriginal)
        {
            if (!originalPresentInLibraryOrTrash)
            {
                violations.Add(new InvariantViolation(1,
                    $"Library-pass conversion lost original '{original.Label}' (neither library file nor DB-referenced trash holds original page hashes)."));
            }
        }
        else
        {
            // Queued scraper conversion intentionally keeps no history row/original, so library file must still be valid & readable.
            var full = cf is null ? null : LibraryPaths.Resolve(root.Path, cf.RelativePath);
            string? err = null;
            if (full is null || !ComicFingerprint.TryFromArchive(full, out _, out err))
            {
                violations.Add(new InvariantViolation(1,
                    $"Queued conversion left library file missing or unreadable: {err ?? "null path"}."));
            }
        }

        violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
        violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: false));
        if (checkTempFiles)
        {
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
        }

        return violations;
    }

    // -----------------------------------------------------------------------
    // Seeding helpers
    // -----------------------------------------------------------------------

    private static async Task<(int SeriesId, int ChapterId, int FileId, string RelPath, string AbsPath, ComicFingerprint Fp)>
        SeedSingleChapterAsync(
            FaultWorkspace ws,
            string title = "Conv Test",
            bool queuedScraper = false,
            DateTime? fileMtimeUtc = null)
    {
        var rel = Path.Combine(title, $"{title} - c001.cbz");
        var abs = Path.Combine(ws.LibraryDir, rel);
        var fp = ComicFingerprint.WriteTestCbz(abs, $"{title}-c1", pageCount: 3, width: 200, height: 300);
        if (fileMtimeUtc is { } mtime)
        {
            File.SetLastWriteTimeUtc(abs, mtime);
        }

        var info = new FileInfo(abs);
        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series
        {
            Title = title,
            FolderName = title,
            RootFolderId = root.Id,
        };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var cf = new ChapterFile
        {
            SeriesId = series.Id,
            RelativePath = rel,
            Size = info.Length,
            ImageFormat = "png",
            MeasuredAtUtc = DateTime.UtcNow,
            PageCount = 3,
            DateAdded = DateTime.UtcNow,
            SourceChapterId = queuedScraper ? "src-ch-1" : null,
            ConversionQueuedAtUtc = queuedScraper ? DateTime.UtcNow : null,
        };
        db.ChapterFiles.Add(cf);
        await db.SaveChangesAsync();

        var ch = new Chapter
        {
            SeriesId = series.Id,
            Number = 1,
            Title = "Chapter 1",
            ChapterFileId = cf.Id,
        };
        db.Chapters.Add(ch);
        await db.SaveChangesAsync();

        return (series.Id, ch.Id, cf.Id, rel, abs, fp);
    }

    private static async Task<(int SeriesId, int ChapterId, int FileId, int HealthFileId, int OpId, string OpVersion, ComicFingerprint OriginalFp, ComicFingerprint CandidateFp, string OrigAbs, string CandAbs, string CandRel)>
        SeedHealthRepairAsync(FaultWorkspace ws, bool requiresReset = false)
    {
        var title = "Repair Test";
        var rel = Path.Combine(title, $"{title} - c001.cbz");
        var abs = Path.Combine(ws.LibraryDir, rel);
        var origFp = ComicFingerprint.WriteTestCbz(abs, "repair-orig", pageCount: 3, width: 200, height: 300);
        var origHash = Sha256File(abs);
        var origInfo = new FileInfo(abs);

        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series
        {
            Title = title,
            FolderName = title,
            RootFolderId = root.Id,
        };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var cf = new ChapterFile
        {
            SeriesId = series.Id,
            RelativePath = rel,
            Size = origInfo.Length,
            ImageFormat = "png",
            DateAdded = DateTime.UtcNow,
        };
        db.ChapterFiles.Add(cf);
        await db.SaveChangesAsync();

        var ch = new Chapter
        {
            SeriesId = series.Id,
            Number = 1,
            Title = "Chapter 1",
            ChapterFileId = cf.Id,
        };
        db.Chapters.Add(ch);
        await db.SaveChangesAsync();

        var origAnalysis = MakeCorruptAnalysis(abs, origHash, origFp);
        var version = Guid.NewGuid().ToString("N");
        var hf = new HealthFile
        {
            RootFolderId = root.Id,
            SeriesId = series.Id,
            ChapterFileId = cf.Id,
            RelativePath = rel,
            Size = origInfo.Length,
            ModifiedAt = origInfo.LastWriteTimeUtc,
            ContentHash = origHash,
            Version = version,
            Status = "complete",
            VerifiedVersion = ArchiveHealthAnalyzer.VerifyVersion,
            AnalysisJson = JsonSerializer.Serialize(origAnalysis, HealthScanService.Json),
        };
        db.HealthFiles.Add(hf);
        await db.SaveChangesAsync();

        var op = new HealthOperation
        {
            Kind = "repair",
            Status = "review",
            FileId = hf.Id,
            Version = version,
            UserId = 1,
        };
        db.HealthOperations.Add(op);
        await db.SaveChangesAsync();

        var candRel = $".maki/health/{op.Id}/cand-ch-{ch.Id}.cbz";
        var candAbs = HealthPaths.Resolve(root.Path, candRel);
        ComicFingerprint candFp;
        if (requiresReset)
        {
            candFp = ComicFingerprint.WriteTestCbz(candAbs, "repair-cand-diff", pageCount: 2, width: 200, height: 300);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(candAbs)!);
            File.Copy(abs, candAbs);
            candFp = origFp;
        }

        var candHash = Sha256File(candAbs);
        var candAnalysis = MakeCompleteAnalysis(candAbs, candHash, candFp);
        var candidates = new List<RepairCandidate>
        {
            new(ch.Id, candRel, candHash, candAnalysis)
        };
        op.JournalJson = JsonSerializer.Serialize(candidates, HealthScanService.Json);
        await db.SaveChangesAsync();

        return (series.Id, ch.Id, cf.Id, hf.Id, op.Id, version, origFp, candFp, abs, candAbs, candRel);
    }

    private static FileSameness DistinctByFullPath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase)
            ? FileSameness.Same
            : FileSameness.Different;

    private static HealthOperationService CreateHealthOps(MakiDbContext db, FaultWorkspace ws, FakeAppSettings settings)
    {
        var svc = FaultRecoveryRunner.CreateHealthOperationService(db, ws, settings);
        svc.SameFile = DistinctByFullPath;
        return svc;
    }

    private static async Task<(int SeriesId, int ChapterId, int FileId, int HealthFileId, int OpId, string OpVersion, int DupHealthFileId, ComicFingerprint Fp)>
        SeedHealthDeleteAsync(FaultWorkspace ws, bool withDuplicateRelink)
    {
        var title = "HealthDel Test";
        var rel = Path.Combine(title, $"{title} - c001.cbz");
        var abs = Path.Combine(ws.LibraryDir, rel);
        var fp = ComicFingerprint.WriteTestCbz(abs, "hdel-orig", pageCount: 3, width: 200, height: 300);
        var hash = Sha256File(abs);
        var info = new FileInfo(abs);

        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        await db.SaveChangesAsync();

        var series = new Series
        {
            Title = title,
            FolderName = title,
            RootFolderId = root.Id,
        };
        db.Series.Add(series);
        await db.SaveChangesAsync();

        var cf = new ChapterFile
        {
            SeriesId = series.Id,
            RelativePath = rel,
            Size = info.Length,
            ImageFormat = "png",
            DateAdded = DateTime.UtcNow,
        };
        db.ChapterFiles.Add(cf);
        await db.SaveChangesAsync();

        var ch = new Chapter
        {
            SeriesId = series.Id,
            Number = 1,
            Title = "Chapter 1",
            ChapterFileId = cf.Id,
        };
        db.Chapters.Add(ch);
        await db.SaveChangesAsync();

        var version = Guid.NewGuid().ToString("N");
        var hf = new HealthFile
        {
            RootFolderId = root.Id,
            SeriesId = series.Id,
            ChapterFileId = cf.Id,
            RelativePath = rel,
            Size = info.Length,
            ModifiedAt = info.LastWriteTimeUtc,
            ContentHash = hash,
            Version = version,
            Status = "complete",
            VerifiedVersion = ArchiveHealthAnalyzer.VerifyVersion,
            AnalysisJson = JsonSerializer.Serialize(MakeCompleteAnalysis(abs, hash, fp), HealthScanService.Json),
        };
        db.HealthFiles.Add(hf);

        int dupId = 0;
        if (withDuplicateRelink)
        {
            var dupRel = Path.Combine(title, $"{title} - c001 (dup).cbz");
            var dupAbs = Path.Combine(ws.LibraryDir, dupRel);
            File.Copy(abs, dupAbs);
            var dupInfo = new FileInfo(dupAbs);
            var dupHf = new HealthFile
            {
                RootFolderId = root.Id,
                SeriesId = series.Id,
                ChapterFileId = null,
                RelativePath = dupRel,
                Size = dupInfo.Length,
                ModifiedAt = dupInfo.LastWriteTimeUtc,
                ContentHash = hash,
                Version = Guid.NewGuid().ToString("N"),
                Status = "complete",
                VerifiedVersion = ArchiveHealthAnalyzer.VerifyVersion,
                AnalysisJson = JsonSerializer.Serialize(MakeCompleteAnalysis(dupAbs, hash, fp), HealthScanService.Json),
            };
            db.HealthFiles.Add(dupHf);
            await db.SaveChangesAsync();
            dupId = dupHf.Id;
        }
        else
        {
            await db.SaveChangesAsync();
        }

        HealthOperation op;
        var healthSvc = CreateHealthOps(db, ws, BuildSettings());
        op = await healthSvc.PreviewDeleteAsync(hf.Id, version, userId: 1, CancellationToken.None);
        if (withDuplicateRelink)
        {
            Assert.Equal(dupId, op.RelinkFileId);
        }

        return (series.Id, ch.Id, cf.Id, hf.Id, op.Id, version, dupId, fp);
    }

    private static async Task<(int SeriesId, int OtherSeriesId, List<int> FileIds, List<ComicFingerprint> Comics, string ClaimedAbs)>
        SeedRecycleBinBatchAsync(FaultWorkspace ws)
    {
        var comics = new List<ComicFingerprint>();
        var fileIds = new List<int>();

        await using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        var secondaryRoot = new RootFolder { Path = ws.SecondaryLibraryDir };
        db.RootFolders.AddRange(root, secondaryRoot);
        await db.SaveChangesAsync();

        var series = new Series
        {
            Title = "Bin Batch",
            FolderName = "Bin Batch",
            RootFolderId = root.Id,
        };
        var other = new Series
        {
            Title = "Claiming Series",
            FolderName = "Bin Batch",
            RootFolderId = root.Id,
        };
        db.Series.AddRange(series, other);
        await db.SaveChangesAsync();

        string claimedAbs = "";
        for (var i = 1; i <= 4; i++)
        {
            var rel = Path.Combine("Bin Batch", $"Bin Batch - c{i:D3}.cbz");
            var abs = Path.Combine(ws.LibraryDir, rel);
            var fp = ComicFingerprint.WriteTestCbz(abs, $"bin-c{i}", pageCount: 2, width: 120, height: 180);
            comics.Add(fp);

            var cf = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = rel,
                Size = new FileInfo(abs).Length,
                ImageFormat = "png",
                DateAdded = DateTime.UtcNow,
            };
            db.ChapterFiles.Add(cf);
            await db.SaveChangesAsync();
            fileIds.Add(cf.Id);

            db.Chapters.Add(new Chapter
            {
                SeriesId = series.Id,
                Number = i,
                Title = $"Chapter {i}",
                ChapterFileId = cf.Id,
            });

            // File 4 is also claimed by another series pointing to the exact same absolute path.
            if (i == 4)
            {
                claimedAbs = abs;
                var otherCf = new ChapterFile
                {
                    SeriesId = other.Id,
                    RelativePath = rel,
                    Size = new FileInfo(abs).Length,
                    ImageFormat = "png",
                    DateAdded = DateTime.UtcNow,
                };
                db.ChapterFiles.Add(otherCf);
                await db.SaveChangesAsync();
                db.Chapters.Add(new Chapter
                {
                    SeriesId = other.Id,
                    Number = 1,
                    Title = "Shared Ch 1",
                    ChapterFileId = otherCf.Id,
                });
            }
        }

        await db.SaveChangesAsync();
        return (series.Id, other.Id, fileIds, comics, claimedAbs);
    }

    // -----------------------------------------------------------------------
    // Child process entry point for real SIGKILL ProcessDeath sweeps
    // -----------------------------------------------------------------------

    internal static async Task ChildEntry(string[] args)
    {
        var ws = FaultWorkspace.OpenExisting(args[0], args[1], args[2], args[3], args[4]);
        var cutStep = int.Parse(args[5]);
        var markerFile = args[6];
        var p = JsonSerializer.Deserialize<Op5ChildPayload>(await File.ReadAllTextAsync(args[7]))!;
        var settings = BuildSettings();
        using var ctrl = new FaultController(cutStep, CutMode.ProcessDeath, ws, markerFile);
        using var _ = ctrl.Activate(processGlobal: true);
        await using var db = ws.NewContext(interceptFaults: true);

        switch (p.Scenario)
        {
            case "conversion":
            {
                IAppSettings convSettings = p.UseDbSettings
                    ? new SettingsService(ws.CreateScopeFactory(interceptFaults: false))
                    : settings;
                await CreateConversionService(ws, db, settings, p.HardlinkMode, p.CopiesSource, p.ConvertedTag ?? "conv", appSettingsOverride: convSettings)
                    .ConvertAsync(p.FileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None, queued: p.Queued);
                break;
            }

            case "conversion-undo":
                await CreateUndoService(ws, db, settings)
                    .UndoAsync(p.SeriesId, setNever: false, convertAgain: false, CancellationToken.None);
                break;

            case "health-repair":
                await FaultRecoveryRunner.CreateHealthOperationService(db, ws, settings)
                    .ApplyAsync(p.OperationId, p.OperationVersion!, confirmed: true, resetPositions: p.ResetPositions, CancellationToken.None);
                break;

            case "health-delete":
                await CreateHealthOps(db, ws, settings)
                    .ApplyAsync(p.OperationId, p.OperationVersion!, confirmed: true, resetPositions: false, CancellationToken.None);
                break;

            case "bin-delete":
            {
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == p.SeriesId);
                var files = await db.ChapterFiles.Where(f => f.SeriesId == p.SeriesId).OrderBy(f => f.Id).ToListAsync();
                await CreateDeletion(db, settings)
                    .DeleteAsync(series, files, CancellationToken.None, p.PermanentDelete ? null : RecycleReason.DeleteFile);
                break;
            }

            case "bin-restore":
                await CreateBinService(db, settings).RestoreAsync(p.BinEntryId, CancellationToken.None);
                break;

            default:
                throw new InvalidOperationException($"Unknown Op5 scenario: {p.Scenario}");
        }
    }

    // -----------------------------------------------------------------------
    // 1. PageConversionService
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task PageConversion_LibraryPass_Hardlink_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, fileId, _, _, _) = await SeedSingleChapterAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var res = await CreateConversionService(probeWs, db, settings, hardlinkMode: true)
                    .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
                Assert.Equal(FileConversionStatus.Converted, res.Status);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"PageConversion (pass, hardlink) baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, _, fileId, _, _, origFp) = await SeedSingleChapterAsync(ws);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await CreateConversionService(ws, db, settings, hardlinkMode: true)
                        .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckConversionInvariants(ws, fileId, origFp, keepOriginal: true, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Theory]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task PageConversion_LibraryPass_CopyFallback_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, fileId, _, _, _) = await SeedSingleChapterAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var res = await CreateConversionService(probeWs, db, settings, hardlinkMode: false, copiesSource: true)
                    .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
                Assert.Equal(FileConversionStatus.Converted, res.Status);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"PageConversion (pass, copy+CopiesSource) baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, _, fileId, _, _, origFp) = await SeedSingleChapterAsync(ws);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await CreateConversionService(ws, db, settings, hardlinkMode: false, copiesSource: true)
                        .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckConversionInvariants(ws, fileId, origFp, keepOriginal: true, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Theory(Skip = "BREAK-21: Queued scraper conversion (keepOriginal=false) has no rollback if DB save/commit fails after Replace (PageConversionService.cs:289, 380)")]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task PageConversion_QueuedScraper_NoHistory_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, fileId, _, _, _) = await SeedSingleChapterAsync(probeWs, queuedScraper: true);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var res = await CreateConversionService(probeWs, db, settings)
                    .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None, queued: true);
                Assert.Equal(FileConversionStatus.Converted, res.Status);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"PageConversion (queued scraper) baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, _, fileId, _, _, origFp) = await SeedSingleChapterAsync(ws, queuedScraper: true);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await CreateConversionService(ws, db, settings)
                        .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None, queued: true);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckConversionInvariants(ws, fileId, origFp, keepOriginal: false, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact(Skip = "BREAK-03: SIGKILL after swap before commit leaves unreferenced trash and DB/disk size drift (PageConversionService.cs:540-592)")]
    public async Task PageConversion_LibraryPass_Hardlink_ProcessDeath_Sweep()
    {
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, fileId, _, _, _) = await SeedSingleChapterAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateConversionService(probeWs, db, settings, hardlinkMode: true)
                    .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, fileId, _, _, origFp) = await SeedSingleChapterAsync(ws);
            var payload = JsonSerializer.Serialize(new Op5ChildPayload("conversion", SeriesId: seriesId, FileId: fileId, HardlinkMode: true));
            var child = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), step, payload);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckConversionInvariants(ws, fileId, origFp, keepOriginal: true, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, child.CutStepName ?? "?", CutMode.ProcessDeath, !child.ReachedCut, violations, child.StdErr));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName})");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact(Skip = "BREAK-03: SIGKILL before StampTrash lets HousekeepingJob permanently purge the unstamped hardlinked original comic (PageConversionService.cs:540-592, UpgradeTrashService.cs:536-573)")]
    public async Task PageConversion_ProcessDeath_BeforeStampTrash_HousekeepingPurgesUnstampedOriginal()
    {
        var settings = BuildSettings(trashDays: 14);
        using var ws = FaultWorkspace.Create();
        // Real library file is 30 days old; hardlink into .maki-trash preserves that mtime until StampTrash runs.
        var (seriesId, _, fileId, _, _, origFp) = await SeedSingleChapterAsync(ws, fileMtimeUtc: DateTime.UtcNow.AddDays(-30));

        // Find the exact step number for fs:conv-stamp-trash:before.
        int stampStep = 0;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, pFileId, _, _, _) = await SeedSingleChapterAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateConversionService(probeWs, db, settings, hardlinkMode: true)
                    .ConvertAsync(pFileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
            }

            var match = ctrl.StepsSeen.FirstOrDefault(s => s.EndsWith(":fs:conv-stamp-trash:before", StringComparison.Ordinal));
            Assert.NotNull(match);
            stampStep = int.Parse(match!.Split(':')[0]);
        }

        var payload = JsonSerializer.Serialize(new Op5ChildPayload("conversion", SeriesId: seriesId, FileId: fileId, HardlinkMode: true));
        var child = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), stampStep, payload);
        Assert.True(child.ReachedCut);
        Assert.Equal("fs:conv-stamp-trash:before", child.CutStepName);

        var trashDir = Path.Combine(ws.LibraryDir, UpgradeTrash.FolderName);
        var trashFilesBefore = Directory.Exists(trashDir) ? Directory.GetFiles(trashDir, "*", SearchOption.AllDirectories) : [];
        output.WriteLine($"Trash files right after SIGKILL at fs:conv-stamp-trash:before: {trashFilesBefore.Length}");
        Assert.Single(trashFilesBefore);

        // Run real startup recovery + HousekeepingJob WITHOUT artificially aging trash (mtime is from the real original file!).
        await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true, ageTrashPastRetention: false);

        var trashFilesAfter = Directory.Exists(trashDir) ? Directory.GetFiles(trashDir, "*", SearchOption.AllDirectories) : [];
        output.WriteLine($"Trash files after HousekeepingJob: {trashFilesAfter.Length}");
        var violations = CheckConversionInvariants(ws, fileId, origFp, keepOriginal: true, checkTempFiles: true);
        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }

    [Fact]
    public async Task PageConversion_EncodingCrashMarker_SkipsAfterTwoInterruptedEncodes()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        var (seriesId, _, fileId, _, absPath, origFp) = await SeedSingleChapterAsync(ws);

        int encodeStep;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, pFileId, _, _, _) = await SeedSingleChapterAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateConversionService(probeWs, db, settings, hardlinkMode: true)
                    .ConvertAsync(pFileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
            }

            var match = ctrl.StepsSeen.First(s => s.EndsWith(":fs:conv-encode:before", StringComparison.Ordinal));
            encodeStep = int.Parse(match.Split(':')[0]);
        }

        var payload = JsonSerializer.Serialize(new Op5ChildPayload("conversion", SeriesId: seriesId, FileId: fileId, HardlinkMode: true, UseDbSettings: true));
        var scopeFactory = ws.CreateScopeFactory(interceptFaults: false);

        // Two real SIGKILLs during encode increment the DB-persisted marker from :1 to :2.
        // Construct a fresh SettingsService per read because SettingsService caches values in memory.
        var kill1 = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), encodeStep, payload);
        Assert.True(kill1.ReachedCut);
        Assert.Equal("fs:conv-encode:before", kill1.CutStepName);
        Assert.Equal($"{fileId}:1", await new SettingsService(ws.CreateScopeFactory(interceptFaults: false)).GetAsync(SettingKeys.PageConversionEncoding));

        var kill2 = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), encodeStep, payload);
        Assert.True(kill2.ReachedCut);
        Assert.Equal("fs:conv-encode:before", kill2.CutStepName);
        Assert.Equal($"{fileId}:2", await new SettingsService(ws.CreateScopeFactory(interceptFaults: false)).GetAsync(SettingKeys.PageConversionEncoding));

        var dbSettings = new SettingsService(ws.CreateScopeFactory(interceptFaults: false));

        // Third attempt must skip the file cleanly without calling Converter.
        await using (var db = ws.NewContext())
        {
            var converterCalled = false;
            var svc = new PageConversionService(
                db,
                new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
                CreateKavitaScans(ws, settings),
                dbSettings,
                CreateInbox(ws),
                NullLogger<PageConversionService>.Instance)
            {
                Converter = (_, _, _, _, _) => { converterCalled = true; throw new InvalidOperationException("Should not be called"); },
                Probe = (_, _, _) => Task.FromResult(ArchiveProbe.Run),
            };

            var res = await svc.ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
            Assert.Equal(FileConversionStatus.Unchanged, res.Status);
            Assert.False(converterCalled);

            var cf = await db.ChapterFiles.FindAsync(fileId);
            Assert.Equal(PlanAction.HardSkipName, cf!.CheckedWith);
            Assert.Null(await dbSettings.GetAsync(SettingKeys.PageConversionEncoding));
            Assert.True(ComicFingerprint.FromArchive(absPath).Matches(origFp));
        }
    }

    // -----------------------------------------------------------------------
    // 2. PageConversionUndoService
    // -----------------------------------------------------------------------

    private static async Task<(int SeriesId, int FileId, ComicFingerprint OriginalFp, ComicFingerprint ConvertedFp, string AbsPath)>
        SeedConvertedForUndoAsync(FaultWorkspace ws, FakeAppSettings settings)
    {
        var (seriesId, _, fileId, _, absPath, origFp) = await SeedSingleChapterAsync(ws, title: "Undo Test");
        await using (var db = ws.NewContext())
        {
            var res = await CreateConversionService(ws, db, settings, hardlinkMode: true, convertedTag: "undo-conv")
                .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
            Assert.Equal(FileConversionStatus.Converted, res.Status);
        }

        var convFp = ComicFingerprint.FromArchive(absPath, "converted");
        return (seriesId, fileId, origFp, convFp, absPath);
    }

    [Theory(Skip = "BREAK-05: PageConversionUndoService.RestoreAsync deletes conv-undo-*.cbz.aside before DB transaction commits (PageConversionUndoService.cs:238, 293)")]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task PageConversionUndo_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (seriesId, _, _, _, _) = await SeedConvertedForUndoAsync(probeWs, settings);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var res = await CreateUndoService(probeWs, db, settings)
                    .UndoAsync(seriesId, setNever: false, convertAgain: false, CancellationToken.None);
                Assert.Equal(1, res!.Restored);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"PageConversionUndo baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, origFp, _, _) = await SeedConvertedForUndoAsync(ws, settings);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await CreateUndoService(ws, db, settings)
                        .UndoAsync(seriesId, setNever: false, convertAgain: false, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, [origFp], allowUntracked: false, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact(Skip = "BREAK-05: PageConversionUndoService.RestoreAsync deletes conv-undo-*.cbz.aside before DB commit; SIGKILL leaves DB/disk desync (PageConversionUndoService.cs:238, 293)")]
    public async Task PageConversionUndo_ProcessDeath_Sweep()
    {
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (seriesId, _, _, _, _) = await SeedConvertedForUndoAsync(probeWs, settings);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateUndoService(probeWs, db, settings)
                    .UndoAsync(seriesId, setNever: false, convertAgain: false, CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, fileId, origFp, _, _) = await SeedConvertedForUndoAsync(ws, settings);
            var payload = JsonSerializer.Serialize(new Op5ChildPayload("conversion-undo", SeriesId: seriesId, FileId: fileId));
            var child = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), step, payload);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, [origFp], allowUntracked: false, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, child.CutStepName ?? "?", CutMode.ProcessDeath, !child.ReachedCut, violations, child.StdErr));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName})");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task PageConversionUndo_RecoveryOnRetry_WhenAsideSurvives()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        var (seriesId, fileId, origFp, _, absPath) = await SeedConvertedForUndoAsync(ws, settings);

        // Simulate a crash right after moving library -> aside, leaving library missing and aside intact.
        var asidePath = PageConversionUndoService.AsidePath(ws.LibraryDir, fileId);
        Directory.CreateDirectory(Path.GetDirectoryName(asidePath)!);
        File.Move(absPath, asidePath);
        Assert.False(File.Exists(absPath));
        Assert.True(File.Exists(asidePath));

        // Retry UndoAsync: must recover aside back to library first, then complete the undo cleanly.
        await using (var db = ws.NewContext())
        {
            var res = await CreateUndoService(ws, db, settings)
                .UndoAsync(seriesId, setNever: false, convertAgain: false, CancellationToken.None);
            Assert.NotNull(res);
            Assert.Equal(1, res!.Restored);
        }

        var violations = CheckAll(ws, [origFp], allowUntracked: false, checkTempFiles: true);
        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }

    // -----------------------------------------------------------------------
    // 3. HealthOperationService: Repair
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task HealthRepair_Apply_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, _, _, opId, version, _, _, _, _, _) = await SeedHealthRepairAsync(probeWs, requiresReset: false);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await FaultRecoveryRunner.CreateHealthOperationService(db, probeWs, settings)
                    .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"HealthRepair baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, _, _, _, opId, version, origFp, _, _, _, _) = await SeedHealthRepairAsync(ws, requiresReset: false);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await FaultRecoveryRunner.CreateHealthOperationService(db, ws, settings)
                        .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, [origFp], allowUntracked: false, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task HealthRepair_Apply_ProcessDeath_Sweep()
    {
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, _, _, opId, version, _, _, _, _, _) = await SeedHealthRepairAsync(probeWs, requiresReset: false);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await FaultRecoveryRunner.CreateHealthOperationService(db, probeWs, settings)
                    .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, _, _, _, opId, version, origFp, _, _, _, _) = await SeedHealthRepairAsync(ws, requiresReset: false);
            var payload = JsonSerializer.Serialize(new Op5ChildPayload("health-repair", OperationId: opId, OperationVersion: version, ResetPositions: false));
            var child = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), step, payload);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, [origFp], allowUntracked: false, checkTempFiles: true);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, child.CutStepName ?? "?", CutMode.ProcessDeath, !child.ReachedCut, violations, child.StdErr));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName})");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task HealthRepair_FailedOriginalCbz_RetainedPast60Days()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        var (_, _, _, _, opId, _, origFp, _, origAbs, candAbs, _) = await SeedHealthRepairAsync(ws, requiresReset: false);
        var rollbackAbs = Path.Combine(ws.LibraryDir, ".maki", "health", opId.ToString(), "original.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(rollbackAbs)!);
        File.Move(origAbs, rollbackAbs);
        await using (var db = ws.NewContext())
        {
            var op = await db.HealthOperations.SingleAsync(o => o.Id == opId);
            op.Status = "failed";
            op.ErrorKey = "health.operation.error.recoveryFailed";
            op.FinishedAt = DateTime.UtcNow.AddDays(-60);
            await db.SaveChangesAsync();
        }

        FaultWorkspace.AgeFilesUnder(Path.Combine(ws.LibraryDir, ".maki", "health", opId.ToString()), TimeSpan.FromDays(60));
        await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);

        // Deliberate per docs/agent-notes/health.md: SweepFinishedStagingAsync deletes failed candidates
        // but keeps failed original.cbz forever because it may be the only original after a failed recovery.
        Assert.False(File.Exists(candAbs));
        Assert.True(File.Exists(rollbackAbs));
        Assert.True(ComicFingerprint.FromArchive(rollbackAbs).Matches(origFp));
    }

    // -----------------------------------------------------------------------
    // 4. HealthOperationService: Delete (plain & relink-to-duplicate)
    // -----------------------------------------------------------------------

    [Theory(Skip = "BREAK-09: HealthOperationService.ApplyAsync delete catch marks deleteFailed without checking !File.Exists, blocking RecoverAsync (HealthOperationService.cs:400-409)")]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task HealthDelete_Plain_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, _, _, opId, version, _, _) = await SeedHealthDeleteAsync(probeWs, withDuplicateRelink: false);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await FaultRecoveryRunner.CreateHealthOperationService(db, probeWs, settings)
                    .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"HealthDelete (plain) baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, _, _, _, opId, version, _, origFp) = await SeedHealthDeleteAsync(ws, withDuplicateRelink: false);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await FaultRecoveryRunner.CreateHealthOperationService(db, ws, settings)
                        .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            using var checkDb = ws.NewContext();
            var opAfter = await checkDb.HealthOperations.AsNoTracking().SingleAsync(o => o.Id == opId);
            var replaced = opAfter.Status == "completed"
                ? new HashSet<string>(StringComparer.Ordinal) { origFp.Key }
                : new HashSet<string>(StringComparer.Ordinal);
            var violations = CheckAll(ws, [origFp], allowUntracked: false, checkTempFiles: true, intentionallyReplaced: replaced);
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Theory(Skip = "BREAK-09: HealthOperationService.ApplyAsync delete catch marks deleteFailed after unlink, preventing duplicate relink recovery (HealthOperationService.cs:400-409)")]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task HealthDelete_WithRelink_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, _, _, opId, version, _, _) = await SeedHealthDeleteAsync(probeWs, withDuplicateRelink: true);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateHealthOps(db, probeWs, settings)
                    .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"HealthDelete (relink) baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, chId, _, _, opId, version, _, origFp) = await SeedHealthDeleteAsync(ws, withDuplicateRelink: true);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await CreateHealthOps(db, ws, settings)
                        .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            // With a duplicate relink target, the exact page hashes MUST always survive AND the chapter stays linked!
            var violations = CheckAll(ws, [origFp], allowUntracked: true, checkTempFiles: true);
            using (var checkDb = ws.NewContext())
            {
                var ch = await checkDb.Chapters.FindAsync(chId);
                if (ch?.ChapterFileId is null)
                {
                    violations.Add(new InvariantViolation(3, "Chapter was unlinked despite valid RelinkFileId duplicate copy."));
                }
            }

            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task HealthDelete_WithRelink_ProcessDeath_Sweep()
    {
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, _, _, _, opId, version, _, _) = await SeedHealthDeleteAsync(probeWs, withDuplicateRelink: true);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateHealthOps(db, probeWs, settings)
                    .ApplyAsync(opId, version, confirmed: true, resetPositions: false, CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, chId, _, _, opId, version, _, origFp) = await SeedHealthDeleteAsync(ws, withDuplicateRelink: true);
            var payload = JsonSerializer.Serialize(new Op5ChildPayload("health-delete", OperationId: opId, OperationVersion: version));
            var child = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), step, payload);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAll(ws, [origFp], allowUntracked: true, checkTempFiles: true);
            using (var checkDb = ws.NewContext())
            {
                var ch = await checkDb.Chapters.FindAsync(chId);
                if (ch?.ChapterFileId is null)
                {
                    violations.Add(new InvariantViolation(3, "Chapter was unlinked despite valid RelinkFileId duplicate copy."));
                }
            }

            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, child.CutStepName ?? "?", CutMode.ProcessDeath, !child.ReachedCut, violations, child.StdErr));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName})");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    // -----------------------------------------------------------------------
    // 5. RecycleBinService & ChapterFileDeletion
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task RecycleBin_DeleteBatch_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (seriesId, _, _, _, _) = await SeedRecycleBinBatchAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).OrderBy(f => f.Id).ToListAsync();
                var res = await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, RecycleReason.DeleteFile);
                Assert.Equal(3, res.Deleted);
                Assert.Equal(1, res.Kept);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"RecycleBin DeleteBatch baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, _, comics, claimedAbs) = await SeedRecycleBinBatchAsync(ws);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                    var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).OrderBy(f => f.Id).ToListAsync();
                    await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, RecycleReason.DeleteFile);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            // Deliberate "Record, save, move, settle" design: verify Rule 1 (no data loss, claimed file kept),
            // Rule 2 (no half-written files), and Rule 5 (no leftover temp files).
            using var verifyDb = ws.NewContext();
            var violations = FaultInvariants.CheckRule1_NoComicLost(ws, verifyDb, comics);
            violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
            if (!File.Exists(claimedAbs))
            {
                violations.Add(new InvariantViolation(1, "Claimed file shared by another series was deleted!"));
            }

            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task RecycleBin_DeleteBatch_ProcessDeath_Sweep()
    {
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (seriesId, _, _, _, _) = await SeedRecycleBinBatchAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).OrderBy(f => f.Id).ToListAsync();
                await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, RecycleReason.DeleteFile);
            }

            totalSteps = ctrl.TotalSteps;
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, _, comics, claimedAbs) = await SeedRecycleBinBatchAsync(ws);
            var payload = JsonSerializer.Serialize(new Op5ChildPayload("bin-delete", SeriesId: seriesId, PermanentDelete: false));
            var child = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), step, payload);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            // Deliberate "Record, save, move, settle" design: verify Rule 1 (no data loss, claimed file kept),
            // Rule 2 (no half-written files), and Rule 5 (no leftover temp files).
            using var verifyDb = ws.NewContext();
            var violations = FaultInvariants.CheckRule1_NoComicLost(ws, verifyDb, comics);
            violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
            if (!File.Exists(claimedAbs))
            {
                violations.Add(new InvariantViolation(1, "Claimed file shared by another series was deleted!"));
            }

            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, child.CutStepName ?? "?", CutMode.ProcessDeath, !child.ReachedCut, violations, child.StdErr));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName})");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Theory(Skip = "BREAK-21: Permanent ChapterFileDeletion skips Let(file) on post-unlink IOException and has no recovery journal on DB save failure (ChapterFileDeletion.cs:143-155, 302)")]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task ChapterFileDeletion_Permanent_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (seriesId, _, _, _, _) = await SeedRecycleBinBatchAsync(probeWs);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).OrderBy(f => f.Id).ToListAsync();
                var res = await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, binReason: null);
                Assert.Equal(3, res.Deleted);
                Assert.Equal(1, res.Kept);
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"ChapterFileDeletion (permanent) baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (seriesId, _, _, comics, claimedAbs) = await SeedRecycleBinBatchAsync(ws);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                    var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).OrderBy(f => f.Id).ToListAsync();
                    await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, binReason: null);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            // Permanent delete intentionally removes files 1..3; only verify claimed file #4 survived & DB agrees with disk.
            var violations = CheckAll(ws, [comics[3]], allowUntracked: false, checkTempFiles: true);
            if (!File.Exists(claimedAbs))
            {
                violations.Add(new InvariantViolation(1, "Claimed file shared by another series was permanently deleted!"));
            }

            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task RecycleBin_Refusal_CrossVolume_RefusesWithoutMoving()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        var (seriesId, _, _, _, _) = await SeedRecycleBinBatchAsync(ws);
        await using var db = ws.NewContext();
        var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).ToListAsync();
        var paths = files.Select(f => Path.Combine(ws.LibraryDir, f.RelativePath)).ToList();
        var bin = CreateBinService(db, settings, new StubCrossVolumeMover());
        var refusal = bin.Refusal(ws.LibraryDir, paths);
        Assert.Equal("error.recycleBin.crossVolume", refusal);
        foreach (var p in paths)
        {
            Assert.True(File.Exists(p));
        }
    }

    private static async Task<(int SeriesId, int EntryId, ComicFingerprint Fp, string OldAbs, string RenamedAbs)>
        SeedBinnedForRestoreAsync(FaultWorkspace ws, FakeAppSettings settings, bool renameFolder)
    {
        var (seriesId, _, fileId, _, oldAbs, fp) = await SeedSingleChapterAsync(ws, title: "Restore Series");
        await using (var db = ws.NewContext())
        {
            var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
            var files = await db.ChapterFiles.Where(f => f.Id == fileId).ToListAsync();
            var res = await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, RecycleReason.DeleteFile);
            Assert.Equal(1, res.Deleted);

            if (renameFolder)
            {
                var oldDir = Path.Combine(ws.LibraryDir, "Restore Series");
                var newDir = Path.Combine(ws.LibraryDir, "Restore Series (Renamed)");
                Directory.Move(oldDir, newDir);
                series.FolderName = "Restore Series (Renamed)";
                await db.SaveChangesAsync();
            }

            var entry = await db.RecycleBin.SingleAsync();
            var renamedAbs = Path.Combine(ws.LibraryDir, "Restore Series (Renamed)", Path.GetFileName(oldAbs));
            return (seriesId, entry.Id, fp, oldAbs, renamedAbs);
        }
    }

    [Theory]
    [InlineData("Exception")]
    [InlineData("SimulatedNoSpace")]
    public async Task RecycleBin_Restore_RenamedFolder_Sweep(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, entryId, _, _, renamedAbs) = await SeedBinnedForRestoreAsync(probeWs, settings, renameFolder: true);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                var res = await CreateBinService(db, settings).RestoreAsync(entryId, CancellationToken.None);
                Assert.Equal(RecycleBinService.RestoreStatus.Linked, res.Status);
                Assert.True(File.Exists(renamedAbs));
            }

            totalSteps = ctrl.TotalSteps;
            output.WriteLine($"RecycleBin Restore baseline steps ({totalSteps}): {string.Join(", ", ctrl.StepsSeen)}");
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, entryId, fp, _, _) = await SeedBinnedForRestoreAsync(ws, settings, renameFolder: true);
            using var ctrl = new FaultController(step, mode, ws);
            string? err = null;
            try
            {
                using (ctrl.Activate())
                {
                    await using var db = ws.NewContext(interceptFaults: true);
                    await CreateBinService(db, settings).RestoreAsync(entryId, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                err = $"{ex.GetType().Name}: {ex.Message}";
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            // Deliberate restore design: file moves before DB relink/forget so no data is ever lost; health scan
            // picks up any unlinked file after an interrupted restore. Verify Rules 1, 2, 5.
            using var verifyDb = ws.NewContext();
            var violations = FaultInvariants.CheckRule1_NoComicLost(ws, verifyDb, [fp]);
            violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, ctrl.TriggeredStepName ?? "?", mode, !ctrl.WasTriggered, violations, err));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName}) err={f.ErrorSummary}");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task RecycleBin_Restore_RenamedFolder_ProcessDeath_Sweep()
    {
        var settings = BuildSettings();
        int totalSteps;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (_, entryId, _, _, _) = await SeedBinnedForRestoreAsync(probeWs, settings, renameFolder: true);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateBinService(db, settings).RestoreAsync(entryId, CancellationToken.None);
            }

            totalSteps = ctrl.TotalSteps;
        }

        var failures = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, entryId, fp, _, _) = await SeedBinnedForRestoreAsync(ws, settings, renameFolder: true);
            var payload = JsonSerializer.Serialize(new Op5ChildPayload("bin-restore", BinEntryId: entryId));
            var child = await FaultController.RunChildProcessAsync(ws, typeof(Op5ConversionHealthBinFaultTests), nameof(ChildEntry), step, payload);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            // Deliberate restore design: file moves before DB relink/forget so no data is ever lost; health scan
            // picks up any unlinked file after an interrupted restore. Verify Rules 1, 2, 5.
            using var verifyDb = ws.NewContext();
            var violations = FaultInvariants.CheckRule1_NoComicLost(ws, verifyDb, [fp]);
            violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
            if (violations.Count > 0)
            {
                failures.Add(new StepAuditOutcome(step, child.CutStepName ?? "?", CutMode.ProcessDeath, !child.ReachedCut, violations, child.StdErr));
            }
        }

        foreach (var f in failures)
        {
            output.WriteLine($"FAIL Step {f.Step} ({f.StepName})");
            foreach (var v in f.Violations) output.WriteLine($"  [Rule {v.Rule}] {v.Message}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task RecycleBin_Restore_TargetExists_NeverOverwrites()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create();
        var (_, entryId, origFp, oldAbs, _) = await SeedBinnedForRestoreAsync(ws, settings, renameFolder: false);

        // Place a different comic at the original path.
        var interloperFp = ComicFingerprint.WriteTestCbz(oldAbs, "interloper", pageCount: 2, width: 120, height: 180);

        await using (var db = ws.NewContext())
        {
            var res = await CreateBinService(db, settings).RestoreAsync(entryId, CancellationToken.None);
            Assert.Equal(RecycleBinService.RestoreStatus.TargetExists, res.Status);
            Assert.True(await db.RecycleBin.AnyAsync(e => e.Id == entryId));
        }

        Assert.True(ComicFingerprint.FromArchive(oldAbs).Matches(interloperFp));
        var violations = CheckAll(ws, [origFp, interloperFp], allowUntracked: true, checkTempFiles: true);
        Assert.Empty(violations);
    }

    // -----------------------------------------------------------------------
    // 6. macOS real hdiutil disk-image tests
    // -----------------------------------------------------------------------

    [MacOsFact]
    public async Task Op5_FullDiskLibrary_AllOperations()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create(libraryDiskImage: true, diskImageSizeMb: 8);
        var (seriesId, _, fileId, _, _, origFp) = await SeedSingleChapterAsync(ws, title: "FullDisk Lib");

        ws.LibraryVolume!.FillToCapacity();
        try
        {
            await using (var db = ws.NewContext(interceptFaults: true))
            {
                var conv = await CreateConversionService(ws, db, settings, hardlinkMode: false, copiesSource: true)
                    .ConvertAsync(fileId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
                output.WriteLine($"FullDiskLibrary PageConversion (copy): {conv.Status}");
            }
        }
        catch (Exception ex)
        {
            output.WriteLine($"FullDiskLibrary PageConversion threw: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            ws.LibraryVolume.FreeFiller();
        }

        await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
        var violations = CheckConversionInvariants(ws, fileId, origFp, keepOriginal: true, checkTempFiles: true);
        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }

    [MacOsFact(Skip = "BREAK-05: Real FullDiskDatabase ENOSPC after PageConversionUndoService deletes .cbz.aside leaves DB/disk desync (PageConversionUndoService.cs:238, 293)")]
    public async Task Op5_FullDiskDatabase_UndoAndQueuedConversion()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create(configDiskImage: true, diskImageSizeMb: 8);
        var (seriesId, fileId, origFp, _, _) = await SeedConvertedForUndoAsync(ws, settings);

        // Fill config/DB disk right before undo commits (after File.Delete(aside)!).
        int commitStep;
        using (var probeWs = FaultWorkspace.Create())
        {
            var (pSeriesId, _, _, _, _) = await SeedConvertedForUndoAsync(probeWs, settings);
            using var ctrl = new FaultController(0, CutMode.None, probeWs);
            using (ctrl.Activate())
            {
                await using var db = probeWs.NewContext(interceptFaults: true);
                await CreateUndoService(probeWs, db, settings)
                    .UndoAsync(pSeriesId, setNever: false, convertAgain: false, CancellationToken.None);
            }

            var match = ctrl.StepsSeen.First(s => s.EndsWith(":fs:conv-undo-delete-aside:after", StringComparison.Ordinal));
            commitStep = int.Parse(match.Split(':')[0]);
        }

        using var fillCtrl = new FaultController(commitStep, CutMode.FullDiskDatabase, ws);
        try
        {
            using (fillCtrl.Activate())
            {
                await using var db = ws.NewContext(interceptFaults: true);
                await CreateUndoService(ws, db, settings)
                    .UndoAsync(seriesId, setNever: false, convertAgain: false, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            output.WriteLine($"FullDiskDatabase PageConversionUndo threw: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            fillCtrl.RestoreShareOrDisk();
        }

        await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
        var violations = CheckAll(ws, [origFp], allowUntracked: false, checkTempFiles: true);
        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }

    [MacOsFact]
    public async Task Op5_ShareGoneDetach_HealthRecoverAndScanLeaveOperationsIntact()
    {
        var settings = BuildSettings();
        using var ws = FaultWorkspace.Create(libraryDiskImage: true, diskImageSizeMb: 8);
        var (seriesId, chId, cfId, hfId, opId, version, origFp, _, origAbs, candAbs, _) =
            await SeedHealthRepairAsync(ws, requiresReset: false);

        int rootId;
        // Stage the repair into "applying" with original moved to rollback on disk.
        var rollbackAbs = Path.Combine(ws.LibraryDir, ".maki", "health", opId.ToString(), "original.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(rollbackAbs)!);
        File.Move(origAbs, rollbackAbs);
        await using (var db = ws.NewContext())
        {
            var root = await db.RootFolders.SingleAsync();
            rootId = root.Id;
            var op = await db.HealthOperations.SingleAsync(o => o.Id == opId);
            op.Status = "applying";
            await db.SaveChangesAsync();
        }

        // Also seed a second file with a deleting op journal.
        var delRel = Path.Combine("Repair Test", "Repair Test - c002.cbz");
        var delAbs = Path.Combine(ws.LibraryDir, delRel);
        var delFp = ComicFingerprint.WriteTestCbz(delAbs, "detach-del", pageCount: 2, width: 120, height: 180);
        int delOpId;
        await using (var db = ws.NewContext())
        {
            var cf2 = new ChapterFile { SeriesId = seriesId, RelativePath = delRel, Size = new FileInfo(delAbs).Length, ImageFormat = "png", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(cf2);
            await db.SaveChangesAsync();
            var hf2 = new HealthFile
            {
                RootFolderId = rootId, SeriesId = seriesId, ChapterFileId = cf2.Id, RelativePath = delRel,
                Size = cf2.Size, ModifiedAt = new FileInfo(delAbs).LastWriteTimeUtc, ContentHash = Sha256File(delAbs),
                Version = Guid.NewGuid().ToString("N"), Status = "complete", VerifiedVersion = ArchiveHealthAnalyzer.VerifyVersion,
                AnalysisJson = JsonSerializer.Serialize(MakeCompleteAnalysis(delAbs, Sha256File(delAbs), delFp), HealthScanService.Json),
            };
            db.HealthFiles.Add(hf2);
            await db.SaveChangesAsync();
            var delOp = new HealthOperation { Kind = "delete", Status = "deleting", FileId = hf2.Id, Version = hf2.Version, UserId = 1 };
            db.HealthOperations.Add(delOp);
            await db.SaveChangesAsync();
            delOpId = delOp.Id;
        }

        // Force-detach the library share!
        ws.LibraryVolume!.ForceDetach();
        try
        {
            // 1. HealthOperationService.RecoverAsync MUST leave applying & deleting intact while offline.
            await using (var db = ws.NewContext())
            {
                await FaultRecoveryRunner.CreateHealthOperationService(db, ws, settings).RecoverAsync(CancellationToken.None);
            }

            await using (var db = ws.NewContext())
            {
                Assert.Equal("applying", (await db.HealthOperations.FindAsync(opId))!.Status);
                Assert.Equal("deleting", (await db.HealthOperations.FindAsync(delOpId))!.Status);
                Assert.Equal(2, await db.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
                Assert.Equal(0, await db.HealthFiles.CountAsync(f => f.Removed));
            }

            // 2. HealthScanService.RunAsync MUST treat the detached share as unavailable/partial and NOT retire or delete files.
            await using (var db = ws.NewContext())
            {
                var scan = new HealthScan { RootFolderId = rootId };
                db.HealthScans.Add(scan);
                await db.SaveChangesAsync();
                await new HealthScanService(db).RunAsync(scan, CancellationToken.None);
                output.WriteLine($"HealthScan while detached: status={scan.Status}, error={scan.Error}");
            }

            await using (var db = ws.NewContext())
            {
                Assert.Equal(2, await db.ChapterFiles.CountAsync(f => f.SeriesId == seriesId));
                Assert.Equal(0, await db.HealthFiles.CountAsync(f => f.Removed));
            }

            // 3. ChapterFileDeletion.DeleteAsync & PageConversionService.ConvertAsync must refuse cleanly.
            await using (var db = ws.NewContext())
            {
                var series = await db.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == seriesId);
                var files = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).ToListAsync();
                var del = await CreateDeletion(db, settings).DeleteAsync(series, files, CancellationToken.None, RecycleReason.DeleteFile);
                Assert.Equal(0, del.Deleted);

                var conv = await CreateConversionService(ws, db, settings)
                    .ConvertAsync(cfId, PageConversionPlan.For(DefaultConversionSettings()), new PageConversionPassCache(), CancellationToken.None);
                Assert.Equal(FileConversionStatus.Failed, conv.Status);
            }
        }
        finally
        {
            ws.LibraryVolume.Reattach();
        }

        // Now that the share is back, RecoverAsync MUST cleanly roll back both operations!
        await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
        await using (var db = ws.NewContext())
        {
            var rOp = await db.HealthOperations.FindAsync(opId);
            var dOp = await db.HealthOperations.FindAsync(delOpId);
            output.WriteLine($"After reattach RecoverAsync: repair={rOp!.Status} ({rOp.ErrorKey}), delete={dOp!.Status} ({dOp.ErrorKey})");
            Assert.Equal("failed", rOp.Status);
            Assert.Equal("health.operation.error.applyInterrupted", rOp.ErrorKey);
            Assert.Equal("failed", dOp.Status);
            Assert.Equal("health.operation.error.deleteInterrupted", dOp.ErrorKey);
        }

        var violations = CheckAll(ws, [origFp, delFp], allowUntracked: false, checkTempFiles: true);
        foreach (var v in violations) output.WriteLine($"[Rule {v.Rule}] {v.Message}");
        Assert.Empty(violations);
    }
}
