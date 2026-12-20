namespace Maki.Api.Tests.Upscaling;
public class TileBufferPoolTests : IDisposable {
    private readonly string _configDir = Combine(GetTempPath(), "maki-tilepool-" + Guid.NewGuid().ToString("N"));
    public void Dispose() => UpscaleTestKit.TryDelete(_configDir);
    [Fact] public void Pool_reuses_exact_pinned_arrays_across_varying_standard_context_sizes() {
        var pool = new TileBufferPool();
        float[] firstIn;
        float[] firstOut;
        byte[] firstResized;
        using (var first = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 114, contextHeight: 118, modelScale: 4, outputScale: 2)) { firstIn = first.FloatInput!; firstOut = first.FloatOutput!; firstResized = first.Resized; Equal(0, pool.Count); }
        Equal(1, pool.Count);
        using (var second = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 4, outputScale: 2)) { Same(firstIn, second.FloatInput); Same(firstOut, second.FloatOutput); Same(firstResized, second.Resized); Equal(0, pool.Count); }
        Equal(1, pool.Count);
        True(pool.Clear());
        Equal(0, pool.Count);
        False(pool.Clear());
    }
    [Fact] public void Double_dispose_does_not_return_the_same_backing_twice() {
        var pool = new TileBufferPool();
        var rented = pool.Rent(crop: 12, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 2, outputScale: 2);
        rented.Dispose();
        rented.Dispose();
        Equal(1, pool.Count);
        using var a = pool.Rent(crop: 12, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 2, outputScale: 2);
        using var b = pool.Rent(crop: 12, halfInput: false, halfOutput: false, contextWidth: 120, contextHeight: 120, modelScale: 2, outputScale: 2);
        NotSame(a.FloatInput, b.FloatInput);
        NotSame(a.FloatOutput, b.FloatOutput);
    }
    [Fact] public void Pool_caps_retained_entries_and_drops_returns_after_dispose() {
        var pool = new TileBufferPool();
        var rented = new List<PinnedTileBuffers>();
        for (var i = 0; i < TileBufferPool.MaxEntries + 5; i++) { rented.Add(pool.Rent(crop: 0, halfInput: true, halfOutput: true, contextWidth: 64, contextHeight: 64, modelScale: 2, outputScale: 2)); }
        foreach (var b in rented) { b.Dispose(); }
        Equal(TileBufferPool.MaxEntries, pool.Count);
        var inFlight = pool.Rent(crop: 0, halfInput: true, halfOutput: true, contextWidth: 64, contextHeight: 64, modelScale: 2, outputScale: 2);
        pool.Dispose();
        Equal(0, pool.Count);
        inFlight.Dispose();
        Equal(0, pool.Count);
    }
    [Fact] public void Undersized_entries_from_tiny_pages_are_evicted_when_larger_pages_rent() {
        var pool = new TileBufferPool();
        using (var tiny = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 32, contextHeight: 32, modelScale: 2, outputScale: 2)) { Equal(32 * 32 * 3, tiny.FloatInput!.Length); }
        Equal(1, pool.Count);
        using (var standard = pool.Rent(crop: 0, halfInput: false, halfOutput: false, contextWidth: 116, contextHeight: 120, modelScale: 2, outputScale: 2)) { Equal(0, pool.Count); Equal(120 * 120 * 3, standard.FloatInput!.Length); }
        Equal(1, pool.Count);
    }
    [Fact] public void Onnx_tile_model_reuses_buffers_across_pages_and_releases_them_when_idle() {
        var models = Combine(_configDir, "models", "upscale");
        Directory.CreateDirectory(models);
        var catalog = new UpscaleModelCatalog();
        var info = catalog.Get(UpscaleModelId.Maki2x);
        File.Copy(Combine(GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx"), Combine(models, info.FileName), overwrite: true);
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "3");
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(_configDir), settings, catalog, NullLogger<UpscaleModelStore>.Instance);
        using var upscaler = new OnnxPageUpscaler(catalog, store, settings, NullLogger<OnnxPageUpscaler>.Instance);
        var p1 = TileConformanceTests.Page(400, 600, 3);
        var p2 = TileConformanceTests.Page(420, 610, 3);
        upscaler.Run(p1, info, threads: 3, luma: false, default);
        var model = upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OnnxCpu);
        NotNull(model);
        InRange(model.PooledBufferCount, 1, 3);
        False(upscaler.HoldsWorkingMemory);
        using (var active = model.Prepare(120, 120, info.ModelScale, workers: 1)) { False(model.ReleaseTileBuffers()); True(model.PooledBufferCount > 0); }
        var beforeSecond = model.PooledBufferCount;
        upscaler.Run(p2, info, threads: 3, luma: false, default);
        InRange(model.PooledBufferCount, beforeSecond, 3);
        var afterSecond = model.PooledBufferCount;
        upscaler.Run(p1, info, threads: 3, luma: false, default);
        InRange(model.PooledBufferCount, afterSecond, 3);
        True(upscaler.ReleaseTileBuffers());
        Equal(0, model.PooledBufferCount);
        False(upscaler.ReleaseTileBuffers());
        upscaler.Run(p1, info, threads: 2, luma: false, default);
        True(model.PooledBufferCount > 0);
        upscaler.ReleaseModel(UpscaleModelId.Maki2x);
        Equal(0, model.PooledBufferCount);
    }
    [Fact] public void Shared_tile_buffer_pool_reuses_caps_and_cleans_up() {
        Directory.CreateDirectory(_configDir);
        using var map = GpuTileMap.Create(_configDir);
        var pool = new SharedTileBufferPool();
        byte[] firstResized;
        using (var first = pool.Rent(map, slot: 0, crop: 0, contextWidth: 128, contextHeight: 128, modelScale: 4, outputScale: 2)) { firstResized = first.Resized; }
        Equal(1, pool.Count);
        using (var second = pool.Rent(map, slot: 1, crop: 0, contextWidth: 128, contextHeight: 128, modelScale: 4, outputScale: 2)) { Same(firstResized, second.Resized); second.Dispose(); second.Dispose(); }
        Equal(1, pool.Count);
        True(pool.Clear());
        Equal(0, pool.Count);
        False(pool.Clear());
        var rented = pool.Rent(map, slot: 0, crop: 0, contextWidth: 128, contextHeight: 128, modelScale: 4, outputScale: 2);
        pool.Dispose();
        rented.Dispose();
        Equal(0, pool.Count);
    }
    [Fact] public void Shared_tile_buffers_read_span_returns_zero_copy_view_of_mapped_output() {
        Directory.CreateDirectory(_configDir);
        using var map = GpuTileMap.Create(_configDir);
        using var buffers = new SharedTileBuffers(map, slot: 2, crop: 0, contextWidth: 64, contextHeight: 64, modelScale: 2, outputScale: 2);
        var mapped = map.Output(2, buffers.OutputLength);
        for (var i = 0; i < mapped.Length; i++) { mapped[i] = (byte)((i * 37 + 11) & 255); }
        var span = buffers.ReadSpan(out var width, out var height);
        Equal((128, 128), (width, height));
        True(span.SequenceEqual(mapped));
        True(System.Runtime.CompilerServices.Unsafe.AreSame(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(mapped), ref System.Runtime.InteropServices.MemoryMarshal.GetReference(span)));
    }
}
