using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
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

        // Subsequent pages reuse the pooled buffers and never grow the pool past the worker count (3).
        var beforeSecond = model.PooledBufferCount;
        upscaler.Run(p2, info, threads: 3, luma: false, CancellationToken.None);
        Assert.InRange(model.PooledBufferCount, beforeSecond, 3);
        var afterSecond = model.PooledBufferCount;
        upscaler.Run(p1, info, threads: 3, luma: false, CancellationToken.None);
        Assert.InRange(model.PooledBufferCount, afterSecond, 3);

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

    [Fact]
    public void Shared_tile_buffers_read_span_returns_zero_copy_view_of_mapped_output()
    {
        Directory.CreateDirectory(_configDir);
        using var map = GpuTileMap.Create(_configDir);
        using var buffers = new SharedTileBuffers(map, slot: 2, crop: 0, contextWidth: 64, contextHeight: 64, modelScale: 2, outputScale: 2);
        var mapped = map.Output(2, buffers.OutputLength);
        for (var i = 0; i < mapped.Length; i++)
        {
            mapped[i] = (byte)((i * 37 + 11) & 255);
        }

        var span = buffers.ReadSpan(out var width, out var height);
        Assert.Equal((128, 128), (width, height));
        Assert.True(span.SequenceEqual(mapped));
        Assert.True(System.Runtime.CompilerServices.Unsafe.AreSame(
            ref System.Runtime.InteropServices.MemoryMarshal.GetReference(mapped),
            ref System.Runtime.InteropServices.MemoryMarshal.GetReference(span)));
    }
}
