using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class TileBuffersReadWriteTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 5)]
    [InlineData(8, 4)]
    [InlineData(96, 96)]
    public void Simd_read_into_matches_scalar_to_byte_on_all_edge_floats(int width, int height)
    {
        var plane = width * height;
        using var buffers = new PinnedTileBuffers(crop: 0, halfInput: false, halfOutput: false,
            contextWidth: width, contextHeight: height, modelScale: 1, outputScale: 1);
        float[] edgeValues =
        [
            float.NaN, float.NegativeInfinity, float.PositiveInfinity,
            -10f, -0.0001f, -0f, 0f, 1e-7f, 0.5f / 255f - 1e-6f, 0.5f / 255f, 0.5f / 255f + 1e-6f,
            1f / 255f, 127.5f / 255f, 0.5f, 254.5f / 255f, 0.99999994f, 1f, 1.0001f, 500f
        ];

        var floats = buffers.FloatOutput!;
        var rng = new Random(width * 31 + height);
        for (var i = 0; i < plane * 3; i++)
        {
            floats[i] = i < edgeValues.Length ? edgeValues[i] : (float)(rng.NextDouble() * 1.2 - 0.1);
        }

        var actual = new byte[plane * 3];
        buffers.ReadInto(actual);

        for (var s = 0; s < plane; s++)
        {
            Assert.Equal(TilePixels.ToByte(floats[s]), actual[s * 3]);
            Assert.Equal(TilePixels.ToByte(floats[plane + s]), actual[s * 3 + 1]);
            Assert.Equal(TilePixels.ToByte(floats[2 * plane + s]), actual[s * 3 + 2]);
        }
    }

    [Fact]
    public void Simd_read_into_rejects_short_span_without_overwriting_backing_buffer()
    {
        using var buffers = new PinnedTileBuffers(crop: 0, halfInput: false, halfOutput: false,
            contextWidth: 16, contextHeight: 4, modelScale: 1, outputScale: 1);
        Array.Fill(buffers.FloatOutput!, 0.5f);
        var backing = Enumerable.Repeat((byte)0x5A, buffers.OutputLength + 16).ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(() => buffers.ReadInto(backing.AsSpan(0, buffers.OutputLength - 1)));
        Assert.All(backing, b => Assert.Equal((byte)0x5A, b));
    }

    [Fact]
    public void Half_to_byte_lut_matches_scalar_to_byte_for_every_float16_bit_pattern()
    {
        var lut = TilePixels.HalfToByte;
        Assert.Equal(65536, lut.Length);
        for (var bits = 0; bits < 65536; bits++)
        {
            var expected = TilePixels.ToByte((float)BitConverter.UInt16BitsToHalf((ushort)bits));
            Assert.Equal(expected, lut[bits]);
        }

        // Also exercise PinnedTileBuffers.ReadInto on HalfOutput directly.
        const int width = 17, height = 11;
        var plane = width * height;
        using var buffers = new PinnedTileBuffers(crop: 0, halfInput: true, halfOutput: true,
            contextWidth: width, contextHeight: height, modelScale: 1, outputScale: 1);
        var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<Microsoft.ML.OnnxRuntime.Float16, ushort>(
            buffers.HalfOutput.AsSpan(0, plane * 3));
        for (var i = 0; i < plane * 3; i++)
        {
            halves[i] = (ushort)((i * 131 + 7) & 0xFFFF);
        }

        var actual = new byte[plane * 3];
        buffers.ReadInto(actual);
        for (var i = 0; i < plane; i++)
        {
            Assert.Equal(TilePixels.ToByte((float)BitConverter.UInt16BitsToHalf(halves[i])), actual[i * 3]);
            Assert.Equal(TilePixels.ToByte((float)BitConverter.UInt16BitsToHalf(halves[plane + i])), actual[i * 3 + 1]);
            Assert.Equal(TilePixels.ToByte((float)BitConverter.UInt16BitsToHalf(halves[2 * plane + i])), actual[i * 3 + 2]);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public void Fill_matches_reference_on_both_contiguous_interior_and_reflected_edge_tiles(int bands, bool halfInput)
    {
        var source = TileConformanceTests.Page(240, 240, bands);
        var tiles = Maki.Core.Images.Upscaling.UpscaleTiling.Plan(source.Width, source.Height, multiple: 4);
        // Includes edge tile [0] (reflected) and interior tile [middle] (contiguous X).
        Assert.Contains(tiles, t => t.X - t.Pad < 0);
        Assert.Contains(tiles, t => t.X - t.Pad >= 0 && t.X - t.Pad + t.ContextWidth <= source.Width);

        using var buffers = new PinnedTileBuffers(crop: 0, halfInput: halfInput, halfOutput: false,
            contextWidth: tiles[0].ContextWidth, contextHeight: tiles[0].ContextHeight, modelScale: 2, outputScale: 2);
        var gathered = new byte[tiles[0].ContextWidth * tiles[0].ContextHeight * 3];
        var cols = new int[tiles[0].ContextWidth];

        foreach (var tile in new[] { tiles[0], tiles[tiles.Count / 2], tiles[^1] })
        {
            buffers.Fill(source, tile);
            TilePixels.Gather(source, tile, cols, gathered);
            var plane = tile.ContextWidth * tile.ContextHeight;
            if (halfInput)
            {
                var actual = System.Runtime.InteropServices.MemoryMarshal.Cast<Microsoft.ML.OnnxRuntime.Float16, Half>(
                    buffers.HalfInput.AsSpan(0, plane * 3));
                for (var i = 0; i < plane; i++)
                {
                    Assert.Equal(TilePixels.HalfLevels[gathered[i * 3]], actual[i]);
                    Assert.Equal(TilePixels.HalfLevels[gathered[i * 3 + 1]], actual[plane + i]);
                    Assert.Equal(TilePixels.HalfLevels[gathered[i * 3 + 2]], actual[2 * plane + i]);
                }
            }
            else
            {
                var actual = buffers.FloatInput.AsSpan(0, plane * 3);
                for (var i = 0; i < plane; i++)
                {
                    Assert.Equal(TilePixels.FloatLevels[gathered[i * 3]], actual[i]);
                    Assert.Equal(TilePixels.FloatLevels[gathered[i * 3 + 1]], actual[plane + i]);
                    Assert.Equal(TilePixels.FloatLevels[gathered[i * 3 + 2]], actual[2 * plane + i]);
                }
            }
        }
    }

    [Fact]
    public void Fill_rejects_mismatched_context_dimensions()
    {
        var source = TileConformanceTests.Page(64, 64, 3);
        using var buffers = new PinnedTileBuffers(crop: 0, halfInput: false, halfOutput: false,
            contextWidth: 32, contextHeight: 32, modelScale: 2, outputScale: 2);
        var mismatched = new Maki.Core.Images.Upscaling.UpscaleTile(0, 0, 32, 32, 0, 36, 32);

        Assert.Throws<ArgumentException>(() => buffers.Fill(source, mismatched));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Gather_and_fill_interleaved_match_reference_on_interior_and_edge_tiles(int bands)
    {
        var source = TileConformanceTests.Page(240, 240, bands);
        var tiles = Maki.Core.Images.Upscaling.UpscaleTiling.Plan(source.Width, source.Height, multiple: 4);
        var cols = new int[tiles[0].ContextWidth];
        var gathered = new byte[tiles[0].ContextWidth * tiles[0].ContextHeight * 3];

        foreach (var tile in new[] { tiles[0], tiles[tiles.Count / 2], tiles[^1] })
        {
            TilePixels.Gather(source, tile, cols, gathered);
            for (var y = 0; y < tile.ContextHeight; y++)
            for (var x = 0; x < tile.ContextWidth; x++)
            {
                var sy = tile.SourceY(y, source.Height);
                var sx = tile.SourceX(x, source.Width);
                var p = sy * source.Stride + sx * bands;
                var o = (y * tile.ContextWidth + x) * 3;
                Assert.Equal(source.Pixels[p], gathered[o]);
                Assert.Equal(source.Pixels[p + (bands == 1 ? 0 : 1)], gathered[o + 1]);
                Assert.Equal(source.Pixels[p + (bands == 1 ? 0 : 2)], gathered[o + 2]);
            }

            foreach (var halfInput in new[] { false, true })
            {
                using var pinned = new PinnedTileBuffers(crop: 0, halfInput: halfInput, halfOutput: false,
                    contextWidth: tile.ContextWidth, contextHeight: tile.ContextHeight, modelScale: 2, outputScale: 2);
                pinned.FillInterleaved(gathered);
                var plane = tile.ContextWidth * tile.ContextHeight;
                if (halfInput)
                {
                    var actual = System.Runtime.InteropServices.MemoryMarshal.Cast<Microsoft.ML.OnnxRuntime.Float16, Half>(
                        pinned.HalfInput.AsSpan(0, plane * 3));
                    for (var i = 0; i < plane; i++)
                    {
                        Assert.Equal(TilePixels.HalfLevels[gathered[i * 3]], actual[i]);
                        Assert.Equal(TilePixels.HalfLevels[gathered[i * 3 + 1]], actual[plane + i]);
                        Assert.Equal(TilePixels.HalfLevels[gathered[i * 3 + 2]], actual[2 * plane + i]);
                    }
                }
                else
                {
                    var actual = pinned.FloatInput.AsSpan(0, plane * 3);
                    for (var i = 0; i < plane; i++)
                    {
                        Assert.Equal(TilePixels.FloatLevels[gathered[i * 3]], actual[i]);
                        Assert.Equal(TilePixels.FloatLevels[gathered[i * 3 + 1]], actual[plane + i]);
                        Assert.Equal(TilePixels.FloatLevels[gathered[i * 3 + 2]], actual[2 * plane + i]);
                    }
                }
            }
        }
    }
}
