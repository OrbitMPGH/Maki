using System.Collections.Concurrent;
using System.Security.Cryptography;
using Maki.Core.Storage;
using Maki.Core.Tests;
namespace Maki.Api.Tests;
public abstract class PageConversionTestBase : IDisposable {
    private protected readonly UpgradeWorld _world = new UpgradeWorld().Seed();
    protected static readonly PageConversionSettings Webp = new(PageConversionFormat.Webp, PageConversionStop.Balanced, false);
    public void Dispose() => _world.Dispose();
    private static readonly ConcurrentDictionary<(int Width, int Height, int Seed, int Quality), byte[]> ScanJpegCache = new();
    protected static byte[] ScanJpeg(int width, int height, int seed, int quality = 95) =>
        ScanJpegCache.GetOrAdd((width, height, seed, quality), static key => { var (w, h, s, q) = key; var image = new Raster(w, h, bands: 3); var random = new Random(s); for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) { var tone = (byte)Math.Clamp((x + y) * 200 / (w + h) + random.Next(24), 0, 255); image[x, y] = new Rgba(tone, tone, tone); } return image.EncodeJpeg(q); });
    private static readonly ConcurrentDictionary<(int Pages, int Quality), byte[]> JpegCbzCache = new();
    protected static void WriteJpegCbz(string path, int pages, int quality = 95) {
        Directory.CreateDirectory(GetDirectoryName(path)!);
        var bytes = JpegCbzCache.GetOrAdd((pages, quality), static key => { using var ms = new MemoryStream(); using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true)) { using (var writer = new StreamWriter(zip.CreateEntry("ComicInfo.xml").Open())) { writer.Write("<ComicInfo><Series>Series</Series></ComicInfo>"); } var (w, h) = key.Quality < 80 ? (500, 750) : (200, 300);
                for (var i = 0; i < key.Pages; i++) {
                    using var stream = zip.CreateEntry($"{i + 1:000}.jpg", CompressionLevel.NoCompression).Open();
                    stream.Write(ScanJpeg(w, h, i, key.Quality));
                }
            }
            return ms.ToArray();
        });
        File.WriteAllBytes(path, bytes);
    }
    protected (int ChapterId, int FileId, string Path) JpegChapter(decimal number, int quality = 95, int pages = 1) {
        var (chapterId, fileId) = _world.Chapter(number, f => f.ImageFormat = "jpg");
        using var db = _world.Db.NewContext();
        var file = db.ChapterFiles.Single(f => f.Id == fileId);
        var path = Combine(_world.Library, file.RelativePath);
        WriteJpegCbz(path, pages, quality);
        var (w, h) = quality < 80 ? (500, 750) : (200, 300);
        file.Size = new FileInfo(path).Length;
        file.PageCount = pages;
        file.MedianWidth = w;
        file.MedianHeight = h;
        db.SaveChanges();
        return (chapterId, fileId!.Value, path);
    }
    protected PageConversionService Service(MakiDbContext db, Func<string, string, bool>? hardlink = null, Action<string, string>? moveOver = null, Func<string, string, PageConversionSettings, CancellationToken, Task<ArchiveConversionResult>>? converter = null, Func<string, long?>? freeSpace = null, bool? copiesSource = null, ReaderArchiveCache? archives = null,
        List<string>? dropped = null, List<IReadOnlyList<ProbedPage>?>? carried = null) => new(db, archives ?? _world.Archives, new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _world.Settings, _world.Db.ScopeFactory(), NullLogger<KavitaScanService>.Instance), _world.Settings, _world.Inbox, NullLogger<PageConversionService>.Instance) {
            Hardlink = hardlink ?? FileLinker.TryHardlink,
            MoveOver = moveOver ?? UpgradeTrash.ReplaceFile,
            Converter = converter is null ? (source, target, settings, probed, ct) => { carried?.Add(probed); return ArchivePageConverter.ConvertAsync(source, target, settings, probed, ct); }
                : (source, target, settings, _, ct) => converter(source, target, settings, ct),
            FreeSpace = freeSpace ?? DiskSpace.AvailableFor,
            CopiesSource = copiesSource ?? OperatingSystem.IsWindows(),
            DropCache = path => dropped?.Add(GetFullPath(path))
        };
    protected string[] TmpFiles() => Directory.Exists(Combine(_world.Library, ".maki", "tmp")) ? Directory.GetFiles(Combine(_world.Library, ".maki", "tmp")) : [];
    protected async Task<FileConversion> ConvertAsync(int fileId) { using var db = _world.Db.NewContext(); return await Service(db).ConvertAsync(fileId, Webp, default); }
    protected ChapterFile Row(int fileId) { using var db = _world.Db.NewContext(); return db.ChapterFiles.AsNoTracking().Single(f => f.Id == fileId); }
    protected static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    protected static int HardLinkCount(string path) => Maki.Core.Paths.HardLinks.Count(path) ?? 1;
    protected string[] TrashedOriginals() => Directory.Exists(UpgradeTrash.SeriesFolder(_world.Library, _world.SeriesId)) ? Directory.GetFiles(UpgradeTrash.SeriesFolder(_world.Library, _world.SeriesId), PageConversionService.TrashPrefix + "*") : [];
    protected void EnableConversion(string format = "webp") {
        using var db = _world.Db.NewContext();
        db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.PageConversionFormat, Value = format });
        db.SaveChanges();
    }
    protected PageConversionWorker QueueWorker(Func<MakiDbContext, PageConversionService>? service = null) {
        var services = new ServiceCollection();
        services.AddScoped(_ => _world.Db.NewContext());
        services.AddScoped(sp => (service ?? (db => Service(db)))(sp.GetRequiredService<MakiDbContext>()));
        return new PageConversionWorker(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance) { DelayBetweenFiles = TimeSpan.Zero, BusyRetry = TimeSpan.Zero, FailedRetry = TimeSpan.Zero };
    }
    protected PageConversionController Controller(MakiDbContext db, PageConversionWorker? worker = null) => new(db, new SettingsService(_world.Db.ScopeFactory()), worker ?? new PageConversionWorker(_world.Db.ScopeFactory(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance) { DelayBetweenFiles = TimeSpan.Zero },
        new PageConversionPreviewService(db, _world.Paths, NullLogger<PageConversionPreviewService>.Instance),
        new PageConversionPlanService(db), Loc);
    protected PageConversionController.StatusDto Saved(IActionResult result) => IsType<PageConversionController.StatusDto>(IsType<OkObjectResult>(result).Value);
    protected PageConversionHistory History(int fileId) { using var db = _world.Db.NewContext(); return db.PageConversionHistory.AsNoTracking().Where(h => h.ChapterFileId == fileId).OrderBy(h => h.Id).Last(); }
    protected (PageConversionUndoService Undo, KavitaScanService Kavita, PageConversionWorker Worker) Undo(MakiDbContext db, Func<string, string, bool>? move = null) {
        var kavita = new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), _world.Settings, _world.Db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);
        var worker = new PageConversionWorker(_world.Db.ScopeFactory(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance) { DelayBetweenFiles = TimeSpan.Zero };
        return (new PageConversionUndoService(db, _world.Archives, kavita, worker, new PageConversionPlanService(db), Loc, NullLogger<PageConversionUndoService>.Instance) { MoveFile = move }, kavita, worker);
    }
    protected void Stamp(int fileId, string? checkedWith, string? originalFormat = null) { using var db = _world.Db.NewContext(); var file = db.ChapterFiles.Single(f => f.Id == fileId); file.ConversionCheckedAtUtc = DateTime.UtcNow; file.CheckedWith = checkedWith; file.OriginalImageFormat = originalFormat; db.SaveChanges(); }
    protected (int ChapterId, int FileId, string Path) QueuedChapter(decimal number, bool torrent = false) {
        var (chapterId, fileId, path) = JpegChapter(number);
        using var db = _world.Db.NewContext();
        var file = db.ChapterFiles.Single(f => f.Id == fileId);
        file.ConversionQueuedAtUtc = DateTime.UtcNow;
        if (torrent) { file.SourceChapterId = null; }
        db.SaveChanges();
        return (chapterId, fileId, path);
    }
    protected SeriesController SeriesController(MakiDbContext db) => new(Loc, db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new SourceAvailability(_world.Settings, new SourceRegistry([])), null!, null!, null!, null!, NullLogger<SeriesController>.Instance);
}
public sealed class PageConversionTests : PageConversionTestBase {
    [Fact] public async Task A_file_whose_encode_the_process_died_in_twice_is_skipped_and_reported() {
        var (_, fileId, path) = JpegChapter(1, pages: 2);
        var hash = Hash(path);
        await _world.Settings.SetAsync(SettingKeys.PageConversionEncoding, $"{fileId}:{PageConversionService.MaxInterruptedEncodes}");
        var encoded = false;
        FileConversion result;
        using (var db = _world.Db.NewContext()) {
            result = await Service(db, converter: (_, _, _, _) => { encoded = true; throw new InvalidOperationException("not reached"); }).ConvertAsync(fileId, Webp, default);
        }
        Equal(FileConversionStatus.Unchanged, result.Status);
        False(encoded);
        Equal(hash, Hash(path));
        Equal(PlanAction.HardSkipName, Row(fileId).CheckedWith);
        Null(await _world.Settings.GetAsync(SettingKeys.PageConversionEncoding));
        Equal("inbox.conversion.interrupted", Single(_world.Inbox.Raised).Message.Key);
    }
    [Fact] public async Task A_file_is_marked_while_it_encodes_and_one_interruption_is_retried() {
        var (_, fileId, _) = JpegChapter(1, pages: 2);
        await _world.Settings.SetAsync(SettingKeys.PageConversionEncoding, $"{fileId}:1");
        string? during = null;
        FileConversion result;
        using (var db = _world.Db.NewContext()) {
            result = await Service(db, converter: async (source, target, settings, ct) => { during = await _world.Settings.GetAsync(SettingKeys.PageConversionEncoding, ct); return await ArchivePageConverter.ConvertAsync(source, target, settings, null, ct); }).ConvertAsync(fileId, Webp, default);
        }
        Equal(FileConversionStatus.Converted, result.Status);
        Equal($"{fileId}:2", during);
        Null(await _world.Settings.GetAsync(SettingKeys.PageConversionEncoding));
    }
    [Fact] public async Task A_library_file_is_converted_in_place_and_its_original_waits_in_the_upgrade_trash() {
        var (_, fileId, path) = JpegChapter(1, pages: 3);
        var before = Row(fileId);
        var originalHash = Hash(path);
        var result = await ConvertAsync(fileId);
        Equal(FileConversionStatus.Converted, result.Status);
        var after = Row(fileId);
        Equal(new FileInfo(path).Length, after.Size);
        True(after.Size < before.Size);
        Equal(before.Size - after.Size, after.ConversionSavedBytes);
        Equal(before.Size, after.QualitySize);
        Equal(("jpg", "webp"), (after.OriginalImageFormat, after.ImageFormat));
        Equal("jpg", after.QualityImageFormat);
        NotNull(after.ConversionCheckedAtUtc);
        using (var zip = ZipFile.OpenRead(path)) { Equal(["ComicInfo.xml", "001.webp", "002.webp", "003.webp"], zip.Entries.Select(e => e.FullName)); }
        var trashed = Single(TrashedOriginals());
        StartsWith($"{PageConversionService.TrashPrefix}{fileId}-", GetFileName(trashed));
        Equal(originalHash, Hash(trashed));
        Equal(1, HardLinkCount(path));
        Equal(FileConversionStatus.Unchanged, (await ConvertAsync(fileId)).Status);
        Single(TrashedOriginals());
    }
    [Fact] public async Task A_converted_file_scores_exactly_as_it_did_before() {
        var (_, fileId, _) = JpegChapter(1);
        _world.Db.Do(db =>
{
var profile = db.UpgradeProfiles.Single(); profile.CompressionWeight = 20; profile.ResolutionWeight = 10;
});
        async Task<int> ScoreAsync() { using var db = _world.Db.NewContext(); var evaluator = await new UpgradeEvaluationService(db, TestQuality.Create(_world.Registry)).ForSeriesAsync(_world.SeriesId, default); return evaluator!.Evaluate(db.ChapterFiles.Single(f => f.Id == fileId), "en")!.Value.Score.Score; }
        var before = await ScoreAsync();
        Equal(FileConversionStatus.Converted, (await ConvertAsync(fileId)).Status);
        Equal(before, await ScoreAsync());
        var row = Row(fileId);
        var snapshot = UpgradeEvaluator.Snapshot(row, 0);
        Equal(("jpg", row.QualitySize), (snapshot.ImageFormat, snapshot.SizeBytes));
        Equal(("webp", row.ConversionSavedBytes), (snapshot.StoredImageFormat, snapshot.ConversionSavedBytes));
    }
    [Fact] public void A_revert_puts_a_converted_files_record_back_with_its_bytes() {
        var snapshot = new QualitySnapshot { ImageFormat = "jpg", SizeBytes = 900, StoredImageFormat = "webp", ConversionSavedBytes = 400 };
        var file = new ChapterFile { ImageFormat = "png", OriginalImageFormat = "png", ConversionSavedBytes = 7 };
        snapshot.RestoreFormatOnto(file, DateTime.UtcNow);
        Equal(("webp", "jpg", 400L), (file.ImageFormat, file.OriginalImageFormat, file.ConversionSavedBytes));
        NotNull(file.ConversionCheckedAtUtc);
        new QualitySnapshot { ImageFormat = "png", SizeBytes = 900 }.RestoreFormatOnto(file, DateTime.UtcNow);
        Equal(("png", null, 0L), (file.ImageFormat, file.OriginalImageFormat, file.ConversionSavedBytes));
        Null(file.ConversionCheckedAtUtc);
    }
    [Fact] public async Task A_file_shared_with_a_torrent_clients_copy_is_left_alone() {
        var (_, fileId, path) = JpegChapter(1);
        True(FileLinker.TryHardlink(path, Combine(_world.Root, "seeding.cbz")), "this filesystem cannot hardlink");
        var hash = Hash(path);
        var result = await ConvertAsync(fileId);
        Equal(FileConversionStatus.Hardlinked, result.Status);
        Equal(hash, Hash(path));
        Null(Row(fileId).OriginalImageFormat);
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        Empty(TrashedOriginals());
    }
    [Fact] public async Task A_file_that_would_not_shrink_is_marked_checked_and_left_untouched() {
        var (_, fileId, path) = JpegChapter(1, quality: 35);
        var hash = Hash(path);
        using (var db = _world.Db.NewContext()) { var result = await Service(db).ConvertAsync(fileId, new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false), default); Equal((FileConversionStatus.Unchanged, ArchiveConversionOutcome.NotSmaller), (result.Status, result.Outcome)); }
        Equal(hash, Hash(path));
        NotNull(Row(fileId).ConversionCheckedAtUtc);
        Equal(0, Row(fileId).ConversionSavedBytes);
        Empty(TrashedOriginals());
    }
    [Fact] public async Task A_pass_drops_what_it_read_from_the_page_cache_and_the_queue_keeps_a_fresh_download() {
        var (_, converted, convertedPath) = JpegChapter(1);
        var (_, kept, keptPath) = JpegChapter(2, quality: 35);
        var (_, queued, _) = QueuedChapter(3);
        var high = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false);
        var dropped = new List<string>();
        using (var db = _world.Db.NewContext()) { Equal(FileConversionStatus.Converted, (await Service(db, dropped: dropped).ConvertAsync(converted, Webp, default)).Status); }
        using (var db = _world.Db.NewContext()) { Equal(FileConversionStatus.Unchanged, (await Service(db, dropped: dropped).ConvertAsync(kept, high, default)).Status); }
        using (var db = _world.Db.NewContext()) { Equal(FileConversionStatus.Converted, (await Service(db, dropped: dropped).ConvertAsync(queued, PageConversionPlan.For(Webp), new PageConversionPassCache(), default, queued: true)).Status); }
        var trashed = GetFullPath(Single(TrashedOriginals()));
        Equal([trashed, GetFullPath(convertedPath), GetFullPath(keptPath)], dropped);
    }
    [Fact] public async Task A_series_with_a_download_in_flight_is_passed_over_for_now() {
        var (chapterId, fileId, path) = JpegChapter(1);
        _world.Db.Do(db =>
{
db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = chapterId, Status = QueueStatus.Downloading, QueuedAt = DateTime.UtcNow, SourceMappingId = _world.AggMappingId });
});
        var hash = Hash(path);
        Equal(FileConversionStatus.Busy, (await ConvertAsync(fileId)).Status);
        Equal(hash, Hash(path));
        Null(Row(fileId).ConversionCheckedAtUtc);
    }
    [Fact] public async Task A_new_download_is_placed_as_downloaded_and_the_queue_converts_it_without_keeping_the_original() {
        EnableConversion();
        Directory.CreateDirectory(_world.Library);
        var (chapterId, _) = _world.Chapter(1, withFile: false);
        var jpegs = Enumerable.Range(0, 3).Select(i => ScanJpeg(320, 480, i)).ToList();
        _world.OfficialPages = c => new ChapterPages([.. jpegs.Select((bytes, i) => new PageRequest($"https://official.test/{c.SourceChapterId}/{i}.jpg", Data: bytes))]);
        int itemId;
        using (var db = _world.Db.NewContext()) {
            var item = new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = chapterId, SourceMappingId = _world.OfficialMappingId, SourceChapterId = "o1", QueuedAt = DateTime.UtcNow, Origin = DownloadOrigin.Manual };
            db.DownloadQueue.Add(item);
            db.SaveChanges();
            itemId = item.Id;
        }
        await _world.ProcessAsync(itemId);
        int fileId;
        using (var placed = _world.Db.NewContext()) {
            Equal(QueueStatus.Completed, placed.DownloadQueue.Single(q => q.Id == itemId).Status);
            var file = placed.Chapters.Include(c => c.ChapterFile).Single(c => c.Id == chapterId).ChapterFile!;
            fileId = file.Id;
            Equal(("jpg", (string?)null), (file.ImageFormat, file.OriginalImageFormat));
            NotNull(file.ConversionQueuedAtUtc);
            Null(file.ConversionCheckedAtUtc);
            Equal(1, await PageConversionWorker.QueuedQuery(placed).CountAsync());
            Equal(0, await PageConversionWorker.PendingQuery(placed).CountAsync());
        }
        Equal(1, await QueueWorker().RunQueueAsync(default));
        using var check = _world.Db.NewContext();
        var converted = check.ChapterFiles.Single(f => f.Id == fileId);
        Equal(("jpg", "webp"), (converted.OriginalImageFormat, converted.ImageFormat));
        Equal("webp:high", converted.CheckedWith);
        Null(converted.ConversionQueuedAtUtc);
        True(converted.ConversionSavedBytes > 0);
        Equal(new FileInfo(Combine(_world.Library, converted.RelativePath)).Length, converted.Size);
        var sample = check.SourceQualitySamples.Single(s => s.ChapterId == chapterId);
        Equal(("jpg", converted.QualitySize), (sample.ImageFormat, sample.SizeBytes));
        Empty(TrashedOriginals());
        Empty(check.PageConversionHistory);
    }
    [Fact] public async Task An_upgrade_is_placed_as_downloaded_and_queued_for_conversion() {
        EnableConversion();
        var (chapterId, fileId) = _world.Chapter(1, onDisk: true);
        var jpegs = Enumerable.Range(0, 20).Select(i => ScanJpeg(1200, 1500, i % 2, quality: 92)).ToList();
        _world.OfficialPages = c => new ChapterPages([.. jpegs.Select((bytes, i) => new PageRequest($"https://official.test/{c.SourceChapterId}/{i}.jpg", Data: bytes))]);
        var itemId = _world.QueueUpgrade(chapterId, fileId!.Value);
        await _world.ProcessAsync(itemId);
        using (var placed = _world.Db.NewContext()) {
            Equal(QueueStatus.Completed, placed.DownloadQueue.Single(q => q.Id == itemId).Status);
            var file = placed.ChapterFiles.Single(f => f.Id == fileId);
            Equal("jpg", file.ImageFormat);
            NotNull(file.ConversionQueuedAtUtc);
            var after = QualitySnapshot.Parse(placed.UpgradeHistory.Single().AfterJson)!;
            Equal(("jpg", file.Size), (after.ImageFormat, after.SizeBytes));
        }
        await QueueWorker().RunQueueAsync(default);
        var row = Row(fileId.Value);
        Equal(("jpg", "webp"), (row.OriginalImageFormat, row.ImageFormat));
        using var zip = ZipFile.OpenRead(Combine(_world.Library, row.RelativePath));
        All(Maki.Core.Reading.CbzReader.PageNames(zip), n => EndsWith(".webp", n));
    }
    [Fact] public async Task The_pages_the_probe_converted_go_into_the_converted_archive() {
        var (_, fileId, path) = JpegChapter(1, pages: 3);
        var carried = new List<IReadOnlyList<ProbedPage>?>();
        using var db = _world.Db.NewContext();
        var result = await Service(db, carried: carried).ConvertAsync(fileId, Webp, default);
        Equal(FileConversionStatus.Converted, result.Status);
        var probed = Single(Single(carried)!);
        Equal("002.jpg", probed.Name);
        using var zip = ZipFile.OpenRead(path);
        await using var stream = zip.GetEntry("002.webp")!.Open();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Equal(probed.Page.Bytes, copy.ToArray());
    }
    [Fact] public async Task The_queue_rests_only_after_a_file_it_encoded() {
        EnableConversion();
        foreach (var number in new[] { 1m, 2m, 3m }) {
            _world.Chapter(number, f => { f.ImageFormat = "webp"; f.ConversionQueuedAtUtc = DateTime.UtcNow; }, onDisk: true, pages: 2);
        }
        var worker = QueueWorker();
        worker.DelayBetweenFiles = Secs(30);
        using var timeout = new CancellationTokenSource(Secs(20));
        Equal(3, await worker.RunQueueAsync(timeout.Token));
        True(PageConversionWorker.Encoded(new FileConversion(FileConversionStatus.Converted, 10)));
        True(PageConversionWorker.Encoded(new FileConversion(FileConversionStatus.Unchanged, Outcome: ArchiveConversionOutcome.NotSmaller)));
        False(PageConversionWorker.Encoded(new FileConversion(FileConversionStatus.Unchanged)));
        False(PageConversionWorker.Encoded(new FileConversion(FileConversionStatus.Hardlinked)));
        False(PageConversionWorker.Encoded(new FileConversion(FileConversionStatus.Busy)));
    }
    [Fact] public async Task The_queue_runs_without_a_pass_and_leaves_the_rest_of_the_library_to_one() {
        EnableConversion();
        var (_, queued, _) = QueuedChapter(1);
        var (_, library, _) = JpegChapter(2);
        var worker = QueueWorker();
        Equal(PageConversionPassState.Idle, await worker.StateAsync(default));
        Equal(1, await worker.RunQueueAsync(default));
        Equal("webp", Row(queued).ImageFormat);
        Null(Row(library).ConversionCheckedAtUtc);
        using var db = _world.Db.NewContext();
        Equal([library], await PageConversionWorker.PendingQuery(db).Select(f => f.Id).ToListAsync());
    }
    [Fact] public async Task The_queue_waits_while_conversion_is_off_and_keeps_the_files_queued() { var (_, fileId, _) = QueuedChapter(1); Equal(0, await QueueWorker().RunQueueAsync(default)); NotNull(Row(fileId).ConversionQueuedAtUtc); Null(Row(fileId).ConversionCheckedAtUtc); }
    [Fact] public async Task A_queued_torrent_import_keeps_its_original_in_the_trash() {
        EnableConversion();
        var (_, fileId, path) = QueuedChapter(1, torrent: true);
        var hash = Hash(path);
        await QueueWorker().RunQueueAsync(default);
        Equal("webp", Row(fileId).ImageFormat);
        Equal(hash, Hash(Single(TrashedOriginals())));
        using var db = _world.Db.NewContext();
        Equal(fileId, db.PageConversionHistory.Single().ChapterFileId);
    }
    private sealed class ManualClock : TimeProvider {
        public long Ticks { get; set; } = TimeSpan.TicksPerDay;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }
    [Fact] public async Task A_queued_file_being_read_waits_until_the_reader_has_been_quiet() {
        EnableConversion();
        var (_, fileId, path) = QueuedChapter(1);
        var clock = new ManualClock();
        var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance, clock);
        await using (await archives.OpenPageAsync(path, "001.jpg", default)) {
        }
        var worker = QueueWorker(db => Service(db, archives: archives));
        Equal(0, await worker.RunQueueAsync(default));
        Equal("jpg", Row(fileId).ImageFormat);
        NotNull(Row(fileId).ConversionQueuedAtUtc);
        clock.Ticks += PageConversionService.ReadingQuiet.Ticks + TimeSpan.TicksPerSecond;
        Equal(1, await worker.RunQueueAsync(default));
        Equal("webp", Row(fileId).ImageFormat);
    }
    [Fact] public async Task The_idle_worker_sleeps_until_the_next_queued_retry_or_the_fallback() {
        EnableConversion();
        var worker = QueueWorker();
        Equal(PageConversionWorker.IdleFallback, worker.IdleWait(DateTime.UtcNow));
        var (ownChapter, _, _) = QueuedChapter(1);
        Downloading(ownChapter);
        worker.BusyRetry = Mins(2);
        var before = DateTime.UtcNow;
        Equal(0, await worker.RunQueueAsync(default));
        var after = DateTime.UtcNow;
        InRange(worker.IdleWait(after), Mins(2) - (after - before) - Secs(1), Mins(2));
        Equal(0, await worker.RunQueueAsync(default));
        Equal(TimeSpan.Zero, worker.IdleWait(DateTime.UtcNow + Mins(3)));
    }
    [Fact] public async Task A_queued_file_waits_only_for_a_download_of_its_own_chapters() {
        EnableConversion();
        var (_, queued, _) = QueuedChapter(1);
        var (otherChapter, _) = _world.Chapter(2, withFile: false);
        Downloading(otherChapter);
        Equal(1, await QueueWorker().RunQueueAsync(default));
        Equal("webp", Row(queued).ImageFormat);
        var (ownChapter, blocked, _) = QueuedChapter(3);
        Downloading(ownChapter);
        Equal(0, await QueueWorker().RunQueueAsync(default));
        NotNull(Row(blocked).ConversionQueuedAtUtc);
    }
    private void Downloading(int chapterId) {
        using var db = _world.Db.NewContext();
        db.DownloadQueue.Add(new DownloadQueueItem { SeriesId = _world.SeriesId, ChapterId = chapterId, Status = QueueStatus.Downloading, QueuedAt = DateTime.UtcNow, SourceMappingId = _world.AggMappingId });
        db.SaveChanges();
    }
    [Fact] public async Task A_queued_file_that_keeps_failing_is_left_for_the_pass() {
        EnableConversion();
        var (_, fileId, _) = QueuedChapter(1);
        var worker = QueueWorker(db => Service(db, converter: (_, _, _, _) => throw new IOException("the share went away")));
        for (var attempt = 1; attempt < PageConversionWorker.MaxQueueAttempts; attempt++) { Equal(0, await worker.RunQueueAsync(default)); NotNull(Row(fileId).ConversionQueuedAtUtc); }
        Equal(1, await worker.RunQueueAsync(default));
        Null(Row(fileId).ConversionQueuedAtUtc);
        using var db = _world.Db.NewContext();
        Equal([fileId], await PageConversionWorker.PendingQuery(db).Select(f => f.Id).ToListAsync());
    }
    [Fact] public async Task The_library_pass_converts_what_is_pending_and_records_its_totals() {
        EnableConversion();
        var (_, convertible, _) = JpegChapter(1);
        var (_, stubborn, _) = JpegChapter(2, quality: 35);
        var settings = new SettingsService(_world.Db.ScopeFactory());
        var services = new ServiceCollection();
        services.AddScoped(_ => _world.Db.NewContext());
        services.AddScoped(sp => Service(sp.GetRequiredService<MakiDbContext>()));
        var worker = new PageConversionWorker(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), settings, NullLogger<PageConversionWorker>.Instance) { DelayBetweenFiles = TimeSpan.Zero };
        await worker.StartPassAsync(default);
        await worker.RunPassAsync(default);
        NotNull(Row(convertible).OriginalImageFormat);
        NotNull(Row(stubborn).ConversionCheckedAtUtc);
        var snapshot = await worker.SnapshotAsync(default);
        Equal(PageConversionPassState.Idle, snapshot.State);
        NotNull(snapshot.Pass!.FinishedAtUtc);
        True(snapshot.Pass.Converted >= 1);
        True(snapshot.Pass.SavedBytes > 0);
        using var db = _world.Db.NewContext();
        Equal(0, await PageConversionWorker.PendingQuery(db).CountAsync());
    }
    [Fact] public async Task A_paused_pass_stops_before_the_next_file() {
        EnableConversion();
        var (_, fileId, _) = JpegChapter(1);
        var settings = new SettingsService(_world.Db.ScopeFactory());
        var worker = new PageConversionWorker(_world.Db.ScopeFactory(), settings, NullLogger<PageConversionWorker>.Instance) { DelayBetweenFiles = TimeSpan.Zero };
        await worker.StartPassAsync(default);
        await worker.PauseAsync(default);
        await worker.RunPassAsync(default);
        Null(Row(fileId).ConversionCheckedAtUtc);
        Equal(PageConversionPassState.Paused, (await worker.SnapshotAsync(default)).State);
    }
    [Fact] public async Task Changing_the_format_puts_files_left_as_they_were_back_in_line_but_not_converted_ones() {
        var (_, converted, _) = JpegChapter(1);
        var (_, untouched, _) = JpegChapter(2);
        _world.Db.Do(db =>
{
var now = DateTime.UtcNow; var a = db.ChapterFiles.Single(f => f.Id == converted); (a.ConversionCheckedAtUtc, a.OriginalImageFormat, a.ConversionSavedBytes) = (now, "jpg", 10); db.ChapterFiles.Single(f => f.Id == untouched).ConversionCheckedAtUtc = now;
});
        using (var db = _world.Db.NewContext()) {
            var result = await Controller(db).Save(new PageConversionController.SettingsDto("avif", "high", false), default);
            var status = IsType<PageConversionController.StatusDto>(IsType<OkObjectResult>(result).Value);
            Equal(new PageConversionController.SettingsDto("avif", "high", false), status.Settings);
            Equal(1, status.Library.ConvertedFiles);
        }
        NotNull(Row(converted).ConversionCheckedAtUtc);
        Null(Row(untouched).ConversionCheckedAtUtc);
    }
}
public sealed class PageConversionSwapTests : PageConversionTestBase {
    [Fact] public async Task Bad_settings_and_a_pass_with_conversion_off_are_refused() {
        using var db = _world.Db.NewContext();
        var controller = Controller(db);
        BadReq(await controller.Save(new PageConversionController.SettingsDto("heic", "high", false), default));
        BadReq(await controller.Save(new PageConversionController.SettingsDto("webp", "best", false), default));
        BadReq(await controller.Save(new PageConversionController.SettingsDto("webp", null!, false), default));
        IsType<ConflictObjectResult>(await controller.Start(default));
    }
    [Fact] public async Task The_parallel_limit_round_trips_and_reaches_the_gate_at_once() {
        using var db = _world.Db.NewContext();
        var controller = Controller(db);
        try {
            var saved = Saved(await controller.SaveParallel(new PageConversionController.ParallelRequest(1), default));
            Equal(new PageConversionController.ParallelDto(1, ImageWorkGate.Parallelism, ImageWorkGate.MaxConversionLimit), saved.Parallel);
            Equal(1, ImageWorkGate.ConversionLimit);
            BadReq(await controller.SaveParallel(new PageConversionController.ParallelRequest(0), default));
            BadReq(await controller.SaveParallel(new PageConversionController.ParallelRequest(ImageWorkGate.MaxConversionLimit + 1), default));
            Equal(1, Saved(await controller.Status(default)).Parallel.Limit);
            saved = Saved(await controller.SaveParallel(new PageConversionController.ParallelRequest(null), default));
            Null(saved.Parallel.Limit);
            Equal(ImageWorkGate.Parallelism, ImageWorkGate.ConversionLimit);
        } finally { ImageWorkGate.SetConversionLimit(null); }
    }
    [Fact] public async Task Settings_read_as_off_at_high_until_saved_and_round_trip_their_stop() {
        using var db = _world.Db.NewContext();
        var controller = Controller(db);
        var initial = IsType<PageConversionController.StatusDto>(IsType<OkObjectResult>(await controller.Status(default)).Value);
        Equal(new PageConversionController.SettingsDto(null, "high", false), initial.Settings);
        var saved = Saved(await controller.Save(new PageConversionController.SettingsDto("webp", "compact", true), default));
        Equal(new PageConversionController.SettingsDto("webp", "compact", true), saved.Settings);
        Equal(new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.Compact, true), await PageConversionOptions.LoadAsync(db, default));
        var off = Saved(await controller.Save(new PageConversionController.SettingsDto(null, "balanced", false), default));
        Equal(new PageConversionController.SettingsDto(null, "balanced", false), off.Settings);
        Null(await PageConversionOptions.LoadAsync(db, default));
        Null(await _world.Db.NewContext().AppConfig.SingleOrDefaultAsync(c => c.Key == SettingKeys.PageConversionPngLossless));
    }
    [Fact] public async Task A_new_stop_puts_unconverted_files_back_in_line_and_the_same_settings_do_not() {
        var (_, untouched, _) = JpegChapter(1);
        void Check() { using var db = _world.Db.NewContext(); db.ChapterFiles.Single(f => f.Id == untouched).ConversionCheckedAtUtc = DateTime.UtcNow; db.SaveChanges(); }
        using (var db = _world.Db.NewContext()) { await Controller(db).Save(new PageConversionController.SettingsDto("webp", "high", false), default); }
        Check();
        using (var db = _world.Db.NewContext()) { await Controller(db).Save(new PageConversionController.SettingsDto("webp", "high", false), default); }
        NotNull(Row(untouched).ConversionCheckedAtUtc);
        using (var db = _world.Db.NewContext()) { await Controller(db).Save(new PageConversionController.SettingsDto("webp", "balanced", false), default); }
        Null(Row(untouched).ConversionCheckedAtUtc);
        Check();
        using (var db = _world.Db.NewContext()) { await Controller(db).Save(new PageConversionController.SettingsDto("webp", "balanced", true), default); }
        Null(Row(untouched).ConversionCheckedAtUtc);
    }
    [Fact] public async Task New_bytes_from_an_upgrade_forget_the_old_conversion() {
        var (chapterId, fileId, _) = JpegChapter(1);
        Equal(FileConversionStatus.Converted, (await ConvertAsync(fileId)).Status);
        var png = TestQuality.Png(1500, 2250);
        var pngs = Enumerable.Repeat(png, 20).ToList();
        _world.OfficialPages = c => new ChapterPages([.. pngs.Select((bytes, i) => new PageRequest($"https://official.test/{c.SourceChapterId}/{i}.png", Data: bytes))]);
        _world.Db.Do(db => db.ChapterFiles.Single(f => f.Id == fileId).PageCount = 20);
        await _world.ProcessAsync(_world.QueueUpgrade(chapterId, fileId));
        var row = Row(fileId);
        Equal(UpgradeWorld.Official, row.SourceName);
        Equal((null, 0L, (DateTime?)null), (row.OriginalImageFormat, row.ConversionSavedBytes, row.ConversionCheckedAtUtc));
        var before = QualitySnapshot.Parse(Single(_world.Db.NewContext().UpgradeHistory.ToList()).BeforeJson)!;
        Equal(("jpg", "webp"), (before.ImageFormat, before.StoredImageFormat));
    }
    [Fact] public async Task Without_hardlinks_the_original_is_copied_into_the_trash_and_the_copy_renamed_over_it() {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        using (var db = _world.Db.NewContext()) { var result = await Service(db, hardlink: (_, _) => false).ConvertAsync(fileId, Webp, default); Equal(FileConversionStatus.Converted, result.Status); }
        Equal(originalHash, Hash(Single(TrashedOriginals())));
        Equal(new FileInfo(path).Length, Row(fileId).Size);
        using (var zip = ZipFile.OpenRead(path)) { All(Maki.Core.Reading.CbzReader.PageNames(zip), n => EndsWith(".webp", n)); }
        Empty(TmpFiles());
    }
    private string TmpFolder => Combine(_world.Library, ".maki", "tmp");
    [Fact] public async Task The_hardlink_probe_links_a_scratch_file_and_never_the_library_file() {
        var (_, fileId, path) = JpegChapter(1);
        var links = new List<(string Source, string Target)>();
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, hardlink: (source, target) => { links.Add((source, target)); return FileLinker.TryHardlink(source, target); });
            Equal(FileConversionStatus.Converted, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        var probe = links[0];
        StartsWith(TmpFolder, probe.Source);
        NotEqual(path, probe.Source);
        All(links.Where(l => l.Source == path), l => StartsWith(UpgradeTrash.SeriesFolder(_world.Library, _world.SeriesId), l.Target));
        Empty(TmpFiles());
    }
    private static bool LinkThatTakesTheSourceWithIt(List<string> sources, string source, string target) { sources.Add(source); File.Move(source, target); return true; }
    [Fact] public async Task Hardlinks_that_break_on_delete_send_the_original_to_the_trash_as_a_copy() {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        var sources = new List<string>();
        using (var db = _world.Db.NewContext()) { var service = Service(db, hardlink: (source, target) => LinkThatTakesTheSourceWithIt(sources, source, target)); Equal(FileConversionStatus.Converted, (await service.ConvertAsync(fileId, Webp, default)).Status); }
        StartsWith(TmpFolder, Single(sources));
        Equal(originalHash, Hash(Single(TrashedOriginals())));
        Equal("webp", Row(fileId).ImageFormat);
        Empty(TmpFiles());
    }
    [Fact] public async Task Hardlinks_that_break_on_delete_still_need_room_for_the_trash_copy() {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        var sources = new List<string>();
        var encoded = false;
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, hardlink: (source, target) => LinkThatTakesTheSourceWithIt(sources, source, target), freeSpace: _ => 1024, copiesSource: false, converter: (source, target, settings, ct) => { encoded = true; return ArchivePageConverter.ConvertAsync(source, target, settings, ct); });
            Equal(FileConversionStatus.Failed, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        False(encoded);
        DoesNotContain(path, sources);
        Equal(originalHash, Hash(path));
        Empty(TrashedOriginals());
        Empty(TmpFiles());
    }
    [Fact] public async Task A_pass_probes_each_root_folder_once() {
        var first = JpegChapter(1);
        var second = JpegChapter(2);
        var probes = 0;
        var cache = new PageConversionPassCache();
        foreach (var fileId in new[] { first.FileId, second.FileId }) {
            using var db = _world.Db.NewContext();
            var service = Service(db, hardlink: (source, target) => { if (source.StartsWith(TmpFolder, Ordinal)) { probes++; } return FileLinker.TryHardlink(source, target); });
            Equal(FileConversionStatus.Converted, (await service.ConvertAsync(fileId, Webp, cache, default)).Status);
        }
        Equal(1, probes);
        Single(cache.Hardlinks);
    }
    [WindowsFact]
    public async Task The_windows_source_copy_is_stamped_fresh_so_the_tmp_sweep_leaves_it() {
        var (_, fileId, path) = JpegChapter(1);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        DateTime? copyWritten = null;
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, converter: (source, target, settings, ct) => { NotEqual(path, source); copyWritten = File.GetLastWriteTimeUtc(source); return ArchivePageConverter.ConvertAsync(source, target, settings, ct); });
            Equal(FileConversionStatus.Converted, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        True(copyWritten > DateTime.UtcNow.AddHours(-1));
    }
    [Theory] [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Without_room_for_a_second_copy_the_file_is_skipped_before_it_is_copied_or_encoded(bool hardlinks, bool copiesSource) {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        var encoded = false;
        var converts = hardlinks && !copiesSource;
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, hardlink: hardlinks ? null : (_, _) => false, freeSpace: _ => 1024, copiesSource: copiesSource, converter: (source, target, settings, ct) => { encoded = true; return ArchivePageConverter.ConvertAsync(source, target, settings, ct); });
            var result = await service.ConvertAsync(fileId, Webp, default);
            Equal(converts ? FileConversionStatus.Converted : FileConversionStatus.Failed, result.Status);
        }
        Equal(converts, encoded);
        Equal(converts, originalHash != Hash(path));
        Equal(converts, TrashedOriginals().Length == 1);
        Equal(converts, Row(fileId).ConversionCheckedAtUtc is not null);
        Empty(TmpFiles());
    }
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task A_rename_that_fails_leaves_the_original_in_place_and_nothing_in_the_trash(bool hardlinks) {
        var (_, fileId, path) = JpegChapter(1);
        var before = Row(fileId);
        var originalHash = Hash(path);
        using (var db = _world.Db.NewContext()) { var service = Service(db, hardlink: hardlinks ? null : (_, _) => false, moveOver: (_, _) => throw new IOException("the share went away")); Equal(FileConversionStatus.Failed, (await service.ConvertAsync(fileId, Webp, default)).Status); }
        Equal(originalHash, Hash(path));
        Empty(TrashedOriginals());
        var after = Row(fileId);
        Equal((before.Size, before.ImageFormat), (after.Size, after.ImageFormat));
        Null(after.ConversionCheckedAtUtc);
        Empty(TmpFiles());
    }
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task A_converted_copy_that_vanished_mid_rename_is_not_taken_for_a_landed_swap(bool hardlinks) {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, hardlink: hardlinks ? null : (_, _) => false, moveOver: (from, _) => { File.Delete(from); throw new FileNotFoundException("quarantined", from); });
            Equal(FileConversionStatus.Failed, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        Equal(originalHash, Hash(path));
        Empty(TrashedOriginals());
        Null(Row(fileId).ConversionCheckedAtUtc);
        using var check = _world.Db.NewContext();
        Empty(check.PageConversionHistory);
    }
    [Fact] public async Task A_queued_download_whose_converted_copy_vanished_is_not_recorded_as_converted() {
        var (_, fileId, path) = JpegChapter(1);
        _world.Db.Do(db =>
{
db.ChapterFiles.Single(f => f.Id == fileId).SourceChapterId = "s1";
});
        var originalHash = Hash(path);
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, moveOver: (from, _) => { File.Delete(from); throw new FileNotFoundException("quarantined", from); });
            Equal(FileConversionStatus.Failed, (await service.ConvertAsync(fileId, PageConversionPlan.For(Webp), new PageConversionPassCache(), default, queued: true)).Status);
        }
        Equal(originalHash, Hash(path));
        Null(Row(fileId).ConversionCheckedAtUtc);
    }
    [Fact] public async Task A_rename_that_changed_the_library_file_puts_the_original_back_from_the_trash() {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, hardlink: (_, _) => false, moveOver: (from, to) => { if (from == Combine(_world.Library, ".maki", "tmp", $"{PageConversionService.TrashPrefix}{fileId}.cbz")) { File.WriteAllBytes(to, [0x50, 0x4B]); throw new IOException("no space left on device"); } UpgradeTrash.ReplaceFile(from, to); });
            Equal(FileConversionStatus.Failed, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        Equal(originalHash, Hash(path));
        Empty(TrashedOriginals());
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task An_original_that_cannot_be_put_back_marks_the_file_and_tells_an_admin(bool trashGone) {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        var converted = Combine(_world.Library, ".maki", "tmp", $"{PageConversionService.TrashPrefix}{fileId}.cbz");
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, hardlink: (_, _) => false, moveOver: (from, to) => { if (from == converted) { File.WriteAllBytes(to, [0x50, 0x4B]); if (trashGone) { File.Delete(TrashedOriginals().Single()); } } throw new IOException("the share went away"); });
            Equal(FileConversionStatus.Failed, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        var row = Row(fileId);
        Equal(PlanAction.HardSkipName, row.CheckedWith);
        NotNull(row.ConversionCheckedAtUtc);
        var raised = Single(_world.Inbox.Raised);
        Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
        Equal(InboxAudience.Admins, raised.Audience);
        if (trashGone) { Equal("inbox.conversion.restoreFailedGone", raised.Message.Key); False(raised.Message.Params!.ContainsKey("trashPath")); Empty(TrashedOriginals()); }
        else { Equal("inbox.conversion.restoreFailed", raised.Message.Key); var trashed = Single(TrashedOriginals()); Equal(originalHash, Hash(trashed)); True(File.GetLastWriteTimeUtc(trashed) > DateTime.UtcNow.AddMinutes(-5)); }
        using var check = _world.Db.NewContext();
        Empty(check.PageConversionHistory);
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task Rows_that_did_not_commit_put_the_original_back_from_the_trash(bool backFails) {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        var converted = Combine(_world.Library, ".maki", "tmp", $"{PageConversionService.TrashPrefix}{fileId}.cbz");
        using (var db = new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>(_world.Db.Options).AddInterceptors(new FailingSave(fileId)).Options)) {
            var service = Service(db, hardlink: (_, _) => false, moveOver: (from, to) => { if (from != converted && backFails) { throw new IOException("the share went away"); } UpgradeTrash.ReplaceFile(from, to); });
            await ThrowsAsync<DbUpdateException>(() => service.ConvertAsync(fileId, Webp, default));
        }
        var row = Row(fileId);
        if (backFails) {
            Equal(PlanAction.HardSkipName, row.CheckedWith);
            var raised = Single(_world.Inbox.Raised);
            Equal(InboxEventType.UpgradeRestoreFailed, raised.Type);
            Equal("inbox.conversion.restoreFailed", raised.Message.Key);
            var trashed = Single(TrashedOriginals());
            Equal(originalHash, Hash(trashed));
            True(File.GetLastWriteTimeUtc(trashed) > DateTime.UtcNow.AddMinutes(-5));
        } else { Equal(originalHash, Hash(path)); Null(row.ConversionCheckedAtUtc); Empty(_world.Inbox.Raised); Empty(TrashedOriginals()); }
    }
    [Fact] public async Task The_trash_purge_running_mid_swap_keeps_the_original_no_row_names_yet() {
        var (_, fileId, path) = JpegChapter(1);
        var originalHash = Hash(path);
        var swept = false;
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, moveOver: (from, to) => { var trashed = Single(TrashedOriginals()); File.SetLastWriteTimeUtc(trashed, DateTime.UtcNow.AddDays(-60)); using (var purgeDb = _world.Db.NewContext()) { new UpgradeTrashService(purgeDb, _world.Settings, NullLogger<UpgradeTrashService>.Instance).PurgeAsync(default).GetAwaiter().GetResult(); }
                True(File.Exists(trashed));
                swept = true;
                UpgradeTrash.ReplaceFile(from, to);
            });
            Equal(FileConversionStatus.Converted, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        True(swept);
        var kept = Single(TrashedOriginals());
        Equal(originalHash, Hash(kept));
        False(UpgradeTrash.IsSwapping(kept));
    }
    [Fact] public async Task A_rename_that_reports_a_failure_but_happened_is_recorded_as_converted() {
        var (_, fileId, path) = JpegChapter(1);
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, hardlink: (_, _) => false, moveOver: (from, to) => { File.Move(from, to, overwrite: true); throw new IOException("a retransmitted rename"); });
            Equal(FileConversionStatus.Converted, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        var row = Row(fileId);
        Equal(new FileInfo(path).Length, row.Size);
        Equal("webp", row.ImageFormat);
        Single(TrashedOriginals());
    }
    [Fact] public async Task The_library_file_can_be_renamed_while_its_pages_are_being_converted() {
        var (_, fileId, path) = JpegChapter(1);
        using (var db = _world.Db.NewContext()) {
            var service = Service(db, converter: async (source, target, settings, ct) => { using (ZipFile.OpenRead(source)) { File.Move(path, path + ".renamed"); File.Move(path + ".renamed", path); } return await ArchivePageConverter.ConvertAsync(source, target, settings, ct); });
            Equal(FileConversionStatus.Converted, (await service.ConvertAsync(fileId, Webp, default)).Status);
        }
        Empty(TmpFiles());
    }
    [Fact] public async Task A_file_that_throws_is_counted_as_failed_and_the_pass_goes_on_to_the_next() {
        EnableConversion();
        var (_, throwing, _) = JpegChapter(1);
        var (_, next, _) = JpegChapter(2);
        var settings = new SettingsService(_world.Db.ScopeFactory());
        var services = new ServiceCollection();
        services.AddScoped(_ => new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>(_world.Db.Options).AddInterceptors(new FailingSave(throwing)).Options));
        services.AddScoped(sp => Service(sp.GetRequiredService<MakiDbContext>()));
        var worker = new PageConversionWorker(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), settings, NullLogger<PageConversionWorker>.Instance) { DelayBetweenFiles = TimeSpan.Zero };
        await worker.StartPassAsync(default);
        await worker.RunPassAsync(default);
        Equal("jpg", Row(next).OriginalImageFormat);
        var snapshot = await worker.SnapshotAsync(default);
        Equal(PageConversionPassState.Idle, snapshot.State);
        Equal((1, 1), (snapshot.Pass!.Converted, snapshot.Pass.Failed));
    }
    [Fact] public async Task Pausing_while_foreground_upscaling_holds_the_pass_does_not_convert_when_upscaling_ends() {
        EnableConversion();
        var (_, fileId, _) = JpegChapter(1);
        var settings = new SettingsService(_world.Db.ScopeFactory());
        var upscaleQueue = new UpscaleQueue();
        var slice = new ReaderService.PageSlice(1, 1, "a.cbz", 1, ["001.png"], 0, 1, 1);
        upscaleQueue.Replace(1, 1, "span-s", [new(new(1, slice.ArchiveVersion, 0, "span-s"), new(1, 0), slice)]);
        var services = new ServiceCollection();
        services.AddScoped(_ => _world.Db.NewContext());
        services.AddScoped(sp => Service(sp.GetRequiredService<MakiDbContext>()));
        var worker = new PageConversionWorker(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), settings, NullLogger<PageConversionWorker>.Instance, upscaleQueue: upscaleQueue) { DelayBetweenFiles = TimeSpan.Zero, QuietPoll = Ms(20), };
        await worker.StartPassAsync(default);
        var pass = worker.RunPassAsync(default);
        await Task.Delay(100);
        False(pass.IsCompleted);
        Null(Row(fileId).ConversionCheckedAtUtc);
        await worker.PauseAsync(default);
        True(await pass.WaitAsync(Secs(5)));
        upscaleQueue.Cancel(1);
        Null(Row(fileId).ConversionCheckedAtUtc);
        Equal("jpg", Row(fileId).ImageFormat);
    }
    [Fact] public async Task WaitForQuiet_yields_to_prepare_ahead_upscaling() {
        var upscaleQueue = new UpscaleQueue();
        var slice = new ReaderService.PageSlice(1, 1, "a.cbz", 1, ["001.png"], 0, 1, 1);
        upscaleQueue.SetBackground([(new(1, slice.ArchiveVersion, 0, "span-s"), slice)]);
        var worker = new PageConversionWorker(_world.Db.ScopeFactory(), new SettingsService(_world.Db.ScopeFactory()), NullLogger<PageConversionWorker>.Instance, upscaleQueue: upscaleQueue) { QuietPoll = Ms(20), };
        var wait = worker.WaitForQuietAsync(default);
        await Task.Delay(100);
        False(wait.IsCompleted);
        upscaleQueue.Clear();
        True(await wait.WaitAsync(Secs(5)));
    }
    private sealed class FailingSave(int fileId) : SaveChangesInterceptor {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) => eventData.Context!.ChangeTracker.Entries<ChapterFile>().Any(e => e.Entity.Id == fileId && e.State == EntityState.Modified)
                ? throw new DbUpdateException("the database refused the save") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
