using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Metadata;
using Maki.Core.Naming;
using Maki.Core.Paths;
using Maki.Core.Security;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Step 4 / Lane 2 / Operation 3 fault-injection tests:
/// LibraryImportService.ImportAsync (new series w/ rename + loose files + zip/tar CBZ build),
/// LibraryImportService.ReimportIntoExistingAsync (rename &amp; merge, deferred link &amp; sync link),
/// SourceMatchWorkerHostedService.LinkAsync (deferred link, transient error, offline share),
/// LibraryImportUndoService.UndoFolderAsync (created series &amp; existing series, built CBZ safety, DiskPending retry).
/// </summary>
public sealed class Op3LibraryImportFaultTests(ITestOutputHelper output)
{
    private const int TestProviderId = 42;
    private const string StandardTitle = "Chainsaw Man";

    internal sealed record Op3ChildPayload(
        string Scenario,
        int RootId,
        int UndoRecordId,
        int SeriesId,
        string OriginalFolder,
        string[] LooseFiles,
        bool UpdateComicInfo);

    private sealed class FixedProvider(string title = StandardTitle, int mangaBakaId = TestProviderId) : IMetadataProvider
    {
        public string Name => "fake";

        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
            string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);

        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) =>
            Task.FromResult<SeriesMetadata?>(new SeriesMetadata
            {
                ProviderId = providerId,
                Title = title,
                MangaBakaId = mangaBakaId,
            });
    }

    private static FakeAppSettings BuildSettings(
        string namingMode = FolderNamingMode.Rename,
        bool writeComicInfo = true)
    {
        var settings = new FakeAppSettings();
        settings.Set(SettingKeys.LibraryFolderNamingMode, namingMode);
        settings.Set(SettingKeys.LibraryWriteComicInfo, writeComicInfo ? "true" : "false");
        return settings;
    }

    private static CbzLinkService CreateLinkService(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings, ReaderArchiveCache? archives = null)
    {
        var registry = new SourceRegistry([]);
        var scopeFactory = ws.CreateScopeFactory(interceptFaults: false);
        var scans = new KavitaScanService(
            new KavitaClient(new StubHttpClientFactory("{}")), settings, scopeFactory,
            NullLogger<KavitaScanService>.Instance);
        var fromFiles = new ChapterFromFilesService(
            db,
            new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
            settings,
            NullLogger<ChapterFromFilesService>.Instance);
        return new CbzLinkService(
            db, registry, scans, new StatsEventService(db),
            archives ?? new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new SourceAvailability(settings, registry), TestQuality.Create(registry), settings,
            NullLogger<CbzLinkService>.Instance, fromFiles: fromFiles);
    }

    private static LibraryImportService CreateImportService(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings, SourceMatchQueue queue,
        ICurrentUser? user = null, string title = StandardTitle, int mangaBakaId = TestProviderId)
    {
        var scopeFactory = ws.CreateScopeFactory(interceptFaults: false);
        var currentUser = user ?? new TestCurrentUser(1);
        var link = CreateLinkService(ws, db, settings);
        var covers = new CoverService(null!, ws.Paths, settings, NullLogger<CoverService>.Instance);
        var archive = new SeriesArchiveService(
            db, null!, null!, null!, null!, null!, null!, null!, null!, currentUser, null!,
            TimeProvider.System, scopeFactory, NullLogger<SeriesArchiveService>.Instance);
        return new LibraryImportService(
            db, [new FixedProvider(title, mangaBakaId)], covers, link, queue,
            new EventBroadcaster(new NoopHubContext(), scopeFactory),
            settings, new NamingService(settings), new StatsEventService(db),
            new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance), new TestLocalizer(),
            currentUser, archive, NullLogger<LibraryImportService>.Instance);
    }

    private static LibraryImportUndoService CreateUndoService(
        FaultWorkspace ws, MakiDbContext db, FakeAppSettings settings, SourceMatchQueue queue,
        ICurrentUser? user = null)
    {
        var covers = new CoverService(null!, ws.Paths, settings, NullLogger<CoverService>.Instance);
        return new LibraryImportUndoService(
            db, queue, covers, new StatsEventService(db),
            new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
            new MangaBakaLocalStore(
                new MangaBakaDumpOptions("", ws.ConfigDir), NullLogger<MangaBakaLocalStore>.Instance),
            new TestLocalizer(), user ?? new TestCurrentUser(1), NullLogger<LibraryImportUndoService>.Instance);
    }

    private static SourceMatchWorkerHostedService CreateMatchWorker(
        FaultWorkspace ws, FakeAppSettings settings, SourceMatchQueue queue, bool interceptFaults = false)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => ws.NewContext(interceptFaults: interceptFaults));
        services.AddSingleton<EventBroadcaster>(
            sp => new EventBroadcaster(new NoopHubContext(), sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddScoped(sp => CreateLinkService(ws, sp.GetRequiredService<MakiDbContext>(), settings));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new SourceMatchWorkerHostedService(queue, scopes, NullLogger<SourceMatchWorkerHostedService>.Instance);
    }

    private static ComicFingerprint WriteTarComic(string path, string tag, int pageCount = 2)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hashes = new List<string>(pageCount);
        using var fs = File.Create(path);
        using var writer = new TarWriter(fs, TarEntryFormat.Gnu, leaveOpen: false);
        for (var i = 0; i < pageCount; i++)
        {
            var png = ComicFingerprint.MakeDistinctPng(160, 240, tag, i);
            hashes.Add(Convert.ToHexString(SHA256.HashData(png)));
            var entry = new GnuTarEntry(TarEntryType.RegularFile, $"{i + 1:D3}.png")
            {
                DataStream = new MemoryStream(png),
            };
            writer.WriteEntry(entry);
        }

        return new ComicFingerprint(tag, hashes);
    }

    private static ComicFingerprint WriteComicWithInfo(string path, string tag, string? seriesName = StandardTitle, int? number = null)
    {
        var info = number is { } n
            ? $"""
               <?xml version="1.0"?>
               <ComicInfo>
                 <Series>{seriesName}</Series>
                 <Number>{n}</Number>
               </ComicInfo>
               """
            : $"""
               <?xml version="1.0"?>
               <ComicInfo>
                 <Series>{seriesName}</Series>
               </ComicInfo>
               """;
        return ComicFingerprint.WriteTestCbz(path, tag, pageCount: 2, width: 160, height: 240, comicInfoXml: info);
    }

    private static (int RootId, List<ComicFingerprint> PreExisting) SeedNewSeriesFolder(
        FaultWorkspace ws, string originalFolder, bool withLooseRootFiles, bool withTarOrZip)
    {
        using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var comics = new List<ComicFingerprint>();
        if (withLooseRootFiles)
        {
            // Loose-file import requires the target folder NOT to exist yet on disk.
            comics.Add(WriteComicWithInfo(Path.Combine(ws.LibraryDir, "Chainsaw Man Ch. 001.cbz"), "new-ch1", number: 1));
                if (withTarOrZip)
                {
                    comics.Add(WriteComicWithInfo(Path.Combine(ws.LibraryDir, "Chainsaw Man Ch. 002.zip"), "new-ch2-zip", number: 2));
                    comics.Add(WriteTarComic(Path.Combine(ws.LibraryDir, "Chainsaw Man Ch. 003.cbt"), "new-ch3-tar"));
                }
                comics.Add(WriteComicWithInfo(Path.Combine(ws.LibraryDir, "Chainsaw Man Ch. 004.cbz"), "new-ch4-loose", number: 4));
            }
            else
            {
                var folderPath = Path.Combine(ws.LibraryDir, originalFolder);
                Directory.CreateDirectory(folderPath);
                comics.Add(WriteComicWithInfo(Path.Combine(folderPath, "Chainsaw Man Ch. 001.cbz"), "new-ch1", number: 1));
                if (withTarOrZip)
                {
                    comics.Add(WriteComicWithInfo(Path.Combine(folderPath, "Chainsaw Man Ch. 002.zip"), "new-ch2-zip", number: 2));
                    comics.Add(WriteTarComic(Path.Combine(folderPath, "Chainsaw Man Ch. 003.cbt"), "new-ch3-tar"));
                }
            }

        return (root.Id, comics);
    }

    private static (int RootId, int SeriesId, List<ComicFingerprint> PreExisting) SeedExistingSeriesForReimport(
        FaultWorkspace ws, string dbFolderName, string sourceFolder, bool createTargetFolderForMerge, bool withChapters)
    {
        using var db = ws.NewContext();
        var root = new RootFolder { Path = ws.LibraryDir };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = StandardTitle,
            SortTitle = StandardTitle.ToLowerInvariant(),
            FolderName = dbFolderName,
            RootFolderId = root.Id,
            MangaBakaId = TestProviderId,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Series.Add(series);
        db.SaveChanges();

        if (withChapters)
        {
            for (var i = 1; i <= 2; i++)
            {
                db.Chapters.Add(new Chapter
                {
                    SeriesId = series.Id,
                    Number = i,
                    NumberRaw = i.ToString(),
                    Volume = 1,
                    Language = "en",
                    Wanted = true,
                });
            }

            db.SaveChanges();
        }

        var srcDir = Path.Combine(ws.LibraryDir, sourceFolder);
        Directory.CreateDirectory(srcDir);

        if (createTargetFolderForMerge)
        {
            Directory.CreateDirectory(Path.Combine(ws.LibraryDir, StandardTitle));
        }

        var comics = new List<ComicFingerprint>
        {
            WriteComicWithInfo(Path.Combine(srcDir, "Chainsaw Man Ch. 001.cbz"), "reimport-ch1", number: 1),
            WriteComicWithInfo(Path.Combine(srcDir, "Chainsaw Man Ch. 002.zip"), "reimport-ch2-zip", number: 2),
        };

        return (root.Id, series.Id, comics);
    }

    private static async Task<(int RootId, int BatchRowId, int SeriesId, List<ComicFingerprint> PreExisting)> SeedCompletedNewImportForUndoAsync(
        FaultWorkspace ws, FakeAppSettings settings, string originalFolder)
    {
        var (rootId, preExisting) = SeedNewSeriesFolder(ws, originalFolder, withLooseRootFiles: true, withTarOrZip: true);
        var queue = new SourceMatchQueue();
        await using (var db = ws.NewContext())
        {
            var svc = CreateImportService(ws, db, settings, queue);
            var res = await svc.ImportAsync(
                rootId,
                new ImportRequestItem(originalFolder, TestProviderId.ToString(),
                    ["Chainsaw Man Ch. 001.cbz", "Chainsaw Man Ch. 002.zip", "Chainsaw Man Ch. 003.cbt", "Chainsaw Man Ch. 004.cbz"]),
                operationId: "batch-undo-new");
            Assert.True(res.Success, res.Error);
            var row = await db.ImportBatchFolders.SingleAsync();
            return (rootId, row.Id, res.SeriesId!.Value, preExisting);
        }
    }

    private static async Task<(int RootId, int BatchRowId, int SeriesId, List<ComicFingerprint> PreExisting)> SeedCompletedMergeReimportForUndoAsync(
        FaultWorkspace ws, FakeAppSettings settings, string sourceFolder)
    {
        var (rootId, seriesId, preExisting) = SeedExistingSeriesForReimport(
            ws, StandardTitle, sourceFolder, createTargetFolderForMerge: true, withChapters: true);
        var queue = new SourceMatchQueue();
        await using (var db = ws.NewContext())
        {
            var svc = CreateImportService(ws, db, settings, queue);
            var res = await svc.ImportAsync(
                rootId,
                new ImportRequestItem(sourceFolder, TestProviderId.ToString()),
                operationId: "batch-undo-merge");
            Assert.True(res.Success, res.Error);
            var row = await db.ImportBatchFolders.SingleAsync();
            return (rootId, row.Id, seriesId, preExisting);
        }
    }

    private static async Task<(int RootId, int SeriesId, List<ComicFingerprint> PreExisting)> SeedDeferredLinkReadyAsync(
        FaultWorkspace ws, FakeAppSettings settings, string originalFolder)
    {
        var (rootId, preExisting) = SeedNewSeriesFolder(ws, originalFolder, withLooseRootFiles: false, withTarOrZip: false);
        var queue = new SourceMatchQueue();
        int seriesId;
        await using (var db = ws.NewContext())
        {
            var svc = CreateImportService(ws, db, settings, queue);
            var res = await svc.ImportAsync(
                rootId,
                new ImportRequestItem(originalFolder, TestProviderId.ToString()),
                updateComicInfo: true,
                operationId: "batch-deferred");
            Assert.True(res.Success, res.Error);
            seriesId = res.SeriesId!.Value;

            // Simulate match stage having created chapters and cleared SourceMatchPending.
            db.Chapters.Add(new Chapter
            {
                SeriesId = seriesId,
                Number = 1,
                NumberRaw = "1",
                Volume = 1,
                Language = "en",
                Wanted = true,
            });
            var s = await db.Series.FindAsync(seriesId);
            s!.SourceMatchPending = false;
            await db.SaveChangesAsync();
        }

        return (rootId, seriesId, preExisting);
    }

    private static List<InvariantViolation> CheckAllForImport(
        FaultWorkspace ws,
        IReadOnlyList<ComicFingerprint> preExisting,
        bool checkSeriesFolderMatchesDisk = false,
        bool allowUntracked = true,
        bool checkTempFiles = true,
        IReadOnlySet<int>? offlineRootIds = null)
    {
        ws.ClearDbPools();
        using var db = ws.NewContext();
        var violations = new List<InvariantViolation>();
        violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(ws, db, preExisting.Where(p => p.Label != "new-ch3-tar").ToList()));
        // Also verify any .cbt source (tar) still exists intact either as .cbt on disk or rebuilt as a matching .cbz
        foreach (var tar in preExisting.Where(p => p.Label == "new-ch3-tar"))
        {
            var foundTar = FaultInvariants.SafeEnumerateFiles(ws.LibraryDir)
                .Any(f => f.EndsWith("Chainsaw Man Ch. 003.cbt", StringComparison.OrdinalIgnoreCase) && new FileInfo(f).Length > 0);
            var foundCbz = FaultInvariants.SafeEnumerateFiles(ws.LibraryDir)
                .Where(f => f.EndsWith("Chainsaw Man Ch. 003.cbz", StringComparison.OrdinalIgnoreCase))
                .Any(f => ComicFingerprint.TryFromArchive(f, out var fp, out _) && fp is not null && fp.Matches(tar));
            if (!foundTar && !foundCbz)
            {
                violations.Add(new InvariantViolation(1, "Pre-existing comic 'new-ch3-tar' (.cbt and built .cbz) was lost or damaged."));
            }
        }
        violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));
        violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: allowUntracked, offlineRootIds: offlineRootIds));

        if (checkSeriesFolderMatchesDisk)
        {
            var roots = db.RootFolders.AsNoTracking().ToDictionary(r => r.Id, r => r.Path);
            foreach (var s in db.Series.IgnoreQueryFilters().AsNoTracking().ToList())
            {
                if (offlineRootIds?.Contains(s.RootFolderId) == true || !roots.TryGetValue(s.RootFolderId, out var rootPath))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(s.FolderName))
                {
                    continue;
                }

                var dir = LibraryPaths.Resolve(rootPath, s.FolderName);
                if (dir is null || !Directory.Exists(dir))
                {
                    violations.Add(new InvariantViolation(3,
                        $"Series {s.Id} ('{s.Title}') FolderName='{s.FolderName}' does not exist on disk (disk directories: [{string.Join(", ", Directory.EnumerateDirectories(rootPath).Select(Path.GetFileName).Where(n => n is not null && !n.StartsWith(".")))}])."));
                }
            }
        }

        if (checkTempFiles)
        {
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));
        }

        return violations;
    }

    // -------------------------------------------------------------------------
    // Child process entry point for real SIGKILL ProcessDeath sweeps
    // -------------------------------------------------------------------------
    internal static async Task ChildEntry(string[] args)
    {
        var ws = FaultWorkspace.OpenExisting(args[0], args[1], args[2], args[3], args[4]);
        var cutStep = int.Parse(args[5]);
        var markerFile = args[6];
        var payload = JsonSerializer.Deserialize<Op3ChildPayload>(await File.ReadAllTextAsync(args[7]))!;

        var settings = BuildSettings();
        var queue = new SourceMatchQueue();
        using var controller = new FaultController(cutStep, CutMode.ProcessDeath, ws, markerFile);
        using var scope = controller.Activate(processGlobal: true);

        switch (payload.Scenario)
        {
            case "new-import":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var svc = CreateImportService(ws, db, settings, queue);
                await svc.ImportAsync(
                    payload.RootId,
                    new ImportRequestItem(payload.OriginalFolder, TestProviderId.ToString(), payload.LooseFiles.Length > 0 ? payload.LooseFiles : null),
                    updateComicInfo: payload.UpdateComicInfo,
                    operationId: "batch-child");
                break;
            }
            case "reimport":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var svc = CreateImportService(ws, db, settings, queue);
                await svc.ImportAsync(
                    payload.RootId,
                    new ImportRequestItem(payload.OriginalFolder, TestProviderId.ToString()),
                    updateComicInfo: payload.UpdateComicInfo,
                    operationId: "batch-child-reimport");
                break;
            }
            case "undo":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var undo = CreateUndoService(ws, db, settings, queue);
                await undo.UndoFolderAsync(payload.UndoRecordId, CancellationToken.None);
                break;
            }
            case "deferred-link":
            {
                var worker = CreateMatchWorker(ws, settings, queue, interceptFaults: true);
                await worker.LinkAsync(payload.SeriesId, CancellationToken.None);
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown Op3 child scenario '{payload.Scenario}'.");
        }
    }

    private static IReadOnlyList<int> SelectSteps(int totalSteps, int maxFastSteps = 6)
    {
        if (totalSteps <= 0)
        {
            return [];
        }

        if (FaultRecoveryRunner.IsFullSweepEnabled || totalSteps <= maxFastSteps)
        {
            return Enumerable.Range(1, totalSteps).ToList();
        }

        var picked = new SortedSet<int> { 1, totalSteps };
        for (var i = 1; i < maxFastSteps - 1; i++)
        {
            picked.Add(1 + (int)Math.Round(i * (totalSteps - 1.0) / (maxFastSteps - 1.0)));
        }

        return picked.ToList();
    }

    private async Task<int> DiscoverStepsAsync(Func<FaultWorkspace, Task> run)
    {
        using var ws = FaultWorkspace.Create();
        using var controller = new FaultController(targetStep: int.MaxValue, CutMode.None, ws);
        using (controller.Activate())
        {
            await run(ws);
        }

        output.WriteLine($"Baseline steps ({controller.TotalSteps}): {string.Join(", ", controller.StepsSeen)}");
        return controller.TotalSteps;
    }

    // -------------------------------------------------------------------------
    // 1. New series import: rename + loose root files + zip/tar CBZ build
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    public async Task NewSeriesImport_WithRenameLooseFilesAndNonCbzBuild_SurvivesEveryCut(string modeName) =>
        await RunNewSeriesImportSweepAsync(modeName);

    [Fact(Skip = "BREAK-14: Leftover *.partial in series folder after SIGKILL during ComicSourceConverter.Pack is never swept by HousekeepingJob (ComicSourceConverter.cs:205-209, HousekeepingJob.cs:23)")]
    public async Task NewSeriesImport_WithRenameLooseFilesAndNonCbzBuild_ProcessDeath() =>
        await RunNewSeriesImportSweepAsync(nameof(CutMode.ProcessDeath));

    private async Task RunNewSeriesImportSweepAsync(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        const string originalFolder = "Chainsaw Man (raw)";
        string[] loose = ["Chainsaw Man Ch. 001.cbz", "Chainsaw Man Ch. 002.zip", "Chainsaw Man Ch. 003.cbt", "Chainsaw Man Ch. 004.cbz"];

        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            var (rootId, _) = SeedNewSeriesFolder(ws, originalFolder, withLooseRootFiles: true, withTarOrZip: true);
            await using var db = ws.NewContext(interceptFaults: true);
            var res = await CreateImportService(ws, db, settings, new SourceMatchQueue())
                .ImportAsync(rootId, new ImportRequestItem(originalFolder, TestProviderId.ToString(), loose), operationId: "batch-base");
            Assert.True(res.Success, res.Error);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (rootId, preExisting) = SeedNewSeriesFolder(ws, originalFolder, withLooseRootFiles: true, withTarOrZip: true);
            string? err = null;
            string stepName = $"step-{step}";

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op3ChildPayload("new-import", rootId, 0, 0, originalFolder, loose, true));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op3LibraryImportFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using (controller.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var res = await CreateImportService(ws, db, settings, new SourceMatchQueue())
                            .ImportAsync(rootId, new ImportRequestItem(originalFolder, TestProviderId.ToString(), loose), operationId: "batch-cut");
                        if (!res.Success)
                        {
                            err = res.Error;
                        }
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = controller.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: true, allowUntracked: true, checkTempFiles: true);
            outcomes.Add(new StepAuditOutcome(step, stepName, mode, false, violations, err));
        }

        var sweep = new SweepResult("Op3.NewSeriesImport", mode, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    // -------------------------------------------------------------------------
    // 2. Re-import into existing series: folder rename & merge (MAP hazard!)
    // -------------------------------------------------------------------------
    [Theory(Skip = "BREAK-12: ReimportIntoExistingAsync calls RecoverFailedImportAsync with renamed=null and MergeDirectory moves files before DB/undo save (LibraryImportService.cs:1163, 1807-1883)")]
    [InlineData(nameof(CutMode.Exception), false)]
    [InlineData(nameof(CutMode.SimulatedNoSpace), false)]
    [InlineData(nameof(CutMode.ProcessDeath), false)]
    [InlineData(nameof(CutMode.Exception), true)]
    [InlineData(nameof(CutMode.SimulatedNoSpace), true)]
    [InlineData(nameof(CutMode.ProcessDeath), true)]
    public async Task ReimportIntoExisting_RenameAndMerge_SurvivesEveryCut(string modeName, bool merge)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        const string sourceFolder = "Chainsaw Man (old)";
        var dbFolder = merge ? StandardTitle : "Chainsaw Man (unrelated)";

        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            var (rootId, _, _) = SeedExistingSeriesForReimport(ws, dbFolder, sourceFolder, createTargetFolderForMerge: merge, withChapters: merge);
            await using var db = ws.NewContext(interceptFaults: true);
            var res = await CreateImportService(ws, db, settings, new SourceMatchQueue())
                .ImportAsync(rootId, new ImportRequestItem(sourceFolder, TestProviderId.ToString()), operationId: "batch-base");
            Assert.True(res.Success, res.Error);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (rootId, _, preExisting) = SeedExistingSeriesForReimport(ws, dbFolder, sourceFolder, createTargetFolderForMerge: merge, withChapters: merge);
            string? err = null;
            string stepName = $"step-{step}";

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op3ChildPayload("reimport", rootId, 0, 0, sourceFolder, [], true));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op3LibraryImportFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using (controller.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var res = await CreateImportService(ws, db, settings, new SourceMatchQueue())
                            .ImportAsync(rootId, new ImportRequestItem(sourceFolder, TestProviderId.ToString()), operationId: "batch-cut");
                        if (!res.Success)
                        {
                            err = res.Error;
                        }
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = controller.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: false, allowUntracked: true, checkTempFiles: true);

            // For rename-mode reimport, also check if the folder was moved to StandardTitle while DB still names something else!
            if (!merge)
            {
                using var checkDb = ws.NewContext();
                var series = checkDb.Series.Single();
                var stdExists = Directory.Exists(Path.Combine(ws.LibraryDir, StandardTitle));
                var srcExists = Directory.Exists(Path.Combine(ws.LibraryDir, sourceFolder));
                if (stdExists && !srcExists && !string.Equals(series.FolderName, StandardTitle, StringComparison.Ordinal))
                {
                    violations.Add(new InvariantViolation(3,
                        $"Folder was renamed to '{StandardTitle}' on disk, but Series.FolderName is still '{series.FolderName}' (RecoverFailedImportAsync called with renamed: null)."));
                }
            }
            else
            {
                // For merge-mode reimport, verify whether files were moved out of sourceFolder into StandardTitle while no ChapterFile rows were saved.
                using var checkDb = ws.NewContext();
                var srcDir = Path.Combine(ws.LibraryDir, sourceFolder);
                var tgtDir = Path.Combine(ws.LibraryDir, StandardTitle);
                var movedFiles = Directory.Exists(tgtDir) ? Directory.GetFiles(tgtDir).Length : 0;
                var srcFiles = Directory.Exists(srcDir) ? Directory.GetFiles(srcDir).Length : 0;
                var cfCount = checkDb.ChapterFiles.Count();
                if (movedFiles > 0 && cfCount == 0 && srcFiles == 0)
                {
                    violations.Add(new InvariantViolation(3,
                        $"Merge moved {movedFiles} files into '{StandardTitle}' and deleted '{sourceFolder}', but 0 ChapterFile rows exist and no ImportBatchFolder undo record was saved."));
                }
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, false, violations, err));
        }

        var sweep = new SweepResult(merge ? "Op3.ReimportMerge" : "Op3.ReimportRename", mode, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    // -------------------------------------------------------------------------
    // 3. Deferred link stage (SourceMatchWorkerHostedService.LinkAsync)
    // -------------------------------------------------------------------------
    [Theory(Skip = "BREAK-18: SourceMatchWorkerHostedService.LinkAsync clears PendingImportLink permanently on transient DB save failure (SourceMatchWorkerHostedService.cs:480-499, CbzLinkService.cs:159)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task DeferredLinkStage_PreservesComicInfoRewriteIntentAndDataOnFailure(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings(writeComicInfo: true);
        const string originalFolder = "Chainsaw Man";

        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            var (_, seriesId, _) = await SeedDeferredLinkReadyAsync(ws, settings, originalFolder);
            var worker = CreateMatchWorker(ws, settings, new SourceMatchQueue(), interceptFaults: true);
            await worker.LinkAsync(seriesId, CancellationToken.None);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, seriesId, preExisting) = await SeedDeferredLinkReadyAsync(ws, settings, originalFolder);
            string? err = null;
            string stepName = $"step-{step}";
            var threwOut = false;

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op3ChildPayload("deferred-link", 0, 0, seriesId, originalFolder, [], true));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op3LibraryImportFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using (controller.Activate())
                    {
                        var worker = CreateMatchWorker(ws, settings, new SourceMatchQueue(), interceptFaults: true);
                        await worker.LinkAsync(seriesId, CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    threwOut = true;
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = controller.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: true, allowUntracked: false, checkTempFiles: true);

            // Check Rule 4/6: if LinkAsync swallowed a transient IO/DB error and never actually linked the chapter,
            // did it permanently clear PendingImportLink = None?
            using (var db = ws.NewContext())
            {
                var s = await db.Series.FindAsync(seriesId);
                var linked = await db.Chapters.AnyAsync(c => c.SeriesId == seriesId && c.ChapterFileId != null);
                if (!linked && s!.PendingImportLink == PendingImportLink.None && !threwOut)
                {
                    violations.Add(new InvariantViolation(4,
                        $"Deferred link failed at '{stepName}' without linking chapters, yet cleared PendingImportLink=None permanently (ComicInfo rewrite & link retry lost)."));
                }
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, false, violations, err));
        }

        var sweep = new SweepResult("Op3.DeferredLink", mode, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    // -------------------------------------------------------------------------
    // 4. Library import undo: created series & existing series merge + retry
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(nameof(CutMode.ProcessDeath), true)]
    [InlineData(nameof(CutMode.Exception), false)]
    [InlineData(nameof(CutMode.SimulatedNoSpace), false)]
    [InlineData(nameof(CutMode.ProcessDeath), false)]
    public async Task LibraryImportUndo_SurvivesEveryCutAndRetriesIdempotently(string modeName, bool createdSeries) =>
        await RunLibraryImportUndoSweepAsync(modeName, createdSeries);

    [Theory(Skip = "BREAK-22: LibraryImportUndoService.ReturnGathered swallows Directory.Delete error on empty gathered folder and clears DiskPending (LibraryImportUndoService.cs:475-486)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    public async Task LibraryImportUndo_Created_EmptyGatheredFolderCleanup(string modeName) =>
        await RunLibraryImportUndoSweepAsync(modeName, createdSeries: true);

    private async Task RunLibraryImportUndoSweepAsync(string modeName, bool createdSeries)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = BuildSettings();
        var originalFolder = createdSeries ? "Chainsaw Man (raw)" : "Chainsaw Man (extra)";

        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            var (_, rowId, _, _) = createdSeries
                ? await SeedCompletedNewImportForUndoAsync(ws, settings, originalFolder)
                : await SeedCompletedMergeReimportForUndoAsync(ws, settings, originalFolder);
            await using var db = ws.NewContext(interceptFaults: true);
            var outcome = await CreateUndoService(ws, db, settings, new SourceMatchQueue())
                .UndoFolderAsync(rowId, CancellationToken.None);
            Assert.NotNull(outcome);
            Assert.True(outcome!.Undone, outcome.Error);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            var (_, rowId, _, preExisting) = createdSeries
                ? await SeedCompletedNewImportForUndoAsync(ws, settings, originalFolder)
                : await SeedCompletedMergeReimportForUndoAsync(ws, settings, originalFolder);
            string? err = null;
            string stepName = $"step-{step}";

            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op3ChildPayload("undo", 0, rowId, 0, originalFolder, [], true));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op3LibraryImportFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using (controller.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var outcome = await CreateUndoService(ws, db, settings, new SourceMatchQueue())
                            .UndoFolderAsync(rowId, CancellationToken.None);
                        if (outcome is { Undone: false })
                        {
                            err = outcome.Error;
                        }
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = controller.TriggeredStepName ?? stepName;
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);

            // Retry undo idempotently (covers both DiskPending retry and pre-commit retry; already-complete undo returns undoAlreadyDone)
            bool alreadyDoneCleanly;
            using (var checkBefore = ws.NewContext())
            {
                var r = await checkBefore.ImportBatchFolders.SingleAsync();
                alreadyDoneCleanly = r.UndoneAt is not null && !ImportOperations.Parse(r.OperationsJson).DiskPending;
            }
            if (!alreadyDoneCleanly)
            {
                await using var retryDb = ws.NewContext();
                var retryOutcome = await CreateUndoService(ws, retryDb, settings, new SourceMatchQueue())
                    .UndoFolderAsync(rowId, CancellationToken.None);
                Assert.NotNull(retryOutcome);
                Assert.True(retryOutcome!.Undone, $"Retry undo failed after {stepName}: {retryOutcome.Error}");
            }

            var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: false, allowUntracked: true, checkTempFiles: true);
            using (var db = ws.NewContext())
            {
                var row = await db.ImportBatchFolders.SingleAsync();
                var ops = ImportOperations.Parse(row.OperationsJson);
                if (ops.DiskPending)
                {
                    violations.Add(new InvariantViolation(4, $"Undo DiskPending stayed true after clean retry (cut at {stepName})."));
                }

                if (createdSeries && await db.Series.AnyAsync())
                {
                    violations.Add(new InvariantViolation(4, $"Created series still exists after retry undo (cut at {stepName})."));
                }
            }

            if (createdSeries)
            {
                // All loose files must be back in root, and the temporary gathered folder removed once empty.
                if (Directory.Exists(Path.Combine(ws.LibraryDir, originalFolder)))
                {
                    violations.Add(new InvariantViolation(5, $"Temporary gathered folder '{originalFolder}' was not removed after returning all loose files (cut at {stepName})."));
                }

                if (!File.Exists(Path.Combine(ws.LibraryDir, "Chainsaw Man Ch. 004.cbz")))
                {
                    violations.Add(new InvariantViolation(3, $"Loose file 'Chainsaw Man Ch. 004.cbz' was not returned to root after retry undo (cut at {stepName})."));
                }
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, false, violations, err));
        }

        var sweep = new SweepResult(createdSeries ? "Op3.UndoCreated" : "Op3.UndoMerge", mode, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    // -------------------------------------------------------------------------
    // 5. Undo safety: built CBZ is kept when original archive is gone/damaged
    // -------------------------------------------------------------------------
    [Fact]
    public async Task LibraryImportUndo_KeepsBuiltCbzWhenOriginalIsDeleted()
    {
        using var ws = FaultWorkspace.Create();
        var settings = BuildSettings();
        const string originalFolder = "Chainsaw Man (raw)";
        var (_, rowId, _, preExisting) = await SeedCompletedNewImportForUndoAsync(ws, settings, originalFolder);

        // Delete the original .zip so the built .cbz is now the ONLY copy of chapter 2!
        var origZip = Path.Combine(ws.LibraryDir, StandardTitle, "Chainsaw Man Ch. 002.zip");
        Assert.True(File.Exists(origZip));
        File.Delete(origZip);

        await using (var db = ws.NewContext())
        {
            var outcome = await CreateUndoService(ws, db, settings, new SourceMatchQueue())
                .UndoFolderAsync(rowId, CancellationToken.None);
            Assert.NotNull(outcome);
            Assert.True(outcome!.Undone, outcome.Error);
            Assert.NotEmpty(outcome.Warnings ?? []);
        }

        // Chapter 2's page hashes MUST still survive in the kept .cbz!
        var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: false, allowUntracked: true, checkTempFiles: true);
        output.WriteLine(violations.Count == 0
            ? "PASS: Built CBZ kept when original zip deleted."
            : string.Join('\n', violations.Select(v => $"[Rule {v.Rule}] {v.Message}")));
        Assert.Empty(violations);
    }

    // -------------------------------------------------------------------------
    // 6. macOS hdiutil real ENOSPC & share detach tests
    // -------------------------------------------------------------------------
    [MacOsFact]
    public async Task NewSeriesImport_RealFullDiskLibrary_SurvivesEnospc()
    {
        var settings = BuildSettings();
        const string originalFolder = "Chainsaw Man (raw)";
        string[] loose = ["Chainsaw Man Ch. 001.cbz", "Chainsaw Man Ch. 002.zip", "Chainsaw Man Ch. 003.cbt", "Chainsaw Man Ch. 004.cbz"];

        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            var (rootId, _) = SeedNewSeriesFolder(ws, originalFolder, withLooseRootFiles: true, withTarOrZip: true);
            await using var db = ws.NewContext(interceptFaults: true);
            await CreateImportService(ws, db, settings, new SourceMatchQueue())
                .ImportAsync(rootId, new ImportRequestItem(originalFolder, TestProviderId.ToString(), loose), operationId: "batch-base");
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps, maxFastSteps: 3))
        {
            using var ws = FaultWorkspace.Create(libraryDiskImage: true, diskImageSizeMb: 8);
            var (rootId, preExisting) = SeedNewSeriesFolder(ws, originalFolder, withLooseRootFiles: true, withTarOrZip: true);
            string? err = null;
            string stepName = $"step-{step}";

            using (var controller = new FaultController(step, CutMode.FullDiskLibrary, ws))
            {
                try
                {
                    using (controller.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        var res = await CreateImportService(ws, db, settings, new SourceMatchQueue())
                            .ImportAsync(rootId, new ImportRequestItem(originalFolder, TestProviderId.ToString(), loose), operationId: "batch-full");
                        if (!res.Success) err = res.Error;
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }
                finally
                {
                    stepName = controller.TriggeredStepName ?? stepName;
                    controller.RestoreShareOrDisk();
                }
            }

            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: true, allowUntracked: true, checkTempFiles: true);
            outcomes.Add(new StepAuditOutcome(step, stepName, CutMode.FullDiskLibrary, false, violations, err));
        }

        var sweep = new SweepResult("Op3.NewSeriesImport", CutMode.FullDiskLibrary, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    [MacOsFact]
    public async Task DeferredLinkStage_ShareGoneDetach_KeepsMarkerAndRecoversAfterReattach()
    {
        using var ws = FaultWorkspace.Create(libraryDiskImage: true, diskImageSizeMb: 8);
        var settings = BuildSettings(writeComicInfo: true);
        var (rootId, seriesId, preExisting) = await SeedDeferredLinkReadyAsync(ws, settings, "Chainsaw Man");

        // Detach the share before LinkAsync runs (simulates unmounted NAS share)
        ws.LibraryVolume!.ForceDetach();
        var queue = new SourceMatchQueue();
        var prevRetry = SourceMatchWorkerHostedService.UnreachableRetry;
        SourceMatchWorkerHostedService.UnreachableRetry = TimeSpan.FromMinutes(10);
        try
        {
            var worker = CreateMatchWorker(ws, settings, queue);
            await worker.LinkAsync(seriesId, CancellationToken.None);

            // Offline startup recovery must not wipe PendingImportLink or drop ChapterFile rows!
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);
            using (var db = ws.NewContext())
            {
                var s = await db.Series.FindAsync(seriesId);
                Assert.Equal(PendingImportLink.LinkAndComicInfo, s!.PendingImportLink);
                Assert.Equal(1, await db.ChapterFiles.CountAsync());
            }
        }
        finally
        {
            SourceMatchWorkerHostedService.UnreachableRetry = prevRetry;
            ws.LibraryVolume.Reattach();
        }

        // Now reattached: LinkAsync completes cleanly and preserves page hashes.
        var onlineWorker = CreateMatchWorker(ws, settings, queue);
        await onlineWorker.LinkAsync(seriesId, CancellationToken.None);
        var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: true, allowUntracked: false, checkTempFiles: true);
        using (var db = ws.NewContext())
        {
            var s = await db.Series.FindAsync(seriesId);
            Assert.Equal(PendingImportLink.None, s!.PendingImportLink);
            Assert.True(await db.Chapters.AnyAsync(c => c.SeriesId == seriesId && c.ChapterFileId != null));
        }

        output.WriteLine($"DeferredLink share-detach test completed (rootId={rootId}, violations={violations.Count}).");
        Assert.Empty(violations);
    }

    [MacOsFact]
    public async Task LibraryImportUndo_ShareGoneDetach_RefusesAndSucceedsAfterReattach()
    {
        using var ws = FaultWorkspace.Create(libraryDiskImage: true, diskImageSizeMb: 8);
        var settings = BuildSettings();
        const string originalFolder = "Chainsaw Man (raw)";
        var (_, rowId, seriesId, preExisting) = await SeedCompletedNewImportForUndoAsync(ws, settings, originalFolder);

        // Detach before undo: must refuse cleanly without touching DB!
        ws.LibraryVolume!.ForceDetach();
        try
        {
            await using var db = ws.NewContext();
            var outcome = await CreateUndoService(ws, db, settings, new SourceMatchQueue())
                .UndoFolderAsync(rowId, CancellationToken.None);
            Assert.NotNull(outcome);
            Assert.False(outcome!.Undone);
            Assert.True(await db.Series.AnyAsync(s => s.Id == seriesId));
        }
        finally
        {
            ws.LibraryVolume.Reattach();
        }

        // Reattached: undo completes cleanly.
        await using (var db = ws.NewContext())
        {
            var outcome = await CreateUndoService(ws, db, settings, new SourceMatchQueue())
                .UndoFolderAsync(rowId, CancellationToken.None);
            Assert.NotNull(outcome);
            Assert.True(outcome!.Undone, outcome.Error);
        }

        var violations = CheckAllForImport(ws, preExisting, checkSeriesFolderMatchesDisk: false, allowUntracked: true, checkTempFiles: true);
        output.WriteLine($"Undo share-detach test completed (violations={violations.Count}).");
        Assert.Empty(violations);
    }
}
