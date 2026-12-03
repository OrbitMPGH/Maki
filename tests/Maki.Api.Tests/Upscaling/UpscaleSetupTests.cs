using System.Reflection;
using Maki.Api.Auth;
using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Reading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// The setup wizard's stored state: an install from before the wizard, applying what setup chose, the one-time GPU notice,
/// the model readers get while they have not picked one, and the CPU measure run (start, skip, cancel, lease, deadline).
/// </summary>
public sealed class UpscaleSetupTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-setup-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new FakeAppSettings()
        .Set(SettingKeys.UpscalingModels, "maki-2x")
        .Set(SettingKeys.UpscalingThreads, "2");
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly FakeProbe _probe = new();
    private readonly List<IDisposable> _owned = [];

    public UpscaleSetupTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            owned.Dispose();
        }

        UpscaleTestKit.TryDelete(_dir);
    }

    private static UpscaleSetupRecord Record(
        string device = "cpu", IReadOnlyList<string>? offered = null, IReadOnlyList<string>? notified = null, bool pending = false) =>
        new(Now, device, null, null, null, false, pending, null, offered ?? [], notified ?? []);

    // ---- The record and its state ----

    [Fact]
    public void Without_a_record_the_tier_off_is_none_and_on_is_not_run()
    {
        Assert.Equal(UpscaleSetup.StateNone, UpscaleSetup.StateOf(false, null));
        Assert.Equal(UpscaleSetup.StateNotRun, UpscaleSetup.StateOf(true, null));
        Assert.Equal(UpscaleSetup.StateDone, UpscaleSetup.StateOf(true, Record()));
        Assert.Equal(UpscaleSetup.StateDone, UpscaleSetup.StateOf(false, Record()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{}")]
    [InlineData("""{"at":"2026-11-30T12:00:00+00:00","device":"gpu"}""")]
    [InlineData("""{"at":"2026-11-30T12:00:00+00:00","device":"auto"}""")]
    [InlineData("""{"device":"cpu"}""")]
    [InlineData("""{"at":"2099-01-01T00:00:00+00:00","device":"cpu"}""")]
    public void A_missing_broken_or_implausible_record_reads_as_none(string? json) => Assert.Null(UpscaleSetupRecord.Parse(json));

    [Fact]
    public void A_record_reads_back_and_lists_missing_from_an_older_shape_are_empty()
    {
        var record = Record("gpu:discrete", ["0000:03:00.0"], ["0000:00:02.0"]) with { Seconds = 0.31, GpuName = "Arc" };

        Assert.Equal(record.Serialize(), UpscaleSetupRecord.Parse(record.Serialize())!.Serialize());
        var old = UpscaleSetupRecord.Parse("""{"at":"2026-11-30T12:00:00+00:00","device":"cpu"}""")!;
        Assert.Equal(("cpu", 0, 0), (old.Device, old.Offered.Count, old.Notified.Count));
    }

    [Fact]
    public async Task A_pending_cpu_setup_is_settled_by_the_calibration_that_ran_after_it()
    {
        var ort = new UpscaleCalibrationEntry(4, "m", UpscaleEngines.OrtKey,
            new Dictionary<string, double> { [UpscaleEngines.OrtKey] = 100, ["ovcpu|s4|pin"] = 90 }, Now);
        var openVino = ort with { Winner = "ovcpu|s4|pin", TilesPerSecond = new Dictionary<string, double> { [UpscaleEngines.OrtKey] = 100, ["ovcpu|s4|pin"] = 150 } };

        var onOrt = UpscaleSetup.Settled(Record(pending: true), ort, Now.AddMinutes(1))!;
        Assert.Equal((false, "onnxruntime", (double?)null, false), (onOrt.Pending, onOrt.Engine, onOrt.Ratio, onOrt.OpenVinoFailed));
        var onOv = UpscaleSetup.Settled(Record(pending: true), openVino, Now.AddMinutes(1))!;
        Assert.Equal((false, "openvino", (double?)1.5), (onOv.Pending, onOv.Engine, onOv.Ratio));

        Assert.Null(UpscaleSetup.Settled(Record(pending: true), ort, Now.AddMinutes(-1)));
        Assert.Null(UpscaleSetup.Settled(Record(pending: false), ort, Now.AddMinutes(1)));
        Assert.Null(UpscaleSetup.Settled(Record("gpu:integrated", pending: true), ort, Now.AddMinutes(1)));
        Assert.Null(UpscaleSetup.Settled(Record(pending: true), ort with { RetryAfter = Now.AddHours(1) }, Now.AddMinutes(1)));

        _settings.Set(SettingKeys.UpscalingSetup, Record(pending: true).Serialize());
        await UpscaleSetup.SettlePendingAsync(_settings, openVino, Now.AddMinutes(1), default);
        Assert.False(UpscaleSetupRecord.Parse(await _settings.GetAsync(SettingKeys.UpscalingSetup, default))!.Pending);
    }

    [Fact]
    public async Task An_existing_install_keeps_its_settings_and_reads_as_not_run()
    {
        var settings = new FakeAppSettings()
            .Set(SettingKeys.UpscalingEnabled, "true")
            .Set(SettingKeys.UpscalingDevice, "auto")
            .Set(SettingKeys.UpscalingCpuEngine, "openvino");

        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup));
        var options = await UpscaleOptions.LoadAsync(settings, default);

        Assert.Equal(UpscaleSetup.StateNotRun, UpscaleSetup.StateOf(options.Enabled, record));
        Assert.Equal(("auto", "openvino"), (options.Device, options.CpuEngine));
    }

    // ---- Applying ----

    [Fact]
    public async Task Applying_resets_the_device_and_engine_and_keeps_threads_and_jpeg_xl()
    {
        var settings = new FakeAppSettings()
            .Set(SettingKeys.UpscalingThreads, "3")
            .Set(SettingKeys.UpscalingJpegXl, "false")
            .Set(SettingKeys.UpscalingCacheMb, "2048")
            .Set(SettingKeys.UpscalingDevice, "gpu:integrated")
            .Set(SettingKeys.UpscalingCpuEngine, "onnxruntime");
        var measured = new UpscaleMeasureResult("cpu", "openvino", 1.2, 1.4, false, false, null);

        var (before, after) = await UpscaleSetup.ApplyAsync(settings, "cpu", [UpscaleModelId.Maki2x], measured, ["0000:03:00.0"], Now, default);

        Assert.Equal(("gpu:integrated", "onnxruntime", false), (before.Device, before.CpuEngine, before.Enabled));
        Assert.True(after.Enabled);
        Assert.Equal(("cpu", "auto"), (after.Device, after.CpuEngine));
        Assert.Equal((3, false, 2048), (after.Threads, after.JpegXl, after.CacheMb));
        Assert.Equal([UpscaleModelId.Maki2x], after.Models);
        Assert.Equal("maki-2x", await settings.GetAsync(SettingKeys.UpscalingDefaultModel));
        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup))!;
        Assert.Equal(("cpu", "openvino", 1.2, 1.4, false), (record.Device, record.Engine, record.Seconds, record.Ratio, record.Pending));
        Assert.Equal(["0000:03:00.0"], record.Offered);
    }

    /// <summary>A store without transactions writes in order: the tier turns on last, after everything it depends on.</summary>
    [Fact]
    public async Task Applying_turns_the_tier_on_last()
    {
        var settings = new OrderedSettings();

        await UpscaleSetup.ApplyAsync(settings, "cpu", [UpscaleModelId.Maki2x], null, [], Now, default);

        Assert.Equal(SettingKeys.UpscalingEnabled, settings.Written[^1]);
        Assert.Contains(SettingKeys.UpscalingSetup, settings.Written);
    }

    private sealed class OrderedSettings : IAppSettings
    {
        private readonly FakeAppSettings _inner = new();

        public List<string> Written { get; } = [];

        public Task<string?> GetAsync(string key, CancellationToken ct = default) => _inner.GetAsync(key, ct);

        public Task SetAsync(string key, string? value, CancellationToken ct = default)
        {
            Written.Add(key);
            return _inner.SetAsync(key, value, ct);
        }
    }

    [Fact]
    public async Task Applying_a_discrete_gpu_recommends_real_esrgan()
    {
        var settings = new FakeAppSettings();

        await UpscaleSetup.ApplyAsync(settings, "gpu:discrete", [UpscaleModelId.Maki2x, UpscaleModelId.RealEsrganAv3], null, [], Now, default);

        Assert.Equal("realesrgan-av3", await settings.GetAsync(SettingKeys.UpscalingDefaultModel));
        Assert.Equal("gpu:discrete", await settings.GetAsync(SettingKeys.UpscalingDevice));
        Assert.True(UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup))!.Pending);
    }

    [Fact]
    public async Task A_measurement_of_another_device_is_not_stored_and_a_rerun_keeps_who_was_notified()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingSetup, Record(notified: ["0000:03:00.0"]).Serialize());

        await UpscaleSetup.ApplyAsync(settings, "cpu", [UpscaleModelId.Maki2x],
            new UpscaleMeasureResult("gpu:discrete", null, 0.2, null, false, false, "Arc"), [], Now, default);

        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup))!;
        Assert.Equal((null, (double?)null, true), (record.GpuName, record.Seconds, record.Pending));
        Assert.Equal(["0000:03:00.0"], record.Notified);
    }

    // ---- The GPU notice ----

    [Fact]
    public void A_gpu_the_device_step_offered_is_never_notified_and_one_it_did_not_is()
    {
        var record = Record(offered: [GpuTestKit.Integrated.PciAddress]);

        Assert.Equal([GpuTestKit.Discrete], UpscaleSetup.ToNotify(record, [GpuTestKit.Discrete, GpuTestKit.Integrated]));
        Assert.Empty(UpscaleSetup.ToNotify(record, [GpuTestKit.Discrete with { NoAccess = true }, GpuTestKit.Integrated]));
    }

    private static Func<IntelGpu, string, Task> SavingTo(IAppSettings settings, List<string> raised) => async (gpu, record) =>
    {
        await settings.SetAsync(SettingKeys.UpscalingSetup, record);
        raised.Add(gpu.PciAddress);
    };

    [Fact]
    public async Task A_new_gpu_is_notified_once_and_never_again()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingSetup, Record().Serialize());
        var raised = new List<string>();

        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], SavingTo(settings, raised), default);
        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], SavingTo(settings, raised), default);
        await UpscaleSetup.ApplyAsync(settings, "cpu", [UpscaleModelId.Maki2x], null, [], Now, default);
        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], SavingTo(settings, raised), default);
        await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete, GpuTestKit.Integrated], SavingTo(settings, raised), default);

        Assert.Equal([GpuTestKit.Discrete.PciAddress, GpuTestKit.Integrated.PciAddress], raised);
    }

    /// <summary>The mark goes with the notice: a raise that fails leaves the GPU unmarked, so the next tick tells admins.</summary>
    [Fact]
    public async Task A_failed_raise_is_tried_again_on_the_next_tick()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingSetup, Record().Serialize());
        var raised = new List<string>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], (_, _) => throw new InvalidOperationException(), default));
        var again = await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], SavingTo(settings, raised), default);

        Assert.Equal([GpuTestKit.Discrete], again);
    }

    [Fact]
    public async Task Before_setup_finished_nothing_is_notified()
    {
        var settings = new FakeAppSettings().Set(SettingKeys.UpscalingEnabled, "true");

        var raised = await UpscaleSetup.NotifyNewGpusAsync(settings, [GpuTestKit.Discrete], (_, _) => Task.CompletedTask, default);

        Assert.Empty(raised);
        Assert.Null(await settings.GetAsync(SettingKeys.UpscalingSetup));
    }

    // ---- The readers' default ----

    private static readonly IReadOnlyList<UpscaleModelId> All = [UpscaleModelId.Maki2x, UpscaleModelId.SpanS, UpscaleModelId.RealEsrganAv3];

    [Fact]
    public void Real_esrgan_is_the_default_only_while_it_runs_on_the_gpu()
    {
        var gpu = Record("gpu:discrete");

        Assert.Equal(UpscaleModelId.RealEsrganAv3, UpscaleSetup.DefaultModel(gpu, "realesrgan-av3", All, _ => true, _ => true));
        Assert.Equal(UpscaleModelId.Maki2x, UpscaleSetup.DefaultModel(gpu, "realesrgan-av3", All, _ => true, _ => false));
        Assert.Equal(UpscaleModelId.Maki2x, UpscaleSetup.DefaultModel(gpu with { Pending = true }, "realesrgan-av3", All, _ => true, _ => true));
        Assert.Equal(UpscaleModelId.Maki2x,
            UpscaleSetup.DefaultModel(gpu, "realesrgan-av3", All, id => id != UpscaleModelId.RealEsrganAv3, _ => true));
        Assert.Equal(UpscaleModelId.Maki2x, UpscaleSetup.DefaultModel(gpu, "realesrgan-av3", [UpscaleModelId.Maki2x], _ => true, _ => true));
    }

    /// <summary>
    /// Before setup, an unpicked Maki 2x on a server without Maki 2x enabled showed readers the browser preset. It still
    /// does: the default is Maki 2x or nothing, never the first ready model.
    /// </summary>
    [Fact]
    public void A_pre_wizard_install_without_maki_2x_has_no_default()
    {
        Assert.Null(UpscaleSetup.DefaultModel(null, null, [UpscaleModelId.SpanS, UpscaleModelId.RealEsrganAv3], _ => true, _ => true));
        Assert.Null(UpscaleSetup.DefaultModel(null, "realesrgan-av3", [UpscaleModelId.RealEsrganAv3], _ => true, _ => true));
        Assert.Equal(UpscaleModelId.Maki2x, UpscaleSetup.DefaultModel(null, "realesrgan-av3", All, _ => true, _ => true));
        Assert.Null(UpscaleSetup.DefaultModel(Record(), "maki-2x", All, _ => false, _ => false));
    }

    [Theory]
    [InlineData("server:maki-2x", null, "realesrgan-av3", "server:realesrgan-av3")]
    [InlineData("server:maki-2x", false, "realesrgan-av3", "server:realesrgan-av3")]
    [InlineData("server:maki-2x", true, "realesrgan-av3", "server:maki-2x")]
    [InlineData("server:span-s", null, "realesrgan-av3", "server:span-s")]
    [InlineData("a4k-m", null, "realesrgan-av3", "a4k-m")]
    [InlineData("server:maki-2x", null, null, "server:maki-2x")]
    [InlineData("server:maki-2x", null, "not-a-model", "server:maki-2x")]
    public void A_reader_who_has_not_picked_gets_the_default(string stored, bool? picked, string? instance, string expected)
    {
        var prefs = new ReaderPrefsSpec(EnhanceMethod: stored, EnhanceMethodPicked: picked);

        Assert.Equal(expected, prefs.EffectiveEnhanceMethod(instance));
    }

    [Fact]
    public void The_pick_survives_a_save_and_a_blob_from_before_the_flag_has_not_picked()
    {
        var picked = ReaderPrefsSpec.Parse(ReaderPrefsSpec.Serialize(new ReaderPrefsSpec(EnhanceMethodPicked: true)));
        var old = ReaderPrefsSpec.Parse("""{"enhance":"always","enhanceMethod":"server:maki-2x"}""");

        Assert.Equal("server:maki-2x", picked.EffectiveEnhanceMethod("realesrgan-av3"));
        Assert.Equal("server:realesrgan-av3", old.EffectiveEnhanceMethod("realesrgan-av3"));
    }

    /// <summary>An older client sends no flag: the stored one stays while the method is the same, and goes when it changes.</summary>
    [Fact]
    public void An_older_client_keeps_the_stored_pick()
    {
        var stored = ReaderPrefsSpec.Serialize(new ReaderPrefsSpec(EnhanceMethod: "server:maki-2x", EnhanceMethodPicked: true));

        Assert.True(new ReaderPrefsSpec(EnhanceMethod: "server:maki-2x", Dim: 20).KeepingPick(stored).EnhanceMethodPicked);
        Assert.Null(new ReaderPrefsSpec(EnhanceMethod: "server:span-s").KeepingPick(stored).EnhanceMethodPicked);
        Assert.False(new ReaderPrefsSpec(EnhanceMethod: "server:maki-2x", EnhanceMethodPicked: false).KeepingPick(stored).EnhanceMethodPicked);
        Assert.Null(new ReaderPrefsSpec().KeepingPick(null).EnhanceMethodPicked);
    }

    [Fact]
    public void Prepare_ahead_asks_for_the_default_model_for_a_reader_who_has_not_picked()
    {
        var always = new ReaderPrefsSpec(Enhance: "always");

        Assert.Equal("realesrgan-av3", UpscalePrepareService.ServerModel(always, "realesrgan-av3"));
        Assert.Equal("maki-2x", UpscalePrepareService.ServerModel(always with { EnhanceMethodPicked = true }, "realesrgan-av3"));
        Assert.Equal("maki-2x", UpscalePrepareService.ServerModel(always));
    }

    // ---- Who may call setup ----

    [Theory]
    [InlineData(nameof(UpscalingController.StartMeasure))]
    [InlineData(nameof(UpscalingController.SkipMeasure))]
    [InlineData(nameof(UpscalingController.CancelMeasure))]
    [InlineData(nameof(UpscalingController.ApplySetup))]
    [InlineData(nameof(UpscalingController.Rescan))]
    public void Setup_endpoints_are_for_admins_only(string action)
    {
        var policy = typeof(UpscalingController).GetCustomAttribute<AuthorizeAttribute>()?.Policy;
        var method = typeof(UpscalingController).GetMethod(action)!;

        Assert.Equal(Policies.Admin, policy);
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Null(method.GetCustomAttribute<AuthorizeAttribute>());
    }

    // ---- Measuring the CPU ----

    private (UpscaleSetup Setup, UpscaleCalibration Calibration, OnnxPageUpscaler Upscaler) Cpu(string? variable = null, bool mayPin = true)
    {
        var bundle = Path.Combine(_dir, "bundle");
        Directory.CreateDirectory(bundle);
        File.Copy(UpscaleFixture.IdentityModelPath, Path.Combine(bundle, _catalog.Get(UpscaleModelId.Maki2x).FileName), overwrite: true);
        var paths = new AppPaths(Path.Combine(_dir, "config"));
        var store = new UpscaleModelStore(new UpscaleTestKit.NoHttp(), paths, _settings, _catalog, NullLogger<UpscaleModelStore>.Instance, bundle);
        var library = Path.Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(library, OpenVinoNative.FileName), "");
        var runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        var topology = new CpuTopology.Snapshot(8, mayPin, "the whole machine", "Test CPU | 0-15 | max");
        var state = new UpscaleEngineState(Path.Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => topology.Signature, NullLogger.Instance);
        var model = store.PathOf(UpscaleModelId.Maki2x)!;
        var calibration = new UpscaleCalibration(_probe, state, _catalog, _ => model, _settings, null, runtime, variable, () => topology,
            NullLogger.Instance)
        {
            QuietBefore = TimeSpan.Zero,
            Poll = TimeSpan.FromMilliseconds(10),
        };
        var engines = new UpscaleEngines(runtime, NullLogger<UpscaleEngines>.Instance, variable, () => topology, state, calibration,
            _ => model);
        var upscaler = new OnnxPageUpscaler(_catalog, store, _settings, NullLogger<OnnxPageUpscaler>.Instance, engines)
        {
            ChooseEngine = _ => EngineChoice.OnnxRuntime,
        };
        var setup = new UpscaleSetup(_settings, _catalog, store, engines, upscaler, null, () => [], NullLogger.Instance)
        {
            Poll = TimeSpan.FromMilliseconds(20),
        };
        _owned.Add(calibration);
        _owned.Add(upscaler);
        _owned.Add(setup);
        _owned.Add(state);
        return (setup, calibration, upscaler);
    }

    private static async Task<UpscaleMeasureSnapshot?> Until(UpscaleSetup setup, Func<UpscaleMeasureSnapshot?, bool> done)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            setup.Touch();
            var measure = setup.Measure;
            if (done(measure))
            {
                return measure;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"Setup did not settle: {setup.Measure}");
    }

    [Fact]
    public async Task The_cpu_measure_times_both_engines_and_keeps_the_faster()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.Scores["ort"] = 100;
        _probe.Scores["ovcpu|s2|nopin"] = 120;
        _probe.Scores["ovcpu|s2|pin"] = 140;
        var (setup, _, _) = Cpu();

        Assert.True(setup.Start("cpu", "run-1"));
        var done = await Until(setup, m => m?.State == "done");

        Assert.Equal(["ort", "openvino", "pinned"], done!.Steps.Select(s => s.Id));
        Assert.All(done.Steps, s => Assert.Equal("done", s.State));
        Assert.Equal(("openvino", 1.4, false), (done.Result!.Engine, done.Result.Ratio, done.Result.Pending));
    }

    [Fact]
    public async Task A_failed_cpu_measure_can_continue_with_onnx_runtime()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.Failures["sample"] = UpscaleProbe.Crashed;
        var (setup, _, _) = Cpu();

        setup.Start("cpu", "run-1");
        var failed = await Until(setup, m => m?.State == "failed");
        Assert.Equal(("ort", UpscaleProbe.Failed), (failed!.FailedStep, failed.Problem));

        Assert.True(setup.Skip("run-1"));
        var skipped = setup.Measure!;
        Assert.Equal("done", skipped.State);
        Assert.Equal(("onnxruntime", false), (skipped.Result!.Engine, skipped.Result.Pending));
        Assert.Null(skipped.Problem);
    }

    [Fact]
    public async Task A_paused_cpu_measure_can_continue_and_finishes_later()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var (setup, calibration, _) = Cpu();
        var lease = calibration.BeginForeground();
        setup.Start("cpu", "run-1");
        await Until(setup, m => m?.State == "paused");

        Assert.False(setup.Skip("another"));
        Assert.True(setup.Skip("run-1"));
        lease.Dispose();

        Assert.Equal(("done", true), (setup.Measure!.State, setup.Measure.Result!.Pending));
        Assert.Empty(_probe.Requests);
    }

    [Fact]
    public async Task A_forced_openvino_engine_shows_only_its_rows_and_times_a_page()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var (setup, _, _) = Cpu(variable: "openvino");

        setup.Start("cpu", "run-1");
        var done = await Until(setup, m => m?.State is "done" or "failed");

        Assert.Equal("done", done!.State);
        Assert.Equal(["openvino", "time"], done.Steps.Select(s => s.Id));
        Assert.NotNull(done.Steps[1].Seconds);
        Assert.Equal("onnxruntime", done.Result!.Engine);
        Assert.DoesNotContain(_probe.Requests, r => FakeProbe.KeyOf(r) == "ort");
    }

    [Fact]
    public void A_close_that_overtakes_the_start_refuses_it()
    {
        var (setup, _, _) = Cpu();

        setup.Cancel("run-1");

        Assert.False(setup.Start("cpu", "run-1"));
        Assert.Null(setup.Measure);
        Assert.Empty(_probe.Requests);
    }

    [Fact]
    public async Task A_second_start_replaces_the_first_and_a_late_cancel_of_the_first_leaves_it_alone()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        var (setup, _, _) = Cpu();
        setup.Start("cpu", "first");
        await held.Task.WaitAsync(Wait);

        setup.Start("cpu", "second");
        setup.Cancel("first");
        var done = await Until(setup, m => m?.State == "done");

        Assert.Equal("second", done!.Id);
    }

    [Fact]
    public async Task A_run_nobody_polls_is_stopped()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        var (setup, _, _) = Cpu();
        setup.Lease = TimeSpan.FromMilliseconds(200);
        setup.Start("cpu", "run-1");
        await held.Task.WaitAsync(Wait);

        var deadline = DateTime.UtcNow + Wait;
        while (setup.Measure is not null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Null(setup.Measure);
    }

    [Fact]
    public async Task A_measure_past_its_deadline_fails_as_timed_out()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        var (setup, _, _) = Cpu();
        setup.CpuDeadline = TimeSpan.FromMilliseconds(300);
        setup.Start("cpu", "run-1");

        var failed = await Until(setup, m => m?.State == "failed");

        Assert.Equal(UpscaleProbe.TimedOut, failed!.Problem);
    }
}
