using System.IO.Compression;
using System.Text;
using Maki.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class ReaderArchiveCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maki-archive-cache-").FullName;
    private readonly ManualClock _clock = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private ReaderArchiveCache NewCache() => new(NullLogger<ReaderArchiveCache>.Instance, _clock);

    private string WriteZip(string relative, params (string Name, string Body)[] entries)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + ".tmp";
        using (var archive = ZipFile.Open(staging, ZipArchiveMode.Create))
        {
            foreach (var (name, body) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(body);
            }
        }

        File.Move(staging, path, overwrite: true);
        return path;
    }

    [Fact]
    public async Task A_file_replaced_at_the_same_size_is_read_again()
    {
        var path = WriteZip("s/a.cbz", ("001.jpg", "one"));
        var cache = NewCache();
        Assert.Equal(["001.jpg"], (await cache.GetAsync(2, 10, 1, path)).Pages);

        WriteZip("s/a.cbz", ("p01.jpg", "one"), ("p02.jpg", "two"));

        Assert.Equal(["p01.jpg", "p02.jpg"], (await cache.GetAsync(2, 10, 2, path)).Pages);
    }

    private static string Pages(int count) => string.Join(",", Enumerable.Range(1, count));

    private static async Task<string?> ReadAsync(ReaderArchiveCache cache, string path, string entry)
    {
        await using var stream = await cache.OpenPageAsync(path, entry, CancellationToken.None);
        if (stream is null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task Concurrent_misses_for_one_archive_read_it_once_and_pages_reuse_that_read()
    {
        var path = WriteZip("a/vol.cbz", Enumerable.Range(1, 40).Select(i => ($"{i:000}.jpg", $"page {i}")).ToArray());
        var cache = NewCache();
        var size = new FileInfo(path).Length;

        var results = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => cache.GetAsync(7, size, 0, path))));

        Assert.All(results, r => Assert.Same(results[0], r));
        Assert.Equal(40, results[0].Pages.Count);
        Assert.Equal(1, cache.Loads);

        var pages = await Task.WhenAll(Enumerable.Range(1, 40)
            .Select(i => Task.Run(() => ReadAsync(cache, path, $"{i:000}.jpg"))));

        Assert.Equal(Enumerable.Range(1, 40).Select(i => $"page {i}"), pages);
        Assert.Equal(1, cache.Handles.Parses);
    }

    [Fact]
    public async Task A_replaced_file_is_reparsed_instead_of_read_through_the_old_directory()
    {
        var path = WriteZip("b/ch.cbz", ("001.jpg", "old"));
        var cache = NewCache();

        Assert.Equal("old", await ReadAsync(cache, path, "001.jpg"));

        WriteZip("b/ch.cbz", ("000.jpg", "cover"), ("001.jpg", "replacement"));

        Assert.Equal("replacement", await ReadAsync(cache, path, "001.jpg"));
        Assert.Equal("cover", await ReadAsync(cache, path, "000.jpg"));
        Assert.Equal(2, cache.Handles.Parses);
    }

    // Windows refuses a File.Move over an open file and a rename of a folder holding one, even
    // with FileShare.Delete, so the cache must not keep the archive open between requests.
    [Fact]
    public async Task No_file_handle_is_held_between_reads()
    {
        var path = WriteZip("series/ch.cbz", ("001.jpg", "old"));
        var cache = NewCache();
        Assert.Equal("old", await ReadAsync(cache, path, "001.jpg"));

        WriteZip("series/ch.cbz", ("001.jpg", "new"));
        var moved = Path.Combine(_root, "renamed");
        Directory.Move(Path.GetDirectoryName(path)!, moved);

        Assert.Equal("new", await ReadAsync(cache, Path.Combine(moved, "ch.cbz"), "001.jpg"));
    }

    [Fact]
    public async Task Unreadable_archives_and_entries_are_null()
    {
        var cache = NewCache();
        var notZip = Path.Combine(_root, "junk.cbz");
        await File.WriteAllTextAsync(notZip, "not a zip");
        var ok = WriteZip("c/ok.cbz", ("001.jpg", "page"));

        Assert.Null(await ReadAsync(cache, notZip, "001.jpg"));
        Assert.Null(await ReadAsync(cache, ok, "missing.jpg"));
        Assert.Empty((await cache.GetAsync(1, 9, 0, notZip)).Pages);
    }

    [Fact]
    public async Task Parsed_directories_are_bounded_and_expire_when_idle()
    {
        var cache = NewCache();
        var paths = Enumerable.Range(0, ReaderArchiveHandles.Capacity + 3)
            .Select(i => WriteZip($"d/{i}.cbz", ("001.jpg", "p")))
            .ToList();

        foreach (var path in paths)
        {
            await ReadAsync(cache, path, "001.jpg");
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(ReaderArchiveHandles.Capacity, cache.Handles.Count);

        _clock.Advance(ReaderArchiveHandles.IdleTimeout + TimeSpan.FromSeconds(1));
        await ReadAsync(cache, paths[0], "001.jpg");

        Assert.Equal(1, cache.Handles.Count);
    }

    [Fact]
    public async Task Invalidate_forgets_the_page_list_and_the_parsed_directory()
    {
        var path = WriteZip("e/ch.cbz", ("001.jpg", "p"));
        var cache = NewCache();
        var size = new FileInfo(path).Length;
        await cache.GetAsync(3, size, 0, path);

        cache.Invalidate(3);
        await cache.GetAsync(3, size, 0, path);

        Assert.Equal(2, cache.Loads);
        Assert.Equal(2, cache.Handles.Parses);
    }

    [Fact]
    public async Task A_cancelled_waiter_does_not_stop_the_load_or_the_other_waiters()
    {
        var path = WriteZip("f/vol.cbz", Enumerable.Range(1, 40).Select(i => ($"{i:000}.jpg", $"page {i}")).ToArray());
        var cache = NewCache();
        var size = new FileInfo(path).Length;

        using var cts = new CancellationTokenSource();
        var cancelling = Task.Run(() => cache.GetAsync(11, size, 0, path, cts.Token));
        var others = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => cache.GetAsync(11, size, 0, path)))
            .ToArray();
        cts.Cancel();

        // Whether the cancelled call was the single-flight winner (whose own load ignores its
        // caller's token) or a follower (whose wait was cancelled), the load itself must still
        // finish and every other waiter must get its result.
        try
        {
            await cancelling;
        }
        catch (OperationCanceledException)
        {
        }

        var results = await Task.WhenAll(others);
        Assert.All(results, r => Assert.Same(results[0], r));
        Assert.Equal(40, results[0].Pages.Count);
        Assert.Equal(1, cache.Loads);
    }

    [Fact]
    public async Task A_load_that_throws_fails_every_waiter_and_is_not_cached()
    {
        var cache = NewCache();

        // No path at all: LoadAsync throws before it ever touches the filesystem, which is fast
        // enough that concurrent callers rarely land on the same single-flight task rather than
        // each becoming their own winner - so this pins the invariant that holds either way:
        // nobody swallows the failure, and the key is left in a state the next call can retry.
        var waiters = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => cache.GetAsync(13, 5, 0, null!, CancellationToken.None)))
            .ToArray();

        foreach (var waiter in waiters)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => waiter);
        }

        var loadsAfterFailure = cache.Loads;
        Assert.True(loadsAfterFailure >= 1);

        // Nothing was cached from the failed attempt(s), so a fresh call for the same key re-runs
        // the load instead of returning a cached failure or a stale result.
        var goodPath = WriteZip("g/ch.cbz", ("001.jpg", "p"));
        var size = new FileInfo(goodPath).Length;
        var info = await cache.GetAsync(13, size, 0, goodPath);

        Assert.Single(info.Pages);
        Assert.True(cache.Loads > loadsAfterFailure);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    [Fact]
    public async Task A_page_list_with_no_pages_is_read_again_once_its_short_lifetime_is_up()
    {
        var path = WriteZip("h/ch.cbz", ("readme.txt", "no pages"));
        var cache = NewCache();
        var size = new FileInfo(path).Length;

        Assert.Empty((await cache.GetAsync(14, size, 0, path)).Pages);
        Assert.Empty((await cache.GetAsync(14, size, 0, path)).Pages);
        Assert.Equal(1, cache.Loads);

        _clock.Advance(ReaderArchiveCache.EmptyEntryLifetime);
        await cache.GetAsync(14, size, 0, path);

        Assert.Equal(2, cache.Loads);
    }

    // The capacity sweep sorted the live dictionary; another thread adding or removing an entry
    // mid-sort threw ArgumentException or NullReferenceException out of a page read.
    [Fact]
    public async Task The_capacity_sweep_survives_reads_and_invalidations_from_many_threads()
    {
        var handles = new ReaderArchiveHandles();
        var real = WriteZip("race/real.cbz", ("001.jpg", "page"));
        var paths = Enumerable.Range(0, ReaderArchiveHandles.Capacity * 4).Select(i => $"entry-{i}").ToArray();
        using var stop = new CancellationTokenSource();

        // Entries are taken without opening a file: failed opens kept the threads out of the sweep, and
        // three seconds of them missed the bug one run in three.
        var takers = Enumerable.Range(0, 8).Select(seed => Task.Factory.StartNew(() =>
        {
            var random = new Random(seed);
            for (var n = 0; n < 3_000; n++)
            {
                handles.Touch(paths[random.Next(paths.Length)]);
                handles.Invalidate(paths[random.Next(paths.Length)]);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        var reader = Task.Run(async () =>
        {
            do
            {
                using var page = await handles.ReadPageAsync(real, "001.jpg", CancellationToken.None);
                Assert.NotNull(page);
            }
            while (!stop.IsCancellationRequested);
        });

        try
        {
            await Task.WhenAll(takers);
        }
        finally
        {
            await stop.CancelAsync();
            await reader;
        }

        Assert.True(handles.Count <= ReaderArchiveHandles.Capacity + takers.Length + 1);
    }

    [Fact]
    public async Task A_page_of_a_file_that_vanished_is_unreadable_not_an_error()
    {
        var cache = NewCache();
        var path = Path.Combine(_root, "gone.cbz");

        await using var stream = await cache.OpenPageAsync(path, "001.jpg", CancellationToken.None);

        Assert.Null(stream);
    }

    private string WriteStoredZip(string relative, params (string Name, byte[] Body)[] entries)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + ".tmp";
        using (var archive = ZipFile.Open(staging, ZipArchiveMode.Create))
        {
            foreach (var (name, body) in entries)
            {
                using var stream = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                stream.Write(body);
            }
        }

        File.Move(staging, path, overwrite: true);
        return path;
    }

    private static byte[] Body(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<byte[]?> ReadBytesAsync(ReaderArchiveCache cache, string path, string entry)
    {
        await using var stream = await cache.OpenPageAsync(path, entry, CancellationToken.None);
        if (stream is null) return null;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    [Fact]
    public async Task Stored_pages_are_read_side_by_side_without_the_archive()
    {
        var bodies = Enumerable.Range(1, 40).Select(i => Body(i, 50_000 + i * 997)).ToArray();
        var path = WriteStoredZip("s/vol.cbz", bodies.Select((b, i) => ($"{i + 1:000}.jpg", b)).ToArray());
        var cache = NewCache();
        await cache.GetAsync(1, new FileInfo(path).Length, 0, path);

        var pages = await Task.WhenAll(Enumerable.Range(0, 120)
            .Select(i => Task.Run(() => ReadBytesAsync(cache, path, $"{i % 40 + 1:000}.jpg"))));

        for (var i = 0; i < pages.Length; i++)
        {
            Assert.Equal(bodies[i % 40], pages[i]);
        }

        Assert.Equal(120, cache.Handles.StoredReads);
        Assert.Equal(1, cache.Handles.Parses);
    }

    [Fact]
    public async Task Deflated_pages_still_go_through_the_archive()
    {
        var path = WriteZip("s/deflated.cbz", ("001.jpg", new string('a', 50_000)), ("002.jpg", "page 2"));
        var cache = NewCache();

        Assert.Equal(new string('a', 50_000), await ReadAsync(cache, path, "001.jpg"));
        Assert.Equal(new string('a', 50_000), await ReadAsync(cache, path, "001.jpg"));

        Assert.Equal(0, cache.Handles.StoredReads);
    }

    [Fact]
    public async Task A_rewritten_stored_archive_is_read_through_its_new_directory()
    {
        var path = WriteStoredZip("s/ch.cbz", ("001.jpg", Body(1, 4000)), ("002.jpg", Body(2, 4000)));
        var cache = NewCache();
        Assert.Equal(Body(2, 4000), await ReadBytesAsync(cache, path, "002.jpg"));
        Assert.Equal(Body(2, 4000), await ReadBytesAsync(cache, path, "002.jpg"));

        // Same length, pages in another order: only the write time tells the files apart.
        WriteStoredZip("s/ch.cbz", ("002.jpg", Body(3, 4000)), ("001.jpg", Body(4, 4000)));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        Assert.Equal(Body(3, 4000), await ReadBytesAsync(cache, path, "002.jpg"));
        Assert.Equal(Body(4, 4000), await ReadBytesAsync(cache, path, "001.jpg"));
        Assert.Equal(2, cache.Handles.Parses);
    }

    [Fact]
    public async Task A_stored_read_holds_no_file_handle_afterwards()
    {
        var path = WriteStoredZip("held/ch.cbz", ("001.jpg", Body(1, 4000)), ("002.jpg", Body(2, 4000)));
        var cache = NewCache();
        await ReadBytesAsync(cache, path, "001.jpg");
        Assert.Equal(Body(2, 4000), await ReadBytesAsync(cache, path, "002.jpg"));
        Assert.Equal(1, cache.Handles.StoredReads);

        File.Move(path, path + ".moved");
        Directory.Move(Path.GetDirectoryName(path)!, Path.Combine(_root, "held-renamed"));
        File.Delete(Path.Combine(_root, "held-renamed", "ch.cbz.moved"));

        Assert.Null(await ReadBytesAsync(cache, path, "002.jpg"));
    }

    [Fact]
    public async Task A_name_stored_twice_is_left_to_the_archive()
    {
        var path = Path.Combine(_root, "dup", "ch.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var body in new[] { Body(1, 3000), Body(2, 3000) })
            {
                using var stream = archive.CreateEntry("001.jpg", CompressionLevel.NoCompression).Open();
                stream.Write(body);
            }

            using var other = archive.CreateEntry("002.jpg", CompressionLevel.NoCompression).Open();
            other.Write(Body(3, 3000));
        }

        var cache = NewCache();
        using (var zip = ZipFile.OpenRead(path))
        {
            await using var expected = zip.GetEntry("001.jpg")!.Open();
            using var copy = new MemoryStream();
            await expected.CopyToAsync(copy);
            await ReadBytesAsync(cache, path, "002.jpg");
            Assert.Equal(copy.ToArray(), await ReadBytesAsync(cache, path, "001.jpg"));
        }

        Assert.Equal(Body(3, 3000), await ReadBytesAsync(cache, path, "002.jpg"));
        Assert.Equal(1, cache.Handles.StoredReads);
    }

    [Fact]
    public async Task A_stored_entry_the_archive_would_refuse_is_not_read_around_it()
    {
        var path = WriteStoredZip("disk/ch.cbz", ("001.jpg", Body(1, 3000)), ("002.jpg", Body(2, 3000)));
        var bytes = await File.ReadAllBytesAsync(path);
        var name = Encoding.ASCII.GetBytes("002.jpg");
        for (var i = 0; i + 46 < bytes.Length; i++)
        {
            // The central directory record of 002.jpg says it starts on a second disk.
            if (BitConverter.ToUInt32(bytes, i) == 0x02014b50 && bytes.AsSpan(i + 46, name.Length).SequenceEqual(name))
            {
                bytes[i + 34] = 1;
            }
        }

        await File.WriteAllBytesAsync(path, bytes);
        var cache = NewCache();
        await cache.GetAsync(1, bytes.Length, 0, path);

        byte[]? expected;
        using (var zip = ZipFile.OpenRead(path))
        {
            try
            {
                await using var stream = zip.GetEntry("002.jpg")!.Open();
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                expected = copy.ToArray();
            }
            catch (InvalidDataException)
            {
                expected = null;
            }
        }

        Assert.Equal(expected, await ReadBytesAsync(cache, path, "002.jpg"));
        Assert.Equal(Body(1, 3000), await ReadBytesAsync(cache, path, "001.jpg"));
        Assert.Equal(1, cache.Handles.StoredReads);
    }
}
