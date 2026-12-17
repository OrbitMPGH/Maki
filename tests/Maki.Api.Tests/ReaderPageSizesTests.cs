using System.IO.Compression;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The manifest's per-page sizes, which let every reader view hold a page's box before its image
/// arrives: read off each page's header, kept per file version, and only for the chapter's own pages.
/// </summary>
public sealed class ReaderPageSizesTests : IDisposable
{
    private const int UserId = 1;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly TestDb _db = new();
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-page-sizes-" + Guid.NewGuid().ToString("N"));
    private readonly ReaderArchiveCache _archives = new(NullLogger<ReaderArchiveCache>.Instance);
    private readonly ReaderPageSizes _sizes;

    public ReaderPageSizesTests() =>
        _sizes = new ReaderPageSizes(_archives, NullLogger<ReaderPageSizes>.Instance) { Budget = TimeSpan.FromSeconds(30) };

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_configDir, true);
        }
        catch (IOException)
        {
        }
    }

    private string PathOf(string name) => Path.Combine(_configDir, "library", "S", name);

    private static byte[] Png(int width, int height) => new Raster(width, height, bands: 3).EncodePng();

    private static byte[] Jpeg(int width, int height) => new Raster(width, height, bands: 3).EncodeJpeg(75);

    private static void WriteZip(string path, params (string Name, byte[] Bytes)[] pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in pages)
        {
            using var entry = zip.CreateEntry(name).Open();
            entry.Write(bytes);
        }
    }

    private (int ChapterId, int FileId) SeedChapter(params (string Name, byte[] Bytes)[] pages)
    {
        var path = PathOf("c1.cbz");
        WriteZip(path, pages);
        using var db = _db.NewContext();
        var folder = new RootFolder { Path = Path.Combine(_configDir, "library") };
        db.RootFolders.Add(folder);
        db.SaveChanges();
        var series = new Series { Title = "S", SortTitle = "s", FolderName = "S", RootFolderId = folder.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var file = new ChapterFile
        {
            SeriesId = series.Id, RelativePath = "S/c1.cbz", Size = new FileInfo(path).Length, SourceName = "test",
            DateAdded = DateTime.UtcNow,
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = series.Id, Number = 1, ChapterFileId = file.Id, Wanted = true };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return (chapter.Id, file.Id);
    }

    private ReaderController Controller(MakiDbContext db) => new(
        new TestLocalizer(), db,
        new ReaderService(db, _archives, null!, null!, new ReadingSessionService(db), NullLogger<ReaderService>.Instance),
        null!, null!, new ReadingProfileService(db, new UserSettingsService(db, new TestCurrentUser(UserId))),
        null!, null!, new AppPaths(_configDir), new TestCurrentUser(UserId), null!, new FakeAppSettings())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    private async Task<JsonElement> ManifestAsync(int chapterId, ReaderPageSizes? sizes)
    {
        using var db = _db.NewContext(UserId);
        var result = await Controller(db).Manifest(
            chapterId, new EnhanceAvailability(new FakeAppSettings(), null!),
            new CreditStore(_db.ScopeFactory(), new Maki.Api.Services.Ocr.PageTextReader(NullLogger<Maki.Api.Services.Ocr.PageTextReader>.Instance, "missing"), NullLogger<CreditStore>.Instance),
            new ReadingTimeEstimateService(db), default, sizes);
        return JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);
    }

    private static List<int[]?> SizesOf(JsonElement manifest) =>
        [.. manifest.GetProperty("pageSizes").EnumerateArray()
            .Select(p => p.ValueKind == JsonValueKind.Null ? null : p.EnumerateArray().Select(v => v.GetInt32()).ToArray())];

    [Fact]
    public async Task The_manifest_carries_each_pages_width_and_height_and_null_where_unknown()
    {
        var (chapter, _) = SeedChapter(
            ("001.png", Png(800, 1200)), ("002.jpg", Jpeg(1600, 1200)), ("003.png", [0x89, 0x50, 0x4E, 0x47]),
            ("004.png", Png(800, 3000)));

        var sizes = SizesOf(await ManifestAsync(chapter, _sizes));

        Assert.Equal(new int[]?[] { [800, 1200], [1600, 1200], null, [800, 3000] }, sizes);
    }

    [Fact]
    public async Task Without_the_service_the_manifest_sends_no_sizes_and_the_client_keeps_its_estimate()
    {
        var (chapter, _) = SeedChapter(("001.png", Png(800, 1200)));

        var manifest = await ManifestAsync(chapter, null);

        Assert.Equal(JsonValueKind.Null, manifest.GetProperty("pageSizes").ValueKind);
    }

    [Fact]
    public async Task Sizes_are_read_once_per_file_version_and_again_after_the_file_is_replaced()
    {
        var (chapter, fileId) = SeedChapter(("001.png", Png(800, 1200)), ("002.png", Png(800, 1200)));

        await ManifestAsync(chapter, _sizes);
        await ManifestAsync(chapter, _sizes);
        Assert.Equal(2, _sizes.Reads);

        // A page conversion or re-download writes a new file: its pages are read again.
        var path = PathOf("c1.cbz");
        WriteZip(path, ("001.png", Png(400, 900)), ("002.png", Png(400, 900)), ("003.png", Png(400, 900)));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Where(f => f.Id == fileId).ExecuteUpdate(u => u.SetProperty(f => f.Size, new FileInfo(path).Length));
        }

        _archives.Invalidate(fileId);

        var sizes = SizesOf(await ManifestAsync(chapter, _sizes));

        Assert.Equal(new int[]?[] { [400, 900], [400, 900], [400, 900] }, sizes);
        Assert.Equal(5, _sizes.Reads);
    }

    [Fact]
    public async Task A_chapter_cut_from_a_volume_reads_only_its_own_pages()
    {
        var path = PathOf("v1.cbz");
        WriteZip(path, [.. Enumerable.Range(1, 6).Select(i => ($"{i:000}.png", Png(100 * i, 1000)))]);
        var pages = Enumerable.Range(1, 6).Select(i => $"{i:000}.png").ToList();
        var slice = new ReaderService.ChapterSlice(
            new Chapter { Id = 7 }, new Series(), 42, path, new FileInfo(path).Length, pages, StartPage: 2, PageCount: 3,
            ArchiveStamp: File.GetLastWriteTimeUtc(path).Ticks);

        var sizes = await _sizes.ForSliceAsync(slice, default);

        Assert.NotNull(sizes);
        Assert.Equal([[300, 1000], [400, 1000], [500, 1000]], sizes!);
        Assert.Equal(3, _sizes.Reads);
    }

    [Fact]
    public async Task Overlapping_requests_share_one_fill_even_when_the_first_caller_times_out()
    {
        var path = PathOf("overlap.cbz");
        WriteZip(path,
            ("001.png", Png(800, 1200)), ("002.png", Png(800, 1200)),
            ("003.png", Png(800, 1200)), ("004.png", Png(800, 1200)));
        var pages = new List<string> { "001.png", "002.png", "003.png", "004.png" };
        var slice = new ReaderService.ChapterSlice(
            new Chapter { Id = 9 }, new Series(), 99, path, new FileInfo(path).Length, pages, StartPage: 0, PageCount: 4,
            ArchiveStamp: File.GetLastWriteTimeUtc(path).Ticks);

        var clock = new ManualTimerProvider();
        var service = new ReaderPageSizes(_archives, NullLogger<ReaderPageSizes>.Instance, clock)
        {
            Budget = TimeSpan.FromMilliseconds(500),
        };

        using var lockHeld = new ManualResetEventSlim();
        using var releaseLock = new ManualResetEventSlim();
        var holder = Task.Run(() => _archives.Handles.ReadArchiveAsync(path, _ =>
        {
            lockHeld.Set();
            releaseLock.Wait(TimeSpan.FromSeconds(10));
            return string.Empty;
        }, default));
        Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            var firstTask = service.ForSliceAsync(slice, default);
            await WaitUntilAsync(() => clock.Created >= 1);
            clock.ExpireAll();

            var first = await firstTask;
            Assert.NotNull(first);
            Assert.All(first!, s => Assert.Null(s));

            // Two more callers arrive while the first fill is still queued behind the archive lock.
            var secondTask = service.ForSliceAsync(slice, default);
            var thirdTask = service.ForSliceAsync(slice, default);
            await WaitUntilAsync(() => clock.Created >= 3);

            releaseLock.Set();
            await holder;

            var second = await secondTask;
            var third = await thirdTask;
            var expected = new int[]?[] { [800, 1200], [800, 1200], [800, 1200], [800, 1200] };
            Assert.Equal(expected, second!);
            Assert.Equal(expected, third!);
            Assert.Equal(4, service.Reads);
        }
        finally
        {
            releaseLock.Set();
            await holder;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for condition.");
            await Task.Delay(5);
        }
    }

    private sealed class ManualTimerProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private int _created;

        public int Created => Volatile.Read(ref _created);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            lock (_timers) _timers.Add(timer);
            Interlocked.Increment(ref _created);
            return timer;
        }

        public void ExpireAll()
        {
            List<ManualTimer> pending;
            lock (_timers)
            {
                pending = [.. _timers];
                _timers.Clear();
            }

            foreach (var timer in pending) timer.Fire();
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private int _done;
            public void Fire() { if (Interlocked.Exchange(ref _done, 1) == 0) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => Interlocked.Exchange(ref _done, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
