using Maki.Api.Services.Ocr; using Maki.Core.Images; using Maki.Metadata.Embedding; using Microsoft.ML.OnnxRuntime; using Microsoft.ML.OnnxRuntime.Tensors; using NetVips; using VipsImage = NetVips.Image;
namespace Maki.Api.Tests;
public sealed class SharedPageTextReaderFixture : IDisposable {
    public PageTextReader Reader { get; } = new(NullLogger<PageTextReader>.Instance, PageTextReaderTestBase.ModelsFolder, PageTextReaderTestBase.SharedOcrCacheDir);
    public void Dispose() => Reader.Dispose();
}
public abstract class PageTextReaderTestBase : IDisposable {
    internal static readonly string ModelsFolder = Combine(AppContext.BaseDirectory, PageTextReader.FolderName);
    private static readonly Lazy<string> SharedOcrCache = new(() => { var dir = Combine(GetTempPath(), "maki-ocr-test-cache-v1"); Directory.CreateDirectory(dir); using var warm = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, dir); warm.PrepareAsync().GetAwaiter().GetResult(); return dir; });
    internal static string SharedOcrCacheDir => SharedOcrCache.Value;
    private readonly bool _ownsReader;
    protected readonly PageTextReader _reader;
    protected PageTextReaderTestBase(SharedPageTextReaderFixture? shared = null) {
        if (shared is not null) { _reader = shared.Reader; _ownsReader = false; }
        else { _reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir); _ownsReader = true; }
    }
    public void Dispose() {
        if (_ownsReader) { _reader.Dispose(); }
    }
    protected static byte[] Fixture(string name) => File.ReadAllBytes(Combine(AppContext.BaseDirectory, "Fixtures", "ocr", name));
    protected static (byte[] Pixels, int Width, int Height) ReferenceCrop(byte[] source, int w, int h, double cx, double cy, double ux, double uy, double length, double thickness) {
        var wd = Math.Max(1, (int)Math.Round(length));
        var ht = Math.Max(1, (int)Math.Round(thickness));
        double vx = -uy, vy = ux;
        var ox = cx - ux * length / 2 - vx * thickness / 2;
        var oy = cy - uy * length / 2 - vy * thickness / 2;
        var output = new byte[wd * ht * 3];
        for (var y = 0; y < ht; y++) {
            for (var x = 0; x < wd; x++) {
                var sx = ux * x + vx * y + ox;
                var sy = uy * x + vy * y + oy;
                var ix = (int)Math.Floor(sx);
                var iy = (int)Math.Floor(sy);
                var (ax, ay) = (sx - ix, sy - iy);
                int xa = Math.Clamp(ix, 0, w - 1), xb = Math.Clamp(ix + 1, 0, w - 1);
                int ya = Math.Clamp(iy, 0, h - 1), yb = Math.Clamp(iy + 1, 0, h - 1);
                for (var c = 0; c < 3; c++) { var top = source[(ya * w + xa) * 3 + c] * (1 - ax) + source[(ya * w + xb) * 3 + c] * ax; var bottom = source[(yb * w + xa) * 3 + c] * (1 - ax) + source[(yb * w + xb) * 3 + c] * ax; output[(y * wd + x) * 3 + c] = (byte)Math.Clamp(Math.Round(top * (1 - ay) + bottom * ay), 0, 255); }
            }
        }
        return (output, wd, ht);
    }
    protected static byte[] BuildTallStrip(byte[] topBytes, byte[] bottomBytes, int width, int trailingBlankHeight) {
        using var topSrc = ImageCodec.Load(topBytes);
        using var botSrc = ImageCodec.Load(bottomBytes);
        using var topScaled = topSrc.Resize((double)width / topSrc.Width, kernel: Enums.Kernel.Lanczos3);
        using var botScaled = botSrc.Resize((double)width / botSrc.Width, kernel: Enums.Kernel.Lanczos3);
        using var spacer = VipsImage.Black(width, 900, bands: 3).Invert().Cast(Enums.BandFormat.Uchar);
        using var tail = VipsImage.Black(width, trailingBlankHeight, bands: 3).Invert().Cast(Enums.BandFormat.Uchar);
        using var joined = VipsImage.Arrayjoin([topScaled, spacer, botScaled, tail], across: 1);
        return joined.JpegsaveBuffer(q: 90);
    }
    protected static (byte[] Pixels, int Width, int Height) ReferenceDecode(byte[] image, double share, bool bottom) {
        using var source = ImageCodec.Load(image);
        using var srgb = source.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        using var cast = flat.Cast(Enums.BandFormat.Uchar);
        var rows = bottom ? cast.Height - (int)Math.Floor(cast.Height * (1 - share)) : (int)(cast.Height * share);
        var height = share >= 1 ? cast.Height : Math.Clamp(rows, Math.Min(8, cast.Height), cast.Height);
        using var cut = height == cast.Height ? cast.Copy() : cast.Crop(0, bottom ? cast.Height - height : 0, cast.Width, height);
        using var rgb = cut.Bands switch { 3 => cut.Copy(), > 3 => cut.ExtractBand(0, 3), _ => cut.Bandjoin(cut, cut), };
        return (rgb.WriteToMemory<byte>(), rgb.Width, rgb.Height);
    }
    protected static byte[] ReferenceResize(byte[] source, int width, int height, int newWidth, int newHeight) {
        static (int Start, float[] Weights)[] Coefficients(int size, int newSize) {
            var scale = (double)size / newSize;
            var filterScale = Math.Max(scale, 1.0);
            var support = filterScale;
            var table = new (int, float[])[newSize];
            for (var i = 0; i < newSize; i++) {
                var centre = (i + 0.5) * scale;
                var start = Math.Max((int)(centre - support + 0.5), 0);
                var end = Math.Min((int)(centre + support + 0.5), size);
                var weights = new float[Math.Max(1, end - start)];
                double total = 0;
                for (var k = 0; k < end - start; k++) { var distance = Math.Abs((start + k - centre + 0.5) / filterScale); var weight = distance < 1 ? 1 - distance : 0; weights[k] = (float)weight; total += weight; }
                if (total > 0) { for (var k = 0; k < weights.Length; k++) weights[k] = (float)(weights[k] / total); }
                else { start = Math.Min(start, size - 1); weights = [1f]; }
                table[i] = (start, weights);
            }
            return table;
        }
        var columns = Coefficients(width, newWidth);
        var rows = Coefficients(height, newHeight);
        var across = new float[height * newWidth * 3];
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < newWidth; x++) {
                var (start, weights) = columns[x];
                float r = 0, g = 0, b = 0;
                for (var k = 0; k < weights.Length; k++) { var at = (y * width + start + k) * 3; r += source[at] * weights[k]; g += source[at + 1] * weights[k]; b += source[at + 2] * weights[k]; }
                var to = (y * newWidth + x) * 3;
                (across[to], across[to + 1], across[to + 2]) = (r, g, b);
            }
        }
        var output = new byte[newHeight * newWidth * 3];
        for (var y = 0; y < newHeight; y++) {
            var (start, weights) = rows[y];
            for (var i = 0; i < newWidth * 3; i++) { float sum = 0; for (var k = 0; k < weights.Length; k++) sum += across[(start + k) * newWidth * 3 + i] * weights[k]; output[y * newWidth * 3 + i] = (byte)Math.Clamp(MathF.Round(sum), 0, 255); }
        }
        return output;
    }
}
public sealed class PageTextReaderTests(SharedPageTextReaderFixture shared) : PageTextReaderTestBase(shared), IClassFixture<SharedPageTextReaderFixture> {
    [Fact] public async Task Reads_a_credit_page_including_its_slanted_line() {
        var text = await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 1, default);
        NotNull(text);
        Contains("discord", text, OrdinalIgnoreCase);
        Contains("recruiting", text, OrdinalIgnoreCase);
        True(CreditText.IsScanlator(text, colour: true));
    }
    [Fact] public async Task Reads_a_colophon_as_a_publishers_page() {
        var text = await _reader.ReadAsync(Fixture("ocr-colophon.png"), 1, default);
        NotNull(text);
        Contains("isbn", text, OrdinalIgnoreCase);
        Contains("all rights reserved", text, OrdinalIgnoreCase);
        False(CreditText.IsScanlator(text, colour: false));
    }
    [Fact] public async Task Reads_only_the_share_of_the_page_it_is_given() { var text = await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default); NotNull(text); Contains("moonlit", text, OrdinalIgnoreCase); DoesNotContain("discord", text, OrdinalIgnoreCase); }
    [Fact] public async Task Reads_only_the_bottom_share_when_asked_for_the_bottom() {
        var text = await _reader.ReadBottomAsync(Fixture("ocr-credit-page.png"), 0.3, default);
        NotNull(text);
        Contains("recruiting", text, OrdinalIgnoreCase);
        DoesNotContain("moonlit", text, OrdinalIgnoreCase);
        DoesNotContain("discord", text, OrdinalIgnoreCase);
        Equal(await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 1, default), await _reader.ReadBottomAsync(Fixture("ocr-credit-page.png"), 1, default));
    }
    [Fact] public async Task A_page_that_is_not_an_image_reads_as_nothing() { Null(await _reader.ReadAsync([1, 2, 3, 4], 1, default)); True(_reader.Available); }
    [Fact] public async Task Without_the_models_the_reader_is_not_available() { using var missing = new PageTextReader(NullLogger<PageTextReader>.Instance, Combine(GetTempPath(), "maki-no-ocr-" + Guid.NewGuid().ToString("N"))); Null(await missing.ReadAsync(Fixture("ocr-credit-page.png"), 1, default)); False(missing.Available); }
    [Fact] public async Task Idle_models_are_released_and_load_again_on_the_next_read() {
        using var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        await reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default);
        True(reader.HasScratch);
        True(reader.ReleaseIfIdle(TimeSpan.Zero));
        False(reader.HasScratch);
        False(reader.ReleaseIfIdle(TimeSpan.Zero));
        Contains("moonlit", await reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default) ?? "", OrdinalIgnoreCase);
        True(reader.HasScratch);
    }
    [Fact] public async Task Reads_multi_tile_tall_webtoon_strip_with_empty_trailing_sliver() {
        var strip = BuildTallStrip(Fixture("ocr-credit-page.png"), Fixture("ocr-colophon.png"), width: 600, trailingBlankHeight: 300);
        var full = await _reader.ReadAsync(strip, 1, default);
        NotNull(full);
        Contains("discord", full, OrdinalIgnoreCase);
        Contains("isbn", full, OrdinalIgnoreCase);
        var bottom = await _reader.ReadBottomAsync(strip, 0.35, default);
        NotNull(bottom);
        Contains("isbn", bottom, OrdinalIgnoreCase);
    }
    [Fact] public async Task Reuses_scratch_buffers_across_growing_and_shrinking_pages_with_identical_output() {
        var credit = Fixture("ocr-credit-page.png");
        var colophon = Fixture("ocr-colophon.png");
        var tall = BuildTallStrip(credit, colophon, width: 540, trailingBlankHeight: 200);
        var cacheDir = SharedOcrCacheDir;
        async Task<string?> ReadFreshAsync(byte[] image, double share) { using var fresh = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, cacheDir); return await fresh.ReadAsync(image, share, default); }
        var refs = await WhenAll(Task.Run(() => ReadFreshAsync(credit, 0.2)), Task.Run(() => ReadFreshAsync(credit, 1)), Task.Run(() => ReadFreshAsync(colophon, 1)), Task.Run(() => ReadFreshAsync(tall, 1)));
        var (refSmallTop, refCredit, refColophon, refTall) = (refs[0], refs[1], refs[2], refs[3]);
        using var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, cacheDir);
        Equal(refSmallTop, await reader.ReadAsync(credit, 0.2, default));
        Equal(refTall, await reader.ReadAsync(tall, 1, default));
        Equal(refSmallTop, await reader.ReadAsync(credit, 0.2, default));
        Equal(refColophon, await reader.ReadAsync(colophon, 1, default));
        Equal(refCredit, await reader.ReadAsync(credit, 1, default));
    }
}
public sealed class PageTextReaderDecodeTests(SharedPageTextReaderFixture shared) : PageTextReaderTestBase(shared), IClassFixture<SharedPageTextReaderFixture> {
    [Fact] public void Sequential_native_decode_matches_reference_across_formats_and_shares() {
        var credit = Fixture("ocr-credit-page.png");
        using var full = ImageCodec.Load(credit);
        using var src = full.Resize(0.5);
        using var rgba = src.HasAlpha() ? src.Copy() : src.BandjoinConst([180]);
        using var grey = src.Colourspace(Enums.Interpretation.Bw);
        using var cmyk = src.Colourspace(Enums.Interpretation.Cmyk);
        using var u16 = src.Cast(Enums.BandFormat.Ushort);
        using var tiny = VipsImage.Black(4, 4, bands: 3).Cast(Enums.BandFormat.Uchar);
        var samples = new List<byte[]> {
            src.JpegsaveBuffer(q: 85),
            src.JpegsaveBuffer(q: 85, interlace: true),
            cmyk.JpegsaveBuffer(q: 85),
            src.PngsaveBuffer(compression: 1),
            src.PngsaveBuffer(compression: 1, interlace: true),
            rgba.PngsaveBuffer(compression: 1),
            grey.PngsaveBuffer(compression: 1),
            u16.PngsaveBuffer(compression: 1),
            src.WebpsaveBuffer(q: 85),
            rgba.WebpsaveBuffer(q: 85),
            src.HeifsaveBuffer(q: 60, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1, effort: 0),
            src.GifsaveBuffer(),
            tiny.PngsaveBuffer(compression: 1),
        };
        if (JpegXl.IsAvailable) { using var srgb = src.Colourspace(Enums.Interpretation.Srgb); using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy(); samples.Add(JpegXl.Encode(flat.WriteToMemory<byte>(), flat.Width, flat.Height, 3, distance: 1.5f, effort: 3)); }
        (double Share, bool Bottom)[] regions =
        [(1.0, false), (0.25, false), (0.3, true), (0.01, false), (0.01, true),];
        foreach (var sample in samples) {
            foreach (var (share, bottom) in regions) { var expected = ReferenceDecode(sample, share, bottom); using var actual = PageTextReader.Decode(sample, share, bottom); Equal(expected.Width, actual.Width); Equal(expected.Height, actual.Height); Equal(3, actual.Bands); Equal(expected.Pixels, actual.Span.ToArray()); }
        }
    }
    [Fact] public void Streaming_resample_matches_reference_bit_for_bit() {
        (int W, int H, int NewW, int NewH)[] cases =
        [(64, 48, 32, 24), (37, 53, 91, 48), (120, 260, 64, 128), (13, 7, 13, 7), (1, 1, 16, 16), (19, 11, 1, 1),];
        var scratch = new ResampleScratch();
        float[] mean = [0.485f, 0.456f, 0.406f];
        float[] std = [0.229f, 0.224f, 0.225f];
        foreach (var (w, h, nw, nh) in cases) {
            var src = new byte[w * h * 3];
            for (var i = 0; i < src.Length; i++) { src[i] = (byte)((i * 73 + 29) & 0xFF); }
            var expected = ReferenceResize(src, w, h, nw, nh);
            var detActual = new float[3 * nw * nh];
            Resample.ResizeToDetectionTensor(src, w, h, nw, nh, detActual, mean, std, scratch);
            var plane = nw * nh;
            for (var i = 0; i < plane; i++) {
                for (var c = 0; c < 3; c++) { var exp = (expected[i * 3 + (2 - c)] / 255f - mean[c]) / std[c]; Equal(exp, detActual[c * plane + i]); }
            }
            var strideW = nw + 7;
            var recActual = new float[3 * nh * strideW];
            Resample.ResizeToRecognitionTensor(src, w, h, nw, nh, strideW, recActual, scratch);
            var recPlane = nh * strideW;
            for (var y = 0; y < nh; y++) {
                for (var x = 0; x < strideW; x++) {
                    for (var c = 0; c < 3; c++) { var exp = x < nw ? expected[(y * nw + x) * 3 + (2 - c)] / 127.5f - 1f : 0f; Equal(exp, recActual[c * recPlane + y * strideW + x]); }
                }
            }
        }
    }
    [Fact] public void CropInto_matches_reference_bit_for_bit_on_rotated_boxes() {
        const int w = 128;
        const int h = 96;
        var src = new byte[w * h * 3];
        for (var i = 0; i < src.Length; i++) { src[i] = (byte)((i * 53 + 17) & 0xFF); }
        double[] angles = [0.0, 0.17, -0.31, 0.7853981633974483, 1.23, -1.11, Math.PI / 2];
        foreach (var theta in angles) {
            var ux = Math.Cos(theta);
            var uy = Math.Sin(theta);
            var expected = ReferenceCrop(src, w, h, cx: 63.3, cy: 47.7, ux, uy, length: 41.6, thickness: 17.4);
            var (actual, wd, ht) = PageTextReader.CropForTest(src, w, h, cx: 63.3, cy: 47.7, ux, uy, length: 41.6, thickness: 17.4);
            Equal(expected.Width, wd);
            Equal(expected.Height, ht);
            Equal(expected.Pixels, actual);
        }
        (double Cx, double Cy, double Len, double Thick)[] uprightCases =
        [(40.0, 30.0, 20.0, 12.0), (63.37, 47.73, 41.6, 17.4), (10.4999999999999991, 10.5, 20.0, 10.0), (2.2, 1.5, 16.0, 10.0), (w - 2.3, h - 1.7, 18.0, 12.0),];
        foreach (var (cx, cy, len, thick) in uprightCases) {
            var expected = ReferenceCrop(src, w, h, cx, cy, ux: 1.0, uy: 0.0, length: len, thickness: thick);
            var (actual, wd, ht) = PageTextReader.CropForTest(src, w, h, cx, cy, ux: 1.0, uy: 0.0, length: len, thickness: thick);
            Equal(expected.Width, wd);
            Equal(expected.Height, ht);
            Equal(expected.Pixels, actual);
        }
    }
    [Fact] public void CropInto_rejects_oversized_dimensions_before_allocating() { var tiny = new byte[4 * 4 * 3]; Throws<OverflowException>(() => PageTextReader.CropForTest(tiny, 4, 4, cx: 2, cy: 2, ux: 1, uy: 0, length: 39_600, thickness: 39_600)); }
    [Fact] public async Task Narrow_batch_widths_match_320px_baseline_text_on_fixtures() {
        var credit = Fixture("ocr-credit-page.png");
        var colophon = Fixture("ocr-colophon.png");
        using var wide = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir) { MinRecognitionWidth = 320 };
        using var narrow = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir) { MinRecognitionWidth = 96 };
        var wideTask = Task.Run(async () => (await wide.ReadAsync(credit, 1, default), await wide.ReadAsync(colophon, 1, default)));
        var narrowTask = Task.Run(async () => (await narrow.ReadAsync(credit, 1, default), await narrow.ReadAsync(colophon, 1, default)));
        await WhenAll(wideTask, narrowTask);
        var (wideCredit, wideColophon) = await wideTask;
        var (narrowCredit, narrowColophon) = await narrowTask;
        Equal(wideCredit, narrowCredit);
        Equal(wideColophon, narrowColophon);
    }
    [Fact] public async Task IsScanlatorAsync_matches_full_read_and_exits_early_on_colophon() {
        var colophon = Fixture("ocr-colophon.png");
        var credit = Fixture("ocr-credit-page.png");
        var fullColophon = await _reader.ReadAsync(colophon, 1, default);
        var fullBatches = _reader.LastRecognitionBatchesRun;
        NotNull(fullColophon);
        False(CreditText.IsScanlator(fullColophon, colour: false));
        var probeColophon = await _reader.IsScanlatorAsync(colophon, 1, colour: false, default);
        var probeBatches = _reader.LastRecognitionBatchesRun;
        Equal(false, probeColophon);
        True(probeBatches < fullBatches, $"Expected early exit to run fewer batches than {fullBatches}, ran {probeBatches}.");
        Equal(true, await _reader.IsScanlatorAsync(credit, 1, colour: false, default));
        Null(await _reader.IsScanlatorAsync([1, 2, 3, 4], 1, colour: false, default));
        Equal(0, _reader.LastRecognitionBatchesRun);
    }
    [Fact] public void HasGuaranteedOfficialVerdict_respects_unread_gaps_and_staff_blocks() {
        False(PageTextReader.HasGuaranteedOfficialVerdictForTest(["ISBN 978-0-00-000000-0"], [("All", 0.9), ("", 0), ("rights reserved", 0.9)], [true, false, true]));
        True(PageTextReader.HasGuaranteedOfficialVerdictForTest([], [("ISBN 978-0-00-000000-0", 0.95), ("", 0), ("All rights reserved", 0.95)], [true, false, true]));
        True(PageTextReader.HasGuaranteedOfficialVerdictForTest([], [("STAFF", 0.95), ("", 0), ("Original: Example Author", 0.95)], [true, false, true]));
        False(PageTextReader.HasGuaranteedOfficialVerdictForTest([], [("ISBN 978-0-00-000000-0", 0.95), ("Join our Discord", 0.95), ("", 0)], [true, true, false]));
    }
    [Fact] public async Task Early_exit_on_multi_tile_page_leaves_reader_clean_for_following_reads() {
        var colophon = Fixture("ocr-colophon.png");
        var credit = Fixture("ocr-credit-page.png");
        Equal(false, await _reader.IsScanlatorAsync(BuildTallStrip(colophon, credit, width: 600, trailingBlankHeight: 200), 1, colour: false, default));
        var afterCredit = await _reader.ReadAsync(credit, 1, default);
        NotNull(afterCredit);
        Contains("discord", afterCredit, OrdinalIgnoreCase);
        Contains("recruiting", afterCredit, OrdinalIgnoreCase);
    }
}
public sealed class PageTextReaderLifecycleTests(SharedPageTextReaderFixture shared) : PageTextReaderTestBase(shared), IClassFixture<SharedPageTextReaderFixture> {
    [Fact] public async Task Optimized_model_cache_reloads_and_recovers_from_corrupt_files() {
        var cacheDir = Combine(GetTempPath(), "maki-ocr-cache-" + Guid.NewGuid().ToString("N"));
        try {
            var credit = Fixture("ocr-credit-page.png");
            var colophon = Fixture("ocr-colophon.png");
            var expectedCredit = await _reader.ReadAsync(credit, 1, default);
            var expectedColophon = await _reader.ReadAsync(colophon, 1, default);
            using var cached = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, cacheDir);
            Equal(expectedCredit, await cached.ReadAsync(credit, 1, default));
            var cachedFiles = Directory.GetFiles(cacheDir, "*.onnx").OrderBy(x => x).ToArray();
            Equal(2, cachedFiles.Length);
            var initialWrites = cachedFiles.Select(File.GetLastWriteTimeUtc).ToArray();
            True(cached.ReleaseIfIdle(TimeSpan.Zero));
            Equal(expectedCredit, await cached.ReadAsync(credit, 1, default));
            Equal(expectedColophon, await cached.ReadAsync(colophon, 1, default));
            Equal(initialWrites, cachedFiles.Select(File.GetLastWriteTimeUtc).ToArray());
            True(cached.ReleaseIfIdle(TimeSpan.Zero));
            for (var attempt = 0; ; attempt++) {
                try { File.WriteAllBytes(cachedFiles[0], [0, 1, 2, 3, 4, 5]); break; }
                catch (IOException) when (attempt < 20) { await Task.Delay(100); }
            }
            Equal(expectedCredit, await cached.ReadAsync(credit, 1, default));
            True(new FileInfo(cachedFiles[0]).Length > 100_000);
        } finally {
            if (Directory.Exists(cacheDir)) {
                try { Directory.Delete(cacheDir, recursive: true); } catch (IOException) { }
            }
        }
    }
    [Fact] public async Task Unwritable_cache_folder_falls_back_to_source_models_without_disabling_ocr() {
        var blockingFile = Combine(GetTempPath(), "maki-ocr-cache-blocker-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(blockingFile, "not a directory");
        try { var credit = Fixture("ocr-credit-page.png"); var expected = await _reader.ReadAsync(credit, 1, default); using var fallback = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, blockingFile); var actual = await fallback.ReadAsync(credit, 1, default); True(fallback.Available); Equal(expected, actual); }
        finally {
            if (File.Exists(blockingFile)) { File.Delete(blockingFile); }
        }
    }
    [Fact] public async Task Overlapping_readers_share_env_arena_and_coexist_with_non_env_onnx_sessions() {
        var credit = Fixture("ocr-credit-page.png");
        var first = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        var second = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        using var opts = OnnxMemoryOptions.Create(intraOpThreads: 1, fixedShapes: false);
        using var plainSession = new InferenceSession(Combine(ModelsFolder, PageTextReader.DetectionFile), opts);
        var plainInputName = plainSession.InputMetadata.Keys.First();
        string? expected;
        try {
            await WhenAll(first.PrepareAsync(), second.PrepareAsync());
            var t1 = Task.Run(() => first.ReadAsync(credit, 1, default));
            var t2 = Task.Run(() => second.ReadAsync(credit, 1, default));
            var results = await WhenAll(t1, t2);
            expected = results[0];
            Equal(expected, results[1]);
            Contains("discord", expected ?? "", OrdinalIgnoreCase);
            first.Dispose();
            Equal(expected, await second.ReadAsync(credit, 1, default));
        } finally { first.Dispose(); second.Dispose(); }
        var tinyInput = new DenseTensor<float>([1, 3, 32, 32]);
        using (var output = plainSession.Run([NamedOnnxValue.CreateFromTensor(plainInputName, tinyInput)], plainSession.OutputNames)) { NotEmpty(output); }
        using var third = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        Equal(expected, await third.ReadAsync(credit, 1, default));
    }
    [Fact] public async Task Dispose_waits_for_in_flight_read_and_subsequent_calls_do_not_throw() {
        var credit = Fixture("ocr-credit-page.png");
        var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        await reader.PrepareAsync();
        using var enforceGate = ImageWorkGate.EnforceGateScope();
        var gateHeld = await ImageWorkGate.HoldAsync(ImageWorkGate.BudgetMegapixels);
        Task<string?> readTask;
        Task disposeTask;
        try { readTask = Task.Run(() => reader.ReadAsync(credit, 0.2, default)); await Task.Delay(50); disposeTask = Task.Run(reader.Dispose); await Task.Delay(50); False(disposeTask.IsCompleted); }
        finally { gateHeld.Dispose(); }
        await WhenAll(readTask, disposeTask);
        Null(await reader.ReadAsync(credit, 0.2, default));
        Null(await reader.ReadBottomAsync(credit, 0.2, default));
        await reader.PrepareAsync();
        False(reader.ReleaseIfIdle(TimeSpan.Zero));
        reader.Dispose();
    }
    [Fact] public void Width_aware_batching_keeps_normal_lines_at_six_and_shrinks_wide_banners() {
        var planned = new List<(int Start, int Length, int Width)>();
        int[] normalOrder = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        int[] normalWidths = [200, 210, 224, 250, 290, 310, 200, 220, 240, 260, 280, 320];
        PageTextReader.PlanRecognitionBatches(normalOrder, normalWidths, normalWidths.Length, 96, planned);
        Equal([(0, 6, 320), (6, 6, 320)], planned);
        int[] mixedOrder = [0, 1, 2, 3, 4, 5, 6, 7];
        int[] mixedWidths = [210, 224, 260, 290, 315, 960, 1024, 1440];
        PageTextReader.PlanRecognitionBatches(mixedOrder, mixedWidths, mixedWidths.Length, 96, planned);
        Equal([(0, 5, 320), (5, 1, 960), (6, 1, 1024), (7, 1, 1472)], planned);
        int[] wideOrder = [0, 1, 2, 3, 4];
        int[] wideWidths = [960, 960, 960, 1024, 1024];
        PageTextReader.PlanRecognitionBatches(wideOrder, wideWidths, wideWidths.Length, 96, planned);
        Equal([(0, 2, 960), (2, 1, 960), (3, 1, 1024), (4, 1, 1024)], planned);
        int[] outlierOrder = [2, 0, 3, 1, 4];
        int[] outlierWidths = [120, 512, 90, 240, 1300];
        PageTextReader.PlanRecognitionBatches(outlierOrder, outlierWidths, outlierWidths.Length, 96, planned);
        var covered = 0;
        foreach (var (start, length, width) in planned) {
            Equal(covered, start);
            InRange(length, 1, 6);
            if (width > 320) { True(length == 1 || length * width <= 6 * 320); }
            covered += length;
        }
        Equal(outlierOrder.Length, covered);
        Equal((4, 1, 1344), planned[^1]);
    }
    [Fact] public async Task Reads_mixed_aspect_page_with_wide_banner_and_normal_lines() {
        var credit = Fixture("ocr-credit-page.png");
        using var full = ImageCodec.Load(credit);
        using var src = full.Resize(0.5);
        using var srgb = src.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        using var u8 = flat.Cast(Enums.BandFormat.Uchar);
        using var rgb = u8.Bands == 3 ? u8.Copy() : u8.ExtractBand(0, 3);
        using var textMask = VipsImage.Text("MOONLIT SCANS DISCORD.GG/MOONLITPAGES RECRUITING TRANSLATORS PROOFREADERS TYPESETTERS CLEANERS REDRAWERS", font: "sans 18", dpi: 150);
        using var inverted = textMask.Invert();
        using var bannerRgb = inverted.Bandjoin(inverted, inverted).Cast(Enums.BandFormat.Uchar);
        var scale = Math.Min(1360.0 / bannerRgb.Width, 36.0 / bannerRgb.Height);
        using var bannerScaled = bannerRgb.Resize(scale, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        using var banner = bannerScaled.Embed(20, 4, 1400, 44, extend: Enums.Extend.White);
        using var pad = VipsImage.Black(1400, 32, bands: 3).Invert().Cast(Enums.BandFormat.Uchar);
        using var narrow = rgb.Resize(700.0 / rgb.Width, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        using var narrowPadded = narrow.Embed(0, 0, 1400, narrow.Height, extend: Enums.Extend.White);
        using var top = banner.Join(pad, Enums.Direction.Vertical, expand: true, background: [255, 255, 255]);
        using var composed = top.Join(narrowPadded, Enums.Direction.Vertical, expand: true, background: [255, 255, 255]);
        var bytes = composed.JpegsaveBuffer(q: 90);
        var text = await _reader.ReadAsync(bytes, 1, default);
        NotNull(text);
        Contains("translators", text, OrdinalIgnoreCase);
        Contains("discord", text, OrdinalIgnoreCase);
        Contains("recruiting", text, OrdinalIgnoreCase);
    }
    [Fact] public void Band_streamed_tall_tiles_match_full_decode_bit_for_bit_across_formats_and_shares() {
        var credit = Fixture("ocr-credit-page.png");
        var colophon = Fixture("ocr-colophon.png");
        using var topSrc = ImageCodec.Load(credit);
        using var botSrc = ImageCodec.Load(colophon);
        using var topSrgb = topSrc.Colourspace(Enums.Interpretation.Srgb);
        using var botSrgb = botSrc.Colourspace(Enums.Interpretation.Srgb);
        using var topFlat = topSrgb.HasAlpha() ? topSrgb.Flatten(background: [255, 255, 255]) : topSrgb.Copy();
        using var botFlat = botSrgb.HasAlpha() ? botSrgb.Flatten(background: [255, 255, 255]) : botSrgb.Copy();
        using var topRgb = topFlat.Cast(Enums.BandFormat.Uchar);
        using var botRgb = botFlat.Cast(Enums.BandFormat.Uchar);
        using var topScaled = topRgb.Resize(301.0 / topRgb.Width, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        using var botScaled = botRgb.Resize(301.0 / botRgb.Width, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        var spacerH = Math.Max(100, 1407 - topScaled.Height - botScaled.Height);
        using var spacer = VipsImage.Black(301, spacerH, bands: 3).Invert().Cast(Enums.BandFormat.Uchar);
        using var t1 = topScaled.Join(spacer, Enums.Direction.Vertical, expand: true, background: [255, 255, 255]);
        using var strip = t1.Join(botScaled, Enums.Direction.Vertical, expand: true, background: [255, 255, 255]);
        using var rgba = strip.BandjoinConst([180]);
        using var grey = strip.Colourspace(Enums.Interpretation.Bw);
        using var cmyk = strip.Colourspace(Enums.Interpretation.Cmyk);
        var samples = new List<byte[]> {
            strip.JpegsaveBuffer(q: 88),
            strip.JpegsaveBuffer(q: 88, interlace: true),
            cmyk.JpegsaveBuffer(q: 88),
            strip.PngsaveBuffer(compression: 1),
            strip.PngsaveBuffer(compression: 1, interlace: true),
            rgba.PngsaveBuffer(compression: 1),
            grey.PngsaveBuffer(compression: 1),
            strip.WebpsaveBuffer(q: 85),
            strip.GifsaveBuffer(),
            strip.HeifsaveBuffer(q: 60, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1, effort: 0),
        };
        (double Share, bool Bottom)[] regions =
        [(1.0, false), (0.67, false), (0.67, true),];
        foreach (var sample in samples) {
            foreach (var (share, bottom) in regions) {
                using var full = PageTextReader.Decode(sample, share, bottom);
                var streamed = PageTextReader.StreamTilesForTest(sample, share, bottom);
                True(streamed.Count > 1, "Expected multi-tile strip for band streaming parity test.");
                foreach (var (top, tileBottom, width, pixels) in streamed) { Equal(full.Width, width); var expected = full.Rows(top, tileBottom - top).ToArray(); Equal(expected, pixels); }
            }
        }
    }
    [Fact] public async Task End_of_chapter_shrink_releases_retained_standard_page_arena_without_unloading_models() {
        var credit = Fixture("ocr-credit-page.png");
        using var src = ImageCodec.Load(credit);
        using var standard = src.Resize(1000.0 / src.Width, vscale: 1435.0 / src.Height, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        var standardBytes = standard.JpegsaveBuffer(q: 88);
        var first = await _reader.ReadAsync(standardBytes, 1, default);
        NotNull(first);
        True(_reader.HasRetainedArena);
        var shrinksAfterFirst = _reader.ArenaShrinkCount;
        Equal(first, await _reader.ReadAsync(standardBytes, 1, default));
        Equal(shrinksAfterFirst, _reader.ArenaShrinkCount);
        True(_reader.HasRetainedArena);
        True(_reader.ShrinkArenaIfIdle());
        False(_reader.HasRetainedArena);
        Equal(shrinksAfterFirst + 1, _reader.ArenaShrinkCount);
        False(_reader.ShrinkArenaIfIdle());
        Equal(shrinksAfterFirst + 1, _reader.ArenaShrinkCount);
        Equal(first, await _reader.ReadAsync(standardBytes, 1, default));
        True(_reader.HasRetainedArena);
        using var enforceGate = ImageWorkGate.EnforceGateScope();
        var gateHeld = await ImageWorkGate.HoldAsync(ImageWorkGate.BudgetMegapixels);
        Task<string?> inFlight;
        try { inFlight = _reader.ReadAsync(standardBytes, 1, default); False(_reader.ShrinkArenaIfIdle()); }
        finally { gateHeld.Dispose(); }
        Equal(first, await inFlight);
        True(_reader.ShrinkArenaIfIdle());
    }
}
