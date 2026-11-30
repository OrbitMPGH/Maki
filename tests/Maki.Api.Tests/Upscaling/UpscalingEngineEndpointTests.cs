using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// The engine half of <see cref="UpscalingController"/>: the device and CPU engine settings, <c>StatusDto.Engine</c> read
/// from stored results with a fake GPU runtime, fake sysfs and a fake probe, and the calibrate and GPU runtime actions.
/// Nothing is probed, downloaded or started.
/// </summary>
public sealed class UpscalingEngineEndpointTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string ArcName = "Intel(R) Arc(TM) A310 LP Graphics (dGPU)";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-engine-endpoint-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new FakeAppSettings()
        .Set(SettingKeys.UpscalingEnabled, "true")
        .Set(SettingKeys.UpscalingModels, "span-s")
        .Set(SettingKeys.UpscalingThreads, "2");
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly UpscaleModelStore _store;
    private readonly UpscaleCache _cache;
    private readonly UpscaleQueue _queue = new();
    private readonly UpscaleEngineState _state;
    private readonly FakeProbe _probe = new();
    private readonly FakeGpuRuntime _gpuRuntime;
    private readonly string _modelFile;
    private readonly List<IDisposable> _owned = [];
    private IReadOnlyList<IntelGpu> _sysfs = [GpuTestKit.Discrete];

    public UpscalingEngineEndpointTests()
    {
        var paths = new AppPaths(Path.Combine(_dir, "config"));
        _store = UpscaleTestKit.StoreWithSpanS(paths, _settings, _catalog);
        _cache = new UpscaleCache(paths, _settings, NullLogger<UpscaleCache>.Instance);
        _state = new UpscaleEngineState(Path.Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => "Test CPU | 0-15 | max",
            NullLogger.Instance);
        _gpuRuntime = new FakeGpuRuntime(_dir);
        _modelFile = Path.Combine(_dir, "model.onnx");
        File.Copy(UpscaleFixture.IdentityModelPath, _modelFile);
    }

    public void Dispose()
    {
        foreach (var owned in _owned)
        {
            owned.Dispose();
        }

        UpscaleTestKit.TryDelete(_dir);
    }

    private OpenVinoRuntime Runtime(bool available)
    {
        var library = Path.Combine(_dir, available ? "openvino" : "no-openvino");
        Directory.CreateDirectory(library);
        if (available)
        {
            File.WriteAllText(Path.Combine(library, OpenVinoNative.FileName), "");
        }

        return new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
    }

    private UpscaleEngines Engines(bool openVino = true, string? engineVariable = null, string? gpuVariable = null)
    {
        var runtime = Runtime(openVino);
        var gpu = new UpscaleGpu(_gpuRuntime, _state, _probe, runtime, _ => _modelFile, () => _sysfs, gpuVariable, engineVariable,
            NullLogger.Instance) { CacheFor = TimeSpan.Zero };
        _owned.Add(gpu);
        return new UpscaleEngines(runtime, NullLogger<UpscaleEngines>.Instance, engineVariable, null, _state, null, _ => _modelFile, gpu: gpu);
    }

    private UpscalingController Admin(UpscaleEngines? engines = null)
    {
        var upscaler = new OnnxPageUpscaler(_catalog, _store, _settings, NullLogger<OnnxPageUpscaler>.Instance, engines);
        _owned.Add(upscaler);
        return new UpscalingController(_settings, _catalog, _store, upscaler, _cache, _queue, new TestLocalizer(), engines: engines);
    }

    private static UpscalingController.StatusDto Status(IActionResult result) =>
        Assert.IsType<UpscalingController.StatusDto>(Assert.IsType<OkObjectResult>(result).Value);

    private static string Code(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value, Web).GetProperty("code").GetString()!;

    private string Identity => _gpuRuntime.Current!.Identity;

    /// <summary>The discrete card listed as OpenVINO names it, its engine probe passed for span-s and one page shape verified.</summary>
    private void GpuReady()
    {
        var model = ModelFingerprint.Of(_modelFile)!;
        var device = GpuTestKit.DiscreteDevice with { Name = ArcName };
        _state.SetGpuDevices(Identity, new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature(_sysfs), [device]));
        var key = UpscaleGpu.DeviceKey(device);
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(key, UpscaleModelId.SpanS), new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: model));
        var (width, height) = UpscaleGpu.Shape(_catalog.Get(UpscaleModelId.SpanS), 300, 513);
        _state.SetGpuShape(Identity, UpscaleGpu.ShapeKey(key, UpscaleModelId.SpanS, width, height),
            new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: model));
    }

    private static UpscalingController.SaveSettingsRequest Request(string? device = null, string? cpuEngine = null) =>
        new(true, ["span-s"], 2, 1024, Device: device, CpuEngine: cpuEngine);

    [Fact]
    public async Task The_device_and_cpu_engine_save_and_read_back()
    {
        var saved = Status(await Admin().Save(Request("gpu:integrated", "openvino"), default));

        Assert.Equal(("gpu:integrated", "openvino"), (saved.Settings.Device, saved.Settings.CpuEngine));
        Assert.Equal("gpu:integrated", await _settings.GetAsync(SettingKeys.UpscalingDevice));
        Assert.Equal("openvino", await _settings.GetAsync(SettingKeys.UpscalingCpuEngine));
        var read = Status(await Admin().Status(default));
        Assert.Equal(("gpu:integrated", "openvino"), (read.Settings.Device, read.Settings.CpuEngine));
    }

    [Fact]
    public async Task Unset_they_read_as_automatic()
    {
        var read = Status(await Admin().Status(default));

        Assert.Equal(("auto", "auto"), (read.Settings.Device, read.Settings.CpuEngine));
    }

    [Fact]
    public async Task Null_leaves_the_stored_values_alone()
    {
        _settings.Set(SettingKeys.UpscalingDevice, "cpu").Set(SettingKeys.UpscalingCpuEngine, "onnxruntime");

        var saved = Status(await Admin().Save(Request(), default));

        Assert.Equal(("cpu", "onnxruntime"), (saved.Settings.Device, saved.Settings.CpuEngine));
        Assert.Equal("cpu", await _settings.GetAsync(SettingKeys.UpscalingDevice));
    }

    [Theory]
    [InlineData("gpu", null)]
    [InlineData("GPU:discrete", null)]
    [InlineData("", null)]
    [InlineData(null, "tensorrt")]
    [InlineData(null, "")]
    public async Task A_bad_device_or_cpu_engine_is_refused(string? device, string? cpuEngine)
    {
        _settings.Set(SettingKeys.UpscalingDevice, "cpu");

        var result = await Admin().Save(Request(device, cpuEngine), default);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("error.upscaling.invalidDevice", Code(result));
        Assert.Equal("cpu", await _settings.GetAsync(SettingKeys.UpscalingDevice));
        Assert.Null(await _settings.GetAsync(SettingKeys.UpscalingCpuEngine));
    }

    [Fact]
    public async Task Without_openvino_the_engine_is_onnx_runtime_and_no_gpu_is_listed()
    {
        var engine = Status(await Admin(Engines(openVino: false)).Status(default)).Engine;

        Assert.False(engine.OpenVino);
        Assert.Null(engine.Forced);
        Assert.Empty(engine.Gpus);
        Assert.Null(engine.GpuRuntime);
        Assert.Equal("idle", engine.Calibration);
        var model = Assert.Single(engine.Models);
        Assert.Equal(("span-s", "onnxruntime", "CPU", (int?)null, (bool?)null), (model.Model, model.Engine, model.Device, model.Streams, model.Pinned));
        Assert.Null(model.Measured);
    }

    [Fact]
    public async Task Without_the_engines_the_status_still_has_an_engine()
    {
        var engine = Status(await Admin().Status(default)).Engine;

        Assert.False(engine.OpenVino);
        Assert.Empty(engine.Models);
    }

    [Fact]
    public async Task A_ready_gpu_is_named_and_runs_the_model_and_reading_it_schedules_nothing()
    {
        _sysfs = [GpuTestKit.Discrete, GpuTestKit.Integrated with { NoAccess = true }];
        GpuReady();

        var engine = Status(await Admin(Engines()).Status(default)).Engine;

        Assert.True(engine.OpenVino);
        Assert.Equal(
            [new UpscalingController.GpuDto("discrete", ArcName, null), new UpscalingController.GpuDto("integrated", null, "noAccess")],
            engine.Gpus);
        Assert.Equal("installed", engine.GpuRuntime!.State);
        var model = Assert.Single(engine.Models);
        Assert.Equal(("openvino-gpu", ArcName), (model.Engine, model.Device));
        Assert.Empty(_probe.Requests);
        Assert.Empty(_gpuRuntime.InstallRequests);
    }

    [Fact]
    public async Task A_gpu_not_listed_yet_runs_nothing_and_has_no_name_or_problem()
    {
        _gpuRuntime.Current = null;

        var engine = Status(await Admin(Engines()).Status(default)).Engine;

        Assert.Equal([new UpscalingController.GpuDto("discrete", null, null)], engine.Gpus);
        Assert.Equal("missing", engine.GpuRuntime!.State);
        Assert.Equal("onnxruntime", Assert.Single(engine.Models).Engine);
        Assert.Empty(_probe.Requests);
        Assert.Empty(_gpuRuntime.InstallRequests);
    }

    [Fact]
    public async Task On_the_cpu_setting_the_runtime_is_not_needed()
    {
        _gpuRuntime.Current = null;
        _settings.Set(SettingKeys.UpscalingDevice, "cpu");

        var engine = Status(await Admin(Engines()).Status(default)).Engine;

        Assert.Equal("notNeeded", engine.GpuRuntime!.State);
        Assert.Equal([false], _gpuRuntime.SnapshotsNeeded);
    }

    [Fact]
    public async Task A_device_list_without_a_sysfs_gpu_is_no_driver()
    {
        _state.SetGpuDevices(Identity, new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature(_sysfs),
            [GpuTestKit.DiscreteDevice with { Pci = "0000:09:00.0" }]));

        var engine = Status(await Admin(Engines()).Status(default)).Engine;

        Assert.Equal("noDriver", Assert.Single(engine.Gpus).Problem);
    }

    [Theory]
    [InlineData(UpscaleGpu.Crashed, "crashed")]
    [InlineData(UpscaleProbe.WrongOutput, "wrongOutput")]
    public async Task A_device_marked_unusable_names_why(string reason, string problem)
    {
        GpuReady();
        _state.SetGpuUnusable(Identity, GpuTestKit.DiscreteKey, new UpscaleGpuUnusable(reason, DateTimeOffset.UtcNow));

        var engine = Status(await Admin(Engines()).Status(default)).Engine;

        Assert.Equal(problem, Assert.Single(engine.Gpus).Problem);
        Assert.Equal("onnxruntime", Assert.Single(engine.Models).Engine);
    }

    [Fact]
    public async Task A_failed_engine_probe_on_every_model_is_the_gpus_problem()
    {
        GpuReady();
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(GpuTestKit.DiscreteKey, UpscaleModelId.SpanS),
            new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.TimedOut, Model: ModelFingerprint.Of(_modelFile)));

        var engine = Status(await Admin(Engines()).Status(default)).Engine;

        Assert.Equal("timedOut", Assert.Single(engine.Gpus).Problem);
    }

    [Fact]
    public async Task The_gpu_variable_lists_every_gpu_as_disabled_with_no_runtime()
    {
        var engine = Status(await Admin(Engines(gpuVariable: "0")).Status(default)).Engine;

        Assert.Equal([new UpscalingController.GpuDto("discrete", null, "disabled")], engine.Gpus);
        Assert.Null(engine.GpuRuntime);
    }

    [Theory]
    [InlineData("openvino")]
    [InlineData("onnxruntime")]
    public async Task The_engine_variable_is_reported_as_forced(string variable)
    {
        var engine = Status(await Admin(Engines(engineVariable: variable)).Status(default)).Engine;

        Assert.Equal(variable, engine.Forced);
        Assert.True(engine.OpenVino);
    }

    [Fact]
    public async Task Calibrate_forgets_the_cpu_failures_and_calibrations_and_keeps_passed_probes()
    {
        var model = ModelFingerprint.Of(_modelFile);
        _state.SetProbe("ovcpu|maki-2x|s2|nopin", new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleEngineState.CrashedServer, Model: model));
        _state.SetProbe("ovcpu|maki-2x|s2|pin", new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: model));
        _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(2, model, "ort", new Dictionary<string, double> { ["ort"] = 10 },
            DateTimeOffset.UtcNow));

        Assert.IsType<OkObjectResult>(await Admin(Engines()).Calibrate(default));

        Assert.Null(_state.Probe("ovcpu|maki-2x|s2|nopin"));
        Assert.NotNull(_state.Probe("ovcpu|maki-2x|s2|pin"));
        Assert.Null(_state.Calibration(UpscaleModelId.Maki2x));
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("gpu:discrete")]
    public async Task Removing_the_gpu_runtime_is_refused_while_a_gpu_would_be_used(string device)
    {
        _settings.Set(SettingKeys.UpscalingDevice, device);

        var result = await Admin(Engines()).RemoveGpuRuntime(default);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("error.upscaling.gpuRuntimeInUse", Code(result));
        Assert.Equal(0, _gpuRuntime.Removed);
    }

    [Fact]
    public async Task On_the_cpu_setting_the_gpu_runtime_is_removed()
    {
        _settings.Set(SettingKeys.UpscalingDevice, "cpu");

        Assert.IsType<OkObjectResult>(await Admin(Engines()).RemoveGpuRuntime(default));

        Assert.Equal(1, _gpuRuntime.Removed);
    }

    [Fact]
    public async Task A_remove_the_runtime_refuses_is_reported()
    {
        _settings.Set(SettingKeys.UpscalingDevice, "cpu");
        _gpuRuntime.RemoveAnswer = false;

        var result = await Admin(Engines()).RemoveGpuRuntime(default);

        Assert.Equal("error.upscaling.gpuRuntimeInUse", Code(result));
    }

    [Fact]
    public async Task Install_starts_now_only_with_an_intel_gpu()
    {
        Assert.IsType<OkObjectResult>(await Admin(Engines()).InstallGpuRuntime(default));
        Assert.Equal(1, _gpuRuntime.TriedAgain);

        _sysfs = [];
        await Admin(Engines()).InstallGpuRuntime(default);
        Assert.Equal(1, _gpuRuntime.TriedAgain);
    }

    [Fact]
    public void Display_names_drop_trademarks_and_the_kind()
    {
        Assert.Equal("Intel Arc A310 LP", UpscaleGpu.DisplayName(ArcName));
        Assert.Equal("Intel UHD 770", UpscaleGpu.DisplayName("Intel(R) UHD Graphics 770 (iGPU)"));
        Assert.Equal("Test GPU", UpscaleGpu.DisplayName("Test GPU"));
    }

    [Fact]
    public async Task An_install_from_before_setup_reads_as_not_run_and_keeps_its_settings()
    {
        _settings.Set(SettingKeys.UpscalingDevice, "auto");

        var status = Status(await Admin(Engines()).Status(default));

        Assert.Equal(UpscaleSetup.StateNotRun, status.Setup.State);
        Assert.Null(status.Setup.Device);
        Assert.Equal(("auto", "auto"), (status.Settings.Device, status.Settings.CpuEngine));
    }

    [Fact]
    public async Task Applying_setup_turns_it_on_resets_the_engine_and_keeps_threads()
    {
        _settings.Set(SettingKeys.UpscalingEnabled, "false").Set(SettingKeys.UpscalingCpuEngine, "openvino");

        var status = Status(await Admin(Engines()).ApplySetup(new UpscalingController.SetupApplyRequest("cpu", ["span-s"]), default));

        Assert.Equal((UpscaleSetup.StateDone, "cpu"), (status.Setup.State, status.Setup.Device));
        Assert.True(status.Settings.Enabled);
        Assert.Equal(("cpu", "auto", 2), (status.Settings.Device, status.Settings.CpuEngine, status.Settings.Threads));
        Assert.Equal("span-s", status.Setup.DefaultModel);
    }

    [Theory]
    [InlineData("auto", "span-s")]
    [InlineData("cpu", "")]
    public async Task A_bad_setup_is_refused(string device, string model)
    {
        var result = await Admin(Engines()).ApplySetup(new UpscalingController.SetupApplyRequest(device, model == "" ? [] : [model]), default);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await _settings.GetAsync(SettingKeys.UpscalingSetup));
    }

    private async Task<GpuSetupStage> Stage(UpscaleEngines engines, int width = 300, int height = 513)
    {
        var options = (await UpscaleOptions.LoadAsync(_settings, default)) with { Device = "gpu:discrete" };
        return engines.Gpu!.SetupStage(_catalog.Get(UpscaleModelId.SpanS), new GpuPage(options, width, height));
    }

    [Fact]
    public async Task Setup_reads_how_far_the_gpu_checks_got()
    {
        var engines = Engines();
        Assert.Equal(new GpuSetupStage(GpuSetupStage.Devices), await Stage(engines));

        GpuReady();
        Assert.Equal(new GpuSetupStage(GpuSetupStage.Ready, null, ArcName), await Stage(engines));
        Assert.Equal(new GpuSetupStage(GpuSetupStage.Verify, null, ArcName), await Stage(engines, 1000, 1400));
        Assert.Empty(_probe.Requests);
    }

    [Fact]
    public async Task Setup_reads_why_the_gpu_cannot_be_used()
    {
        _gpuRuntime.Current = null;
        Assert.Equal(GpuSetupStage.Runtime, (await Stage(Engines())).Step);

        _sysfs = [GpuTestKit.Discrete with { NoAccess = true }];
        Assert.Equal(GpuSetupStage.Failed(GpuSetupStage.Devices, UpscaleGpu.NoAccess), await Stage(Engines()));

        _sysfs = [];
        Assert.Equal(GpuSetupStage.Failed(GpuSetupStage.Devices, UpscaleGpu.NotFound), await Stage(Engines()));

        _sysfs = [GpuTestKit.Discrete];
        Assert.Equal(GpuSetupStage.Failed(GpuSetupStage.Devices, UpscaleGpu.Disabled), await Stage(Engines(gpuVariable: "0")));
    }

    [Fact]
    public async Task A_failed_engine_probe_stops_setup_at_the_test()
    {
        GpuReady();
        var key = UpscaleGpu.DeviceKey(GpuTestKit.DiscreteDevice with { Name = ArcName });
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(key, UpscaleModelId.SpanS),
            new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.Crashed, Model: ModelFingerprint.Of(_modelFile)));

        Assert.Equal(GpuSetupStage.Failed(GpuSetupStage.Engine, UpscaleGpu.Crashed, ArcName), await Stage(Engines()));
    }

    [Fact]
    public async Task The_platform_is_reported()
    {
        var engine = Status(await Admin(Engines()).Status(default)).Engine;

        Assert.Contains(engine.Platform, new[] { "linux", "arm", "other" });
    }

    /// <summary>A crash and a timed-out probe in its back-off, as a failed earlier run leaves them.</summary>
    private string FailedEarlier()
    {
        GpuReady();
        var key = UpscaleGpu.DeviceKey(GpuTestKit.DiscreteDevice with { Name = ArcName });
        _state.SetGpuProbe(Identity, UpscaleGpu.ProbeKey(key, UpscaleModelId.SpanS),
            new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.TimedOut, Model: ModelFingerprint.Of(_modelFile),
                RetryAfter: DateTimeOffset.UtcNow.AddHours(4), Attempts: 2));
        _state.SetGpuUnusable(Identity, key, new UpscaleGpuUnusable(UpscaleGpu.Crashed, DateTimeOffset.UtcNow));
        return key;
    }

    private async Task<GpuPage> SamplePage() =>
        new((await UpscaleOptions.LoadAsync(_settings, default)) with { Device = "gpu:discrete" }, 300, 513);

    [Fact]
    public async Task Pages_keep_the_back_off_of_a_failed_gpu_test()
    {
        FailedEarlier();
        var engines = Engines();

        Assert.Null(engines.Gpu!.Choose(_catalog.Get(UpscaleModelId.SpanS), 2, await SamplePage()));
        await engines.Gpu.Probing;

        Assert.DoesNotContain(_probe.Requests, r => FakeProbe.KeyOf(r).StartsWith("ovgpu", StringComparison.Ordinal));
        var stage = await Stage(engines);
        Assert.Equal((GpuSetupStage.Engine, UpscaleGpu.Crashed), (stage.Step, stage.Problem));
    }

    [Fact]
    public async Task A_retry_from_setup_forgets_the_failure_and_its_back_off_and_probes_again()
    {
        var key = FailedEarlier();
        var engines = Engines();

        Assert.True(engines.Gpu!.ForgetFailures("gpu:discrete"));

        Assert.Equal(new GpuSetupStage(GpuSetupStage.Engine, null, ArcName), await Stage(engines));
        var view = _state.GpuIfCurrent(Identity);
        Assert.False(view.Unusable.ContainsKey(key));
        Assert.True(view.Devices!.Ok);
        Assert.Single(view.Shapes, s => s.Value.Ok);
        engines.Gpu.Choose(_catalog.Get(UpscaleModelId.SpanS), 2, await SamplePage());
        await engines.Gpu.Probing;
        Assert.Contains(_probe.Requests, r => FakeProbe.KeyOf(r) == "ovgpu|span-s");
    }

    [Fact]
    public async Task Check_again_forgets_gpu_failures_too()
    {
        var key = FailedEarlier();

        Assert.IsType<OkObjectResult>(await Admin(Engines()).Rescan(default));

        Assert.False(_state.GpuIfCurrent(Identity).Unusable.ContainsKey(key));
        Assert.DoesNotContain(_state.GpuIfCurrent(Identity).Probes, p => !p.Value.Ok);
    }
}
