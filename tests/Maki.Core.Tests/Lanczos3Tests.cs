using Maki.Core.Images;
using Maki.Core.Images.Upscaling;

namespace Maki.Core.Tests;

public class Lanczos3Tests
{
    private static byte[] NoiseRgb(int width, int height, int seed)
    {
        var pixels = new byte[width * height * 3];
        new Random(seed).NextBytes(pixels);
        return pixels;
    }

    private static (double Psnr, int MaxDiff) Compare(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        var maxDiff = 0;
        double mse = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            var d = Math.Abs(expected[i] - actual[i]);
            if (d > maxDiff)
            {
                maxDiff = d;
            }

            mse += d * d;
        }

        mse /= expected.Length;
        var psnr = mse == 0 ? double.PositiveInfinity : 10.0 * Math.Log10(255.0 * 255.0 / mse);
        return (psnr, maxDiff);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(6, 6)]
    [InlineData(10, 14)]
    [InlineData(16, 16)]
    [InlineData(30, 34)]
    [InlineData(480, 480)]
    [InlineData(520, 64)]
    [InlineData(1120, 1120)]
    public void Even_sizes_match_libvips_within_one_level_and_high_psnr(int width, int height)
    {
        var src = NoiseRgb(width, height, seed: width * 31 + height);
        var (vips, vw, vh) = ImageCodec.ResizeRgb(src, width, height, 0.5);
        var dst = new byte[Lanczos3.HalfLength(width) * Lanczos3.HalfLength(height) * 3];

        var (cw, ch) = Lanczos3.DownscaleHalfRgb(src, width, height, dst);

        Assert.Equal((vw, vh), (cw, ch));
        var (psnr, maxDiff) = Compare(vips, dst);
        Assert.True(maxDiff <= 1, $"{width}x{height} maxDiff={maxDiff}, PSNR={psnr:F2} dB");
        Assert.True(psnr > 55.0, $"{width}x{height} PSNR={psnr:F2} dB");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 16)]
    [InlineData(16, 1)]
    [InlineData(3, 3)]
    [InlineData(5, 7)]
    [InlineData(17, 19)]
    [InlineData(480, 481)]
    [InlineData(481, 480)]
    public void Odd_and_mixed_sizes_match_libvips_dimensions_and_exceed_50db_psnr(int width, int height)
    {
        var src = NoiseRgb(width, height, seed: width * 17 + height);
        var (vips, vw, vh) = ImageCodec.ResizeRgb(src, width, height, 0.5);
        var dst = new byte[Lanczos3.HalfLength(width) * Lanczos3.HalfLength(height) * 3];

        var (cw, ch) = Lanczos3.DownscaleHalfRgb(src, width, height, dst);

        Assert.Equal((vw, vh), (cw, ch));
        var (psnr, maxDiff) = Compare(vips, dst);
        Assert.True(maxDiff <= 2, $"{width}x{height} maxDiff={maxDiff}, PSNR={psnr:F2} dB");
        Assert.True(psnr > 50.0, $"{width}x{height} PSNR={psnr:F2} dB (maxDiff={maxDiff})");
    }

    public static TheoryData<int, int> ParitySizes => new()
    {
        { 2, 2 },
        { 6, 6 },
        { 10, 10 },
        { 14, 14 },
        { 18, 18 },
        { 30, 30 },
        { 34, 34 },
        { 100, 100 },
        { 480, 480 },
        { 514, 12 },
        { 1120, 24 },
        { 17, 19 },
    };

    [Lanczos3IsaTheory(Lanczos3.Isa.Avx2)]
    [MemberData(nameof(ParitySizes))]
    public void Avx2_and_scalar_paths_are_bit_identical(int width, int height) =>
        AssertMatchesScalar(Lanczos3.Isa.Avx2, width, height);

    [Lanczos3IsaTheory(Lanczos3.Isa.Sse41)]
    [MemberData(nameof(ParitySizes))]
    public void Sse41_and_scalar_paths_are_bit_identical(int width, int height) =>
        AssertMatchesScalar(Lanczos3.Isa.Sse41, width, height);

    [Lanczos3IsaTheory(Lanczos3.Isa.AdvSimd)]
    [MemberData(nameof(ParitySizes))]
    public void AdvSimd_and_scalar_paths_are_bit_identical(int width, int height) =>
        AssertMatchesScalar(Lanczos3.Isa.AdvSimd, width, height);

    private static void AssertMatchesScalar(Lanczos3.Isa isa, int width, int height)
    {
        var src = NoiseRgb(width, height, seed: width * 97 + height);
        var outLen = Lanczos3.HalfLength(width) * Lanczos3.HalfLength(height) * 3;
        var simd = new byte[outLen];
        var scalar = new byte[outLen];

        var s1 = Lanczos3.DownscaleHalfRgb(src, width, height, simd, isa);
        var s2 = Lanczos3.DownscaleHalfRgb(src, width, height, scalar, Lanczos3.Isa.Scalar);

        Assert.Equal(s2, s1);
        Assert.Equal(scalar, simd);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 1, 1)]
    [InlineData(127, 127, 127)]
    [InlineData(255, 255, 255)]
    [InlineData(255, 0, 128)]
    public void Flat_colours_stay_exact_with_zero_drift(byte r, byte g, byte b)
    {
        foreach (var (w, h) in new[] { (16, 16), (17, 19), (120, 120) })
        {
            var src = new byte[w * h * 3];
            for (var i = 0; i < src.Length; i += 3)
            {
                src[i] = r;
                src[i + 1] = g;
                src[i + 2] = b;
            }

            var dst = new byte[Lanczos3.HalfLength(w) * Lanczos3.HalfLength(h) * 3];
            Lanczos3.DownscaleHalfRgb(src, w, h, dst);

            for (var i = 0; i < dst.Length; i += 3)
            {
                Assert.Equal((r, g, b), (dst[i], dst[i + 1], dst[i + 2]));
            }
        }
    }

    [Fact]
    public void High_contrast_edges_match_libvips_clamping_within_one_level()
    {
        const int w = 64, h = 64;
        var src = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var o = (y * w + x) * 3;
            var border = x == 0 || x == w - 1 || y == 0 || y == h - 1;
            var stripe = (x & 1) == 0;
            src[o] = border ? (byte)255 : (byte)0;
            src[o + 1] = stripe ? (byte)255 : (byte)0;
            src[o + 2] = y < 4 || y >= h - 4 ? (byte)255 : (byte)0;
        }

        var (vips, vw, vh) = ImageCodec.ResizeRgb(src, w, h, 0.5);
        var dst = new byte[vw * vh * 3];
        Lanczos3.DownscaleHalfRgb(src, w, h, dst);

        var (psnr, maxDiff) = Compare(vips, dst);
        Assert.True(maxDiff <= 1, $"Edge clamping maxDiff={maxDiff}, PSNR={psnr:F2} dB");
        Assert.True(psnr > 55.0, $"Edge clamping PSNR={psnr:F2} dB");
    }

    [Fact]
    public void Manga_sample_page_matches_libvips_within_one_level()
    {
        var (raster, _) = ImageCodec.DecodeForUpscale(UpscaleSamplePage.Create());
        Assert.NotNull(raster);
        var (vips, vw, vh) = ImageCodec.ResizeRgb(raster.Pixels, raster.Width, raster.Height, 0.5);
        var dst = new byte[vw * vh * 3];

        var (cw, ch) = Lanczos3.DownscaleHalfRgb(raster.Pixels, raster.Width, raster.Height, dst);

        Assert.Equal((vw, vh), (cw, ch));
        var (psnr, maxDiff) = Compare(vips, dst);
        Assert.True(maxDiff <= 1, $"Sample page maxDiff={maxDiff}, PSNR={psnr:F2} dB");
        Assert.True(psnr > 60.0, $"Sample page PSNR={psnr:F2} dB");
    }

    [Fact]
    public void Invalid_dimensions_overflows_and_undersized_buffers_throw()
    {
        Assert.Equal(1_073_741_824, Lanczos3.HalfLength(int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lanczos3.HalfLength(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lanczos3.HalfLength(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lanczos3.DownscaleHalfRgb(new byte[12], 0, 2, new byte[12]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lanczos3.DownscaleHalfRgb(new byte[12], 2, 0, new byte[12]));
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(new byte[11], 2, 2, new byte[3]));
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(new byte[12], 2, 2, new byte[2]));
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(new byte[12], int.MaxValue, 2, new byte[12]));
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(new byte[12], 2, int.MaxValue, new byte[12]));
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(new byte[12], 65536, 65536, new byte[12]));
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(new byte[12], int.MaxValue, int.MaxValue, new byte[12]));
    }

    [Fact]
    public void Overlapping_source_and_destination_spans_throw_while_disjoint_slices_succeed()
    {
        var buffer = NoiseRgb(16, 16, seed: 7);
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(buffer, 16, 16, buffer));
        Assert.Throws<ArgumentException>(() => Lanczos3.DownscaleHalfRgb(buffer, 16, 16, buffer.AsSpan(12)));

        var combined = new byte[16 * 16 * 3 + 8 * 8 * 3];
        buffer.CopyTo(combined, 0);
        var srcSlice = combined.AsSpan(0, 16 * 16 * 3);
        var dstSlice = combined.AsSpan(16 * 16 * 3, 8 * 8 * 3);
        var (w, h) = Lanczos3.DownscaleHalfRgb(srcSlice, 16, 16, dstSlice);
        Assert.Equal((8, 8), (w, h));
    }
}

/// <summary>Skips a Lanczos3 parity theory on a host without that instruction set.</summary>
internal sealed class Lanczos3IsaTheoryAttribute : TheoryAttribute
{
    public Lanczos3IsaTheoryAttribute(Lanczos3.Isa isa)
    {
        if (!Lanczos3.IsSupported(isa))
        {
            Skip = $"This CPU has no {isa}.";
        }
    }
}
