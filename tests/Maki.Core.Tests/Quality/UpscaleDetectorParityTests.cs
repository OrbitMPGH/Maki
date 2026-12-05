using Maki.Core.Images;
using Maki.Core.Quality;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests.Quality;

/// <summary>
/// The detector stopped copying the whole luma plane and reads its tile straight from libvips. Its
/// falloffs must stay bit-identical to the old path, kept here as <see cref="Reference"/>, or a
/// verdict could move.
/// </summary>
public class UpscaleDetectorParityTests
{
    private static VipsImage Colour(int width, int height, int seed, bool upscaled)
    {
        using var r = UpscaleDetectorTests.LineArt(width, height, seed);
        using var g = UpscaleDetectorTests.LineArt(width, height, seed + 100);
        using var b = UpscaleDetectorTests.LineArt(width, height, seed + 200);
        var rgb = r.Bandjoin(g, b).Copy(interpretation: Enums.Interpretation.Srgb);
        return upscaled ? Enlarged(rgb) : rgb;
    }

    private static VipsImage Enlarged(VipsImage image)
    {
        using (image)
        using (var small = image.Resize(0.5))
        {
            return small.Resize(2);
        }
    }

    private static byte[] Fixture(string name)
    {
        var upscaled = name.EndsWith("-up", StringComparison.Ordinal);
        switch (name.Replace("-up", "", StringComparison.Ordinal))
        {
            case "jpeg":
                using (var image = Colour(1600, 2200, 1, upscaled)) return image.JpegsaveBuffer(q: 92);
            case "png":
                using (var image = Colour(1400, 1900, 2, upscaled)) return image.PngsaveBuffer();
            case "webp":
                using (var image = Colour(1500, 2100, 3, upscaled)) return image.WebpsaveBuffer(q: 90);
            case "rgba":
                using (var image = Colour(1300, 1800, 4, upscaled))
                using (var alpha = UpscaleDetectorTests.LineArt(1300, 1800, 44))
                using (var withAlpha = image.Bandjoin(alpha))
                {
                    return withAlpha.PngsaveBuffer();
                }
            case "grey":
                {
                    using var grey = UpscaleDetectorTests.LineArt(1200, 1700, 5);
                    using var image = upscaled ? Enlarged(grey.Copy()) : grey.Copy();
                    return image.PngsaveBuffer();
                }
            case "grey16":
                {
                    using var grey = UpscaleDetectorTests.LineArt(1250, 1750, 6);
                    using var wide = (grey * 257).Cast(Enums.BandFormat.Ushort);
                    using var image = wide.Copy(interpretation: Enums.Interpretation.Grey16);
                    return image.PngsaveBuffer();
                }
            case "cmyk":
                using (var image = Colour(1500, 2000, 10, upscaled))
                using (var cmyk = image.IccTransform("cmyk", inputProfile: "srgb"))
                {
                    return cmyk.JpegsaveBuffer(q: 92);
                }
            case "icc":
                using (var image = Colour(1500, 2000, 11, upscaled))
                using (var p3 = image.IccTransform("p3", inputProfile: "srgb", depth: 8))
                {
                    return p3.JpegsaveBuffer(q: 92);
                }
            case "small":
                using (var image = Colour(700, 300, 7, upscaled)) return image.JpegsaveBuffer(q: 90);
            case "tall-jpeg":
                using (var image = Colour(1400, 4800, 12, upscaled)) return image.JpegsaveBuffer(q: 92);
            case "tall-png":
                using (var image = Colour(1200, 4800, 13, upscaled)) return image.PngsaveBuffer(compression: 3);
            case "tall-webp":
                using (var image = Colour(1200, 4800, 14, upscaled)) return image.WebpsaveBuffer(q: 90);
            case "jxl":
                using (var image = Colour(1600, 2000, 8, upscaled)) return ImageCodec.EncodeJpegXl(image, 1.0f);
            case "jxlgrey":
                using (var image = UpscaleDetectorTests.LineArt(1300, 1600, 9)) return ImageCodec.EncodeJpegXl(image, 1.0f);
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    /// <summary>The detector as it was: the whole luma plane copied to memory, the tile copied out of it.</summary>
    private static double? Reference(byte[] page)
    {
        using var loaded = ImageCodec.Load(page, failOn: Enums.FailOn.None);
        var size = UpscaleDetector.TileSize;
        while (size > Math.Min(loaded.Width, loaded.Height)) size /= 2;

        using var flat = loaded.HasAlpha() ? loaded.Flatten(background: [255, 255, 255]) : loaded.Copy();
        using var grey = flat.Bands >= 3 ? flat.Colourspace(Enums.Interpretation.Bw) : flat.Copy();
        using var band = grey.Bands > 1 ? grey.ExtractBand(0) : grey.Copy();
        using var cast = band.Format == Enums.BandFormat.Uchar ? band.Copy() : band.Cast(Enums.BandFormat.Uchar);
        using var luma = cast.CopyMemory();

        (int Left, int Top)? best = null;
        var bestDeviation = 12.0;
        for (var gy = 0; gy < 3; gy++)
        for (var gx = 0; gx < 3; gx++)
        {
            var left = (luma.Width - size) * (gx + 1) / 4;
            var top = (luma.Height - size) * (gy + 1) / 4;
            using var crop = luma.Crop(left, top, size, size);
            var deviation = crop.Deviate();
            if (deviation <= bestDeviation) continue;
            bestDeviation = deviation;
            best = (left, top);
        }

        if (best is not { } at) return null;

        using var chosen = luma.Crop(at.Left, at.Top, size, size);
        var mean = chosen.Avg();
        var bytes = chosen.WriteToMemory<byte>();
        var tile = new float[size * size];
        for (var i = 0; i < tile.Length; i++) tile[i] = (float)(bytes[i] - mean);
        return UpscaleDetector.Falloff(UpscaleDetector.RadialSpectrum(tile, size), size, UpscaleDetector.Upscaled);
    }

    private static async Task AssertParity(string fixture)
    {
        var page = Fixture(fixture);
        var expected = Reference(page);
        var actual = await UpscaleDetector.AnalyseAsync(page);

        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Value), BitConverter.DoubleToInt64Bits(actual.Value));
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("jpeg-up")]
    [InlineData("png")]
    [InlineData("png-up")]
    [InlineData("webp")]
    [InlineData("webp-up")]
    [InlineData("rgba")]
    [InlineData("rgba-up")]
    [InlineData("grey")]
    [InlineData("grey-up")]
    [InlineData("grey16")]
    [InlineData("small")]
    [InlineData("cmyk")]
    [InlineData("cmyk-up")]
    [InlineData("icc")]
    [InlineData("icc-up")]
    [InlineData("tall-jpeg")]
    [InlineData("tall-png")]
    [InlineData("tall-webp")]
    public Task The_falloff_is_bit_identical_to_the_whole_plane_copy(string fixture) => AssertParity(fixture);

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    [InlineData("tall-png")]
    public async Task AnalyseFileAsync_is_bit_identical_and_releases_file_handle(string fixture)
    {
        var page = Fixture(fixture);
        var expected = Reference(page);
        var path = Path.Combine(Path.GetTempPath(), $"maki-upscale-file-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, page);
        try
        {
            var actual = await UpscaleDetector.AnalyseFileAsync(path);
            Assert.NotNull(expected);
            Assert.NotNull(actual);
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Value), BitConverter.DoubleToInt64Bits(actual.Value));
            File.Delete(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void The_cmyk_and_icc_fixtures_carry_what_they_are_named_for()
    {
        using (var cmyk = ImageCodec.Load(Fixture("cmyk")))
        {
            Assert.Equal(Enums.Interpretation.Cmyk, cmyk.Interpretation);
            Assert.Equal(4, cmyk.Bands);
        }

        using (var icc = ImageCodec.Load(Fixture("icc")))
        {
            Assert.True(icc.Contains("icc-profile-data"));
        }
    }

    [JpegXlFact]
    public async Task A_jpeg_xl_page_keeps_its_falloff_bit_for_bit()
    {
        await AssertParity("jxl");
        await AssertParity("jxl-up");
        await AssertParity("jxlgrey");
    }

    [Fact]
    public async Task Resetting_the_pools_mid_check_keeps_the_buffers_valid()
    {
        var page = Fixture("png");
        var before = await UpscaleDetector.AnalyseAsync(page);

        var resets = 0;
        UpscaleDetector.AfterTileForTest.Value = () =>
        {
            UpscaleDetector.ResetPools();
            resets++;
        };
        double? during;
        try
        {
            during = await UpscaleDetector.AnalyseAsync(page);
        }
        finally
        {
            UpscaleDetector.AfterTileForTest.Value = null;
        }

        Assert.Equal(1, resets);
        Assert.NotNull(before);
        Assert.Equal(before, during);
        Assert.Equal(before, await UpscaleDetector.AnalyseAsync(page));
    }

    [Fact]
    public async Task Sample_deviation_divisor_matches_libvips_at_threshold_boundary()
    {
        // Balanced 116 / 140 luma has population std dev = 12.0 (excluded by > 12),
        // while libvips sample std dev (N - 1) is slightly above 12.0 (included).
        var w = 1280;
        var h = 1536;
        var rgb = new byte[w * h * 3];
        for (var i = 0; i < w * h; i++)
        {
            var v = (byte)((i & 1) == 0 ? 116 : 140);
            rgb[i * 3] = v;
            rgb[i * 3 + 1] = v;
            rgb[i * 3 + 2] = v;
        }

        using var raw = VipsImage.NewFromMemoryCopy(rgb, w, h, 3, Enums.BandFormat.Uchar);
        using var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
        var png = srgb.PngsaveBuffer();

        var expected = Reference(png);
        var actual = await UpscaleDetector.AnalyseAsync(png);
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Value), BitConverter.DoubleToInt64Bits(actual.Value));
    }

    [Fact]
    public void NativeRaster_rejects_overflowing_copy_coordinates_and_stride()
    {
        using var src = NativeRaster.Allocate(16, 16, 3, zeroInitialize: true);
        using var dst = NativeRaster.Allocate(16, 16, 3, zeroInitialize: true);
        Assert.Throws<ArgumentOutOfRangeException>(() => dst.CopyFrom(src, int.MaxValue, 0, 10, 1, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => dst.CopyFrom(src, 0, 0, 10, 1, int.MaxValue, 0));
        Assert.Throws<OverflowException>(() => NativeRaster.Allocate((int.MaxValue / 3) + 1, 1, 3));
    }
}
