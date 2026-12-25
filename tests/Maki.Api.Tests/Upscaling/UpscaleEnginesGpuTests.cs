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
    private int _scans;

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
        var gpu = new UpscaleGpu(_gpuRuntime, _state, _probe, _runtime, _ => _modelFile, () =>
        {
            Interlocked.Increment(ref _scans);
            return _sysfs;
        }, gpuVariable, engineVariable,
            NullLogger.Instance) { CacheFor = TimeSpan.Zero };
        _gpus.Add(gpu);
        return (new UpscaleEngines(_runtime, _log, engineVariable, null, null, null, _ => _modelFile, gpu: gpu), gpu);
    }

    private EngineChoice Choose(UpscaleEngines engines, string device = "auto", int width = 300, int height = 513) =>
        engines.Choose(Maki, threads: 2, cpuEngine: "onnxruntime", Page(device, width, height));

    private void Listed(params UpscaleGpuDevice[] devices) =>
        _state.SetGpuDevices(Identity, new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature(_sysfs),
            devices.Length > 0 ? devices : [GpuTestKit.DiscreteDevice]));

    private static string Key => GpuTestKit.DiscreteKey;

    private void Probed(bool ok = true, string device = "0000:03:00.0") =>
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(device, UpscaleModelId.Maki2x),
            new UpscaleProbeEntry(ok, DateTimeOffset.UtcNow, ok ? null : UpscaleProbe.WrongOutput, Model: Model));

    private void Verified(int width = 300, int height = 513, bool ok = true, string device = "0000:03:00.0")
    {
        var (w, h) = UpscaleGpu.Shape(Maki, width, height);
        _state.SetGpuShape(Identity, UpscaleGpu.ShapeKey(device, UpscaleModelId.Maki2x, w, h),
            new UpscaleProbeEntry(ok, DateTimeOffset.UtcNow, ok ? null : UpscaleProbe.WrongOutput, Model: Model));
    }

    /// <summary>
    /// Keeps the first background probe waiting. An instant one can be done, or have the device, before the test's own
    /// <c>Choose</c> gets to it, and that changes its answer.
    /// </summary>
    private TaskCompletionSource HoldFirstProbe()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.HoldNextRegardless = (new TaskCompletionSource(), release);
        return release;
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
        Assert.Equal((Key, Identity), (choice.DeviceKey, choice.Runtime));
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

    [Theory]
    [InlineData("devices")]
    [InlineData("runtime")]
    [InlineData("model")]
    [InlineData("switched off")]
    public async Task A_save_tests_the_models_once_what_was_missing_is_there(string missing)
    {
        var runtime = _gpuRuntime.Current;
        var moved = _modelFile + ".part";
        if (missing is "runtime" or "switched off")
        {
            _gpuRuntime.Current = null;
        }
        else if (missing == "model")
        {
            File.Move(_modelFile, moved);
        }

        var (engines, gpu) = New();
        engines.SettingsSaved(Options(), [Maki]);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        if (missing != "devices")
        {
            Assert.DoesNotContain(_probe.Requests, r => r.Kind == UpscaleProbeRequest.RunKind);
        }

        if (missing == "switched off")
        {
            engines.SettingsSaved(Options("cpu"), [Maki]);
        }

        if (missing == "model")
        {
            File.Move(moved, _modelFile);
            engines.ModelReady();
        }
        else if (missing != "devices")
        {
            _gpuRuntime.Install(runtime);
        }

        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(missing == "switched off" ? 0 : 1, _probe.Requests.Count(r => r.Kind == UpscaleProbeRequest.RunKind));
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
        var release = HoldFirstProbe();
        var (engines, gpu) = New();

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        release.SetResult();
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        var run = Assert.Single(_probe.Requests, r => r.Kind == UpscaleProbeRequest.RunKind);
        Assert.Equal((UpscaleOptions.OpenVinoEngine, "GPU.0", UpscaleTiling.GpuTileSize, false, 2, _modelFile),
            (run.Engine, run.Device, run.TileSize, run.Square, run.InFlight, run.Path));
        Assert.True(run.OnGpu);
        Assert.True(_state.Gpu(Identity).Probes[UpscaleGpu.ProbeKey(Key, UpscaleModelId.Maki2x)].Ok);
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

        Assert.Equal(UpscaleProbe.WrongOutput, _state.Gpu(Identity).Unusable[Key].Reason);
        Verified(600, 300);
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, width: 600, height: 300));
    }

    [Fact]
    public async Task Failures_on_older_weights_or_a_retired_model_do_not_count_toward_the_limit()
    {
        Listed();
        Probed();
        var (engines, gpu) = New();
        var stale = new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.WrongOutput, Model: "older-weights");
        _state.SetGpuShape(Identity, $"{Key}|maki-2x-hq|176x196", stale);
        _state.SetGpuShape(Identity, $"{Key}|maki-2x|220x256", stale);
        var (cw, ch) = UpscaleGpu.Shape(Maki, 1000, 1400);
        _probe.Failures[$"verify|maki-2x|{cw}x{ch}"] = UpscaleProbe.WrongOutput;

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, width: 1000, height: 1400));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(_state.Gpu(Identity).Unusable.ContainsKey(Key));
    }

    [Fact]
    public void Two_worker_crashes_in_a_day_mark_the_device_unusable_and_a_third_day_starts_over()
    {
        Ready();
        var (engines, _) = New();
        var choice = Choose(engines);

        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("exited", worker: "w1")));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("exited", worker: "w2")));
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        Assert.Equal(UpscaleGpu.Crashed, _state.Gpu(Identity).Unusable[Key].Reason);

        // A worker that could not start for want of a runtime is not a crash; other errors are the page's own.
        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("no runtime", crash: false)));
        Assert.False(engines.Failed(Maki, choice, new InvalidDataException("model")));
        Assert.Equal(2, _state.Gpu(Identity).Crashes[Key].Count);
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

        Assert.Single(_state.Gpu(Identity).Crashes[Key]);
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
        var uhd = new UpscaleGpuDevice("GPU.0", "Intel UHD", UpscaleGpuDevice.Integrated, IntelGpuDevices.IntegratedAddress);
        var arc = new UpscaleGpuDevice("GPU.1", "Intel Arc", UpscaleGpuDevice.Discrete, GpuTestKit.Discrete.PciAddress);
        Listed(uhd, arc);
        foreach (var device in new[] { uhd, arc })
        {
            Probed(device: UpscaleGpu.DeviceKey(device));
            Verified(device: UpscaleGpu.DeviceKey(device));
        }

        _probe.GpuDevices.Clear();
        _probe.GpuDevices.AddRange(_state.Gpu(Identity).Devices!.Devices);
        var (engines, gpu) = New();

        Assert.Equal(expected, Choose(engines, setting).Device);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        Listed(uhd);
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
        var candidate = _probe.Requests.Where((r, i) => _probe.Environments[i]?["OCL_ICD_VENDORS"].Contains("next", StringComparison.Ordinal) == true)
            .ToList();
        var (w1, h1) = UpscaleGpu.Shape(Maki, 300, 513);
        var (w2, h2) = UpscaleGpu.Shape(Maki, 784, 1145);
        Assert.Equal(new[] { "devices", "ovgpu|maki-2x", "verify" }.Order(),
            candidate.Select(r => FakeProbe.KeyOf(r).Split('|')[0] == "verify" ? "verify" : FakeProbe.KeyOf(r)).Order());
        var verify = Assert.Single(candidate, r => r.Kind == UpscaleProbeRequest.VerifyKind);
        Assert.Equal(new[] { $"{w1}x{h1}", $"{w2}x{h2}" }.Order(), verify.Shapes!.Select(s => $"{s[0]}x{s[1]}").Order());

        // The new runtime keeps what it was probed with, so its first page needs nothing more.
        var view = _state.Gpu("intel:27.1.1-igc2.44.1");
        Assert.True(view.Devices!.Ok);
        Assert.Equal(2, view.Shapes.Count);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
    }

    [Fact]
    public async Task Once_the_engine_probe_passed_every_gpu_shape_is_checked_ahead_while_the_device_is_quiet()
    {
        Ready();
        var (engines, gpu) = New();
        gpu.PrewarmQuiet = TimeSpan.Zero;
        gpu.PrewarmPoll = TimeSpan.FromMilliseconds(10);

        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);

        var expected = UpscaleGpu.PrewarmShapes().Select(s => UpscaleGpu.ShapeKey(Key, UpscaleModelId.Maki2x, s.Width, s.Height)).ToList();
        await WaitFor(() => expected.All(_state.Gpu(Identity).Shapes.ContainsKey));
        Assert.All(expected, key => Assert.True(_state.Gpu(Identity).Shapes[key].Ok));
        var verifies = _probe.Requests.Where(r => r.Kind == UpscaleProbeRequest.VerifyKind).ToList();
        var checkedShapes = verifies.SelectMany(r => r.Shapes ?? [[r.ContextWidth, r.ContextHeight]]).Select(s => $"{s[0]}x{s[1]}").ToList();
        Assert.Equal(expected.Count - 1, checkedShapes.Count);
        Assert.Equal(checkedShapes.Count, checkedShapes.Distinct().Count());
        Assert.All(verifies, r => Assert.True(r.Shapes is null || r.Shapes.Count <= UpscaleGpu.PrewarmBatch));
        Assert.All(verifies, r => Assert.Equal(2, r.Threads));

        // A page of any size now takes the GPU at once.
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines, width: 720, height: 52).Kind);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines, width: 720, height: 4111).Kind);
    }

    [Fact]
    public async Task The_engine_probe_that_passes_checks_every_shape_at_once_in_one_child()
    {
        Listed();
        var (engines, gpu) = New();

        Assert.Equal(UpscaleEngineKind.OnnxCpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        var verify = Assert.Single(_probe.Requests, r => r.Kind == UpscaleProbeRequest.VerifyKind);
        Assert.Equal(UpscaleGpu.PrewarmShapes().Select(s => $"{s.Width}x{s.Height}"), verify.Shapes!.Select(s => $"{s[0]}x{s[1]}"));
        Assert.Equal(80, verify.ExpectedSeconds);
        Assert.All(UpscaleGpu.PrewarmShapes(),
            s => Assert.True(_state.Gpu(Identity).Shapes[UpscaleGpu.ShapeKey(Key, UpscaleModelId.Maki2x, s.Width, s.Height)].Ok));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines, width: 720, height: 52).Kind);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines, width: 1080, height: 1500).Kind);
    }

    [Fact]
    public async Task A_shape_the_batch_finds_wrong_runs_on_the_cpu_and_the_rest_on_the_gpu()
    {
        Listed();
        _probe.WrongShapes.Add("280x96");
        var (engines, gpu) = New();

        Choose(engines);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        var view = _state.Gpu(Identity);
        Assert.Equal(UpscaleProbe.WrongOutput, view.Shapes[UpscaleGpu.ShapeKey(Key, UpscaleModelId.Maki2x, 280, 96)].Reason);
        Assert.False(view.Unusable.ContainsKey(Key));
        Assert.Equal(UpscaleEngineKind.OnnxCpu, Choose(engines, width: 720, height: 52).Kind);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines, width: 720, height: 1500).Kind);
    }

    [Fact]
    public async Task A_shape_checked_ahead_never_sends_a_page_to_the_cpu()
    {
        Ready();
        var (engines, gpu) = New();
        gpu.PrewarmQuiet = TimeSpan.FromDays(1);
        gpu.PrewarmPoll = TimeSpan.FromMilliseconds(10);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.HoldNext = held;

        gpu.PrewarmQuiet = TimeSpan.Zero;
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(gpu.DeviceProbing(Key));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
    }

    [Fact]
    public async Task A_page_waiting_on_a_shape_stops_a_check_ahead_of_another_and_goes_first()
    {
        Ready();
        var (engines, gpu) = New();
        gpu.PrewarmQuiet = TimeSpan.FromDays(1);
        gpu.PrewarmPoll = TimeSpan.FromMilliseconds(10);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.HoldNext = held;
        gpu.PrewarmQuiet = TimeSpan.Zero;
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var aheadOf = FakeProbe.KeyOf(_probe.Requests[^1]);

        var (w, h) = UpscaleGpu.Shape(Maki, 720, 52);
        Assert.NotEqual($"verify|maki-2x|{w}x{h}", aheadOf);
        Assert.Equal(UpscaleEngineKind.OnnxCpu, Choose(engines, width: 720, height: 52).Kind);

        await WaitFor(() => _state.Gpu(Identity).Shapes.ContainsKey(UpscaleGpu.ShapeKey(Key, UpscaleModelId.Maki2x, w, h)));
        var keys = _probe.Requests.Select(FakeProbe.KeyOf).ToList();
        Assert.Equal($"verify|maki-2x|{w}x{h}", keys[keys.IndexOf(aheadOf) + 1]);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines, width: 720, height: 52).Kind);
    }

    [Fact]
    public async Task A_page_on_the_device_stops_a_check_ahead_which_stores_nothing_and_runs_again_once_quiet()
    {
        Ready();
        var (engines, gpu) = New();
        gpu.PrewarmQuiet = TimeSpan.FromDays(1);
        gpu.PrewarmPoll = TimeSpan.FromMilliseconds(10);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.HoldNext = held;
        gpu.PrewarmQuiet = TimeSpan.Zero;
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopped = _probe.Requests[^1];
        var key = UpscaleGpu.ShapeKey(Key, UpscaleModelId.Maki2x, stopped.ContextWidth, stopped.ContextHeight);
        gpu.PrewarmQuiet = TimeSpan.FromDays(1);

        var gate = gpu.DeviceGate(Key);
        Assert.True(gate.TryEnterPage());
        Assert.False(_state.Gpu(Identity).Shapes.ContainsKey(key));
        gate.ExitPage();

        gpu.PrewarmQuiet = TimeSpan.Zero;
        await WaitFor(() => _state.Gpu(Identity).Shapes.ContainsKey(key));
        Assert.True(_state.Gpu(Identity).Shapes[key].Ok);
        Assert.Equal(2, _probe.Requests.Count(r => FakeProbe.KeyOf(r) == FakeProbe.KeyOf(stopped)));
    }

    [Fact]
    public async Task Turning_the_gpu_off_stops_a_check_ahead_that_is_running()
    {
        Ready();
        var (engines, gpu) = New();
        gpu.PrewarmQuiet = TimeSpan.FromDays(1);
        gpu.PrewarmPoll = TimeSpan.FromMilliseconds(10);
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.HoldNext = held;
        gpu.PrewarmQuiet = TimeSpan.Zero;
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = _probe.Requests.Count;

        gpu.SettingsSaved(Options("cpu"));

        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);
        Assert.Equal(before, _probe.Requests.Count);
    }

    [Fact]
    public async Task Nothing_is_checked_ahead_before_the_device_has_been_quiet()
    {
        Ready();
        var (engines, gpu) = New();
        gpu.PrewarmPoll = TimeSpan.FromMilliseconds(10);

        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);

        Assert.DoesNotContain(_probe.Requests, r => r.Kind == UpscaleProbeRequest.VerifyKind);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "Timed out waiting.");
            await Task.Delay(20);
        }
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
        var release = HoldFirstProbe();
        var (engines, gpu) = New();
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);

        release.SetResult();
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

    [Fact]
    public void A_crash_on_a_runtime_no_longer_in_use_is_not_counted_against_the_new_one()
    {
        Ready();
        var (engines, _) = New();
        var choice = Choose(engines);
        Assert.Equal(Identity, choice.Runtime);

        _gpuRuntime.Current = FakeGpuRuntime.Folder(_dir, "other");
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));

        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("exited", worker: "w1")));
        Assert.True(engines.Failed(Maki, choice, new GpuWorkerException("exited", worker: "w2")));
        Assert.Empty(_state.Gpu("folder:other").Crashes);
        Assert.Empty(_state.Gpu("folder:other").Unusable);
    }

    [Fact]
    public void Crashes_count_per_device_and_once_per_worker()
    {
        var arc = new UpscaleGpuDevice("GPU.0", "Intel Arc", UpscaleGpuDevice.Discrete, "0000:03:00.0");
        var twin = arc with { Id = "GPU.1", Pci = "0000:04:00.0" };
        _sysfs = [GpuTestKit.Discrete, GpuTestKit.Discrete with { RenderNode = "/dev/dri/renderD129", PciAddress = "0000:04:00.0" }];
        Listed(arc, twin);
        var (engines, _) = New();
        var onArc = EngineChoice.Gpu(arc.Id, arc.Name, UpscaleGpu.DeviceKey(arc), Identity);
        var onTwin = EngineChoice.Gpu(twin.Id, twin.Name, UpscaleGpu.DeviceKey(twin), Identity);

        // Four pages saw one worker die, then the other card's worker died once.
        for (var i = 0; i < 4; i++)
        {
            engines.Failed(Maki, onArc, new GpuWorkerException("exited", worker: "a1"));
        }

        engines.Failed(Maki, onTwin, new GpuWorkerException("exited", worker: "b1"));

        var view = _state.Gpu(Identity);
        Assert.Equal((1, 1), (view.Crashes["0000:03:00.0"].Count, view.Crashes["0000:04:00.0"].Count));
        Assert.Empty(view.Unusable);

        engines.Failed(Maki, onArc, new GpuWorkerException("exited", worker: "a2"));
        Assert.Equal([UpscaleGpu.DeviceKey(arc)], _state.Gpu(Identity).Unusable.Keys);
    }

    [Fact]
    public async Task Results_follow_the_card_by_pci_address_when_openvino_lists_two_identical_cards_in_another_order()
    {
        var first = new UpscaleGpuDevice("GPU.0", "Intel Arc", UpscaleGpuDevice.Discrete, "0000:03:00.0");
        var second = new UpscaleGpuDevice("GPU.1", "Intel Arc", UpscaleGpuDevice.Discrete, "0000:04:00.0");
        var other = GpuTestKit.Discrete with { RenderNode = "/dev/dri/renderD129", PciAddress = "0000:04:00.0" };
        _sysfs = [GpuTestKit.Discrete, other];
        Listed(first, second);
        Probed(device: "0000:03:00.0");
        Verified(device: "0000:03:00.0");
        var (engines, gpu) = New();
        _probe.GpuDevices.Clear();
        _probe.GpuDevices.AddRange([first, second]);

        var choice = Choose(engines);
        Assert.Equal(("GPU.0", "0000:03:00.0"), (choice.Device, choice.DeviceKey));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        // OpenVINO numbers the cards the other way round: the checked card is GPU.1 now and keeps its results.
        Listed(first with { Id = "GPU.1" }, second with { Id = "GPU.0" });
        var moved = Choose(engines);
        Assert.Equal(("GPU.1", "0000:03:00.0"), (moved.Device, moved.DeviceKey));

        // Listed first, the card never checked is checked before a page runs on it.
        Listed(second with { Id = "GPU.0" }, first with { Id = "GPU.1" });
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        var run = Assert.Single(_probe.Requests, r => r.Kind == UpscaleProbeRequest.RunKind);
        Assert.Equal("GPU.0", run.Device);
        Assert.True(_state.Gpu(Identity).Probes.ContainsKey(UpscaleGpu.ProbeKey("0000:04:00.0", UpscaleModelId.Maki2x)));

        // The checked card cannot be opened any more: the list is taken again.
        _sysfs = [GpuTestKit.Discrete with { NoAccess = true }, other];
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpscaleGpu.SysfsSignature(_sysfs), _state.Gpu(Identity).Devices!.Sysfs);
    }

    [Fact]
    public void A_device_with_no_pci_address_is_used_only_when_it_is_the_one_gpu_the_system_lists()
    {
        var bare = new UpscaleGpuDevice("GPU.0", "Intel Arc", UpscaleGpuDevice.Discrete);
        Assert.Single(UpscaleGpu.Openable([bare], [GpuTestKit.Discrete]));
        Assert.Empty(UpscaleGpu.Openable([bare], [GpuTestKit.Discrete with { NoAccess = true }]));
        Assert.Empty(UpscaleGpu.Openable([bare], [GpuTestKit.Discrete, GpuTestKit.Integrated]));
        Assert.Empty(UpscaleGpu.Openable([GpuTestKit.DiscreteDevice with { Pci = "0000:09:00.0" }], [GpuTestKit.Discrete]));
    }

    [Theory]
    [InlineData("discrete", UpscaleGpuDevice.Discrete)]
    [InlineData(" DISCRETE ", UpscaleGpuDevice.Discrete)]
    [InlineData("integrated", UpscaleGpuDevice.Integrated)]
    [InlineData("", UpscaleGpuDevice.Integrated)]
    [InlineData("unknown", UpscaleGpuDevice.Integrated)]
    [InlineData(null, UpscaleGpuDevice.Integrated)]
    public void Only_an_explicit_discrete_report_is_discrete(string? reported, string expected) =>
        Assert.Equal(expected, UpscaleProbe.DeviceType(reported));

    [Theory]
    [InlineData("{domain: 0 bus: 3 device: 0x0 function: 0}", "0000:03:00.0")]
    [InlineData("{domain: 0 bus: 26 device: 0x1f function: 7}", "0000:1a:1f.7")]
    [InlineData("{domain: 1, bus: 0, device: 0x2, function: 0}", "0001:00:02.0")]
    [InlineData("", null)]
    [InlineData("not available", null)]
    [InlineData(null, null)]
    public void The_pci_address_is_read_as_sysfs_writes_it(string? info, string? expected) =>
        Assert.Equal(expected, UpscaleProbe.PciAddress(info));

    [Fact]
    public async Task A_failed_devices_probe_is_tried_again_after_a_back_off()
    {
        _probe.Failures["devices"] = UpscaleProbe.TimedOut;
        var (engines, gpu) = New();
        var now = DateTimeOffset.UtcNow;
        gpu.Now = () => now;

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        var failed = _state.Gpu(Identity).Devices!;
        Assert.Equal((false, 1, now + TimeSpan.FromHours(1)), (failed.Ok, failed.Attempts, failed.RetryAfter));

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(_probe.Requests);

        now = now.AddHours(2);
        _probe.Failures.Clear();
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, _probe.Requests.Count);
        Assert.True(_state.Gpu(Identity).Devices!.Ok);
    }

    [Fact]
    public async Task A_candidate_whose_probe_times_out_is_not_rejected_and_is_tried_again_later()
    {
        Ready();
        _gpuRuntime.Candidate = FakeGpuRuntime.Folder(_dir, "next", "27.1.1-igc2.44.1");
        _probe.FailFor = (request, environment) =>
            FakeProbe.KeyOf(request) == "ovgpu|maki-2x" && environment?["OCL_ICD_VENDORS"].Contains("next", StringComparison.Ordinal) == true
                ? UpscaleProbe.TimedOut
                : null;
        var (engines, gpu) = New();
        var now = DateTimeOffset.UtcNow;
        gpu.Now = () => now;

        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_gpuRuntime.Rejected);
        Assert.Empty(_gpuRuntime.Promoted);
        Assert.Equal("folder:current", _gpuRuntime.Current!.Identity);

        // Within the back-off it is not tried again; after it, it is, and passes.
        now = now.AddMinutes(30);
        Choose(engines);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_gpuRuntime.Promoted);
        now = now.AddHours(1);
        _probe.FailFor = null;
        Choose(engines);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["27.1.1-igc2.44.1"], _gpuRuntime.Promoted);
    }

    [Fact]
    public async Task While_a_probe_has_the_device_pages_go_to_the_cpu_at_once()
    {
        Ready();
        var (engines, gpu) = New();
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _probe.HoldNextRegardless = (started, release);
        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines, width: 784, height: 1145));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EngineChoice.OnnxRuntime, Choose(engines));
        release.SetResult();
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, Choose(engines).Kind);
    }

    [Fact]
    public void Saving_the_settings_with_upscaling_off_reads_no_gpu()
    {
        var (_, gpu) = New();

        gpu.SettingsSaved(Options() with { Enabled = false });

        Assert.Equal(0, _scans);
        Assert.Empty(_gpuRuntime.InstallRequests);
    }

    [Fact]
    public async Task Dual_variant_pro_requires_both_bw_and_colour_on_gpu_and_settings_save_probes_both()
    {
        Listed();
        var pro = _catalog.Get(UpscaleModelId.Maki2xPro);
        var bw = pro.ForPage(grey: true);
        var colour = pro.ForPage(grey: false);
        var options = Options("gpu:discrete") with { Models = [UpscaleModelId.Maki2x, UpscaleModelId.Maki2xPro] };
        var (engines, gpu) = New();

        // Only B&W passing is not enough for RunsOnGpu or Status to report GPU.
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(Key, bw.RuntimeKey), new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: Model));
        var (bwW, bwH) = UpscaleGpu.Shape(bw, UpscaleSamplePage.Width, UpscaleSamplePage.Height);
        _state.SetGpuShape(Identity, UpscaleGpu.ShapeKey(Key, bw.RuntimeKey, bwW, bwH), new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: Model));

        Assert.False(engines.RunsOnGpu(pro, options));
        Assert.Equal(UpscaleEngineKind.OnnxCpu, engines.Status(options, [pro]).Models.Single().Choice.Kind);

        // Saving settings on a GPU with Maki 2x Pro enabled probes and verifies the missing colour variant (296x296) too.
        engines.SettingsSaved(options, [pro]);
        await gpu.Probing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(_probe.Requests, r => r.Kind == UpscaleProbeRequest.RunKind && r.Model == colour.RuntimeKey);
        Assert.Contains(_probe.Requests, r => r.Kind == UpscaleProbeRequest.VerifyKind && r.Model == colour.RuntimeKey
            && (r.Shapes?.Any(s => s[0] == 296 && s[1] == 296) == true || (r.ContextWidth == 296 && r.ContextHeight == 296)));
        Assert.True(engines.RunsOnGpu(pro, options));
        Assert.Equal(UpscaleEngineKind.OpenVinoGpu, engines.Status(options, [pro]).Models.Single().Choice.Kind);

        // If the colour variant later fails, both RunsOnGpu and Status drop back off the GPU.
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(Key, colour.RuntimeKey),
            new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.WrongOutput, Model: Model));
        Assert.False(engines.RunsOnGpu(pro, options));
        Assert.Equal(UpscaleEngineKind.OnnxCpu, engines.Status(options, [pro]).Models.Single().Choice.Kind);
    }
}
