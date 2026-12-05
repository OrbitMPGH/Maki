using Maki.Api.Services.Ocr;
using Maki.Core.Images;
using Maki.Metadata.Embedding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Api.Tests;

/// <summary>
/// The bundled OCR models on two invented pages. Text is compared loosely: libvips and Pillow (which
/// the reference pipeline used) resample a little differently.
/// </summary>
public sealed class PageTextReaderTests : IDisposable
{
    private static readonly string ModelsFolder = Path.Combine(AppContext.BaseDirectory, PageTextReader.FolderName);

    private readonly PageTextReader _reader = new(
        NullLogger<PageTextReader>.Instance, ModelsFolder);

    public void Dispose() => _reader.Dispose();

    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ocr", name));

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
        await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default);
        Assert.True(_reader.HasScratch);

        Assert.True(_reader.ReleaseIfIdle(TimeSpan.Zero));
        Assert.False(_reader.HasScratch);
        Assert.False(_reader.ReleaseIfIdle(TimeSpan.Zero));
        Assert.Contains("moonlit", await _reader.ReadAsync(Fixture("ocr-credit-page.png"), 0.2, default) ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(_reader.HasScratch);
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
        var tall = BuildTallStrip(credit, colophon, width: 720, trailingBlankHeight: 200);

        // First read each with a fresh reader to establish clean reference outputs.
        string? refSmallTop, refCredit, refColophon, refTall;
        using (var fresh = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder))
        {
            refSmallTop = await fresh.ReadAsync(credit, 0.2, default);
        }
        using (var fresh = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder))
        {
            refCredit = await fresh.ReadAsync(credit, 1, default);
        }
        using (var fresh = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder))
        {
            refColophon = await fresh.ReadAsync(colophon, 1, default);
        }
        using (var fresh = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder))
        {
            refTall = await fresh.ReadAsync(tall, 1, default);
        }

        // Now alternate tiny -> full -> giant multi-tile -> tiny -> full on one reader instance.
        Assert.Equal(refSmallTop, await _reader.ReadAsync(credit, 0.2, default));
        Assert.Equal(refTall, await _reader.ReadAsync(tall, 1, default));
        Assert.Equal(refSmallTop, await _reader.ReadAsync(credit, 0.2, default));
        Assert.Equal(refColophon, await _reader.ReadAsync(colophon, 1, default));
        Assert.Equal(refCredit, await _reader.ReadAsync(credit, 1, default));
        Assert.Equal(refTall, await _reader.ReadAsync(tall, 1, default));
        Assert.Equal(refCredit, await _reader.ReadAsync(credit, 1, default));
    }

    [Fact]
    public void Sequential_native_decode_matches_reference_across_formats_and_shares()
    {
        var credit = Fixture("ocr-credit-page.png");
        using var src = ImageCodec.Load(credit);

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
            src.PngsaveBuffer(),
            src.PngsaveBuffer(interlace: true),
            rgba.PngsaveBuffer(),
            grey.PngsaveBuffer(),
            u16.PngsaveBuffer(),
            src.WebpsaveBuffer(q: 85),
            rgba.WebpsaveBuffer(q: 85),
            src.HeifsaveBuffer(q: 60, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1, effort: 2),
            src.GifsaveBuffer(),
            tiny.PngsaveBuffer(),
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

        using var wide = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder) { MinRecognitionWidth = 320 };
        using var narrow = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder) { MinRecognitionWidth = 96 };

        Assert.Equal(await wide.ReadAsync(credit, 1, default), await narrow.ReadAsync(credit, 1, default));
        Assert.Equal(await wide.ReadAsync(colophon, 1, default), await narrow.ReadAsync(colophon, 1, default));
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

    [Fact]
    public async Task Optimized_model_cache_reloads_and_recovers_from_corrupt_files()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "maki-ocr-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var credit = Fixture("ocr-credit-page.png");
            var colophon = Fixture("ocr-colophon.png");
            var expectedCredit = await _reader.ReadAsync(credit, 1, default);
            var expectedColophon = await _reader.ReadAsync(colophon, 1, default);

            using var cached = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder, cacheDir);
            Assert.Equal(expectedCredit, await cached.ReadAsync(credit, 1, default));

            var cachedFiles = Directory.GetFiles(cacheDir, "*.onnx").OrderBy(x => x).ToArray();
            Assert.Equal(2, cachedFiles.Length);
            var initialWrites = cachedFiles.Select(File.GetLastWriteTimeUtc).ToArray();

            // Reload from cached optimized models without rewriting them.
            Assert.True(cached.ReleaseIfIdle(TimeSpan.Zero));
            Assert.Equal(expectedCredit, await cached.ReadAsync(credit, 1, default));
            Assert.Equal(expectedColophon, await cached.ReadAsync(colophon, 1, default));
            Assert.Equal(initialWrites, cachedFiles.Select(File.GetLastWriteTimeUtc).ToArray());

            // Corrupt a cached file and verify load transparently rebuilds from source.
            Assert.True(cached.ReleaseIfIdle(TimeSpan.Zero));
            File.WriteAllBytes(cachedFiles[0], [0, 1, 2, 3, 4, 5]);
            Assert.Equal(expectedCredit, await cached.ReadAsync(credit, 1, default));
            Assert.True(new FileInfo(cachedFiles[0]).Length > 100_000);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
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

        var first = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder);
        var second = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder);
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
        using var third = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder);
        Assert.Equal(expected, await third.ReadAsync(credit, 1, default));
    }

    [Fact]
    public async Task Dispose_waits_for_in_flight_read_and_subsequent_calls_do_not_throw()
    {
        var credit = Fixture("ocr-credit-page.png");
        var reader = new PageTextReader(NullLogger<PageTextReader>.Instance, ModelsFolder);
        await reader.PrepareAsync();

        // Occupy the entire image gate budget so ReadAsync blocks inside ImageWorkGate.RunAsync while holding _gate.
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

    private static (byte[] Pixels, int Width, int Height) ReferenceCrop(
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

    private static byte[] BuildTallStrip(byte[] topBytes, byte[] bottomBytes, int width, int trailingBlankHeight)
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

    private static (byte[] Pixels, int Width, int Height) ReferenceDecode(byte[] image, double share, bool bottom)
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

    private static byte[] ReferenceResize(byte[] source, int width, int height, int newWidth, int newHeight)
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
