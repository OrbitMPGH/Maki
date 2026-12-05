using System.IO.Compression;
using Maki.Core.Images;
using Maki.Core.Parsing;
using Maki.Core.Reading;

namespace Maki.Core.Tests;

public class PdfReaderTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("maki-pdf-reader-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private string Pdf(int pages = 3) => PdfFixture.Write(Path.Combine(root, Guid.NewGuid() + ".pdf"), pages);

    private static ImageHeader Identify(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return ImageCodec.Identify(copy.ToArray());
    }

    private string Garbage()
    {
        var path = Path.Combine(root, Guid.NewGuid() + ".pdf");
        File.WriteAllText(path, "not a pdf at all");
        return path;
    }

    [Fact]
    public async Task A_burst_of_async_renders_all_finish_and_a_failed_or_cancelled_one_frees_the_gate()
    {
        var pdf = Pdf(8);

        var sizes = await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(async () =>
        {
            await using var page = await PdfReader.RenderPageAsync(pdf, i % 8, 300);
            return Identify(page);
        })));
        Assert.All(sizes, s => Assert.Equal((200, 300), (s.Width, s.Height)));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => PdfReader.RenderPageAsync(pdf, 99, 300));
        await Assert.ThrowsAnyAsync<Exception>(() => PdfReader.RenderPageAsync(Garbage(), 0, 300));
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PdfReader.RenderPageAsync(pdf, 0, 300, cancelled.Token));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var after = await PdfReader.RenderPageAsync(pdf, 1, 300, timeout.Token);
        Assert.Equal(300, Identify(after).Height);
    }

    [Fact]
    public async Task A_rewritten_pdf_of_the_same_length_is_not_read_through_its_old_document()
    {
        // The cached fingerprint is reused only where the file reports a change time, which is Windows.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(root, "same-length.pdf");
        PdfFixture.Write(path, 2, width: 300, height: 450);
        await using (var first = await PdfReader.RenderPageAsync(path, 0, 300))
        {
            var shape = Identify(first);
            Assert.Equal((200, 300), (shape.Width, shape.Height));
        }

        await using (var again = await PdfReader.RenderPageAsync(path, 1, 300))
        {
            Assert.Equal(300, Identify(again).Height);
        }

        var written = File.GetLastWriteTimeUtc(path);
        PdfFixture.Write(path, 2, width: 450, height: 300);
        File.SetLastWriteTimeUtc(path, written);

        await using var second = await PdfReader.RenderPageAsync(path, 0, 300);
        var header = Identify(second);
        Assert.Equal((300, 200), (header.Width, header.Height));
    }

    [Fact]
    public void Counts_pages_and_never_throws_on_rubbish()
    {
        Assert.Equal(3, PdfReader.PageCount(Pdf()));
        Assert.Equal(0, PdfReader.PageCount(Garbage()));
        Assert.Equal(0, PdfReader.PageCount(Path.Combine(root, "absent.pdf")));
    }

    [Fact]
    public void Renders_a_page_as_a_decodable_jpeg_keeping_its_aspect()
    {
        using var stream = PdfReader.RenderPage(Pdf(), 1);
        var info = Identify(stream);
        Assert.Equal(ImageFormat.Jpeg, info.Format);
        Assert.True(Math.Max(info.Width, info.Height) <= PdfReader.MaxEdge);
        Assert.Equal(300d / 450d, (double)info.Width / info.Height, 2);

        // PDFium leaves unpainted area transparent; unflattened it would encode as black.
        var image = Raster.Decode(stream.ToArray(), bands: 3);
        Assert.Equal(new Rgba(255, 255, 255), image[image.Width / 2, image.Height / 2]);
    }

    [Fact]
    public void Rejects_an_index_outside_the_document()
    {
        var path = Pdf();
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfReader.RenderPage(path, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfReader.RenderPage(path, -1));
    }

    [Fact]
    public void Honours_max_edge()
    {
        using var stream = PdfReader.RenderPage(Pdf(), 0, 800);
        Assert.Equal(0, stream.Position);
        var info = Identify(stream);
        Assert.Equal(800, Math.Max(info.Width, info.Height));
        Assert.Equal(300d / 450d, (double)info.Width / info.Height, 2);
    }

    [Fact]
    public async Task Renders_concurrently_without_tripping_over_pdfium()
    {
        var path = Pdf();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await using var stream = await PdfReader.RenderPageAsync(path, i % 3);
            return Identify(stream).Format;
        })));
        Assert.All(results, format => Assert.Equal(ImageFormat.Jpeg, format));
    }

    [Fact]
    public void Page_names_round_trip()
    {
        Assert.Equal("0001.jpg", PdfReader.PageName(0, 3));
        Assert.Equal("0003.jpg", PdfReader.PageName(2, 3));
        Assert.Equal("00010.jpg", PdfReader.PageName(9, 12000));

        Assert.True(PdfReader.TryParsePageIndex("0002.jpg", out var index));
        Assert.Equal(1, index);
        Assert.False(PdfReader.TryParsePageIndex("0000.jpg", out _));
        Assert.False(PdfReader.TryParsePageIndex("cover.jpg", out _));
        Assert.False(PdfReader.TryParsePageIndex("0002.png", out _));
        Assert.False(PdfReader.TryParsePageIndex("../secret.jpg", out _));

        for (var i = 0; i < 12; i++)
        {
            Assert.True(PdfReader.TryParsePageIndex(PdfReader.PageName(i, 12), out var parsed));
            Assert.Equal(i, parsed);
        }
    }

    [Fact]
    public void Reader_serves_pdf_pages_through_the_cbz_entry_points()
    {
        var path = Pdf();
        Assert.Equal(["0001.jpg", "0002.jpg", "0003.jpg"], CbzReader.PageNames(path));
        Assert.Equal("image/jpeg", CbzReader.ContentType("0002.jpg"));

        using var page = CbzReader.OpenPage(path, "0002.jpg");
        Assert.NotNull(page);
        Assert.Equal(ImageFormat.Jpeg, Identify(page).Format);
        Assert.Null(CbzReader.OpenPage(path, "nope.jpg"));
        Assert.Empty(CbzReader.PageNames(Garbage()));
    }

    [Fact]
    public void Open_page_is_null_rather_than_throwing_for_any_unreadable_pdf_page()
    {
        Assert.Null(CbzReader.OpenPage(Pdf(), "0004.jpg"));
        Assert.Null(CbzReader.OpenPage(Garbage(), "0001.jpg"));
        Assert.Null(CbzReader.OpenPage(Path.Combine(root, "absent.pdf"), "0001.jpg"));
    }

    [Fact]
    public async Task Open_page_async_round_trips_both_formats()
    {
        await using var pdfPage = await CbzReader.OpenPageAsync(Pdf(), "0002.jpg");
        Assert.NotNull(pdfPage);
        Assert.Equal(ImageFormat.Jpeg, Identify(pdfPage).Format);

        Assert.Null(await CbzReader.OpenPageAsync(Pdf(), "0009.jpg"));
        Assert.Null(await CbzReader.OpenPageAsync(Garbage(), "0001.jpg"));

        var cbz = Path.Combine(root, "z.cbz");
        using (var zip = ZipFile.Open(cbz, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("001.jpg").Open())
            entry.Write([1, 2, 3]);

        await using var cbzPage = await CbzReader.OpenPageAsync(cbz, "001.jpg");
        Assert.NotNull(cbzPage);
        Assert.Null(await CbzReader.OpenPageAsync(cbz, "002.jpg"));
    }

    [Fact]
    public void Chapter_scanner_finds_no_markers_in_a_pdf()
    {
        var path = Pdf();
        Assert.Empty(VolumeChapterScanner.ScanCbz(path));
        var (total, boundaries) = VolumeChapterScanner.ScanCbzBoundaries(path);
        Assert.Equal(3, total);
        Assert.Empty(boundaries);
    }

    [Fact]
    public void Comic_file_classifies_by_extension()
    {
        Assert.True(ComicFile.IsComic("a/b/c.CBZ"));
        Assert.True(ComicFile.IsComic("a/b/c.pdf"));
        Assert.False(ComicFile.IsComic("a/b/c.cbr"));
        Assert.True(ComicFile.IsPdf("x.PDF"));
        Assert.False(ComicFile.IsPdf("x.cbz"));
        Assert.True(ComicFile.IsCbz("x.cbz"));
    }

    [Fact]
    public async Task Health_analysis_reads_a_pdf_in_both_layers()
    {
        var path = Pdf();
        var index = await ArchiveHealthAnalyzer.AnalyzeAsync(path);
        Assert.Equal("complete", index.Status);
        Assert.Empty(index.Problems);
        Assert.Equal(3, index.Pages.Count);
        Assert.Equal("0001.jpg", index.Pages[0].Name);
        Assert.Null(index.Hash);
        Assert.All(index.Pages, p => Assert.Null(p.RawHash));

        var verified = await ArchiveHealthAnalyzer.AnalyzeAsync(path, default, null, null, verify: true);
        Assert.Equal("complete", verified.Status);
        Assert.Empty(verified.Problems);
        Assert.True(verified.Verified);
        Assert.NotNull(verified.Hash);
        Assert.Equal(3, verified.Pages.Count);
        Assert.All(verified.Pages, p => Assert.NotNull(p.RawHash));
        Assert.All(verified.Pages, p => Assert.Equal(PdfReader.FingerprintEdge, Math.Max(p.Width, p.Height)));
    }

    [Fact]
    public async Task Health_analysis_reports_a_broken_pdf()
    {
        Assert.Contains((await ArchiveHealthAnalyzer.AnalyzeAsync(Garbage())).Problems, p => p.Kind == "corrupt");

        var empty = Path.Combine(root, "empty.pdf");
        await File.WriteAllBytesAsync(empty, []);
        Assert.Contains((await ArchiveHealthAnalyzer.AnalyzeAsync(empty)).Problems, p => p.Kind == "empty");

        Assert.Contains((await ArchiveHealthAnalyzer.AnalyzeAsync(Path.Combine(root, "gone.pdf"))).Problems,
            p => p.Kind == "missing");
    }

    [Fact]
    public void File_can_be_deleted_and_parent_renamed_immediately_after_rendering()
    {
        var folder = Path.Combine(root, "series-a");
        Directory.CreateDirectory(folder);
        var path = PdfFixture.Write(Path.Combine(folder, "vol1.pdf"), 3);

        Assert.Equal(3, PdfReader.PageCount(path));
        using (var page = PdfReader.RenderPage(path, 0, 400))
        {
            Assert.Equal(ImageFormat.Jpeg, Identify(page).Format);
        }

        // No OS file handle may outlive the render call: Windows refuses both operations if one does.
        File.Delete(path);
        Assert.False(File.Exists(path));

        var renamed = Path.Combine(root, "series-a-renamed");
        Directory.Move(folder, renamed);
        Assert.True(Directory.Exists(renamed));
    }

    [Fact]
    public void Replacing_a_cached_pdf_invalidates_the_cached_document()
    {
        var path = PdfFixture.Write(Path.Combine(root, "replace-me.pdf"), 2);
        Assert.Equal(2, PdfReader.PageCount(path));
        using (var first = PdfReader.RenderPage(path, 1, 300))
        {
            Assert.Equal(ImageFormat.Jpeg, Identify(first).Format);
        }

        var replacement = PdfFixture.Write(Path.Combine(root, "replacement.pdf"), 5, width: 400, height: 300);
        File.Move(replacement, path, overwrite: true);

        Assert.Equal(5, PdfReader.PageCount(path));
        using var fifth = PdfReader.RenderPage(path, 4, 400);
        var header = Identify(fifth);
        Assert.Equal(ImageFormat.Jpeg, header.Format);
        Assert.True(header.Width > header.Height);
    }

    [Fact]
    public void Renders_more_than_recycle_threshold_pages_consistently()
    {
        var path = PdfFixture.Write(Path.Combine(root, "twenty.pdf"), 20);
        for (var i = 0; i < 20; i++)
        {
            using var stream = PdfReader.RenderPage(path, i, 200);
            var header = Identify(stream);
            Assert.Equal(ImageFormat.Jpeg, header.Format);
            Assert.Equal(200, Math.Max(header.Width, header.Height));
        }
    }

    [Fact]
    public void Flattens_semi_transparent_pdf_page_onto_white()
    {
        var path = Path.Combine(root, "alpha.pdf");
        var content = "q /GS1 gs 1 0 0 rg 0 0 200 200 re f Q\n";
        var ms = new MemoryStream();
        var offsets = new List<long> { 0 };
        void WriteAscii(string s) => ms.Write(System.Text.Encoding.ASCII.GetBytes(s));
        void Obj(int id, string body)
        {
            offsets.Add(ms.Position);
            WriteAscii($"{id} 0 obj\n{body}\nendobj\n");
        }

        WriteAscii("%PDF-1.4\n");
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Obj(2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>");
        Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << /ExtGState << /GS1 4 0 R >> >> /Contents 5 0 R >>");
        Obj(4, "<< /Type /ExtGState /ca 0.5 >>");
        Obj(5, $"<< /Length {content.Length} >>\nstream\n{content}endstream");
        var xref = ms.Position;
        WriteAscii($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++) WriteAscii($"{offsets[i]:D10} 00000 n \n");
        WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, ms.ToArray());

        using var stream = PdfReader.RenderPage(path, 0, 200);
        var raster = Raster.Decode(stream.ToArray(), bands: 3);
        var center = raster[raster.Width / 2, raster.Height / 2];
        // 50% red (255, 0, 0) over white (255, 255, 255) -> ~(255, 128, 128), never dark ~(128, 0, 0).
        Assert.InRange(center.R, 245, 255);
        Assert.InRange(center.G, 118, 138);
        Assert.InRange(center.B, 118, 138);
    }

    [Fact]
    public void Simd_bgra_flatten_matches_scalar_formula_for_all_lengths_and_alphas()
    {
        var rng = new Random(42);
        foreach (var pixels in new[] { 1, 3, 4, 7, 8, 9, 15, 16, 17, 33, 64 })
        {
            var src = new byte[pixels * 4];
            for (var i = 0; i < pixels; i++)
            {
                src[i * 4] = (byte)rng.Next(256);
                src[i * 4 + 1] = (byte)rng.Next(256);
                src[i * 4 + 2] = (byte)rng.Next(256);
                // Mix opaque runs, transparent runs, and partial alpha so every SIMD branch runs.
                src[i * 4 + 3] = (i / 8) switch
                {
                    0 => 255,
                    1 => 0,
                    _ => (byte)rng.Next(256)
                };
            }

            var expected = new byte[pixels * 3];
            for (var i = 0; i < pixels; i++)
            {
                var s = i * 4;
                var a = src[s + 3];
                var white = 255 - a;
                expected[i * 3] = (byte)((src[s + 2] * a + 255 * white + 127) / 255);
                expected[i * 3 + 1] = (byte)((src[s + 1] * a + 255 * white + 127) / 255);
                expected[i * 3 + 2] = (byte)((src[s] * a + 255 * white + 127) / 255);
            }

            var actual = (byte[])src.Clone();
            PdfReader.FlattenBgraToRgbInPlace(actual, pixels, 1);

            Assert.Equal(expected, actual[..(pixels * 3)]);
        }
    }

    [Fact]
    public async Task Concurrent_multi_file_renders_and_cache_cleanup_succeed()
    {
        var files = Enumerable.Range(0, 4).Select(i => PdfFixture.Write(Path.Combine(root, $"multi-{i}.pdf"), 3)).ToArray();
        var formats = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            await using var stream = await PdfReader.RenderPageAsync(files[i % files.Length], i % 3, 400);
            return Identify(stream).Format;
        })));

        Assert.All(formats, f => Assert.Equal(ImageFormat.Jpeg, f));
        Assert.InRange(PdfReader.CachedDocumentCount, 0, 2);

        PdfReader.ClearCache();
        Assert.Equal(0, PdfReader.CachedDocumentCount);
        Assert.Equal(0, PdfReader.PooledBufferCount);

        // Subsequent render after full cache clear still works cleanly.
        await using var afterClear = await PdfReader.RenderPageAsync(files[0], 0, 200);
        Assert.Equal(ImageFormat.Jpeg, Identify(afterClear).Format);
    }

    [Fact]
    public void Corrupt_and_empty_pdfs_throw_on_render_without_poisoning_subsequent_reads()
    {
        var empty = Path.Combine(root, "zero.pdf");
        File.WriteAllBytes(empty, []);
        var garbage = Garbage();
        var valid = Pdf();

        Assert.Throws<InvalidDataException>(() => PdfReader.RenderPage(empty, 0, 200));
        Assert.Throws<InvalidDataException>(() => PdfReader.RenderPage(garbage, 0, 200));
        Assert.False(PdfReader.TryPageCount(empty, out _));
        Assert.False(PdfReader.TryPageCount(garbage, out _));

        using var ok = PdfReader.RenderPage(valid, 0, 200);
        Assert.Equal(ImageFormat.Jpeg, Identify(ok).Format);
    }

    [Fact]
    public void Replacing_cached_pdf_with_same_length_and_write_time_invalidates_cache()
    {
        var path = Path.Combine(root, "same-meta.pdf");
        // Write two distinct 1-page PDFs padded to the exact same byte length and timestamp.
        var pdfA = PdfFixture.Write(Path.Combine(root, "a.pdf"), 1, width: 300, height: 450);
        var pdfB = PdfFixture.Write(Path.Combine(root, "b.pdf"), 1, width: 450, height: 300);
        var bytesA = File.ReadAllBytes(pdfA);
        var bytesB = File.ReadAllBytes(pdfB);
        var targetLen = Math.Max(bytesA.Length, bytesB.Length) + 16;
        bytesA = PadPdfComment(bytesA, targetLen);
        bytesB = PadPdfComment(bytesB, targetLen);
        Assert.Equal(bytesA.Length, bytesB.Length);

        var fixedTime = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllBytes(path, bytesA);
        File.SetLastWriteTimeUtc(path, fixedTime);

        using (var first = PdfReader.RenderPage(path, 0, 400))
        {
            var h = Identify(first);
            Assert.True(h.Height > h.Width);
        }

        // Overwrite in place with different content, identical length, and identical LastWriteTimeUtc.
        File.WriteAllBytes(path, bytesB);
        File.SetLastWriteTimeUtc(path, fixedTime);

        using var second = PdfReader.RenderPage(path, 0, 400);
        var h2 = Identify(second);
        Assert.True(h2.Width > h2.Height);
    }

    [Fact]
    public void Direct_pdfium_render_is_byte_identical_to_docnet_across_edges_and_alpha()
    {
        // Build a 3-page PDF: blank transparent, semi-transparent overlays, and embedded JPEG image.
        var path = Path.Combine(root, "parity.pdf");
        var imgRaster = new Raster(64, 96);
        for (var y = 0; y < 96; y++)
            for (var x = 0; x < 64; x++)
                imgRaster[x, y] = new Rgba((byte)(x * 4), (byte)(y * 2), (byte)((x + y) & 255));
        var jpegBytes = imgRaster.EncodeJpeg(90);

        var ms = new MemoryStream();
        var offsets = new List<long> { 0 };
        void W(string s) => ms.Write(System.Text.Encoding.ASCII.GetBytes(s));
        void Obj(int id, string body) { offsets.Add(ms.Position); W($"{id} 0 obj\n{body}\nendobj\n"); }

        W("%PDF-1.4\n");
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Obj(2, "<< /Type /Pages /Count 3 /Kids [3 0 R 4 0 R 5 0 R] >>");
        Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 450] /Resources << >> >>");
        Obj(4, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 333 477] /Resources << /ExtGState << /GS1 6 0 R /GS2 7 0 R >> >> /Contents 8 0 R >>");
        Obj(5, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 511 317] /Resources << /XObject << /Im0 9 0 R >> >> /Contents 10 0 R >>");
        Obj(6, "<< /Type /ExtGState /ca 0.35 >>");
        Obj(7, "<< /Type /ExtGState /ca 0.70 >>");
        var c8 = "q /GS1 gs 0.9 0.2 0.1 rg 20 20 200 300 re f Q\nq /GS2 gs 0.1 0.3 0.8 rg 100 120 200 280 re f Q\n";
        Obj(8, $"<< /Length {c8.Length} >>\nstream\n{c8}endstream");
        offsets.Add(ms.Position);
        W($"9 0 obj\n<< /Type /XObject /Subtype /Image /Width 64 /Height 96 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpegBytes.Length} >>\nstream\n");
        ms.Write(jpegBytes);
        W("\nendstream\nendobj\n");
        var c10 = "q 480 0 0 290 15 12 cm /Im0 Do Q\n";
        Obj(10, $"<< /Length {c10.Length} >>\nstream\n{c10}endstream");
        var xref = ms.Position;
        W($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++) W($"{offsets[i]:D10} 00000 n \n");
        W($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, ms.ToArray());

        foreach (var edge in new[] { PdfReader.FingerprintEdge, PdfReader.MaxEdge })
        {
            for (var p = 0; p < 3; p++)
            {
                var expected = RenderWithDocnet(path, p, edge);
                using var actualStream = PdfReader.RenderPage(path, p, edge);
                Assert.Equal(expected, actualStream.ToArray());
            }
        }
    }

    private static byte[] PadPdfComment(byte[] pdf, int targetLength)
    {
        var pad = targetLength - pdf.Length;
        if (pad <= 0) return pdf;
        var result = new byte[targetLength];
        pdf.CopyTo(result, 0);
        result[pdf.Length] = (byte)'%';
        for (var i = pdf.Length + 1; i < targetLength - 1; i++) result[i] = (byte)' ';
        result[targetLength - 1] = (byte)'\n';
        return result;
    }

    private static byte[] RenderWithDocnet(string path, int index, int edge)
    {
        using var doc = Docnet.Core.DocLib.Instance.GetDocReader(path, new Docnet.Core.Models.PageDimensions(edge, edge));
        using var page = doc.GetPageReader(index);
        var bgra = page.GetImage();
        var w = page.GetPageWidth();
        var h = page.GetPageHeight();
        var pixels = w * h;
        for (int i = 0, o = 0; i < pixels; i++, o += 3)
        {
            var s = i * 4;
            var alpha = bgra[s + 3];
            var white = 255 - alpha;
            bgra[o] = (byte)((bgra[s + 2] * alpha + 255 * white + 127) / 255);
            bgra[o + 1] = (byte)((bgra[s + 1] * alpha + 255 * white + 127) / 255);
            bgra[o + 2] = (byte)((bgra[s] * alpha + 255 * white + 127) / 255);
        }

        using var image = ImageCodec.FromMemory(bgra, w, h, 3);
        using var rgb = image.Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
        return ImageCodec.SaveJpeg(rgb, 90);
    }
}
