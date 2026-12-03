using System.Text.Json;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Api.Tests.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images.Upscaling;
using Maki.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>The server upscaling row: each condition in order, the stored keys worded at read time, and the row in a real run.</summary>
[Collection(OneRunPerProcessCollection.Name)]
public sealed class HealthUpscalerCheckTests : IDisposable
{
    private const string ArcName = "Intel(R) Arc(TM) A310 LP Graphics (dGPU)";

    private readonly UpgradeWorld _world = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-upscaler-health-" + Guid.NewGuid().ToString("N"));

    public HealthUpscalerCheckTests() => _world.Seed();

    public void Dispose()
    {
        _world.Dispose();
        UpscaleTestKit.TryDelete(_dir);
    }

    private static readonly ModelEngineStatus OnOnnx = new(UpscaleModelId.Maki2x, EngineChoice.OnnxRuntime, null);
    private static readonly ModelEngineStatus OnOpenVino = new(UpscaleModelId.Maki2x,
        new EngineChoice(UpscaleEngineKind.OpenVinoCpu, "CPU", 96, true, 0, Streams: 4), null);
    private static readonly ModelEngineStatus OnGpu = new(UpscaleModelId.SpanS, EngineChoice.Gpu("GPU.0", ArcName), null);

    private static UpscaleEngineStatus Status(
        IReadOnlyList<ModelEngineStatus>? models = null, IReadOnlyList<GpuStatusEntry>? gpus = null, GpuRuntimeSnapshot? runtime = null,
        bool fallback = false) =>
        new(true, null, gpus ?? [], runtime, models ?? [OnOnnx], "idle", fallback);

    private static GpuRuntimeSnapshot Runtime(string state, int? percent = null, string? problem = null) =>
        new(state, percent, null, null, null, problem, null, null);

    private static string Json(object? args) => JsonSerializer.Serialize(args);

    [Fact]
    public void The_runtime_downloading_is_pending_with_its_percent()
    {
        var row = HealthMonitor.UpscalerCheck("auto", Status([OnOpenVino], runtime: Runtime("installing", 42)));

        Assert.Equal(("pending", "health.check.upscalerRuntimeInstalling", """{"percent":42}"""), (row!.Value.Status, row.Value.Key, Json(row.Value.Args)));
    }

    [Theory]
    [InlineData("noSpace", "health.check.upscalerReason.noSpace")]
    [InlineData("checksum", "health.check.upscalerReason.checksum")]
    [InlineData("unpackFailed", "health.check.upscalerReason.unpackFailed")]
    [InlineData("runtimeNotLoadable", "health.check.upscalerReason.runtimeNotLoadable")]
    [InlineData("releaseUnavailable", "health.check.upscalerReason.releaseUnavailable")]
    [InlineData("downloadFailed", "health.check.upscalerReason.downloadFailed")]
    [InlineData("storeBusy", "health.check.upscalerReason.downloadFailed")]
    public void A_failed_runtime_install_warns_with_its_reason_as_a_key(string problem, string reason)
    {
        var row = HealthMonitor.UpscalerCheck("auto", Status(runtime: Runtime("failed", problem: problem)));

        Assert.Equal(("warning", "health.check.upscalerRuntimeFailed"), (row!.Value.Status, row.Value.Key));
        Assert.Equal(reason, JsonSerializer.SerializeToElement(row.Value.Args).GetProperty("reason").GetString());
    }

    [Fact]
    public void A_gpu_at_work_is_healthy_and_named()
    {
        var row = HealthMonitor.UpscalerCheck("auto", Status([OnOpenVino, OnGpu], runtime: Runtime("installed")));

        Assert.Equal(("healthy", "health.check.upscalerGpu", """{"device":"Intel Arc A310 LP"}"""), (row!.Value.Status, row.Value.Key, Json(row.Value.Args)));
    }

    [Theory]
    [InlineData("noAccess")]
    [InlineData("noDriver")]
    [InlineData("crashed")]
    [InlineData("timedOut")]
    [InlineData("wrongOutput")]
    [InlineData("failed")]
    public void A_gpu_the_setting_would_use_that_cannot_be_used_warns(string problem)
    {
        var row = HealthMonitor.UpscalerCheck("auto", Status([OnOpenVino], [new GpuStatusEntry("discrete", ArcName, problem)], Runtime("installed")));

        Assert.Equal(("warning", "health.check.upscalerGpuUnusable"), (row!.Value.Status, row.Value.Key));
        Assert.Equal($$"""{"device":"Intel Arc A310 LP","reason":"health.check.upscalerReason.{{problem}}"}""", Json(row.Value.Args));
    }

    [Fact]
    public void A_gpu_with_no_name_yet_is_named_by_a_key()
    {
        var row = HealthMonitor.UpscalerCheck("gpu:integrated", Status(gpus: [new GpuStatusEntry("integrated", null, "noAccess")]));

        Assert.Equal("health.check.upscalerDevice.integrated",
            JsonSerializer.SerializeToElement(row!.Value.Args).GetProperty("device").GetString());
    }

    [Theory]
    [InlineData("cpu", "discrete", "noAccess")]
    [InlineData("auto", "integrated", "noAccess")]
    [InlineData("gpu:integrated", "discrete", "noAccess")]
    [InlineData("auto", "discrete", "disabled")]
    public void A_gpu_the_setting_would_not_use_or_one_turned_off_gets_no_row(string device, string kind, string problem)
    {
        Assert.Null(HealthMonitor.UpscalerCheck(device, Status(gpus: [new GpuStatusEntry(kind, null, problem)])));
    }

    [Fact]
    public void OpenVino_on_the_cpu_is_healthy()
    {
        var row = HealthMonitor.UpscalerCheck("auto", Status([OnOnnx, OnOpenVino]));

        Assert.Equal(("healthy", "health.check.upscalerOpenVino"), (row!.Value.Status, row.Value.Key));
        Assert.Null(row.Value.Args);
    }

    [Fact]
    public void An_openvino_crash_that_left_pages_on_onnx_runtime_warns()
    {
        var row = HealthMonitor.UpscalerCheck("auto", Status(fallback: true));

        Assert.Equal(("warning", "health.check.upscalerFallback"), (row!.Value.Status, row.Value.Key));
    }

    [Fact]
    public void Onnx_runtime_with_nothing_wrong_has_no_row()
    {
        Assert.Null(HealthMonitor.UpscalerCheck("auto", Status(runtime: Runtime("missing"))));
    }

    [Fact]
    public void Stored_keys_are_worded_when_read_and_other_values_are_left_alone()
    {
        var values = HealthMonitor.HealthParams("""{"device":"health.check.upscalerDevice.discrete","reason":"health.check.upscalerReason.noAccess"}""");

        HealthMonitor.WordedKeys(values, key => $"<{key}>");

        Assert.Equal("<health.check.upscalerDevice.discrete>", values["device"]);
        Assert.Equal("<health.check.upscalerReason.noAccess>", values["reason"]);
        var named = HealthMonitor.WordedKeys(HealthMonitor.HealthParams("""{"device":"Intel Arc A310"}"""), key => $"<{key}>");
        Assert.Equal("Intel Arc A310", named["device"]);
    }

    private async Task RefreshAsync(UpscaleEngines? engines)
    {
        using var db = _world.Db.NewContext();
        var paths = new Maki.Api.Configuration.AppPaths(Path.Combine(_dir, "config"));
        var catalog = new UpscaleModelCatalog();
        var collection = new ServiceCollection()
            .AddSingleton(_world.Queue)
            .AddSingleton(catalog)
            .AddSingleton(UpscaleTestKit.StoreWithSpanS(paths, _world.Settings, catalog));
        if (engines is not null)
        {
            collection.AddSingleton(engines);
        }

        var monitor = new HealthMonitor(db, null!, _world.Settings, _world.Paths, _world.Registry,
            _world.Availability, collection.BuildServiceProvider(), new RecordingNotifications(), _world.Inbox,
            new TestLocalizer(), new TestUserLocaleResolver(), null!);
        await monitor.RefreshAsync(CancellationToken.None);
    }

    private HealthCheckRecord? Row()
    {
        using var db = _world.Db.NewContext();
        return db.HealthChecks.SingleOrDefault(c => c.Id == "upscaler");
    }

    /// <summary>The discrete card at work on span-s, with a fake runtime, fake sysfs and a real state file.</summary>
    private UpscaleEngines GpuEngines()
    {
        Directory.CreateDirectory(_dir);
        var library = Path.Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(library, OpenVinoNative.FileName), "");
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        var state = new UpscaleEngineState(Path.Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => "Test CPU | 0-15 | max",
            NullLogger.Instance);
        var gpuRuntime = new FakeGpuRuntime(_dir);
        var modelFile = Path.Combine(_dir, "model.onnx");
        File.Copy(UpscaleFixture.IdentityModelPath, modelFile, overwrite: true);
        var model = ModelFingerprint.Of(modelFile)!;
        var identity = gpuRuntime.Current!.Identity;
        IReadOnlyList<IntelGpu> sysfs = [GpuTestKit.Discrete];
        var device = GpuTestKit.DiscreteDevice with { Name = ArcName };
        state.SetGpuDevices(identity, new UpscaleGpuDevicesEntry(true, DateTimeOffset.UtcNow, UpscaleGpu.SysfsSignature(sysfs), [device]));
        state.SetGpuProbe(identity, UpscaleGpu.ProbeKey(GpuTestKit.DiscreteKey, UpscaleModelId.SpanS),
            new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: model));
        var (width, height) = UpscaleGpu.Shape(new UpscaleModelCatalog().Get(UpscaleModelId.SpanS), UpscaleSamplePage.Width,
            UpscaleSamplePage.Height);
        state.SetGpuShape(identity, UpscaleGpu.ShapeKey(GpuTestKit.DiscreteKey, UpscaleModelId.SpanS, width, height),
            new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: model));
        var gpu = new UpscaleGpu(gpuRuntime, state, new FakeProbe(), runtime, _ => modelFile, () => sysfs, null, null, NullLogger.Instance);
        return new UpscaleEngines(runtime, NullLogger<UpscaleEngines>.Instance, null, null, state, null, _ => modelFile, gpu: gpu);
    }

    [Fact]
    public async Task A_run_writes_the_gpu_row_and_drops_it_once_the_tier_is_off()
    {
        _world.Settings.Set(SettingKeys.UpscalingEnabled, "true").Set(SettingKeys.UpscalingModels, "span-s");
        var engines = GpuEngines();

        await RefreshAsync(engines);

        var row = Row();
        Assert.NotNull(row);
        Assert.Equal(("system", "healthy", "health.check.upscalerGpu"), (row!.Category, row.Status, row.MessageKey));
        Assert.Equal("Intel Arc A310 LP", JsonDocument.Parse(row.ParamsJson!).RootElement.GetProperty("device").GetString());
        Assert.Equal("/settings?tab=library&s=upscaling", row.Url);

        _world.Settings.Set(SettingKeys.UpscalingEnabled, "false");
        await RefreshAsync(engines);

        Assert.Null(Row());
    }

    [Fact]
    public async Task Without_the_engines_there_is_no_row()
    {
        _world.Settings.Set(SettingKeys.UpscalingEnabled, "true");

        await RefreshAsync(null);

        Assert.Null(Row());
    }
}
