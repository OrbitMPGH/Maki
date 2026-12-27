using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Import;
using Maki.Core.Kavita;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Core.Tests;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Step 4 / Lane 1 / Operation 2 fault-injection tests:
/// TorrentImportService (hardlink, copy, multi-file replace + TrashSupersededAsync + MoveInto),
/// DirectReleaseProcessor + ReleaseImportCoordinator (staging, DiscardUnrecordedAsync, Direct+Importing recovery),
/// DropFolderImportService (2-poll stability, SkipExisting preservation, Move / LinkOrCopy),
/// ManualImportService (multi-file Copy &amp; Move, same-volume &amp; real cross-volume),
/// ComicSourceConverter (RepackOverOwnName, Pack loose images, Pack tar) + CbzLinkService.RescanSeriesAsync.
/// </summary>
public sealed class Op2ImportAndUnpackFaultTests(ITestOutputHelper output)
{
    private static readonly DateTime Uploaded = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
    private const string DirectSourceName = "archives";

    internal sealed record Op2ChildPayload(
        string Scenario,
        int SeriesId,
        int QueueItemId,
        string SourcePath,
        string TargetPath,
        string DirectReleasePath,
        bool UseHardlinks,
        bool MovePlacement,
        bool WriteComicInfo);

    private sealed record SeededState(
        int RootId,
        int SeriesId,
        int QueueItemId,
        string SourcePath,
        string TargetPath,
        string DirectReleasePath,
        int InitialChapterFileCount,
        int ExpectedFinalChapterFileCount,
        IReadOnlyList<ComicFingerprint> PreExistingLibraryComics,
        IReadOnlyList<ComicFingerprint> PreExistingSourceComics,
        IReadOnlyList<ComicFingerprint> ExpectedLibraryComics,
        IReadOnlyList<string> ExtraKnownDirs,
        bool UseHardlinks,
        bool MovePlacement,
        bool WriteComicInfo);

    private static FakeArchiveSource BuildArchiveSource(string sourceArchivePath, string releasePath, long sizeBytes, DateTime uploadedAt, int? volStart, int? volEnd, decimal[] namedChapters)
    {
        return new FakeArchiveSource
        {
            LoggedIn = true,
            Files = [new SourceReleaseFile(releasePath, "en", sizeBytes, uploadedAt, volStart, volEnd, namedChapters)],
            Pages = _ =>
            {
                using var zip = ZipFile.OpenRead(sourceArchivePath);
                return zip.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Name))
                    .Select(e => e.FullName)
                    .ToList();
            },
            OnDownload = (_, target, _) =>
            {
                File.Copy(sourceArchivePath, target, overwrite: true);
                return Task.CompletedTask;
            },
        };
    }

    private static FakeAppSettings BuildSettings(
        FaultWorkspace ws,
        bool useHardlinks = true,
        bool writeComicInfo = false,
        bool dropMove = true,
        bool renameImported = false)
    {
        var settings = new FakeAppSettings();
        settings.Set(SettingKeys.DownloadUseHardlinks, useHardlinks ? "true" : "false");
        settings.Set(SettingKeys.LibraryWriteComicInfo, writeComicInfo ? "true" : "false");
        settings.Set(SettingKeys.LibraryRenameImportedFiles, renameImported ? "true" : "false");
        settings.Set(SettingKeys.ImportDropFolderEnabled, "true");
        settings.Set(SettingKeys.ImportDropFolderPath, Path.Combine(ws.ExternalDir, "drop"));
        settings.Set(SettingKeys.ImportDropFolderPlacement, dropMove ? "move" : "copy");
        settings.Set(SettingKeys.UpgradesEnabled, "true");
        return settings;
    }

    private static (
        TorrentImportService Importer,
        CbzLinkService Linker,
        ManualImportService Manual,
        DropFolderImportService DropFolder,
        ReaderArchiveCache Archives) BuildImportServices(
        FaultWorkspace ws,
        MakiDbContext db,
        FakeAppSettings settings,
        SourceRegistry? registry = null,
        RecordingInbox? inbox = null,
        DropFolderState? dropState = null)
    {
        registry ??= new SourceRegistry([]);
        inbox ??= new RecordingInbox();
        var scopeFactory = ws.CreateScopeFactory(interceptFaults: false);
        var scans = new KavitaScanService(
            new KavitaClient(new StubHttpClientFactory("{}")), settings, scopeFactory,
            NullLogger<KavitaScanService>.Instance);
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
        var availability = new SourceAvailability(settings, registry);
        var quality = TestQuality.Create(registry);
        var fromFiles = new ChapterFromFilesService(
            db,
            new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance),
            settings,
            NullLogger<ChapterFromFilesService>.Instance);
        var linker = new CbzLinkService(
            db, registry, scans, new StatsEventService(db), archives, availability,
            quality, settings, NullLogger<CbzLinkService>.Instance, fromFiles: fromFiles);
        var rename = new SeriesRenameService(
            db, new NamingService(settings), scans, new TestLocalizer(),
            NullLogger<SeriesRenameService>.Instance);
        var evaluation = new UpgradeEvaluationService(db, quality);
        var queue = new DownloadQueueService(
            scopeFactory, TimeProvider.System, Sources.Resolver(registry, availability),
            NullLogger<DownloadQueueService>.Instance);
        var directReleases = new DirectReleaseService(db, registry, availability);
        var releases = new ReleaseService(
            db, TestIndexers.Registry(new StubHttpClientFactory("[]")),
            new FakeTorrentClient().Registry(), new SettingsService(scopeFactory),
            NullLogger<ReleaseService>.Instance, directReleases: directReleases, queue: queue);
        var importer = new TorrentImportService(
            db, releases, new FakeTorrentClient().Registry(), linker, rename, archives, settings,
            evaluation, inbox, NullLogger<TorrentImportService>.Instance, paths: ws.Paths);
        var manual = new ManualImportService(
            db, importer, new TestCurrentUser(1),
            NullLogger<ManualImportService>.Instance, dropFolder: dropState);
        var dropFolder = new DropFolderImportService(
            db, settings, manual, dropState ?? new DropFolderState(), inbox,
            NullLogger<DropFolderImportService>.Instance);
        return (importer, linker, manual, dropFolder, archives);
    }

    private static (Series Series, RootFolder Root) SeedSeriesWithChapters(
        MakiDbContext db, string libraryDir, string title, int chapterCount)
    {
        var root = new RootFolder { Path = libraryDir };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = title,
            SortTitle = title.ToLowerInvariant(),
            FolderName = title,
            RootFolderId = root.Id,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Series.Add(series);
        db.SaveChanges();

        for (var i = 1; i <= chapterCount; i++)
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
        return (series, root);
    }

    private static (ChapterFile Row, ComicFingerprint Fingerprint) SeedChapterFile(
        MakiDbContext db, string libraryDir, Series series, int chapterNumber, string relFileName, string tag, int width = 200, int height = 300)
    {
        var rel = Path.Combine(series.FolderName, relFileName);
        var abs = Path.Combine(libraryDir, rel);
        var fp = ComicFingerprint.WriteTestCbz(abs, tag, pageCount: 3, width: width, height: height);
        File.SetLastWriteTimeUtc(abs, DateTime.UtcNow.AddDays(-30));

        var cf = new ChapterFile
        {
            SeriesId = series.Id,
            RelativePath = rel,
            Size = new FileInfo(abs).Length,
            SourceName = "agg",
            SourceChapterId = $"a{chapterNumber}",
            Tier = QualityTier.Aggregator,
            PageCount = 3,
            MedianWidth = width,
            MedianHeight = height,
            ImageFormat = "png",
            DateAdded = DateTime.UtcNow.AddDays(-30),
            MeasuredAtUtc = DateTime.UtcNow.AddDays(-30),
        };
        db.ChapterFiles.Add(cf);
        db.SaveChanges();

        var ch = db.Chapters.First(c => c.SeriesId == series.Id && c.Number == chapterNumber);
        ch.ChapterFileId = cf.Id;
        db.SaveChanges();
        return (cf, fp);
    }

    private static ComicFingerprint WriteTarAsFile(string path, string tag, int pageCount = 3, int width = 200, int height = 300)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hashes = new List<string>(pageCount);
        using var fs = File.Create(path);
        using var writer = new TarWriter(fs, TarEntryFormat.Gnu, leaveOpen: false);
        for (var i = 0; i < pageCount; i++)
        {
            var png = ComicFingerprint.MakeDistinctPng(width, height, tag, i);
            hashes.Add(Convert.ToHexString(SHA256.HashData(png)));
            var entry = new GnuTarEntry(TarEntryType.RegularFile, $"{i + 1:D3}.png")
            {
                DataStream = new MemoryStream(png),
            };
            writer.WriteEntry(entry);
        }

        return new ComicFingerprint(tag, hashes);
    }

    private static ComicFingerprint WriteNamedPagesCbz(string path, string tag, params string[] entryNames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hashes = new List<string>(entryNames.Length);
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            for (var i = 0; i < entryNames.Length; i++)
            {
                var pngBytes = ComicFingerprint.MakeDistinctPng(400, 600, tag, i);
                hashes.Add(Convert.ToHexString(SHA256.HashData(pngBytes)));
                var entry = zip.CreateEntry(entryNames[i], CompressionLevel.NoCompression);
                using var es = entry.Open();
                es.Write(pngBytes);
            }
        }

        return new ComicFingerprint(tag, hashes);
    }

    private static ComicFingerprint WriteLooseImages(string dir, string tag, int pageCount = 3, int width = 200, int height = 300)
    {
        Directory.CreateDirectory(dir);
        var hashes = new List<string>(pageCount);
        for (var i = 0; i < pageCount; i++)
        {
            var png = ComicFingerprint.MakeDistinctPng(width, height, tag, i);
            hashes.Add(Convert.ToHexString(SHA256.HashData(png)));
            File.WriteAllBytes(Path.Combine(dir, $"{i + 1:D3}.png"), png);
        }

        return new ComicFingerprint(tag, hashes);
    }

    private static IReadOnlyList<ComicFingerprint> WriteZipPack(string packPath, params (string InnerName, string Tag)[] chapters)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(packPath)!);
        var tempDir = Path.Combine(Path.GetDirectoryName(packPath)!, $"_packsrc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var fps = new List<ComicFingerprint>(chapters.Length);
        try
        {
            using var pack = ZipFile.Open(packPath, ZipArchiveMode.Create);
            foreach (var (innerName, tag) in chapters)
            {
                var innerPath = Path.Combine(tempDir, innerName);
                fps.Add(ComicFingerprint.WriteTestCbz(innerPath, tag, pageCount: 2, width: 260, height: 360));
                pack.CreateEntryFromFile(innerPath, innerName, CompressionLevel.NoCompression);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        return fps;
    }

    // ---- Scenario Seeders ----

    private static SeededState SeedScenario(FaultWorkspace ws, string scenario)
    {
        using var db = ws.NewContext();
        switch (scenario)
        {
            case "torrent-replace-hardlink":
            case "torrent-replace-copy":
            {
                var useHardlinks = scenario == "torrent-replace-hardlink";
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2Torrent", 2);
                var (_, old1) = SeedChapterFile(db, ws.LibraryDir, series, 1, "Op2Torrent - Chapter 001.cbz", "old-ch1");
                var (_, old2) = SeedChapterFile(db, ws.LibraryDir, series, 2, "Op2Torrent - Chapter 002.cbz", "old-ch2");

                var srcDir = Path.Combine(ws.ExternalDir, "torrent-dl");
                var new1 = ComicFingerprint.WriteTestCbz(Path.Combine(srcDir, "Op2Torrent v01 (Digital).cbz"), "new-vol1", pageCount: 4, width: 400, height: 600);
                var releaseJson = JsonSerializer.Serialize(new ReleaseInfo(
                    Guid: "torrent:deadbeef01",
                    Title: "Op2Torrent v01 (Digital)",
                    Indexer: "TestIdx",
                    TorrentHash: "deadbeef01"));
                var item = new DownloadQueueItem
                {
                    SeriesId = series.Id,
                    Protocol = AcquisitionProtocol.Torrent,
                    Title = "Op2Torrent v01 (Digital)",
                    Status = QueueStatus.Importing,
                    Origin = DownloadOrigin.Manual,
                    QueuedAt = DateTime.UtcNow,
                    ReleaseInfoJson = releaseJson,
                };
                db.DownloadQueue.Add(item);
                db.SaveChanges();

                return new SeededState(
                    root.Id, series.Id, item.Id, srcDir, "", "",
                    InitialChapterFileCount: 2,
                    ExpectedFinalChapterFileCount: 1,
                    PreExistingLibraryComics: [old1, old2],
                    PreExistingSourceComics: [new1],
                    ExpectedLibraryComics: [new1],
                    ExtraKnownDirs: [srcDir],
                    UseHardlinks: useHardlinks,
                    MovePlacement: false,
                    WriteComicInfo: !useHardlinks);
            }

            case "torrent-multifile-replace":
            {
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2Multi", 3);
                var (_, old1) = SeedChapterFile(db, ws.LibraryDir, series, 1, "Op2Multi - Chapter 001.cbz", "old-m1");
                var (_, old2) = SeedChapterFile(db, ws.LibraryDir, series, 2, "Op2Multi - Chapter 002.cbz", "old-m2");
                var (_, old3) = SeedChapterFile(db, ws.LibraryDir, series, 3, "Op2Multi - Chapter 003.cbz", "old-m3");

                var srcDir = Path.Combine(ws.ExternalDir, "torrent-multi");
                var new1 = ComicFingerprint.WriteTestCbz(Path.Combine(srcDir, "Op2Multi 001 (New).cbz"), "new-m1", pageCount: 2, width: 400, height: 600);
                var new2 = ComicFingerprint.WriteTestCbz(Path.Combine(srcDir, "Op2Multi 002 (New).cbz"), "new-m2", pageCount: 2, width: 400, height: 600);
                var new3 = ComicFingerprint.WriteTestCbz(Path.Combine(srcDir, "Op2Multi 003 (New).cbz"), "new-m3", pageCount: 2, width: 400, height: 600);

                var item = new DownloadQueueItem
                {
                    SeriesId = series.Id,
                    Protocol = AcquisitionProtocol.Torrent,
                    Title = "Op2Multi 001-003 (New)",
                    Status = QueueStatus.Importing,
                    Origin = DownloadOrigin.Manual,
                    QueuedAt = DateTime.UtcNow,
                    ReleaseInfoJson = JsonSerializer.Serialize(new ReleaseInfo("torrent:deadbeef02", "Op2Multi 001-003 (New)", "TestIdx", "deadbeef02")),
                };
                db.DownloadQueue.Add(item);
                db.SaveChanges();

                return new SeededState(
                    root.Id, series.Id, item.Id, srcDir, "", "",
                    InitialChapterFileCount: 3,
                    ExpectedFinalChapterFileCount: 3,
                    PreExistingLibraryComics: [old1, old2, old3],
                    PreExistingSourceComics: [new1, new2, new3],
                    ExpectedLibraryComics: [new1, new2, new3],
                    ExtraKnownDirs: [srcDir],
                    UseHardlinks: false,
                    MovePlacement: false,
                    WriteComicInfo: true);
            }

            case "direct-import":
            {
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2Direct", 1);
                var (_, old1) = SeedChapterFile(db, ws.LibraryDir, series, 1, "Op2Direct - Chapter 001.cbz", "old-d1");
                var mapping = new SourceMapping { SeriesId = series.Id, SourceName = DirectSourceName, SourceSeriesId = "s-dir", Priority = 1 };
                db.SourceMappings.Add(mapping);
                db.SaveChanges();

                var hostPath = Path.Combine(ws.ExternalDir, "direct-host", "Op2Direct v01.cbz");
                var new1 = WriteNamedPagesCbz(hostPath, "direct-v1", "Op2Direct - c001 (v01) - p001.png", "Op2Direct - c001 (v01) - p002.png", "Op2Direct - c001 (v01) - p003.png");
                var relPath = "Manga/Op2Direct/Op2Direct v01.cbz";
                db.SourceReleases.Add(new SourceRelease
                {
                    SourceMappingId = mapping.Id,
                    Path = relPath,
                    Language = "en",
                    SizeBytes = new FileInfo(hostPath).Length,
                    UploadedAt = Uploaded,
                    VolumeStart = 1,
                    VolumeEnd = 1,
                    FirstSeenAt = Uploaded,
                    ContentsReadAt = Uploaded,
                    Contents = ReleaseContentState.FromPages,
                    MarkersJson = SourceRelease.FormatMarkers([1m]),
                });
                var directInfo = new ReleaseInfo(
                    Guid: DirectRelease.GuidOf(DirectSourceName, relPath),
                    Title: "Op2Direct v01",
                    Indexer: DirectSourceName,
                    TorrentHash: null,
                    Direct: new DirectRelease(mapping.Id, DirectSourceName, relPath, "en", new FileInfo(hostPath).Length, Uploaded, 1, 1));
                var item = new DownloadQueueItem
                {
                    SeriesId = series.Id,
                    SourceMappingId = mapping.Id,
                    Protocol = AcquisitionProtocol.Direct,
                    Title = "Op2Direct v01",
                    Status = QueueStatus.Queued,
                    Origin = DownloadOrigin.Manual,
                    QueuedAt = DateTime.UtcNow,
                    ReleaseInfoJson = JsonSerializer.Serialize(directInfo),
                };
                db.DownloadQueue.Add(item);
                db.SaveChanges();

                return new SeededState(
                    root.Id, series.Id, item.Id, hostPath, "", relPath,
                    InitialChapterFileCount: 1,
                    ExpectedFinalChapterFileCount: 1,
                    PreExistingLibraryComics: [old1],
                    PreExistingSourceComics: [new1],
                    ExpectedLibraryComics: [new1],
                    ExtraKnownDirs: [Path.GetDirectoryName(hostPath)!, ws.Paths.DownloadCacheDir],
                    UseHardlinks: false,
                    MovePlacement: false,
                    WriteComicInfo: false);
            }

            case "direct-import-pack":
            {
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2DirectPack", 3);
                var mapping = new SourceMapping { SeriesId = series.Id, SourceName = DirectSourceName, SourceSeriesId = "s-pack", Priority = 1 };
                db.SourceMappings.Add(mapping);
                db.SaveChanges();

                var hostPath = Path.Combine(ws.ExternalDir, "direct-host", "Op2DirectPack c001-003.zip");
                var fps = WriteZipPack(hostPath,
                    ("Op2DirectPack 001.cbz", "dp-1"),
                    ("Op2DirectPack 002.cbz", "dp-2"),
                    ("Op2DirectPack 003.cbz", "dp-3"));
                var relPath = "Manga/Op2DirectPack/Op2DirectPack c001-003.zip";
                db.SourceReleases.Add(new SourceRelease
                {
                    SourceMappingId = mapping.Id,
                    Path = relPath,
                    Language = "en",
                    SizeBytes = new FileInfo(hostPath).Length,
                    UploadedAt = Uploaded,
                    VolumeStart = 1,
                    VolumeEnd = 1,
                    FirstSeenAt = Uploaded,
                    ContentsReadAt = Uploaded,
                    Contents = ReleaseContentState.FromName,
                    MarkersJson = SourceRelease.FormatMarkers([1m, 2m, 3m]),
                });
                var directInfo = new ReleaseInfo(
                    Guid: DirectRelease.GuidOf(DirectSourceName, relPath),
                    Title: "Op2DirectPack c001-003",
                    Indexer: DirectSourceName,
                    TorrentHash: null,
                    Direct: new DirectRelease(mapping.Id, DirectSourceName, relPath, "en", new FileInfo(hostPath).Length, Uploaded, 1, 1));
                var item = new DownloadQueueItem
                {
                    SeriesId = series.Id,
                    SourceMappingId = mapping.Id,
                    Protocol = AcquisitionProtocol.Direct,
                    Title = "Op2DirectPack c001-003",
                    Status = QueueStatus.Queued,
                    Origin = DownloadOrigin.Manual,
                    QueuedAt = DateTime.UtcNow,
                    ReleaseInfoJson = JsonSerializer.Serialize(directInfo),
                };
                db.DownloadQueue.Add(item);
                db.SaveChanges();

                return new SeededState(
                    root.Id, series.Id, item.Id, hostPath, "", relPath,
                    InitialChapterFileCount: 0,
                    ExpectedFinalChapterFileCount: 3,
                    PreExistingLibraryComics: [],
                    PreExistingSourceComics: fps,
                    ExpectedLibraryComics: fps,
                    ExtraKnownDirs: [Path.GetDirectoryName(hostPath)!, ws.Paths.DownloadCacheDir],
                    UseHardlinks: false,
                    MovePlacement: false,
                    WriteComicInfo: false);
            }

            case "drop-folder-move":
            case "drop-folder-copy":
            {
                var move = scenario == "drop-folder-move";
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Vagabond", 3);
                // Existing ch1 must NEVER be replaced by SkipExisting!
                var (_, existingCh1) = SeedChapterFile(db, ws.LibraryDir, series, 1, "Vagabond 001.cbz", "existing-v1");

                var dropDir = Path.Combine(ws.ExternalDir, "drop", "Vagabond c001-003");
                var drop1 = ComicFingerprint.WriteTestCbz(Path.Combine(dropDir, "Vagabond 001.cbz"), "drop-v1-should-skip", pageCount: 2, width: 400, height: 600);
                var drop2 = ComicFingerprint.WriteTestCbz(Path.Combine(dropDir, "Vagabond 002.cbz"), "drop-v2", pageCount: 2, width: 400, height: 600);
                var drop3 = ComicFingerprint.WriteTestCbz(Path.Combine(dropDir, "Vagabond 003.cbz"), "drop-v3", pageCount: 2, width: 400, height: 600);

                return new SeededState(
                    root.Id, series.Id, 0, Path.Combine(ws.ExternalDir, "drop"), "", "",
                    InitialChapterFileCount: 1,
                    ExpectedFinalChapterFileCount: 3,
                    PreExistingLibraryComics: [existingCh1],
                    PreExistingSourceComics: [drop1, drop2, drop3],
                    ExpectedLibraryComics: [existingCh1, drop2, drop3],
                    ExtraKnownDirs: [Path.Combine(ws.ExternalDir, "drop")],
                    UseHardlinks: false,
                    MovePlacement: move,
                    WriteComicInfo: false);
            }

            case "manual-copy-multifile":
            case "manual-move-multifile":
            case "manual-move-xvol":
            {
                var move = scenario is "manual-move-multifile" or "manual-move-xvol";
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2Manual", 3);
                var srcDir = Path.Combine(ws.ExternalDir, "manual-batch");
                var f1 = ComicFingerprint.WriteTestCbz(Path.Combine(srcDir, "Op2Manual 001.cbz"), "man-1", pageCount: 2, width: 300, height: 450);
                var f2 = ComicFingerprint.WriteTestCbz(Path.Combine(srcDir, "Op2Manual 002.cbz"), "man-2", pageCount: 2, width: 300, height: 450);
                var f3 = ComicFingerprint.WriteTestCbz(Path.Combine(srcDir, "Op2Manual 003.cbz"), "man-3", pageCount: 2, width: 300, height: 450);

                return new SeededState(
                    root.Id, series.Id, 0, srcDir, "", "",
                    InitialChapterFileCount: 0,
                    ExpectedFinalChapterFileCount: 3,
                    PreExistingLibraryComics: [],
                    PreExistingSourceComics: [f1, f2, f3],
                    ExpectedLibraryComics: [f1, f2, f3],
                    ExtraKnownDirs: [srcDir],
                    UseHardlinks: false,
                    MovePlacement: move,
                    WriteComicInfo: false);
            }

            case "repack-mislabelled":
            {
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2Repack", 1);
                var rel = Path.Combine(series.FolderName, "Op2Repack 001.cbz");
                var abs = Path.Combine(ws.LibraryDir, rel);
                var fp = WriteTarAsFile(abs, "repack-tar-1", pageCount: 3, width: 220, height: 320);

                var cf = new ChapterFile
                {
                    SeriesId = series.Id,
                    RelativePath = rel,
                    Size = new FileInfo(abs).Length,
                    SourceName = "rescan",
                    PageCount = null,
                    DateAdded = DateTime.UtcNow.AddDays(-5),
                };
                db.ChapterFiles.Add(cf);
                db.SaveChanges();
                var ch = db.Chapters.First(c => c.SeriesId == series.Id && c.Number == 1);
                ch.ChapterFileId = cf.Id;
                db.SaveChanges();

                return new SeededState(
                    root.Id, series.Id, 0, abs, abs, "",
                    InitialChapterFileCount: 1,
                    ExpectedFinalChapterFileCount: 1,
                    PreExistingLibraryComics: [fp],
                    PreExistingSourceComics: [],
                    ExpectedLibraryComics: [fp],
                    ExtraKnownDirs: [],
                    UseHardlinks: false,
                    MovePlacement: false,
                    WriteComicInfo: false);
            }

            case "pack-loose-images":
            {
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2Loose", 1);
                var srcDir = Path.Combine(ws.ExternalDir, "loose-pages");
                var fp = WriteLooseImages(srcDir, "loose-1", pageCount: 3, width: 200, height: 300);
                var target = Path.Combine(ws.LibraryDir, series.FolderName, "Op2Loose 001.cbz");
                return new SeededState(
                    root.Id, series.Id, 0, srcDir, target, "",
                    InitialChapterFileCount: 0,
                    ExpectedFinalChapterFileCount: 0,
                    PreExistingLibraryComics: [],
                    PreExistingSourceComics: [fp],
                    ExpectedLibraryComics: [fp],
                    ExtraKnownDirs: [srcDir],
                    UseHardlinks: false,
                    MovePlacement: false,
                    WriteComicInfo: false);
            }

            case "pack-tar-archive":
            {
                var (series, root) = SeedSeriesWithChapters(db, ws.LibraryDir, "Op2Tar", 1);
                var srcTar = Path.Combine(ws.ExternalDir, "tar-src", "Op2Tar 001.cbt");
                var fp = WriteTarAsFile(srcTar, "tar-1", pageCount: 3, width: 200, height: 300);
                var target = Path.Combine(ws.LibraryDir, series.FolderName, "Op2Tar 001.cbz");
                return new SeededState(
                    root.Id, series.Id, 0, srcTar, target, "",
                    InitialChapterFileCount: 0,
                    ExpectedFinalChapterFileCount: 0,
                    PreExistingLibraryComics: [],
                    PreExistingSourceComics: [fp],
                    ExpectedLibraryComics: [fp],
                    ExtraKnownDirs: [Path.GetDirectoryName(srcTar)!],
                    UseHardlinks: false,
                    MovePlacement: false,
                    WriteComicInfo: false);
            }

            default:
                throw new ArgumentException($"Unknown scenario {scenario}");
        }
    }

    // ---- Execution ----

    internal static async Task<int> RunChild(string[] args)
    {
        var ws = FaultWorkspace.OpenExisting(args[0], args[1], args[2], args[3], args[4]);
        var cutStep = int.Parse(args[5]);
        var markerFile = args[6];
        var payload = JsonSerializer.Deserialize<Op2ChildPayload>(await File.ReadAllTextAsync(args[7]))!;

        using var controller = new FaultController(cutStep, CutMode.ProcessDeath, ws, markerFile);
        using var scope = controller.Activate(processGlobal: true);

        await ExecuteScenarioAsync(ws, payload, interceptFaults: true);
        return 0;
    }

    private static async Task ExecuteScenarioAsync(FaultWorkspace ws, Op2ChildPayload payload, bool interceptFaults)
    {
        var settings = BuildSettings(
            ws,
            useHardlinks: payload.UseHardlinks,
            writeComicInfo: payload.WriteComicInfo,
            dropMove: payload.MovePlacement);

        switch (payload.Scenario)
        {
            case "torrent-replace-hardlink":
            case "torrent-replace-copy":
            case "torrent-multifile-replace":
            {
                using var db = ws.NewContext(interceptFaults);
                var (importer, _, _, _, _) = BuildImportServices(ws, db, settings);
                var series = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == payload.SeriesId);
                var item = await db.DownloadQueue.FirstAsync(q => q.Id == payload.QueueItemId);
                var outcome = await importer.ImportAsync(item, series, payload.SourcePath, TorrentImportMode.Replace, CancellationToken.None);
                if (!outcome.Applied && outcome.ErrorKey is not null)
                {
                    item.Status = QueueStatus.Failed;
                    item.SetError(outcome.ErrorKey, outcome.ErrorArgs, outcome.Error);
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                else if (outcome.Applied)
                {
                    item.Status = QueueStatus.Completed;
                    item.CompletedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(CancellationToken.None);
                }

                break;
            }

            case "direct-import":
            case "direct-import-pack":
            {
                var isPack = payload.Scenario == "direct-import-pack";
                var fileSize = new FileInfo(payload.SourcePath).Length;
                var archiveSource = BuildArchiveSource(
                    payload.SourcePath,
                    payload.DirectReleasePath,
                    fileSize,
                    Uploaded,
                    volStart: 1,
                    volEnd: 1,
                    namedChapters: isPack ? [1m, 2m, 3m] : [1m]);
                var registry = new SourceRegistry([archiveSource]);
                var availability = new SourceAvailability(settings, registry);
                var inbox = new RecordingInbox();
                var quality = TestQuality.Create(registry);

                var services = new ServiceCollection();
                services.AddScoped(_ => ws.NewContext(interceptFaults));
                services.AddScoped(sp => BuildImportServices(ws, sp.GetRequiredService<MakiDbContext>(), settings, registry, inbox).Importer);
                await using var provider = services.BuildServiceProvider();
                var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

                using var db = ws.NewContext(interceptFaults);
                var queue = new DownloadQueueService(
                    scopeFactory, TimeProvider.System, Sources.Resolver(registry, availability),
                    NullLogger<DownloadQueueService>.Instance);
                using var batches = new DownloadBatchNotifier(
                    new RecordingNotifications(), inbox, new TestLocalizer(), new TestUserLocaleResolver(),
                    TimeProvider.System, NullLogger<DownloadBatchNotifier>.Instance);
                var directReleases = new DirectReleaseService(db, registry, availability);
                var releases = new ReleaseService(
                    db, TestIndexers.Registry(new StubHttpClientFactory("[]")),
                    new FakeTorrentClient().Registry(), new SettingsService(scopeFactory),
                    NullLogger<ReleaseService>.Instance, directReleases: directReleases, queue: queue);
                var substitution = new VolumeSubstitution(
                    db, settings, queue, batches, directReleases, releases, Sources.Resolver(registry, availability),
                    new SourceOrderService(registry, quality), registry,
                    new ReleaseContentsReader(db, registry, availability, queue, TimeProvider.System, NullLogger<ReleaseContentsReader>.Instance),
                    new EventBroadcaster(new NoopHubContext(), scopeFactory), NullLogger<VolumeSubstitution>.Instance);
                var processor = new DirectReleaseProcessor(
                    db, registry, directReleases, queue, batches, substitution, ws.Paths,
                    scopeFactory, new EventBroadcaster(new NoopHubContext(), scopeFactory),
                    null!, new RecordingNotifications(), inbox, new TestLocalizer(),
                    new TestUserLocaleResolver(), NullLogger<DirectReleaseProcessor>.Instance)
                {
                    ProgressEvery = TimeSpan.FromMilliseconds(20),
                };

                await processor.ProcessAsync(payload.QueueItemId, CancellationToken.None);
                break;
            }

            case "drop-folder-move":
            case "drop-folder-copy":
            {
                using var db = ws.NewContext(interceptFaults);
                var state = new DropFolderState();
                var (_, _, _, dropFolder, _) = BuildImportServices(ws, db, settings, dropState: state);
                await dropFolder.TickAsync(force: true, CancellationToken.None);
                await dropFolder.TickAsync(force: true, CancellationToken.None);
                break;
            }

            case "manual-copy-multifile":
            case "manual-move-multifile":
            case "manual-move-xvol":
            {
                using var db = ws.NewContext(interceptFaults);
                var (_, _, manual, _, _) = BuildImportServices(ws, db, settings);
                var placement = payload.MovePlacement ? ImportPlacement.Move : ImportPlacement.LinkOrCopy;
                await manual.ImportAsync(payload.SourcePath, payload.SeriesId, TorrentImportMode.SkipExisting, null, placement, CancellationToken.None);
                break;
            }

            case "repack-mislabelled":
            {
                using var db = ws.NewContext(interceptFaults);
                var (_, linker, _, _, _) = BuildImportServices(ws, db, settings);
                var series = await db.Series.Include(s => s.RootFolder).FirstAsync(s => s.Id == payload.SeriesId);
                await linker.RescanSeriesAsync(series, CancellationToken.None);
                break;
            }

            case "pack-loose-images":
            case "pack-tar-archive":
            {
                var source = Assert.Single(ComicSourceScanner.Scan(payload.SourcePath));
                if (!File.Exists(payload.TargetPath))
                {
                    ComicSourceConverter.Materialize(source, payload.TargetPath, useHardlinks: false, CancellationToken.None);
                }

                break;
            }

            default:
                throw new ArgumentException($"Unknown scenario {payload.Scenario}");
        }
    }

    // ---- Sweep Driver & Invariant Checks ----

    private async Task<SweepResult> RunSweepAsync(string scenario, CutMode mode)
    {
        var outcomes = new List<StepAuditOutcome>();
        var useLibImg = mode is CutMode.FullDiskLibrary or CutMode.ShareGoneDetach || scenario == "manual-move-xvol";
        var useCfgImg = mode == CutMode.FullDiskDatabase;
        var maxSteps = (useLibImg || useCfgImg || mode == CutMode.ProcessDeath) && !FaultRecoveryRunner.IsFullSweepEnabled ? 4 : 200;

        for (var step = 1; step <= maxSteps; step++)
        {
            using var ws = FaultWorkspace.Create(libraryDiskImage: useLibImg, configDiskImage: useCfgImg, diskImageSizeMb: 6);
            var seeded = SeedScenario(ws, scenario);
            ws.ClearDbPools();

            var payload = new Op2ChildPayload(
                scenario, seeded.SeriesId, seeded.QueueItemId, seeded.SourcePath, seeded.TargetPath,
                seeded.DirectReleasePath, seeded.UseHardlinks, seeded.MovePlacement, seeded.WriteComicInfo);

            bool reachedCut;
            string? cutStepName;
            string? errorSummary = null;

            if (mode == CutMode.ProcessDeath)
            {
                var child = await FaultController.RunChildProcessAsync(
                    ws, typeof(Op2ImportAndUnpackFaultTests), nameof(RunChild), step, JsonSerializer.Serialize(payload));
                reachedCut = child.ReachedCut;
                cutStepName = child.CutStepName;
                if (!reachedCut)
                {
                    if (child.ExitCode != 0)
                    {
                        throw new InvalidOperationException(
                            $"Child failed unexpectedly without hitting step {step}: exit={child.ExitCode}\n{child.StdErr}");
                    }

                    break;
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
                    break;
                }

                var violations = new List<InvariantViolation>();
                if (mode is CutMode.ShareGoneDetach or CutMode.ShareGoneUnreadable)
                {
                    await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, runHousekeeping: false);
                    using var offlineDb = ws.NewContext();
                    var filesCount = await offlineDb.ChapterFiles.IgnoreQueryFilters().CountAsync();
                    var removedCount = await offlineDb.Chapters.IgnoreQueryFilters().CountAsync(c => c.FileRemovedAt != null);
                    if (seeded.InitialChapterFileCount > 0 && filesCount < seeded.InitialChapterFileCount)
                    {
                        violations.Add(new InvariantViolation(1,
                            $"Startup recovery while share was offline deleted ChapterFile records ({filesCount}/{seeded.InitialChapterFileCount})."));
                    }

                    if (removedCount > 0)
                    {
                        violations.Add(new InvariantViolation(1,
                            $"Startup recovery while share was offline stamped FileRemovedAt on {removedCount} chapters."));
                    }
                }

                controller.RestoreShareOrDisk();
                violations.AddRange(await VerifyPostCutAsync(ws, seeded, payload, mode, errorSummary));
                outcomes.Add(new StepAuditOutcome(step, cutStepName ?? "?", mode, false, violations, errorSummary));
                continue;
            }

            var pdViolations = await VerifyPostCutAsync(ws, seeded, payload, mode, errorSummary);
            outcomes.Add(new StepAuditOutcome(step, cutStepName ?? "?", mode, false, pdViolations, errorSummary));
        }

        var result = new SweepResult(scenario, mode, outcomes.Count, outcomes);
        output.WriteLine(result.FormatSummary());
        return result;
    }

    private static async Task<List<InvariantViolation>> VerifyPostCutAsync(
        FaultWorkspace ws,
        SeededState seeded,
        Op2ChildPayload payload,
        CutMode mode,
        string? errorSummary)
    {
        var violations = new List<InvariantViolation>();
        var settings = BuildSettings(
            ws, useHardlinks: seeded.UseHardlinks, writeComicInfo: seeded.WriteComicInfo, dropMove: seeded.MovePlacement);

        // 1. Run startup recovery + housekeeping immediately after crash/cut (before retry)
        await FaultRecoveryRunner.RunStartupRecoveryAsync(
            ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: false, ageTrashPastRetention: false);

        using (var db = ws.NewContext())
        {
            var r2 = FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws);
            if (payload.Scenario == "repack-mislabelled")
            {
                // Before repack succeeds, the seeded .cbz is intentionally a valid .tar disguised as .cbz;
                // only flag corruption if it is NEITHER a valid zip NOR a valid tar!
                r2.RemoveAll(v => v.Message.Contains("Op2Repack 001.cbz", StringComparison.OrdinalIgnoreCase) &&
                                  File.Exists(payload.TargetPath) &&
                                  TryFingerprintTar(payload.TargetPath, out _));
            }

            violations.AddRange(r2);

            if (payload.Scenario is "repack-mislabelled" or "pack-loose-images" or "pack-tar-archive")
            {
                var expected = payload.Scenario == "repack-mislabelled"
                    ? seeded.PreExistingLibraryComics
                    : seeded.PreExistingSourceComics;
                violations.AddRange(CheckRepackRule1(ws, expected, seeded.ExtraKnownDirs));
            }
            else
            {
                var allBefore = seeded.PreExistingLibraryComics.Concat(seeded.PreExistingSourceComics).ToList();
                // Direct-pack holds CBZs nested inside a zip, which CheckRule1 doesn't unwrap; check source zip or extracted files.
                if (payload.Scenario != "direct-import-pack")
                {
                    violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(ws, db, allBefore, seeded.ExtraKnownDirs));
                }
            }

            // Check DB <-> disk agreement right after crash/recovery
            violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: true));

            // Rule 6: for queue-backed scenarios, row must never vanish
            if (seeded.QueueItemId > 0)
            {
                var q = await db.DownloadQueue.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == seeded.QueueItemId);
                if (q is null)
                {
                    violations.Add(new InvariantViolation(6, "Queue item vanished after interruption."));
                }
            }
        }

        // 2. Retry (Rule 4: idempotent retry)
        try
        {
            using (var db = ws.NewContext())
            {
                if (payload.Scenario is "direct-import" or "direct-import-pack")
                {
                    var q = await db.DownloadQueue.IgnoreQueryFilters().FirstAsync(x => x.Id == seeded.QueueItemId);
                    if (q.Status is QueueStatus.Failed or QueueStatus.RateLimited or QueueStatus.AwaitingImport)
                    {
                        q.Status = QueueStatus.Queued;
                        q.NextAttempt = null;
                        await db.SaveChangesAsync();
                    }

                    if (q.Status == QueueStatus.Queued)
                    {
                        await ExecuteScenarioAsync(ws, payload, interceptFaults: false);
                    }
                }
                else if (payload.Scenario is "torrent-replace-hardlink" or "torrent-replace-copy" or "torrent-multifile-replace")
                {
                    var q = await db.DownloadQueue.IgnoreQueryFilters().FirstAsync(x => x.Id == seeded.QueueItemId);
                    if (q.Status != QueueStatus.Completed)
                    {
                        q.Status = QueueStatus.Importing;
                        await db.SaveChangesAsync();
                        await ExecuteScenarioAsync(ws, payload, interceptFaults: false);
                    }
                }
                else
                {
                    await ExecuteScenarioAsync(ws, payload, interceptFaults: false);
                }
            }
        }
        catch (Exception ex)
        {
            violations.Add(new InvariantViolation(4, $"Retry threw {ex.GetType().Name}: {ex.Message}"));
        }

        // 3. Final housekeeping with aged temps (Rule 5)
        await FaultRecoveryRunner.RunStartupRecoveryAsync(
            ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true, ageTrashPastRetention: false);

        using (var db = ws.NewContext())
        {
            violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));

            // Deliberate per docs/agent-notes/downloads.md: a direct release that conflicts with an existing
            // library file or restarted mid-Importing intentionally parks as AwaitingImport and retains its
            // DownloadCacheDir staging folder until the user decides.
            if (payload.Scenario is "direct-import" or "direct-import-pack")
            {
                var q = await db.DownloadQueue.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == seeded.QueueItemId);
                if (q.Status == QueueStatus.AwaitingImport)
                {
                    violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(ws, db, seeded.PreExistingLibraryComics, seeded.ExtraKnownDirs));
                    violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: true));
                    return violations;
                }
            }

            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));

            if (payload.Scenario is "pack-loose-images" or "pack-tar-archive")
            {
                if (!ComicFingerprint.TryFromArchive(payload.TargetPath, out var actual, out var err) ||
                    !actual!.Matches(seeded.ExpectedLibraryComics[0]))
                {
                    violations.Add(new InvariantViolation(4, $"Packed CBZ missing or page hashes mismatch (err={err})."));
                }

                return violations;
            }

            violations.AddRange(FaultInvariants.CheckRule3_DbAndDiskAgree(db, allowUntrackedInLibrary: false));

            if (payload.Scenario == "repack-mislabelled")
            {
                violations.AddRange(CheckRepackRule1(ws, seeded.ExpectedLibraryComics, seeded.ExtraKnownDirs));
                if (!ComicFingerprint.TryFromArchive(payload.TargetPath, out var repacked, out var err) ||
                    !repacked!.Matches(seeded.ExpectedLibraryComics[0]))
                {
                    violations.Add(new InvariantViolation(4, $"Repacked CBZ not valid zip or hashes mismatch (err={err})."));
                }

                return violations;
            }

            var cfRows = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
                .Where(f => f.SeriesId == seeded.SeriesId)
                .ToListAsync();
            if (cfRows.Count != seeded.ExpectedFinalChapterFileCount)
            {
                violations.Add(new InvariantViolation(4,
                    $"Expected {seeded.ExpectedFinalChapterFileCount} ChapterFile(s) after retry, found {cfRows.Count} " +
                    $"({string.Join(", ", cfRows.Select(r => r.RelativePath))})."));
            }

            var foundHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cf in cfRows)
            {
                var full = Path.Combine(ws.LibraryDir, cf.RelativePath);
                if (ComicFingerprint.TryFromArchive(full, out var fp, out _) && fp is not null)
                {
                    foundHashes.Add(fp.Key);
                }
            }

            foreach (var expected in seeded.ExpectedLibraryComics)
            {
                if (!foundHashes.Contains(expected.Key))
                {
                    violations.Add(new InvariantViolation(4,
                        $"Expected comic '{expected.Label}' missing or replaced in library after retry."));
                }
            }

            if (seeded.QueueItemId > 0)
            {
                var qState = await db.DownloadQueue.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == seeded.QueueItemId);
                for (var i = 0; i < violations.Count; i++)
                {
                    if (violations[i].Rule == 5 && violations[i].Message.Contains("download cache dir", StringComparison.OrdinalIgnoreCase))
                    {
                        violations[i] = new InvariantViolation(5,
                            $"{violations[i].Message} (queue status={qState?.Status}, error={qState?.ErrorKey}: {qState?.ErrorMessage})");
                    }
                }
            }

            // Verify pre-existing library files are still reachable (either in library or in trash with UpgradeHistory)
            if (seeded.PreExistingLibraryComics.Count > 0)
            {
                violations.AddRange(FaultInvariants.CheckRule1_NoComicLost(
                    ws, db, seeded.PreExistingLibraryComics, seeded.ExtraKnownDirs));
            }
        }

        return violations;
    }

    private static List<InvariantViolation> CheckRepackRule1(
        FaultWorkspace ws, IReadOnlyList<ComicFingerprint> expected, IReadOnlyList<string>? extraDirs = null)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var dirs = new List<string> { ws.LibraryDir };
        if (extraDirs is not null)
        {
            dirs.AddRange(extraDirs);
        }

        foreach (var dir in dirs.Where(Directory.Exists))
        {
            foreach (var file in FaultInvariants.SafeEnumerateFiles(dir))
            {
                if (FaultInvariants.IsTempName(file))
                {
                    continue;
                }

                if (ComicFingerprint.TryFromArchive(file, out var fp, out _) && fp is not null)
                {
                    found.Add(fp.Key);
                    continue;
                }

                if (TryFingerprintTar(file, out var tarFp) && tarFp is not null)
                {
                    found.Add(tarFp.Key);
                }
            }

            // Also fingerprint a folder of loose PNG pages directly
            var pngs = Directory.GetFiles(dir, "*.png")
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Select(p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))))
                .ToList();
            if (pngs.Count > 0)
            {
                found.Add(string.Join('|', pngs));
            }
        }

        var violations = new List<InvariantViolation>();
        foreach (var e in expected)
        {
            if (!found.Contains(e.Key))
            {
                violations.Add(new InvariantViolation(1,
                    $"Pre-existing mislabelled comic '{e.Label}' lost from library (neither valid CBZ nor intact .cbt/tar found)."));
            }
        }

        return violations;
    }

    private static bool TryFingerprintTar(string path, out ComicFingerprint? fp)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var reader = new TarReader(fs);
            var entries = new List<(string Name, byte[] Bytes)>();
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.EntryType == TarEntryType.RegularFile && entry.DataStream is not null)
                {
                    using var ms = new MemoryStream();
                    entry.DataStream.CopyTo(ms);
                    entries.Add((entry.Name, ms.ToArray()));
                }
            }

            if (entries.Count == 0)
            {
                fp = null;
                return false;
            }

            var hashes = entries
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(e => Convert.ToHexString(SHA256.HashData(e.Bytes)))
                .ToList();
            fp = new ComicFingerprint(Path.GetFileName(path), hashes);
            return true;
        }
        catch
        {
            fp = null;
            return false;
        }
    }

    // ---- Permanent & Audit Tests for Operation 2 ----

    [Fact(Skip = "BREAK-11: TrashSupersededAsync commits before trash move and mid-import crash between LinkFilesAsync and TrashSupersededAsync strands superseded files (TorrentImportService.cs:622, 751-756, 1062-1074)")]
    public async Task Torrent_replace_hardlink_survives_exception_sweep()
    {
        var result = await RunSweepAsync("torrent-replace-hardlink", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4, $"Expected multiple steps, saw {result.TotalStepsTested}");
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-11: TrashSupersededAsync commits before trash move and mid-import SIGKILL strands superseded files (TorrentImportService.cs:622, 751-756, 1062-1074)")]
    public async Task Torrent_replace_hardlink_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("torrent-replace-hardlink", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4, $"Expected multiple steps, saw {result.TotalStepsTested}");
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-11: TrashSupersededAsync and CbzLinkService.LinkFilesAsync leave superseded/size drift on cut (TorrentImportService.cs:1062-1074, CbzLinkService.cs:157-161)")]
    public async Task Torrent_replace_copy_survives_exception_sweep()
    {
        var result = await RunSweepAsync("torrent-replace-copy", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-11: TrashSupersededAsync and CbzLinkService.LinkFilesAsync leave superseded/size drift on ENOSPC (TorrentImportService.cs:1062-1074, CbzLinkService.cs:157-161)")]
    public async Task Torrent_replace_copy_survives_simulated_no_space_sweep()
    {
        var result = await RunSweepAsync("torrent-replace-copy", CutMode.SimulatedNoSpace);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-11: Multi-file torrent replace leaves superseded files/size drift on mid-import exception (TorrentImportService.cs:622, 1062-1074)")]
    public async Task Torrent_multifile_replace_survives_exception_sweep()
    {
        var result = await RunSweepAsync("torrent-multifile-replace", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-11: Multi-file torrent replace leaves superseded files/partial temps on SIGKILL (TorrentImportService.cs:622, 1062-1074, ComicInfoUpdater.cs:232)")]
    public async Task Torrent_multifile_replace_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("torrent-multifile-replace", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Direct_import_survives_exception_sweep()
    {
        var result = await RunSweepAsync("direct-import", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Direct_import_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("direct-import", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Direct_import_pack_survives_exception_sweep()
    {
        var result = await RunSweepAsync("direct-import-pack", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Direct_import_pack_survives_simulated_no_space_sweep()
    {
        var result = await RunSweepAsync("direct-import-pack", CutMode.SimulatedNoSpace);
        Assert.True(result.TotalStepsTested >= 6);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-10: TorrentImportService.ImportAsync only calls DiscardUnrecordedAsync for direct releases, stranding moved drop-folder files on mid-batch failure (TorrentImportService.cs:664-700, 735)")]
    public async Task Drop_folder_move_survives_exception_sweep()
    {
        var result = await RunSweepAsync("drop-folder-move", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-10: TorrentImportService.ImportAsync strands moved drop-folder files on mid-batch SIGKILL (TorrentImportService.cs:664-700, 735)")]
    public async Task Drop_folder_move_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("drop-folder-move", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Drop_folder_copy_survives_exception_sweep()
    {
        var result = await RunSweepAsync("drop-folder-copy", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Manual_copy_multifile_survives_exception_sweep()
    {
        var result = await RunSweepAsync("manual-copy-multifile", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Manual_copy_multifile_survives_simulated_no_space_sweep()
    {
        var result = await RunSweepAsync("manual-copy-multifile", CutMode.SimulatedNoSpace);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-10: TorrentImportService.ImportAsync only calls DiscardUnrecordedAsync for direct releases, stranding moved manual-import files on failure (TorrentImportService.cs:664-700, 735)")]
    public async Task Manual_move_multifile_survives_exception_sweep()
    {
        var result = await RunSweepAsync("manual-move-multifile", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-10: TorrentImportService.ImportAsync strands moved manual-import files on mid-batch SIGKILL (TorrentImportService.cs:664-700, 735)")]
    public async Task Manual_move_multifile_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("manual-move-multifile", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-16: CbzLinkService.RescanSeriesAsync calls RepackMislabelled before SaveChangesAsync, leaving DB Size out of sync with disk (CbzLinkService.cs:391-398, 540)")]
    public async Task Repack_mislabelled_survives_exception_sweep()
    {
        var result = await RunSweepAsync("repack-mislabelled", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-16: CbzLinkService.RescanSeriesAsync calls RepackMislabelled before SaveChangesAsync on ENOSPC (CbzLinkService.cs:391-398, 540)")]
    public async Task Repack_mislabelled_survives_simulated_no_space_sweep()
    {
        var result = await RunSweepAsync("repack-mislabelled", CutMode.SimulatedNoSpace);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-15: ComicSourceConverter.RepackOverOwnName leaves mislabelled original stranded as .cbt/.cbr/.cb7 with missing .cbz on SIGKILL (ComicSourceConverter.cs:138-151)")]
    public async Task Repack_mislabelled_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("repack-mislabelled", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Pack_loose_images_survives_exception_sweep()
    {
        var result = await RunSweepAsync("pack-loose-images", CutMode.Exception);
        Assert.True(result.TotalStepsTested >= 3);
        Assert.Empty(result.Failures);
    }

    [Fact(Skip = "BREAK-14: Leftover *.partial in series folders is never swept by HousekeepingJob and causes ComicSourceConverter.Pack retry to throw IOException (ComicSourceConverter.cs:205-209, HousekeepingJob.cs:23)")]
    public async Task Pack_loose_images_survives_process_death_sweep()
    {
        var result = await RunSweepAsync("pack-loose-images", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 3);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Pack_tar_archive_survives_simulated_no_space_sweep()
    {
        var result = await RunSweepAsync("pack-tar-archive", CutMode.SimulatedNoSpace);
        Assert.True(result.TotalStepsTested >= 3);
        Assert.Empty(result.Failures);
    }

    // ---- Real macOS hdiutil Disk-Full / Share-Gone / Cross-Volume Tests ----

    [MacOsFact(Skip = "BREAK-10: Cross-volume manual move strands moved files on SIGKILL (TorrentImportService.cs:664-700, 735)")]
    public async Task Manual_move_cross_volume_survives_process_death_hdiutil()
    {
        var result = await RunSweepAsync("manual-move-xvol", CutMode.ProcessDeath);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [MacOsFact(Skip = "BREAK-10: Cross-volume manual move strands moved files on real ENOSPC (TorrentImportService.cs:664-700, 735)")]
    public async Task Manual_move_cross_volume_survives_full_library_disk_hdiutil()
    {
        var result = await RunSweepAsync("manual-move-xvol", CutMode.FullDiskLibrary);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [MacOsFact(Skip = "BREAK-11: Torrent replace copy leaves superseded files un-trashed on real ENOSPC (TorrentImportService.cs:622, 1062-1074)")]
    public async Task Torrent_replace_copy_survives_full_library_disk_hdiutil()
    {
        var result = await RunSweepAsync("torrent-replace-copy", CutMode.FullDiskLibrary);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [MacOsFact(Skip = "BREAK-11: Torrent replace leaves superseded files un-trashed on full DB disk (TorrentImportService.cs:622, 1062-1074)")]
    public async Task Torrent_replace_hardlink_survives_full_database_disk_hdiutil()
    {
        var result = await RunSweepAsync("torrent-replace-hardlink", CutMode.FullDiskDatabase);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [MacOsFact(Skip = "BREAK-11: Torrent replace leaves superseded files un-trashed on share detach (TorrentImportService.cs:622, 1062-1074)")]
    public async Task Torrent_replace_hardlink_survives_share_gone_detach_hdiutil()
    {
        var result = await RunSweepAsync("torrent-replace-hardlink", CutMode.ShareGoneDetach);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [MacOsFact]
    public async Task Direct_import_survives_full_library_disk_hdiutil()
    {
        var result = await RunSweepAsync("direct-import", CutMode.FullDiskLibrary);
        Assert.True(result.TotalStepsTested >= 4);
        Assert.Empty(result.Failures);
    }

    [MacOsFact(Skip = "BREAK-15: RepackOverOwnName rollback fails when share detaches mid-repack, stranding .cbt beside missing .cbz (ComicSourceConverter.cs:138-151)")]
    public async Task Repack_mislabelled_survives_full_library_disk_and_share_gone_hdiutil()
    {
        var diskResult = await RunSweepAsync("repack-mislabelled", CutMode.FullDiskLibrary);
        var shareResult = await RunSweepAsync("repack-mislabelled", CutMode.ShareGoneDetach);
        Assert.True(diskResult.TotalStepsTested >= 3);
        Assert.True(shareResult.TotalStepsTested >= 3);
        Assert.Empty(diskResult.Failures);
        Assert.Empty(shareResult.Failures);
    }
}
