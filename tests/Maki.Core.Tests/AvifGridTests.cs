using System.Buffers.Binary;
using Maki.Core.Images;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests;

public class AvifGridTests
{
    [Theory]
    [InlineData(1200, 1600)]
    [InlineData(1500, 2250)]
    [InlineData(1600, 2200)]
    [InlineData(2133, 1600)]
    [InlineData(2000, 2500)]
    [InlineData(32, 8000)]
    [InlineData(8000, 32)]
    [InlineData(721, 5002)]
    [InlineData(720, 5003)]
    [InlineData(721, 5003)]
    public void Small_sub_minimum_and_odd_dimension_pages_stay_single_frame(int width, int height)
    {
        Assert.Null(AvifGrid.Plan(width, height));
    }

    [Theory]
    [InlineData(720, 4098)]
    [InlineData(720, 5200)]
    [InlineData(720, 16000)]
    [InlineData(900, 16000)]
    [InlineData(4098, 100)]
    [InlineData(2600, 2600)]
    [InlineData(4000, 6000)]
    [InlineData(16000, 16000)]
    public void Large_or_tall_even_pages_plan_a_miaf_compliant_grid(int width, int height)
    {
        var plan = Assert.NotNull(AvifGrid.Plan(width, height));

        Assert.InRange(plan.Cols, 1, 256);
        Assert.InRange(plan.Rows, 1, 256);
        Assert.True(plan.Cols > 1 || plan.Rows > 1);
        Assert.True(plan.TileWidth >= 64 && plan.TileWidth % 2 == 0);
        Assert.True(plan.TileHeight >= 64 && plan.TileHeight % 2 == 0);
        Assert.True((long)(plan.Cols - 1) * plan.TileWidth < width);
        Assert.True((long)plan.Cols * plan.TileWidth >= width);
        Assert.True((long)(plan.Rows - 1) * plan.TileHeight < height);
        Assert.True((long)plan.Rows * plan.TileHeight >= height);
    }

    [Theory]
    [InlineData(720, 5200)]
    [InlineData(2600, 2600)]
    public void Tiled_avif_round_trips_with_exact_dimensions_zero_base_offset_and_high_fidelity(int width, int height)
    {
        var source = TallStrips.Jpeg(width, height, []);

        var encoded = ImageCodec.EncodePage(source, PageEncoding.Avif, 80, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.Contains("grid"u8.ToArray(), encoded);
        Assert.True(ImageCodec.IsAvifGrid(encoded));
        AssertZeroBaseOffsetSize(encoded);
        Assert.Equal(new ImageHeader(width, height, ImageFormat.Avif), ImageCodec.Identify(encoded));

        using var src = ImageCodec.Load(source);
        using var dec = ImageCodec.Load(encoded);
        Assert.Equal((width, height, 3), (dec.Width, dec.Height, dec.Bands));

        var singleFrame = src.HeifsaveBuffer(q: 80, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
            effort: ImageCodec.AvifEffort, keep: Enums.ForeignKeep.Icc);
        using var singleDec = ImageCodec.Load(singleFrame);
        var srcPixels = src.WriteToMemory<byte>();
        var gridPsnr = Psnr(srcPixels, dec.WriteToMemory<byte>());
        var singlePsnr = Psnr(srcPixels, singleDec.WriteToMemory<byte>());
        Assert.True(Math.Abs(gridPsnr - singlePsnr) < 0.5,
            $"Grid PSNR ({gridPsnr:F2} dB) drifted from single-frame AVIF ({singlePsnr:F2} dB)");
    }

    [Fact]
    public void Odd_dimension_tall_page_stays_single_frame_avif()
    {
        var source = TallStrips.Jpeg(721, 5003, []);

        var encoded = ImageCodec.EncodePage(source, PageEncoding.Avif, 80, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.DoesNotContain("grid"u8.ToArray(), encoded);
        Assert.False(ImageCodec.IsAvifGrid(encoded));
        Assert.Equal(new ImageHeader(721, 5003, ImageFormat.Avif), ImageCodec.Identify(encoded));
    }

    /// <summary>
    /// The 128 by 64 grid of two 64 px tiles the reader's browser probe decodes (<c>lib/avifSupport.ts</c>),
    /// laid out as libavif writes a release's pages; the tile is one of them as a plain AVIF.
    /// </summary>
    internal const string ProbeGrid =
        "AAAAHGZ0eXBhdmlmAAAAAG1pZjFhdmlmbWlhZgAAAX9tZXRhAAAAAAAAACFoZGxyAAAAAAAAAABwaWN0AAAAAAAAAAAAAAAAAAAAAA5waXRtAAAAAAABAAAATWlpbmYAAAAAAAMAAAAVaW5mZQIAAAAAAQAAZ3JpZAAAAAAVaW5mZQIAAAEAAgAAYXYwMQAAAAAVaW5mZQIAAAEAAwAAYXYwMQAAAAAcaXJlZgAAAAAAAAAQZGltZwABAAIAAgADAAAAi2lwcnAAAABfaXBjbwAAABRpc3BlAAAAAAAAAIAAAABAAAAAFGlzcGUAAAAAAAAAQAAAAEAAAAAQcGl4aQAAAAADCAgIAAAADGF2MUOBAAwAAAAAE2NvbHJuY2x4AAIAAgACAAAAACRpcG1hAAAAAAAAAAMAAQMBAwUAAgSEAgMFAAMEhAIDBQAAAEBpbG9jAQAAAEQAAAMAAQABAAAAAQAAAAAAAAAIAAIAAAAAAAEAAAGjAAAAFQADAAAAAAABAAABuAAAABUAAAAQaWRhdAAAAAEAgABAAAAAMm1kYXQKBhgVf/2gCDILH/AAAFgAAAoBxoAKBhgVf/2gCDILH/AAAFgAAAoBxoA=";

    internal const string ProbeTile = "AAAAIGZ0eXBhdmlmAAAAAGF2aWZtaWYxbWlhZk1BMUIAAAD5bWV0YQAAAAAAAAAvaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAFBpY3R1cmVIYW5kbGVyAAAAAA5waXRtAAAAAAABAAAAHmlsb2MAAAAARAAAAQABAAAAAQAAASEAAAAVAAAAKGlpbmYAAAAAAAEAAAAaaW5mZQIAAAAAAQAAYXYwMUNvbG9yAAAAAGppcHJwAAAAS2lwY28AAAAUaXNwZQAAAAAAAABAAAAAQAAAABBwaXhpAAAAAAMICAgAAAAMYXYxQ4EADAAAAAATY29scm5jbHgAAgACAAIAAAAAF2lwbWEAAAAAAAAAAQABBAECgwQAAAAdbWRhdAoGGBV//aAIMgsf8AAAWAAACgHGgA==";

    [Fact]
    public void The_primary_item_decides_whether_a_file_is_a_grid()
    {
        var grid = Convert.FromBase64String(ProbeGrid);
        var tile = Convert.FromBase64String(ProbeTile);

        Assert.True(ImageCodec.IsAvifGrid(grid));
        Assert.False(ImageCodec.IsAvifGrid(tile));
        Assert.Equal(new ImageHeader(128, 64, ImageFormat.Avif), ImageCodec.Identify(grid));
        Assert.False(ImageCodec.IsAvifGrid(grid.AsSpan(0, 40)));
        Assert.False(ImageCodec.IsAvifGrid([]));
    }

    [Theory]
    [InlineData(720, 4100, false, false)]
    [InlineData(720, 5002, false, false)]
    [InlineData(720, 5002, true, false)]
    [InlineData(720, 5002, false, true)]
    [InlineData(720, 5200, false, false)]
    [InlineData(720, 7776, false, false)]
    [InlineData(2602, 2700, false, false)]
    public void Sequential_png_multi_row_and_multi_column_grids_encode_cleanly(int width, int height, bool palette, bool interlace)
    {
        var strip = TallStrips.Strip(width, height, []);
        using var raw = ImageCodec.FromMemory(strip.Pixels, width, height, 3);
        using var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
        var png = srgb.PngsaveBuffer(palette: palette, interlace: interlace);

        var encoded = ImageCodec.EncodePage(png, PageEncoding.Avif, 80, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.Contains("grid"u8.ToArray(), encoded);
        AssertZeroBaseOffsetSize(encoded);
        Assert.Equal(new ImageHeader(width, height, ImageFormat.Avif), ImageCodec.Identify(encoded));
    }

    [Fact]
    public void One_band_greyscale_strip_round_trips_through_avif_grid()
    {
        using var ramp = VipsImage.Xyz(720, 4400);
        using var luma = (ramp.ExtractBand(0) + ramp.ExtractBand(1)) % 256;
        using var grey = luma.Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Bw);
        var png = grey.PngsaveBuffer();

        var encoded = ImageCodec.EncodePage(png, PageEncoding.Avif, 80, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.Contains("grid"u8.ToArray(), encoded);
        AssertZeroBaseOffsetSize(encoded);
        Assert.Equal(new ImageHeader(720, 4400, ImageFormat.Avif), ImageCodec.Identify(encoded));
    }

    [Fact]
    public void Embedded_icc_profile_survives_avif_grid_and_colours_match_across_tiles()
    {
        var strip = TallStrips.Strip(400, 4400, []);
        using var raw = ImageCodec.FromMemory(strip.Pixels, strip.Width, strip.Height, 3);
        using var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
        using var p3 = srgb.IccTransform("p3", inputProfile: "srgb", depth: 8);
        var expectedIcc = (byte[])p3.Get("icc-profile-data");
        var jpeg = p3.JpegsaveBuffer(q: 92);

        var encoded = ImageCodec.EncodePage(jpeg, PageEncoding.Avif, 80, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.Contains("grid"u8.ToArray(), encoded);
        using var decoded = ImageCodec.Load(encoded);
        Assert.True(decoded.Contains("icc-profile-data"));
        Assert.Equal(expectedIcc, (byte[])decoded.Get("icc-profile-data"));

        // Verify bottom tile (tile 1, encoded without duplicating ICC) decodes to the same colours as single-frame AVIF.
        using var loaded = ImageCodec.Load(jpeg);
        var single = loaded.HeifsaveBuffer(q: 80, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
            effort: ImageCodec.AvifEffort, keep: Enums.ForeignKeep.Icc);
        using var singleDec = ImageCodec.Load(single);
        using var gridBottom = decoded.Crop(0, 2200, 400, 2200);
        using var singleBottom = singleDec.Crop(0, 2200, 400, 2200);
        var bottomPsnr = Psnr(singleBottom.WriteToMemory<byte>(), gridBottom.WriteToMemory<byte>());
        Assert.True(bottomPsnr >= 35.0, $"Bottom tile diverged from single-frame ICC AVIF ({bottomPsnr:F2} dB)");
    }

    [Fact]
    public void Rotated_tall_jpeg_rotates_upright_before_avif_grid_encoding()
    {
        var strip = TallStrips.Strip(400, 4400, []);
        using var raw = ImageCodec.FromMemory(strip.Pixels, strip.Width, strip.Height, 3);
        using var rotated = raw.Rot180();
        using var tagged = rotated.Mutate(m => m.Set(GValue.GIntType, "orientation", 3));
        var jpeg = tagged.JpegsaveBuffer(q: 92);

        var encoded = ImageCodec.EncodePage(jpeg, PageEncoding.Avif, 80, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.Contains("grid"u8.ToArray(), encoded);
        using var decoded = ImageCodec.Load(encoded);
        Assert.Equal((400, 4400), (decoded.Width, decoded.Height));
        using var loaded = ImageCodec.Load(jpeg);
        using var expectedSrc = loaded.Autorot();
        var singleFrame = expectedSrc.HeifsaveBuffer(q: 80, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
            effort: ImageCodec.AvifEffort, keep: Enums.ForeignKeep.Icc);
        using var singleDec = ImageCodec.Load(singleFrame);
        var expectedPixels = expectedSrc.WriteToMemory<byte>();
        var uprightPsnr = Psnr(expectedPixels, decoded.WriteToMemory<byte>());
        var singlePsnr = Psnr(expectedPixels, singleDec.WriteToMemory<byte>());
        using var upsideDown = expectedSrc.Rot180();
        var flippedPsnr = Psnr(upsideDown.WriteToMemory<byte>(), decoded.WriteToMemory<byte>());
        Assert.True(Math.Abs(uprightPsnr - singlePsnr) < 0.5 && uprightPsnr > flippedPsnr + 10.0,
            $"Grid upright PSNR ({uprightPsnr:F2} dB) vs single-frame ({singlePsnr:F2} dB), flipped ({flippedPsnr:F2} dB)");
    }

    [Theory]
    [InlineData(65)]
    [InlineData(80)]
    public void Smooth_gradient_shows_no_visible_seam_at_tile_boundary(int quality)
    {
        const int width = 720, height = 4400;
        var plan = Assert.NotNull(AvifGrid.Plan(width, height));
        var seamRow = plan.TileHeight;

        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            var g = (byte)(y * 200 / height + 20);
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 3;
                pixels[o] = (byte)(x * 200 / width + 20);
                pixels[o + 1] = g;
                pixels[o + 2] = (byte)((x + y) * 180 / (width + height) + 30);
            }
        }

        using var raw = ImageCodec.FromMemory(pixels, width, height, 3);
        using var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
        var png = srgb.PngsaveBuffer();

        var encoded = ImageCodec.EncodePage(png, PageEncoding.Avif, quality, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.Contains("grid"u8.ToArray(), encoded);
        using var dec = ImageCodec.Load(encoded);
        var decPixels = dec.WriteToMemory<byte>();

        // Compare vertical step across the tile seam against adjacent interior rows.
        double seamStep = RowDiffMae(decPixels, width, seamRow - 1, seamRow);
        double interiorStep = RowDiffMae(decPixels, width, seamRow - 20, seamRow - 19);
        Assert.True(seamStep <= interiorStep + 1.5,
            $"Seam step ({seamStep:F2}) exceeded interior step ({interiorStep:F2}) at q={quality}");
    }

    [Fact]
    public void Alpha_page_falls_back_to_single_frame_avif_and_keeps_transparency()
    {
        using var rgb = VipsImage.Black(400, 4400, bands: 3) + 120;
        using var alpha = VipsImage.Black(400, 4400) + 128;
        using var rgba = rgb.Bandjoin(alpha).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        var png = rgba.PngsaveBuffer();

        var encoded = ImageCodec.EncodePage(png, PageEncoding.Avif, 80, out var skipped);

        Assert.Null(skipped);
        Assert.NotNull(encoded);
        Assert.DoesNotContain("grid"u8.ToArray(), encoded);
        using var decoded = ImageCodec.Load(encoded);
        Assert.True(decoded.HasAlpha());
        Assert.Equal((400, 4400), (decoded.Width, decoded.Height));
    }

    private static void AssertZeroBaseOffsetSize(byte[] avif)
    {
        var idx = avif.AsSpan().IndexOf("iloc"u8);
        Assert.True(idx >= 4, "iloc box not found");
        // iloc layout after 4-byte type: version(1), flags(3), offset|length(1), baseOffset|index(1)
        var baseOffsetSize = avif[idx + 4 + 4 + 1] >> 4;
        Assert.Equal(0, baseOffsetSize);
    }

    private static double RowDiffMae(byte[] pixels, int width, int rowA, int rowB)
    {
        var stride = width * 3;
        double sum = 0;
        for (var i = 0; i < stride; i++)
        {
            sum += Math.Abs(pixels[rowA * stride + i] - pixels[rowB * stride + i]);
        }

        return sum / stride;
    }

    private static double Psnr(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        double sse = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var d = a[i] - b[i];
            sse += d * d;
        }

        if (sse == 0) return 99.0;
        return 10.0 * Math.Log10(255.0 * 255.0 / (sse / a.Length));
    }
}
