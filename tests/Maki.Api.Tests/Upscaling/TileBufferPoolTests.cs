using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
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

    [Fact]
    public void Gpu_worker_protocol_round_trips_fast_run_and_control_messages()
    {
        var runReq = new GpuWorkerRequest(0, GpuWorkerRequest.Run, "maki-2x", Slot: 3);
        var runJson = GpuWorkerProtocol.SerializeRequest(runReq, 42);
        var parsedRun = GpuWorkerProtocol.DeserializeRequest(runJson);
        Assert.NotNull(parsedRun);
        Assert.Equal((42L, GpuWorkerRequest.Run, "maki-2x", 3), (parsedRun.Id, parsedRun.Op, parsedRun.Model, parsedRun.Slot));

        var okReply = GpuWorkerProtocol.SerializeReply(new GpuWorkerReply(42, true));
        var parsedOk = GpuWorkerProtocol.DeserializeReply(okReply);
        Assert.NotNull(parsedOk);
        Assert.Equal((42L, true, null), (parsedOk.Id, parsedOk.Ok, parsedOk.Error));

        var loadReq = new GpuWorkerRequest(0, GpuWorkerRequest.Load, "maki-2x", "/models/maki-2x.onnx", 280, 280);
        var parsedLoad = GpuWorkerProtocol.DeserializeRequest(GpuWorkerProtocol.SerializeRequest(loadReq, 7));
        Assert.NotNull(parsedLoad);
        Assert.Equal((7L, GpuWorkerRequest.Load, "maki-2x", "/models/maki-2x.onnx", 280, 280),
            (parsedLoad.Id, parsedLoad.Op, parsedLoad.Model, parsedLoad.Path, parsedLoad.Width, parsedLoad.Height));

        var errReply = GpuWorkerProtocol.DeserializeReply(GpuWorkerProtocol.SerializeReply(new GpuWorkerReply(9, false, "boom")));
        Assert.NotNull(errReply);
        Assert.Equal((9L, false, "boom"), (errReply.Id, errReply.Ok, errReply.Error));
    }

    [Fact]
    public async Task Tile_worker_pool_reuses_threads_and_releases_them_on_trim()
    {
        using var pool = new TileWorkerPool(TimeSpan.FromSeconds(30));
        var firstTid = await pool.Run(() => Environment.CurrentManagedThreadId);
        // Spin briefly until the worker parks back in idle.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (pool.IdleCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert.Equal(1, pool.IdleCount);
        var secondTid = await pool.Run(() => Environment.CurrentManagedThreadId);
        Assert.Equal(firstTid, secondTid);

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (pool.IdleCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        pool.Trim();
        Assert.Equal(0, pool.IdleCount);
    }

    [Fact]
    public async Task Tile_worker_pool_flows_execution_context_without_leaking_async_locals_between_items()
    {
        var ambient = new AsyncLocal<string?>();
        using var pool = new TileWorkerPool(TimeSpan.FromSeconds(30));

        ambient.Value = "caller-a";
        var seenFirst = await pool.Run(() =>
        {
            var inherited = ambient.Value;
            ambient.Value = "mutated-inside-item-1";
            return inherited;
        });
        Assert.Equal("caller-a", seenFirst);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (pool.IdleCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        ambient.Value = null;
        var seenSecond = await pool.Run(() => ambient.Value);
        Assert.Null(seenSecond);
    }

    [Fact]
    public void Gpu_worker_protocol_ok_fast_path_accounts_for_every_reply_property()
    {
        // Guard against adding a new GpuWorkerReply property without updating GpuWorkerProtocol.SerializeReply.
        var known = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(GpuWorkerReply.Id),
            nameof(GpuWorkerReply.Ok),
            nameof(GpuWorkerReply.Error),
            nameof(GpuWorkerReply.Ready),
            nameof(GpuWorkerReply.CompileMs),
            nameof(GpuWorkerReply.Compiled),
            nameof(GpuWorkerReply.Streams),
            nameof(GpuWorkerReply.Precision),
            nameof(GpuWorkerReply.OutputWidth),
            nameof(GpuWorkerReply.OutputHeight),
            nameof(GpuWorkerReply.Stats),
        };
        var actual = typeof(GpuWorkerReply).GetProperties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(known, actual);

        // Verify a non-default value on any optional property bypasses the minimal ok fast path.
        var withCompile = GpuWorkerProtocol.DeserializeReply(GpuWorkerProtocol.SerializeReply(new GpuWorkerReply(5, true, CompileMs: 12, Compiled: true)));
        Assert.NotNull(withCompile);
        Assert.Equal((12L, true), (withCompile.CompileMs, withCompile.Compiled));
    }

    [Fact]
    public void Onnx_cached_binding_reuses_same_shape_rebinds_on_shape_change_disposes_on_cancel_and_defers_model_dispose()
    {
        var path = Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx");
        var model = OnnxTileModel.Load(path, "input");
        try
        {
            object? firstBinding;
            using (var p1 = model.Prepare(120, 120, 2, workers: 1))
            using (var b1 = (PinnedTileBuffers)p1.CreateBuffers(model, 120, 120, 2, 2))
            using (var r1 = p1.CreateRunner(b1, CancellationToken.None))
            {
                firstBinding = b1.Backing.RunnerState;
                Assert.NotNull(firstBinding);
                r1.Run(CancellationToken.None);
            }

            // Same shape reuses the exact cached OrtIoBinding instance.
            using (var p2 = model.Prepare(120, 120, 2, workers: 1))
            using (var b2 = (PinnedTileBuffers)p2.CreateBuffers(model, 120, 120, 2, 2))
            using (var r2 = p2.CreateRunner(b2, CancellationToken.None))
            {
                Assert.Same(firstBinding, b2.Backing.RunnerState);
                r2.Run(CancellationToken.None);
            }

            // Shape change replaces the cached binding with a new one.
            object? reshapedBinding;
            using (var p3 = model.Prepare(96, 96, 2, workers: 1))
            using (var b3 = (PinnedTileBuffers)p3.CreateBuffers(model, 96, 96, 2, 2))
            using (var r3 = p3.CreateRunner(b3, CancellationToken.None))
            {
                reshapedBinding = b3.Backing.RunnerState;
                Assert.NotNull(reshapedBinding);
                Assert.NotSame(firstBinding, reshapedBinding);
                r3.Run(CancellationToken.None);
            }

            // Cancellation marks the cached binding terminated and clears it on runner dispose.
            using (var cts = new CancellationTokenSource())
            using (var p4 = model.Prepare(96, 96, 2, workers: 1))
            using (var b4 = (PinnedTileBuffers)p4.CreateBuffers(model, 96, 96, 2, 2))
            {
                using (var r4 = p4.CreateRunner(b4, cts.Token))
                {
                    Assert.Same(reshapedBinding, b4.Backing.RunnerState);
                    cts.Cancel();
                }

                Assert.Null(b4.Backing.RunnerState);
            }

            // Disposing the model while a page is still active defers ORT session disposal until the page releases.
            var activePage = model.Prepare(120, 120, 2, workers: 1);
            var activeBuffers = (PinnedTileBuffers)activePage.CreateBuffers(model, 120, 120, 2, 2);
            var activeRunner = activePage.CreateRunner(activeBuffers, CancellationToken.None);
            model.Dispose();
            activeRunner.Run(CancellationToken.None);
            activeRunner.Dispose();
            activeBuffers.Dispose();
            activePage.Dispose();

            Assert.Throws<ObjectDisposedException>(() => model.Prepare(120, 120, 2, workers: 1));
        }
        finally
        {
            model.Dispose();
        }
    }

    [Fact]
    public void Flat_value_and_all_snap_match_per_pixel_reference_on_edge_and_interior_tiles()
    {
        var catalog = new UpscaleModelCatalog();
        var maki = catalog.Get(UpscaleModelId.Maki2x);
        var span = catalog.Get(UpscaleModelId.SpanS);
        var rng = new Random(1337);

        foreach (var (w, h) in new[] { (1, 1), (3, 5), (20, 17), (100, 100), (205, 199) })
        foreach (var bands in new[] { 1, 3 })
        {
            var tiles = UpscaleTiling.Plan(w, h, multiple: 4, tile: UpscaleTiling.TileSize, square: false);
            foreach (var info in new[] { maki, span })
            {
                // Case 1: completely flat black, mid-grey, white.
                foreach (byte fill in new byte[] { 0, 128, 255 })
                {
                    var raster = TileConformanceTests.Page(w, h, bands);
                    var pixels = raster.Pixels;
                    Array.Fill(pixels, fill);
                    var src = new UpscaleSource(raster);
                    foreach (var tile in tiles)
                    {
                        Assert.Equal(RefFlatValue(src, info, tile), OnnxPageUpscaler.FlatValue(src, info, tile));
                        Assert.Equal(RefAllSnap(src, info, tile), OnnxPageUpscaler.AllSnap(src, info, tile));
                    }

                    // Case 2: single perturbed pixel at corners, borders, and random interior positions.
                    var probes = new (int X, int Y)[] { (0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1), (w / 2, h / 2), (rng.Next(w), rng.Next(h)) };
                    foreach (var (px, py) in probes)
                    {
                        var offset = py * w * bands + px * bands;
                        pixels[offset] = (byte)(fill ^ 1);
                        foreach (var tile in tiles)
                        {
                            Assert.Equal(RefFlatValue(src, info, tile), OnnxPageUpscaler.FlatValue(src, info, tile));
                            Assert.Equal(RefAllSnap(src, info, tile), OnnxPageUpscaler.AllSnap(src, info, tile));
                        }

                        pixels[offset] = fill;
                    }
                }
            }
        }
    }

    private static byte? RefFlatValue(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile)
    {
        var pixels = source.Pixels;
        var bands = source.Bands;
        var stride = source.Stride;
        var first = tile.SourceY(0, source.Height) * stride + tile.SourceX(0, source.Width) * bands;
        var value = pixels[first];
        if (info.Id != UpscaleModelId.SpanS && value is not (0 or 255))
        {
            return null;
        }

        for (var y = 0; y < tile.ContextHeight; y++)
        {
            var row = tile.SourceY(y, source.Height) * stride;
            for (var x = 0; x < tile.ContextWidth; x++)
            {
                var p = row + tile.SourceX(x, source.Width) * bands;
                for (var c = 0; c < bands; c++)
                {
                    if (pixels[p + c] != value)
                    {
                        return null;
                    }
                }
            }
        }

        return value;
    }

    private static byte? RefAllSnap(UpscaleSource source, UpscaleModelInfo info, UpscaleTile tile)
    {
        var pixels = source.Pixels;
        var bands = source.Bands;
        var stride = source.Stride;
        var first = tile.Y * stride + tile.X * bands;
        var value = pixels[first];
        if (info.Id != UpscaleModelId.SpanS && value is not (0 or 255))
        {
            return null;
        }

        for (var y = tile.Y; y < tile.Y + tile.Height; y++)
        for (var x = tile.X; x < tile.X + tile.Width; x++)
        {
            var y0 = Math.Max(0, y - 1);
            var y1 = Math.Min(source.Height - 1, y + 1);
            var x0 = Math.Max(0, x - 1);
            var x1 = Math.Min(source.Width - 1, x + 1);
            for (var ny = y0; ny <= y1; ny++)
            for (var nx = x0; nx <= x1; nx++)
            {
                var p = ny * stride + nx * bands;
                for (var c = 0; c < bands; c++)
                {
                    if (pixels[p + c] != value)
                    {
                        return null;
                    }
                }
            }
        }

        return value;
    }
}
