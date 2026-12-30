using Maki.Api.Services;
using Maki.Api.Services.Watermarks;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>Stands in for the networks: a mark is a magenta block, and taking it out paints it blue.</summary>
internal sealed class FakeWatermarkNet : IWatermarkNet
{
    public static readonly Rgba Ink = new(255, 0, 255);
    public static readonly Rgba Art = new(90, 140, 200);

    public bool Available { get; set; } = true;

    /// <summary>The restorer cannot be used, as when its model is missing.</summary>
    public bool CannotRestore { get; init; }

    /// <summary>How many more times the restorer works.</summary>
    public int RestoresLeft { get; set; } = int.MaxValue;

    public int Pages;

    /// <summary>What the last page was cleaned of.</summary>
    public IReadOnlyList<WatermarkSpot> Spots { get; private set; } = [];

    /// <summary>What a page waits for before it is searched, by how many came before it.</summary>
    public Func<int, Task>? Hold { get; set; }

    public async Task<List<WatermarkFind>> FindAsync(byte[] page, int width, int height, CancellationToken ct)
    {
        var number = Interlocked.Increment(ref Pages);
        await (Hold?.Invoke(number) ?? Task.CompletedTask);
        using var raster = Raster.DecodeNative(page);
        int left = raster.Width, top = raster.Height, right = 0, bottom = 0;
        for (var y = 0; y < raster.Height; y++)
        {
            for (var x = 0; x < raster.Width; x++)
            {
                if (IsInk(raster.Row(y).Slice(x * 3, 3)))
                {
                    (left, right, top, bottom) = (Math.Min(left, x), Math.Max(right, x + 1), Math.Min(top, y), Math.Max(bottom, y + 1));
                }
            }
        }

        return right == 0
            ? []
            : [new WatermarkFind(new WatermarkBox(left, top, right - left, bottom - top, 0.97f), new WatermarkBox(left, top, right - left, bottom - top), new byte[WatermarkMap.LookWidth * WatermarkMap.LookHeight])];
    }

    public Task LookAgainAsync(WatermarkCopies copies, int index, byte[] page, int width, int height, CancellationToken ct) => Task.CompletedTask;

    /// <summary>What the judge says of every find.</summary>
    public float Judged { get; set; } = 1;

    public float Sure(NativeRaster page, WatermarkBox find) => Judged;

    public int Releases;

    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        Interlocked.Increment(ref Releases);
        return false;
    }

    public (WatermarkInk Ink, int X, int Y)? Learn(WatermarkCutouts cutouts, CancellationToken ct) => null;

    public bool Restore(Span<byte> rgb, int width, int height, IReadOnlyList<WatermarkSpot> spots, int? pageHeight = null)
    {
        Spots = spots;
        if (CannotRestore || RestoresLeft-- <= 0)
        {
            return false;
        }

        foreach (var box in spots.Select(s => s.Box))
        {
            for (var y = box.Y; y < box.Bottom; y++)
            {
                for (var x = box.X; x < box.Right; x++)
                {
                    var i = (y * width + x) * 3;
                    (rgb[i], rgb[i + 1], rgb[i + 2]) = (Art.R, Art.G, Art.B);
                }
            }
        }

        return spots.Count > 0;
    }

    private static bool IsInk(ReadOnlySpan<byte> p) => p[0] > 200 && p[1] < 60 && p[2] > 200;
}

public abstract class WatermarkPagesTestBase : IDisposable
{
    protected const int Width = 400;
    protected const int Height = 200;
    protected const long FileSize = 12345;

    /// <summary>The mark of <see cref="MarkedPage"/> as the scan stores it, and a pixel in its middle.</summary>
    protected const string Mark = "0:310:45:40:10";
    protected const int Centre = 50 * Width + 330;

    private protected readonly TestDb _db = new();
    private protected readonly FakeWatermarkNet _net = new();

    public void Dispose() => _db.Dispose();

    protected static Raster MarkedPage(int width = Width, int height = Height, int left = 310, int top = 45)
    {
        var page = new Raster(width, height, FakeWatermarkNet.Art, 3);
        Stamp(page, left, top);
        return page;
    }

    protected static void Stamp(Raster page, int left, int top)
    {
        for (var y = top; y < top + 10; y++)
        {
            for (var x = left; x < left + 40; x++)
            {
                page[x, y] = FakeWatermarkNet.Ink;
            }
        }
    }

    protected static void AssertArt(ReadOnlySpan<byte> pixels, int pixel)
    {
        Assert.InRange(pixels[pixel * 3], 80, 100);
        Assert.InRange(pixels[pixel * 3 + 1], 130, 150);
        Assert.InRange(pixels[pixel * 3 + 2], 190, 210);
    }

    protected int Seed(string hits, byte[]? inks = null)
    {
        var seriesId = _db.SeedSeries();
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = "S/c1.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = FileSize };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        db.WatermarkScans.Add(new WatermarkScan
        {
            ChapterFileId = file.Id, SeriesId = seriesId, FileSize = FileSize, Version = WatermarkScanWorker.Version,
            Hits = hits, Inks = inks, ScannedAtUtc = DateTime.UtcNow,
        });
        db.SaveChanges();
        return file.Id;
    }

    protected async Task<WatermarkPages> PagesAsync(bool enabled, IWatermarkNet? net = null)
    {
        var settings = new FakeAppSettings();
        if (enabled)
        {
            settings.Set(SettingKeys.WatermarkRemoval, "true");
        }

        var pages = new WatermarkPages(_db.ScopeFactory(), settings, net ?? _net, NullLogger<WatermarkPages>.Instance);
        await pages.StartAsync(default);
        return pages;
    }

    /// <summary>A library of chapters on disk; every third page is left unmarked, or all of them.</summary>
    protected (int SeriesId, string Root, List<(int FileId, string Path)> Files) Library(int chapters, int pagesEach, bool marks = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "maki-watermarks-" + Guid.NewGuid().ToString("N"));
        using var db = _db.NewContext();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        db.SaveChanges();
        var series = new Series { Title = "S", SortTitle = "s", FolderName = "S", RootFolderId = folder.Id };
        db.Series.Add(series);
        db.SaveChanges();

        var marked = MarkedPage().EncodePng(compression: 1);
        var clean = new Raster(Width, Height, FakeWatermarkNet.Art, 3).EncodePng(compression: 1);
        var files = new List<(int, string)>();
        Directory.CreateDirectory(Path.Combine(root, "S"));
        for (var c = 1; c <= chapters; c++)
        {
            var path = Path.Combine(root, "S", $"c{c}.cbz");
            using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
            {
                for (var p = 0; p < pagesEach; p++)
                {
                    using var entry = zip.CreateEntry($"{p + 1:000}.png", System.IO.Compression.CompressionLevel.NoCompression).Open();
                    entry.Write(marks && p % 3 != 2 ? marked : clean);
                }
            }

            var file = new ChapterFile
            {
                SeriesId = series.Id, RelativePath = $"S/c{c}.cbz", Size = new FileInfo(path).Length, SourceName = "test",
                DateAdded = DateTime.UtcNow.AddMinutes(c),
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = c, Language = "en", ChapterFileId = file.Id });
            db.SaveChanges();
            files.Add((file.Id, path));
        }

        return (series.Id, root, files);
    }

    protected WatermarkScanWorker Worker(
        ReaderArchiveCache archives, Action<string>? dropCache = null, Maki.Api.Jobs.ArtifactBuildGate? buildGate = null, IWatermarkNet? net = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped(sp => new ReaderService(sp.GetRequiredService<Maki.Data.MakiDbContext>(), archives, null!, null!,
            new ReadingSessionService(sp.GetRequiredService<Maki.Data.MakiDbContext>()), NullLogger<ReaderService>.Instance));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var settings = new FakeAppSettings();
        return new WatermarkScanWorker(scopes, settings, new WatermarkPages(scopes, settings, _net, NullLogger<WatermarkPages>.Instance),
            net ?? _net, archives, NullLogger<WatermarkScanWorker>.Instance, buildGate: buildGate)
        {
            QuietPoll = TimeSpan.FromMilliseconds(25),
            HoldRelease = TimeSpan.FromMilliseconds(100),
            DropCache = dropCache ?? (_ => { }),
        };
    }
}

public class WatermarkPagesTests : WatermarkPagesTestBase
{
    [Fact]
    public async Task Page_versions_change_only_for_marked_files_while_the_switch_is_on()
    {
        var file = Seed("2:310:45:40:10");
        var pages = await PagesAsync(enabled: true);

        Assert.StartsWith("-w", pages.Suffix(file, FileSize));
        Assert.Equal("", pages.Suffix(file, FileSize + 1));
        Assert.Equal("", pages.Suffix(file + 1, FileSize));
        Assert.True(pages.Applies(file, FileSize, 2));
        Assert.False(pages.Applies(file, FileSize, 1));

        pages.SetEnabled(false);
        Assert.Equal("", pages.Suffix(file, FileSize));
        Assert.False(pages.Applies(file, FileSize, 2));
    }

    [Fact]
    public async Task A_marked_page_is_served_with_the_mark_taken_out()
    {
        var file = Seed(Mark);
        var pages = await PagesAsync(enabled: true);
        var png = MarkedPage().EncodePng();

        var served = await pages.CleanAsync(file, FileSize, 0, png, default);

        Assert.NotNull(served);
        Assert.Equal("image/webp", served.Value.ContentType);
        Assert.Equal(ImageFormat.Webp, ImageCodec.DetectFormat(served.Value.Bytes));
        AssertArt(Raster.Decode(served.Value.Bytes, 3).Pixels, Centre);
        Assert.Null(await pages.CleanAsync(file, FileSize, 1, png, default));
    }

    [Fact]
    public async Task A_copy_of_a_known_mark_is_cleaned_with_the_mark_itself()
    {
        var ink = new WatermarkInk(40, 10, [.. Enumerable.Repeat((byte)90, 1200)], [.. Enumerable.Repeat((byte)128, 400)]);
        var file = Seed("0:305:40:50:20:0:310:45;1:5:5:9:9:3:5:5", WatermarkInk.Pack([ink]));
        var pages = await PagesAsync(enabled: true);
        var png = MarkedPage().EncodePng();
        using (await pages.CleanToNativeAsync(file, FileSize, 0, png, default))
        {
            var spot = Assert.Single(_net.Spots);
            Assert.Equal((new WatermarkBox(305, 40, 50, 20), 310, 45), (spot.Box, spot.X, spot.Y));
            Assert.Equal(ink.Opacity, spot.Ink!.Opacity);
        }

        // As it is served, only the rows round the mark are decoded; its corner is counted from their first.
        Assert.NotNull(await pages.CleanAsync(file, FileSize, 0, png, default));
        Assert.Equal(5, _net.Spots[0].Y - _net.Spots[0].Box.Y);

        // A number that names no stored mark leaves an unknown one.
        using (await pages.CleanToNativeAsync(file, FileSize, 1, png, default))
        {
            Assert.Null(Assert.Single(_net.Spots).Ink);
        }
    }

    [Fact]
    public async Task Every_mark_goes_from_a_strip_too_tall_for_webp()
    {
        const int tall = 17000;
        int[] tops = [0, 300, 9000, 9060, tall - 10];
        var file = Seed(string.Join(';', tops.Select(t => $"0:310:{t}:40:10")));
        var page = new Raster(Width, tall, FakeWatermarkNet.Art, 3);
        foreach (var top in tops)
        {
            Stamp(page, 310, top);
        }

        var pages = await PagesAsync(enabled: true);
        var served = await pages.CleanAsync(file, FileSize, 0, page.EncodeJpeg(95), default);

        Assert.NotNull(served);
        Assert.Equal("image/jpeg", served.Value.ContentType);
        var back = Raster.Decode(served.Value.Bytes, 3);
        Assert.Equal((Width, tall), (back.Width, back.Height));
        Assert.All(tops, top => AssertArt(back.Pixels, (top + 5) * Width + 330));
    }

    [Fact]
    public async Task A_share_that_is_away_costs_no_file_its_answer()
    {
        var (seriesId, root, files) = Library(chapters: 2, pagesEach: 3);
        try
        {
            var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
            var worker = Worker(archives);
            await worker.ScanSeriesAsync(seriesId, default);
            string[] Hits() { using var db = _db.NewContext(); return [.. db.WatermarkScans.OrderBy(r => r.ChapterFileId).Select(r => r.Hits)]; }
            var before = Hits();
            Assert.All(before, h => Assert.NotEqual("", h));

            // A third file is due, which is what starts a pass over the series.
            using (var db = _db.NewContext())
            {
                var added = new ChapterFile { SeriesId = seriesId, RelativePath = "S/c3.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = 5 };
                db.ChapterFiles.Add(added);
                db.SaveChanges();
                db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 3, Language = "en", ChapterFileId = added.Id });
                db.SaveChanges();
            }

            // Gone from a folder that is there: that file alone has no answer.
            await worker.ScanSeriesAsync(seriesId, default);
            Assert.Equal(before, Hits());

            Directory.Move(root, root + "-away");
            Directory.CreateDirectory(root);
            archives.Invalidate(files[0].FileId);
            archives.Invalidate(files[1].FileId);
            await worker.ScanSeriesAsync(seriesId, default);
            Assert.Equal(before, Hits());
            Directory.Delete(root);
            Directory.Move(root + "-away", root);

            // One that is there and cannot be read is settled, or it would stay due.
            File.WriteAllText(Path.Combine(root, "S", "c3.cbz"), "junk!");
            await worker.ScanSeriesAsync(seriesId, default);
            Assert.Equal([.. before, ""], Hits());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_file_no_chapter_reads_from_is_never_due()
    {
        var seriesId = _db.SeedSeries();
        using var db = _db.NewContext();
        var linked = new ChapterFile { SeriesId = seriesId, RelativePath = "S/c1.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = FileSize };
        var unlinked = new ChapterFile { SeriesId = seriesId, RelativePath = "S/c2.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = FileSize };
        db.ChapterFiles.AddRange(linked, unlinked);
        db.SaveChanges();
        db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = linked.Id });
        db.SaveChanges();

        Assert.Equal([linked.Id], WatermarkScanWorker.Dirty(db).Select(f => f.Id).ToList());
    }

    [Fact]
    public async Task A_series_an_import_still_rewrites_is_not_searched()
    {
        var seriesId = _db.SeedSeries();
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = "S/c1.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = FileSize };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id });
        db.SaveChanges();
        var settings = new FakeAppSettings();
        var rewriting = new RewritingSeries();
        var worker = new WatermarkScanWorker(_db.ScopeFactory(), settings,
            new WatermarkPages(_db.ScopeFactory(), settings, _net, NullLogger<WatermarkPages>.Instance),
            _net, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), NullLogger<WatermarkScanWorker>.Instance, rewriting: rewriting);

        using (rewriting.Hold(seriesId))
        {
            Assert.Null(await worker.NextSeriesAsync(default));
        }

        Assert.Equal(seriesId, await worker.NextSeriesAsync(default));

        // Maki closed during a library import's rewrites: linked, but still owed the rest after the restart.
        db.Series.Single(s => s.Id == seriesId).PendingImportLink = PendingImportLink.LinkAndComicInfo;
        db.SaveChanges();
        Assert.Null(await worker.NextSeriesAsync(default));
    }

    [Fact]
    public async Task Progress_counts_searched_files_out_of_those_the_scan_covers()
    {
        var seriesId = _db.SeedSeries();
        using (var db = _db.NewContext())
        {
            var files = Enumerable.Range(1, 3)
                .Select(n => new ChapterFile { SeriesId = seriesId, RelativePath = $"S/c{n}.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = FileSize })
                .ToList();
            var unlinked = new ChapterFile { SeriesId = seriesId, RelativePath = "S/x.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = FileSize };
            db.ChapterFiles.AddRange([.. files, unlinked]);
            db.SaveChanges();
            db.Chapters.AddRange(files.Select((f, i) => new Chapter { SeriesId = seriesId, Number = i + 1, Language = "en", ChapterFileId = f.Id }));
            db.WatermarkScans.Add(new WatermarkScan
            {
                ChapterFileId = files[0].Id, SeriesId = seriesId, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = "", ScannedAtUtc = DateTime.UtcNow,
            });
            db.WatermarkScans.Add(new WatermarkScan
            {
                ChapterFileId = files[1].Id, SeriesId = seriesId, FileSize = FileSize + 1, Version = WatermarkScanWorker.Version, Hits = "", ScannedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var settings = new FakeAppSettings();
        var worker = new WatermarkScanWorker(_db.ScopeFactory(), settings,
            new WatermarkPages(_db.ScopeFactory(), settings, _net, NullLogger<WatermarkPages>.Instance),
            _net, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), NullLogger<WatermarkScanWorker>.Instance);

        Assert.Equal((1, 3), await worker.ProgressAsync(default));
        Assert.Null(worker.Current.Series);

        using (var db = _db.NewContext())
        {
            var second = db.WatermarkScans.Single(r => r.FileSize == FileSize + 1);
            second.FileSize = FileSize;
            db.SaveChanges();
        }

        WatermarkScanWorker.Signal();
        Assert.Equal((2, 3), await worker.ProgressAsync(default));

        // The settings page asks every few seconds, so what it shows of the marks is counted as seldom.
        Assert.Equal((0, 0), await worker.MarkedAsync(default));
        using (var db = _db.NewContext())
        {
            foreach (var row in db.WatermarkScans)
            {
                row.Hits = Mark;
            }

            db.SaveChanges();
        }

        Assert.Equal((0, 0), await worker.MarkedAsync(default));
        WatermarkScanWorker.Signal();
        Assert.Equal((1, 2), await worker.MarkedAsync(default));
    }

    [Fact]
    public async Task A_pass_holds_while_an_artifact_build_runs_and_reads_nothing()
    {
        var (seriesId, root, _) = Library(chapters: 2, pagesEach: 6);
        try
        {
            var gate = new Maki.Api.Jobs.ArtifactBuildGate(NullLogger<Maki.Api.Jobs.ArtifactBuildGate>.Instance);
            var lease = await gate.EnterAsync("test", default);
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), buildGate: gate);
            await worker.SetEnabledAsync(true, default);
            var scan = worker.ScanSeriesAsync(seriesId, default);

            var until = DateTime.UtcNow.AddSeconds(30);
            while (!worker.Current.Holding && DateTime.UtcNow < until)
            {
                await Task.Delay(25);
            }

            Assert.True(worker.Current.Holding);
            await Task.Delay(500);
            Assert.True(worker.Current.Holding);

            // The networks go while it waits, once: a reader may be using them too.
            Assert.Equal(1, _net.Releases);
            Assert.False(scan.IsCompleted);
            using (var db = _db.NewContext())
            {
                Assert.Empty(db.WatermarkScans.Where(r => r.SeriesId == seriesId).ToList());
            }

            // Turning the switch off ends the pass even while the build still holds the gate.
            await worker.SetEnabledAsync(false, default);
            await scan.WaitAsync(TimeSpan.FromSeconds(30));
            lease.Dispose();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>The shipped networks, except for the judge.</summary>
    private sealed class Judging(WatermarkNet net, float judged) : IWatermarkNet
    {
        public bool Available => net.Available;
        public Task<List<WatermarkFind>> FindAsync(byte[] page, int width, int height, CancellationToken ct) => net.FindAsync(page, width, height, ct);
        public Task LookAgainAsync(WatermarkCopies copies, int index, byte[] page, int width, int height, CancellationToken ct) => net.LookAgainAsync(copies, index, page, width, height, ct);
        public float Sure(NativeRaster page, WatermarkBox find) => judged;
        public (WatermarkInk Ink, int X, int Y)? Learn(WatermarkCutouts cutouts, CancellationToken ct) => net.Learn(cutouts, ct);
        public bool Restore(Span<byte> rgb, int width, int height, IReadOnlyList<WatermarkSpot> spots, int? pageHeight = null) => net.Restore(rgb, width, height, spots, pageHeight);
        public bool ReleaseIfIdle(TimeSpan idleFor) => net.ReleaseIfIdle(idleFor);
    }

    /// <summary>
    /// The shipped networks on the invented chapter, from the archive to a served page. The same four copies are a
    /// logo of the comic's own when the judge says so of them.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0.1f)]
    public async Task A_pass_learns_the_mark_a_chapter_repeats_and_pages_are_cleaned_with_it(float? judged)
    {
        var (seriesId, root, files) = Library(chapters: 1, pagesEach: 0);
        try
        {
            var bytes = Enumerable.Range(1, 5).Select(i => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "watermarks", i + ".webp"))).ToList();
            using (var zip = System.IO.Compression.ZipFile.Open(files[0].Path, System.IO.Compression.ZipArchiveMode.Update))
            {
                for (var i = 0; i < bytes.Count; i++)
                {
                    using var entry = zip.CreateEntry($"{i + 1:000}.webp", System.IO.Compression.CompressionLevel.NoCompression).Open();
                    entry.Write(bytes[i]);
                }
            }

            using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), net: judged is { } sure ? new Judging(net, sure) : net);
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            var scan = db.WatermarkScans.Single(r => r.SeriesId == seriesId);
            if (judged is not null)
            {
                Assert.Equal("", scan.Hits);
                Assert.Null(scan.Inks);
                return;
            }

            Assert.NotNull(scan.Inks);
            var ink = Assert.Single(WatermarkInk.Unpack(scan.Inks));
            Assert.InRange(ink.Width, 200, 260);
            var hits = scan.Hits.Split(';').Select(h => h.Split(':')).OrderBy(h => h[0]).ToList();
            Assert.Equal(["0", "1", "2", "3"], hits.Select(h => h[0]));
            Assert.All(hits, h => Assert.Equal("0", h[5]));

            var pages = await PagesAsync(enabled: true);
            Assert.NotNull(await pages.CleanAsync(files[0].FileId, scan.FileSize, 1, bytes[1], default));
            Assert.Equal(ink.Colour, Assert.Single(_net.Spots).Ink!.Colour);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_pass_stores_where_the_marks_are_and_does_not_search_a_file_twice()
    {
        var (seriesId, root, files) = Library(chapters: 2, pagesEach: 6);
        try
        {
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            var scans = db.WatermarkScans.Where(r => r.SeriesId == seriesId).ToDictionary(r => r.ChapterFileId, r => r.Hits);
            Assert.Equal(files.Select(f => f.FileId).Order(), scans.Keys.Order());
            Assert.All(scans.Values, hits => Assert.Equal(string.Join(';', new[] { 0, 1, 3, 4 }.Select(p => $"{p}:310:45:40:10")), hits));
            Assert.Equal(12, _net.Pages);

            await worker.ScanSeriesAsync(seriesId, default);
            Assert.Equal(12, _net.Pages);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>Finds in one place on four pages stay though the judge is not sure of them, unless it is sure that they are art.</summary>
    [Theory]
    [InlineData(0.4f, 4)]
    [InlineData(0.1f, 0)]
    public async Task What_a_comic_repeats_in_one_place_is_not_a_mark(float judged, int kept)
    {
        var (seriesId, root, _) = Library(chapters: 1, pagesEach: 6);
        try
        {
            _net.Judged = judged;
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            Assert.Equal(kept, db.WatermarkScans.Single(r => r.SeriesId == seriesId).Hits.Split(';', StringSplitOptions.RemoveEmptyEntries).Length);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_page_that_moves_is_not_searched()
    {
        var (seriesId, root, files) = Library(chapters: 1, pagesEach: 6);
        try
        {
            using (var still = NetVips.Image.NewFromBuffer(MarkedPage().EncodePng()))
            using (var frames = NetVips.Image.Arrayjoin([still, still.Invert()], across: 1))
            using (var paged = frames.Mutate(m => m.Set(NetVips.GValue.GIntType, "page-height", still.Height)))
            using (var zip = System.IO.Compression.ZipFile.Open(files[0].Path, System.IO.Compression.ZipArchiveMode.Update))
            {
                using var entry = zip.CreateEntry("007.webp").Open();
                entry.Write(paged.WebpsaveBuffer(lossless: true));
            }

            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            Assert.Equal(6, _net.Pages);
            Assert.DoesNotContain("6:", db.WatermarkScans.Single().Hits);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Pages_that_overtake_each_other_are_stored_in_their_order()
    {
        var (seriesId, root, _) = Library(chapters: 1, pagesEach: 6);
        try
        {
            _net.Hold = number => Task.Delay(number % 2 * 60);
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            Assert.Equal(string.Join(';', new[] { 0, 1, 3, 4 }.Select(p => $"{p}:310:45:40:10")), db.WatermarkScans.Single().Hits);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_stopped_pass_ends_after_the_pages_it_has_out_and_stores_nothing()
    {
        var (seriesId, root, _) = Library(chapters: 1, pagesEach: 6);
        try
        {
            using var gate = new SemaphoreSlim(0);
            _net.Hold = _ => gate.WaitAsync();
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            var scan = worker.ScanSeriesAsync(seriesId, default);
            var until = DateTime.UtcNow.AddSeconds(30);
            while (Volatile.Read(ref _net.Pages) < 2 && DateTime.UtcNow < until)
            {
                await Task.Delay(25);
            }

            Assert.Equal(2, _net.Pages);
            await worker.SetEnabledAsync(false, default);
            gate.Release();
            await Task.Delay(300);
            Assert.False(scan.IsCompleted);

            gate.Release();
            await scan.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(2, _net.Pages);
            using var db = _db.NewContext();
            Assert.Empty(db.WatermarkScans.ToList());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_file_the_search_fails_on_does_not_hold_up_the_others()
    {
        var (seriesId, root, files) = Library(chapters: 3, pagesEach: 6);
        try
        {
            // The newest file is searched first.
            _net.Hold = number => number == 1 ? throw new ArgumentOutOfRangeException(nameof(number)) : Task.CompletedTask;
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            Assert.Equal([files[0].FileId, files[1].FileId], db.WatermarkScans.Select(r => r.ChapterFileId).ToList().Order());
            Assert.Null(await worker.NextSeriesAsync(default));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_page_is_not_cleaned_with_the_marks_of_a_later_search()
    {
        var packed = WatermarkInk.Pack([new WatermarkInk(40, 10, new byte[1200], new byte[400])]);
        var file = Seed("0:310:45:40:10:0:310:45", packed);
        var pages = await PagesAsync(enabled: true);
        var asked = pages.Current(file, FileSize)!;
        using (var db = _db.NewContext())
        {
            db.WatermarkScans.Single().ScannedAtUtc = DateTime.UtcNow.AddMilliseconds(5);
            db.SaveChanges();
        }

        Assert.Null(await pages.CleanAsync(asked, file, 0, MarkedPage().EncodePng(), default));

        await pages.ReloadAsync(default);
        Assert.NotNull(await pages.CleanAsync(file, FileSize, 0, MarkedPage().EncodePng(), default));
        Assert.False(pages.ReleaseIfIdle(TimeSpan.FromMinutes(1)));
        Assert.True(pages.ReleaseIfIdle(TimeSpan.Zero));
        Assert.False(pages.ReleaseIfIdle(TimeSpan.Zero));
    }

    [Fact]
    public async Task Marks_are_only_held_while_the_switch_is_on()
    {
        var file = Seed(Mark);
        var pages = await PagesAsync(enabled: false);
        Assert.Equal(0, pages.MarkedFiles);

        WatermarkScan row;
        using (var db = _db.NewContext())
        {
            row = db.WatermarkScans.Single();
        }

        pages.Update(row);
        Assert.Equal(0, pages.MarkedFiles);

        await pages.ReloadAsync(default);
        pages.SetEnabled(true);
        Assert.StartsWith("-w", pages.Suffix(file, FileSize));

        pages.SetEnabled(false);
        Assert.Equal(0, pages.MarkedFiles);
    }

    [Fact]
    public async Task A_file_searched_while_the_marks_are_read_keeps_its_new_answer()
    {
        var file = Seed(Mark);
        WatermarkPages? pages = null;
        var scopes = new HookedScopes(_db.ScopeFactory(), () => pages!.Update(new WatermarkScan
        {
            ChapterFileId = file, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = "7:1:2:3:4", ScannedAtUtc = DateTime.UtcNow,
        }));
        pages = new WatermarkPages(scopes, new FakeAppSettings(), _net, NullLogger<WatermarkPages>.Instance);

        await pages.ReloadAsync(default);
        pages.SetEnabled(true);

        Assert.True(pages.Applies(file, FileSize, 7));
        Assert.False(pages.Applies(file, FileSize, 0));
    }

    private sealed class HookedScopes(IServiceScopeFactory inner, Action before) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            before();
            return inner.CreateScope();
        }
    }

    [Fact]
    public async Task A_strip_of_which_one_mark_could_not_be_taken_out_is_served_as_it_is()
    {
        const int tall = 17000;
        var file = Seed("0:310:300:40:10;0:310:9000:40:10");
        var page = new Raster(Width, tall, FakeWatermarkNet.Art, 3);
        Stamp(page, 310, 300);
        Stamp(page, 310, 9000);
        var pages = await PagesAsync(enabled: true);
        var jpeg = page.EncodeJpeg(95);

        _net.RestoresLeft = 1;
        Assert.Null(await pages.CleanAsync(file, FileSize, 0, jpeg, default));
        _net.RestoresLeft = 2;
        Assert.NotNull(await pages.CleanAsync(file, FileSize, 0, jpeg, default));
    }

    [Fact]
    public async Task A_missing_model_leaves_every_file_unsearched()
    {
        var (seriesId, root, _) = Library(chapters: 1, pagesEach: 3);
        try
        {
            _net.Available = false;
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            Assert.Empty(db.WatermarkScans.ToList());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

public class WatermarkPagesScanTests : WatermarkPagesTestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scanned_archives_leave_the_page_cache_unless_a_reader_had_them(bool marks)
    {
        var (seriesId, root, files) = Library(chapters: 3, pagesEach: 4, marks);
        try
        {
            var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
            await using (await archives.OpenPageAsync(files[1].Path, "001.png", default, forReader: false))
            {
            }

            var dropped = new List<string>();
            var worker = Worker(archives, path =>
            {
                lock (dropped)
                {
                    dropped.Add(path);
                }
            });
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            Assert.Equal(marks ? 3 : 0, db.WatermarkScans.Count(s => s.SeriesId == seriesId && s.Hits != ""));
            Assert.Equal(
                files.Where((_, i) => i != 1).Select(f => Path.GetFullPath(f.Path)).Order(),
                dropped.Select(Path.GetFullPath).Order());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Hits_round_trip_through_the_stored_text()
    {
        var text = WatermarkPages.Format([new(3, new WatermarkBox(300, 41, 90, 20, 0.8f)), new(3, new WatermarkBox(300, 900, 90, 20), 1, 298, -4), new(5, new WatermarkBox(1, 2, 3, 4), 0, 1, 2, Size: new WatermarkSize(9120, 3, 0))]);
        Assert.Equal("3:300:41:90:20;3:300:900:90:20:1:298:-4;5:1:2:3:4:0:1:2:9120:3:0", text);

        var file = Seed("");
        var pages = await PagesAsync(enabled: true);
        Assert.Equal("", pages.Suffix(file, FileSize));
        pages.Update(new WatermarkScan { ChapterFileId = file, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = text, ScannedAtUtc = DateTime.UtcNow });
        Assert.Equal([new WatermarkHit(3, new WatermarkBox(300, 41, 90, 20)), new WatermarkHit(3, new WatermarkBox(300, 900, 90, 20), 1, 298, -4)], pages.Current(file, FileSize)!.Pages[3]);
        Assert.Equal([new WatermarkHit(5, new WatermarkBox(1, 2, 3, 4), 0, 1, 2, Size: new WatermarkSize(9120, 3, 0))], pages.Current(file, FileSize)!.Pages[5]);
        Assert.True(pages.Applies(file, FileSize, 5));
        pages.Update(new WatermarkScan { ChapterFileId = file, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = "", ScannedAtUtc = DateTime.UtcNow });
        Assert.False(pages.Applies(file, FileSize, 3));

        // What the version before stored is no box, and its rows are not read at all.
        pages.Update(new WatermarkScan { ChapterFileId = file, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = "3:7:300:41", ScannedAtUtc = DateTime.UtcNow });
        Assert.Equal("", pages.Suffix(file, FileSize));
    }

    [Fact]
    public async Task CleanToNativeAsync_returns_cleaned_upright_srgb_raster_without_webp_round_trip()
    {
        var file = Seed(Mark);
        var pages = await PagesAsync(enabled: true);
        var marked = MarkedPage();
        var png = marked.EncodePng();
        using var native = await pages.CleanToNativeAsync(file, FileSize, 0, png, default);
        Assert.NotNull(native);
        Assert.Equal((Width, Height, 3), (native!.Width, native.Height, native.Bands));
        AssertArt(native.Span, Centre);

        // Unmarked page, disabled switch, and alpha page all return null.
        Assert.Null(await pages.CleanToNativeAsync(file, FileSize, 1, png, default));
        var rgba = new Raster(Width, Height, new Rgba(90, 140, 200, 128), 4).EncodePng();
        Assert.Null(await pages.CleanToNativeAsync(file, FileSize, 0, rgba, default));
        pages.SetEnabled(false);
        Assert.Null(await pages.CleanToNativeAsync(file, FileSize, 0, png, default));

        // An EXIF-rotated page (orientation 6 = 90 deg CW) is cleaned in stored coordinates then returned upright.
        await pages.ReloadAsync(default);
        pages.SetEnabled(true);
        using var raw = NetVips.Image.NewFromMemory(marked.Pixels, Width, Height, 3, NetVips.Enums.BandFormat.Uchar);
        using var srgb = raw.Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
        using var tagged = srgb.Mutate(m => m.Set(NetVips.GValue.GIntType, "orientation", 6));
        var rotatedJpeg = tagged.JpegsaveBuffer(q: 95);
        using var upright = await pages.CleanToNativeAsync(file, FileSize, 0, rotatedJpeg, default);
        Assert.NotNull(upright);
        Assert.Equal((Height, Width, 3), (upright!.Width, upright.Height, upright.Bands));
        // Stored (x=330, y=50) rotated 90 deg CW maps to upright (ux = Height - 1 - 50, uy = 330).
        AssertArt(upright.Span, 330 * upright.Width + (Height - 1 - 50));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpscaleWorker_passes_the_cleaned_page_and_skips_one_that_could_not_be_cleaned(bool cleans)
    {
        var dir = Path.Combine(Path.GetTempPath(), "maki-wm-upscale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var png = MarkedPage().EncodePng();
            var cbz = Path.Combine(dir, "c1.cbz");
            using (var zip = System.IO.Compression.ZipFile.Open(cbz, System.IO.Compression.ZipArchiveMode.Create))
            {
                using var entry = zip.CreateEntry("001.png").Open();
                entry.Write(png);
            }

            var cbzSize = new FileInfo(cbz).Length;
            var seriesId = _db.SeedSeries();
            int fileId;
            using (var db = _db.NewContext())
            {
                var cf = new ChapterFile { SeriesId = seriesId, RelativePath = "c1.cbz", Size = cbzSize, SourceName = "test", DateAdded = DateTime.UtcNow };
                db.ChapterFiles.Add(cf);
                db.SaveChanges();
                fileId = cf.Id;
                db.WatermarkScans.Add(new WatermarkScan
                {
                    ChapterFileId = fileId,
                    SeriesId = seriesId,
                    FileSize = cbzSize,
                    Version = WatermarkScanWorker.Version,
                    Hits = Mark,
                    ScannedAtUtc = DateTime.UtcNow,
                });
                db.SaveChanges();
            }

            var pages = await PagesAsync(enabled: true, cleans ? null : new FakeWatermarkNet { CannotRestore = true });
            var marks = pages.Current(fileId, cbzSize);
            Assert.NotNull(marks);

            var paths = new Maki.Api.Configuration.AppPaths(dir);
            var settings = new FakeAppSettings()
                .Set(Maki.Core.Configuration.SettingKeys.UpscalingEnabled, "true")
                .Set(Maki.Core.Configuration.SettingKeys.UpscalingModels, "span-s");
            var catalog = new Maki.Api.Services.Upscaling.UpscaleModelCatalog();
            var store = Maki.Api.Tests.Upscaling.UpscaleTestKit.StoreWithSpanS(paths, settings, catalog);
            var cache = new Maki.Api.Services.Upscaling.UpscaleCache(paths, settings, NullLogger<Maki.Api.Services.Upscaling.UpscaleCache>.Instance);
            var queue = new Maki.Api.Services.Upscaling.UpscaleQueue();
            var broadcaster = new Maki.Api.Tests.Upscaling.RecordingBroadcaster();

            byte[]? seenBytes = null;
            string? skip = null;
            (int W, int H, int Bands, byte R, byte G, byte B)? seenNative = null;
            var fakeUpscaler = new CapturingUpscaler((bytes, run) =>
            {
                seenBytes = bytes;
                skip = run.Decoded?.SkipReason;
                var nr = run.Decoded?.NativeSource;
                if (nr is not null)
                {
                    var centre = Centre * 3;
                    seenNative = (nr.Width, nr.Height, nr.Bands, nr.Span[centre], nr.Span[centre + 1], nr.Span[centre + 2]);
                }
            });

            var slice = new ReaderService.PageSlice(7, fileId, cbz, cbzSize, ["001.png"], 0, 1, 99);
            var key = new Maki.Api.Services.Upscaling.UpscaleWorkKey(fileId, slice.ArchiveVersion, 0, "span-s", marks!.Suffix);
            queue.Replace(1, 7, "span-s", [new Maki.Api.Services.Upscaling.UpscaleRequestItem(key, new Maki.Api.Services.Upscaling.UpscaleTarget(7, 0), slice)]);

            var worker = new Maki.Api.Services.Upscaling.UpscaleWorker(
                queue, cache, fakeUpscaler, store,
                new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
                paths, settings, broadcaster,
                NullLogger<Maki.Api.Services.Upscaling.UpscaleWorker>.Instance,
                watermarks: pages);

            Assert.True(await worker.RunOnceAsync(default));
            await worker.Finishing;

            Assert.Equal(cleans ? null : Maki.Core.Images.Upscaling.UpscaleReasons.InferenceFailed, skip);
            if (!cleans)
            {
                return;
            }

            Assert.NotNull(seenBytes);
            Assert.Equal(png, seenBytes);
            Assert.NotNull(seenNative);
            Assert.Equal((Width, Height, 3), (seenNative!.Value.W, seenNative.Value.H, seenNative.Value.Bands));
            Assert.InRange(seenNative.Value.R, (byte)80, (byte)100);
            Assert.InRange(seenNative.Value.G, (byte)130, (byte)150);
            Assert.InRange(seenNative.Value.B, (byte)190, (byte)210);
            Assert.NotNull(cache.TryGet(key));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private sealed class CapturingUpscaler(Action<byte[], Maki.Core.Images.Upscaling.UpscaleRun> onStart)
        : Maki.Core.Images.Upscaling.IPageUpscaler
    {
        public Task<Maki.Core.Images.Upscaling.UpscaleResult> UpscaleAsync(byte[] page, string modelId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Maki.Core.Images.Upscaling.PendingUpscale> StartAsync(
            byte[] page, string modelId, Maki.Core.Images.Upscaling.UpscaleRun run, CancellationToken ct)
        {
            onStart(page, run);
            return Task.FromResult(Maki.Core.Images.Upscaling.PendingUpscale.Done(
                Maki.Core.Images.Upscaling.UpscaleResult.Ready(
                    new Maki.Core.Images.Upscaling.UpscaledImage([1, 2, 3], "webp", Width * 2, Height * 2, 3))));
        }

        public Task<Maki.Core.Images.Upscaling.DecodedPage?> DecodeAsync(byte[] page, CancellationToken ct) =>
            Task.FromResult<Maki.Core.Images.Upscaling.DecodedPage?>(null);

        public void ReleaseModel(Maki.Api.Services.Upscaling.UpscaleModelId id) { }
    }
}
