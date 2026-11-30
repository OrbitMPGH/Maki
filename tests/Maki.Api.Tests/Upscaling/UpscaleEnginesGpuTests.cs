using Maki.Api.Services.Upscaling;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// The GPU step of <see cref="UpscaleEngines.Choose"/> with a fake runtime, a fake probe, fake sysfs and a real state
/// file: every branch, what each schedules, crashes, and a newer runtime promoted or rejected. No process starts.
/// </summary>
public sealed class UpscaleEnginesGpuTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-gpu-engines-" + Guid.NewGuid().ToString("N"));
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly FakeProbe _probe = new();
    private readonly OpenVinoTests.ListLogger<UpscaleEngines> _log = new();
    private readonly UpscaleEngineState _state;
    private readonly OpenVinoRuntime _runtime;
    private readonly FakeGpuRuntime _gpuRuntime;
    private readonly string _modelFile;
    private readonly List<UpscaleGpu> _gpus = [];
    private IReadOnlyList<IntelGpu> _sysfs = [GpuTestKit.Discrete];

    public UpscaleEnginesGpuTests()
    {
        _state = new UpscaleEngineState(Path.Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => "Test CPU | 0-15 | max",
            NullLogger.Instance);
        var library = Path.Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(library, OpenVinoNative.FileName), "");
        _runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        _gpuRuntime = new FakeGpuRuntime(_dir);
        _modelFile = Path.Combine(_dir, "maki-2x.onnx");
        File.Copy(Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx"), _modelFile);
    }

    public void Dispose()
    {
        foreach (var gpu in _gpus)
        {
            gpu.Dispose();
        }

        UpscaleTestKit.TryDelete(_dir);
    }

    private UpscaleModelInfo Maki => _catalog.Get(UpscaleModelId.Maki2x);

    private string Identity => _gpuRuntime.Current!.Identity;

    private string Model => ModelFingerprint.Of(_modelFile)!;

    private static UpscaleOptions Options(string device = "auto") =>
        new(true, [UpscaleModelId.Maki2x], 2, 1024, null, Device: device);

    private static GpuPage Page(string device = "auto", int width = 300, int height = 513) => new(Options(device), width, height);

    private (UpscaleEngines Engines, UpscaleGpu Gpu) New(string? gpuVariable = null, string? engineVariable = null)
    {
        var gpu = new UpscaleGpu(_gpuRuntime, _state, _probe, _runtime, _ => _modelFile, () => _sysfs, gpuVariable, engineVariable,
            NullLogger.Instance) { CacheFor = TimeSpan.Zero };
        _gpus.Add(gpu);
        return (new UpscaleEngines(_runtime, _log, engineVariable, null, null, null, _ => _modelFile, gpu: gpu), gpu);
    }

    private EngineChoice Choose(UpscaleEngines engines, string device = "auto", int width = 300, int height = 513) =>
        engines.Choose(Maki, threads: 2, cpuEngine: "onnxruntime", Page(device, width, height));

    private void Listed(params UpscaleGpuDevice[] devices) =>
        _state.SetGpuDevices(Identity, new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature(_sysfs),
            devices.Length > 0 ? devices : [new UpscaleGpuDevice("GPU.0", "Test GPU", UpscaleGpuDevice.Discrete)]));

    private void Probed(bool ok = true, string device = "Test GPU") =>
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(device, UpscaleModelId.Maki2x),
            new UpscaleProbeEntry(ok, DateTimeOffset.UtcNow, ok ? null : UpscaleProbe.WrongOutput, Model: Model));

    private void Verified(int width = 300, int height = 513, bool ok = true, string device = "Test GPU")
    {
        var (w, h) = UpscaleGpu.Shape(Maki, width, height);
        _state.SetGpuShape(Identity, UpscaleGpu.ShapeKey(device, UpscaleModelId.Maki2x, w, h),
            new UpscaleProbeEntry(ok, DateTimeOffset.UtcNow, ok ? null : UpscaleProbe.WrongOutput, Model: Model));
    }

    private void Ready()
    {
        Listed();
        Probed();
        Verified();
    }

    [Fact]
    public async Task A_ready_gpu_runs_the_page_with_256_px_tiles_and_two_in_flight()
    {
        Ready();
        var (engines, gpu) = New();

        var choice = Choose(engines);

        Assert.Equal((UpscaleEngineKind.OpenVinoGpu, "GPU.0", "Test GPU", UpscaleTiling.GpuTileSize, false, 2),
            (choice.Kind, choice.Device, choice.DeviceName, choice.TileSize, choice.SquareContext, choice.InFlight));
        // Stored devices are used at once; they are listed again once per process, in the background.
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["devices"], _probe.Requests.Select(FakeProbe.KeyOf));
        Assert.Equal(_gpuRuntime.Current!.VendorsFolder, _probe.Environments[0]!["OCL_ICD_VENDORS"]);
    }

    [Theory]
    [InlineData("no gpu")]
    [InlineData("no access")]
    [InlineData("device cpu")]
    [InlineData("variable 0")]
    [InlineData("engine onnxruntime")]
    [InlineData("no openvino")]
    [InlineData("auto on integrated")]
    public async Task Without_a_gpu_to_use_nothing_is_scheduled_or_downloaded(string why)
    {
        Ready();
        string? gpuVariable = null, engineVariable = null, device = "auto";
        switch (why)
        {
            case "no gpu":
                _sysfs = [];
                break;
            case "no access":
                _sysfs = [GpuTestKit.Discrete with { NoAccess = true }];
                break;
            case "device cpu":
                device = "cpu";
                break;
            case "variable 0":
                gpuVariable = "0";
                break;
            case "engine onnxruntime":
                engineVariable = "onnxruntime";
                break;
            case "no openvino":
                File.Delete(Path.Combine(_dir, "openvino", OpenVinoNative.FileName));
                break;
            case "auto on integrated":
                _sysfs = [GpuTestKit.Integrated];
                break;
        }

        var (engines, gpu) = New(gpuVariable, engineVariable);

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, device));
        gpu.SettingsSaved(Options(device));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_probe.Requests);
        Assert.Empty(_gpuRuntime.InstallRequests);
    }

    [Fact]
    public async Task A_gpu_with_no_runtime_runs_on_the_cpu_and_asks_for_the_install_from_both_trigger_points()
    {
        _gpuRuntime.Current = null;
        var (engines, gpu) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        gpu.SettingsSaved(Options());

        Assert.Equal(2, _gpuRuntime.InstallRequests.Count);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_probe.Requests);
    }

    [Fact]
    public void An_integrated_gpu_picked_by_hand_asks_for_the_install()
    {
        _sysfs = [GpuTestKit.Integrated];
        _gpuRuntime.Current = null;
        var (engines, _) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, "gpu:integrated"));
        Assert.Equal("gpu:integrated", Assert.Single(_gpuRuntime.InstallRequests).Device);
    }

    [Fact]
    public async Task Unknown_devices_run_on_the_cpu_and_schedule_exactly_one_devices_probe()
    {
        var (engines, gpu) = New();
        var hold = new TaskCompletionSource();
        _probe.HoldNextRegardless = (new TaskCompletionSource(), hold);

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        hold.SetResult();
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        var request = Assert.Single(_probe.Requests);
        Assert.Equal((UpscaleProbeRequest.DevicesKind, 1), (request.Kind, request.ExpectedGpus));
        Assert.Equal(UpscaleGpu.SysfsSignature(_sysfs), _state.Gpu(Identity).Devices!.Sysfs);
    }

    [Fact]
    public async Task A_changed_sysfs_list_lists_the_devices_again()
    {
        Ready();
        _sysfs = [GpuTestKit.Discrete, GpuTestKit.Integrated];
        var (engines, gpu) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(UpscaleGpu.SysfsSignature(_sysfs), _state.Gpu(Identity).Devices!.Sysfs);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
    }

    [Fact]
    public async Task An_unknown_engine_probe_runs_on_the_cpu_and_schedules_one_gpu_probe_with_the_runtime()
    {
        Listed();
        var (engines, gpu) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        var run = Assert.Single(_probe.Requests, r => r.Kind == UpscaleProbeRequest.RunKind);
        Assert.Equal((UpscaleOptions.OpenVinoEngine, "GPU.0", UpscaleTiling.GpuTileSize, false, 2, _modelFile),
            (run.Engine, run.Device, run.TileSize, run.Square, run.InFlight, run.Path));
        Assert.True(run.OnGpu);
        Assert.True(_state.Gpu(Identity).Probes[UpscaleGpu.ProbeKey("Test GPU", UpscaleModelId.Maki2x)].Ok);
    }

    [Fact]
    public async Task A_failed_engine_probe_keeps_the_model_on_the_cpu()
    {
        Listed();
        Probed(ok: false);
        var (engines, gpu) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(_probe.Requests, r => r.Kind != UpscaleProbeRequest.DevicesKind);
    }

    [Fact]
    public async Task An_unverified_shape_runs_on_the_cpu_once_and_on_the_gpu_after_the_verify_passed()
    {
        Listed();
        Probed();
        var (engines, gpu) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        var verify = Assert.Single(_probe.Requests, r => r.Kind == UpscaleProbeRequest.VerifyKind);
        Assert.Equal(UpscaleGpu.Shape(Maki, 300, 513), (verify.ContextWidth, verify.ContextHeight));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);

        // Another page size is another shape: verified once more.
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, width: 784, height: 1145));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines, width: 784, height: 1145).Kind);
        Assert.Equal(2, _probe.Requests.Count(r => r.Kind == UpscaleProbeRequest.VerifyKind));
    }

    [Fact]
    public async Task Three_shapes_that_fail_verification_mark_the_device_unusable()
    {
        Listed();
        Probed();
        var (engines, gpu) = New();
        var sizes = new[] { (300, 513), (784, 1145), (1000, 1400), (600, 300) };
        foreach (var (w, h) in sizes.Take(3))
        {
            var (cw, ch) = UpscaleGpu.Shape(Maki, w, h);
            _probe.Failures[$"verify|maki-2x|{cw}x{ch}"] = UpscaleProbe.WrongOutput;
            Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, width: w, height: h));
            await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(UpscaleProbe.WrongOutput, _state.Gpu(Identity).Unusable["Test GPU"].Reason);
        Verified(600, 300);
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, width: 600, height: 300));
    }

    [Fact]
    public void Two_worker_crashes_in_a_day_mark_the_device_unusable_and_a_third_day_starts_over()
    {
        Ready();
        var (engines, _) = New();
        var choice = Choose(engines);

        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("exited")));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("exited")));
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        Assert.Equal(UpscaleGpu.Crashed, _state.Gpu(Identity).Unusable["Test GPU"].Reason);

        // A worker that could not start for want of a runtime is not a crash; other errors are the page's own.
        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("no runtime", crash: false)));
        Assert.False(engines.Failed(Maki, choice, new InvalidDataException("model")));
        Assert.Equal(2, _state.Gpu(Identity).Crashes.Count);
    }

    [Fact]
    public void Crashes_further_apart_than_a_day_never_add_up()
    {
        Ready();
        var (engines, gpu) = New();
        var choice = Choose(engines);
        var now = DateTimeOffset.UtcNow;
        gpu.Now = () => now;
        engines.Failed(Maki, choice, new GpuWorkerException("exited"));
        now = now.AddHours(25);

        engines.Failed(Maki, choice, new GpuWorkerException("exited"));

        Assert.Single(_state.Gpu(Identity).Crashes);
        Assert.Empty(_state.Gpu(Identity).Unusable);
    }

    [Fact]
    public async Task A_new_runtime_drops_every_gpu_entry_and_probes_again()
    {
        Ready();
        var (engines, gpu) = New();
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);

        _gpuRuntime.Current = FakeGpuRuntime.Folder(_dir, "other");

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(_probe.Requests, r => r.Kind == UpscaleProbeRequest.DevicesKind);
        Assert.Empty(_state.Gpu("folder:current").Probes);
    }

    [Theory]
    [InlineData("auto", "GPU.1")]
    [InlineData("gpu:discrete", "GPU.1")]
    [InlineData("gpu:integrated", "GPU.0")]
    public async Task The_device_setting_picks_by_type_and_automatic_never_takes_an_integrated_gpu(string setting, string expected)
    {
        _sysfs = [GpuTestKit.Integrated, GpuTestKit.Discrete];
        Listed(new UpscaleGpuDevice("GPU.0", "Intel UHD", UpscaleGpuDevice.Integrated), new UpscaleGpuDevice("GPU.1", "Intel Arc", UpscaleGpuDevice.Discrete));
        foreach (var name in new[] { "Intel UHD", "Intel Arc" })
        {
            Probed(device: name);
            Verified(device: name);
        }

        _probe.GpuDevices.Clear();
        _probe.GpuDevices.AddRange(_state.Gpu(Identity).Devices!.Devices);
        var (engines, gpu) = New();

        Assert.Equal(expected, Choose(engines, setting).Device);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        Listed(new UpscaleGpuDevice("GPU.0", "Intel UHD", UpscaleGpuDevice.Integrated));
        Assert.Equal(setting == "gpu:integrated" ? UpscaleEngineKind.OpenVinoGpu : UpscaleEngineKind.OnnxCpu, Choose(engines, setting).Kind);
    }

    [Fact]
    public async Task A_candidate_that_passes_on_the_device_models_and_shapes_in_use_is_promoted_with_its_results()
    {
        Ready();
        Verified(784, 1145);
        _gpuRuntime.Candidate = FakeGpuRuntime.Folder(_dir, "next", "27.1.1-igc2.44.1");
        var (engines, gpu) = New();

        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["27.1.1-igc2.44.1"], _gpuRuntime.Promoted);
        Assert.Equal("intel:27.1.1-igc2.44.1", _gpuRuntime.Current!.Identity);
        var candidateRuns = _probe.Requests.Where((r, i) => _probe.Environments[i]?["OCL_ICD_VENDORS"].Contains("next", StringComparison.Ordinal) == true)
            .Select(FakeProbe.KeyOf).ToList();
        var (w1, h1) = UpscaleGpu.Shape(Maki, 300, 513);
        var (w2, h2) = UpscaleGpu.Shape(Maki, 784, 1145);
        Assert.Equal(new[] { "devices", "ovgpu|maki-2x", $"verify|maki-2x|{w1}x{h1}", $"verify|maki-2x|{w2}x{h2}" }.Order(),
            candidateRuns.Distinct().Order());

        // The new runtime keeps what it was probed with, so its first page needs nothing more.
        var view = _state.Gpu("intel:27.1.1-igc2.44.1");
        Assert.True(view.Devices!.Ok);
        Assert.Equal(2, view.Shapes.Count);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
    }

    [Theory]
    [InlineData("devices")]
    [InlineData("ovgpu|maki-2x")]
    [InlineData("verify")]
    public async Task A_candidate_that_fails_is_rejected_and_the_current_runtime_keeps_working(string failing)
    {
        Ready();
        _gpuRuntime.Candidate = FakeGpuRuntime.Folder(_dir, "next", "27.1.1-igc2.44.1");
        var (w, h) = UpscaleGpu.Shape(Maki, 300, 513);
        var key = failing == "verify" ? $"verify|maki-2x|{w}x{h}" : failing;
        _probe.FailFor = (request, environment) =>
            FakeProbe.KeyOf(request) == key && environment?["OCL_ICD_VENDORS"].Contains("next", StringComparison.Ordinal) == true
                ? UpscaleProbe.Crashed
                : null;
        var (engines, gpu) = New();
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);

        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["27.1.1-igc2.44.1"], _gpuRuntime.Rejected);
        Assert.Empty(_gpuRuntime.Promoted);
        Assert.Equal("folder:current", _gpuRuntime.Current!.Identity);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
    }

    [Fact]
    public async Task Without_the_gpu_step_choose_is_the_cpu_choice_as_before()
    {
        Ready();
        var (engines, gpu) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, engines.Choose(Maki, threads: 2, "onnxruntime"));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_probe.Requests);
        Assert.Empty(_gpuRuntime.InstallRequests);
    }
}
