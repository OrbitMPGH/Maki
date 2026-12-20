namespace Maki.Api.Tests.Upscaling;
public sealed class UpscaleCacheTests : IDisposable {
    private readonly string _configDir = Combine(GetTempPath(), "maki-upscale-cache-" + Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly FakeAppSettings _settings = new();
    public UpscaleCacheTests() => _paths = new AppPaths(_configDir);
    public void Dispose() => UpscaleTestKit.TryDelete(_configDir);
    private UpscaleCache NewCache(long? capBytes = null) => new(_paths, _settings, NullLogger<UpscaleCache>.Instance) { CapBytesOverride = capBytes };
    private static UpscaleWorkKey Key(int page, int fileId = 1, string version = "1000-5", string model = "span-s") => new(fileId, version, page, model);
    [Fact] public async Task Writes_land_under_their_own_root_with_the_planned_name() {
        var cache = NewCache();
        var path = await cache.WriteAsync(Key(3, fileId: 12), [1, 2, 3], "webp", default);
        Equal(Combine(_configDir, "cache", "upscale", "12", "1000-5-3.span-s.g8.webp"), path);
        Equal(path, cache.TryGet(Key(3, fileId: 12)));
        Equal((3L, 1), cache.Stats());
        Empty(Directory.GetFiles(GetDirectoryName(path)!, "*.tmp"));
    }
    [Fact] public async Task A_page_made_under_one_watermark_scan_is_never_found_under_another() {
        var cache = NewCache();
        var marked = Key(3, fileId: 12) with { Marks = "-w65f1a2b0" };
        var path = await cache.WriteAsync(marked, [1, 2, 3], "webp", default);
        Equal(Combine(_configDir, "cache", "upscale", "12", "1000-5-w65f1a2b0-3.span-s.g8.webp"), path);
        Null(cache.TryGet(Key(3, fileId: 12)));
        Null(cache.TryGet(marked with { Marks = "-w65f1a2c0" }));
        Equal(path, cache.TryGet(marked));
        var fresh = NewCache();
        await fresh.EnsureSeededAsync();
        Equal((3L, 1), fresh.Stats());
    }
    [Fact] public async Task Eviction_takes_the_least_recently_read_page_first() {
        var cache = NewCache(capBytes: 300);
        await cache.WriteAsync(Key(0), new byte[100], "webp", default);
        await cache.WriteAsync(Key(1), new byte[100], "webp", default);
        await cache.WriteAsync(Key(2), new byte[100], "webp", default);
        await Task.Delay(20);
        NotNull(cache.TryGet(Key(0)));
        await cache.WriteAsync(Key(3), new byte[100], "webp", default);
        NotNull(cache.TryGet(Key(0)));
        Null(cache.TryGet(Key(1)));
        NotNull(cache.TryGet(Key(2)));
        NotNull(cache.TryGet(Key(3)));
        Equal((300L, 3), cache.Stats());
    }
    [Fact] public async Task Held_pages_are_never_evicted_and_do_not_count_against_the_cap() {
        var cache = NewCache(capBytes: 200);
        cache.Hold([Key(0), Key(1)]);
        await cache.WriteAsync(Key(0), new byte[100], "webp", default);
        await cache.WriteAsync(Key(1), new byte[100], "jxl", default);
        await cache.WriteAsync(Key(2), new byte[100], "webp", default);
        await cache.WriteAsync(Key(3), new byte[100], "webp", default);
        await cache.WriteAsync(Key(4), new byte[100], "webp", default);
        NotNull(cache.TryGet(Key(0)));
        NotNull(cache.TryGet(Key(1)));
        Null(cache.TryGet(Key(2)));
        NotNull(cache.TryGet(Key(3)));
        NotNull(cache.TryGet(Key(4)));
        Equal((200L, 2, 100L), cache.HeldStats());
        Equal(100L, cache.SizeOf(Key(1)));
        Null(cache.SizeOf(Key(2)));
    }
    [Fact] public async Task A_released_hold_counts_against_the_cap_again() {
        var cache = NewCache(capBytes: 200);
        cache.Hold([Key(0), Key(1)]);
        await cache.WriteAsync(Key(0), new byte[100], "webp", default);
        await cache.WriteAsync(Key(1), new byte[100], "webp", default);
        await cache.WriteAsync(Key(2), new byte[100], "webp", default);
        cache.Hold([]);
        await cache.EnforceCapAsync(default);
        Equal((200L, 2), cache.Stats());
        Equal((0L, 0, 100L), cache.HeldStats());
    }
    [Fact] public async Task The_cap_holds_after_concurrent_writes() {
        var cache = NewCache(capBytes: 1000);
        await WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => cache.WriteAsync(Key(i, fileId: 1 + i % 3), new byte[100], "webp", default))));
        var (bytes, files) = cache.Stats();
        True(bytes <= 1000, $"{bytes} bytes over the cap");
        var onDisk = Directory.GetFiles(cache.Root, "*", SearchOption.AllDirectories);
        Equal(files, onDisk.Length);
        Equal(bytes, onDisk.Sum(f => new FileInfo(f).Length));
    }
    [Fact] public async Task Removing_a_model_and_clearing_delete_only_what_they_name() {
        var cache = NewCache();
        await cache.WriteAsync(Key(0), [1], "webp", default);
        await cache.WriteAsync(Key(0, model: "realesrgan-av3"), [1], "webp", default);
        await cache.RemoveModelAsync("span-s", default);
        Null(cache.TryGet(Key(0)));
        NotNull(cache.TryGet(Key(0, model: "realesrgan-av3")));
        await cache.ClearAsync(default);
        Equal((0L, 0), cache.Stats());
        Empty(Directory.GetFiles(cache.Root, "*", SearchOption.AllDirectories));
    }
    [Fact] public async Task Clearing_and_pruning_leave_a_page_still_being_written() {
        var cache = NewCache();
        await cache.WriteAsync(Key(0, fileId: 1), [1], "webp", default);
        await cache.WriteAsync(Key(0, fileId: 2), [1], "webp", default);
        var writing = Combine(cache.Root, "1", "fresh.tmp");
        var orphanWriting = Combine(cache.Root, "2", "fresh.tmp");
        var abandoned = Combine(cache.Root, "1", "old.tmp");
        foreach (var tmp in (string[])[writing, orphanWriting, abandoned]) { await File.WriteAllBytesAsync(tmp, [1]); }
        File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddHours(-2));
        await cache.ClearAsync(default);
        True(File.Exists(writing));
        False(File.Exists(abandoned));
        await cache.PruneAsync(new Dictionary<int, long>(), default);
        True(File.Exists(writing));
        True(File.Exists(orphanWriting));
        Equal((0L, 0), cache.Stats());
    }
    [Fact] public async Task Housekeeping_drops_stale_versions_and_orphan_folders_and_leaves_the_reader_cache_alone() {
        using var testDb = new TestDb();
        int liveId;
        using (var db = testDb.NewContext()) {
            var root = new RootFolder { Path = Combine(_configDir, "library") };
            db.RootFolders.Add(root);
            db.SaveChanges();
            var series = new Series { Title = "S", SortTitle = "s", FolderName = "S", RootFolderId = root.Id };
            db.Series.Add(series);
            db.SaveChanges();
            var file = new ChapterFile { SeriesId = series.Id, RelativePath = "S/c1.cbz", Size = 500, SourceName = "test", DateAdded = DateTime.UtcNow };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            liveId = file.Id;
        }
        var cache = NewCache();
        await cache.WriteAsync(Key(0, fileId: liveId, version: "500-200"), [1], "webp", default);
        await cache.WriteAsync(Key(1, fileId: liveId, version: "500-200"), [1], "jpg", default);
        await cache.WriteAsync(Key(0, fileId: liveId, version: "500-100"), [1], "webp", default);
        await cache.WriteAsync(Key(0, fileId: liveId, version: "400-300"), [1], "webp", default);
        await cache.WriteAsync(Key(0, fileId: liveId + 50), [1], "webp", default);
        var readerDir = Combine(_paths.ReaderCacheDir, liveId.ToString());
        Directory.CreateDirectory(readerDir);
        var readerFile = Combine(readerDir, "500-200-0.jpg");
        await File.WriteAllBytesAsync(readerFile, [1]);
        var foreign = Combine(cache.Root, liveId.ToString(), "notes.txt");
        await File.WriteAllBytesAsync(foreign, [1]);
        var oldGeneration = Combine(cache.Root, liveId.ToString(), "500-200-2.span-s.webp");
        await File.WriteAllBytesAsync(oldGeneration, [1]);
        Null(cache.TryGet(Key(2, fileId: liveId, version: "500-200")));
        using (var db = testDb.NewContext()) { var job = new HousekeepingJob(db, _paths, new UpgradeTrashService(db, _settings, NullLogger<UpgradeTrashService>.Instance), cache, NullLogger<HousekeepingJob>.Instance); await job.Execute(new TestJobContext()); }
        var left = Directory.GetFiles(cache.Root, "*", SearchOption.AllDirectories).Select(f => GetRelativePath(cache.Root, f).Replace('\\', '/')).Order().ToArray();
        Equal([$"{liveId}/500-200-0.span-s.g8.webp", $"{liveId}/500-200-1.span-s.g8.jpg"], left);
        False(Directory.Exists(Combine(cache.Root, (liveId + 50).ToString())));
        Equal((2L, 2), cache.Stats());
        True(File.Exists(readerFile));
    }
}
