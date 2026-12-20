namespace Maki.Api.Tests;
public sealed class ReaderArchiveCacheTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("maki-archive-cache-").FullName;
    private readonly ManualClock _clock = new();
    public void Dispose() {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) {
        }
    }
    private ReaderArchiveCache NewCache() => new(NullLogger<ReaderArchiveCache>.Instance, _clock);
    private string WriteZip(string relative, params (string Name, string Body)[] entries) {
        var path = Combine(_root, relative);
        Directory.CreateDirectory(GetDirectoryName(path)!);
        var staging = path + ".tmp";
        using (var archive = ZipFile.Open(staging, ZipArchiveMode.Create)) {
            foreach (var (name, body) in entries) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write(body); }
        }
        File.Move(staging, path, overwrite: true);
        return path;
    }
    private static string Pages(int count) => string.Join(",", Enumerable.Range(1, count));
    private static async Task<string?> ReadAsync(ReaderArchiveCache cache, string path, string entry) { await using var stream = await cache.OpenPageAsync(path, entry, default); if (stream is null) return null; using var reader = new StreamReader(stream, UTF8); return await reader.ReadToEndAsync(); }
    [Fact] public async Task Concurrent_misses_for_one_archive_read_it_once_and_pages_reuse_that_read() {
        var path = WriteZip("a/vol.cbz", Enumerable.Range(1, 40).Select(i => ($"{i:000}.jpg", $"page {i}")).ToArray());
        var cache = NewCache();
        var size = new FileInfo(path).Length;
        var results = await WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => cache.GetAsync(7, size, path))));
        All(results, r => Same(results[0], r));
        Equal(40, results[0].Pages.Count);
        Equal(1, cache.Loads);
        var pages = await WhenAll(Enumerable.Range(1, 40).Select(i => Task.Run(() => ReadAsync(cache, path, $"{i:000}.jpg"))));
        Equal(Enumerable.Range(1, 40).Select(i => $"page {i}"), pages);
        Equal(1, cache.Handles.Parses);
    }
    [Fact] public async Task A_replaced_file_is_reparsed_instead_of_read_through_the_old_directory() {
        var path = WriteZip("b/ch.cbz", ("001.jpg", "old"));
        var cache = NewCache();
        Equal("old", await ReadAsync(cache, path, "001.jpg"));
        WriteZip("b/ch.cbz", ("000.jpg", "cover"), ("001.jpg", "replacement"));
        Equal("replacement", await ReadAsync(cache, path, "001.jpg"));
        Equal("cover", await ReadAsync(cache, path, "000.jpg"));
        Equal(2, cache.Handles.Parses);
    }
    [Fact] public async Task No_file_handle_is_held_between_reads() {
        var path = WriteZip("series/ch.cbz", ("001.jpg", "old"));
        var cache = NewCache();
        Equal("old", await ReadAsync(cache, path, "001.jpg"));
        WriteZip("series/ch.cbz", ("001.jpg", "new"));
        var moved = Combine(_root, "renamed");
        Directory.Move(GetDirectoryName(path)!, moved);
        Equal("new", await ReadAsync(cache, Combine(moved, "ch.cbz"), "001.jpg"));
    }
    [Fact] public async Task Unreadable_archives_and_entries_are_null() {
        var cache = NewCache();
        var notZip = Combine(_root, "junk.cbz");
        await File.WriteAllTextAsync(notZip, "not a zip");
        var ok = WriteZip("c/ok.cbz", ("001.jpg", "page"));
        Null(await ReadAsync(cache, notZip, "001.jpg"));
        Null(await ReadAsync(cache, ok, "missing.jpg"));
        Empty((await cache.GetAsync(1, 9, notZip)).Pages);
    }
    [Fact] public async Task Parsed_directories_are_bounded_and_expire_when_idle() {
        var cache = NewCache();
        var paths = Enumerable.Range(0, ReaderArchiveHandles.Capacity + 3).Select(i => WriteZip($"d/{i}.cbz", ("001.jpg", "p"))).ToList();
        foreach (var path in paths) { await ReadAsync(cache, path, "001.jpg"); _clock.Advance(Secs(1)); }
        Equal(ReaderArchiveHandles.Capacity, cache.Handles.Count);
        _clock.Advance(ReaderArchiveHandles.IdleTimeout + Secs(1));
        await ReadAsync(cache, paths[0], "001.jpg");
        Equal(1, cache.Handles.Count);
    }
    [Fact] public async Task Invalidate_forgets_the_page_list_and_the_parsed_directory() {
        var path = WriteZip("e/ch.cbz", ("001.jpg", "p"));
        var cache = NewCache();
        var size = new FileInfo(path).Length;
        await cache.GetAsync(3, size, path);
        cache.Invalidate(3);
        await cache.GetAsync(3, size, path);
        Equal(2, cache.Loads);
        Equal(2, cache.Handles.Parses);
    }
    [Fact] public async Task A_cancelled_waiter_does_not_stop_the_load_or_the_other_waiters() {
        var path = WriteZip("f/vol.cbz", Enumerable.Range(1, 40).Select(i => ($"{i:000}.jpg", $"page {i}")).ToArray());
        var cache = NewCache();
        var size = new FileInfo(path).Length;
        using var cts = new CancellationTokenSource();
        var cancelling = Task.Run(() => cache.GetAsync(11, size, path, cts.Token));
        var others = Enumerable.Range(0, 16).Select(_ => Task.Run(() => cache.GetAsync(11, size, path))).ToArray();
        cts.Cancel();
        try { await cancelling; }
        catch (OperationCanceledException) {
        }
        var results = await WhenAll(others);
        All(results, r => Same(results[0], r));
        Equal(40, results[0].Pages.Count);
        Equal(1, cache.Loads);
    }
    [Fact] public async Task A_load_that_throws_fails_every_waiter_and_is_not_cached() {
        var cache = NewCache();
        var waiters = Enumerable.Range(0, 4).Select(_ => Task.Run(() => cache.GetAsync(13, 5, null!, default))).ToArray();
        foreach (var waiter in waiters) { await ThrowsAnyAsync<Exception>(() => waiter); }
        var loadsAfterFailure = cache.Loads;
        True(loadsAfterFailure >= 1);
        var goodPath = WriteZip("g/ch.cbz", ("001.jpg", "p"));
        var size = new FileInfo(goodPath).Length;
        var info = await cache.GetAsync(13, size, goodPath);
        Single(info.Pages);
        True(cache.Loads > loadsAfterFailure);
    }
    private sealed class ManualClock : TimeProvider { private long _ticks; public override long TimestampFrequency => TimeSpan.TicksPerSecond; public override long GetTimestamp() => Interlocked.Read(ref _ticks); public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks); }
    [Fact] public async Task A_page_list_with_no_pages_is_read_again_once_its_short_lifetime_is_up() {
        var path = WriteZip("h/ch.cbz", ("readme.txt", "no pages"));
        var cache = NewCache();
        var size = new FileInfo(path).Length;
        Empty((await cache.GetAsync(14, size, path)).Pages);
        Empty((await cache.GetAsync(14, size, path)).Pages);
        Equal(1, cache.Loads);
        _clock.Advance(ReaderArchiveCache.EmptyEntryLifetime);
        await cache.GetAsync(14, size, path);
        Equal(2, cache.Loads);
    }
    [Fact] public async Task The_capacity_sweep_survives_reads_and_invalidations_from_many_threads() {
        var handles = new ReaderArchiveHandles();
        var real = WriteZip("race/real.cbz", ("001.jpg", "page"));
        var paths = Enumerable.Range(0, ReaderArchiveHandles.Capacity * 4).Select(i => Combine(_root, "race", $"missing-{i}.cbz")).Append(real).ToArray();
        using var stop = new CancellationTokenSource(Secs(3));
        var reads = 0;
        var readers = Enumerable.Range(0, 16).Select(seed => Task.Run(async () => { var random = new Random(seed); while (!stop.IsCancellationRequested) { var path = paths[random.Next(paths.Length)]; using var page = await handles.ReadPageAsync(path, "001.jpg", default); Equal(path == real, page is not null); Interlocked.Increment(ref reads); } }));
        var invalidator = Task.Run(async () => { var random = new Random(100); while (!stop.IsCancellationRequested) { handles.Invalidate(paths[random.Next(paths.Length)]); await Task.Yield(); } });
        await WhenAll(readers.Append(invalidator));
        True(reads > 0);
        True(handles.Count <= ReaderArchiveHandles.Capacity + 16);
    }
    [Fact] public async Task A_page_of_a_file_that_vanished_is_unreadable_not_an_error() { var cache = NewCache(); var path = Combine(_root, "gone.cbz"); await using var stream = await cache.OpenPageAsync(path, "001.jpg", default); Null(stream); }
    private string WriteStoredZip(string relative, params (string Name, byte[] Body)[] entries) {
        var path = Combine(_root, relative);
        Directory.CreateDirectory(GetDirectoryName(path)!);
        var staging = path + ".tmp";
        using (var archive = ZipFile.Open(staging, ZipArchiveMode.Create)) {
            foreach (var (name, body) in entries) { using var stream = archive.CreateEntry(name, CompressionLevel.NoCompression).Open(); stream.Write(body); }
        }
        File.Move(staging, path, overwrite: true);
        return path;
    }
    private static byte[] Body(int seed, int length) { var bytes = new byte[length]; new Random(seed).NextBytes(bytes); return bytes; }
    private static async Task<byte[]?> ReadBytesAsync(ReaderArchiveCache cache, string path, string entry) { await using var stream = await cache.OpenPageAsync(path, entry, default); if (stream is null) return null; using var copy = new MemoryStream(); await stream.CopyToAsync(copy); return copy.ToArray(); }
    [Fact] public async Task Stored_pages_are_read_side_by_side_without_the_archive() {
        var bodies = Enumerable.Range(1, 40).Select(i => Body(i, 50_000 + i * 997)).ToArray();
        var path = WriteStoredZip("s/vol.cbz", bodies.Select((b, i) => ($"{i + 1:000}.jpg", b)).ToArray());
        var cache = NewCache();
        await cache.GetAsync(1, new FileInfo(path).Length, path);
        var pages = await WhenAll(Enumerable.Range(0, 120).Select(i => Task.Run(() => ReadBytesAsync(cache, path, $"{i % 40 + 1:000}.jpg"))));
        for (var i = 0; i < pages.Length; i++) { Equal(bodies[i % 40], pages[i]); }
        Equal(120, cache.Handles.StoredReads);
        Equal(1, cache.Handles.Parses);
    }
    [Fact] public async Task Deflated_pages_still_go_through_the_archive() {
        var path = WriteZip("s/deflated.cbz", ("001.jpg", new string('a', 50_000)), ("002.jpg", "page 2"));
        var cache = NewCache();
        Equal(new string('a', 50_000), await ReadAsync(cache, path, "001.jpg"));
        Equal(new string('a', 50_000), await ReadAsync(cache, path, "001.jpg"));
        Equal(0, cache.Handles.StoredReads);
    }
    [Fact] public async Task A_rewritten_stored_archive_is_read_through_its_new_directory() {
        var path = WriteStoredZip("s/ch.cbz", ("001.jpg", Body(1, 4000)), ("002.jpg", Body(2, 4000)));
        var cache = NewCache();
        Equal(Body(2, 4000), await ReadBytesAsync(cache, path, "002.jpg"));
        Equal(Body(2, 4000), await ReadBytesAsync(cache, path, "002.jpg"));
        WriteStoredZip("s/ch.cbz", ("002.jpg", Body(3, 4000)), ("001.jpg", Body(4, 4000)));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Equal(Body(3, 4000), await ReadBytesAsync(cache, path, "002.jpg"));
        Equal(Body(4, 4000), await ReadBytesAsync(cache, path, "001.jpg"));
        Equal(2, cache.Handles.Parses);
    }
    [Fact] public async Task A_stored_read_holds_no_file_handle_afterwards() {
        var path = WriteStoredZip("held/ch.cbz", ("001.jpg", Body(1, 4000)), ("002.jpg", Body(2, 4000)));
        var cache = NewCache();
        await ReadBytesAsync(cache, path, "001.jpg");
        Equal(Body(2, 4000), await ReadBytesAsync(cache, path, "002.jpg"));
        Equal(1, cache.Handles.StoredReads);
        File.Move(path, path + ".moved");
        Directory.Move(GetDirectoryName(path)!, Combine(_root, "held-renamed"));
        File.Delete(Combine(_root, "held-renamed", "ch.cbz.moved"));
        Null(await ReadBytesAsync(cache, path, "002.jpg"));
    }
    [Fact] public async Task A_name_stored_twice_is_left_to_the_archive() {
        var path = Combine(_root, "dup", "ch.cbz");
        Directory.CreateDirectory(GetDirectoryName(path)!);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) {
            foreach (var body in new[] { Body(1, 3000), Body(2, 3000) }) { using var stream = archive.CreateEntry("001.jpg", CompressionLevel.NoCompression).Open(); stream.Write(body); }
            using var other = archive.CreateEntry("002.jpg", CompressionLevel.NoCompression).Open();
            other.Write(Body(3, 3000));
        }
        var cache = NewCache();
        using (var zip = ZipFile.OpenRead(path)) { await using var expected = zip.GetEntry("001.jpg")!.Open(); using var copy = new MemoryStream(); await expected.CopyToAsync(copy); await ReadBytesAsync(cache, path, "002.jpg"); Equal(copy.ToArray(), await ReadBytesAsync(cache, path, "001.jpg")); }
        Equal(Body(3, 3000), await ReadBytesAsync(cache, path, "002.jpg"));
        Equal(1, cache.Handles.StoredReads);
    }
    [Fact] public async Task A_stored_entry_the_archive_would_refuse_is_not_read_around_it() {
        var path = WriteStoredZip("disk/ch.cbz", ("001.jpg", Body(1, 3000)), ("002.jpg", Body(2, 3000)));
        var bytes = await File.ReadAllBytesAsync(path);
        var name = Encoding.ASCII.GetBytes("002.jpg");
        for (var i = 0; i + 46 < bytes.Length; i++) {
            if (BitConverter.ToUInt32(bytes, i) == 0x02014b50 && bytes.AsSpan(i + 46, name.Length).SequenceEqual(name)) { bytes[i + 34] = 1; }
        }
        await File.WriteAllBytesAsync(path, bytes);
        var cache = NewCache();
        await cache.GetAsync(1, bytes.Length, path);
        byte[]? expected;
        using (var zip = ZipFile.OpenRead(path)) {
            try { await using var stream = zip.GetEntry("002.jpg")!.Open(); using var copy = new MemoryStream(); await stream.CopyToAsync(copy); expected = copy.ToArray(); }
            catch (InvalidDataException) { expected = null; }
        }
        Equal(expected, await ReadBytesAsync(cache, path, "002.jpg"));
        Equal(Body(1, 3000), await ReadBytesAsync(cache, path, "001.jpg"));
        Equal(1, cache.Handles.StoredReads);
    }
}
