using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

public class TileBufferPoolTests : IDisposable
{
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-tilepool-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => UpscaleTestKit.TryDelete(_configDir);

    [Fact]
    public void Pool_reuses_exact_pinned_arrays_across_varying_standard_context_sizes()
    {
        var pool = new TileBufferPool();
        float[] firstIn;
        float[] firstOut;
        byte[] firstResized;

        using (var first = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 114, contextHeight: 118, modelScale: 4, outputScale: 2))
        {
            firstIn = first.FloatInput!;
            firstOut = first.FloatOutput!;
            firstResized = first.Resized;
            Assert.Equal(0, pool.Count);
        }

        Assert.Equal(1, pool.Count);

        using (var second = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 4, outputScale: 2))
        {
            Assert.Same(firstIn, second.FloatInput);
            Assert.Same(firstOut, second.FloatOutput);
            Assert.Same(firstResized, second.Resized);
            Assert.Equal(0, pool.Count);
        }

        Assert.Equal(1, pool.Count);
        Assert.True(pool.Clear());
        Assert.Equal(0, pool.Count);
        Assert.False(pool.Clear());
    }

    [Fact]
    public void Double_dispose_does_not_return_the_same_backing_twice()
    {
        var pool = new TileBufferPool();
        var rented = pool.Rent(crop: 12, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 2, outputScale: 2);
        rented.Dispose();
        rented.Dispose();

        Assert.Equal(1, pool.Count);

        using var a = pool.Rent(crop: 12, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 2, outputScale: 2);
        using var b = pool.Rent(crop: 12, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 2, outputScale: 2);
        Assert.NotSame(a.FloatInput, b.FloatInput);
        Assert.NotSame(a.FloatOutput, b.FloatOutput);
    }

    [Fact]
    public void Pool_caps_retained_entries_and_drops_returns_after_dispose()
    {
        var pool = new TileBufferPool();
        var rented = new List<PinnedTileBuffers>();
        for (var i = 0; i < TileBufferPool.MaxEntries + 5; i++)
        {
            rented.Add(pool.Rent(crop: 0, halfInput: true, halfOutput: true, contextWidth: 64, contextHeight: 64, modelScale: 2, outputScale: 2));
        }

        foreach (var b in rented)
        {
            b.Dispose();
        }

        Assert.Equal(TileBufferPool.MaxEntries, pool.Count);

        var inFlight = pool.Rent(crop: 0, halfInput: true, halfOutput: true, contextWidth: 64, contextHeight: 64, modelScale: 2, outputScale: 2);
        pool.Dispose();
        Assert.Equal(0, pool.Count);

        inFlight.Dispose();
        Assert.Equal(0, pool.Count);
    }

    [Fact]
    public void Undersized_entries_from_tiny_pages_are_evicted_when_larger_pages_rent()
    {
        var pool = new TileBufferPool();
        using (var tiny = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 32, contextHeight: 32, modelScale: 2, outputScale: 2))
        {
            Assert.Equal(32 * 32 * 3, tiny.FloatInput!.Length);
        }

        Assert.Equal(1, pool.Count);

        using (var standard = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 116, contextHeight: 120, modelScale: 2, outputScale: 2))
        {
            Assert.Equal(0, pool.Count);
            Assert.Equal(120 * 120 * 3, standard.FloatInput!.Length);
        }

        Assert.Equal(1, pool.Count);
    }

    [Fact]
    public void Onnx_tile_model_reuses_buffers_across_pages_and_releases_them_when_idle()
    {
        var models = Path.Combine(_configDir, "models", "upscale");
        Directory.CreateDirectory(models);
        var catalog = new UpscaleModelCatalog();
        var info = catalog.Get(UpscaleModelId.Maki2x);
        File.Copy(Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx"),
            Path.Combine(models, info.FileName), overwrite: true);

        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "3");
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(_configDir), settings, catalog,
            NullLogger<UpscaleModelStore>.Instance);
        using var upscaler = new OnnxPageUpscaler(catalog, store, settings, NullLogger<OnnxPageUpscaler>.Instance);

        var p1 = TileConformanceTests.Page(400, 600, 3);
        var p2 = TileConformanceTests.Page(420, 610, 3);

        upscaler.Run(p1, info, threads: 3, luma: false, CancellationToken.None);
        var model = upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OnnxCpu);
        Assert.NotNull(model);
        Assert.InRange(model.PooledBufferCount, 1, 3);
        // ONNX tile buffers are cleared on queue drain, so they never arm the 20 s OpenVINO compile timer.
        Assert.False(upscaler.HoldsWorkingMemory);

        // Hold an active page: ReleaseTileBuffers must wait until it finishes.
        using (var active = model.Prepare(120, 120, info.ModelScale, workers: 1))
        {
            Assert.False(model.ReleaseTileBuffers());
            Assert.True(model.PooledBufferCount > 0);
        }

        // Second page reuses the pooled buffers without growing the pool.
        var beforeSecond = model.PooledBufferCount;
        upscaler.Run(p2, info, threads: 3, luma: false, CancellationToken.None);
        Assert.Equal(beforeSecond, model.PooledBufferCount);

        // Drain release clears the pool completely.
        Assert.True(upscaler.ReleaseTileBuffers());
        Assert.Equal(0, model.PooledBufferCount);
        Assert.False(upscaler.ReleaseTileBuffers());

        // Subsequent page works cleanly after drain release, and ReleaseModel clears the pool too.
        upscaler.Run(p1, info, threads: 2, luma: false, CancellationToken.None);
        Assert.True(model.PooledBufferCount > 0);
        upscaler.ReleaseModel(UpscaleModelId.Maki2x);
        Assert.Equal(0, model.PooledBufferCount);
    }

    [Fact]
    public void Shared_tile_buffer_pool_reuses_caps_and_cleans_up()
    {
        Directory.CreateDirectory(_configDir);
        using var map = GpuTileMap.Create(_configDir);
        var pool = new SharedTileBufferPool();
        byte[] firstResized;

        using (var first = pool.Rent(map, slot: 0, crop: 0, contextWidth: 128, contextHeight: 128, modelScale: 4, outputScale: 2))
        {
            firstResized = first.Resized;
        }

        Assert.Equal(1, pool.Count);

        using (var second = pool.Rent(map, slot: 1, crop: 0, contextWidth: 128, contextHeight: 128, modelScale: 4, outputScale: 2))
        {
            Assert.Same(firstResized, second.Resized);
            second.Dispose();
            second.Dispose();
        }

        Assert.Equal(1, pool.Count);
        Assert.True(pool.Clear());
        Assert.Equal(0, pool.Count);
        Assert.False(pool.Clear());

        var rented = pool.Rent(map, slot: 0, crop: 0, contextWidth: 128, contextHeight: 128, modelScale: 4, outputScale: 2);
        pool.Dispose();
        rented.Dispose();
        Assert.Equal(0, pool.Count);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 5)]
    [InlineData(7, 3)]
    [InlineData(8, 4)]
    [InlineData(9, 7)]
    [InlineData(17, 13)]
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
}
