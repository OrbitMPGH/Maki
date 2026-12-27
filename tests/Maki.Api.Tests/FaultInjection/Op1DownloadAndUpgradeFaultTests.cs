using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Step 3 / Operation 1 fault-injection tests:
/// ChapterDownloadProcessor (plain download, re-download replacement, scraper upgrade with hardlink and copy),
/// UpgradeTrash.ReplaceFile (cross-volume), and UpgradeRevertService (single revert + torrent group revert).
/// </summary>
public sealed class Op1DownloadAndUpgradeFaultTests(ITestOutputHelper output)
{
    private const string Agg = "agg";
    private const string Official = "official";

    internal sealed record Op1ChildPayload(string Scenario, int QueueItemId, int HistoryId, Guid GroupId, bool ForceCopySwap);

    private sealed record SeededState(
        int RootId,
        int SeriesId,
        int ChapterId,
        int? ChapterFileId,
        int QueueItemId,
        int HistoryId,
        Guid GroupId,
        IReadOnlyList<ComicFingerprint> PreExistingComics,
        ComicFingerprint ExpectedNewComic);

    private static ChapterDownloadProcessor BuildProcessor(
        FaultWorkspace ws,
        MakiDbContext db,
        FakeAppSettings settings,
        SourceRegistry registry,
        RecordingInbox inbox,
        bool forceCopySwap = false,
        Action<string, string>? moveOver = null)
    {
        var scopeFactory = ws.CreateScopeFactory(interceptFaults: false);
        var availability = new SourceAvailability(settings, registry);
        var resolver = Sources.Resolver(registry, availability);
        var queue = new DownloadQueueService(scopeFactory, TimeProvider.System, resolver, NullLogger<DownloadQueueService>.Instance);
        var batches = new DownloadBatchNotifier(
            new RecordingNotifications(), inbox, new TestLocalizer(), new TestUserLocaleResolver(),
            TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
        return new ChapterDownloadProcessor(
            db,
            registry,
            resolver,
            new PageDownloader(new StubHttpClientFactory(""), queue, TimeProvider.System, NullLogger<PageDownloader>.Instance),
            new EventBroadcaster(new NoopHubContext(), scopeFactory),
            ws.Paths,
            new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), settings, scopeFactory, NullLogger<KavitaScanService>.Instance),
            queue,
            inbox,
            new StatsEventService(db),
            new RecordingNotifications(),
            batches,
            availability,
            new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new NamingService(settings),
            TestQuality.Create(registry),
            new TestLocalizer(),
            new TestUserLocaleResolver(),
            settings,
            NullLogger<ChapterDownloadProcessor>.Instance)
        {
            Hardlink = forceCopySwap ? (_, _) => false : FileLinker.TryHardlink,
            MoveOver = moveOver ?? UpgradeTrash.ReplaceFile,
        };
    }

    private static SourceRegistry BuildRegistry(string newTag, int width = 1600, int height = 2400, int pageCount = 3)
    {
        var pages = Enumerable.Range(0, pageCount)
            .Select(i => new PageRequest($"https://official.test/{newTag}/{i}.png", Data: ComicFingerprint.MakeDistinctPng(width, height, newTag, i)))
            .ToList();
        return new SourceRegistry([
            new FakeSource
            {
                Name = Agg,
                Kind = SourceKind.Aggregator,
                OnGetPages = _ => new ChapterPages(pages),
                OnListChapters = _ => [new SourceChapter(Agg, "agg-1", "a1", "1", 1m, null, null, "en", null)],
            },
            new FakeSource
            {
                Name = Official,
                Kind = SourceKind.Official,
                OnGetPages = _ => new ChapterPages(pages),
                OnListChapters = _ => [new SourceChapter(Official, "off-1", "o1", "1", 1m, null, null, "en", null)],
            },
        ]);
    }

    private static ComicFingerprint ExpectedFingerprintForInlinePages(string tag, int width, int height, int pageCount)
    {
        var hashes = Enumerable.Range(0, pageCount)
            .Select(i => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ComicFingerprint.MakeDistinctPng(width, height, tag, i))))
            .ToList();
        return new ComicFingerprint(tag, hashes);
    }

    private static SeededState SeedPlainDownload(FaultWorkspace ws, bool withExistingFile)
    {
        using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = "FaultSeries",
            SortTitle = "faultseries",
            FolderName = "FaultSeries",
            RootFolderId = root.Id,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var agg = new SourceMapping { SourceName = Agg, SourceSeriesId = "agg-1", Priority = 1 };
        var official = new SourceMapping { SourceName = Official, SourceSeriesId = "off-1", Priority = 2 };
        series.SourceMappings.AddRange([agg, official]);
        db.Series.Add(series);
        db.SaveChanges();

        var preExisting = new List<ComicFingerprint>();
        int? fileId = null;
        if (withExistingFile)
        {
            // Match the exact relative path NamingService generates so plain re-download overwrites the same path.
            var naming = new NamingService(new FakeAppSettings());
            var dummyChapter = new Chapter { SeriesId = series.Id, Number = 1, NumberRaw = "1" };
            var rel = naming.BuildChapterRelativePathAsync(series, dummyChapter, CancellationToken.None, null, Official, QualityTier.Official).GetAwaiter().GetResult();
            var abs = Path.Combine(ws.LibraryDir, rel);
            var origFp = ComicFingerprint.WriteTestCbz(abs, "orig-ch1", pageCount: 3, width: 200, height: 300);
            preExisting.Add(origFp);
            var cf = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = rel,
                Size = new FileInfo(abs).Length,
                SourceName = Agg,
                SourceChapterId = "a1",
                Tier = QualityTier.Aggregator,
                PageCount = 3,
                MedianWidth = 200,
                MedianHeight = 300,
                ImageFormat = "png",
                DateAdded = DateTime.UtcNow.AddDays(-30),
                MeasuredAtUtc = DateTime.UtcNow.AddDays(-30),
            };
            db.ChapterFiles.Add(cf);
            db.SaveChanges();
            fileId = cf.Id;
        }

        var ch = new Chapter
        {
            SeriesId = series.Id,
            Number = 1,
            NumberRaw = "1",
            Wanted = true,
            ChapterFileId = fileId,
        };
        db.Chapters.Add(ch);
        db.SaveChanges();

        db.ChapterSourceLinks.AddRange(
            new ChapterSourceLink { ChapterId = ch.Id, SourceMappingId = agg.Id, SourceChapterId = "a1" },
            new ChapterSourceLink { ChapterId = ch.Id, SourceMappingId = official.Id, SourceChapterId = "o1" });

        var item = new DownloadQueueItem
        {
            SeriesId = series.Id,
            ChapterId = ch.Id,
            SourceMappingId = official.Id,
            SourceChapterId = "o1",
            QueuedAt = DateTime.UtcNow,
            Origin = DownloadOrigin.Manual,
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();

        var expectedNew = ExpectedFingerprintForInlinePages("new-ch1", 400, 600, 3);
        return new SeededState(root.Id, series.Id, ch.Id, fileId, item.Id, 0, Guid.Empty, preExisting, expectedNew);
    }

    private static SeededState SeedScraperUpgrade(FaultWorkspace ws, bool oldOriginalMtime = true)
    {
        using var db = ws.NewContext();
        var fmt = new QualityFormat
        {
            Name = "HiRes",
            Conditions = [new FormatCondition(FormatConditionType.MinWidth, "350", true, false)],
        };
        db.QualityFormats.Add(fmt);
        db.SaveChanges();

        var profile = new UpgradeProfile
        {
            Name = "Default",
            Cutoff = QualityTier.Official,
            UpgradesEnabled = true,
            FormatScores = [new FormatScore(fmt.Id, 10)],
        };
        UpgradeProfileDefaults.Normalise(profile);
        db.UpgradeProfiles.Add(profile);

        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = "FaultSeries",
            SortTitle = "faultseries",
            FolderName = "FaultSeries",
            RootFolderId = root.Id,
            UpgradeProfileId = profile.Id,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var agg = new SourceMapping { SourceName = Agg, SourceSeriesId = "agg-1", Priority = 1 };
        var official = new SourceMapping { SourceName = Official, SourceSeriesId = "off-1", Priority = 2 };
        series.SourceMappings.AddRange([agg, official]);
        db.Series.Add(series);
        db.SaveChanges();

        var rel = "FaultSeries/FaultSeries - Chapter 001.cbz";
        var abs = Path.Combine(ws.LibraryDir, rel);
        var origFp = ComicFingerprint.WriteTestCbz(abs, "orig-ch1", pageCount: 3, width: 200, height: 300);
        if (oldOriginalMtime)
        {
            // Real library files are often months old (past the 14-day trash retention window).
            File.SetLastWriteTimeUtc(abs, DateTime.UtcNow.AddDays(-60));
        }

        var cf = new ChapterFile
        {
            SeriesId = series.Id,
            RelativePath = rel,
            Size = new FileInfo(abs).Length,
            SourceName = Agg,
            SourceChapterId = "a1",
            Tier = QualityTier.Aggregator,
            PageCount = 3,
            MedianWidth = 200,
            MedianHeight = 300,
            ImageFormat = "png",
            DateAdded = DateTime.UtcNow.AddDays(-60),
            MeasuredAtUtc = DateTime.UtcNow.AddDays(-60),
        };
        db.ChapterFiles.Add(cf);
        db.SaveChanges();

        var ch = new Chapter
        {
            SeriesId = series.Id,
            Number = 1,
            NumberRaw = "1",
            Wanted = true,
            ChapterFileId = cf.Id,
        };
        db.Chapters.Add(ch);
        db.SaveChanges();

        db.ChapterSourceLinks.AddRange(
            new ChapterSourceLink { ChapterId = ch.Id, SourceMappingId = agg.Id, SourceChapterId = "a1" },
            new ChapterSourceLink { ChapterId = ch.Id, SourceMappingId = official.Id, SourceChapterId = "o1" });

        var info = new UpgradeInfo
        {
            ChapterFileId = cf.Id,
            ProfileId = profile.Id,
            ProfileVersion = 1,
            Before = UpgradeEvaluator.Snapshot(cf, 0),
            Predicted = new QualitySnapshot { Tier = "official", SourceName = Official, MedianWidth = 400 },
        };
        var item = new DownloadQueueItem
        {
            SeriesId = series.Id,
            ChapterId = ch.Id,
            SourceMappingId = official.Id,
            PreferredMappingId = official.Id,
            SourceChapterId = "o1",
            QueuedAt = DateTime.UtcNow,
            Origin = DownloadOrigin.Upgrade,
            UpgradeInfoJson = info.Serialize(),
        };
        db.DownloadQueue.Add(item);
        db.SaveChanges();

        var expectedNew = ExpectedFingerprintForInlinePages("upg-ch1", 400, 600, 3);
        return new SeededState(root.Id, series.Id, ch.Id, cf.Id, item.Id, 0, Guid.Empty, [origFp], expectedNew);
    }

    private static SeededState SeedSingleRevert(FaultWorkspace ws)
    {
        using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = "FaultSeries",
            SortTitle = "faultseries",
            FolderName = "FaultSeries",
            RootFolderId = root.Id,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Series.Add(series);
        db.SaveChanges();

        var rel = "FaultSeries/FaultSeries - Chapter 001.cbz";
        var abs = Path.Combine(ws.LibraryDir, rel);
        var upgradedFp = ComicFingerprint.WriteTestCbz(abs, "upgraded-ch1", pageCount: 3, width: 400, height: 600);

        var trashRel = $".maki-trash/{series.Id}/1-FaultSeries - Chapter 001.cbz";
        var trashAbs = Path.Combine(ws.LibraryDir, trashRel);
        var origFp = ComicFingerprint.WriteTestCbz(trashAbs, "orig-ch1", pageCount: 3, width: 200, height: 300);

        var now = DateTime.UtcNow;
        var cf = new ChapterFile
        {
            SeriesId = series.Id,
            RelativePath = rel,
            Size = new FileInfo(abs).Length,
            SourceName = Official,
            SourceChapterId = "o1",
            Tier = QualityTier.Official,
            PageCount = 3,
            MedianWidth = 400,
            MedianHeight = 600,
            ImageFormat = "png",
            DateAdded = now.AddMinutes(-5),
            MeasuredAtUtc = now.AddMinutes(-5),
        };
        db.ChapterFiles.Add(cf);
        db.SaveChanges();

        var ch = new Chapter { SeriesId = series.Id, Number = 1, NumberRaw = "1", Wanted = true, ChapterFileId = cf.Id };
        db.Chapters.Add(ch);
        db.SaveChanges();

        var beforeSnap = new QualitySnapshot
        {
            Tier = "aggregator",
            SourceName = Agg,
            SourceChapterId = "a1",
            PageCount = 3,
            MedianWidth = 200,
            MedianHeight = 300,
            ImageFormat = "png",
        };
        var afterSnap = new QualitySnapshot
        {
            Tier = "official",
            SourceName = Official,
            SourceChapterId = "o1",
            PageCount = 3,
            MedianWidth = 400,
            MedianHeight = 600,
            ImageFormat = "png",
        };
        var history = new UpgradeHistory
        {
            SeriesId = series.Id,
            ChapterId = ch.Id,
            ChapterFileId = cf.Id,
            ProfileId = 1,
            ProfileVersion = 1,
            BeforeJson = beforeSnap.Serialize(),
            AfterJson = afterSnap.Serialize(),
            TrashPath = trashRel,
            TrashBytes = new FileInfo(trashAbs).Length,
            CreatedAtUtc = now,
        };
        db.UpgradeHistory.Add(history);
        db.SaveChanges();

        return new SeededState(root.Id, series.Id, ch.Id, cf.Id, 0, history.Id, Guid.Empty, [origFp, upgradedFp], origFp);
    }

    private static SeededState SeedGroupRevert(FaultWorkspace ws)
    {
        using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = "FaultSeries",
            SortTitle = "faultseries",
            FolderName = "FaultSeries",
            RootFolderId = root.Id,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Series.Add(series);
        db.SaveChanges();

        var volRel = "FaultSeries/FaultSeries v01.cbz";
        var volAbs = Path.Combine(ws.LibraryDir, volRel);
        var volFp = ComicFingerprint.WriteTestCbz(volAbs, "vol1", pageCount: 6, width: 400, height: 600);

        var trash1Rel = $".maki-trash/{series.Id}/10-ch1.cbz";
        var trash2Rel = $".maki-trash/{series.Id}/11-ch2.cbz";
        var orig1Fp = ComicFingerprint.WriteTestCbz(Path.Combine(ws.LibraryDir, trash1Rel), "orig-ch1", pageCount: 3, width: 200, height: 300);
        var orig2Fp = ComicFingerprint.WriteTestCbz(Path.Combine(ws.LibraryDir, trash2Rel), "orig-ch2", pageCount: 3, width: 200, height: 300);

        var now = DateTime.UtcNow;
        var volCf = new ChapterFile
        {
            SeriesId = series.Id,
            RelativePath = volRel,
            Size = new FileInfo(volAbs).Length,
            SourceName = "torrent",
            Tier = QualityTier.Volume,
            PageCount = 6,
            MedianWidth = 400,
            MedianHeight = 600,
            ImageFormat = "png",
            DateAdded = now.AddMinutes(-5),
            MeasuredAtUtc = now.AddMinutes(-5),
        };
        db.ChapterFiles.Add(volCf);
        db.SaveChanges();

        var ch1 = new Chapter { SeriesId = series.Id, Number = 1, NumberRaw = "1", Wanted = true, ChapterFileId = volCf.Id };
        var ch2 = new Chapter { SeriesId = series.Id, Number = 2, NumberRaw = "2", Wanted = true, ChapterFileId = volCf.Id };
        db.Chapters.AddRange(ch1, ch2);
        db.SaveChanges();

        var groupId = Guid.NewGuid();
        var before1 = new QualitySnapshot { Tier = "aggregator", SourceName = Agg, PageCount = 3, MedianWidth = 200, MedianHeight = 300, ImageFormat = "png" };
        var detail1 = new VolumeReplacementDetail
        {
            ReplacementFileId = volCf.Id,
            RelativePath = "FaultSeries/FaultSeries - Chapter 001.cbz",
            DateAdded = now.AddDays(-30),
            ChapterIds = [ch1.Id],
            TakenChapters = [new TakenChapter(ch1.Id, 10)],
        };
        var detail2 = new VolumeReplacementDetail
        {
            ReplacementFileId = volCf.Id,
            RelativePath = "FaultSeries/FaultSeries - Chapter 002.cbz",
            DateAdded = now.AddDays(-30),
            ChapterIds = [ch2.Id],
            TakenChapters = [new TakenChapter(ch2.Id, 11)],
        };

        var h1 = new UpgradeHistory
        {
            SeriesId = series.Id,
            ChapterId = ch1.Id,
            ChapterFileId = 10,
            GroupId = groupId,
            ProfileId = 1,
            ProfileVersion = 1,
            BeforeJson = before1.Serialize(),
            AfterJson = new QualitySnapshot { Tier = "volume", SourceName = "torrent" }.Serialize(),
            DetailJson = detail1.Serialize(),
            TrashPath = trash1Rel,
            TrashBytes = new FileInfo(Path.Combine(ws.LibraryDir, trash1Rel)).Length,
            CreatedAtUtc = now,
        };
        var h2 = new UpgradeHistory
        {
            SeriesId = series.Id,
            ChapterId = ch2.Id,
            ChapterFileId = 11,
            GroupId = groupId,
            ProfileId = 1,
            ProfileVersion = 1,
            BeforeJson = before1.Serialize(),
            AfterJson = new QualitySnapshot { Tier = "volume", SourceName = "torrent" }.Serialize(),
            DetailJson = detail2.Serialize(),
            TrashPath = trash2Rel,
            TrashBytes = new FileInfo(Path.Combine(ws.LibraryDir, trash2Rel)).Length,
            CreatedAtUtc = now,
        };
        db.UpgradeHistory.AddRange(h1, h2);
        db.SaveChanges();

        return new SeededState(root.Id, series.Id, ch1.Id, volCf.Id, 0, h1.Id, groupId, [orig1Fp, orig2Fp, volFp], orig1Fp);
    }

    /// <summary>Static child process entry point invoked by Maki.FaultChild for real SIGKILL ProcessDeath.</summary>
    internal static async Task<int> RunChild(string[] args)
    {
        var ws = FaultWorkspace.OpenExisting(args[0], args[1], args[2], args[3], args[4]);
        var cutStep = int.Parse(args[5]);
        var markerFile = args[6];
        var payload = JsonSerializer.Deserialize<Op1ChildPayload>(await File.ReadAllTextAsync(args[7]))!;

        using var controller = new FaultController(cutStep, CutMode.ProcessDeath, ws, markerFile);
        using var scope = controller.Activate(processGlobal: true);

        await ExecuteScenarioAsync(ws, payload, interceptFaults: true);
        return 0;
    }

    private static async Task ExecuteScenarioAsync(FaultWorkspace ws, Op1ChildPayload payload, bool interceptFaults)
    {
        var settings = new FakeAppSettings();
        using var db = ws.NewContext(interceptFaults);
        switch (payload.Scenario)
        {
            case "plain-new":
            case "plain-replace":
            {
                var reg = BuildRegistry("new-ch1", 400, 600, 3);
                var proc = BuildProcessor(ws, db, settings, reg, new RecordingInbox());
                await proc.ProcessAsync(payload.QueueItemId, CancellationToken.None);
                break;
            }
            case "upgrade-hardlink":
            case "upgrade-copy":
            {
                var reg = BuildRegistry("upg-ch1", 400, 600, 3);
                var proc = BuildProcessor(ws, db, settings, reg, new RecordingInbox(), forceCopySwap: payload.ForceCopySwap);
                await proc.ProcessAsync(payload.QueueItemId, CancellationToken.None);
                break;
            }
            case "revert-single":
            {
                var svc = new UpgradeRevertService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), NullLogger<UpgradeRevertService>.Instance);
                await svc.RevertAsync(payload.HistoryId, userId: 1, CancellationToken.None);
                break;
            }
            case "revert-group":
            {
                var svc = new UpgradeRevertService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), NullLogger<UpgradeRevertService>.Instance);
                await svc.RevertGroupAsync(payload.GroupId, userId: 1, CancellationToken.None);
                break;
            }
            default:
                throw new ArgumentException($"Unknown scenario {payload.Scenario}");
        }
    }

    private async Task<SweepResult> RunSweepAsync(string scenario, CutMode mode, bool ageTrashOnCrash = false)
    {
        var outcomes = new List<StepAuditOutcome>();
        var useLibImg = mode is CutMode.FullDiskLibrary or CutMode.ShareGoneDetach;
        var useCfgImg = mode == CutMode.FullDiskDatabase;
        var forceCopySwap = scenario == "upgrade-copy";

        // Limit steps in fast CI mode for slow hdiutil/child sweeps, run full sweep when MAKI_FAULT_FULL_SWEEP=1
        var maxSteps = (useLibImg || useCfgImg) && !FaultRecoveryRunner.IsFullSweepEnabled
            ? 2
            : mode == CutMode.ProcessDeath && !FaultRecoveryRunner.IsFullSweepEnabled ? 4 : 200;

        for (var step = 1; step <= maxSteps; step++)
        {
            using var ws = FaultWorkspace.Create(libraryDiskImage: useLibImg, configDiskImage: useCfgImg, diskImageSizeMb: 6);
            var seeded = scenario switch
            {
                "plain-new" => SeedPlainDownload(ws, withExistingFile: false),
                "plain-replace" => SeedPlainDownload(ws, withExistingFile: true),
                "upgrade-hardlink" or "upgrade-copy" => SeedScraperUpgrade(ws, oldOriginalMtime: true),
                "revert-single" => SeedSingleRevert(ws),
                "revert-group" => SeedGroupRevert(ws),
                _ => throw new ArgumentException(scenario),
            };
            ws.ClearDbPools();

            var payload = new Op1ChildPayload(scenario, seeded.QueueItemId, seeded.HistoryId, seeded.GroupId, forceCopySwap);
            bool reachedCut;
            string? cutStepName;
            string? errorSummary = null;

            if (mode == CutMode.ProcessDeath)
            {
                var child = await FaultController.RunChildProcessAsync(
                    ws, typeof(Op1DownloadAndUpgradeFaultTests), nameof(RunChild), step, JsonSerializer.Serialize(payload));
                reachedCut = child.ReachedCut;
                cutStepName = child.CutStepName;
                if (!reachedCut)
                {
                    if (child.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"Child failed unexpectedly without hitting step {step}: exit={child.ExitCode}\n{child.StdErr}");
                    }

                    break; // Run finished without reaching step N: full sweep complete!
                }
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using var active = controller.Activate();
                    await ExecuteScenarioAsync(ws, payload, interceptFaults: true);
                }
                catch (Exception ex)
                {
                    errorSummary = $"{ex.GetType().Name}: {ex.Message}";
                }

                reachedCut = controller.WasTriggered;
                cutStepName = controller.TriggeredStepName;

                if (!reachedCut)
                {
                    break; // Run finished without reaching step N!
                }

                // If ShareGone, first test startup recovery WHILE share is still away!
                var violations = new List<InvariantViolation>();
                if (mode is CutMode.ShareGoneDetach or CutMode.ShareGoneUnreadable)
                {
                    await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, runHousekeeping: false);
                    using var offlineDb = ws.NewContext();
                    var filesCount = await offlineDb.ChapterFiles.IgnoreQueryFilters().CountAsync();
                    var removedCount = await offlineDb.Chapters.IgnoreQueryFilters().CountAsync(c => c.FileRemovedAt != null);
                    if (seeded.ChapterFileId is not null && filesCount == 0)
                    {
                        violations.Add(new InvariantViolation(1, "Startup recovery while share was offline deleted ChapterFile records!"));
                    }

                    if (removedCount > 0)
                    {
                        violations.Add(new InvariantViolation(1, "Startup recovery while share was offline stamped FileRemovedAt!"));
                    }
                }

                controller.RestoreShareOrDisk();

                // Audit post-cut recovery + retry + housekeeping
                var postViolations = await VerifyPostCutAsync(ws, seeded, scenario, mode, ageTrashOnCrash, errorSummary);
                violations.AddRange(postViolations);
                outcomes.Add(new StepAuditOutcome(step, cutStepName ?? "?", mode, false, violations, errorSummary));
                continue;
            }

            // ProcessDeath post-cut recovery + retry + housekeeping
            var pdViolations = await VerifyPostCutAsync(ws, seeded, scenario, mode, ageTrashOnCrash, errorSummary);
            outcomes.Add(new StepAuditOutcome(step, cutStepName ?? "?", mode, false, pdViolations, errorSummary));
        }

        var result = new SweepResult(scenario, mode, outcomes.Count, outcomes);
        output.WriteLine(result.FormatSummary());
        return result;
    }

    private static async Task<List<InvariantViolation>> VerifyPostCutAsync(
        FaultWorkspace ws,
        SeededState seeded,
        string scenario,
        CutMode mode,
        bool ageTrashOnCrash,
        string? errorSummary)
    {
        var violations = new List<InvariantViolation>();
        var settings = new FakeAppSettings();

        // 1. Real startup recovery + optional housekeeping BEFORE retry (Rule 5: cleanup must never delete only copy!)
        await FaultRecoveryRunner.RunStartupRecoveryAsync(
            ws,
            settings,
            runHousekeeping: true,
            ageTempFilesForHousekeeping: false,
            ageTrashPastRetention: ageTrashOnCrash);

        using (var db = ws.NewContext())
        {
            // Rule 2 immediately after crash + recovery
            violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));

            // Rule 1 immediately after crash + recovery (+ housekeeping)
            // Note: for plain-replace (an explicit re-download over an existing chapter), if the replacement already
            // completed cleanly before cut, the new comic replaced the original intentionally.
            HashSet<string>? replacedOk = null;
            if (scenario == "plain-replace")
            {
                var q = await db.DownloadQueue.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == seeded.QueueItemId);
                if (q.Status == QueueStatus.Completed)
                {
                    replacedOk = seeded.PreExistingComics.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
                }
            }

            violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(ws, db, seeded.PreExistingComics, intentionallyReplacedKeys: replacedOk));

            // Rule 3 immediately after crash + recovery (allow untracked temp/placed files before retry only if detectable?
            // No: DB must NEVER point at missing files or mismatch sizes!)
            violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: true));

            // Rule 6: if download/upgrade did not complete, queue row must not silently read Completed or vanish
            if (seeded.QueueItemId > 0)
            {
                var q = await db.DownloadQueue.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == seeded.QueueItemId);
                if (q is null)
                {
                    violations.Add(new InvariantViolation(6, "Queue item vanished after interruption."));
                }
            }
        }

        // 2. Rule 4: Re-run the operation (idempotent retry)
        var retryPayload = new Op1ChildPayload(scenario, seeded.QueueItemId, seeded.HistoryId, seeded.GroupId, scenario == "upgrade-copy");
        using (var db = ws.NewContext())
        {
            if (seeded.QueueItemId > 0)
            {
                var q = await db.DownloadQueue.IgnoreQueryFilters().FirstAsync(x => x.Id == seeded.QueueItemId);
                if (q.Status == QueueStatus.Failed || q.Status == QueueStatus.RateLimited)
                {
                    q.Status = QueueStatus.Queued;
                    q.NextAttempt = null;
                    await db.SaveChangesAsync();
                }

                if (q.Status == QueueStatus.Queued)
                {
                    await ExecuteScenarioAsync(ws, retryPayload, interceptFaults: false);
                }
            }
            else if (scenario == "revert-single")
            {
                var h = await db.UpgradeHistory.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == seeded.HistoryId);
                if (h.RevertedAtUtc is null)
                {
                    await ExecuteScenarioAsync(ws, retryPayload, interceptFaults: false);
                }
            }
            else if (scenario == "revert-group")
            {
                var anyPending = await db.UpgradeHistory.IgnoreQueryFilters().AsNoTracking()
                    .AnyAsync(x => x.GroupId == seeded.GroupId && x.RevertedAtUtc == null);
                if (anyPending)
                {
                    await ExecuteScenarioAsync(ws, retryPayload, interceptFaults: false);
                }
            }
        }

        // 3. Final housekeeping with aged temps (Rule 5)
        await FaultRecoveryRunner.RunStartupRecoveryAsync(
            ws,
            settings,
            runHousekeeping: true,
            ageTempFilesForHousekeeping: true,
            ageTrashPastRetention: false);

        using (var db = ws.NewContext())
        {
            violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
            violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: false));
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));

            // Rule 4: verify expected final state & no duplicates
            if (scenario is "plain-new" or "plain-replace" or "upgrade-hardlink" or "upgrade-copy")
            {
                var q = await db.DownloadQueue.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == seeded.QueueItemId);
                if (q.Status != QueueStatus.Completed)
                {
                    violations.Add(new InvariantViolation(4, $"After retry, queue item status is {q.Status} (error={q.ErrorKey}: {q.ErrorMessage}) instead of Completed."));
                }

                var cfCount = await db.ChapterFiles.IgnoreQueryFilters().CountAsync(f => f.SeriesId == seeded.SeriesId);
                if (cfCount != 1)
                {
                    violations.Add(new InvariantViolation(4, $"Expected 1 ChapterFile after retry, found {cfCount}."));
                }

                // Check expected new comic pages are at the linked library path
                var ch = await db.Chapters.IgnoreQueryFilters().Include(c => c.ChapterFile).FirstAsync(c => c.Id == seeded.ChapterId);
                if (ch.ChapterFile is null)
                {
                    violations.Add(new InvariantViolation(4, "Chapter has no ChapterFile after retry."));
                }
                else
                {
                    var abs = Path.Combine(ws.LibraryDir, ch.ChapterFile.RelativePath);
                    if (!ComicFingerprint.TryFromArchive(abs, out var actual, out var err) || !actual!.Matches(seeded.ExpectedNewComic))
                    {
                        violations.Add(new InvariantViolation(4, $"Final archive page hashes do not match expected comic (err={err})."));
                    }
                }

                // For upgrade, original must STILL exist in trash and be referenced by UpgradeHistory
                if (scenario is "upgrade-hardlink" or "upgrade-copy")
                {
                    var uhCount = await db.UpgradeHistory.IgnoreQueryFilters().CountAsync(h => h.SeriesId == seeded.SeriesId);
                    if (uhCount != 1)
                    {
                        violations.Add(new InvariantViolation(4, $"Expected 1 UpgradeHistory row after retry, found {uhCount}."));
                    }

                    violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(ws, db, seeded.PreExistingComics));
                }
            }
            else if (scenario == "revert-single")
            {
                var h = await db.UpgradeHistory.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == seeded.HistoryId);
                if (h.RevertedAtUtc is null)
                {
                    violations.Add(new InvariantViolation(4, "Single revert did not finish after retry (RevertedAtUtc still null)."));
                }

                var ch = await db.Chapters.IgnoreQueryFilters().Include(c => c.ChapterFile).FirstAsync(c => c.Id == seeded.ChapterId);
                if (ch.ChapterFile is null)
                {
                    violations.Add(new InvariantViolation(4, "Chapter has no file after single revert."));
                }
                else
                {
                    var abs = Path.Combine(ws.LibraryDir, ch.ChapterFile.RelativePath);
                    if (!ComicFingerprint.TryFromArchive(abs, out var actual, out var err) || !actual!.Matches(seeded.ExpectedNewComic))
                    {
                        violations.Add(new InvariantViolation(4, $"Restored archive after single revert does not match original pages (err={err})."));
                    }
                }
            }
            else if (scenario == "revert-group")
            {
                var pending = await db.UpgradeHistory.IgnoreQueryFilters().CountAsync(x => x.GroupId == seeded.GroupId && x.RevertedAtUtc == null);
                if (pending != 0)
                {
                    violations.Add(new InvariantViolation(4, $"Group revert did not finish after retry ({pending} rows unreverted)."));
                }

                var cfCount = await db.ChapterFiles.IgnoreQueryFilters().CountAsync(f => f.SeriesId == seeded.SeriesId);
                if (cfCount != 2)
                {
                    violations.Add(new InvariantViolation(4, $"Expected 2 restored ChapterFiles after group revert, found {cfCount}."));
                }
            }
        }

        return violations;
    }

    // ---- Permanent & Audit Tests for Operation 1 ----

    [Fact(Skip = "BREAK-04: ChapterDownloadProcessor FailAsync commits dirty DbContext after save failure, cancelling retry (ChapterDownloadProcessor.cs:597, 665)")]
    public async Task Plain_new_download_survives_exception_sweep()
    {
        var result = await RunSweepAsync("plain-new", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4, $"Expected multiple steps, saw {result.TotalStepsTested}");
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Plain_new_download_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("plain-new", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4, $"Expected multiple steps, saw {result.TotalStepsTested}");
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-04: Plain re-download overwrites archive via File.Move with no backup/recovery on SIGKILL (ChapterDownloadProcessor.cs:505)")]
    public async Task Plain_replace_download_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("plain-replace", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-04: Plain re-download overwrites archive in place with no backup/rollback and FailAsync commits dirty DbContext (ChapterDownloadProcessor.cs:505-597, 665)")]
    public async Task Plain_replace_download_survives_exception_sweep()
    {
        var result = await RunSweepAsync("plain-replace", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-08: ApplyUpgradeAsync post-swap window before try at :1158 bypasses PutOriginalBackAsync rollback (ChapterDownloadProcessor.cs:1104-1158, 1283)")]
    public async Task Scraper_upgrade_hardlink_survives_exception_sweep()
    {
        var result = await RunSweepAsync("upgrade-hardlink", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-03: SIGKILL after swap before trash stamp/commit lets HousekeepingJob purge unstamped hardlinked original (ChapterDownloadProcessor.cs:1267-1290, UpgradeTrashService.cs:536-573)")]
    public async Task Scraper_upgrade_hardlink_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("upgrade-hardlink", CutMode.ProcessDeath, ageTrashOnCrash: true);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-08: ApplyUpgradeAsync post-swap window before try at :1158 bypasses PutOriginalBackAsync rollback (ChapterDownloadProcessor.cs:1104-1158, 1283)")]
    public async Task Scraper_upgrade_copy_survives_exception_sweep()
    {
        var result = await RunSweepAsync("upgrade-copy", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-08: ApplyUpgradeAsync post-swap window before try at :1158 bypasses PutOriginalBackAsync rollback (ChapterDownloadProcessor.cs:1104-1158, 1283)")]
    public async Task Scraper_upgrade_copy_survives_simulated_no_space_sweep()
    {
        var result = await RunSweepAsync("upgrade-copy", CutMode.SimulatedNoSpace);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-07: UpgradeRevertService.RevertLockedAsync leaves missing file/trash and fails permanently with TrashGone after SIGKILL (UpgradeRevertService.cs:116-180)")]
    public async Task Single_upgrade_revert_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("revert-single", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-07: UpgradeRevertService.RevertGroupLockedAsync uses two non-transactional SaveChangesAsync calls and fails with TrashGone after SIGKILL (UpgradeRevertService.cs:280-410)")]
    public async Task Group_upgrade_revert_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("revert-group", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [MacOsFact]
    public async Task Scraper_upgrade_survives_full_library_disk_hdiutil()
    {
        var result = await RunSweepAsync("upgrade-copy", CutMode.FullDiskLibrary);
        Assert.True(result.TotalStepsTested >= 2);
        Assert.Empty(result.Failures);
    }

    [MacOsFact]
    public async Task Scraper_upgrade_survives_full_database_disk_hdiutil()
    {
        var result = await RunSweepAsync("upgrade-hardlink", CutMode.FullDiskDatabase);
        Assert.True(result.TotalStepsTested >= 2);
        Assert.Empty(result.Failures);
    }

    [MacOsFact(Skip = "BREAK-08: ApplyUpgradeAsync FileInfo(finalPath).Length after swap sits outside rollback try/catch, bypassing PutOriginalBackAsync on share detach (ChapterDownloadProcessor.cs:1104-1158)")]
    public async Task Scraper_upgrade_survives_share_gone_detach_hdiutil()
    {
        var result = await RunSweepAsync("upgrade-hardlink", CutMode.ShareGoneDetach);
        Assert.True(result.TotalStepsTested >= 2);
        Assert.Empty(result.Failures);
    }

    [MacOsFact]
    public async Task Plain_download_survives_full_library_disk_and_share_gone_hdiutil()
    {
        var diskResult = await RunSweepAsync("plain-new", CutMode.FullDiskLibrary);
        var shareResult = await RunSweepAsync("plain-new", CutMode.ShareGoneDetach);
        Assert.True(diskResult.TotalStepsTested >= 2);
        Assert.True(shareResult.TotalStepsTested >= 2);
        Assert.Empty(diskResult.Failures);
        Assert.Empty(shareResult.Failures);
    }
}
