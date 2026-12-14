using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Metadata.Embedding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// Runs pages through the upscaler on each tile plan and engine path, and compares them with a reference
/// written here, independent of <c>RunTiles</c>: plan the tiles, run each context through a bare session
/// one at a time, crop, place, snap. Same session options, same contexts, so no tolerance. The GPU plan
/// goes through the real GPU worker process (<see cref="GpuWorker"/>, the shared map, the messages, host
/// workers, the in-flight limit and a shape per page) with ONNX Runtime as the child's backend, which proves
/// the tiling, buffers, protocol, stitch and shape handling on small and odd pages. It cannot prove a GPU's
/// arithmetic; on OpenVINO's CPU device it is within a level.
/// </summary>
public class TileConformanceTests(TileConformanceTests.SharedFixture shared)
    : IClassFixture<TileConformanceTests.SharedFixture>, IDisposable
{
    public sealed class SharedFixture : IDisposable
    {
        private readonly string _fixtureConfigDir = Path.Combine(Path.GetTempPath(), "maki-conformance-shared-" + Guid.NewGuid().ToString("N"));
        private readonly string _bundledConfigDir = Path.Combine(Path.GetTempPath(), "maki-conformance-bundled-" + Guid.NewGuid().ToString("N"));
        private readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "3");
        private readonly UpscaleModelCatalog _catalog = new();
        private readonly Dictionary<(UpscaleModelId, Plan, string?), OnnxPageUpscaler> _upscalers = [];
        private GpuWorker? _fixtureOrtWorker;
        private GpuWorker? _bundledOrtWorker;

        public SharedFixture()
        {
            var models = Path.Combine(_fixtureConfigDir, "models", "upscale");
            Directory.CreateDirectory(models);
            Directory.CreateDirectory(_bundledConfigDir);
            var fixtureDir = Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!;
            foreach (var fixture in Fixtures)
            {
                var info = _catalog.Get(FixtureModel(fixture));
                File.Copy(Path.Combine(fixtureDir, fixture), Path.Combine(models, info.FileName), overwrite: true);
            }
        }

        public OnnxPageUpscaler GetUpscaler(UpscaleModelId id, Plan plan, string? fixture)
        {
            var key = (id, plan, fixture);
            if (_upscalers.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var bundled = fixture is null ? Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder) : null;
            var configDir = fixture is null ? _bundledConfigDir : _fixtureConfigDir;
            var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(configDir), _settings, _catalog,
                NullLogger<UpscaleModelStore>.Instance, bundled);
            var upscaler = new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
            switch (plan)
            {
                // A GPU-only model refuses the CPU unless the engine is forced, as the probes force it.
                case Plan.Cpu when _catalog.Get(id).GpuOnly:
                    upscaler.ChooseEngine = _ => EngineChoice.OnnxRuntime;
                    break;
                case Plan.Square:
                    upscaler.ChooseEngine = _ => EngineChoice.OnnxRuntime with { SquareContext = true };
                    break;
                case Plan.Gpu:
                    var worker = fixture is null
                        ? (_bundledOrtWorker ??= GpuTestKit.Worker(UpscaleOptions.OnnxRuntimeEngine))
                        : (_fixtureOrtWorker ??= GpuTestKit.Worker(UpscaleOptions.OnnxRuntimeEngine));
                    upscaler.ChooseEngine = _ => GpuChoice;
                    upscaler.LoadEngine = (model, _, path) => new GpuWorkerTileModel(worker, model, path);
                    break;
            }

            _upscalers[key] = upscaler;
            return upscaler;
        }

        public void Dispose()
        {
            foreach (var upscaler in _upscalers.Values)
            {
                upscaler.Dispose();
            }

            _fixtureOrtWorker?.Dispose();
            _bundledOrtWorker?.Dispose();
            UpscaleTestKit.TryDelete(_fixtureConfigDir);
            UpscaleTestKit.TryDelete(_bundledConfigDir);
        }
    }

    public enum Plan
    {
        Cpu,
        Square,
        Gpu,
    }

    /// <summary>Stand-ins for Maki 2x (cropped), SPAN-S (float16), Real-ESRGAN (4x) and waifu2x ArtScan N2 (lattice, input x).</summary>
    private static readonly string[] Fixtures =
        ["identity-2x-crop12.onnx", "identity-2x-fp16.onnx", "identity-4x.onnx", "identity-2x-crop8-x.onnx"];

    private static readonly EngineChoice GpuChoice = new(UpscaleEngineKind.OpenVinoGpu, "Test GPU", UpscaleTiling.GpuTileSize, false, 2);

    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-conformance-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "3");
    private readonly UpscaleModelCatalog _catalog = new();
    private GpuWorker? _worker;

    public void Dispose()
    {
        _worker?.Dispose();
        UpscaleTestKit.TryDelete(_configDir);
    }

    private GpuWorker Worker(string backend = UpscaleOptions.OnnxRuntimeEngine) => _worker ??= GpuTestKit.Worker(backend);

    public static TheoryData<string, Plan, int, int, int> FixturePagesFor(Plan plan)
    {
        var data = new TheoryData<string, Plan, int, int, int>();
        (int, int)[] sizes = [(1, 1), (3, 300), (255, 257), (256, 256), (257, 255), (300, 513), (784, 1145)];
        foreach (var fixture in Fixtures)
        foreach (var (width, height) in sizes)
        foreach (var bands in new[] { 3, 1 })
        {
            data.Add(fixture, plan, width, height, bands);
        }

        return data;
    }

    public static TheoryData<string, Plan, int, int, int> CpuFixturePages() => FixturePagesFor(Plan.Cpu);
    public static TheoryData<string, Plan, int, int, int> SquareFixturePages() => FixturePagesFor(Plan.Square);
    public static TheoryData<string, Plan, int, int, int> GpuFixturePages() => FixturePagesFor(Plan.Gpu);

    internal static void AssertFixtureMatchesReference(SharedFixture fixtureHost, string fixture, Plan plan, int width, int height, int bands)
    {
        var id = FixtureModel(fixture);
        var upscaler = fixtureHost.GetUpscaler(id, plan, fixture);
        var source = Page(width, height, bands);
        var catalog = new UpscaleModelCatalog();
        var info = catalog.Get(id);
        var path = Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, fixture);
        var luma = source.Bands == 1;
        var page = upscaler.Run(source, info, threads: 3, luma, CancellationToken.None);
        var expected = Reference(info, plan, source, path);
        Assert.Equal((source.Width * 2, source.Height * 2, luma ? 1 : 3), (page.Width, page.Height, page.Bands));
        if (!expected.AsSpan().SequenceEqual(page.Pixels))
        {
            var first = expected.AsSpan().CommonPrefixLength(page.Pixels);
            Assert.Fail($"{plan} plan differs from the reference at byte {first} of a {source.Width}x{source.Height} page.");
        }
    }

    [Theory]
    [MemberData(nameof(CpuFixturePages))]
    public void A_fixture_model_matches_the_reference_on_cpu_plan(string fixture, Plan plan, int width, int height, int bands) =>
        AssertFixtureMatchesReference(shared, fixture, plan, width, height, bands);

    public static TheoryData<string, Plan, int, int, int> BundledPages()
    {
        var data = new TheoryData<string, Plan, int, int, int>();
        foreach (var id in new[] { UpscaleModelId.Maki2x.Value })
        foreach (var plan in Enum.GetValues<Plan>())
        foreach (var (width, height) in new[] { (255, 257), (300, 513) })
        foreach (var bands in new[] { 3, 1 })
        {
            data.Add(id, plan, width, height, bands);
        }

        return data;
    }

    internal static void AssertBundledMatchesReference(SharedFixture fixtureHost, string model, Plan plan, int width, int height, int bands)
    {
        var id = UpscaleModelId.Parse(model);
        var upscaler = fixtureHost.GetUpscaler(id, plan, fixture: null);
        var source = Page(width, height, bands);
        var catalog = new UpscaleModelCatalog();
        var info = catalog.Get(id);
        var bundledDir = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder);
        var path = Path.Combine(bundledDir, info.FileName);
        var luma = source.Bands == 1;
        var page = upscaler.Run(source, info, threads: 3, luma, CancellationToken.None);
        var expected = Reference(info, plan, source, path);
        Assert.Equal((source.Width * 2, source.Height * 2, luma ? 1 : 3), (page.Width, page.Height, page.Bands));
        if (!expected.AsSpan().SequenceEqual(page.Pixels))
        {
            var first = expected.AsSpan().CommonPrefixLength(page.Pixels);
            Assert.Fail($"{plan} plan differs from the reference at byte {first} of a {source.Width}x{source.Height} page.");
        }
    }

    public static TheoryData<string?, string, int, Plan> SnapCasesFor(Plan plan)
    {
        var data = new TheoryData<string?, string, int, Plan>();
        foreach (var (fixture, model) in new (string?, string)[]
                 {
                     ("identity-2x-crop12.onnx", "maki-2x"), ("identity-4x.onnx", "realesrgan-av3"), (null, "maki-2x"),
                 })
        foreach (var bands in new[] { 3, 1 })
        {
            data.Add(fixture, model, bands, plan);
        }

        return data;
    }

    internal static void AssertSnapMatchesReference(SharedFixture fixtureHost, string? fixture, string model, int bands, Plan plan)
    {
        var id = UpscaleModelId.Parse(model);
        var catalog = new UpscaleModelCatalog();
        var info = catalog.Get(id);
        var source = Panel(border: 255, bands);
        var upscaler = fixtureHost.GetUpscaler(id, plan, fixture);
        var path = fixture is null
            ? Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, info.FileName)
            : Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, fixture);
        var skipped = 0;
        upscaler.TileSkipped = _ => Interlocked.Increment(ref skipped);
        try
        {
            upscaler.SkipSnappedTiles = false;
            var before = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);
            var skippedBefore = skipped;
            skipped = 0;
            upscaler.SkipSnappedTiles = true;
            var after = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);

            Assert.Equal(before.Pixels, after.Pixels);
            Assert.Equal(Reference(info, plan, source, path), after.Pixels);
            // No 256 px tile of this page lies wholly inside the border or the panel.
            Assert.True(plan == Plan.Gpu ? skipped == skippedBefore : skipped > skippedBefore,
                $"{skipped} tiles skipped with the snap check, {skippedBefore} without.");
        }
        finally
        {
            upscaler.TileSkipped = null;
            upscaler.SkipSnappedTiles = true;
        }
    }

    [Fact]
    public void A_gpu_page_of_another_shape_is_compiled_for_that_shape_in_the_worker()
    {
        using var upscaler = NewUpscaler(UpscaleModelId.Maki2x, Plan.Gpu, "identity-2x-crop12.onnx");
        var shapes = new List<(int, int)?>();

        foreach (var (width, height) in new[] { (300, 513), (784, 1145), (784, 1145), (300, 513) })
        {
            AssertMatchesReference(upscaler, UpscaleModelId.Maki2x, Plan.Gpu, Page(width, height, 3),
                ModelPath(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx"));
            shapes.Add(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OpenVinoGpu)!.CompiledShape);
        }

        Assert.Equal([(192, 224), (224, 256), (224, 256), (192, 224)], shapes);
        Assert.Equal(3, upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OpenVinoGpu)!.Compiles);
        Assert.Equal(1, _worker!.Starts);
    }

    public static TheoryData<string, int, int, int> OpenVinoGpuPlanPages()
    {
        var data = new TheoryData<string, int, int, int>();
        foreach (var id in new[] { UpscaleModelId.Maki2x.Value })
        foreach (var (width, height) in new[] { (1, 1), (255, 257), (300, 513), (784, 1145) })
        foreach (var bands in new[] { 3, 1 })
        {
            data.Add(id, width, height, bands);
        }

        return data;
    }

    [OpenVinoTheory]
    [MemberData(nameof(OpenVinoGpuPlanPages))]
    public void The_gpu_plan_through_the_worker_on_openvino_cpu_is_within_a_level_of_the_reference(
        string model, int width, int height, int bands)
    {
        var id = UpscaleModelId.Parse(model);
        var info = _catalog.Get(id);
        using var upscaler = NewUpscaler(id, Plan.Gpu, fixture: null, backend: UpscaleOptions.OpenVinoEngine);
        var source = Page(width, height, bands);

        var page = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);

        var expected = Reference(info, Plan.Gpu, source, ModelPath(id, fixture: null));
        var max = expected.Zip(page.Pixels, (a, b) => Math.Abs(a - b)).DefaultIfEmpty().Max();
        Assert.True(max <= 1, $"{max} levels from the reference on a {width}x{height} page.");
    }

    [Fact]
    public void A_cpu_page_that_allows_fewer_tiles_at_once_caps_its_workers_through_a_widen()
    {
        CappedModel? capped = null;
        using var upscaler = NewUpscaler(UpscaleModelId.Maki2x, Plan.Cpu, "identity-2x-crop12.onnx");
        upscaler.ChooseEngine = _ => EngineChoice.OnnxRuntime;
        upscaler.LoadEngine = (model, _, path) => capped = new CappedModel(OnnxTileModel.Load(path, model.InputName), concurrency: 3);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = Page(900, 1300, 3);
        var workers = 0;
        upscaler.WorkerStarted = _ => Interlocked.Increment(ref workers);

        var full = upscaler.Run(source, info, threads: 8, luma: false, CancellationToken.None);
        Assert.Equal((8, 3, 0), (capped!.Requested, workers, capped.LiveAtDispose));

        workers = 0;
        var beforeWiden = -1;
        using var widen = new CancellationTokenSource();
        upscaler.TileCompleted = _ =>
        {
            if (!widen.IsCancellationRequested)
            {
                beforeWiden = Volatile.Read(ref workers);
                widen.Cancel();
            }
        };
        var widened = upscaler.Run(source, info, threads: 4, luma: false, CancellationToken.None,
            new UpscaleRun { Narrow = true, Widen = widen.Token });

        Assert.InRange(beforeWiden, 1, 2);
        Assert.Equal((4, 3, 0), (capped.Requested, workers, capped.LiveAtDispose));
        Assert.Equal(full.Pixels, widened.Pixels);
        Assert.Equal(Reference(info, Plan.Cpu, source, ModelPath(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx")), full.Pixels);
    }

    [Fact]
    public void A_model_on_two_engines_is_released_on_both_and_reloaded_when_its_choice_changes()
    {
        var id = UpscaleModelId.Maki2x;
        var info = _catalog.Get(id);
        var source = Page(300, 513, 3);
        var choice = EngineChoice.OnnxRuntime;
        var loaded = new List<TrackedModel>();
        using var upscaler = NewUpscaler(id, Plan.Cpu, "identity-2x-crop12.onnx");
        upscaler.ChooseEngine = _ => choice;
        upscaler.LoadEngine = (model, picked, path) =>
        {
            var inner = OnnxTileModel.Load(path, model.InputName);
            var tracked = new TrackedModel(
                picked.Kind == UpscaleEngineKind.OpenVinoGpu ? new GpuLikeModel(inner, picked.InFlight, new GpuProbe()) : inner);
            lock (loaded)
            {
                loaded.Add(tracked);
            }

            return tracked;
        };

        upscaler.Run(source, info, threads: 3, luma: false, CancellationToken.None);
        choice = GpuChoice;
        upscaler.Run(source, info, threads: 3, luma: false, CancellationToken.None);
        Assert.Equal([false, false], loaded.Select(m => m.Disposed));

        choice = GpuChoice with { InFlight = 1 };
        upscaler.Run(source, info, threads: 3, luma: false, CancellationToken.None);
        Assert.Equal([false, true, false], loaded.Select(m => m.Disposed));

        var disposedDuringRun = true;
        upscaler.TileCompleted = _ =>
        {
            if (upscaler.IsLoaded(id))
            {
                upscaler.ReleaseModel(id);
                disposedDuringRun = loaded[2].Disposed;
            }
        };
        upscaler.Run(source, info, threads: 3, luma: false, CancellationToken.None);

        Assert.False(disposedDuringRun);
        Assert.False(upscaler.IsLoaded(id));
        Assert.All(loaded, m => Assert.True(m.Disposed));
    }

    [Fact]
    public void Maki_2x_still_infers_a_mid_grey_border_it_does_not_keep_flat()
    {
        var source = Panel(border: 200, bands: 3);
        var skippedBy = new Dictionary<UpscaleModelId, int>();
        foreach (var id in new[] { UpscaleModelId.SpanS, UpscaleModelId.Maki2x })
        {
            using var upscaler = NewUpscaler(id, Plan.Cpu, "identity-2x-crop12.onnx");
            var skipped = 0;
            upscaler.TileSkipped = _ => Interlocked.Increment(ref skipped);
            var page = upscaler.Run(source, _catalog.Get(id), threads: 3, luma: false, CancellationToken.None);
            skippedBy[id] = skipped;
            Assert.Equal(Reference(_catalog.Get(id), Plan.Cpu, source, ModelPath(id, "identity-2x-crop12.onnx")), page.Pixels);
        }

        // Only the tiles inside the black panel are left for Maki 2x; SPAN-S also fills the grey border.
        Assert.True(skippedBy[UpscaleModelId.Maki2x] < skippedBy[UpscaleModelId.SpanS]);
        Assert.True(skippedBy[UpscaleModelId.Maki2x] > 0);
    }

    private OnnxPageUpscaler NewUpscaler(UpscaleModelId id, Plan plan, string? fixture, string backend = UpscaleOptions.OnnxRuntimeEngine)
    {
        var info = _catalog.Get(id);
        string? bundled = null;
        if (fixture is null)
        {
            bundled = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder);
        }
        else
        {
            var models = Path.Combine(_configDir, "models", "upscale");
            Directory.CreateDirectory(models);
            File.Copy(Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, fixture),
                Path.Combine(models, info.FileName), overwrite: true);
        }

        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(_configDir), _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance, bundled);
        var upscaler = new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance);
        switch (plan)
        {
            case Plan.Square:
                upscaler.ChooseEngine = _ => EngineChoice.OnnxRuntime with { SquareContext = true };
                break;
            case Plan.Gpu:
                var worker = Worker(backend);
                upscaler.ChooseEngine = _ => GpuChoice;
                upscaler.LoadEngine = (model, _, path) => new GpuWorkerTileModel(worker, model, path);
                break;
        }

        return upscaler;
    }

    private static UpscaleModelId FixtureModel(string fixture) =>
        fixture.Contains("crop12", StringComparison.Ordinal) ? UpscaleModelId.Maki2x
        : fixture.Contains("crop8-x", StringComparison.Ordinal) ? UpscaleModelId.ArtScanN2
        : fixture.Contains("4x", StringComparison.Ordinal) ? UpscaleModelId.RealEsrganAv3
        : UpscaleModelId.SpanS;

    private string ModelPath(UpscaleModelId id, string? fixture) =>
        fixture is null
            ? Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, _catalog.Get(id).FileName)
            : Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, fixture);

    private void AssertMatchesReference(OnnxPageUpscaler upscaler, UpscaleModelId id, Plan plan, Raster source, string path)
    {
        var info = _catalog.Get(id);
        var luma = source.Bands == 1;
        var page = upscaler.Run(source, info, threads: 3, luma, CancellationToken.None);
        var expected = Reference(info, plan, source, path);
        Assert.Equal((source.Width * 2, source.Height * 2, luma ? 1 : 3), (page.Width, page.Height, page.Bands));
        if (!expected.AsSpan().SequenceEqual(page.Pixels))
        {
            var first = expected.AsSpan().CommonPrefixLength(page.Pixels);
            Assert.Fail($"{plan} plan differs from the reference at byte {first} of a {source.Width}x{source.Height} page.");
        }
    }

    private static readonly ConcurrentDictionary<string, ConcurrentBag<InferenceSession>> ReferenceSessionPools = new(StringComparer.OrdinalIgnoreCase);

    private static InferenceSession RentReferenceSession(string modelPath)
    {
        var pool = ReferenceSessionPools.GetOrAdd(modelPath, static _ => []);
        if (pool.TryTake(out var session))
        {
            return session;
        }

        using var options = OnnxMemoryOptions.Create(intraOpThreads: 2, fixedShapes: true);
        return new InferenceSession(modelPath, options);
    }

    private static void ReturnReferenceSession(string modelPath, InferenceSession session)
    {
        ReferenceSessionPools.GetOrAdd(modelPath, static _ => []).Add(session);
    }

    /// <summary>Plan, infer each tile alone, stitch, then snap: what every engine path must produce.</summary>
    internal static byte[] Reference(UpscaleModelInfo info, Plan plan, Raster source, string modelPath)
    {
        var session = RentReferenceSession(modelPath);
        try
        {
            var crop = session.ModelMetadata.CustomMetadataMap.TryGetValue(OnnxPageUpscaler.ContextCropKey, out var text)
                ? int.Parse(text, CultureInfo.InvariantCulture)
                : 0;
            var halfInput = session.InputMetadata[info.InputName].ElementDataType == TensorElementType.Float16;
            var output = session.OutputNames[0];
            var scale = info.OutputScale;
            var bands = source.Bands == 1 ? 1 : 3;
            var width = source.Width * scale;
            var page = new OnnxPageUpscaler.StitchedPage(new byte[width * source.Height * scale * bands], width, source.Height * scale, bands);
            // A lattice model has one plan on every engine: 216 px interiors on the 24 px lattice, a 32 px pad, 280 px contexts.
            var tiles = info.Lattice > 0
                ? UpscaleTiling.PlanLattice(source.Width, source.Height, 24, 216, 32, 280)
                : UpscaleTiling.Plan(source.Width, source.Height, multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4,
                    tile: plan == Plan.Gpu ? UpscaleTiling.GpuTileSize : UpscaleTiling.TileSize, square: plan == Plan.Square);
            using var runOptions = new RunOptions();
            foreach (var tile in tiles)
            {
                var w = tile.ContextWidth;
                var h = tile.ContextHeight;
                var input = new float[3 * w * h];
                for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var p = tile.SourceY(y, source.Height) * source.Stride + tile.SourceX(x, source.Width) * source.Bands;
                    for (var c = 0; c < 3; c++)
                    {
                        input[c * w * h + y * w + x] = source.Pixels[p + (source.Bands == 1 ? 0 : c)] / 255f;
                    }
                }

                var resultWidth = (w - 2 * crop) * info.ModelScale;
                var resultHeight = (h - 2 * crop) * info.ModelScale;
                var plane = resultWidth * resultHeight;
                var tileKey = $"{modelPath}|{w}x{h}|{Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(input.AsSpan())))}";
                if (!ReferenceTileCache.TryGetValue(tileKey, out var rgb))
                {
                    using var tensor = halfInput
                        ? OrtValue.CreateTensorValueFromMemory(
                            MemoryMarshal.Cast<Half, Float16>(input.Select(v => (Half)v).ToArray()).ToArray(), [1, 3, h, w])
                        : OrtValue.CreateTensorValueFromMemory(input, [1, 3, h, w]);
                    using var results = session.Run(runOptions, [info.InputName], [tensor], [output]);
                    var values = results[0].GetTensorTypeAndShape().ElementDataType == TensorElementType.Float16
                        ? MemoryMarshal.Cast<Float16, Half>(results[0].GetTensorDataAsSpan<Float16>()).ToArray().Select(v => (float)v).ToArray()
                        : results[0].GetTensorDataAsSpan<float>().ToArray();
                    rgb = new byte[plane * 3];
                    for (var i = 0; i < plane; i++)
                    {
                        (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) = (ToByte(values[i]), ToByte(values[plane + i]), ToByte(values[2 * plane + i]));
                    }

                    ReferenceTileCache.TryAdd(tileKey, rgb);
                }

                if (info.ModelScale != scale)
                {
                    Assert.Equal(scale * 2, info.ModelScale);
                    var halved = new byte[Lanczos3.HalfLength(resultWidth) * Lanczos3.HalfLength(resultHeight) * 3];
                    (resultWidth, _) = Lanczos3.DownscaleHalfRgb(rgb, resultWidth, resultHeight, halved);
                    rgb = halved;
                }

                var offset = (tile.Pad - crop) * scale;
                for (var y = 0; y < tile.Height * scale; y++)
                {
                    var row = page.Row(tile.Y * scale + y);
                    for (var x = 0; x < tile.Width * scale; x++)
                    {
                        var s = ((offset + y) * resultWidth + offset + x) * 3;
                        var (r, g, b) = (rgb[s], rgb[s + 1], rgb[s + 2]);
                        var o = (tile.X * scale + x) * bands;
                        if (bands == 1)
                        {
                            row[o] = (byte)UpscalePixels.Luma(r, g, b);
                        }
                        else
                        {
                            (row[o], row[o + 1], row[o + 2]) = (r, g, b);
                        }
                    }
                }

                OnnxPageUpscaler.SnapFlat(source, info, tile, scale, page, bands);
            }

            return page.Pixels;
        }
        finally
        {
            ReturnReferenceSession(modelPath, session);
        }
    }

    private static readonly ConcurrentDictionary<string, byte[]> ReferenceTileCache = new(StringComparer.Ordinal);

    private static byte ToByte(float value) =>
        value > 0f ? value < 1f ? (byte)(value * 255f + 0.5f) : (byte)255 : (byte)0;

    /// <summary>A white page edge, flat runs, a black block and a dense patch, so plans meet flat, snapped and inferred tiles.</summary>
    internal static Raster Page(int width, int height, int bands)
    {
        var page = NewRaster(width, height, bands);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            byte v = x < width / 5 ? (byte)255
                : y > height * 2 / 3 && x > width / 2 ? (byte)0
                : (byte)((x * 7 + y * 13 + (x * y) % 17) % 256);
            if (bands == 1)
            {
                page.Pixels[y * page.Stride + x] = v;
            }
            else
            {
                page[x, y] = new Rgba(v, (byte)((v + x) % 256), (byte)((v + 2 * y) % 256));
            }
        }

        return page;
    }

    /// <summary>
    /// A 600 x 500 page: a border of one grey wider than a tile, a black panel from x 176 and y 176 to 430,
    /// and a white line at x 350 inside it. The border tiles next to the panel and the panel tiles next to
    /// the line see the edge only in their context, so their interiors are what <c>SnapFlat</c> would set.
    /// </summary>
    private static Raster Panel(byte border, int bands)
    {
        var page = NewRaster(600, 500, bands);
        for (var y = 0; y < 500; y++)
        for (var x = 0; x < 600; x++)
        {
            var inPanel = x is >= 176 and < 430 && y is >= 176 and < 430;
            var v = !inPanel ? border : x == 350 ? (byte)255 : (byte)0;
            if (bands == 1)
            {
                page.Pixels[y * page.Stride + x] = v;
            }
            else
            {
                page[x, y] = new Rgba(v, v, v);
            }
        }

        return page;
    }

    /// <summary>A one-band raster comes only from decoding a grey file; the internal factory builds one directly.</summary>
    private static Raster NewRaster(int width, int height, int bands) =>
        bands == 3
            ? new Raster(width, height, bands: 3)
            : (Raster)typeof(Raster).GetMethod("Wrap", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [width, height, 1, new byte[width * height]])!;

    private sealed class GpuProbe
    {
        private readonly ManualResetEventSlim _paired = new();
        private int _inFlight;
        private int _most;

        public List<(int Width, int Height)> Shapes { get; } = [];

        public int MostInFlight => _most;

        /// <summary>The first tile on the device waits for a second, so two in flight never depends on timing.</summary>
        public bool HoldForPair { get; init; }

        public void Enter(CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = _most) && Interlocked.CompareExchange(ref _most, now, seen) != seen)
            {
            }

            if (now >= 2)
            {
                _paired.Set();
            }
            else if (HoldForPair)
            {
                _paired.Wait(TimeSpan.FromSeconds(10), ct);
            }
        }

        public void Leave() => Interlocked.Decrement(ref _inFlight);
    }

    /// <summary>ONNX Runtime underneath, the GPU engine's page and runner shape on top: one gate of InFlight slots.</summary>
    private sealed class GpuLikeModel(OnnxTileModel inner, int inFlight, GpuProbe probe) : TileModel
    {
        public override UpscaleEngineKind Kind => UpscaleEngineKind.OpenVinoGpu;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;

        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers)
        {
            lock (probe)
            {
                probe.Shapes.Add((contextWidth, contextHeight));
            }

            return new GatedPage(inner.Prepare(contextWidth, contextHeight, modelScale, workers), inFlight, probe);
        }

        public override void Dispose() => inner.Dispose();
    }

    private sealed class GatedPage(TilePage inner, int inFlight, GpuProbe probe) : TilePage
    {
        private readonly SemaphoreSlim _gate = new(inFlight);

        public override int Concurrency => inFlight;

        public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
            new GatedRunner(inner.CreateRunner(buffers, stop), _gate, probe);

        public override void Dispose()
        {
            inner.Dispose();
            _gate.Dispose();
        }
    }

    private sealed class GatedRunner(TileRunner inner, SemaphoreSlim gate, GpuProbe probe) : TileRunner
    {
        public override void Run(CancellationToken ct)
        {
            gate.Wait(ct);
            try
            {
                probe.Enter(ct);
                inner.Run(ct);
            }
            finally
            {
                probe.Leave();
                gate.Release();
            }
        }

        public override void Dispose() => inner.Dispose();
    }

    /// <summary>ONNX Runtime on a page that allows fewer tiles at once than it was asked for, counting live runners.</summary>
    private sealed class CappedModel(OnnxTileModel inner, int concurrency) : TileModel
    {
        private int _live;

        public int Requested { get; private set; }

        public int LiveAtDispose { get; private set; } = -1;

        public override UpscaleEngineKind Kind => UpscaleEngineKind.OnnxCpu;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;

        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers)
        {
            Requested = workers;
            return new Page(this, inner.Prepare(contextWidth, contextHeight, modelScale, workers), Math.Min(workers, concurrency));
        }

        public override void Dispose() => inner.Dispose();

        private sealed class Page(CappedModel owner, TilePage page, int concurrency) : TilePage
        {
            public override int Concurrency => concurrency;

            public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop)
            {
                Interlocked.Increment(ref owner._live);
                return new Runner(owner, page.CreateRunner(buffers, stop));
            }

            public override void Dispose()
            {
                owner.LiveAtDispose = Volatile.Read(ref owner._live);
                page.Dispose();
            }
        }

        private sealed class Runner(CappedModel owner, TileRunner runner) : TileRunner
        {
            public override void Run(CancellationToken ct) => runner.Run(ct);

            public override void Dispose()
            {
                runner.Dispose();
                Interlocked.Decrement(ref owner._live);
            }
        }
    }

    private sealed class TrackedModel(TileModel inner) : TileModel
    {
        public bool Disposed { get; private set; }

        public override UpscaleEngineKind Kind => inner.Kind;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;

        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers) =>
            inner.Prepare(contextWidth, contextHeight, modelScale, workers);

        public override void Dispose()
        {
            Disposed = true;
            inner.Dispose();
        }
    }
}

public sealed class TileConformanceSquareTests(TileConformanceTests.SharedFixture shared)
    : IClassFixture<TileConformanceTests.SharedFixture>
{
    public static TheoryData<string, TileConformanceTests.Plan, int, int, int> Cases() =>
        TileConformanceTests.SquareFixturePages();

    public static TheoryData<string?, string, int, TileConformanceTests.Plan> SnapCases() =>
        TileConformanceTests.SnapCasesFor(TileConformanceTests.Plan.Square);

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_fixture_model_matches_the_reference_on_square_plan(string fixture, TileConformanceTests.Plan plan, int width, int height, int bands) =>
        TileConformanceTests.AssertFixtureMatchesReference(shared, fixture, plan, width, height, bands);

    [Theory]
    [MemberData(nameof(SnapCases))]
    public void Tiles_snap_would_overwrite_are_filled_on_square_plan(string? fixture, string model, int bands, TileConformanceTests.Plan plan) =>
        TileConformanceTests.AssertSnapMatchesReference(shared, fixture, model, bands, plan);
}

public sealed class TileConformanceGpuTests(TileConformanceTests.SharedFixture shared)
    : IClassFixture<TileConformanceTests.SharedFixture>
{
    public static TheoryData<string, TileConformanceTests.Plan, int, int, int> Cases() =>
        TileConformanceTests.GpuFixturePages();

    public static TheoryData<string?, string, int, TileConformanceTests.Plan> SnapCases() =>
        TileConformanceTests.SnapCasesFor(TileConformanceTests.Plan.Gpu);

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_fixture_model_matches_the_reference_on_gpu_plan(string fixture, TileConformanceTests.Plan plan, int width, int height, int bands) =>
        TileConformanceTests.AssertFixtureMatchesReference(shared, fixture, plan, width, height, bands);

    [Theory]
    [MemberData(nameof(SnapCases))]
    public void Tiles_snap_would_overwrite_are_filled_on_gpu_plan(string? fixture, string model, int bands, TileConformanceTests.Plan plan) =>
        TileConformanceTests.AssertSnapMatchesReference(shared, fixture, model, bands, plan);
}

public sealed class TileConformanceBundledTests(TileConformanceTests.SharedFixture shared)
    : IClassFixture<TileConformanceTests.SharedFixture>
{
    public static TheoryData<string, TileConformanceTests.Plan, int, int, int> BundledCases() =>
        TileConformanceTests.BundledPages();

    public static TheoryData<string?, string, int, TileConformanceTests.Plan> CpuSnapCases() =>
        TileConformanceTests.SnapCasesFor(TileConformanceTests.Plan.Cpu);

    [Theory]
    [MemberData(nameof(BundledCases))]
    public void A_bundled_model_matches_the_reference_on_every_plan(string model, TileConformanceTests.Plan plan, int width, int height, int bands) =>
        TileConformanceTests.AssertBundledMatchesReference(shared, model, plan, width, height, bands);

    [Theory]
    [MemberData(nameof(CpuSnapCases))]
    public void Tiles_snap_would_overwrite_are_filled_on_cpu_plan(string? fixture, string model, int bands, TileConformanceTests.Plan plan) =>
        TileConformanceTests.AssertSnapMatchesReference(shared, fixture, model, bands, plan);
}
