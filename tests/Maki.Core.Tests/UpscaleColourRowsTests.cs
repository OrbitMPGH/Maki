using Maki.Core.Images.Upscaling;

namespace Maki.Core.Tests;

/// <summary>
/// <see cref="UpscaleColourRows"/> colours an output that arrives a few rows at a time. It has to give the bytes
/// <see cref="UpscalePixels.TakeColourFrom(byte[], int, int, byte[], int, int, int)"/> gives the whole page.
/// </summary>
public class UpscaleColourRowsTests
{
    [Theory]
    [InlineData(37, 5, 2, 1, 7)]
    [InlineData(64, 33, 2, 2, 64)]
    [InlineData(50, 200, 2, 3, 100)]
    [InlineData(31, 97, 1, 2, 13)]
    [InlineData(17, 70, 4, 7, 50)]
    [InlineData(80, 1000, 2, 4, 2056)]
    [InlineData(23, 400, 2, 18, 333)]
    public void Rows_coloured_as_they_arrive_match_the_whole_page_pass(
        int sourceWidth, int sourceHeight, int scale, int threads, int step)
    {
        var (source, output) = Page(sourceWidth, sourceHeight, scale, seed: sourceWidth * 17 + sourceHeight);
        var width = sourceWidth * scale;
        var height = sourceHeight * scale;
        var expected = (byte[])output.Clone();
        UpscalePixels.TakeColourFrom(expected, width, height, source, sourceWidth, sourceHeight, threads);

        var colour = new UpscaleColourRows(source, sourceWidth, sourceHeight, scale);
        UpscaleColourRows.OutputRow row = y => output.AsSpan(y * width * 3, width * 3);
        // Ask for strips as an encoder would, with the stitched rows only as far as each strip needs.
        for (var coloured = 0; coloured < height;)
        {
            var end = Math.Min(height, coloured + step);
            colour.AddGuide(colour.RowsNeededFor(end), row);
            colour.Colour(coloured, end, row, threads);
            coloured = end;
        }

        Assert.Equal(expected, output);
    }

    [Fact]
    public void Colouring_past_the_guide_is_refused()
    {
        var (source, output) = Page(20, 100, 2, seed: 3);
        var colour = new UpscaleColourRows(source, 20, 100, 2);
        UpscaleColourRows.OutputRow row = y => output.AsSpan(y * 120, 120);

        colour.AddGuide(40, row);

        Assert.Throws<InvalidOperationException>(() => colour.Colour(0, 40, row, 1));
    }

    [Fact]
    public void Non_power_of_two_scale_keeps_exact_division_rounding()
    {
        byte[] source = [77, 52, 137, 30, 152, 115];
        var output = new byte[12 * 6 * 3];
        Array.Fill(output, (byte)127);

        UpscalePixels.TakeColourFrom(output, width: 12, height: 6, source, sourceWidth: 2, sourceHeight: 1, threads: 1);

        Assert.Equal(190, output[3 * 3 + 2]);
    }

    [Fact]
    public void Short_row_span_throws_without_modifying_backing_buffer()
    {
        var (source, output) = Page(8, 4, 2, seed: 11);
        using var colour = new UpscaleColourRows(source, 8, 4, 2);
        UpscaleColourRows.OutputRow fullRow = y => output.AsSpan(y * 16 * 3, 16 * 3);
        colour.AddGuide(8, fullRow);

        var backing = Enumerable.Repeat((byte)0xA5, 64).ToArray();
        var ex = Assert.Throws<AggregateException>(() =>
            colour.Colour(0, 1, _ => backing.AsSpan(0, 16 * 3 - 1), threads: 1));
        Assert.IsType<ArgumentOutOfRangeException>(ex.InnerException);
        Assert.All(backing, b => Assert.Equal((byte)0xA5, b));
    }

    [Fact]
    public void Parallel_add_guide_unwraps_callback_exception()
    {
        var (source, output) = Page(16, 40, 2, seed: 5);
        using var colour = new UpscaleColourRows(source, 16, 40, 2);

        Assert.Throws<OperationCanceledException>(() =>
            colour.AddGuide(80, y => y == 20 ? throw new OperationCanceledException("cancelled") : output.AsSpan(y * 32 * 3, 32 * 3), threads: 4));
    }

    [Fact]
    public void Luma_fast_matches_exact_division_across_channel_range()
    {
        for (var r = 0; r <= 255; r += 5)
        for (var g = 0; g <= 255; g += 5)
        for (var b = 0; b <= 255; b += 5)
        {
            Assert.Equal(UpscalePixels.Luma(r, g, b), UpscalePixels.LumaFast(r, g, b));
        }

        // Exact boundary triples including 0, 255, and all grey values.
        for (var v = 0; v <= 255; v++)
        {
            Assert.Equal(UpscalePixels.Luma(v, v, v), UpscalePixels.LumaFast(v, v, v));
            Assert.Equal(UpscalePixels.Luma(v, 255, 0), UpscalePixels.LumaFast(v, 255, 0));
            Assert.Equal(UpscalePixels.Luma(255, v, 255), UpscalePixels.LumaFast(255, v, 255));
        }
    }

    [Fact]
    public void Smooth_rows_rejects_undersized_spans()
    {
        var chroma = new short[20 * 10 * 2];
        var guide = new byte[20 * 10];
        var smooth = new float[20 * 10 * 2];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UpscalePixels.SmoothRows(chroma.AsSpan(0, 10), 0, guide, smooth, 0, 20, 10, 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UpscalePixels.SmoothRows(chroma, 0, guide.AsSpan(0, 10), smooth, 0, 20, 10, 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UpscalePixels.SmoothRows(chroma, 0, guide, smooth.AsSpan(0, 10), 0, 20, 10, 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UpscalePixels.SmoothRows(chroma, 0, guide, new float[20 * 12 * 2], -1, 20, 10, -1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UpscalePixels.SmoothRows(chroma, 0, guide, new float[20 * 12 * 2], 0, 20, 10, 0, 11));
    }

    [Fact]
    public void Smooth_rows_handles_extreme_short_chroma_without_signed_overflow()
    {
        const int w = 24, h = 6;
        var chroma = new short[w * h * 2];
        var guide = new byte[w * h];
        for (var i = 0; i < w * h; i++)
        {
            chroma[i * 2] = (i & 1) == 0 ? short.MaxValue : short.MinValue;
            chroma[i * 2 + 1] = (i & 1) == 0 ? short.MinValue : short.MaxValue;
            guide[i] = (byte)(i & 255);
        }

        var smooth = new float[w * h * 2];
        UpscalePixels.SmoothRows(chroma, 0, guide, smooth, 0, w, h, 0, h);
        Assert.All(smooth, v => Assert.True(float.IsFinite(v)));
    }

    [Fact]
    public void Colour_row_scale2_preserves_scalar_edge_behavior_for_nan_smooth_neighbour()
    {
        byte[] row = [100, 100, 100, 100, 100, 100, 100, 100, 100, 100, 100, 100];
        float[] smooth = [0f, 0f, 0f, float.NaN];
        UpscalePixels.ColourRow(row, width: 4, smooth, smoothTop: 0, sourceWidth: 2, sourceHeight: 1, scale: 2, y: 0);

        // At x = 0, (0 * 1 + NaN * 0) = NaN, matching scalar (int)MathF.Round(NaN) -> clamped to 0 for R and G while B stays 100.
        Assert.Equal(0, row[0]);
        Assert.Equal(0, row[1]);
        Assert.Equal(100, row[2]);
    }

    private static (byte[] Source, byte[] Output) Page(int width, int height, int scale, int seed)
    {
        var random = new Random(seed);
        var source = new byte[width * height * 3];
        for (var p = 0; p < width * height; p++)
        {
            var (x, y) = (p % width, p / width);
            var block = (x / 8 + y / 8) % 4;
            source[p * 3] = (byte)(block == 0 ? 200 : random.Next(256));
            source[p * 3 + 1] = (byte)(block == 1 ? 30 + random.Next(3) : x * 3 % 256);
            source[p * 3 + 2] = (byte)(block == 2 ? 128 : (x + y) % 256);
        }

        var output = new byte[width * scale * height * scale * 3];
        for (var p = 0; p < output.Length / 3; p++)
        {
            var (x, y) = (p % (width * scale) / scale, p / (width * scale) / scale);
            var luma = (byte)Math.Clamp(source[(y * width + x) * 3 + 1] + random.Next(-6, 7), 0, 255);
            output[p * 3] = (byte)Math.Clamp(luma + random.Next(-3, 4), 0, 255);
            output[p * 3 + 1] = luma;
            output[p * 3 + 2] = (byte)Math.Clamp(luma + random.Next(-3, 4), 0, 255);
        }

        return (source, output);
    }
}
