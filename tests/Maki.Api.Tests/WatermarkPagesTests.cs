using Maki.Api.Services;
using Maki.Api.Services.Watermarks;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class WatermarkPagesTests : IDisposable
{
    private const int Width = 400;
    private const int Height = 200;
    private const long FileSize = 12345;
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>A 60 x 20 box with a solid 40 x 10 stamp at opacity 0.4 in its middle.</summary>
    private static WatermarkTemplate Template()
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

    private (int FileId, int StampId) Seed(string hits)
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

    private async Task<WatermarkPages> PagesAsync(bool enabled)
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
