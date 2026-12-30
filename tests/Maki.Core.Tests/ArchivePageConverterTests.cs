using System.IO.Compression;
using Maki.Core.Images;
using Maki.Core.Quality;
using Maki.Core.Reading;

namespace Maki.Core.Tests;

public class ArchivePageConverterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-page-conversion-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly PageConversionSettings Webp = new(PageConversionFormat.Webp, PageConversionStop.Balanced, false);
    private static readonly PageConversionSettings Avif = new(PageConversionFormat.Avif, PageConversionStop.Compact, false);

    /// <summary>Gradients with fine grain, which a JPEG at 95 stores at several bits per pixel.</summary>
    internal static Raster Scan(int width, int height, int seed)
    {
        var image = new Raster(width, height, bands: 3);
        var random = new Random(seed);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var grain = random.Next(24);
            var tone = (byte)Math.Clamp((x + y) * 200 / (width + height) + grain, 0, 255);
            image[x, y] = new Rgba(tone, tone, tone);
        }

        return image;
    }

    /// <summary>Flat panels and black strokes, the shape of a cleaned PNG page.</summary>
    internal static Raster LineArt(int width, int height, int seed)
    {
        var image = new Raster(width, height, new Rgba(255, 255, 255), bands: 3);
        var random = new Random(seed);
        for (var i = 0; i < 4000; i++)
        {
            var (x, y) = (random.Next(width - 40), random.Next(height - 4));
            var length = random.Next(4, 40);
            for (var dx = 0; dx < length; dx++)
            for (var dy = 0; dy < 2; dy++)
                image[x + dx, y + dy] = new Rgba(0, 0, 0);
        }

        return image;
    }

    private const string ComicInfo = "<?xml version=\"1.0\"?><ComicInfo><Series>Test</Series></ComicInfo>";

    private string Cbz(string name, params (string Name, byte[] Bytes)[] entries)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryName, bytes) in entries)
        {
            using var stream = zip.CreateEntry(entryName, CompressionLevel.NoCompression).Open();
            stream.Write(bytes);
        }

        return path;
    }

    private static byte[] Xml => System.Text.Encoding.UTF8.GetBytes(ComicInfo);

    [Fact]
    public async Task Jpeg_pages_become_webp_and_everything_else_is_copied_as_it_was()
    {
        var source = Cbz("ch1.cbz",
            ("ComicInfo.xml", Xml),
            ("001.jpg", Scan(360, 540, 1).EncodeJpeg(95)),
            ("002.jpg", Scan(360, 540, 2).EncodeJpeg(95)));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        Assert.Equal(("jpg", "webp", 2, 0), (result.SourceFormat, result.ResultFormat, result.PagesConverted, result.PagesKept));
        Assert.Equal(new FileInfo(source).Length - new FileInfo(target).Length, result.SavedBytes);
        Assert.True(result.ResultBytes < result.SourceBytes / 2, $"{result.ResultBytes} of {result.SourceBytes}");

        using var zip = ZipFile.OpenRead(target);
        Assert.Equal(["ComicInfo.xml", "001.webp", "002.webp"], zip.Entries.Select(e => e.FullName));
        using (var reader = new StreamReader(zip.GetEntry("ComicInfo.xml")!.Open()))
        {
            Assert.Equal(ComicInfo, reader.ReadToEnd());
        }

        Assert.Equal(["001.webp", "002.webp"], CbzReader.PageNames(zip));
        Assert.False(File.Exists(target + ".partial"));
        Assert.Equal("webp", ChapterFileMeasurer.MeasureArchive(target, 0, CancellationToken.None).ImageFormat);
    }

    [Fact]
    public async Task A_png_page_kept_lossless_becomes_lossless_webp_with_the_same_pixels_even_when_avif_is_chosen()
    {
        var art = LineArt(600, 800, 4);
        var png = art.EncodePng(compression: 1);
        Assert.True(png.Length > PageConversion.MinPageBytes, $"fixture is only {png.Length} bytes");
        var source = Cbz("ch1.cbz", ("001.png", png));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Avif with { PngLossless = true }, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        using var zip = ZipFile.OpenRead(target);
        using var stream = zip.GetEntry("001.webp")!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var decoded = Raster.Decode(buffer.ToArray());
        Assert.Equal(art.Pixels, decoded.Bands == 3 ? decoded.Pixels : WithoutAlpha(decoded));
    }

    [Theory]
    [InlineData(PageConversionFormat.Webp, ".webp")]
    [InlineData(PageConversionFormat.Avif, ".avif")]
    public void A_png_page_goes_lossy_in_the_chosen_format_at_a_lossy_stop(PageConversionFormat format, string extension)
    {
        var png = Scan(360, 540, 20).EncodePng(compression: 1);

        var page = PageConversion.Convert(png, ".png", new PageConversionSettings(format, PageConversionStop.High, false));

        Assert.True(page.Converted, page.Skipped?.ToString());
        Assert.Equal(extension, page.Extension);
        Assert.Equal("png", page.SourceFormat);
    }

    [Fact]
    public void At_lossless_a_png_goes_to_lossless_webp_and_a_jpeg_is_kept()
    {
        var lossless = new PageConversionSettings(PageConversionFormat.Avif, PageConversionStop.Lossless, false);
        var jpeg = Scan(360, 540, 21).EncodeJpeg(95);
        var art = LineArt(600, 800, 22);

        var kept = PageConversion.Convert(jpeg, ".jpg", lossless);
        var png = PageConversion.Convert(art.EncodePng(compression: 1), ".png", lossless);

        Assert.Equal(PageSkip.Lossless, kept.Skipped);
        Assert.Same(jpeg, kept.Bytes);
        Assert.Equal(".webp", png.Extension);
        var decoded = Raster.Decode(png.Bytes);
        Assert.Equal(art.Pixels, decoded.Bands == 3 ? decoded.Pixels : WithoutAlpha(decoded));
    }

    private static byte[] WithoutAlpha(Raster raster) =>
        [.. raster.Pixels.Where((_, i) => i % 4 != 3)];

    [Fact]
    public async Task Pages_already_compact_animated_or_tiny_are_left_alone_and_the_file_is_not_rewritten()
    {
        var webp = Scan(360, 540, 5).EncodeWebp(80);
        var tiny = new Raster(40, 40, bands: 3).EncodeJpeg(80);
        var apng = AnimatedPng(LineArt(600, 800, 6).EncodePng(compression: 1));
        var source = Cbz("ch1.cbz", ("001.webp", webp), ("002.jpg", tiny), ("003.png", apng));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.NotSmaller, result.Outcome);
        Assert.Equal(0, result.SavedBytes);
        Assert.Equal(1, result.Skipped[PageSkip.AlreadyCompact]);
        Assert.Equal(1, result.Skipped[PageSkip.TooSmall]);
        Assert.Equal(1, result.Skipped[PageSkip.Animated]);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    /// <summary>An acTL chunk right after IHDR is all it takes for a reader to treat the PNG as an animation.</summary>
    private static byte[] AnimatedPng(byte[] png)
    {
        byte[] acTl = [0, 0, 0, 8, (byte)'a', (byte)'c', (byte)'T', (byte)'L', 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0];
        const int afterIhdr = 8 + 25;
        return [.. png[..afterIhdr], .. acTl, .. png[afterIhdr..]];
    }

    [Fact]
    public async Task A_jpeg_that_comes_out_larger_is_kept_and_the_file_left_as_it_was()
    {
        var source = Cbz("ch1.cbz", ("001.jpg", Scan(600, 900, 8).EncodeJpeg(40)));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target,
            new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false), CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.NotSmaller, result.Outcome);
        Assert.Equal(1, result.Skipped[PageSkip.NotSmaller]);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task A_page_that_does_not_decode_leaves_the_file_for_the_health_scan()
    {
        var broken = Scan(600, 900, 9).EncodeJpeg(95)[..20_000];
        var source = Cbz("ch1.cbz", ("001.jpg", Scan(600, 900, 10).EncodeJpeg(95)), ("002.jpg", broken));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Unreadable, result.Outcome);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    [Fact]
    public async Task A_new_extension_that_collides_with_another_entry_is_refused()
    {
        var source = Cbz("ch1.cbz",
            ("001.jpg", Scan(600, 900, 11).EncodeJpeg(95)),
            ("001.webp", Scan(600, 900, 12).EncodeWebp(80)));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.NamesConflict, result.Outcome);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Volume_page_names_keep_their_chapter_markers_and_order()
    {
        var source = Cbz("v01.cbz",
            ("Series - c001 (v01) - p000.jpg", Scan(600, 900, 13).EncodeJpeg(95)),
            ("Series - c001 (v01) - p001.png", LineArt(900, 1300, 14).EncodePng()),
            ("Series - c002 (v01) - p002.jpg", Scan(600, 900, 15).EncodeJpeg(95)));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp with { PngLossless = true }, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        Assert.Equal("mixed", result.SourceFormat);
        using var zip = ZipFile.OpenRead(target);
        Assert.Equal(
            ["Series - c001 (v01) - p000.webp", "Series - c001 (v01) - p001.webp", "Series - c002 (v01) - p002.webp"],
            CbzReader.PageNames(zip));
    }

    [Fact]
    public async Task Pages_encoded_in_parallel_are_written_in_source_order()
    {
        var entries = Enumerable.Range(0, ImageWorkGate.Parallelism * 3)
            .Select(i => ($"{i:000}.jpg", Scan(600, 900, 100 + i).EncodeJpeg(95)))
            .ToList();
        entries.Insert(4, ("ComicInfo.xml", "<ComicInfo />"u8.ToArray()));
        var source = Cbz("ch1.cbz", [.. entries]);
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        using var zip = ZipFile.OpenRead(target);
        Assert.Equal(
            entries.Select(e => e.Item1.Replace(".jpg", ".webp")),
            zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task The_probe_answers_from_pages_encoded_together()
    {
        static (string, byte[])[] Pages(int seed, int quality) =>
            [.. Enumerable.Range(0, 6).Select(i => ($"{i:000}.jpg", Scan(600, 900, seed + i).EncodeJpeg(quality)))];

        var high = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false);
        var broken = Pages(320, 95);
        broken[2] = ("002.jpg", broken[2].Item2[..20_000]);

        Assert.True(await ArchivePageConverter.ProbeAsync(Cbz("shrinks.cbz", Pages(300, 95)), Avif, CancellationToken.None));
        Assert.False(await ArchivePageConverter.ProbeAsync(Cbz("stays.cbz", Pages(310, 95)),
            new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.Lossless, false), CancellationToken.None));
        Assert.True(await ArchivePageConverter.ProbeAsync(Cbz("broken.cbz", broken), high, CancellationToken.None));
    }

    [Fact]
    public async Task The_probe_hands_its_converted_pages_to_the_full_pass()
    {
        var entries = Enumerable.Range(0, 9).Select(i => ($"{i:000}.jpg", Scan(600, 900, 400 + i).EncodeJpeg(95))).ToArray();
        var source = Cbz("probed.cbz", entries);

        var probe = await ArchivePageConverter.ProbePagesAsync(source, Webp, CancellationToken.None);

        Assert.True(probe.Worth);
        Assert.NotEmpty(probe.Pages);
        using (var zip = ZipFile.OpenRead(source))
        {
            Assert.All(probe.Pages, p =>
            {
                var entry = zip.GetEntry(p.Name)!;
                Assert.Equal((entry.Crc32, entry.Length), (p.Crc32, p.Length));
                Assert.True(p.Page.Converted);
                var index = Array.IndexOf(entries.Select(e => e.Item1).ToArray(), p.Name);
                Assert.InRange(index, 3, 5);
                // Carried pages stand in for the full pass's encode, so they must be its bytes exactly.
                Assert.Equal(PageConversion.Convert(entries[index].Item2, ".jpg", Webp).Bytes, p.Page.Bytes);
            });
        }

        // A carried page goes into the archive as it came out of the probe, not encoded again.
        var carried = probe.Pages[0];
        var marked = carried with { Page = carried.Page with { Bytes = [.. carried.Page.Bytes, 0x42] } };
        var target = Path.Combine(_dir, "out.cbz");
        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, [marked], CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        Assert.Equal(9, result.PagesConverted);
        using var written = ZipFile.OpenRead(target);
        await using var stream = written.GetEntry(Path.ChangeExtension(carried.Name, ".webp"))!.Open();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Assert.Equal(marked.Page.Bytes, copy.ToArray());
    }

    [Fact]
    public async Task A_carried_page_from_other_bytes_is_encoded_again()
    {
        var source = Cbz("changed.cbz",
            ("001.jpg", Scan(600, 900, 501).EncodeJpeg(95)),
            ("002.jpg", Scan(600, 900, 502).EncodeJpeg(95)));
        var stale = new ProbedPage("002.jpg", 12345, 678, new PageConversion.Page([1, 2, 3], ".webp", "jpg", null));
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, [stale], CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        using var written = ZipFile.OpenRead(target);
        Assert.True(written.GetEntry("002.webp")!.Length > 1000);
    }

    [Fact]
    public void The_written_names_are_checked_as_the_archive_would_read_them()
    {
        var order = new List<string> { "1.jpg", "2.jpg", "10.jpg" };
        var renamed = new Dictionary<string, IReadOnlyList<string>> { ["2.jpg"] = ["2.webp"] };

        Assert.True(ArchivePageConverter.SameOrder(order, renamed, ["ComicInfo.xml", "1.jpg", "10.jpg", "2.webp"]));
        Assert.False(ArchivePageConverter.SameOrder(order, renamed, ["1.jpg", "2.webp", "10.jpg", "2.WEBP"]));
        Assert.False(ArchivePageConverter.SameOrder(order, [], ["1.jpg", "2.webp", "10.jpg"]));
        Assert.True(ArchivePageConverter.SameOrder(["a.jpg"], new() { ["a.jpg"] = ["a-01.webp", "a-02.webp"] },
            ["a-02.webp", "a-01.webp", "__MACOSX/._a-01.webp"]));
    }

    [Fact]
    public async Task A_broken_page_ahead_of_pages_still_encoding_leaves_no_partial()
    {
        var entries = Enumerable.Range(0, ImageWorkGate.Parallelism * 3)
            .Select(i => ($"{i:000}.jpg", Scan(600, 900, 200 + i).EncodeJpeg(95)))
            .ToList();
        entries[1] = ("001.jpg", entries[1].Item2[..20_000]);
        var source = Cbz("ch1.cbz", [.. entries]);
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Unreadable, result.Outcome);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    [Fact]
    public async Task An_entry_declaring_more_than_the_health_limit_is_refused_before_it_is_read()
    {
        var source = Cbz("ch1.cbz", ("001.jpg", Scan(600, 900, 16).EncodeJpeg(95)));
        var bytes = File.ReadAllBytes(source);
        // Past Array.MaxLength but under int.MaxValue: allocating it throws OutOfMemoryException anywhere.
        const uint declared = 0x7FFFFFF0;
        PatchUInt32(bytes, [0x50, 0x4B, 0x03, 0x04], 22, declared);
        PatchUInt32(bytes, [0x50, 0x4B, 0x01, 0x02], 24, declared);
        File.WriteAllBytes(source, bytes);
        var target = Path.Combine(_dir, "out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Unreadable, result.Outcome);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    private static void PatchUInt32(byte[] bytes, byte[] signature, int offset, uint value)
    {
        var at = bytes.AsSpan().IndexOf(signature);
        Assert.True(at >= 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + offset), value);
    }

    [Fact]
    public async Task A_page_over_the_pixel_limit_is_kept_without_being_decoded()
    {
        var huge = Scan(600, 900, 17).EncodeJpeg(95);
        var frame = huge.AsSpan().IndexOf(new byte[] { 0xFF, 0xC0 });
        if (frame < 0) frame = huge.AsSpan().IndexOf(new byte[] { 0xFF, 0xC2 });
        Assert.True(frame >= 0);
        // 8000 by 6000 is inside the per-side limit, but 48 million pixels is over the health scan's.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(huge.AsSpan(frame + 5), 6000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(huge.AsSpan(frame + 7), 8000);

        var page = PageConversion.Convert(huge, ".jpg", Webp);

        Assert.Equal(PageSkip.TooLarge, page.Skipped);
        Assert.Same(huge, page.Bytes);

        var source = Cbz("ch1.cbz", ("001.jpg", Scan(600, 900, 18).EncodeJpeg(95)), ("002.jpg", huge));
        var result = await ArchivePageConverter.ConvertAsync(source, Path.Combine(_dir, "out.cbz"), Webp, CancellationToken.None);
        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        Assert.Equal(1, result.Skipped[PageSkip.TooLarge]);
    }

    [Fact]
    public async Task Mixed_slow_fast_kept_and_non_page_entries_preserve_exact_order_and_kept_bytes()
    {
        var keptWebp = Scan(400, 600, 30).EncodeWebp(80);
        var tinyJpg = new Raster(40, 40, bands: 3).EncodeJpeg(80);
        var entries = new (string Name, byte[] Bytes)[]
        {
            ("ComicInfo.xml", Xml),
            ("001.jpg", Scan(1200, 1800, 31).EncodeJpeg(95)), // heavier/slower page first
            ("002.jpg", tinyJpg),                              // kept (TooSmall)
            ("003.jpg", Scan(400, 600, 32).EncodeJpeg(95)),   // lighter/faster page
            ("004.webp", keptWebp),                            // kept (AlreadyCompact)
            ("005.jpg", Scan(1200, 1800, 33).EncodeJpeg(95)),
            ("notes.txt", "keep me"u8.ToArray()),
            ("006.jpg", Scan(400, 600, 34).EncodeJpeg(95)),
        };
        var source = Cbz("mixed.cbz", entries);
        var target = Path.Combine(_dir, "mixed-out.cbz");

        var result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        Assert.Equal((4, 2), (result.PagesConverted, result.PagesKept));
        using var zip = ZipFile.OpenRead(target);
        Assert.Equal(
            ["ComicInfo.xml", "001.webp", "002.jpg", "003.webp", "004.webp", "005.webp", "notes.txt", "006.webp"],
            zip.Entries.Select(e => e.FullName));

        // Kept entries written from NativeBuffer must match source bytes bit for bit.
        using (var ms = new MemoryStream())
        {
            using (var s = zip.GetEntry("004.webp")!.Open()) s.CopyTo(ms);
            Assert.Equal(keptWebp, ms.ToArray());
        }

        using (var ms = new MemoryStream())
        {
            using (var s = zip.GetEntry("002.jpg")!.Open()) s.CopyTo(ms);
            Assert.Equal(tinyJpg, ms.ToArray());
        }
    }

    [Fact]
    public async Task Tall_strip_split_updates_comicinfo_and_keeps_piece_order_under_parallel_piece_encoding()
    {
        var strip1 = TallStrips.Jpeg(400, 6200, [(2300, 2400), (4700, 4750)]);
        var strip2 = TallStrips.Jpeg(400, 6200, [(2300, 2400), (4700, 4750)]);
        var comicInfo = "<?xml version=\"1.0\"?><ComicInfo><PageCount>2</PageCount><Pages><Page Image=\"0\" Type=\"FrontCover\" /><Page Image=\"1\" /></Pages></ComicInfo>"u8.ToArray();
        var source = Cbz("tall.cbz", ("ComicInfo.xml", comicInfo), ("001.jpg", strip1), ("002.jpg", strip2));
        var target = Path.Combine(_dir, "tall-out.cbz");

        var settings = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false, SplitHeight: 2500);
        var result = await ArchivePageConverter.ConvertAsync(source, target, settings, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        Assert.NotNull(result.Split);
        using var zip = ZipFile.OpenRead(target);
        var pages = CbzReader.PageNames(zip);
        Assert.Equal(["001-01.webp", "001-02.webp", "001-03.webp", "002-01.webp", "002-02.webp", "002-03.webp"], pages);
        Assert.Equal("ComicInfo.xml", zip.Entries[^1].FullName);
        using var reader = new StreamReader(zip.GetEntry("ComicInfo.xml")!.Open());
        var xml = reader.ReadToEnd();
        Assert.Contains("<PageCount>6</PageCount>", xml);
        Assert.Contains("Image=\"0\" Type=\"FrontCover\"", xml);
        Assert.Contains("Image=\"5\"", xml);
    }

    [Fact]
    public async Task By_colour_archive_conversion_routes_colour_and_grey_pages_via_native_buffer()
    {
        var grey = Scan(600, 900, 40).EncodeJpeg(95);
        var colour = new Raster(600, 900, bands: 3);
        var rng = new Random(41);
        for (var y = 0; y < 900; y++)
        for (var x = 0; x < 600; x++)
        {
            var g = rng.Next(20);
            colour[x, y] = new Rgba((byte)Math.Clamp(x * 220 / 600 + g, 0, 255), (byte)(40 + g), (byte)Math.Clamp(y * 220 / 900 + g, 0, 255));
        }

        var source = Cbz("bycolour.cbz", ("001.jpg", grey), ("002.jpg", colour.EncodeJpeg(95)));
        var target = Path.Combine(_dir, "bycolour-out.cbz");
        var settings = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.Balanced, false,
            Colour: new PageTarget(PageConversionFormat.Avif, PageConversionStop.Compact));

        var result = await ArchivePageConverter.ConvertAsync(source, target, settings, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, result.Outcome);
        using var zip = ZipFile.OpenRead(target);
        Assert.Equal(["001.webp", "002.avif"], CbzReader.PageNames(zip));
    }

    [Fact]
    public async Task Cancellation_mid_conversion_stops_cleanly_and_removes_partial_file()
    {
        var entries = Enumerable.Range(0, 8)
            .Select(i => ($"{i:000}.jpg", Scan(900, 1400, 50 + i).EncodeJpeg(95)))
            .ToArray();
        var source = Cbz("cancel.cbz", entries);
        var target = Path.Combine(_dir, "cancel-out.cbz");

        // Cancel after AVIF encoding has started so queued tasks and live NativeBuffers are torn down mid-flight.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ArchivePageConverter.ConvertAsync(source, target, Avif, cts.Token));
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    [Fact]
    public async Task ProbePagesAsync_rejects_all_NotSmaller_archive_in_two_pages_and_keeps_mixed_archives()
    {
        var high = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false);
        var lossless = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.Lossless, false);

        var compactTemplate = Scan(1600, 2400, 710).EncodeJpeg(40);
        Assert.Equal(PageSkip.NotSmaller, PageConversion.Convert(compactTemplate, ".jpg", high).Skipped);

        // An all-NotSmaller 20-page archive rejects in 2 parallel probe encodes.
        var allCompact = Cbz("all-compact.cbz",
            [.. Enumerable.Range(0, 20).Select(i => ($"{i:000}.jpg", compactTemplate))]);
        var allCompactEncodes = new System.Collections.Concurrent.ConcurrentBag<string>();
        ArchiveProbe allProbe;
        using (ArchivePageConverter.ObservePageEncodes(allCompactEncodes.Add))
        {
            allProbe = await ArchivePageConverter.ProbePagesAsync(allCompact, high, CancellationToken.None);
        }

        Assert.False(allProbe.Worth);
        Assert.Empty(allProbe.Pages);
        Assert.Equal(2, allCompactEncodes.Count);

        // Mixed JPEG+PNG under Lossless: JPEG is skipped as Lossless while PNG converts to lossless WebP.
        // The 2-page probe picks one of each format, returns Worth=true, and ConvertAsync never re-encodes the rejected JPEG.
        var jpegPage = Scan(360, 540, 720).EncodeJpeg(95);
        var pngPage = LineArt(600, 800, 721).EncodePng(compression: 1);
        Assert.Equal(PageSkip.Lossless, PageConversion.Convert(jpegPage, ".jpg", lossless).Skipped);
        Assert.True(PageConversion.Convert(pngPage, ".png", lossless).Converted);

        var mixedLossless = Cbz("mixed-lossless.cbz",
            [.. Enumerable.Range(0, 12).Select(i => i % 2 == 0 ? ($"{i:000}.jpg", jpegPage) : ($"{i:000}.png", pngPage))]);
        var losslessEncodes = new System.Collections.Concurrent.ConcurrentBag<string>();
        var losslessTarget = Path.Combine(_dir, "mixed-lossless-out.cbz");
        ArchiveProbe losslessProbe;
        ArchiveConversionResult losslessResult;
        using (ArchivePageConverter.ObservePageEncodes(losslessEncodes.Add))
        {
            losslessProbe = await ArchivePageConverter.ProbePagesAsync(mixedLossless, lossless, CancellationToken.None);
            Assert.True(losslessProbe.Worth);
            Assert.Single(losslessProbe.Pages);
            Assert.Single(losslessProbe.Rejected ?? []);
            Assert.Equal(PageSkip.Lossless, losslessProbe.Rejected![0].Page.Skipped);
            losslessResult = await ArchivePageConverter.ConvertAsync(mixedLossless, losslessTarget, lossless, losslessProbe.AllPages, CancellationToken.None);
        }

        Assert.Equal(ArchiveConversionOutcome.Converted, losslessResult.Outcome);
        Assert.Equal((6, 6), (losslessResult.PagesConverted, losslessResult.PagesKept));
        Assert.Equal(12, losslessEncodes.Count);
        Assert.Equal(1, losslessEncodes.Count(n => n == losslessProbe.Rejected![0].Name));

        // Mixed archive clearing >5% overall where the 2-page probe hits 1 small passing page + 1 large failing page
        // (saving <5% of the probed pair alone): Worth must still be true and the rejected probed page encoded once.
        var smallPassing = Scan(220, 330, 700).EncodeJpeg(95);
        Assert.True(smallPassing.Length >= PageConversion.MinPageBytes, $"smallPassing is only {smallPassing.Length} bytes");
        var largePassing = Scan(800, 1200, 731).EncodeJpeg(95);
        var smallConv = PageConversion.Convert(smallPassing, ".jpg", high);
        Assert.True(smallConv.Converted, smallConv.Skipped?.ToString());
        Assert.True(smallPassing.Length - smallConv.Bytes.Length < (smallPassing.Length + compactTemplate.Length) * PageConversion.MinFileSaving);

        // Middle third of 12 pages is indices 4..7: index 4 is smallPassing, index 5 is compactTemplate, rest are largePassing.
        var partialEntries = Enumerable.Range(0, 12)
            .Select(i => ($"{i:000}.jpg", i == 4 ? smallPassing : i == 5 ? compactTemplate : largePassing))
            .ToArray();
        var partialArchive = Cbz("mixed-partial.cbz", partialEntries);
        var partialEncodes = new System.Collections.Concurrent.ConcurrentBag<string>();
        var partialTarget = Path.Combine(_dir, "mixed-partial-out.cbz");
        ArchiveProbe partialProbe;
        ArchiveConversionResult partialResult;
        using (ArchivePageConverter.ObservePageEncodes(partialEncodes.Add))
        {
            partialProbe = await ArchivePageConverter.ProbePagesAsync(partialArchive, high, CancellationToken.None);
            Assert.True(partialProbe.Worth);
            Assert.Contains(partialProbe.Pages, p => p.Name == "004.jpg");
            Assert.Contains(partialProbe.Rejected ?? [], p => p.Name == "005.jpg" && !p.Page.Converted);
            partialResult = await ArchivePageConverter.ConvertAsync(partialArchive, partialTarget, high, partialProbe.AllPages, CancellationToken.None);
        }

        Assert.Equal(ArchiveConversionOutcome.Converted, partialResult.Outcome);
        Assert.Equal((11, 1), (partialResult.PagesConverted, partialResult.PagesKept));
        Assert.Equal(12, partialEncodes.Count);
        Assert.Equal(1, partialEncodes.Count(n => n == "005.jpg"));
    }

    [Fact]
    public async Task ConvertAsync_bails_out_immediately_when_written_bytes_exceed_saving_bound()
    {
        // 19 large already-compact WebP pages (>96% of archive bytes) followed by 6 small compressible JPEGs:
        // once the written output exceeds sourceBytes * (1 - MinFileSaving), ConvertAsync bails out without
        // encoding the trailing JPEGs.
        var keptWebp = Scan(800, 1200, 760).EncodeWebp(85);
        var trailingJpg = Scan(220, 330, 761).EncodeJpeg(95);
        var entries = Enumerable.Range(0, 19).Select(i => ($"{i:000}.webp", keptWebp))
            .Concat(Enumerable.Range(19, 6).Select(i => ($"{i:000}.jpg", trailingJpg)))
            .ToArray();
        var source = Cbz("math-bailout.cbz", entries);
        var target = Path.Combine(_dir, "math-bailout-out.cbz");

        var encodedNames = new System.Collections.Concurrent.ConcurrentBag<string>();
        ArchiveConversionResult result;
        using (ArchivePageConverter.ObservePageEncodes(encodedNames.Add))
        {
            result = await ArchivePageConverter.ConvertAsync(source, target, Webp, CancellationToken.None);
        }

        Assert.Equal(ArchiveConversionOutcome.NotSmaller, result.Outcome);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
        Assert.True(encodedNames.Count < entries.Length,
            $"Expected mathematical bailout before processing all {entries.Length} entries, saw {encodedNames.Count}");
    }

    [Fact]
    public async Task Probed_NotSmaller_page_in_mixed_converting_archive_is_encoded_only_once()
    {
        var high = new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.High, false);
        var compressible = Scan(400, 600, 820).EncodeJpeg(95);
        var compact = Scan(600, 900, 821).EncodeJpeg(40);
        Assert.True(PageConversion.Convert(compressible, ".jpg", high).Converted);
        Assert.Equal(PageSkip.NotSmaller, PageConversion.Convert(compact, ".jpg", high).Skipped);

        // 12-page mixed archive: middle third is indices 4..7, with index 4 compressible and index 5 NotSmaller.
        var entries = Enumerable.Range(0, 12)
            .Select(i => ($"{i:000}.jpg", i is 1 or 5 or 9 ? compact : compressible))
            .ToArray();
        var source = Cbz("mixed-converting-12.cbz", entries);

        // ProbePagesAsync + ConvertAsync(probe.AllPages): rejected probed page 005.jpg is carried and never re-encoded.
        var splitEncodes = new System.Collections.Concurrent.ConcurrentBag<string>();
        var splitTarget = Path.Combine(_dir, "mixed-probed-out.cbz");
        ArchiveProbe probe;
        ArchiveConversionResult splitResult;
        using (ArchivePageConverter.ObservePageEncodes(splitEncodes.Add))
        {
            probe = await ArchivePageConverter.ProbePagesAsync(source, high, CancellationToken.None);
            Assert.True(probe.Worth);
            Assert.Contains(probe.Rejected ?? [], p => p.Name == "005.jpg" && !p.Page.Converted);
            splitResult = await ArchivePageConverter.ConvertAsync(source, splitTarget, high, probe.AllPages, CancellationToken.None);
        }

        Assert.Equal(ArchiveConversionOutcome.Converted, splitResult.Outcome);
        Assert.Equal((9, 3), (splitResult.PagesConverted, splitResult.PagesKept));
        Assert.Equal(12, splitEncodes.Count);
        Assert.Equal(12, splitEncodes.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(1, splitEncodes.Count(n => n == "005.jpg"));

        // Verify the kept 005.jpg bytes in the output archive match the original bytes verbatim.
        using var zip = ZipFile.OpenRead(splitTarget);
        using var ms = new MemoryStream();
        using (var s = zip.GetEntry("005.jpg")!.Open()) s.CopyTo(ms);
        Assert.Equal(compact, ms.ToArray());
    }

    [Fact]
    public async Task Genuinely_compressible_multi_page_archive_converts_identically_with_probed_pages()
    {
        var entries = Enumerable.Range(0, 12)
            .Select(i => ($"{i:000}.jpg", Scan(400, 600, 800 + i).EncodeJpeg(95)))
            .ToArray();
        var source = Cbz("compressible-12.cbz", entries);
        var targetDirect = Path.Combine(_dir, "compressible-direct.cbz");
        var targetProbed = Path.Combine(_dir, "compressible-probed.cbz");

        var probe = await ArchivePageConverter.ProbePagesAsync(source, Webp, CancellationToken.None);
        Assert.True(probe.Worth);

        var directResult = await ArchivePageConverter.ConvertAsync(source, targetDirect, Webp, CancellationToken.None);
        var probedResult = await ArchivePageConverter.ConvertAsync(source, targetProbed, Webp, probe.AllPages, CancellationToken.None);

        Assert.Equal(ArchiveConversionOutcome.Converted, directResult.Outcome);
        Assert.Equal(ArchiveConversionOutcome.Converted, probedResult.Outcome);
        Assert.Equal(12, directResult.PagesConverted);
        Assert.Equal(12, probedResult.PagesConverted);

        // Every converted page's bytes must match bit for bit between direct and pre-probed conversion.
        using var zipDirect = ZipFile.OpenRead(targetDirect);
        using var zipProbed = ZipFile.OpenRead(targetProbed);
        Assert.Equal(zipDirect.Entries.Select(e => e.FullName), zipProbed.Entries.Select(e => e.FullName));
        for (var i = 0; i < zipDirect.Entries.Count; i++)
        {
            using var msA = new MemoryStream();
            using var msB = new MemoryStream();
            using (var sA = zipDirect.Entries[i].Open()) sA.CopyTo(msA);
            using (var sB = zipProbed.Entries[i].Open()) sB.CopyTo(msB);
            Assert.Equal(msA.ToArray(), msB.ToArray());
        }
    }
}
