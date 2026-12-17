using System.IO.Compression;
using Maki.Core.Images;
using Maki.Core.Quality;

namespace Maki.Core.Tests;

public class ChapterFileMeasurerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maki-chapter-measurer-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static byte[] Png(int width, int height) => new Raster(width, height).EncodePng();

    private static byte[] Jpeg(int width, int height) => new Raster(width, height, bands: 3).EncodeJpeg(75);

    // Not a decodable image, just enough of an ISO base media "ftyp" box to sniff as AVIF:
    // 4 filler bytes, "ftyp", then the "avif" brand, then more filler.
    private static byte[] AvifStub() => "....ftypavif...."u8.ToArray();

    private string WriteZip(string name, params (string Entry, byte[] Bytes)[] entries)
    {
        var path = Path.Combine(_root, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, bytes) in entries)
        {
            using var stream = archive.CreateEntry(entry).Open();
            stream.Write(bytes);
        }

        return path;
    }

    [Fact]
    public void Measures_pages_already_in_memory()
    {
        var pages = new List<(string Name, byte[] Bytes)>
        {
            ("001.png", Png(100, 200)),
            ("002.png", Png(120, 220))
        };

        var result = ChapterFileMeasurer.Measure(pages);

        Assert.Equal(2, result.PageCount);
        Assert.Equal(110, result.MedianWidth);
        Assert.Equal(210, result.MedianHeight);
        Assert.Equal("png", result.ImageFormat);
    }

    [Fact]
    public void Mixed_formats_report_mixed()
    {
        var pages = new List<(string Name, byte[] Bytes)>
        {
            ("001.png", Png(100, 200)),
            ("002.jpg", Jpeg(100, 200))
        };

        var result = ChapterFileMeasurer.Measure(pages);

        Assert.Equal("mixed", result.ImageFormat);
    }

    [Fact]
    public void A_corrupt_page_is_skipped_rather_than_thrown()
    {
        var pages = new List<(string Name, byte[] Bytes)>
        {
            ("001.png", Png(100, 200)),
            ("002.png", "not an image at all"u8.ToArray())
        };

        var result = ChapterFileMeasurer.Measure(pages);

        Assert.Equal(2, result.PageCount);
        Assert.Equal(100, result.MedianWidth);
        Assert.Equal(200, result.MedianHeight);
        Assert.Equal("png", result.ImageFormat);
    }

    [Fact]
    public void An_avif_page_reports_its_format_with_no_dimensions()
    {
        var pages = new List<(string Name, byte[] Bytes)> { ("001.avif", AvifStub()) };

        var result = ChapterFileMeasurer.Measure(pages);

        Assert.Equal(1, result.PageCount);
        Assert.Null(result.MedianWidth);
        Assert.Null(result.MedianHeight);
        Assert.Equal("avif", result.ImageFormat);
    }

    // Pages are read cut at HeaderBytes, which the HEIF loader cannot use, so a volume of AVIF pages had
    // no width and every unattended upgrade of one parked as unmeasurable.
    [Fact]
    public void An_avif_page_in_an_archive_gives_its_size_from_the_meta_box()
    {
        var path = WriteZip("avif.cbz", ("001.avif", Convert.FromBase64String(AvifGridTests.ProbeGrid)));

        var result = ChapterFileMeasurer.MeasureArchive(path, 10, CancellationToken.None);

        Assert.Equal((128, 64, "avif"), (result.MedianWidth, result.MedianHeight, result.ImageFormat));
    }

    [Fact]
    public void Samples_evenly_across_a_larger_archive_but_reports_the_full_page_count()
    {
        // Five pages of five different widths; a sample of 2 must not read all of them, so a
        // median over every page (120) would disagree with a median over just the two sampled.
        var path = WriteZip("five.cbz",
            ("001.png", Png(100, 100)),
            ("002.png", Png(110, 100)),
            ("003.png", Png(120, 100)),
            ("004.png", Png(130, 100)),
            ("005.png", Png(140, 100)));

        var result = ChapterFileMeasurer.MeasureArchive(path, sampleSize: 2, CancellationToken.None);

        Assert.Equal(5, result.PageCount);
        // Evenly spread indices for 5 pages sampled at 2 land on 001 and 003: widths 100 and 120.
        Assert.Equal(110, result.MedianWidth);
        Assert.Equal("png", result.ImageFormat);
    }

    [Fact]
    public void Reads_every_page_when_sample_size_is_not_positive()
    {
        var path = WriteZip("three.cbz",
            ("001.png", Png(100, 100)),
            ("002.png", Png(200, 100)),
            ("003.png", Png(300, 100)));

        var result = ChapterFileMeasurer.MeasureArchive(path, sampleSize: 0, CancellationToken.None);

        Assert.Equal(3, result.PageCount);
        Assert.Equal(200, result.MedianWidth);
    }

    [Fact]
    public void A_pdf_reports_its_page_count_and_no_dimensions()
    {
        var path = PdfFixture.Write(Path.Combine(_root, "book.pdf"), 4);

        var result = ChapterFileMeasurer.MeasureArchive(path, sampleSize: 0, CancellationToken.None);

        Assert.Equal(4, result.PageCount);
        Assert.Null(result.MedianWidth);
        Assert.Null(result.MedianHeight);
        Assert.Equal("pdf", result.ImageFormat);
    }

    [Fact]
    public void An_unrecognised_extension_is_reported_rather_than_thrown()
    {
        var path = Path.Combine(_root, "notes.txt");
        File.WriteAllText(path, "not a comic");

        var result = ChapterFileMeasurer.MeasureArchive(path, sampleSize: 0, CancellationToken.None);

        Assert.Equal(0, result.PageCount);
        Assert.Equal("unknown", result.ImageFormat);
    }

    [Fact]
    public void A_locked_archive_throws_rather_than_reading_as_corrupt()
    {
        var path = WriteZip("locked.cbz", ("001.png", Png(50, 50)));

        using var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.ThrowsAny<IOException>(() => ChapterFileMeasurer.MeasureArchive(path, 0, CancellationToken.None));
    }

    [Fact]
    public void A_zip_of_undecodable_pages_reports_its_page_count_and_unknown_format()
    {
        var path = WriteZip("garbage.cbz",
            ("001.png", "not an image"u8.ToArray()),
            ("002.png", "nor this one"u8.ToArray()));

        var result = ChapterFileMeasurer.MeasureArchive(path, 0, CancellationToken.None);

        Assert.Equal(2, result.PageCount);
        Assert.Null(result.MedianWidth);
        Assert.Equal("unknown", result.ImageFormat);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpg")]
    [InlineData("webp")]
    public void A_page_larger_than_the_header_budget_is_still_measured(string format)
    {
        // Noise does not compress, so each page runs well past the bytes MeasureArchive reads.
        var image = new Raster(900, 1300, bands: 3);
        new Random(7).NextBytes(image.Pixels);
        var encoded = format switch
        {
            "png" => image.EncodePng(),
            "jpg" => image.EncodeJpeg(95),
            _ => image.EncodeWebpLossless()
        };
        Assert.True(encoded.Length > ChapterFileMeasurer.HeaderBytes);
        var path = WriteZip("large.cbz", ($"001.{format}", encoded));

        var result = ChapterFileMeasurer.MeasureArchive(path, 0, CancellationToken.None);

        Assert.Equal(900, result.MedianWidth);
        Assert.Equal(1300, result.MedianHeight);
        Assert.Equal(format, result.ImageFormat);
    }

    [Fact]
    public void Measuring_an_archive_does_not_hold_the_file_open()
    {
        var path = WriteZip("movable.cbz", ("001.png", Png(50, 50)));

        ChapterFileMeasurer.MeasureArchive(path, sampleSize: 0, CancellationToken.None);

        var moved = Path.Combine(_root, "moved.cbz");
        File.Move(path, moved);
        Assert.True(File.Exists(moved));
    }

    [Fact]
    public async Task An_archive_of_enlarged_pages_is_checked_as_upscaled()
    {
        var path = WriteZip("upscaled.cbz",
            [.. Enumerable.Range(1, 5).Select(i => ($"{i:000}.jpg", Quality.UpscaleDetectorTests.UpscaledPage(seed: i)))]);

        Assert.Equal(UpscaleDetector.Upscaled,
            await ChapterFileMeasurer.UpscaleFactorOfArchiveAsync(path, 1600, CancellationToken.None));
    }

    [Fact]
    public async Task A_narrow_copy_is_never_opened()
    {
        // No such file: a read would throw.
        var missing = Path.Combine(_root, "missing.cbz");

        Assert.Null(await ChapterFileMeasurer.UpscaleFactorOfArchiveAsync(missing, UpscaleDetector.MinWidth - 1, CancellationToken.None));
        Assert.Null(await ChapterFileMeasurer.UpscaleFactorOfArchiveAsync(missing, null, CancellationToken.None));
    }

    [Fact]
    public async Task Pages_in_memory_of_a_native_copy_are_checked_as_native()
    {
        var pages = Enumerable.Range(1, 4)
            .Select(i => ($"{i:000}.jpg", Quality.UpscaleDetectorTests.NativePage(seed: i)))
            .ToList();

        Assert.Equal(UpscaleDetector.Native,
            await ChapterFileMeasurer.UpscaleFactorOfPagesAsync(pages, 1600, CancellationToken.None));
    }

    /// <summary>Rewrites the entry's declared uncompressed size in its local and central headers.</summary>
    private static void DeclareSize(string path, uint size)
    {
        var bytes = File.ReadAllBytes(path);
        for (var i = 0; i + 4 <= bytes.Length; i++)
        {
            var signature = BitConverter.ToUInt32(bytes, i);
            if (signature == 0x04034b50) BitConverter.TryWriteBytes(bytes.AsSpan(i + 22), size);
            else if (signature == 0x02014b50) BitConverter.TryWriteBytes(bytes.AsSpan(i + 24), size);
        }

        File.WriteAllBytes(path, bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    [InlineData(100)]
    [InlineData(int.MinValue)]
    public void A_sampled_page_reads_as_the_bounded_read_whatever_size_the_entry_declares(int skew)
    {
        var page = Quality.UpscaleDetectorTests.NativePage(seed: 3);
        var path = WriteZip("declared.cbz", ("001.jpg", page));
        if (skew != 0)
        {
            DeclareSize(path, skew == int.MinValue ? 0u : (uint)(page.Length + skew));
        }

        byte[]? bounded;
        byte[]? exact;
        using (var archive = ZipFile.OpenRead(path))
        {
            using (var stream = Maki.Core.Reading.CbzReader.ReadEntry(archive, "001.jpg"))
            {
                bounded = stream?.ToArray();
            }

            exact = ChapterFileMeasurer.ReadPage(archive, archive.GetEntry("001.jpg")!, "001.jpg");
        }

        Assert.Equal(bounded, exact);
        if (skew == 0)
        {
            Assert.Equal(page, exact);
        }
    }

    [Fact]
    public void One_header_buffer_measures_every_file_the_same()
    {
        var first = WriteZip("a.cbz", ("001.png", Png(100, 200)), ("002.png", Png(120, 220)));
        var second = WriteZip("b.cbz", ("001.jpg", Jpeg(300, 400)));
        var buffer = new byte[ChapterFileMeasurer.HeaderBytes];

        Assert.Equal(ChapterFileMeasurer.MeasureArchive(first, 0, CancellationToken.None),
            ChapterFileMeasurer.MeasureArchive(first, 0, CancellationToken.None, buffer));
        Assert.Equal(ChapterFileMeasurer.MeasureArchive(second, 0, CancellationToken.None),
            ChapterFileMeasurer.MeasureArchive(second, 0, CancellationToken.None, buffer));
    }

    [Fact]
    public void The_upscale_sample_stays_in_the_middle_of_the_chapter()
    {
        Assert.Equal([6, 10, 14], ChapterFileMeasurer.UpscaleSample(20));
        Assert.Equal([0, 1], ChapterFileMeasurer.UpscaleSample(2));
    }

    /// <summary>Pages on disk named as <see cref="Download.CbzPackager"/> names them, packaged into an archive too.</summary>
    private (List<ChapterFileMeasurer.PageFile> Pages, string Archive) Packaged(IReadOnlyList<(string Extension, byte[] Bytes)> source)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "pages-" + Guid.NewGuid().ToString("N")[..6])).FullName;
        var files = source.Select((p, i) =>
        {
            var path = Path.Combine(dir, $"{i}{p.Extension}");
            File.WriteAllBytes(path, p.Bytes);
            return path;
        }).ToList();
        var archive = Path.Combine(_root, Path.GetFileName(dir) + ".cbz");
        Download.CbzPackager.Package(files, "<ComicInfo />", archive);
        var pages = files.Select((f, i) => new ChapterFileMeasurer.PageFile(Download.CbzPackager.EntryName(i, files.Count, f), f)).ToList();
        return (pages, archive);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(0)]
    public void Pages_on_disk_measure_as_the_archive_packaged_from_them(int sampleSize)
    {
        var source = Enumerable.Range(0, 30)
            .Select(i => i % 7 == 6 ? (".png", Png(300 + i, 500)) : (".jpg", Jpeg(200 + i * 3, 400 + i)))
            .Append((".avif", AvifStub()))
            .ToList();
        var (pages, archive) = Packaged(source);

        Assert.Equal(
            ChapterFileMeasurer.MeasureArchive(archive, sampleSize, CancellationToken.None),
            ChapterFileMeasurer.MeasurePageFiles(pages, sampleSize, CancellationToken.None));
    }

    [Fact]
    public void Pages_on_disk_of_one_format_report_it()
    {
        var (pages, archive) = Packaged([.. Enumerable.Range(0, 5).Select(i => (".jpg", Jpeg(640, 960)))]);

        var measured = ChapterFileMeasurer.MeasurePageFiles(pages, 0, CancellationToken.None);

        Assert.Equal(new ChapterFileMeasurement(5, 640, 960, "jpg"), measured);
        Assert.Equal(ChapterFileMeasurer.MeasureArchive(archive, 0, CancellationToken.None), measured);
    }

    [Fact]
    public void A_missing_page_file_throws_rather_than_reading_as_corrupt()
    {
        var pages = new List<ChapterFileMeasurer.PageFile> { new("001.jpg", Path.Combine(_root, "gone.jpg")) };

        Assert.ThrowsAny<IOException>(() => ChapterFileMeasurer.MeasurePageFiles(pages, 0, CancellationToken.None));
    }

    [Fact]
    public async Task Pages_on_disk_of_enlarged_pages_are_checked_as_the_archive_is()
    {
        var (pages, archive) = Packaged(
            [.. Enumerable.Range(1, 9).Select(i => (".jpg", Quality.UpscaleDetectorTests.UpscaledPage(seed: i)))]);

        var fromArchive = await ChapterFileMeasurer.UpscaleFactorOfArchiveAsync(archive, 1600, CancellationToken.None);
        var fromPages = await ChapterFileMeasurer.UpscaleFactorOfPageFilesAsync([.. pages.Select(p => p.Path)], 1600, CancellationToken.None);

        Assert.Equal(UpscaleDetector.Upscaled, fromPages);
        Assert.Equal(fromArchive, fromPages);
    }

    [Fact]
    public async Task Pages_on_disk_of_a_native_copy_are_checked_as_native()
    {
        var (pages, _) = Packaged(
            [.. Enumerable.Range(1, 4).Select(i => (".jpg", Quality.UpscaleDetectorTests.NativePage(seed: i)))]);

        Assert.Equal(UpscaleDetector.Native,
            await ChapterFileMeasurer.UpscaleFactorOfPageFilesAsync([.. pages.Select(p => p.Path)], 1600, CancellationToken.None));
    }

    [Fact]
    public async Task Narrow_pages_on_disk_are_never_opened()
    {
        string[] missing = [Path.Combine(_root, "missing.jpg")];

        Assert.Null(await ChapterFileMeasurer.UpscaleFactorOfPageFilesAsync(missing, UpscaleDetector.MinWidth - 1, CancellationToken.None));
        Assert.Null(await ChapterFileMeasurer.UpscaleFactorOfPageFilesAsync(missing, null, CancellationToken.None));
    }

    /// <summary>A JPEG with <paramref name="padding"/> bytes of comment segments ahead of its frame header.</summary>
    private static byte[] JpegWithLongPreamble(int width, int height, int padding)
    {
        var jpeg = Jpeg(width, height);
        using var output = new MemoryStream();
        output.Write(jpeg, 0, 2);
        var segment = new byte[65533];
        for (var written = 0; written < padding; written += segment.Length)
        {
            output.Write([0xFF, 0xFE, 0xFF, 0xFF]);
            output.Write(segment);
        }

        output.Write(jpeg, 2, jpeg.Length - 2);
        return output.ToArray();
    }

    [Fact]
    public void A_page_whose_frame_header_lies_past_the_budget_measures_as_the_archive_does()
    {
        var long1 = JpegWithLongPreamble(1600, 1800, ChapterFileMeasurer.HeaderBytes + 10_000);
        Assert.Equal(1600, ImageCodec.Identify(long1).Width);
        var (pages, archive) = Packaged([(".jpg", long1), (".jpg", Jpeg(1200, 1700)), (".jpg", Jpeg(1200, 1700))]);

        Assert.Equal(
            ChapterFileMeasurer.MeasureArchive(archive, 0, CancellationToken.None),
            ChapterFileMeasurer.MeasurePageFiles(pages, 0, CancellationToken.None));
    }

    [Fact]
    public void An_archive_that_is_not_a_zip_measures_as_zero_pages()
    {
        // The rescan's repack check trusts a measurement with pages to mean the file opened as a zip.
        var path = Path.Combine(_root, "mislabelled.cbz");
        File.WriteAllBytes(path, [.. "Rar! "u8, .. new byte[4096]]);

        Assert.Equal(0, ChapterFileMeasurer.MeasureArchive(path, 0, CancellationToken.None).PageCount);
    }

    [Theory]
    [InlineData(0, 40, "a/page.jpg", "001.jpg")]
    [InlineData(0, 1200, "x.webp", "0001.webp")]
    [InlineData(1199, 1200, "x", "1200")]
    public void Packaged_entries_are_named_by_position(int index, int count, string source, string expected)
    {
        Assert.Equal(expected, Download.CbzPackager.EntryName(index, count, source));
    }
}
