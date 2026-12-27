using System.Collections.Concurrent;
using Maki.Api.Services;
using Maki.Api.Services.Watermarks;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public abstract class WatermarkPagesTestBase : IDisposable
{
    protected const int Width = 400;
    protected const int Height = 200;
    protected const long FileSize = 12345;
    private protected readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>A 60 x 20 box with a solid 40 x 10 stamp at opacity 0.4 in its middle.</summary>
    protected static WatermarkTemplate Template()
    {
        const int w = 60, h = 20;
        var n = w * h;
        var (ay, dy, du, dv, noise) = (new float[n], new float[n], new float[n], new float[n], new float[n]);
        var support = new bool[n];
        // The stamp colour (200, 40, 60) in libwebp's YUV, luma with its offset, chroma centred.
        var y = 0.2569f * 200 + 0.5044f * 40 + 0.0980f * 60 + 16;
        var u = -0.1483f * 200 - 0.2911f * 40 + 0.4394f * 60;
        var v = 0.4394f * 200 - 0.3680f * 40 - 0.0715f * 60;
        for (var r = 5; r < 15; r++)
        {
            for (var c = 10; c < 50; c++)
            {
                var p = r * w + c;
                ay[p] = 0.4f;
                dy[p] = 0.4f * y;
                du[p] = 0.4f * u;
                dv[p] = 0.4f * v;
                noise[p] = 1f;
                support[p] = true;
            }
        }

        return new WatermarkTemplate
        {
            Width = w, Height = h, PageWidth = Width, Left = 300, Mark = (10, 5, 40, 10),
            AY = ay, DY = dy, DU = du, DV = dv, Noise = noise, Support = support,
        };
    }

    protected (int FileId, int StampId) Seed(string hits)
    {
        var seriesId = _db.SeedSeries();
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = "S/c1.cbz", SourceName = "test", DateAdded = DateTime.UtcNow, Size = FileSize };
        db.ChapterFiles.Add(file);
        var stamp = new WatermarkStamp { SeriesId = seriesId, PageWidth = Width, Template = Template().Serialize(), Version = WatermarkScanWorker.Version };
        db.WatermarkStamps.Add(stamp);
        db.SaveChanges();
        db.WatermarkScans.Add(new WatermarkScan
        {
            ChapterFileId = file.Id, SeriesId = seriesId, FileSize = FileSize, Version = WatermarkScanWorker.Version,
            Hits = hits.Replace("S", stamp.Id.ToString()), ScannedAtUtc = DateTime.UtcNow,
        });
        db.SaveChanges();
        return (file.Id, stamp.Id);
    }

    protected async Task<WatermarkPages> PagesAsync(bool enabled)
    {
        var settings = new FakeAppSettings();
        if (enabled)
        {
            settings.Set(SettingKeys.WatermarkRemoval, "true");
        }

        var pages = new WatermarkPages(_db.ScopeFactory(), settings, NullLogger<WatermarkPages>.Instance);
        await pages.StartAsync(default);
        return pages;
    }

    protected const int PageW = 800;
    protected const int PageH = 320;
    protected const int StampX = 560;

    private static readonly ConcurrentDictionary<(int Chapters, int PagesEach, bool Stamps), (byte[] ZipBytes, int[] Stamped)[]> CachedLibraries = new();

    /// <summary>
    /// A page on white, black, a flat colour, a gradient or noise, with a few dark strokes and, when
    /// stamped, a seven-letter two-colour stamp at opacity 0.45 in a fixed column, saved as WebP.
    /// </summary>
    protected static byte[] StampedPage(Random random, int n, bool stamped, out int top)
    {
        var rgb = new byte[PageW * PageH * 3];
        var (r, g, b) = (random.Next(40, 220), random.Next(40, 220), random.Next(40, 220));
        var ground = n % 7;
        for (var y = 0; y < PageH; y++)
        {
            for (var x = 0; x < PageW; x++)
            {
                var i = (y * PageW + x) * 3;
                (int, int, int) c = ground switch
                {
                    0 or 1 or 2 => (255, 255, 255),
                    3 => (0, 0, 0),
                    4 => (r, g, b),
                    5 => (r * y / PageH + 20, g * (PageH - y) / PageH + 20, b),
                    _ => (Math.Clamp(r + random.Next(-12, 13), 0, 255), Math.Clamp(g + random.Next(-12, 13), 0, 255), Math.Clamp(b + random.Next(-12, 13), 0, 255)),
                };
                (rgb[i], rgb[i + 1], rgb[i + 2]) = ((byte)c.Item1, (byte)c.Item2, (byte)c.Item3);
            }
        }

        for (var k = 0; k < 4; k++)
        {
            var (y0, x0) = (random.Next(0, PageH - 4), random.Next(0, 400));
            for (var y = y0; y < y0 + 3; y++)
            {
                for (var x = x0; x < x0 + 120; x++)
                {
                    var i = (y * PageW + x) * 3;
                    rgb[i] = rgb[i + 1] = rgb[i + 2] = 20;
                }
            }
        }

        top = random.Next(20, PageH - 50);
        if (stamped)
        {
            for (var y = 0; y < 30; y++)
            {
                for (var x = 0; x < 168; x++)
                {
                    var (letter, lx) = (x / 24, x % 24);
                    var bar = lx < 18 && (lx < 5 || lx >= 13 || (letter % 2 == 0 ? y < 6 || (y >= 12 && y < 18) : y >= 24));
                    if (!bar)
                    {
                        continue;
                    }

                    var (cr, cg, cb) = x < 84 ? (235, 90, 110) : (250, 250, 250);
                    var i = ((top + y) * PageW + StampX + x) * 3;
                    rgb[i] = (byte)MathF.Round(0.55f * rgb[i] + 0.45f * cr);
                    rgb[i + 1] = (byte)MathF.Round(0.55f * rgb[i + 1] + 0.45f * cg);
                    rgb[i + 2] = (byte)MathF.Round(0.55f * rgb[i + 2] + 0.45f * cb);
                }
            }
        }

        var raster = new Raster(PageW, PageH, 3);
        rgb.CopyTo(raster.Pixels, 0);
        return raster.EncodeWebp(85);
    }

    /// <summary>A library of stamped chapters on disk; every sixth page is left unmarked.</summary>
    protected (int SeriesId, string Root, List<(int FileId, string Path, HashSet<int> Stamped)> Files) Library(int chapters, int pagesEach, bool stamps = true)
    {
        var cached = CachedLibraries.GetOrAdd((chapters, pagesEach, stamps), static key =>
        {
            var (chCount, pCount, hasStamps) = key;
            var random = new Random(3);
            var rawPages = new (byte[] Rgb, bool Marked)[chCount * pCount];
            for (var c = 1; c <= chCount; c++)
            {
                for (var p = 0; p < pCount; p++)
                {
                    var marked = hasStamps && p % 6 != 5;
                    rawPages[(c - 1) * pCount + p] = (BuildPageRgb(random, c * pCount + p, marked), marked);
                }
            }

            var encoded = new byte[rawPages.Length][];
            Parallel.For(0, rawPages.Length, idx =>
            {
                var raster = new Raster(PageW, PageH, 3);
                rawPages[idx].Rgb.CopyTo(raster.Pixels, 0);
                encoded[idx] = raster.EncodeWebp(85);
            });

            var zips = new (byte[] ZipBytes, int[] Stamped)[chCount];
            for (var c = 0; c < chCount; c++)
            {
                var stamped = new List<int>();
                using var ms = new MemoryStream();
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (var p = 0; p < pCount; p++)
                    {
                        var idx = c * pCount + p;
                        using var entry = zip.CreateEntry($"{p + 1:000}.webp", System.IO.Compression.CompressionLevel.NoCompression).Open();
                        entry.Write(encoded[idx]);
                        if (rawPages[idx].Marked)
                        {
                            stamped.Add(p);
                        }
                    }
                }

                zips[c] = (ms.ToArray(), [.. stamped]);
            }

            return zips;
        });

        var root = Path.Combine(Path.GetTempPath(), "maki-watermarks-" + Guid.NewGuid().ToString("N"));
        using var db = _db.NewContext();
        var folder = new RootFolder { Path = root };
        db.RootFolders.Add(folder);
        db.SaveChanges();
        var series = new Series { Title = "S", SortTitle = "s", FolderName = "S", RootFolderId = folder.Id };
        db.Series.Add(series);
        db.SaveChanges();

        var files = new List<(int, string, HashSet<int>)>();
        Directory.CreateDirectory(Path.Combine(root, "S"));
        for (var c = 1; c <= chapters; c++)
        {
            var path = Path.Combine(root, "S", $"c{c}.cbz");
            var (zipBytes, stamped) = cached[c - 1];
            File.WriteAllBytes(path, zipBytes);

            var file = new ChapterFile
            {
                SeriesId = series.Id, RelativePath = $"S/c{c}.cbz", Size = zipBytes.Length, SourceName = "test",
                DateAdded = DateTime.UtcNow.AddMinutes(c),
            };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = c, Language = "en", ChapterFileId = file.Id });
            db.SaveChanges();
            files.Add((file.Id, path, [.. stamped]));
        }

        return (series.Id, root, files);
    }

    protected static byte[] BuildPageRgb(Random random, int n, bool stamped)
    {
        var rgb = new byte[PageW * PageH * 3];
        var (r, g, b) = (random.Next(40, 220), random.Next(40, 220), random.Next(40, 220));
        var ground = n % 7;
        for (var y = 0; y < PageH; y++)
        {
            for (var x = 0; x < PageW; x++)
            {
                var i = (y * PageW + x) * 3;
                (int, int, int) c = ground switch
                {
                    0 or 1 or 2 => (255, 255, 255),
                    3 => (0, 0, 0),
                    4 => (r, g, b),
                    5 => (r * y / PageH + 20, g * (PageH - y) / PageH + 20, b),
                    _ => (Math.Clamp(r + random.Next(-12, 13), 0, 255), Math.Clamp(g + random.Next(-12, 13), 0, 255), Math.Clamp(b + random.Next(-12, 13), 0, 255)),
                };
                (rgb[i], rgb[i + 1], rgb[i + 2]) = ((byte)c.Item1, (byte)c.Item2, (byte)c.Item3);
            }
        }

        for (var k = 0; k < 4; k++)
        {
            var (y0, x0) = (random.Next(0, PageH - 4), random.Next(0, 400));
            for (var y = y0; y < y0 + 3; y++)
            {
                for (var x = x0; x < x0 + 120; x++)
                {
                    var i = (y * PageW + x) * 3;
                    rgb[i] = rgb[i + 1] = rgb[i + 2] = 20;
                }
            }
        }

        var top = random.Next(20, PageH - 50);
        if (stamped)
        {
            for (var y = 0; y < 30; y++)
            {
                for (var x = 0; x < 168; x++)
                {
                    var (letter, lx) = (x / 24, x % 24);
                    var bar = lx < 18 && (lx < 5 || lx >= 13 || (letter % 2 == 0 ? y < 6 || (y >= 12 && y < 18) : y >= 24));
                    if (!bar)
                    {
                        continue;
                    }

                    var (cr, cg, cb) = x < 84 ? (235, 90, 110) : (250, 250, 250);
                    var i = ((top + y) * PageW + StampX + x) * 3;
                    rgb[i] = (byte)MathF.Round(0.55f * rgb[i] + 0.45f * cr);
                    rgb[i + 1] = (byte)MathF.Round(0.55f * rgb[i + 1] + 0.45f * cg);
                    rgb[i + 2] = (byte)MathF.Round(0.55f * rgb[i + 2] + 0.45f * cb);
                }
            }
        }

        return rgb;
    }

    protected WatermarkScanWorker Worker(
        ReaderArchiveCache archives, Action<string>? dropCache = null, Maki.Api.Jobs.ArtifactBuildGate? buildGate = null)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped(sp => new ReaderService(sp.GetRequiredService<Maki.Data.MakiDbContext>(), archives, null!, null!,
            new ReadingSessionService(sp.GetRequiredService<Maki.Data.MakiDbContext>()), NullLogger<ReaderService>.Instance));
        var scopes = services.BuildServiceProvider().GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        var settings = new FakeAppSettings();
        return new WatermarkScanWorker(scopes, settings, new WatermarkPages(scopes, settings, NullLogger<WatermarkPages>.Instance),
            archives, NullLogger<WatermarkScanWorker>.Instance, buildGate: buildGate)
        {
            QuietPoll = TimeSpan.FromMilliseconds(25),
            DropCache = dropCache ?? (_ => { }),
        };
    }
}

public class WatermarkPagesTests : WatermarkPagesTestBase
{

    [Fact]
    public async Task Page_versions_change_only_for_marked_files_while_the_switch_is_on()
    {
        var (file, _) = Seed("2:S:300:40");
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
    public async Task A_marked_page_is_served_with_the_stamp_taken_out()
    {
        var (file, _) = Seed("0:S:300:40");
        var pages = await PagesAsync(enabled: true);
        var template = Template();
        var clean = new Raster(Width, Height, new Rgba(90, 140, 200), 3);
        var marked = clean.Clone();
        for (var r = 0; r < template.Height; r++)
        {
            for (var c = 0; c < template.Width; c++)
            {
                if (!template.Support[r * template.Width + c])
                {
                    continue;
                }

                var i = ((40 + r) * Width + 300 + c) * 3;
                marked.Pixels[i] = (byte)(0.6 * marked.Pixels[i] + 0.4 * 200);
                marked.Pixels[i + 1] = (byte)(0.6 * marked.Pixels[i + 1] + 0.4 * 40);
                marked.Pixels[i + 2] = (byte)(0.6 * marked.Pixels[i + 2] + 0.4 * 60);
            }
        }

        var served = await pages.CleanAsync(file, FileSize, 0, marked.EncodePng(), default);

        Assert.NotNull(served);
        Assert.Equal("image/webp", served.Value.ContentType);
        Assert.Equal(ImageFormat.Webp, ImageCodec.DetectFormat(served.Value.Bytes));
        var back = Raster.Decode(served.Value.Bytes, 3);
        var centre = ((40 + 10) * Width + 300 + 30) * 3;
        Assert.InRange(back.Pixels[centre], 80, 100);
        Assert.InRange(back.Pixels[centre + 2], 190, 210);
        Assert.Null(await pages.CleanAsync(file, FileSize, 1, marked.EncodePng(), default));

        // Cached templates go once no page was cleaned for the window, and come back on the next page.
        Assert.Equal(1, pages.CachedTemplates);
        Assert.False(pages.ForgetTemplatesIfIdle(TimeSpan.FromMinutes(15)));
        Assert.Equal(1, pages.CachedTemplates);
        Assert.True(pages.ForgetTemplatesIfIdle(TimeSpan.Zero));
        Assert.Equal(0, pages.CachedTemplates);
        Assert.False(pages.ForgetTemplatesIfIdle(TimeSpan.Zero));
        var again = await pages.CleanAsync(file, FileSize, 0, marked.EncodePng(), default);
        Assert.Equal(served.Value.Bytes, again!.Value.Bytes);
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
            new WatermarkPages(_db.ScopeFactory(), settings, NullLogger<WatermarkPages>.Instance),
            new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), NullLogger<WatermarkScanWorker>.Instance, rewriting: rewriting);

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
            new WatermarkPages(_db.ScopeFactory(), settings, NullLogger<WatermarkPages>.Instance),
            new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), NullLogger<WatermarkScanWorker>.Instance);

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
            await Task.Delay(300);
            Assert.True(worker.Current.Holding);
            Assert.False(scan.IsCompleted);
            using (var db = _db.NewContext())
            {
                Assert.Empty(db.WatermarkLearnings.Where(l => l.SeriesId == seriesId).ToList());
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

    [Fact]
    public async Task A_pass_learns_the_stamp_from_the_files_and_finds_it_on_their_pages()
    {
        var (seriesId, root, files) = Library(chapters: 4, pagesEach: 12);
        try
        {
            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(seriesId, default);

            using var db = _db.NewContext();
            var stamp = Assert.Single(db.WatermarkStamps.Where(s => s.SeriesId == seriesId).ToList());
            Assert.Equal(PageW, stamp.PageWidth);
            var scans = db.WatermarkScans.Where(r => r.SeriesId == seriesId).ToDictionary(r => r.ChapterFileId);
            var found = 0;
            foreach (var (fileId, _, stamped) in files)
            {
                var hits = scans[fileId].Hits.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(h => h.Split(':')).ToList();
                Assert.All(hits, h => Assert.Contains(int.Parse(h[0]), stamped));
                Assert.Equal(hits.Count, hits.Select(h => h[0]).Distinct().Count());
                found += hits.Count;
            }

            var total = files.Sum(f => f.Stamped.Count);
            Assert.True(found >= total * 9 / 10, $"found {found} of {total}");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

public class WatermarkPagesScanTests : WatermarkPagesTestBase
{
    private static readonly Lazy<(List<byte[]> Pages, List<Raster> Decoded)> CachedScanPages = new(() =>
    {
        var random = new Random(5);
        var raw = Enumerable.Range(0, 48).Select(n => BuildPageRgb(random, n, n % 6 != 5)).ToArray();
        var encoded = new byte[raw.Length][];
        Parallel.For(0, raw.Length, i =>
        {
            var raster = new Raster(PageW, PageH, 3);
            raw[i].CopyTo(raster.Pixels, 0);
            encoded[i] = raster.EncodeWebp(85);
        });
        var decoded = new Raster[raw.Length];
        Parallel.For(0, raw.Length, i => decoded[i] = Raster.Decode(encoded[i], 3));
        return ([.. encoded], [.. decoded]);
    });

    [Fact]
    public void The_scan_finds_on_the_stamp_columns_what_it_finds_on_the_whole_page()
    {
        var (pages, decoded) = CachedScanPages.Value;
        var learner = decoded.Select((r, n) => new WatermarkPage(n / 6, r.Pixels, r.Width, r.Height)).ToList();
        var learned = WatermarkLearner.Fit(learner, WatermarkLearner.Discover(learner)[0]).Template!;
        var small = Template();
        var elsewhere = new WatermarkTemplate
        {
            Width = small.Width, Height = small.Height, PageWidth = PageW, Left = 100, Mark = small.Mark,
            AY = small.AY, DY = small.DY, DU = small.DU, DV = small.DV, Noise = small.Noise, Support = small.Support,
        };
        var finders = new[] { (1, learned), (2, elsewhere), (3, small) }
            .Select(f => (f.Item1, f.Item2, new WatermarkFinder(f.Item2)))
            .ToList();

        var found = 0;
        for (var n = 0; n < pages.Count; n++)
        {
            var whole = decoded[n];
            var expected = finders
                .SelectMany(f => f.Item3.Find(whole.Pixels, whole.Width, whole.Height)
                    .Select(h => new WatermarkPages.Hit(f.Item1, h.X - f.Item2.Mark.X, h.Y - f.Item2.Mark.Y)))
                .ToList();
            found += expected.Count;
            Assert.Equal(expected, WatermarkScanWorker.Find(pages[n], PageW, finders));
        }

        Assert.True(found >= 36, $"found {found}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scanned_archives_leave_the_page_cache_unless_a_reader_had_them(bool stamps)
    {
        var (seriesId, root, files) = Library(chapters: 3, pagesEach: 8, stamps);
        try
        {
            var archives = new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance);
            await using (await archives.OpenPageAsync(files[1].Path, "001.webp", default, forReader: false))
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
            Assert.Equal(stamps ? 1 : 0, db.WatermarkStamps.Count(s => s.SeriesId == seriesId));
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
        var text = WatermarkPages.Format([(3, new WatermarkPages.Hit(7, 300, 41)), (3, new WatermarkPages.Hit(7, 300, 900)), (5, new WatermarkPages.Hit(8, 1, 2))]);
        Assert.Equal("3:7:300:41;3:7:300:900;5:8:1:2", text);

        var (file, _) = Seed("");
        var pages = await PagesAsync(enabled: true);
        Assert.Equal("", pages.Suffix(file, FileSize));
        pages.Update(new WatermarkScan { ChapterFileId = file, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = text, ScannedAtUtc = DateTime.UtcNow });
        Assert.True(pages.Applies(file, FileSize, 3));
        Assert.True(pages.Applies(file, FileSize, 5));
        pages.Update(new WatermarkScan { ChapterFileId = file, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = "", ScannedAtUtc = DateTime.UtcNow });
        Assert.False(pages.Applies(file, FileSize, 3));

        pages.Update(new WatermarkScan { ChapterFileId = file, FileSize = FileSize, Version = WatermarkScanWorker.Version, Hits = text, ScannedAtUtc = DateTime.UtcNow });
        pages.Forget([file]);
        Assert.Equal("", pages.Suffix(file, FileSize));
    }
}

public class WatermarkPagesTallTests : WatermarkPagesTestBase
{
    [Fact]
    public async Task Tall_webtoon_strips_learn_find_and_clean_stamps_across_band_boundaries()
    {
        const int stripH = 2400;
        int[][] pageStampYs =
        [
            [24, 795, 1015, 1607, 1815],
            [24, 807, 1020, 1600, 1820],
        ];
        var root = Path.Combine(Path.GetTempPath(), "maki-watermarks-tall-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var db = _db.NewContext();
            var folder = new RootFolder { Path = root };
            db.RootFolders.Add(folder);
            db.SaveChanges();
            var series = new Series { Title = "Tall", SortTitle = "tall", FolderName = "Tall", RootFolderId = folder.Id };
            db.Series.Add(series);
            db.SaveChanges();

            var rng = new Random(19);
            var files = new List<(int FileId, long Size, byte[] FirstPage, byte[] FirstClean)>();
            for (var c = 1; c <= 2; c++)
            {
                var path = Path.Combine(root, "Tall", $"c{c}.cbz");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                byte[]? firstMarked = null, firstClean = null;
                using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
                {
                    for (var p = 0; p < 4; p++)
                    {
                        var rgb = new byte[PageW * stripH * 3];
                        for (var b = 0; b < 6; b++)
                        {
                            var y0 = b * 400;
                            var ground = (c * 24 + p * 6 + b) % 7;
                            var (r, g, bl) = ((byte)rng.Next(40, 220), (byte)rng.Next(40, 220), (byte)rng.Next(40, 220));
                            for (var y = y0; y < y0 + 400; y++)
                            {
                                var row = y * PageW * 3;
                                if (ground is 0 or 1 or 2) Array.Fill(rgb, (byte)255, row, PageW * 3);
                                else if (ground == 3) Array.Clear(rgb, row, PageW * 3);
                                else
                                {
                                    for (var x = 0; x < PageW; x++)
                                    {
                                        rgb[row + x * 3] = r;
                                        rgb[row + x * 3 + 1] = g;
                                        rgb[row + x * 3 + 2] = bl;
                                    }
                                }
                            }
                        }

                        var clean = (byte[])rgb.Clone();
                        foreach (var sy in pageStampYs[p % pageStampYs.Length])
                        {
                            for (var y = 0; y < 30; y++)
                            {
                                for (var x = 0; x < 168; x++)
                                {
                                    var (letter, lx) = (x / 24, x % 24);
                                    var bar = lx < 18 && (lx < 5 || lx >= 13 || (letter % 2 == 0 ? y < 6 || (y >= 12 && y < 18) : y >= 24));
                                    if (!bar) continue;
                                    var (cr, cg, cb) = x < 84 ? (235, 90, 110) : (250, 250, 250);
                                    var i = ((sy + y) * PageW + StampX + x) * 3;
                                    rgb[i] = (byte)MathF.Round(0.55f * rgb[i] + 0.45f * cr);
                                    rgb[i + 1] = (byte)MathF.Round(0.55f * rgb[i + 1] + 0.45f * cg);
                                    rgb[i + 2] = (byte)MathF.Round(0.55f * rgb[i + 2] + 0.45f * cb);
                                }
                            }
                        }

                        var raster = new Raster(PageW, stripH, 3);
                        rgb.CopyTo(raster.Pixels, 0);
                        var webp = raster.EncodeWebp(85);
                        if (p == 0)
                        {
                            firstMarked = webp;
                            firstClean = clean;
                        }

                        using var entry = zip.CreateEntry($"{p + 1:000}.webp", System.IO.Compression.CompressionLevel.NoCompression).Open();
                        entry.Write(webp);
                    }
                }

                var size = new FileInfo(path).Length;
                var file = new ChapterFile { SeriesId = series.Id, RelativePath = $"Tall/c{c}.cbz", Size = size, SourceName = "test", DateAdded = DateTime.UtcNow.AddMinutes(c) };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                db.Chapters.Add(new Chapter { SeriesId = series.Id, Number = c, Language = "en", ChapterFileId = file.Id });
                db.SaveChanges();
                files.Add((file.Id, size, firstMarked!, firstClean!));
            }

            var worker = Worker(new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance));
            await worker.SetEnabledAsync(true, default);
            await worker.ScanSeriesAsync(series.Id, default);

            using var checkDb = _db.NewContext();
            Assert.Single(checkDb.WatermarkStamps.Where(s => s.SeriesId == series.Id).ToList());
            var scans = checkDb.WatermarkScans.Where(r => r.SeriesId == series.Id).ToDictionary(r => r.ChapterFileId);
            foreach (var f in files)
            {
                var hits = scans[f.FileId].Hits.Split(';', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(4 * pageStampYs[0].Length, hits.Length);
            }

            var wmPages = await PagesAsync(enabled: true);
            var cleaned = await wmPages.CleanAsync(files[0].FileId, files[0].Size, 0, files[0].FirstPage, default);
            Assert.NotNull(cleaned);
            Assert.Equal("image/webp", cleaned.Value.ContentType);
            using var decodedClean = Raster.DecodeNative(cleaned.Value.Bytes);
            using var decodedMarked = Raster.DecodeNative(files[0].FirstPage);
            double beforeErr = 0, afterErr = 0;
            var nPx = 0;
            foreach (var sy in pageStampYs[0])
            {
                for (var y = sy; y < sy + 30; y++)
                {
                    for (var x = StampX; x < StampX + 168; x++)
                    {
                        var i = (y * PageW + x) * 3;
                        for (var c = 0; c < 3; c++)
                        {
                            beforeErr += Math.Abs(decodedMarked.Span[i + c] - files[0].FirstClean[i + c]);
                            afterErr += Math.Abs(decodedClean.Span[i + c] - files[0].FirstClean[i + c]);
                            nPx++;
                        }
                    }
                }
            }

            Assert.True(afterErr < beforeErr / 4, $"error {beforeErr / nPx:F1} -> {afterErr / nPx:F1}");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DecodeBands_propagates_callback_exceptions_and_skips_corrupt_images()
    {
        var valid = new Raster(400, 120, new Rgba(255, 255, 255), 3).EncodePng(compression: 1);
        Assert.Throws<InvalidOperationException>(() =>
            WatermarkScanWorker.DecodeBands(valid, 400, 120, WatermarkLearner.BandHeight, WatermarkLearner.BandOverlap,
                (_, _, _, _, _) => throw new InvalidOperationException("learner bug"), default));

        Assert.False(WatermarkScanWorker.DecodeBands([1, 2, 3, 4], 400, 120, WatermarkLearner.BandHeight, WatermarkLearner.BandOverlap,
            (_, _, _, _, _) => { }, default));
    }

    [Fact]
    public async Task CleanToNativeAsync_returns_cleaned_upright_srgb_raster_without_webp_round_trip()
    {
        var (file, _) = Seed("0:S:300:40");
        var pages = await PagesAsync(enabled: true);
        var template = Template();
        var clean = new Raster(Width, Height, new Rgba(90, 140, 200), 3);
        var marked = clean.Clone();
        for (var r = 0; r < template.Height; r++)
        {
            for (var c = 0; c < template.Width; c++)
            {
                if (!template.Support[r * template.Width + c])
                {
                    continue;
                }

                var i = ((40 + r) * Width + 300 + c) * 3;
                marked.Pixels[i] = (byte)(0.6 * marked.Pixels[i] + 0.4 * 200);
                marked.Pixels[i + 1] = (byte)(0.6 * marked.Pixels[i + 1] + 0.4 * 40);
                marked.Pixels[i + 2] = (byte)(0.6 * marked.Pixels[i + 2] + 0.4 * 60);
            }
        }

        var png = marked.EncodePng();
        using var native = await pages.CleanToNativeAsync(file, FileSize, 0, png, default);
        Assert.NotNull(native);
        Assert.Equal((Width, Height, 3), (native!.Width, native.Height, native.Bands));
        var centre = ((40 + 10) * Width + 300 + 30) * 3;
        Assert.InRange(native.Span[centre], 80, 100);
        Assert.InRange(native.Span[centre + 1], 130, 150);
        Assert.InRange(native.Span[centre + 2], 190, 210);

        // Unmarked page, disabled switch, and alpha page all return null.
        Assert.Null(await pages.CleanToNativeAsync(file, FileSize, 1, png, default));
        var rgba = new Raster(Width, Height, new Rgba(90, 140, 200, 128), 4).EncodePng();
        Assert.Null(await pages.CleanToNativeAsync(file, FileSize, 0, rgba, default));
        pages.SetEnabled(false);
        Assert.Null(await pages.CleanToNativeAsync(file, FileSize, 0, png, default));

        // An EXIF-rotated page (orientation 6 = 90 deg CW) is cleaned in stored coordinates then returned upright.
        pages.SetEnabled(true);
        using var raw = NetVips.Image.NewFromMemory(marked.Pixels, Width, Height, 3, NetVips.Enums.BandFormat.Uchar);
        using var srgb = raw.Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
        using var tagged = srgb.Mutate(m => m.Set(NetVips.GValue.GIntType, "orientation", 6));
        var rotatedJpeg = tagged.JpegsaveBuffer(q: 95);
        using var upright = await pages.CleanToNativeAsync(file, FileSize, 0, rotatedJpeg, default);
        Assert.NotNull(upright);
        Assert.Equal((Height, Width, 3), (upright!.Width, upright.Height, upright.Bands));
        // Stored (x=330, y=50) rotated 90 deg CW maps to upright (ux = Height - 1 - 50, uy = 330).
        var uOff = (330 * upright.Width + (Height - 1 - 50)) * 3;
        Assert.InRange(upright.Span[uOff], 80, 100);
        Assert.InRange(upright.Span[uOff + 1], 130, 150);
        Assert.InRange(upright.Span[uOff + 2], 190, 210);
    }

    [Fact]
    public async Task UpscaleWorker_passes_cleaned_native_raster_directly_without_webp_reencode()
    {
        var dir = Path.Combine(Path.GetTempPath(), "maki-wm-upscale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var template = Template();
            var clean = new Raster(Width, Height, new Rgba(90, 140, 200), 3);
            var marked = clean.Clone();
            for (var r = 0; r < template.Height; r++)
            {
                for (var c = 0; c < template.Width; c++)
                {
                    if (!template.Support[r * template.Width + c])
                    {
                        continue;
                    }

                    var i = ((40 + r) * Width + 300 + c) * 3;
                    marked.Pixels[i] = (byte)(0.6 * marked.Pixels[i] + 0.4 * 200);
                    marked.Pixels[i + 1] = (byte)(0.6 * marked.Pixels[i + 1] + 0.4 * 40);
                    marked.Pixels[i + 2] = (byte)(0.6 * marked.Pixels[i + 2] + 0.4 * 60);
                }
            }

            var png = marked.EncodePng();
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
                var stamp = new WatermarkStamp { SeriesId = seriesId, PageWidth = Width, Template = template.Serialize(), Version = WatermarkScanWorker.Version };
                db.WatermarkStamps.Add(stamp);
                db.SaveChanges();
                fileId = cf.Id;
                db.WatermarkScans.Add(new WatermarkScan
                {
                    ChapterFileId = fileId,
                    SeriesId = seriesId,
                    FileSize = cbzSize,
                    Version = WatermarkScanWorker.Version,
                    Hits = $"0:{stamp.Id}:300:40",
                    ScannedAtUtc = DateTime.UtcNow,
                });
                db.SaveChanges();
            }

            var pages = await PagesAsync(enabled: true);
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
            (int W, int H, int Bands, byte R, byte G, byte B)? seenNative = null;
            var fakeUpscaler = new CapturingUpscaler((bytes, run) =>
            {
                seenBytes = bytes;
                var nr = run.Decoded?.NativeSource;
                if (nr is not null)
                {
                    var centre = ((40 + 10) * nr.Width + 300 + 30) * 3;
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
