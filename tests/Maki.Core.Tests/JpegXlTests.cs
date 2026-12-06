using Maki.Core.Images;
using Maki.Core.Images.Upscaling;

namespace Maki.Core.Tests;

/// <summary>
/// Skipped where libjxl is not beside the tests, unless <c>MAKI_REQUIRE_LIBJXL=1</c> (CI builds it
/// with <c>distribution/libjxl/build.sh</c> and sets that, so a missing library fails instead).
/// </summary>
public sealed class JpegXlFactAttribute : FactAttribute
{
    public JpegXlFactAttribute()
    {
        if (!JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1")
        {
            Skip = "libjxl is not installed beside the tests";
        }
    }
}

/// <summary>
/// Skipped where libjxl's thread pool library is not beside the tests, unless <c>MAKI_REQUIRE_LIBJXL=1</c>, which fails
/// instead: CI builds it with libjxl.
/// </summary>
public sealed class JpegXlThreadsFactAttribute : FactAttribute
{
    public JpegXlThreadsFactAttribute()
    {
        if (!JpegXl.ThreadsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1")
        {
            Skip = "libjxl's thread pool library is not installed beside the tests";
        }
    }
}

/// <summary><see cref="JpegXlThreadsFactAttribute"/> for a theory.</summary>
public sealed class JpegXlThreadsTheoryAttribute : TheoryAttribute
{
    public JpegXlThreadsTheoryAttribute()
    {
        if (!JpegXl.ThreadsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1")
        {
            Skip = "libjxl's thread pool library is not installed beside the tests";
        }
    }
}

public class JpegXlTests
{
    private static byte[] Gradient(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 3;
                rgb[i] = (byte)(x * 255 / (width - 1));
                rgb[i + 1] = (byte)(y * 255 / (height - 1));
                rgb[i + 2] = (byte)(40 + (x + y) % 32);
            }
        }

        return rgb;
    }

    private static double MeanError(byte[] a, byte[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    [JpegXlFact]
    public void A_colour_page_comes_back_the_same_size_and_close_to_the_source()
    {
        var rgb = Gradient(300, 200);
        var jxl = JpegXl.Encode(rgb, 300, 200, 3, 1.5f, 3);
        Assert.Equal(0xFF, jxl[0]);
        Assert.Equal(0x0A, jxl[1]);

        var (pixels, width, height, bands) = JpegXl.Decode(jxl, 1_000_000);
        Assert.Equal((300, 200, 3), (width, height, bands));
        Assert.True(MeanError(rgb, pixels) < 4, $"mean error {MeanError(rgb, pixels):F2}");
    }

    /// <summary>A colour page with detail in every 256 px group, so libjxl has work to share out.</summary>
    internal static byte[] Busy(int width, int height)
    {
        var rgb = Gradient(width, height);
        for (var i = 0; i < rgb.Length; i += 3)
        {
            var n = (int)((uint)(i * 2654435761) >> 28);
            rgb[i] = (byte)(rgb[i] ^ n);
            rgb[i + 2] = (byte)(rgb[i + 2] + n * 3);
        }

        return rgb;
    }

    [JpegXlThreadsTheory]
    [InlineData(4)]
    [InlineData(6)]
    public void A_pool_decodes_to_the_same_pixels_as_one_thread(int threads)
    {
        Assert.True(JpegXl.ThreadsAvailable, "libjxl's thread pool library is missing");
        var rgb = Busy(2300, 2600);

        var one = JpegXl.Decode(JpegXl.Encode(rgb, 2300, 2600, 3, 1.5f, 3, threads: 1), 10_000_000);
        var attached = JpegXl.RunnersAttachedOnThisThread;
        var pooled = JpegXl.Decode(JpegXl.Encode(rgb, 2300, 2600, 3, 1.5f, 3, threads), 10_000_000);

        Assert.Equal(attached + 1, JpegXl.RunnersAttachedOnThisThread);
        Assert.Equal((one.Width, one.Height, one.Bands), (pooled.Width, pooled.Height, pooled.Bands));
        Assert.True(one.Pixels.AsSpan().SequenceEqual(pooled.Pixels), "the pixels differ");
    }

    [JpegXlThreadsTheory]
    [InlineData(4)]
    [InlineData(6)]
    public void A_pool_writes_the_same_bytes_as_one_thread(int threads)
    {
        Assert.True(JpegXl.ThreadsAvailable, "libjxl's thread pool library is missing");
        var rgb = Busy(2300, 2600);

        var before = JpegXl.RunnersAttachedOnThisThread;
        var single = JpegXl.Encode(rgb, 2300, 2600, 3, 1.5f, 3, threads: 1);
        Assert.Equal(before, JpegXl.RunnersAttachedOnThisThread);
        Assert.Equal(single, JpegXl.Encode(rgb, 2300, 2600, 3, 1.5f, 3, threads));
        Assert.Equal(ImageCodec.EncodeUpscaled(rgb, 2300, 2600, grey: false, jpegXl: true).Bytes,
            ImageCodec.EncodeUpscaled(rgb, 2300, 2600, grey: false, jpegXl: true, threads: threads).Bytes);
        Assert.Equal(before + 2, JpegXl.RunnersAttachedOnThisThread);
    }

    [JpegXlFact]
    public void Without_the_thread_pool_library_an_encode_runs_on_one_thread()
    {
        var rgb = Busy(1200, 900);
        var single = JpegXl.Encode(rgb, 1200, 900, 3, 1.5f, 3, threads: 1);

        using (JpegXl.WithoutThreadsLibraryOnThisThread())
        {
            var before = JpegXl.RunnersAttachedOnThisThread;
            var asked = JpegXl.Encode(rgb, 1200, 900, 3, 1.5f, 3, threads: 6);

            Assert.Equal(before, JpegXl.RunnersAttachedOnThisThread);
            Assert.Equal(single, asked);
        }
    }

    [JpegXlFact]
    public void A_grey_page_stays_one_band()
    {
        var grey = Enumerable.Range(0, 120 * 80).Select(i => (byte)(i % 120 * 2)).ToArray();
        var (_, _, _, bands) = JpegXl.Decode(JpegXl.Encode(grey, 120, 80, 1, 1.0f, 3), 1_000_000);
        Assert.Equal(1, bands);
    }

    [JpegXlFact]
    public void Decode_refuses_an_image_over_the_limit()
    {
        var jxl = JpegXl.Encode(Gradient(100, 100), 100, 100, 3, 1.5f, 3);
        Assert.Throws<JpegXlException>(() => JpegXl.Decode(jxl, 9_999));
    }

    [JpegXlFact]
    public void Garbage_is_a_jpeg_xl_exception_not_a_crash()
    {
        Assert.Throws<JpegXlException>(() => JpegXl.Decode([0xFF, 0x0A, 1, 2, 3, 4, 5, 6], 1_000_000));
    }

    [JpegXlFact]
    public void An_upscaled_colour_page_is_jpeg_xl_only_when_asked_and_within_the_pixel_cap()
    {
        var rgb = Gradient(64, 48);
        Assert.Equal("jxl", ImageCodec.EncodeUpscaled(rgb, 64, 48, grey: false, jpegXl: true).Extension);
        Assert.Equal("webp", ImageCodec.EncodeUpscaled(rgb, 64, 48, grey: false, jpegXl: false).Extension);
        Assert.Equal(("webp", 1), ImageCodec.EncodeUpscaled(rgb, 64, 48, grey: true, jpegXl: true) is var g ? (g.Extension, g.Bands) : default);

        var (width, height) = (4000, (int)(ImageCodec.MaxJpegXlPixels / 4000) + 1);
        var over = ImageCodec.EncodeUpscaled(new byte[width * height * 3], width, height, grey: false, jpegXl: true);
        Assert.Equal("webp", over.Extension);
    }

    [JpegXlFact]
    public void A_cached_jpeg_xl_page_converts_to_the_webp_the_pipeline_would_have_written()
    {
        var rgb = Gradient(64, 48);
        var jxl = ImageCodec.EncodeUpscaled(rgb, 64, 48, grey: false, jpegXl: true);
        var webp = ImageCodec.TranscodeUpscaledJpegXl(jxl.Bytes);
        Assert.Equal(("webp", 64, 48, 3), (webp.Extension, webp.Width, webp.Height, webp.Bands));
        Assert.Equal(ImageFormat.Webp, ImageCodec.DetectFormat(webp.Bytes));
    }

    [JpegXlThreadsFact]
    public void Large_decodes_use_a_parallel_runner_and_match_single_threaded_pixels()
    {
        // 1600 x 1400 = 2.24 MP (> 2 MP threshold).
        const int w = 1600, h = 1400;
        var jxl = JpegXl.Encode(Busy(w, h), w, h, 3, 1.5f, 3, threads: 4);

        byte[] singlePixels;
        using (JpegXl.WithoutThreadsLibraryOnThisThread())
        {
            var beforeSingle = JpegXl.DecodeRunnersAttachedOnThisThread;
            singlePixels = JpegXl.Decode(jxl, 4_000_000).Pixels;
            Assert.Equal(beforeSingle, JpegXl.DecodeRunnersAttachedOnThisThread);
        }

        var before = JpegXl.DecodeRunnersAttachedOnThisThread;
        var (parallelPixels, pw, ph, pb) = JpegXl.Decode(jxl, 4_000_000);
        Assert.Equal((w, h, 3), (pw, ph, pb));
        Assert.True(singlePixels.AsSpan().SequenceEqual(parallelPixels));
        if (JpegXl.DecodeThreads > 1)
        {
            Assert.Equal(before + 1, JpegXl.DecodeRunnersAttachedOnThisThread);
        }

        var (nativePtr, nativeLen, nw, nh, nb) = JpegXl.DecodeNative(jxl, 4_000_000);
        try
        {
            Assert.Equal((w, h, 3), (nw, nh, nb));
            var nativeBytes = new byte[nativeLen];
            System.Runtime.InteropServices.Marshal.Copy(nativePtr, nativeBytes, 0, nativeBytes.Length);
            Assert.True(singlePixels.AsSpan().SequenceEqual(nativeBytes));
            if (JpegXl.DecodeThreads > 1)
            {
                Assert.Equal(before + 2, JpegXl.DecodeRunnersAttachedOnThisThread);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(nativePtr);
        }

        // Small image (<= 2 MP) stays single-threaded.
        var small = JpegXl.Encode(Gradient(300, 200), 300, 200, 3, 1.5f, 3);
        var beforeSmall = JpegXl.DecodeRunnersAttachedOnThisThread;
        _ = JpegXl.Decode(small, 1_000_000);
        Assert.Equal(beforeSmall, JpegXl.DecodeRunnersAttachedOnThisThread);

        JpegXl.ReleaseRunners();
    }

    [JpegXlTheory]
    [InlineData(16, 16, 3)]
    [InlineData(2048, 2048, 3)]
    [InlineData(2049, 2048, 3)]
    [InlineData(3200, 4800, 3)]
    [InlineData(1080, 6000, 3)]
    [InlineData(640, 2400, 1)]
    public void Streaming_output_mode_round_trips_across_sizes_and_matches_native_pointer_encode(int width, int height, int bands)
    {
        var pixels = bands == 3
            ? Gradient(width, height)
            : Enumerable.Range(0, width * height).Select(i => (byte)((i / width + i % width) & 255)).ToArray();

        var fromArray = JpegXl.Encode(pixels, width, height, bands, 1.5f, 3);
        Assert.Equal(0xFF, fromArray[0]);
        Assert.Equal(0x0A, fromArray[1]);

        var native = System.Runtime.InteropServices.Marshal.AllocHGlobal(pixels.Length);
        byte[] fromPtr;
        try
        {
            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, native, pixels.Length);
            fromPtr = JpegXl.Encode(native, pixels.Length, width, height, bands, 1.5f, 3);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(native);
        }

        Assert.Equal(fromArray, fromPtr);

        var (decoded, dw, dh, db) = JpegXl.Decode(fromArray, (long)width * height + 1024);
        Assert.Equal((width, height, bands), (dw, dh, db));
        Assert.True(MeanError(pixels, decoded) < 6, $"mean error {MeanError(pixels, decoded):F2}");
    }

    [Fact]
    public void Without_libjxl_a_colour_page_stays_webp_rather_than_failing()
    {
        if (JpegXl.IsAvailable) return;
        Assert.Equal("webp", ImageCodec.EncodeUpscaled(Gradient(64, 48), 64, 48, grey: false, jpegXl: true).Extension);
        Assert.Null(JpegXl.Version);
    }
}

/// <summary>
/// The runner pool is process-wide, so an encode in a parallel test class can add a runner between
/// this test's asserts. It runs alone.
/// </summary>
[CollectionDefinition(nameof(JpegXlRunnerPool), DisableParallelization = true)]
public class JpegXlRunnerPool;

[Collection(nameof(JpegXlRunnerPool))]
public class JpegXlRunnerPoolTests
{
    [JpegXlThreadsFact]
    public void Runner_pool_reuses_runners_and_releases_them_on_native_heap_trim()
    {
        JpegXl.ReleaseRunners();
        Assert.Equal(0, JpegXl.PooledRunnerCount);

        var rgb = JpegXlTests.Busy(800, 600);
        _ = JpegXl.Encode(rgb, 800, 600, 3, 1.5f, 3, threads: 4);
        Assert.Equal(1, JpegXl.PooledRunnerCount);

        // A second encode with the same thread count reuses the pooled runner rather than growing the pool.
        _ = JpegXl.Encode(rgb, 800, 600, 3, 1.5f, 3, threads: 4);
        Assert.Equal(1, JpegXl.PooledRunnerCount);

        Maki.Core.Io.NativeHeap.Trim();
        Assert.Equal(0, JpegXl.PooledRunnerCount);
    }
}
