using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// Which engine a model lands on, and OpenVINO's CPU engine against ONNX Runtime. Tests marked
/// <see cref="OpenVinoFactAttribute"/> need the libraries in the test output (<c>distribution/openvino/fetch.ps1</c>
/// or <c>fetch.sh</c>, then build) and skip without them, unless <c>MAKI_REQUIRE_OPENVINO=1</c>.
/// </summary>
public class OpenVinoTests(ITestOutputHelper output) : IDisposable
{
    private static readonly string LibraryFolder = Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static CpuTopology.Snapshot WholeMachine() => new(4, true, "the whole machine");

    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "maki-openvino-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingThreads, "2");
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly ListLogger<UpscaleEngines> _engineLog = new();
    private readonly List<(OnnxPageUpscaler Upscaler, OpenVinoRuntime Runtime)> _made = [];

    public void Dispose()
    {
        foreach (var (upscaler, runtime) in _made)
        {
            upscaler.Dispose();
            runtime.Dispose();
        }

        UpscaleTestKit.TryDelete(_configDir);
    }

    private (OnnxPageUpscaler Upscaler, OpenVinoRuntime Runtime) New(
        UpscaleModelId id, string? fixture, string? engine = "openvino", string? folder = null,
        Func<CpuTopology.Snapshot>? topology = null)
    {
        string? bundled = null;
        if (fixture is null)
        {
            bundled = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder);
        }
        else
        {
            var models = Path.Combine(_configDir, "models", "upscale");
            Directory.CreateDirectory(models);
            File.Copy(Fixture(fixture), Path.Combine(models, _catalog.Get(id).FileName), overwrite: true);
        }

        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), new AppPaths(_configDir), _settings, _catalog,
            NullLogger<UpscaleModelStore>.Instance, bundled);
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, folder ?? LibraryFolder);
        var upscaler = new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance,
            new UpscaleEngines(runtime, _engineLog, engine, topology));
        _made.Add((upscaler, runtime));
        return (upscaler, runtime);
    }

    private static string Fixture(string name) => Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, name);

    private static string Bundled(UpscaleModelInfo info) =>
        Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, info.FileName);

    private static Raster Pattern(int width, int height, bool grey = false)
    {
        var image = new Raster(width, height, bands: 3);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var v = (byte)((x * 7 + y * 13 + (x * y) % 17) % 256);
            image[x, y] = grey ? new Rgba(v, v, v) : new Rgba(v, (byte)(x % 256), (byte)((y * 3) % 256));
        }

        return image;
    }

    private static void AssertNearest2x(Raster source, OnnxPageUpscaler.StitchedPage page)
    {
        Assert.Equal((source.Width * 2, source.Height * 2), (page.Width, page.Height));
        for (var y = 0; y < page.Height; y++)
        for (var x = 0; x < page.Width; x++)
        {
            var expected = source[x / 2, y / 2];
            for (var c = 0; c < page.Bands; c++)
            {
                var want = c == 0 ? expected.R : c == 1 ? expected.G : expected.B;
                if (page.Pixels[(y * page.Width + x) * page.Bands + c] != want)
                {
                    Assert.Fail($"Pixel ({x}, {y}) channel {c} is {page.Pixels[(y * page.Width + x) * page.Bands + c]}, expected {want}.");
                }
            }
        }
    }

    private static (int Max, int Over1) Difference(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        int max = 0, over = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            var d = Math.Abs(expected[i] - actual[i]);
            max = Math.Max(max, d);
            over += d > 1 ? 1 : 0;
        }

        return (max, over);
    }

    private OpenVinoTileModel Loaded(OnnxPageUpscaler upscaler, UpscaleModelId id) =>
        Assert.IsType<OpenVinoTileModel>(upscaler.LoadedModelOf(id, UpscaleEngineKind.OpenVinoCpu));

    /// <summary>A folder with an empty file named as the C library: enough for Choose, which loads nothing.</summary>
    private string FakeLibraryFolder()
    {
        var folder = Path.Combine(_configDir, "fake-openvino");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, OpenVinoNative.FileName), "");
        return folder;
    }

    /// <summary>One identity tile straight through a runner: the output is the context less the crop, at 2x nearest.</summary>
    private static void AssertIdentityTile(OpenVinoTileModel model, TileRunner runner, PinnedTileBuffers buffers)
    {
        var input = Assert.IsType<float[]>(buffers.FloatInput);
        var output = Assert.IsType<float[]>(buffers.FloatOutput);
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = i % 251 / 255f;
        }

        runner.Run(CancellationToken.None);

        var crop = model.ContextCrop;
        for (var c = 0; c < 3; c++)
        for (var y = 0; y < buffers.ResultHeight; y++)
        for (var x = 0; x < buffers.ResultWidth; x++)
        {
            var want = input[(c * buffers.ContextHeight + y / 2 + crop) * buffers.ContextWidth + x / 2 + crop];
            var got = output[(c * buffers.ResultHeight + y) * buffers.ResultWidth + x];
            if (Math.Abs(want - got) > 1e-6f)
            {
                Assert.Fail($"Output ({x}, {y}) channel {c} is {got}, expected {want}.");
            }
        }
    }

    [Theory]
    [InlineData("identity-2x.onnx", null)]
    [InlineData("identity-2x-crop12.onnx", "12")]
    [InlineData("identity-2x-crop16.onnx", "16")]
    public void The_metadata_reader_agrees_with_onnx_runtime(string fixture, string? crop)
    {
        using var session = new Microsoft.ML.OnnxRuntime.InferenceSession(Fixture(fixture));

        var read = OnnxModelMetadata.Read(Fixture(fixture));

        Assert.Equal(session.ModelMetadata.CustomMetadataMap.OrderBy(p => p.Key), read.OrderBy(p => p.Key));
        Assert.Equal(crop, read.GetValueOrDefault(OnnxPageUpscaler.ContextCropKey));
    }

    [Theory]
    [InlineData("maki-2x")]
    public void The_bundled_models_crop_reads_without_onnx_runtime(string model)
    {
        var read = OnnxModelMetadata.Read(Bundled(_catalog.Get(UpscaleModelId.Parse(model))));

        Assert.Equal("12", read[OnnxPageUpscaler.ContextCropKey]);
    }

    [Fact]
    public void Openvino_streams_cost_more_than_onnx_runtime_workers()
    {
        var tile = UpscaleTiling.Plan(96, 96, multiple: 4, square: true).Single();
        var maki = _catalog.Get(UpscaleModelId.Maki2x);

        Assert.Equal((20, 18), (OnnxPageUpscaler.MaxWorkers(tile, maki), OnnxPageUpscaler.MaxWorkers(tile, maki, openVino: true)));
    }

    [Theory]
    [InlineData("maki-2x", 32, 14, 7, 14)]
    [InlineData("maki-2x", 4, 14, 4, 4)]
    [InlineData("maki-2x", 32, 2, 2, 2)]
    [InlineData("maki-2x", 32, 32, 9, 18)]
    [InlineData("maki-2x", 12, 12, 6, 12)]
    [InlineData("maki-2x", 9, 9, 3, 9)]
    [InlineData("maki-2x", 7, 7, 7, 7)]
    public void Streams_are_decoupled_from_inference_threads_and_bounded_by_budget(string model, int threads, int cores, int streams, int inferenceThreads)
    {
        var choice = UpscaleEngines.OpenVinoCpu(_catalog.Get(UpscaleModelId.Parse(model)), threads, cores, pinned: true);

        Assert.Equal((UpscaleEngineKind.OpenVinoCpu, UpscaleTiling.TileSize, true, streams, inferenceThreads, true),
            (choice.Kind, choice.TileSize, choice.SquareContext, choice.Streams, choice.InferenceThreads, choice.Pinned));
    }

    [Fact]
    public void Cache_dir_is_versioned_per_prefix_respects_prune_grace_and_enforces_lru_cap()
    {
        var cacheRoot = Path.Combine(_configDir, "cache", "openvino");

        var cpuV1 = OpenVinoRuntime.PrepareCacheDir(cacheRoot, "cpu", "ov-v1", pruneMinAge: TimeSpan.Zero);
        var gpuV1 = OpenVinoRuntime.PrepareCacheDir(cacheRoot, "gpu", "ov-v1|driver-1", pruneMinAge: TimeSpan.Zero);
        Assert.NotNull(cpuV1);
        Assert.NotNull(gpuV1);
        Assert.True(Directory.Exists(cpuV1));
        Assert.True(Directory.Exists(gpuV1));

        // Same key reuses the same folder.
        Assert.Equal(cpuV1, OpenVinoRuntime.PrepareCacheDir(cacheRoot, "cpu", "ov-v1", pruneMinAge: TimeSpan.Zero));

        // Default prune grace keeps recently modified sibling folders alive during concurrent runtime switches.
        var cpuRecent = OpenVinoRuntime.PrepareCacheDir(cacheRoot, "cpu", "ov-v2");
        Assert.NotNull(cpuRecent);
        Assert.True(Directory.Exists(cpuV1));
        Assert.True(Directory.Exists(cpuRecent));

        // Once older than the prune grace (here TimeSpan.Zero), stale cpu-* siblings are removed while gpu-* stays.
        var cpuV3 = OpenVinoRuntime.PrepareCacheDir(cacheRoot, "cpu", "ov-v3", pruneMinAge: TimeSpan.Zero);
        Assert.NotNull(cpuV3);
        Assert.False(Directory.Exists(cpuV1));
        Assert.False(Directory.Exists(cpuRecent));
        Assert.True(Directory.Exists(cpuV3));
        Assert.True(Directory.Exists(gpuV1));

        // LRU cap evicts the oldest cached blobs while keeping the newest ones.
        var f1 = Path.Combine(gpuV1, "a.blob");
        var f2 = Path.Combine(gpuV1, "b.blob");
        var f3 = Path.Combine(gpuV1, "c.blob");
        File.WriteAllBytes(f1, new byte[64]);
        File.WriteAllBytes(f2, new byte[64]);
        File.WriteAllBytes(f3, new byte[64]);
        File.SetLastWriteTimeUtc(f1, DateTime.UtcNow.AddHours(-3));
        File.SetLastWriteTimeUtc(f2, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(f3, DateTime.UtcNow.AddHours(-1));

        _ = OpenVinoRuntime.PrepareCacheDir(cacheRoot, "gpu", "ov-v1|driver-1", pruneMinAge: TimeSpan.Zero, maxFiles: 2, maxBytes: 1024, activeFileGrace: TimeSpan.Zero);
        Assert.False(File.Exists(f1));
        Assert.True(File.Exists(f2));
        Assert.True(File.Exists(f3));

        // New GPU driver key prunes only the old gpu-* folder.
        var gpuV2 = OpenVinoRuntime.PrepareCacheDir(cacheRoot, "gpu", "ov-v1|driver-2", pruneMinAge: TimeSpan.Zero);
        Assert.NotNull(gpuV2);
        Assert.False(Directory.Exists(gpuV1));
        Assert.True(Directory.Exists(gpuV2));
        Assert.True(Directory.Exists(cpuV3));
    }

    [Fact]
    public void Upgrading_cpu_config_version_resets_cpu_probes_and_calibration_while_keeping_gpu_state()
    {
        var path = Path.Combine(_configDir, UpscaleEngineState.FileName);
        Directory.CreateDirectory(_configDir);
        // Simulate a v1 state file written before CpuConfigVersion=2 (no cpuConfigVersion field -> 0).
        const string legacyJson = """
        {
          "version": 1,
          "openVino": "ov-id",
          "cpu": "cpu-sig",
          "probes": {
            "ovcpu|maki-2x|s8|pin": { "ok": true, "at": "2026-11-30T00:00:00Z", "model": "sha-1" }
          },
          "calibration": {
            "maki-2x": {
              "threads": 8,
              "model": "sha-1",
              "winner": "ovcpu|s8|pin",
              "tilesPerSecond": { "ort": 100.0, "ovcpu|s8|pin": 140.0 },
              "at": "2026-11-30T00:00:00Z"
            }
          },
          "gpuRuntime": "intel:26.44",
          "gpuProbes": {
            "ovgpu|0000:03:00.0|maki-2x": { "ok": true, "at": "2026-11-30T00:00:00Z", "model": "sha-1" }
          }
        }
        """;
        File.WriteAllText(path, legacyJson);

        using var state = new UpscaleEngineState(path, () => "ov-id", () => "cpu-sig", NullLogger.Instance);
        Assert.Null(state.Probe("ovcpu|maki-2x|s8|pin"));
        Assert.Null(state.Calibration(UpscaleModelId.Maki2x));
        Assert.True(state.Gpu("intel:26.44").Probes["ovgpu|0000:03:00.0|maki-2x"].Ok);
    }

    [Fact]
    public void Auto_mode_requests_recalibration_when_saved_calibration_lacks_current_candidate()
    {
        var modelPath = Fixture("identity-2x-crop12.onnx");
        var fingerprint = ModelFingerprint.Of(modelPath)!;
        var statePath = Path.Combine(_configDir, UpscaleEngineState.FileName);
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, FakeLibraryFolder());
        using var state = new UpscaleEngineState(statePath, () => runtime.Identity, () => "cpu-8", NullLogger.Instance);
        var probe = new FakeCalibrationProbe();
        using var calibration = new UpscaleCalibration(probe, state, _catalog, _ => modelPath, _settings, null, runtime,
            null, () => new CpuTopology.Snapshot(8, true, "8 cores"), NullLogger.Instance)
        {
            QuietBefore = TimeSpan.FromMinutes(10),
        };
        // Saved calibration has old s8 key, while current 8-core candidate is s4t8.
        state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(
            8, fingerprint, "ovcpu|s8|pin",
            new Dictionary<string, double> { [UpscaleEngines.OrtKey] = 100, ["ovcpu|s8|pin"] = 140 },
            DateTimeOffset.UtcNow));

        var engines = new UpscaleEngines(runtime, _engineLog, null,
            () => new CpuTopology.Snapshot(8, true, "8 cores"), state: state, calibration: calibration, modelPath: _ => modelPath);
        var chosen = engines.Choose(_catalog.Get(UpscaleModelId.Maki2x), threads: 8, cpuEngine: UpscaleOptions.Auto);

        Assert.Same(EngineChoice.OnnxRuntime, chosen);
        if (OpenVinoRuntime.Shipped)
        {
            Assert.Contains(UpscaleModelId.Maki2x, calibration.Due);
        }
    }

    [Fact]
    public void Gpu_worker_launch_wires_versioned_cache_dir_into_options()
    {
        var cacheRoot = Path.Combine(_configDir, "cache", "openvino");
        var cacheDir = OpenVinoRuntime.PrepareCacheDir(cacheRoot, "gpu", "ov-1|intel:26.44", pruneMinAge: TimeSpan.Zero);
        Assert.NotNull(cacheDir);
        var options = new GpuWorkerOptions(UpscaleOptions.OpenVinoEngine, "GPU.0", "map", InFlight: 2, CacheDir: cacheDir);
        var json = System.Text.Json.JsonSerializer.Serialize(options, GpuWorkerJsonContext.Default.GpuWorkerOptions);
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize(json, GpuWorkerJsonContext.Default.GpuWorkerOptions);
        Assert.NotNull(roundTrip);
        Assert.Equal(cacheDir, roundTrip.CacheDir);
    }

    [OpenVinoFact]
    public void Openvino_cpu_compile_preserves_subnormal_floating_point_on_calling_thread()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = Pattern(160, 160);

        Assert.True(SubnormalSurvives());
        _ = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        Assert.True(SubnormalSurvives());

        static bool SubnormalSurvives()
        {
            var tiny = BitConverter.Int64BitsToDouble(1); // double.Epsilon (smallest positive subnormal)
            return (tiny + tiny) > 0.0;
        }
    }

    [OpenVinoFact]
    public void Openvino_computes_on_threads_that_let_requests_go_first()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        _ = upscaler.Run(Pattern(1600, 1600), info, threads: 2, luma: false, CancellationToken.None);

        Assert.True(LoweredThreads() >= 2, "Two streams need two threads that let requests go first.");
    }

    [OpenVinoFact]
    public void Openvino_keeps_the_normal_priority_where_engines_are_measured()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        upscaler.LoadEngine = (model, choice, path) =>
            OpenVinoTileModel.Load(runtime, path, model, choice, NullLogger.Instance, yieldToRequests: false);
        var before = LoweredThreads();
        _ = upscaler.Run(Pattern(1600, 1600), _catalog.Get(UpscaleModelId.Maki2x), threads: 2, luma: false, CancellationToken.None);

        Assert.True(LoweredThreads() <= before, "A measurement at a lower priority favours ONNX Runtime on a busy machine.");
    }

    /// <summary>Threads of this process below the priority it was started with, which its main thread still has.</summary>
    private int LoweredThreads()
    {
        var normal = ComputeThreadPriorityTests.NiceOf("/proc/self/stat");
        var threads = Directory.GetDirectories("/proc/self/task").Select(NiceOrNull).OfType<int>().ToList();
        output.WriteLine($"started at nice {normal}; threads by nice: "
            + string.Join(", ", threads.GroupBy(n => n).Select(g => $"{g.Count()} at {g.Key}")));
        return threads.Count(n => n > normal);

        static int? NiceOrNull(string folder)
        {
            try
            {
                return ComputeThreadPriorityTests.NiceOf(Path.Combine(folder, "stat"));
            }
            catch (IOException)
            {
                return null; // The thread ended meanwhile.
            }
        }
    }

    [OpenVinoFact]
    public void Decoupled_openvino_narrow_run_scales_active_streams_by_threads_per_stream()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx",
            topology: () => new CpuTopology.Snapshot(12, false, "12 cores"));
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = Pattern(900, 900);
        var startedWorkers = 0;
        upscaler.WorkerStarted = _ => Interlocked.Increment(ref startedWorkers);

        var run = new UpscaleRun { Narrow = true, Widen = CancellationToken.None };
        _ = upscaler.Run(source, info, threads: 12, luma: false, CancellationToken.None, run);

        // 12 threads -> 6 streams (2 threads/stream); narrow budget is NarrowWorkers(12)/2 = 3 active streams, not 6.
        Assert.InRange(startedWorkers, 1, 3);
    }

    private sealed class FakeCalibrationProbe : IUpscaleProbe
    {
        public Task<UpscaleProbeResult> RunAsync(UpscaleProbeRequest request, CancellationToken ct) =>
            Task.FromResult(new UpscaleProbeResult(true, null, new UpscaleProbeOutput(true, TilesPerSecond: 100), null));
    }

    [Theory]
    [InlineData(null, true, "maki-2x", false)]
    [InlineData("onnxruntime", true, "maki-2x", false)]
    [InlineData("openvino", false, "maki-2x", false)]
    [InlineData(" OpenVINO ", true, "maki-2x", true)]
    [InlineData("openvino", true, "span-s", false)]
    public void Only_the_variable_and_the_shipped_libraries_put_maki_models_on_openvino(
        string? engine, bool shipped, string model, bool openVino)
    {
        // The library's name is all Choose looks at; nothing here loads it.
        var folder = Path.Combine(_configDir, "openvino");
        Directory.CreateDirectory(folder);
        if (shipped)
        {
            File.WriteAllText(Path.Combine(folder, OpenVinoNative.FileName), "");
        }

        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, folder);
        var choice = new UpscaleEngines(runtime, _engineLog, engine, WholeMachine)
            .Choose(_catalog.Get(UpscaleModelId.Parse(model)), threads: 4);

        Assert.Equal(openVino && OpenVinoRuntime.Shipped, choice.Kind == UpscaleEngineKind.OpenVinoCpu);
        if (choice.Kind != UpscaleEngineKind.OpenVinoCpu)
        {
            Assert.Same(EngineChoice.OnnxRuntime, choice);
        }

        Assert.False(runtime.HasCore);
        Assert.Equal(0, runtime.CoreRequests);
    }

    [Fact]
    public void Without_the_whole_machine_the_forced_engine_runs_unpinned()
    {
        // Probing is off here (no state), so the forced engine trusts its first candidate; a sparse cpuset is
        // the probe's job in a child process now, not a reason to stay off OpenVINO.
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, FakeLibraryFolder());
        var topology = new CpuTopology.Snapshot(4, false, "4 of 16 online CPUs allowed");
        var engines = new UpscaleEngines(runtime, _engineLog, "openvino", () => topology);
        var info = _catalog.Get(UpscaleModelId.Maki2x);

        var sparse = engines.Choose(info, threads: 4);
        topology = WholeMachine();
        var whole = engines.Choose(info, threads: 4);

        if (OpenVinoRuntime.Shipped)
        {
            Assert.Equal((UpscaleEngineKind.OpenVinoCpu, false), (sparse.Kind, sparse.Pinned));
            Assert.Equal((UpscaleEngineKind.OpenVinoCpu, true), (whole.Kind, whole.Pinned));
        }
        else
        {
            Assert.Same(EngineChoice.OnnxRuntime, sparse);
        }

        Assert.Empty(_engineLog.Entries);
        Assert.Equal(0, runtime.CoreRequests);
    }

    [Fact]
    public void Without_the_variable_pages_run_on_onnx_runtime_as_before_and_openvino_never_loads()
    {
        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx", engine: null);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = TileConformanceTests.Page(300, 513, 3);

        var page = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);

        Assert.NotNull(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OnnxCpu));
        Assert.Null(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OpenVinoCpu));
        Assert.False(runtime.HasCore);
        Assert.Equal(TileConformanceTests.Reference(info, TileConformanceTests.Plan.Cpu, source, Fixture("identity-2x-crop12.onnx")),
            page.Pixels);
        Assert.False(upscaler.HoldsWorkingMemory);
        Assert.False(upscaler.ReleaseWorkingMemory());
        Assert.False(upscaler.ReleaseTileBuffers());
    }

    [OpenVinoFact]
    public void Maki_2x_runs_on_openvino_and_stitches_the_cropped_interior()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = Pattern(901, 1307);
        var grey = Pattern(901, 1307, grey: true);

        var page = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var luma = upscaler.Run(grey, info, threads: 2, luma: true, CancellationToken.None);
        var small = Pattern(5, 7);
        var tiny = upscaler.Run(small, info, threads: 2, luma: false, CancellationToken.None);

        AssertNearest2x(source, page);
        AssertNearest2x(grey, luma);
        AssertNearest2x(small, tiny);
        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        Assert.Equal((1, (120, 120)), (model.Compiles, model.CurrentShape!.Value));
        Assert.Null(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OnnxCpu));
    }

    public static TheoryData<string, int, int, int> ConformancePages()
    {
        var data = new TheoryData<string, int, int, int>();
        foreach (var model in new[] { "maki-2x" })
        {
            foreach (var (width, height) in new[] { (1, 1), (3, 300), (255, 257), (256, 256), (257, 255), (300, 513), (784, 1145) })
            {
                data.Add(model, width, height, 3);
            }

            data.Add(model, 300, 513, 1);
        }

        return data;
    }

    [OpenVinoTheory]
    [MemberData(nameof(ConformancePages))]
    public void Openvino_stays_within_a_level_of_onnx_runtime_on_the_same_contexts(
        string model, int width, int height, int bands)
    {
        var id = UpscaleModelId.Parse(model);
        var info = _catalog.Get(id);
        var source = TileConformanceTests.Page(width, height, bands);
        var today = TileConformanceTests.Reference(info, TileConformanceTests.Plan.Cpu, source, Bundled(info));
        var squareOrt = TileConformanceTests.Reference(info, TileConformanceTests.Plan.Square, source, Bundled(info));
        var (upscaler, _) = New(id, fixture: null);
        var squarePage = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);
        upscaler.ChooseEngine = _ => UpscaleEngines.OpenVinoCpu(info, threads: 3, physicalCores: 3, pinned: false) with { SquareContext = false };
        var exact = upscaler.Run(source, info, threads: 3, luma: bands == 1, CancellationToken.None);

        var exactDiff = Difference(today, exact.Pixels);
        var squareDiff = Difference(squareOrt, squarePage.Pixels);
        var squareToday = Difference(today, squarePage.Pixels);
        var ortSquareToday = Difference(today, squareOrt);
        output.WriteLine($"{model} {width}x{height}x{bands}: exact {exactDiff}, square vs ORT square {squareDiff}, " +
                         $"square vs today {squareToday}, ORT square vs today {ortSquareToday} ({today.Length} values)");
        Assert.InRange(exactDiff.Max, 0, 1);
        Assert.InRange(squareDiff.Max, 0, 1);
        // The square plan alone moves a few values on ONNX Runtime too (4 levels on a 3 px wide page); OpenVINO adds at most one.
        Assert.InRange(squareToday.Max, 0, Math.Max(3, ortSquareToday.Max + 1));
    }

    [OpenVinoFact]
    public void The_unpinned_compile_gets_the_settings_it_asked_for_and_pages_run_its_streams() =>
        CompileGetsTheSettingsItAskedFor(pinned: false);

    /// <summary>Pinning under a partial cpuset can crash OpenVINO, so this runs only where pinning is allowed.</summary>
    [OpenVinoFact(NeedsWholeMachine = true)]
    public void The_pinned_compile_gets_the_settings_it_asked_for_and_pages_run_its_streams() =>
        CompileGetsTheSettingsItAskedFor(pinned: true);

    private void CompileGetsTheSettingsItAskedFor(bool pinned)
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, fixture: null);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        upscaler.ChooseEngine = _ => UpscaleEngines.OpenVinoCpu(info, threads: 3, physicalCores: 3, pinned);
        upscaler.Run(TileConformanceTests.Page(300, 513, 3), info, threads: 3, luma: false, CancellationToken.None);

        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        var effective = model.EffectiveProperties;
        output.WriteLine(string.Join(", ", effective.Select(p => $"{p.Key}={p.Value}")));
        Assert.Equal(("3", "3", "NO", "f32"),
            (effective["NUM_STREAMS"], effective["INFERENCE_NUM_THREADS"], effective["ENABLE_HYPER_THREADING"],
                effective["INFERENCE_PRECISION_HINT"]));
        Assert.Equal("YES", effective["CPU_DENORMALS_OPTIMIZATION"]);
        Assert.Equal(pinned ? "YES" : "NO", effective["ENABLE_CPU_PINNING"]);
        using var page = model.Prepare(120, 120, info.ModelScale, workers: 8);
        Assert.Equal(3, page.Concurrency);
        var line = Assert.Single(_engineLog.Entries, e => e.Message.Contains("Compiled upscale model", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("NUM_STREAMS=3", line.Message, StringComparison.Ordinal);
    }

    [OpenVinoFact]
    public void Releasing_working_memory_frees_the_compile_and_the_next_page_compiles_again_to_the_same_pixels()
    {
        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, fixture: null);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = TileConformanceTests.Page(300, 513, 3);

        var first = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        Assert.True(upscaler.ReleaseWorkingMemory());
        Assert.Null(model.CurrentShape);
        Assert.False(upscaler.ReleaseWorkingMemory());
        Assert.True(runtime.HasCore);
        var second = upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);

        Assert.Same(model, Loaded(upscaler, UpscaleModelId.Maki2x));
        Assert.Equal(2, model.Compiles);
        Assert.Equal(first.Pixels, second.Pixels);
    }

    [OpenVinoFact]
    public void A_threads_change_compiles_once()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, fixture: null);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = TileConformanceTests.Page(300, 513, 3);
        upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var before = Loaded(upscaler, UpscaleModelId.Maki2x);
        Assert.Equal(1, before.Compiles);

        upscaler.Run(source, info, threads: 3, luma: false, CancellationToken.None);
        upscaler.Run(source, info, threads: 3, luma: false, CancellationToken.None);

        var after = Loaded(upscaler, UpscaleModelId.Maki2x);
        Assert.NotSame(before, after);
        Assert.Equal((1, "3"), (after.Compiles, after.EffectiveProperties["NUM_STREAMS"]));
    }

    [OpenVinoFact]
    public void Two_runs_at_once_share_one_compile()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var a = Pattern(700, 500);
        var b = Pattern(400, 900);

        var pages = Task.WhenAll(
            Task.Run(() => upscaler.Run(a, info, threads: 2, luma: false, CancellationToken.None)),
            Task.Run(() => upscaler.Run(b, info, threads: 2, luma: false, CancellationToken.None))).GetAwaiter().GetResult();

        AssertNearest2x(a, pages[0]);
        AssertNearest2x(b, pages[1]);
        Assert.Equal(1, Loaded(upscaler, UpscaleModelId.Maki2x).Compiles);
    }

    [OpenVinoFact]
    public async Task A_model_whose_output_does_not_fit_the_tile_fails_at_load()
    {
        // A 4x file installed as Maki 2x: the square shape is checked before anything compiles.
        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, "identity-4x.onnx");

        var result = await upscaler.UpscaleAsync(Pattern(50, 60).EncodePng(), "maki-2x", CancellationToken.None);

        Assert.Equal((UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable), (result.Outcome, result.Reason));
        Assert.False(upscaler.IsLoaded(UpscaleModelId.Maki2x));
        runtime.ReleaseCoreIfUnused();
        Assert.False(runtime.HasCore);
    }

    /// <summary>Runs without the libraries too: the crop is read from the file before OpenVINO is asked for anything.</summary>
    [Fact]
    public async Task A_crop_past_the_pad_fails_the_model_without_loading_openvino()
    {
        var loadedBefore = OpenVinoNative.IsLoaded;
        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, "identity-2x-crop16.onnx", folder: FakeLibraryFolder(),
            topology: WholeMachine);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var engines = new UpscaleEngines(runtime, _engineLog, "openvino", WholeMachine);

        var result = await upscaler.UpscaleAsync(Pattern(200, 200).EncodePng(), "maki-2x", CancellationToken.None);

        Assert.Equal(OpenVinoRuntime.Shipped, engines.Choose(info, threads: 2).Kind == UpscaleEngineKind.OpenVinoCpu);
        Assert.Equal((UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable), (result.Outcome, result.Reason));
        Assert.False(upscaler.IsLoaded(UpscaleModelId.Maki2x));
        Assert.Equal(0, runtime.CoreRequests);
        Assert.False(runtime.HasCore);
        if (!loadedBefore)
        {
            Assert.False(OpenVinoNative.IsLoaded);
        }
    }

    [OpenVinoFact]
    public async Task Cancelling_an_openvino_run_stops_between_tiles()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        using var cts = new CancellationTokenSource();
        var tiles = 0;
        upscaler.TileCompleted = _ =>
        {
            Interlocked.Increment(ref tiles);
            cts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            upscaler.UpscaleAsync(Pattern(900, 1300).EncodePng(), "maki-2x", cts.Token));

        Assert.InRange(Volatile.Read(ref tiles), 1, 2);
        upscaler.TileCompleted = null;
        var again = await upscaler.UpscaleAsync(Pattern(200, 200).EncodePng(), "maki-2x", CancellationToken.None);
        Assert.Equal(UpscaleOutcome.Ready, again.Outcome);
        Assert.NotNull(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OpenVinoCpu));
    }

    [OpenVinoFact]
    public void A_cancel_between_the_check_and_the_start_still_stops_the_tile()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = Pattern(300, 200);
        upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        using var cts = new CancellationTokenSource();
        // The cancel callback runs here, on an idle request; the start comes after it.
        model.StartingTile = cts.Cancel;

        using (var page = model.Prepare(120, 120, info.ModelScale, workers: 1))
        {
            var buffers = new PinnedTileBuffers(model, 120, 120, info.ModelScale, info.OutputScale);
            var runner = page.CreateRunner(buffers, cts.Token);
            Assert.ThrowsAny<OperationCanceledException>(() => runner.Run(cts.Token));
            runner.Dispose();
            runner.Dispose();
        }

        model.StartingTile = null;
        AssertNearest2x(source, upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None));
    }

    [OpenVinoFact]
    public async Task A_cancel_from_another_thread_while_a_tile_runs_stops_the_page()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, fixture: null);
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = TileConformanceTests.Page(900, 1300, 3);
        upscaler.Run(TileConformanceTests.Page(60, 60, 3), info, threads: 2, luma: false, CancellationToken.None);
        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        using var started = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        model.StartingTile = started.Set;

        var run = Task.Run(() => upscaler.Run(source, info, threads: 2, luma: false, cts.Token));
        Assert.True(started.Wait(Wait));
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Wait));
        model.StartingTile = null;
        var again = upscaler.Run(TileConformanceTests.Page(60, 60, 3), info, threads: 2, luma: false, CancellationToken.None);
        Assert.Equal((120, 120), (again.Width, again.Height));
    }

    [OpenVinoFact]
    public void Kept_shapes_come_back_without_a_compile_and_the_oldest_goes_past_the_limit()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        upscaler.Run(Pattern(60, 60), info, threads: 2, luma: false, CancellationToken.None);
        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        model.KeepShapes = 2;

        void Use(int width, int height)
        {
            using var page = model.Prepare(width, height, info.ModelScale, workers: 1);
            var buffers = new PinnedTileBuffers(model, width, height, info.ModelScale, info.OutputScale);
            using var runner = page.CreateRunner(buffers, CancellationToken.None);
            runner.Run(CancellationToken.None);
        }

        Use(96, 128);
        Assert.Equal((2, 2), (model.Compiles, model.LiveCompiles));
        Use(120, 120);
        Assert.Equal(2, model.Compiles);
        Use(96, 128);
        Assert.Equal((2, 2), (model.Compiles, model.LiveCompiles));

        Use(64, 64);
        Assert.Equal((3, 2), (model.Compiles, model.LiveCompiles));
        Use(120, 120);
        Assert.Equal(4, model.Compiles);

        Assert.True(model.ReleaseWorkingMemory());
        Assert.Equal((null, 0), (model.CurrentShape, model.LiveCompiles));
        Assert.False(model.HoldsWorkingMemory);
    }

    [OpenVinoFact]
    public void Releasing_working_memory_waits_for_the_page_that_holds_the_compile()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        var source = Pattern(300, 200);
        upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None);
        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        var page = model.Prepare(120, 120, info.ModelScale, workers: 1);

        Assert.True(upscaler.HoldsWorkingMemory);
        Assert.False(model.ReleaseWorkingMemory());
        Assert.False(upscaler.ReleaseWorkingMemory());
        Assert.Equal(((int, int)?)(120, 120), model.CurrentShape);
        Assert.Equal(1, model.LiveCompiles);
        AssertNearest2x(source, upscaler.Run(source, info, threads: 2, luma: false, CancellationToken.None));
        Assert.Equal(1, model.Compiles);

        page.Dispose();
        page.Dispose();
        Assert.True(upscaler.ReleaseWorkingMemory());
        Assert.Equal((null, 0), (model.CurrentShape, model.LiveCompiles));
        Assert.False(upscaler.HoldsWorkingMemory);
    }

    [OpenVinoFact]
    public void A_compile_retired_under_a_running_page_is_freed_by_that_page_and_holds_the_core_until_then()
    {
        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        upscaler.Run(Pattern(60, 60), info, threads: 2, luma: false, CancellationToken.None);
        var model = Loaded(upscaler, UpscaleModelId.Maki2x);
        var page = model.Prepare(120, 120, info.ModelScale, workers: 1);
        var buffers = new PinnedTileBuffers(model, 120, 120, info.ModelScale, info.OutputScale);
        var runner = page.CreateRunner(buffers, CancellationToken.None);

        upscaler.ReleaseModel(UpscaleModelId.Maki2x);

        Assert.False(upscaler.IsLoaded(UpscaleModelId.Maki2x));
        Assert.Equal(1, model.LiveCompiles);
        Assert.True(runtime.HasCore);
        AssertIdentityTile(model, runner, buffers);

        runner.Dispose();
        page.Dispose();
        Assert.Equal(0, model.LiveCompiles);
        runtime.ReleaseCoreIfUnused();
        Assert.False(runtime.HasCore);
    }

    [OpenVinoFact]
    public async Task A_threads_change_while_a_page_runs_frees_the_old_compile_when_that_page_ends()
    {
        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var info = _catalog.Get(UpscaleModelId.Maki2x);
        upscaler.Run(Pattern(60, 60), info, threads: 2, luma: false, CancellationToken.None);
        var old = Loaded(upscaler, UpscaleModelId.Maki2x);
        using var entered = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var held = 0;
        old.StartingTile = () =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.Set();
                go.Wait(Wait);
            }
        };
        var a = Pattern(700, 500);
        var b = Pattern(400, 900);

        var first = Task.Run(() => upscaler.Run(a, info, threads: 2, luma: false, CancellationToken.None));
        try
        {
            Assert.True(entered.Wait(Wait));
            var second = upscaler.Run(b, info, threads: 3, luma: false, CancellationToken.None);
            var current = Loaded(upscaler, UpscaleModelId.Maki2x);

            Assert.NotSame(old, current);
            Assert.Equal(1, old.LiveCompiles);
            AssertNearest2x(b, second);
            go.Set();
            AssertNearest2x(a, await first.WaitAsync(Wait));
            Assert.Equal((null, 0), (old.CurrentShape, old.LiveCompiles));
            Assert.Equal(1, current.LiveCompiles);
            Assert.True(runtime.HasCore);
        }
        finally
        {
            go.Set();
        }
    }

    [OpenVinoFact]
    public async Task An_openvino_model_unloads_when_idle_and_when_released_and_takes_the_core_with_it()
    {
        var (upscaler, runtime) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var png = Pattern(60, 60).EncodePng();

        await upscaler.UpscaleAsync(png, "maki-2x", CancellationToken.None);
        Assert.True(runtime.HasCore);
        Assert.Equal(0, upscaler.ReleaseIfIdle(TimeSpan.FromMinutes(10)));
        Assert.Equal(1, upscaler.ReleaseIfIdle(TimeSpan.Zero));
        Assert.False(upscaler.IsLoaded(UpscaleModelId.Maki2x));
        Assert.False(runtime.HasCore);

        var again = await upscaler.UpscaleAsync(png, "maki-2x", CancellationToken.None);
        Assert.Equal(UpscaleOutcome.Ready, again.Outcome);
        upscaler.ReleaseModel(UpscaleModelId.Maki2x);
        Assert.False(upscaler.IsLoaded(UpscaleModelId.Maki2x));
        Assert.False(runtime.HasCore);
    }

    [OpenVinoFact]
    public async Task The_model_file_can_be_deleted_after_release()
    {
        var (upscaler, _) = New(UpscaleModelId.Maki2x, "identity-2x-crop12.onnx");
        var path = Path.Combine(_configDir, "models", "upscale", _catalog.Get(UpscaleModelId.Maki2x).FileName);

        var result = await upscaler.UpscaleAsync(Pattern(200, 200).EncodePng(), "maki-2x", CancellationToken.None);
        Assert.Equal(UpscaleOutcome.Ready, result.Outcome);
        Assert.NotNull(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OpenVinoCpu));
        upscaler.ReleaseModel(UpscaleModelId.Maki2x);

        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    internal sealed class ListLogger<T> : ILogger<T>
    {
        private readonly Lock _gate = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            lock (_gate)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}

/// <summary>
/// A fact that skips where the OpenVINO libraries are not beside the tests or not shipped for this machine, unless
/// <c>MAKI_REQUIRE_OPENVINO=1</c>, which runs it (and so fails it) anyway.
/// </summary>
public sealed class OpenVinoFactAttribute : FactAttribute
{
    public OpenVinoFactAttribute()
    {
        if (OpenVinoTestGate.Skipped)
        {
            Skip = OpenVinoTestGate.Reason;
        }
    }

    /// <summary>Skips where this process may not pin (<see cref="CpuTopology.MayPin"/>), even with <c>MAKI_REQUIRE_OPENVINO=1</c>.</summary>
    public bool NeedsWholeMachine
    {
        get => field;
        set
        {
            field = value;
            if (value && Skip is null && !CpuTopology.MayPin)
            {
                Skip = "Pinning is only allowed on the whole machine: " + CpuTopology.Current.Detail + ".";
            }
        }
    }
}

/// <summary><see cref="OpenVinoFactAttribute"/> for a theory.</summary>
public sealed class OpenVinoTheoryAttribute : TheoryAttribute
{
    public OpenVinoTheoryAttribute()
    {
        if (OpenVinoTestGate.Skipped)
        {
            Skip = OpenVinoTestGate.Reason;
        }
    }
}

internal static class OpenVinoTestGate
{
    public const string Reason = "OpenVINO libraries are not in the test output (distribution/openvino/fetch.ps1 or fetch.sh, then build).";

    public static bool Skipped =>
        Environment.GetEnvironmentVariable("MAKI_REQUIRE_OPENVINO") != "1"
        && !(OpenVinoRuntime.Shipped
             && File.Exists(Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName, OpenVinoNative.FileName)));
}
