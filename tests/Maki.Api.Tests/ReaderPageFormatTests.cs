using System.IO.Compression;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Api.Services.Watermarks;
using Maki.Core.Entities;
using Maki.Core.Images;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The reader's page endpoint for pages a browser may not decode: JPEG XL sent as it is to a browser that
/// says it decodes JPEG XL and as WebP to one that does not, and grid AVIF as WebP to a browser that asks
/// with <c>avif=nogrid</c> (Firefox).
/// </summary>
public sealed class ReaderPageFormatTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-reader-jxl-config", Guid.NewGuid().ToString("N"));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maki-reader-jxl-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppPaths _paths;

    public ReaderPageFormatTests()
    {
        Directory.CreateDirectory(_root);
        _paths = new AppPaths(_configDir);
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_configDir)) Directory.Delete(_configDir, recursive: true);
    }

    private static bool Skipped => !JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1";

    internal static byte[] JxlPage(int width = 120, int height = 180)
    {
        var rgb = new byte[width * height * 3];
        for (var i = 0; i < rgb.Length; i++) rgb[i] = (byte)(i * 7);
        return JpegXl.Encode(rgb, width, height, 3, PageConversionSettings.Distance(PageConversionStop.High), ImageCodec.PageJpegXlEffort);
    }

    private int SeedChapter(params (string Name, byte[] Bytes)[] pages)
    {
        var cbz = Path.Combine(_root, "Chapter.cbz");
        using (var archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            foreach (var (name, bytes) in pages)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }

        using var db = _db.NewContext();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        db.SaveChanges();
        var series = new Series { Title = "Jxl", SortTitle = "jxl", FolderName = "", RootFolderId = root.Id };
        db.Series.Add(series);
        db.SaveChanges();
        var file = new ChapterFile
        {
            SeriesId = series.Id, RelativePath = "Chapter.cbz", Size = new FileInfo(cbz).Length, SourceName = "test",
            DateAdded = DateTime.UtcNow, ImageFormat = "jxl"
        };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = series.Id, Number = 1, Language = "en", ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private static ReaderService Reader(Maki.Data.MakiDbContext db) =>
        new(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!,
            new ReadingSessionService(db), NullLogger<ReaderService>.Instance);

    private ReaderController Controller(Maki.Data.MakiDbContext db, Action<HttpRequest>? request = null, WatermarkPages? watermarks = null)
    {
        var http = new DefaultHttpContext();
        request?.Invoke(http.Request);
        return new ReaderController(new TestLocalizer(), db, Reader(db),
            new ReaderThumbnailCache(_paths, Reader(db), NullLogger<ReaderThumbnailCache>.Instance),
            null!, null!, null!, null!, _paths, null!, null!, null!, watermarks)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    [Fact]
    public async Task A_jpeg_xl_page_goes_out_as_it_is_to_a_browser_that_accepts_it()
    {
        if (Skipped) return;
        var jxl = JxlPage();
        var chapterId = SeedChapter(("001.jxl", jxl));
        using var db = _db.NewContext();

        var accepted = Controller(db, r => r.Headers.Accept = "image/jxl,image/avif,image/webp,*/*;q=0.8");
        var direct = Assert.IsType<FileStreamResult>(await accepted.Page(chapterId, 0, default));
        Assert.Equal("image/jxl", direct.ContentType);
        Assert.EndsWith("-0-jxl\"", direct.EntityTag!.Tag.ToString());
        Assert.Equal("Accept", accepted.Response.Headers.Vary.ToString());

        var flagged = Controller(db, r => r.QueryString = new QueryString("?jxl=1"));
        Assert.Equal("image/jxl", Assert.IsType<FileStreamResult>(await flagged.Page(chapterId, 0, default)).ContentType);
    }

    [Fact]
    public async Task A_browser_without_jpeg_xl_gets_webp_under_its_own_etag()
    {
        if (Skipped) return;
        var chapterId = SeedChapter(("001.jxl", JxlPage()));
        using var db = _db.NewContext();

        var controller = Controller(db, r => r.Headers.Accept = "image/avif,image/webp,image/*,*/*;q=0.8");
        var converted = Assert.IsType<FileContentResult>(await controller.Page(chapterId, 0, default));

        Assert.Equal("image/webp", converted.ContentType);
        Assert.Equal(new ImageHeader(120, 180, ImageFormat.Webp), ImageCodec.Identify(converted.FileContents));
        Assert.EndsWith("-0-webp\"", converted.EntityTag!.Tag.ToString());
        Assert.Equal("Accept", controller.Response.Headers.Vary.ToString());

        var refused = Controller(db, r => r.Headers.Accept = "image/jxl;q=0, image/webp");
        Assert.Equal("image/webp", Assert.IsType<FileContentResult>(await refused.Page(chapterId, 0, default)).ContentType);
    }

    [Fact]
    public async Task A_marked_page_that_could_not_be_cleaned_still_goes_out_as_webp_and_is_not_kept()
    {
        if (Skipped) return;
        var chapterId = SeedChapter(("001.jxl", JxlPage()));
        using var db = _db.NewContext();
        var file = db.ChapterFiles.Single();
        db.WatermarkScans.Add(new WatermarkScan
        {
            ChapterFileId = file.Id, SeriesId = file.SeriesId, FileSize = file.Size, Version = WatermarkScanWorker.Version,
            Hits = "0:10:10:40:10", ScannedAtUtc = DateTime.UtcNow,
        });
        db.SaveChanges();
        var pages = new WatermarkPages(_db.ScopeFactory(), new FakeAppSettings().Set(Maki.Core.Configuration.SettingKeys.WatermarkRemoval, "true"),
            new FakeWatermarkNet { CannotRestore = true }, NullLogger<WatermarkPages>.Instance);
        await pages.StartAsync(default);

        var controller = Controller(db, r => r.Headers.Accept = "image/webp,*/*;q=0.8", pages);
        var sent = Assert.IsType<FileContentResult>(await controller.Page(chapterId, 0, default));

        Assert.Equal("image/webp", sent.ContentType);
        Assert.EndsWith("-0-webp\"", sent.EntityTag!.Tag.ToString());
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Other_pages_keep_their_type_their_etag_and_no_vary()
    {
        var jpeg = new Raster(64, 48, bands: 3).EncodeJpeg(80);
        var chapterId = SeedChapter(("001.jpg", jpeg));
        using var db = _db.NewContext();

        var controller = Controller(db);
        var page = Assert.IsType<FileStreamResult>(await controller.Page(chapterId, 0, default));

        Assert.Equal("image/jpeg", page.ContentType);
        Assert.EndsWith("-0\"", page.EntityTag!.Tag.ToString());
        Assert.Equal("", controller.Response.Headers.Vary.ToString());
    }

    /// <summary>For finding where chapters start: the whole file's pages, wherever its chapters are cut.</summary>
    [Fact]
    public async Task A_page_is_served_by_its_position_in_the_file()
    {
        var pages = Enumerable.Range(1, 3).Select(i => new Raster(60 + i, 48, bands: 3).EncodeJpeg(80)).ToArray();
        SeedChapter(("001.jpg", pages[0]), ("002.jpg", pages[1]), ("003.jpg", pages[2]));
        using var db = _db.NewContext();
        var file = db.ChapterFiles.Single();
        file.ChapterMarks = "3|1:0,2:1";
        db.SaveChanges();
        var files = new ChapterMarksService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), null!, null!,
            NullLogger<ChapterMarksService>.Instance);

        var controller = Controller(db);
        var sent = Assert.IsType<FileStreamResult>(await controller.FilePage(file.Id, 2, files, default));
        using var bytes = new MemoryStream();
        await sent.FileStream.CopyToAsync(bytes);

        Assert.Equal(pages[2], bytes.ToArray());
        Assert.IsType<NotFoundResult>(await controller.FilePage(file.Id, 3, files, default));
        Assert.IsType<NotFoundResult>(await controller.FilePage(file.Id + 1, 0, files, default));
    }

    [Fact]
    public async Task A_page_that_does_not_decode_is_sent_as_stored()
    {
        byte[] broken = [0xFF, 0x0A, 1, 2, 3, 4];
        var page = await JpegXlPages.TranscodeAsync(new MemoryStream(broken), default);

        Assert.Null(page.Bytes);
        await using var stored = page.Stored!;
        using var sent = new MemoryStream();
        await stored.CopyToAsync(sent);
        Assert.Equal(broken, sent.ToArray());
        Assert.Equal("image/jxl", page.ContentType);
    }

    [Fact]
    public async Task A_page_that_does_not_convert_is_never_cached_under_the_webp_etag()
    {
        var chapterId = SeedChapter(("001.jxl", [0xFF, 0x0A, 1, 2, 3, 4]));
        using var db = _db.NewContext();

        var controller = Controller(db, r =>
        {
            r.Headers.Accept = "image/webp,*/*;q=0.8";
            r.QueryString = new QueryString("?v=ignored");
        });
        var sent = Assert.IsType<FileStreamResult>(await controller.Page(chapterId, 0, default));

        Assert.Equal("image/jxl", sent.ContentType);
        Assert.Null(sent.EntityTag);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    /// <summary>A page large enough that AVIF encodes it as a grid, and one small enough to stay a single frame.</summary>
    private static (byte[] Grid, byte[] Single) AvifSamples()
    {
        var grid = ImageCodec.EncodePage(new Raster(720, 4200, bands: 3).EncodeJpeg(80), PageEncoding.Avif, 70, out _)!;
        var single = ImageCodec.EncodePage(new Raster(120, 180, bands: 3).EncodeJpeg(80), PageEncoding.Avif, 70, out _)!;
        Assert.True(ImageCodec.IsAvifGrid(grid));
        Assert.False(ImageCodec.IsAvifGrid(single));
        return (grid, single);
    }

    [Fact]
    public async Task A_grid_avif_goes_out_as_webp_to_a_browser_that_cannot_decode_grids()
    {
        var (grid, single) = AvifSamples();
        var chapterId = SeedChapter(("001.avif", grid), ("002.avif", single));
        using var db = _db.NewContext();

        var flagged = Controller(db, r => r.QueryString = new QueryString("?avif=nogrid"));
        var converted = Assert.IsType<FileContentResult>(await flagged.Page(chapterId, 0, default));
        Assert.Equal("image/webp", converted.ContentType);
        Assert.Equal(new ImageHeader(720, 4200, ImageFormat.Webp), ImageCodec.Identify(converted.FileContents));
        Assert.EndsWith("-0-nogrid\"", converted.EntityTag!.Tag.ToString());

        var kept = Assert.IsType<FileStreamResult>(await flagged.Page(chapterId, 1, default));
        Assert.Equal("image/avif", kept.ContentType);
        await using (var keptStream = kept.FileStream)
        {
            using var ms = new MemoryStream();
            await keptStream.CopyToAsync(ms);
            Assert.Equal(single, ms.ToArray());
        }

        var stored = Assert.IsType<FileStreamResult>(await Controller(db).Page(chapterId, 0, default));
        Assert.Equal("image/avif", stored.ContentType);
        Assert.EndsWith("-0\"", stored.EntityTag!.Tag.ToString());
    }

    [Fact]
    public async Task A_browser_without_avif_gets_every_avif_page_as_webp()
    {
        var (_, single) = AvifSamples();
        var chapterId = SeedChapter(("001.avif", single));
        using var db = _db.NewContext();

        var controller = Controller(db, r => r.QueryString = new QueryString("?avif=none"));
        var converted = Assert.IsType<FileContentResult>(await controller.Page(chapterId, 0, default));

        Assert.Equal("image/webp", converted.ContentType);
        Assert.EndsWith("-0-noavif\"", converted.EntityTag!.Tag.ToString());
    }

    [Fact]
    public async Task A_corrupt_avif_under_noavif_is_sent_as_stored_without_etag()
    {
        byte[] broken = [0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f', 1, 2, 3, 4, 5, 6, 7, 8];
        var chapterId = SeedChapter(("001.avif", broken));
        using var db = _db.NewContext();

        var controller = Controller(db, r =>
        {
            r.QueryString = new QueryString("?avif=none&v=ignored");
        });
        var sent = Assert.IsType<FileStreamResult>(await controller.Page(chapterId, 0, default));

        Assert.Equal("image/avif", sent.ContentType);
        Assert.Null(sent.EntityTag);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        await using (var s = sent.FileStream)
        {
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            Assert.Equal(broken, ms.ToArray());
        }
    }

    [Fact]
    public async Task The_avif_flag_leaves_other_pages_alone()
    {
        var jpeg = new Raster(64, 48, bands: 3).EncodeJpeg(80);
        var chapterId = SeedChapter(("001.jpg", jpeg));
        using var db = _db.NewContext();

        var page = Assert.IsType<FileStreamResult>(
            await Controller(db, r => r.QueryString = new QueryString("?avif=none")).Page(chapterId, 0, default));

        Assert.Equal("image/jpeg", page.ContentType);
        Assert.EndsWith("-0\"", page.EntityTag!.Tag.ToString());
    }

    [Fact]
    public void Representation_follows_the_entry_and_what_the_client_takes()
    {
        Assert.Equal(("image/jxl", "-jxl"), JpegXlPages.Representation("001.jxl", true));
        Assert.Equal(("image/webp", "-webp"), JpegXlPages.Representation("001.JXL", false));
        Assert.Equal(("image/avif", ""), JpegXlPages.Representation("001.avif", false));
    }
}
