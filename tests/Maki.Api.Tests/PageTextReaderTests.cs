using Maki.Api.Services.Ocr;
using Maki.Core.Images;
using Maki.Metadata.Embedding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Api.Tests;

public sealed class SharedPageTextReaderFixture : IDisposable
{
    public PageTextReader Reader { get; } = new(
        NullLogger<PageTextReader>.Instance,
        PageTextReaderTestBase.ModelsFolder,
        PageTextReaderTestBase.SharedOcrCacheDir);

    public void Dispose() => Reader.Dispose();
}

/// <summary>
/// The bundled OCR models on two invented pages. Text is compared loosely: libvips and Pillow (which
/// the reference pipeline used) resample a little differently.
/// </summary>
public abstract class PageTextReaderTestBase : IDisposable
{
    internal static readonly string ModelsFolder = Path.Combine(AppContext.BaseDirectory, PageTextReader.FolderName);

    private static readonly Lazy<string> SharedOcrCache = new(() =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "maki-ocr-test-cache-v1");
        Directory.CreateDirectory(dir);
        using var warm = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, dir);
        warm.PrepareAsync().GetAwaiter().GetResult();
        return dir;
    });

    internal static string SharedOcrCacheDir => SharedOcrCache.Value;

    private readonly bool _ownsReader;
    protected readonly PageTextReader _reader;

    protected PageTextReaderTestBase(SharedPageTextReaderFixture? shared = null)
    {
        if (shared is not null)
        {
            _reader = shared.Reader;
            _ownsReader = false;
        }
        else
        {
            _reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
            _ownsReader = true;
        }
    }

    public void Dispose()
    {
        if (_ownsReader)
        {
            _reader.Dispose();
        }
    }

    protected static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ocr", name));

    protected static (byte[] Pixels, int Width, int Height) ReferenceCrop(
        byte[] source, int w, int h, double cx, double cy, double ux, double uy, double length, double thickness)
    {
        var wd = Math.Max(1, (int)Math.Round(length));
        var ht = Math.Max(1, (int)Math.Round(thickness));
        double vx = -uy, vy = ux;
        var ox = cx - ux * length / 2 - vx * thickness / 2;
        var oy = cy - uy * length / 2 - vy * thickness / 2;
        var output = new byte[wd * ht * 3];
        for (var y = 0; y < ht; y++)
        {
            for (var x = 0; x < wd; x++)
            {
                var sx = ux * x + vx * y + ox;
                var sy = uy * x + vy * y + oy;
                var ix = (int)Math.Floor(sx);
                var iy = (int)Math.Floor(sy);
                var (ax, ay) = (sx - ix, sy - iy);
                int xa = Math.Clamp(ix, 0, w - 1), xb = Math.Clamp(ix + 1, 0, w - 1);
                int ya = Math.Clamp(iy, 0, h - 1), yb = Math.Clamp(iy + 1, 0, h - 1);
                for (var c = 0; c < 3; c++)
                {
                    var top = source[(ya * w + xa) * 3 + c] * (1 - ax) + source[(ya * w + xb) * 3 + c] * ax;
                    var bottom = source[(yb * w + xa) * 3 + c] * (1 - ax) + source[(yb * w + xb) * 3 + c] * ax;
                    output[(y * wd + x) * 3 + c] = (byte)Math.Clamp(Math.Round(top * (1 - ay) + bottom * ay), 0, 255);
                }
            }
        }

        return (output, wd, ht);
    }

    protected static byte[] BuildTallStrip(byte[] topBytes, byte[] bottomBytes, int width, int trailingBlankHeight)
    {
        using var topSrc = ImageCodec.Load(topBytes);
        using var botSrc = ImageCodec.Load(bottomBytes);
        using var topScaled = topSrc.Resize((double)width / topSrc.Width, kernel: Enums.Kernel.Lanczos3);
        using var botScaled = botSrc.Resize((double)width / botSrc.Width, kernel: Enums.Kernel.Lanczos3);
        using var spacer = VipsImage.Black(width, 900, bands: 3).Invert().Cast(Enums.BandFormat.Uchar);
        using var tail = VipsImage.Black(width, trailingBlankHeight, bands: 3).Invert().Cast(Enums.BandFormat.Uchar);
        using var joined = VipsImage.Arrayjoin([topScaled, spacer, botScaled, tail], across: 1);
        return joined.JpegsaveBuffer(q: 90);
    }

    protected static (byte[] Pixels, int Width, int Height) ReferenceDecode(byte[] image, double share, bool bottom)
    {
        using var source = ImageCodec.Load(image);
        using var srgb = source.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        using var cast = flat.Cast(Enums.BandFormat.Uchar);
        var rows = bottom ? cast.Height - (int)Math.Floor(cast.Height * (1 - share)) : (int)(cast.Height * share);
        var height = share >= 1 ? cast.Height : Math.Clamp(rows, Math.Min(8, cast.Height), cast.Height);
        using var cut = height == cast.Height ? cast.Copy() : cast.Crop(0, bottom ? cast.Height - height : 0, cast.Width, height);
        using var rgb = cut.Bands switch
        {
            3 => cut.Copy(),
            > 3 => cut.ExtractBand(0, 3),
            _ => cut.Bandjoin(cut, cut),
        };
        return (rgb.WriteToMemory<byte>(), rgb.Width, rgb.Height);
    }

    protected static byte[] ReferenceResize(byte[] source, int width, int height, int newWidth, int newHeight)
    {
        static (int Start, float[] Weights)[] Coefficients(int size, int newSize)
        {
            var scale = (double)size / newSize;
            var filterScale = Math.Max(scale, 1.0);
            var support = filterScale;
            var table = new (int, float[])[newSize];
            for (var i = 0; i < newSize; i++)
            {
                var centre = (i + 0.5) * scale;
                var start = Math.Max((int)(centre - support + 0.5), 0);
                var end = Math.Min((int)(centre + support + 0.5), size);
                var weights = new float[Math.Max(1, end - start)];
                double total = 0;
                for (var k = 0; k < end - start; k++)
                {
                    var distance = Math.Abs((start + k - centre + 0.5) / filterScale);
                    var weight = distance < 1 ? 1 - distance : 0;
                    weights[k] = (float)weight;
                    total += weight;
                }

                if (total > 0)
                {
                    for (var k = 0; k < weights.Length; k++) weights[k] = (float)(weights[k] / total);
                }
                else
                {
                    start = Math.Min(start, size - 1);
                    weights = [1f];
                }

                table[i] = (start, weights);
            }

            return table;
        }

        var columns = Coefficients(width, newWidth);
        var rows = Coefficients(height, newHeight);
        var across = new float[height * newWidth * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < newWidth; x++)
            {
                var (start, weights) = columns[x];
                float r = 0, g = 0, b = 0;
                for (var k = 0; k < weights.Length; k++)
                {
                    var at = (y * width + start + k) * 3;
                    r += source[at] * weights[k];
                    g += source[at + 1] * weights[k];
                    b += source[at + 2] * weights[k];
                }

                var to = (y * newWidth + x) * 3;
                (across[to], across[to + 1], across[to + 2]) = (r, g, b);
            }
        }

        var output = new byte[newHeight * newWidth * 3];
        for (var y = 0; y < newHeight; y++)
        {
            var (start, weights) = rows[y];
            for (var i = 0; i < newWidth * 3; i++)
            {
                float sum = 0;
                for (var k = 0; k < weights.Length; k++) sum += across[(start + k) * newWidth * 3 + i] * weights[k];
                output[y * newWidth * 3 + i] = (byte)Math.Clamp(MathF.Round(sum), 0, 255);
            }
        }

        return output;
    }
}

public sealed class PageTextReaderTests(SharedPageTextReaderFixture shared) : PageTextReaderTestBase(shared), IClassFixture<SharedPageTextReaderFixture>
{

    [Fact]
    public async Task Reads_a_credit_page_including_its_slanted_line()
    {
        var text = await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 1, default);

        Assert.NotNull(text);
        Assert.Contains("discord", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recruiting", text, StringComparison.OrdinalIgnoreCase);
        Assert.True(CreditText.IsScanlator(text, colour: true));
    }

    [Fact]
    public async Task Reads_a_colophon_as_a_publishers_page()
    {
        var text = await _reader.ReadAsync(Fixture("ocr-colophon.png"), 1, default);

        Assert.NotNull(text);
        Assert.Contains("isbn", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("all rights reserved", text, StringComparison.OrdinalIgnoreCase);
        Assert.False(CreditText.IsScanlator(text, colour: false));
    }

    [Fact]
    public async Task Reads_only_the_share_of_the_page_it_is_given()
    {
        var text = await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default);

        Assert.NotNull(text);
        Assert.Contains("moonlit", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("discord", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reads_only_the_bottom_share_when_asked_for_the_bottom()
    {
        var text = await _reader.ReadBottomAsync(Fixture("ocr-credit-page.png"), 0.3, default);

        Assert.NotNull(text);
        Assert.Contains("recruiting", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("moonlit", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("discord", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 1, default), await _reader.ReadBottomAsync(Fixture("ocr-credit-page.png"), 1, default));
    }

    [Fact]
    public async Task A_page_that_is_not_an_image_reads_as_nothing()
    {
        Assert.Null(await _reader.ReadAsync([1, 2, 3, 4], 1, default));
        Assert.True(_reader.Available);
    }

    [Fact]
    public async Task Without_the_models_the_reader_is_not_available()
    {
        using var missing = new PageTextReader(
            NullLogger<PageTextReader>.Instance, Path.Combine(Path.GetTempPath(), "maki-no-ocr-" + Guid.NewGuid().ToString("N")));

        Assert.Null(await missing.ReadAsync(Fixture("ocr-credit-page.png"), 1, default));
        Assert.False(missing.Available);
    }

    [Fact]
    public async Task Idle_models_are_released_and_load_again_on_the_next_read()
    {
        using var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        await reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default);
        Assert.True(reader.HasScratch);

        Assert.True(reader.ReleaseIfIdle(TimeSpan.Zero));
        Assert.False(reader.HasScratch);
        Assert.False(reader.ReleaseIfIdle(TimeSpan.Zero));
        Assert.Contains("moonlit", await reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default) ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(reader.HasScratch);
    }

    [Fact]
    public async Task Reads_multi_tile_tall_webtoon_strip_with_empty_trailing_sliver()
    {
        // Build a 600 x 3400 strip (3 tiles, ending with a blank white sliver that has 0 boxes)
        // so both zero-copy multi-tile slicing and the 0-box trailing arena flush execute.
        var strip = BuildTallStrip(Fixture("ocr-credit-page.png"), Fixture("ocr-colophon.png"), width: 600, trailingBlankHeight: 300);

        var full = await _reader.ReadAsync(strip, 1, default);
        Assert.NotNull(full);
        Assert.Contains("discord", full, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isbn", full, StringComparison.OrdinalIgnoreCase);

        var bottom = await _reader.ReadBottomAsync(strip, 0.35, default);
        Assert.NotNull(bottom);
        Assert.Contains("isbn", bottom, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reuses_scratch_buffers_across_growing_and_shrinking_pages_with_identical_output()
    {
        var credit = Fixture("ocr-credit-page.png");
        var colophon = Fixture("ocr-colophon.png");
        var tall = BuildTallStrip(credit, colophon, width: 540, trailingBlankHeight: 200);

        // First read each with a fresh reader sharing the pre-warmed optimized-model cache folder.
        var cacheDir = SharedOcrCacheDir;
        async Task<string?> ReadFreshAsync(byte[] image, double share)
        {
            using var fresh = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, cacheDir);
            return await fresh.ReadAsync(image, share, default);
        }

        var refSmallTop = await ReadFreshAsync(credit, 0.2);
        var refCredit = await ReadFreshAsync(credit, 1);
        var refColophon = await ReadFreshAsync(colophon, 1);
        var refTall = await ReadFreshAsync(tall, 1);

        // Now alternate tiny -> giant multi-tile -> tiny -> full on one dedicated reader instance.
        using var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, cacheDir);
        Assert.Equal(refSmallTop, await reader.ReadAsync(credit, 0.2, default));
        Assert.Equal(refTall, await reader.ReadAsync(tall, 1, default));
        Assert.Equal(refSmallTop, await reader.ReadAsync(credit, 0.2, default));
        Assert.Equal(refColophon, await reader.ReadAsync(colophon, 1, default));
        Assert.Equal(refCredit, await reader.ReadAsync(credit, 1, default));
    }
}

public sealed class PageTextReaderDecodeTests(SharedPageTextReaderFixture shared) : PageTextReaderTestBase(shared), IClassFixture<SharedPageTextReaderFixture>
{
    [Fact]
    public void Sequential_native_decode_matches_reference_across_formats_and_shares()
    {
        var credit = Fixture("ocr-credit-page.png");
        using var full = ImageCodec.Load(credit);
        using var src = full.Resize(0.5);

        using var rgba = src.HasAlpha() ? src.Copy() : src.BandjoinConst([180]);
        using var grey = src.Colourspace(Enums.Interpretation.Bw);
        using var cmyk = src.Colourspace(Enums.Interpretation.Cmyk);
        using var u16 = src.Cast(Enums.BandFormat.Ushort);
        using var tiny = VipsImage.Black(4, 4, bands: 3).Cast(Enums.BandFormat.Uchar);

        var samples = new List<byte[]>
        {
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

        if (JpegXl.IsAvailable)
        {
            using var srgb = src.Colourspace(Enums.Interpretation.Srgb);
            using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
            samples.Add(JpegXl.Encode(flat.WriteToMemory<byte>(), flat.Width, flat.Height, 3, distance: 1.5f, effort: 3));
        }

        (double Share, bool Bottom)[] regions =
        [
            (1.0, false),
            (0.25, false),
            (0.3, true),
            (0.01, false),
            (0.01, true),
        ];

        foreach (var sample in samples)
        {
            foreach (var (share, bottom) in regions)
            {
                var expected = ReferenceDecode(sample, share, bottom);
                using var actual = PageTextReader.Decode(sample, share, bottom);

                Assert.Equal(expected.Width, actual.Width);
                Assert.Equal(expected.Height, actual.Height);
                Assert.Equal(3, actual.Bands);
                Assert.Equal(expected.Pixels, actual.Span.ToArray());
            }
        }
    }

    [Fact]
    public void Streaming_resample_matches_reference_bit_for_bit()
    {
        (int W, int H, int NewW, int NewH)[] cases =
        [
            (64, 48, 32, 24),
            (37, 53, 91, 48),
            (120, 260, 64, 128),
            (13, 7, 13, 7),
            (1, 1, 16, 16),
            (19, 11, 1, 1),
        ];

        var scratch = new ResampleScratch();
        float[] mean = [0.485f, 0.456f, 0.406f];
        float[] std = [0.229f, 0.224f, 0.225f];

        foreach (var (w, h, nw, nh) in cases)
        {
            var src = new byte[w * h * 3];
            for (var i = 0; i < src.Length; i++)
            {
                src[i] = (byte)((i * 73 + 29) & 0xFF);
            }

            var expected = ReferenceResize(src, w, h, nw, nh);

            var detActual = new float[3 * nw * nh];
            Resample.ResizeToDetectionTensor(src, w, h, nw, nh, detActual, mean, std, scratch);
            var plane = nw * nh;
            for (var i = 0; i < plane; i++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var exp = (expected[i * 3 + (2 - c)] / 255f - mean[c]) / std[c];
                    Assert.Equal(exp, detActual[c * plane + i]);
                }
            }

            var strideW = nw + 7;
            var recActual = new float[3 * nh * strideW];
            Resample.ResizeToRecognitionTensor(src, w, h, nw, nh, strideW, recActual, scratch);
            var recPlane = nh * strideW;
            for (var y = 0; y < nh; y++)
            {
                for (var x = 0; x < strideW; x++)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        var exp = x < nw ? expected[(y * nw + x) * 3 + (2 - c)] / 127.5f - 1f : 0f;
                        Assert.Equal(exp, recActual[c * recPlane + y * strideW + x]);
                    }
                }
            }
        }
    }

    [Fact]
    public void CropInto_matches_reference_bit_for_bit_on_rotated_boxes()
    {
        const int w = 128;
        const int h = 96;
        var src = new byte[w * h * 3];
        for (var i = 0; i < src.Length; i++)
        {
            src[i] = (byte)((i * 53 + 17) & 0xFF);
        }

        double[] angles = [0.0, 0.17, -0.31, 0.7853981633974483, 1.23, -1.11, Math.PI / 2];
        foreach (var theta in angles)
        {
            var ux = Math.Cos(theta);
            var uy = Math.Sin(theta);
            var expected = ReferenceCrop(src, w, h, cx: 63.3, cy: 47.7, ux, uy, length: 41.6, thickness: 17.4);
            var (actual, wd, ht) = PageTextReader.CropForTest(src, w, h, cx: 63.3, cy: 47.7, ux, uy, length: 41.6, thickness: 17.4);

            Assert.Equal(expected.Width, wd);
            Assert.Equal(expected.Height, ht);
            Assert.Equal(expected.Pixels, actual);
        }

        // Exercise upright horizontal fast paths: integer-aligned, fractional (including near-0.5 rounding edge), and clamped past image edges.
        (double Cx, double Cy, double Len, double Thick)[] uprightCases =
        [
            (40.0, 30.0, 20.0, 12.0),
            (63.37, 47.73, 41.6, 17.4),
            (10.4999999999999991, 10.5, 20.0, 10.0),
            (2.2, 1.5, 16.0, 10.0),
            (w - 2.3, h - 1.7, 18.0, 12.0),
        ];
        foreach (var (cx, cy, len, thick) in uprightCases)
        {
            var expected = ReferenceCrop(src, w, h, cx, cy, ux: 1.0, uy: 0.0, length: len, thickness: thick);
            var (actual, wd, ht) = PageTextReader.CropForTest(src, w, h, cx, cy, ux: 1.0, uy: 0.0, length: len, thickness: thick);

            Assert.Equal(expected.Width, wd);
            Assert.Equal(expected.Height, ht);
            Assert.Equal(expected.Pixels, actual);
        }
    }

    [Fact]
    public void CropInto_rejects_oversized_dimensions_before_allocating()
    {
        var tiny = new byte[4 * 4 * 3];
        Assert.Throws<OverflowException>(() =>
            PageTextReader.CropForTest(tiny, 4, 4, cx: 2, cy: 2, ux: 1, uy: 0, length: 39_600, thickness: 39_600));
    }

    [Fact]
    public async Task Narrow_batch_widths_match_320px_baseline_text_on_fixtures()
    {
        var credit = Fixture("ocr-credit-page.png");
        var colophon = Fixture("ocr-colophon.png");

        using var wide = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir) { MinRecognitionWidth = 320 };
        using var narrow = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir) { MinRecognitionWidth = 96 };

        var wideCredit = await wide.ReadAsync(credit, 1, default);
        var wideColophon = await wide.ReadAsync(colophon, 1, default);
        var narrowCredit = await narrow.ReadAsync(credit, 1, default);
        var narrowColophon = await narrow.ReadAsync(colophon, 1, default);
        Assert.Equal(wideCredit, narrowCredit);
        Assert.Equal(wideColophon, narrowColophon);
    }

    [Fact]
    public async Task IsScanlatorAsync_matches_full_read_and_exits_early_on_colophon()
    {
        var colophon = Fixture("ocr-colophon.png");
        var credit = Fixture("ocr-credit-page.png");

        var fullColophon = await _reader.ReadAsync(colophon, 1, default);
        var fullBatches = _reader.LastRecognitionBatchesRun;
        Assert.NotNull(fullColophon);
        Assert.False(CreditText.IsScanlator(fullColophon, colour: false));

        var probeColophon = await _reader.IsScanlatorAsync(colophon, 1, colour: false, default);
        var probeBatches = _reader.LastRecognitionBatchesRun;
        Assert.Equal(false, probeColophon);
        Assert.True(probeBatches < fullBatches, $"Expected early exit to run fewer batches than {fullBatches}, ran {probeBatches}.");

        Assert.Equal(true, await _reader.IsScanlatorAsync(credit, 1, colour: false, default));
        Assert.Null(await _reader.IsScanlatorAsync([1, 2, 3, 4], 1, colour: false, default));
        Assert.Equal(0, _reader.LastRecognitionBatchesRun);
    }

    [Fact]
    public void HasGuaranteedOfficialVerdict_respects_unread_gaps_and_staff_blocks()
    {
        // A publisher phrase split across an unread slot must not falsely bridge and trigger early exit.
        Assert.False(PageTextReader.HasGuaranteedOfficialVerdictForTest(
            ["ISBN 978-0-00-000000-0"],
            [("All", 0.9), ("", 0), ("rights reserved", 0.9)],
            [true, false, true]));

        // Two complete official markers across recognized slots guarantee false even with unread slots left.
        Assert.True(PageTextReader.HasGuaranteedOfficialVerdictForTest(
            [],
            [("ISBN 978-0-00-000000-0", 0.95), ("", 0), ("All rights reserved", 0.95)],
            [true, false, true]));

        // An official STAFF + Original: block spanning an unread slot weighs as two markers and exits early.
        Assert.True(PageTextReader.HasGuaranteedOfficialVerdictForTest(
            [],
            [("STAFF", 0.95), ("", 0), ("Original: Example Author", 0.95)],
            [true, false, true]));

        // A single official marker beside a strong scanlator sign must NOT exit early.
        Assert.False(PageTextReader.HasGuaranteedOfficialVerdictForTest(
            [],
            [("ISBN 978-0-00-000000-0", 0.95), ("Join our Discord", 0.95), ("", 0)],
            [true, true, false]));
    }

    [Fact]
    public async Task Early_exit_on_multi_tile_page_leaves_reader_clean_for_following_reads()
    {
        var colophon = Fixture("ocr-colophon.png");
        var credit = Fixture("ocr-credit-page.png");
        var tallOfficial = BuildTallStrip(colophon, credit, width: 600, trailingBlankHeight: 200);

        Assert.Equal(false, await _reader.IsScanlatorAsync(tallOfficial, 1, colour: false, default));
        var afterCredit = await _reader.ReadAsync(credit, 1, default);
        Assert.NotNull(afterCredit);
        Assert.Contains("discord", afterCredit, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recruiting", afterCredit, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class PageTextReaderLifecycleTests(SharedPageTextReaderFixture shared) : PageTextReaderTestBase(shared), IClassFixture<SharedPageTextReaderFixture>
{
    [Fact]
    public async Task Optimized_model_cache_reloads_and_recovers_from_corrupt_files()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "maki-ocr-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var credit = Fixture("ocr-credit-page.png");
            var colophon = Fixture("ocr-colophon.png");
            var expectedCredit = await _reader.ReadAsync(credit, 0.2, default);
            var expectedColophon = await _reader.ReadAsync(colophon, 1, default);
            Assert.NotNull(expectedCredit);

            using var cached = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, cacheDir);
            Assert.Equal(expectedCredit, await cached.ReadAsync(credit, 0.2, default));

            static bool IsWhole(string file) => new FileInfo(file).Length > 100_000;

            // A cache write gives up after two seconds of a scanner holding the new file; the next load writes it.
            async Task ReloadUntilCachedAsync()
            {
                for (var attempt = 0; attempt < 5 && Directory.GetFiles(cacheDir, "*.onnx").Count(IsWhole) < 2; attempt++)
                {
                    Assert.True(cached.ReleaseIfIdle(TimeSpan.Zero));
                    Assert.Equal(expectedCredit, await cached.ReadAsync(credit, 0.2, default));
                }
            }

            await ReloadUntilCachedAsync();
            var cachedFiles = Directory.GetFiles(cacheDir, "*.onnx").OrderBy(x => x).ToArray();
            Assert.Equal(2, cachedFiles.Length);
            var initialWrites = cachedFiles.Select(File.GetLastWriteTimeUtc).ToArray();

            // Reload from cached optimized models without rewriting them.
            Assert.True(cached.ReleaseIfIdle(TimeSpan.Zero));
            Assert.Equal(expectedCredit, await cached.ReadAsync(credit, 0.2, default));
            Assert.Equal(expectedColophon, await cached.ReadAsync(colophon, 1, default));
            Assert.Equal(initialWrites, cachedFiles.Select(File.GetLastWriteTimeUtc).ToArray());

            // Corrupt a cached file and verify load transparently rebuilds from source.
            Assert.True(cached.ReleaseIfIdle(TimeSpan.Zero));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.WriteAllBytes(cachedFiles[0], [0, 1, 2, 3, 4, 5]);
                    break;
                }
                catch (IOException) when (attempt < 20)
                {
                    await Task.Delay(100);
                }
            }
            Assert.Equal(expectedCredit, await cached.ReadAsync(credit, 0.2, default));
            await ReloadUntilCachedAsync();
            Assert.True(IsWhole(cachedFiles[0]));
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                try { Directory.Delete(cacheDir, recursive: true); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task Unwritable_cache_folder_falls_back_to_source_models_without_disabling_ocr()
    {
        var blockingFile = Path.Combine(Path.GetTempPath(), "maki-ocr-cache-blocker-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(blockingFile, "not a directory");
        try
        {
            var credit = Fixture("ocr-credit-page.png");
            var expected = await _reader.ReadAsync(credit, 1, default);

            using var fallback = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, blockingFile);
            var actual = await fallback.ReadAsync(credit, 1, default);

            Assert.True(fallback.Available);
            Assert.Equal(expected, actual);
        }
        finally
        {
            if (File.Exists(blockingFile))
            {
                File.Delete(blockingFile);
            }
        }
    }

    [Fact]
    public async Task Overlapping_readers_share_env_arena_and_coexist_with_non_env_onnx_sessions()
    {
        var credit = Fixture("ocr-credit-page.png");

        var first = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        var second = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        using var opts = OnnxMemoryOptions.Create(intraOpThreads: 1, fixedShapes: false);
        using var plainSession = new InferenceSession(Path.Combine(ModelsFolder, PageTextReader.DetectionFile), opts);
        var plainInputName = plainSession.InputMetadata.Keys.First();

        string? expected;
        try
        {
            await Task.WhenAll(first.PrepareAsync(), second.PrepareAsync());

            // Drive concurrent inference on both readers simultaneously across separate thread-pool tasks.
            var t1 = Task.Run(() => first.ReadAsync(credit, 1, default));
            var t2 = Task.Run(() => second.ReadAsync(credit, 1, default));
            var results = await Task.WhenAll(t1, t2);
            expected = results[0];
            Assert.Equal(expected, results[1]);
            Assert.Contains("discord", expected ?? "", StringComparison.OrdinalIgnoreCase);

            // Disposing the first reader must keep the shared env arena alive for the second.
            first.Dispose();
            Assert.Equal(expected, await second.ReadAsync(credit, 1, default));
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }

        // The ordinary non-env session must still run inference cleanly after the env arena is unregistered.
        var tinyInput = new DenseTensor<float>([1, 3, 32, 32]);
        using (var output = plainSession.Run([NamedOnnxValue.CreateFromTensor(plainInputName, tinyInput)], plainSession.OutputNames))
        {
            Assert.NotEmpty(output);
        }

        // After all readers dispose and unregister the env arena, a fresh reader re-registers cleanly.
        using var third = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        Assert.Equal(expected, await third.ReadAsync(credit, 1, default));
    }

    [Fact]
    public async Task Dispose_waits_for_in_flight_read_and_subsequent_calls_do_not_throw()
    {
        var credit = Fixture("ocr-credit-page.png");
        var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        await reader.PrepareAsync();

        // Occupy the entire image gate budget so ReadAsync blocks inside ImageWorkGate.RunAsync while holding _gate.
        using var enforceGate = ImageWorkGate.EnforceGateScope();
        var gateHeld = await ImageWorkGate.HoldAsync(ImageWorkGate.BudgetMegapixels);
        Task<string?> readTask;
        Task disposeTask;
        try
        {
            readTask = Task.Run(() => reader.ReadAsync(credit, 0.2, default));
            // Give ReadAsync time to acquire _gate and queue behind ImageWorkGate.
            await Task.Delay(50);

            disposeTask = Task.Run(reader.Dispose);
            await Task.Delay(50);
            Assert.False(disposeTask.IsCompleted);
        }
        finally
        {
            gateHeld.Dispose();
        }

        // Both must complete cleanly without native crashes or ObjectDisposedException.
        await Task.WhenAll(readTask, disposeTask);
        Assert.Null(await reader.ReadAsync(credit, 0.2, default));
        Assert.Null(await reader.ReadBottomAsync(credit, 0.2, default));
        await reader.PrepareAsync();
        Assert.False(reader.ReleaseIfIdle(TimeSpan.Zero));
        reader.Dispose();
    }

    [Fact]
    public void Width_aware_batching_keeps_normal_lines_at_six_and_shrinks_wide_banners()
    {
        var planned = new List<(int Start, int Length, int Width)>();

        // 12 uniform normal lines stay in full batches of 6.
        int[] normalOrder = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        int[] normalWidths = [200, 210, 224, 250, 290, 310, 200, 220, 240, 260, 280, 320];
        PageTextReader.PlanRecognitionBatches(normalOrder, normalWidths, normalWidths.Length, 96, planned);
        Assert.Equal([(0, 6, 320), (6, 6, 320)], planned);

        // Mixed page: 5 normal lines + 960 px banner + 1024 px banner + 1440 px banner.
        int[] mixedOrder = [0, 1, 2, 3, 4, 5, 6, 7];
        int[] mixedWidths = [210, 224, 260, 290, 315, 960, 1024, 1440];
        PageTextReader.PlanRecognitionBatches(mixedOrder, mixedWidths, mixedWidths.Length, 96, planned);
        Assert.Equal([(0, 5, 320), (5, 1, 960), (6, 1, 1024), (7, 1, 1472)], planned);

        // Multiple wide banners cap total batch width to Batch * LineWidth (1920): two 960px fit, third splits;
        // 1024px+ banners always drop to batch size 1.
        int[] wideOrder = [0, 1, 2, 3, 4];
        int[] wideWidths = [960, 960, 960, 1024, 1024];
        PageTextReader.PlanRecognitionBatches(wideOrder, wideWidths, wideWidths.Length, 96, planned);
        Assert.Equal([(0, 2, 960), (2, 1, 960), (3, 1, 1024), (4, 1, 1024)], planned);

        // Narrow crops are never dragged into an outlier wide batch, and all items stay covered in exact order.
        int[] outlierOrder = [2, 0, 3, 1, 4];
        int[] outlierWidths = [120, 512, 90, 240, 1300];
        PageTextReader.PlanRecognitionBatches(outlierOrder, outlierWidths, outlierWidths.Length, 96, planned);
        var covered = 0;
        foreach (var (start, length, width) in planned)
        {
            Assert.Equal(covered, start);
            Assert.InRange(length, 1, 6);
            if (width > 320)
            {
                Assert.True(length == 1 || length * width <= 6 * 320);
            }

            covered += length;
        }

        Assert.Equal(outlierOrder.Length, covered);
        Assert.Equal((4, 1, 1344), planned[^1]);
    }

    [Fact]
    public async Task Reads_mixed_aspect_page_with_wide_banner_and_normal_lines()
    {
        var credit = Fixture("ocr-credit-page.png");
        using var full = ImageCodec.Load(credit);
        using var src = full.Resize(0.5);
        using var srgb = src.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        using var u8 = flat.Cast(Enums.BandFormat.Uchar);
        using var rgb = u8.Bands == 3 ? u8.Copy() : u8.ExtractBand(0, 3);

        // Compose a wide 1400px banner line above the normal credit page.
        using var textMask = VipsImage.Text(
            "MOONLIT SCANS DISCORD.GG/MOONLITPAGES RECRUITING TRANSLATORS PROOFREADERS TYPESETTERS CLEANERS REDRAWERS",
            font: "sans 18", dpi: 150);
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

        Assert.NotNull(text);
        Assert.Contains("translators", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("discord", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recruiting", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Band_streamed_tall_tiles_match_full_decode_bit_for_bit_across_formats_and_shares()
    {
        var credit = Fixture("ocr-credit-page.png");
        var colophon = Fixture("ocr-colophon.png");

        // Use non-16-aligned width (301 px) and height (1407 px, > 2.2 * 301 -> 3 tiles) so tile boundaries
        // and bottom-share offsets land mid-MCU across consecutive sequential pulls.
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

        var samples = new List<byte[]>
        {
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
        [
            (1.0, false),
            (0.67, false),
            (0.67, true),
        ];

        foreach (var sample in samples)
        {
            foreach (var (share, bottom) in regions)
            {
                using var full = PageTextReader.Decode(sample, share, bottom);
                var streamed = PageTextReader.StreamTilesForTest(sample, share, bottom);
                Assert.True(streamed.Count > 1, "Expected multi-tile strip for band streaming parity test.");

                foreach (var (top, tileBottom, width, pixels) in streamed)
                {
                    Assert.Equal(full.Width, width);
                    var expected = full.Rows(top, tileBottom - top).ToArray();
                    Assert.Equal(expected, pixels);
                }
            }
        }
    }

    [Fact]
    public async Task End_of_chapter_shrink_releases_retained_standard_page_arena_without_unloading_models()
    {
        var credit = Fixture("ocr-credit-page.png");
        using var src = ImageCodec.Load(credit);
        // 1000 x 1435 -> DetectionShape 736 x 1056 = 777,216 px (below ShrinkAbovePixels = 900,000).
        using var standard = src.Resize(1000.0 / src.Width, vscale: 1435.0 / src.Height, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        var standardBytes = standard.JpegsaveBuffer(q: 88);

        var first = await _reader.ReadAsync(standardBytes, 1, default);
        Assert.NotNull(first);
        Assert.True(_reader.HasRetainedArena);
        var shrinksAfterFirst = _reader.ArenaShrinkCount;

        // Reading another hot page in the same chapter must not shrink mid-chapter.
        var second = await _reader.ReadAsync(standardBytes, 1, default);
        Assert.Equal(first, second);
        Assert.Equal(shrinksAfterFirst, _reader.ArenaShrinkCount);
        Assert.True(_reader.HasRetainedArena);

        // End-of-chapter shrink releases the arena while keeping models warm and ready.
        Assert.True(_reader.ShrinkArenaIfIdle());
        Assert.False(_reader.HasRetainedArena);
        Assert.Equal(shrinksAfterFirst + 1, _reader.ArenaShrinkCount);

        // Calling shrink again when already clean is a no-op.
        Assert.False(_reader.ShrinkArenaIfIdle());
        Assert.Equal(shrinksAfterFirst + 1, _reader.ArenaShrinkCount);

        // Models are still loaded (not unloaded) and produce identical text on the next chapter.
        Assert.Equal(first, await _reader.ReadAsync(standardBytes, 1, default));
        Assert.True(_reader.HasRetainedArena);

        // Shrink does not block or run while another read holds the reader gate.
        // Calling ReadAsync directly acquires _gate synchronously before awaiting ImageWorkGate.
        using var enforceGate = ImageWorkGate.EnforceGateScope();
        var gateHeld = await ImageWorkGate.HoldAsync(ImageWorkGate.BudgetMegapixels);
        Task<string?> inFlight;
        try
        {
            inFlight = _reader.ReadAsync(standardBytes, 1, default);
            Assert.False(_reader.ShrinkArenaIfIdle());
        }
        finally
        {
            gateHeld.Dispose();
        }

        Assert.Equal(first, await inFlight);
        Assert.True(_reader.ShrinkArenaIfIdle());
    }

    [Fact]
    public async Task ReleaseIfIdle_and_Dispose_flush_env_arena_before_unloading_while_keeping_active_arena_enabled()
    {
        using (var options = PageTextReader.CreateSessionOptions(
            intraOpThreads: 1, useEnvAllocator: true, GraphOptimizationLevel.ORT_ENABLE_ALL, optimizedPath: null))
        {
            Assert.True(options.EnableCpuMemArena);
        }

        var credit = Fixture("ocr-credit-page.png");
        using var src = ImageCodec.Load(credit);
        using var standard = src.Resize(1000.0 / src.Width, vscale: 1435.0 / src.Height, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        var standardBytes = standard.JpegsaveBuffer(q: 88);

        using var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        var first = await reader.ReadAsync(standardBytes, 1, default);
        Assert.NotNull(first);
        Assert.True(reader.HasRetainedArena);
        var shrinksBeforeUnload = reader.ArenaShrinkCount;

        // ReleaseIfIdle flushes the shared CPU arena once using caller-owned output before disposing sessions.
        Assert.True(reader.ReleaseIfIdle(TimeSpan.Zero));
        Assert.Equal(shrinksBeforeUnload + 1, reader.ArenaShrinkCount);
        Assert.True(reader.LastFlushUsedCallerOwnedOutput);
        Assert.False(reader.HasRetainedArena);
        Assert.False(reader.HasScratch);

        // Repeated calls are no-ops and do not flush again.
        Assert.False(reader.ReleaseIfIdle(TimeSpan.Zero));
        Assert.Equal(shrinksBeforeUnload + 1, reader.ArenaShrinkCount);

        // Concurrent ReleaseIfIdle during an in-flight read returns false without racing or deadlocking.
        Assert.Equal(first, await reader.ReadAsync(standardBytes, 1, default));
        var shrinksBeforeConcurrent = reader.ArenaShrinkCount;
        using var enforceGate = ImageWorkGate.EnforceGateScope();
        var gateHeld = await ImageWorkGate.HoldAsync(ImageWorkGate.BudgetMegapixels);
        Task<string?> inFlight;
        try
        {
            inFlight = reader.ReadAsync(standardBytes, 1, default);
            var concurrentResults = await Task.WhenAll(
                Task.Run(() => reader.ReleaseIfIdle(TimeSpan.Zero)),
                Task.Run(() => reader.ReleaseIfIdle(TimeSpan.Zero)));
            Assert.All(concurrentResults, released => Assert.False(released));
            Assert.Equal(shrinksBeforeConcurrent, reader.ArenaShrinkCount);
        }
        finally
        {
            gateHeld.Dispose();
        }

        Assert.Equal(first, await inFlight);

        // Dispose also flushes the shared arena once (even when another OrtCpuArena lease stays open).
        using var otherLease = OrtCpuArena.TryAcquire();
        var shrinksBeforeDispose = reader.ArenaShrinkCount;
        reader.Dispose();
        Assert.Equal(shrinksBeforeDispose + 1, reader.ArenaShrinkCount);
        Assert.True(reader.LastFlushUsedCallerOwnedOutput);
        Assert.False(reader.HasRetainedArena);

        // Repeated Dispose is a safe no-op.
        reader.Dispose();
        Assert.Equal(shrinksBeforeDispose + 1, reader.ArenaShrinkCount);
    }

    [Fact]
    public async Task Dispose_and_ReleaseIfIdle_skip_redundant_flush_when_already_shrunk_or_never_read()
    {
        var credit = Fixture("ocr-credit-page.png");
        using var src = ImageCodec.Load(credit);
        using var standard = src.Resize(1000.0 / src.Width, vscale: 1435.0 / src.Height, kernel: Enums.Kernel.Lanczos3).Cast(Enums.BandFormat.Uchar);
        var standardBytes = standard.JpegsaveBuffer(q: 88);

        // PrepareAsync with 0 reads followed by Dispose must not run a dummy flush inference.
        using (var prepared = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir))
        {
            await prepared.PrepareAsync();
            Assert.Equal(0, prepared.ArenaShrinkCount);
            prepared.Dispose();
            Assert.Equal(0, prepared.ArenaShrinkCount);
        }

        // PrepareAsync with 0 reads followed by ReleaseIfIdle must not run a dummy flush inference.
        using (var preparedIdle = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir))
        {
            await preparedIdle.PrepareAsync();
            Assert.True(preparedIdle.ReleaseIfIdle(TimeSpan.Zero));
            Assert.Equal(0, preparedIdle.ArenaShrinkCount);
        }

        // ShrinkArenaIfIdle followed by ReleaseIfIdle must flush once, not twice.
        using var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, SharedOcrCacheDir);
        Assert.NotNull(await reader.ReadAsync(standardBytes, 1, default));
        Assert.True(reader.HasRetainedArena);
        var shrinksAfterRead = reader.ArenaShrinkCount;

        Assert.True(reader.ShrinkArenaIfIdle());
        Assert.Equal(shrinksAfterRead + 1, reader.ArenaShrinkCount);
        Assert.True(reader.LastFlushUsedCallerOwnedOutput);
        Assert.False(reader.HasRetainedArena);

        Assert.True(reader.ReleaseIfIdle(TimeSpan.Zero));
        Assert.Equal(shrinksAfterRead + 1, reader.ArenaShrinkCount);
    }
}
