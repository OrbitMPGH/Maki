using System.Text.Json.Nodes;
using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>
/// <see cref="UpscaleEngines.Choose"/> on the CPU with a fake probe and a real state file in a temp folder, and what a
/// page does when OpenVINO fails in the server. Needs no OpenVINO: the library file is an empty stand-in and the
/// failing engine is a test model.
/// </summary>
public sealed class UpscaleEnginesTests : IDisposable
{
    private const string Pin = "ovcpu|maki-2x|s2|pin";
    private const string NoPin = "ovcpu|maki-2x|s2|nopin";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-engines-" + Guid.NewGuid().ToString("N"));
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly FakeProbe _probe = new();
    private readonly OpenVinoTests.ListLogger<UpscaleEngines> _log = new();
    private readonly OpenVinoTests.ListLogger<OnnxPageUpscaler> _upscalerLog = new();
    private readonly FakeAppSettings _settings = new FakeAppSettings()
        .Set(SettingKeys.UpscalingEnabled, "true")
        .Set(SettingKeys.UpscalingModels, "maki-2x")
        .Set(SettingKeys.UpscalingThreads, "2");
    private readonly UpscaleEngineState _state;
    private readonly UpscaleCalibration _calibration;
    private readonly OpenVinoRuntime _runtime;
    private readonly UpscaleModelInfo _maki;
    private readonly string _config;
    private readonly string _modelFile;
    private CpuTopology.Snapshot _topology = new(8, true, "the whole machine", "Test CPU | 0-15 | max");
    private CpuTopology.Snapshot? _fresh;

    public UpscaleEnginesTests()
    {
        _state = new UpscaleEngineState(Path.Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => _topology.Signature,
            NullLogger.Instance);
        var library = Path.Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(library, OpenVinoNative.FileName), "");
        _runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        // Never runs here: these tests only look at what was scheduled.
        _calibration = new UpscaleCalibration(_probe, _state, _catalog, _ => null, _settings, null, _runtime, null, () => _topology,
            NullLogger.Instance) { QuietBefore = TimeSpan.FromHours(1) };
        _maki = _catalog.Get(UpscaleModelId.Maki2x);
        _config = Path.Combine(_dir, "config");
        var models = Path.Combine(_config, "models", "upscale");
        Directory.CreateDirectory(models);
        _modelFile = Path.Combine(models, _maki.FileName);
        File.Copy(Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx"), _modelFile);
    }

    public void Dispose()
    {
        _calibration.Dispose();
        UpscaleTestKit.TryDelete(_dir);
    }

    private string Model => ModelFingerprint.Of(_modelFile)!;

    private UpscaleEngines New(string? variable = null) =>
        new(_runtime, _log, variable, () => _topology, _state, _calibration, _ => _modelFile, () => _fresh ?? _topology);

    private void Passed(params string[] keys)
    {
        foreach (var key in keys)
        {
            _state.SetProbe(key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: Model));
        }
    }

    private void Calibrated(string winner, double ort = 100, double pin = 150, double noPin = 120, int threads = 2) =>
        _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(threads, Model, winner,
            new Dictionary<string, double> { ["ort"] = ort, ["ovcpu|s2|pin"] = pin, ["ovcpu|s2|nopin"] = noPin }, DateTimeOffset.UtcNow));

    private JsonArray Loading(string? json = null) => JsonNode.Parse(json ?? File.ReadAllText(_state.FilePath))!["loading"]!.AsArray();

    [Theory]
    [InlineData(null, "onnxruntime")]
    [InlineData("onnxruntime", "openvino")]
    [InlineData("onnxruntime", "auto")]
    public void Onnx_runtime_by_setting_or_variable_schedules_nothing(string? variable, string setting)
    {
        Passed(Pin, NoPin);
        Calibrated("ovcpu|s2|pin");

        var choice = New(variable).Choose(_maki, threads: 2, setting);

        Assert.Same(EngineChoice.OnnxRuntime, choice);
        Assert.Empty(_calibration.Due);
    }

    [Theory]
    [InlineData("span-s")]
    [InlineData("realesrgan-av3")]
    public void Other_models_stay_on_onnx_runtime_and_schedule_nothing(string model)
    {
        var choice = New("openvino").Choose(_catalog.Get(UpscaleModelId.Parse(model)), threads: 2);

        Assert.Same(EngineChoice.OnnxRuntime, choice);
        Assert.Empty(_calibration.Due);
    }

    [Fact]
    public void Auto_without_a_calibration_runs_onnx_runtime_now_and_schedules_one_once()
    {
        var engines = New();

        Assert.Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2));
        Assert.Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2, "auto"));

        Assert.Equal(OpenVinoRuntime.Shipped ? 1 : 0, _calibration.Due.Count);
    }

    [Fact]
    public void Auto_takes_the_valid_winner()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin, NoPin);
        Calibrated("ovcpu|s2|pin");

        var choice = New().Choose(_maki, threads: 2);

        Assert.Equal((UpscaleEngineKind.OpenVinoCpu, 2, true, true), (choice.Kind, choice.Streams, choice.Pinned, choice.SquareContext));
        Assert.Empty(_calibration.Due);
    }

    [Fact]
    public void Auto_with_onnx_runtime_as_the_winner_stays_there_and_schedules_nothing()
    {
        Passed(Pin, NoPin);
        Calibrated("ort", ort: 100, pin: 104, noPin: 101);

        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Assert.Empty(_calibration.Due);
    }

    [Theory]
    [InlineData("no probe")]
    [InlineData("probe of another file")]
    [InlineData("no scores")]
    public void Auto_never_takes_openvino_without_a_probe_that_passed_on_this_file(string case_)
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        switch (case_)
        {
            case "no probe":
                Calibrated("ovcpu|s2|pin");
                break;
            case "probe of another file":
                _state.SetProbe(Pin, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "another file"));
                _state.SetProbe(NoPin, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "another file"));
                Calibrated("ovcpu|s2|pin");
                break;
            default:
                Passed(Pin, NoPin);
                _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(2, Model, "ovcpu|s2|pin",
                    new Dictionary<string, double>(), DateTimeOffset.UtcNow));
                break;
        }

        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
    }

    [Theory]
    [InlineData("threads")]
    [InlineData("model")]
    public void A_calibration_for_other_threads_or_another_model_file_is_stale(string change)
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin, NoPin);
        Calibrated("ovcpu|s2|pin", threads: change == "threads" ? 4 : 2);
        if (change == "model")
        {
            File.AppendAllText(_modelFile, "new weights");
        }

        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Assert.Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }

    [Fact]
    public void A_replaced_model_file_does_not_reuse_the_old_safety_pass()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin, NoPin);
        Assert.True(New().Choose(_maki, threads: 2, "openvino").Pinned);

        File.WriteAllBytes(_modelFile, [.. File.ReadAllBytes(_modelFile), 0]);

        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Assert.Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }

    [Fact]
    public void A_winner_that_failed_since_gives_way_to_the_next_best()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(NoPin);
        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleEngineState.FailedAtRuntime, Model: Model));
        Calibrated("ovcpu|s2|pin", ort: 100, pin: 150, noPin: 120);

        var choice = New().Choose(_maki, threads: 2);
        Assert.Equal((UpscaleEngineKind.OpenVinoCpu, false), (choice.Kind, choice.Pinned));

        // Unpinned within 5% of ONNX Runtime: ONNX Runtime.
        Calibrated("ovcpu|s2|pin", ort: 100, pin: 150, noPin: 104);
        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
    }

    [Fact]
    public void The_openvino_setting_takes_pinned_then_unpinned_by_their_probes()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var engines = New();
        Assert.Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2, "openvino"));
        Assert.Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2, "openvino"));
        Assert.Equal([UpscaleModelId.Maki2x], _calibration.Due);

        Passed(NoPin);
        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.Crashed, Model: Model));
        var unpinned = engines.Choose(_maki, threads: 2, "openvino");
        Assert.Equal((UpscaleEngineKind.OpenVinoCpu, false), (unpinned.Kind, unpinned.Pinned));

        Passed(Pin);
        Assert.True(engines.Choose(_maki, threads: 2, "openvino").Pinned);

        // The variable wins over the setting.
        Assert.True(New("openvino").Choose(_maki, threads: 2, "auto").Pinned);
    }

    [Fact]
    public void A_timed_out_probe_is_unknown_again_once_its_back_off_runs_out()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.TimedOut, Model: Model, Attempts: 1,
            RetryAfter: DateTimeOffset.UtcNow.AddHours(1)));
        _state.SetProbe(NoPin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.Crashed, Model: Model));

        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Assert.Empty(_calibration.Due);

        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.TimedOut, Model: Model, Attempts: 1,
            RetryAfter: DateTimeOffset.UtcNow.AddSeconds(-1)));
        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Assert.Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }

    [Fact]
    public void Onnx_runtime_backing_off_schedules_nothing_until_it_runs_out()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(2, Model, "ort", new Dictionary<string, double>(),
            DateTimeOffset.UtcNow, RetryAfter: DateTimeOffset.UtcNow.AddHours(1), Attempts: 1));

        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Assert.Empty(_calibration.Due);

        _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(2, Model, "ort", new Dictionary<string, double>(),
            DateTimeOffset.UtcNow, RetryAfter: DateTimeOffset.UtcNow.AddSeconds(-1), Attempts: 1));
        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Assert.Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }

    [Fact]
    public void The_back_off_grows_fourfold_up_to_a_week()
    {
        Assert.Equal(
            [1d, 4, 16, 64, 168, 168],
            Enumerable.Range(1, 6).Select(attempts => UpscaleEngines.Backoff(attempts).TotalHours));
    }

    [Fact]
    public void Without_the_whole_machine_pinned_is_never_chosen_even_after_it_passed_once()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin, NoPin);
        _topology = new CpuTopology.Snapshot(8, false, "8 of 16 online CPUs allowed", "Test CPU | 0-15 | max");

        var choice = New().Choose(_maki, threads: 2, "openvino");

        Assert.Equal((UpscaleEngineKind.OpenVinoCpu, false), (choice.Kind, choice.Pinned));
    }

    [Fact]
    public void Without_the_libraries_nothing_is_scheduled()
    {
        File.Delete(Path.Combine(_dir, "openvino", OpenVinoNative.FileName));

        Assert.Same(EngineChoice.OnnxRuntime, New("openvino").Choose(_maki, threads: 2));
        Assert.Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Assert.Empty(_calibration.Due);
    }

    [Theory]
    [InlineData(null, "auto", "auto")]
    [InlineData("openvino", "OpenVINO ", "openvino")]
    [InlineData("onnxruntime", "gpu:discrete", "auto")]
    [InlineData("cpu", "onnxruntime", "onnxruntime")]
    [InlineData("gpu:integrated", "fast", "auto")]
    public async Task The_two_settings_read_leniently(string? device, string? cpuEngine, string expectedEngine)
    {
        if (device is not null)
        {
            _settings.Set(SettingKeys.UpscalingDevice, device);
        }

        if (cpuEngine is not null)
        {
            _settings.Set(SettingKeys.UpscalingCpuEngine, cpuEngine);
        }

        var options = await UpscaleOptions.LoadAsync(_settings, default);

        Assert.Equal(device is "cpu" or "gpu:integrated" ? device : "auto", options.Device);
        Assert.Equal(expectedEngine, options.CpuEngine);
    }

    public static TheoryData<string> Failures() => ["load", "compile", "run"];

    [Theory]
    [MemberData(nameof(Failures))]
    public void An_openvino_failure_reruns_the_page_on_the_next_engine_and_is_not_tried_again(string where)
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin);
        var (upscaler, loads) = Upscaler(where);
        var source = TileConformanceTests.Page(300, 513, 3);
        var expected = Plain().Run(source, _maki, threads: 2, luma: false, CancellationToken.None);

        var page = upscaler.Run(source, _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");

        Assert.Equal(expected.Pixels, page.Pixels);
        Assert.Equal((false, UpscaleEngineState.FailedAtRuntime, Model), (_state.Probe(Pin)!.Ok, _state.Probe(Pin)!.Reason, _state.Probe(Pin)!.Model));
        Assert.Null(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OpenVinoCpu));
        var line = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains(Pin, line.Message, StringComparison.Ordinal);
        Assert.Empty(Loading());

        upscaler.Run(source, _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");
        Assert.Single(loads);
        Assert.Single(_log.Entries);
        // Unpinned has no probe yet: it is scheduled, not loaded.
        Assert.Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }

    public static TheoryData<string> NotTheEngine() => ["model-load", "model-run", "cancel"];

    [Theory]
    [MemberData(nameof(NotTheEngine))]
    public void A_model_fault_or_a_cancellation_on_openvino_is_not_marked_failed_and_clears_the_tripwire(string where)
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin);
        using var cancel = new CancellationTokenSource();
        var (upscaler, _) = Upscaler(where, onPrepare: where == "cancel" ? cancel.Cancel : null);
        var source = TileConformanceTests.Page(300, 513, 3);

        var thrown = Record.Exception(() =>
            upscaler.Run(source, _maki, threads: 2, luma: false, cancel.Token, cpuEngine: "openvino"));

        Assert.NotNull(thrown);
        if (where == "cancel")
        {
            Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        }

        Assert.True(_state.Probe(Pin)!.Ok);
        Assert.Empty(_log.Entries);
        Assert.Empty(Loading());

        // A restart finds nothing to read as a crash.
        var restarted = new UpscaleEngineState(_state.FilePath, () => "ov", () => _topology.Signature, NullLogger.Instance);
        Assert.True(restarted.Probe(Pin)!.Ok);
    }

    [JpegXlTheory]
    [MemberData(nameof(Failures))]
    public async Task A_streamed_page_whose_engine_fails_is_run_again_whole(string where)
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin);
        _settings.Set(SettingKeys.UpscalingCpuEngine, "openvino");
        var (upscaler, _) = Upscaler(where);
        var streamed = 0;
        upscaler.StreamStarted = _ => streamed++;
        var colour = TileConformanceTests.Page(300, 400, 3).EncodePng();

        var result = await upscaler.UpscaleAsync(colour, UpscaleModelId.Maki2x, CancellationToken.None);

        Assert.Equal(1, streamed);
        Assert.Equal(UpscaleOutcome.Ready, result.Outcome);
        Assert.Equal("jxl", result.Extension);
        Assert.Equal(UpscaleEngineState.FailedAtRuntime, _state.Probe(Pin)!.Reason);
        // The engine's failure is not taken for libjxl's.
        Assert.DoesNotContain(_upscalerLog.Entries, e => e.Message.Contains("JPEG XL", StringComparison.Ordinal));
        Assert.Empty(Loading());
    }

    [JpegXlFact]
    public async Task A_model_fault_on_a_streamed_page_is_model_unavailable_without_a_whole_retry()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin);
        _settings.Set(SettingKeys.UpscalingCpuEngine, "openvino");
        var (upscaler, loads) = Upscaler("model-load");
        var streamed = 0;
        upscaler.StreamStarted = _ => streamed++;

        var result = await upscaler.UpscaleAsync(TileConformanceTests.Page(300, 400, 3).EncodePng(), UpscaleModelId.Maki2x,
            CancellationToken.None);

        Assert.Equal(1, streamed);
        Assert.Equal((UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable), (result.Outcome, result.Reason));
        Assert.Single(loads);
        Assert.True(_state.Probe(Pin)!.Ok);
        Assert.DoesNotContain(_upscalerLog.Entries, e => e.Message.Contains("JPEG XL", StringComparison.Ordinal));
    }

    [Fact]
    public void The_tripwire_is_set_before_the_first_load_and_cleared_by_the_first_page()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin);
        string? during = null;
        var (upscaler, loads) = Upscaler(null, onPrepare: () => during = File.ReadAllText(_state.FilePath));
        var source = TileConformanceTests.Page(300, 513, 3);

        upscaler.Run(source, _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");

        var loading = Loading(during);
        Assert.Equal((Pin, Model), (Assert.Single(loading)!["key"]!.GetValue<string>(), loading[0]!["model"]!.GetValue<string>()));
        Assert.Empty(Loading());
        Assert.True(_state.Probe(Pin)!.Ok);

        // A later load in the same process (after an idle unload) writes nothing.
        upscaler.ReleaseModel(UpscaleModelId.Maki2x);
        during = null;
        upscaler.Run(source, _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");
        Assert.Equal(2, loads.Count);
        Assert.Empty(Loading(during));
    }

    [Fact]
    public void Only_a_page_that_ran_an_inference_confirms_the_configuration()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin);
        string? during = null;
        var (upscaler, loads) = Upscaler(null, onPrepare: () => during = File.ReadAllText(_state.FilePath));
        var white = new Raster(300, 300, 3);
        white.Pixels.AsSpan().Fill(255);

        upscaler.Run(white, _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");
        Assert.Null(during);
        Assert.Single(loads);
        Assert.Empty(Loading());

        // Still unconfirmed: the next page arms it again, although the model is loaded already.
        upscaler.Run(TileConformanceTests.Page(300, 513, 3), _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");
        Assert.Single(loads);
        Assert.Equal(Pin, Assert.Single(Loading(during))!["key"]!.GetValue<string>());

        during = null;
        upscaler.Run(TileConformanceTests.Page(300, 513, 3), _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");
        Assert.Empty(Loading(during));
    }

    [Fact]
    public void A_tripwire_that_cannot_be_saved_keeps_the_page_on_onnx_runtime_and_logs_once()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin);
        Directory.CreateDirectory(_state.FilePath + ".tmp");
        var (upscaler, loads) = Upscaler(null);
        var source = TileConformanceTests.Page(300, 513, 3);
        var expected = Plain().Run(source, _maki, threads: 2, luma: false, CancellationToken.None);

        var page = upscaler.Run(source, _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");
        upscaler.Run(source, _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");

        Assert.Equal(expected.Pixels, page.Pixels);
        Assert.Empty(loads);
        Assert.Contains("crash marker", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
        Assert.True(_state.Probe(Pin)!.Ok);
    }

    [Fact]
    public void Loading_checks_the_probe_ran_this_very_file()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _state.SetProbe(Pin, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "the file before"));
        var (upscaler, loads) = Upscaler(null);
        // Chosen past Choose, as a page chosen just before the file was replaced would be.
        upscaler.ChooseEngine = _ => UpscaleEngines.OpenVinoCandidates(_maki, 2, _topology)[0];
        var source = TileConformanceTests.Page(300, 513, 3);
        var expected = Plain().Run(source, _maki, threads: 2, luma: false, CancellationToken.None);

        var page = upscaler.Run(source, _maki, threads: 2, luma: false, CancellationToken.None);

        Assert.Equal(expected.Pixels, page.Pixels);
        Assert.Empty(loads);
        Assert.True(_state.Probe(Pin)!.Ok);
        Assert.Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }

    [Fact]
    public void A_pinned_load_reads_the_cpus_again_and_stays_off_without_the_whole_machine()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        Passed(Pin, NoPin);
        _fresh = new CpuTopology.Snapshot(8, false, "8 of 16 online CPUs allowed", "Test CPU | 0-15 | max");
        var (upscaler, loads) = Upscaler(null);
        Assert.True(New().Choose(_maki, threads: 2, "openvino").Pinned);

        upscaler.Run(TileConformanceTests.Page(300, 513, 3), _maki, threads: 2, luma: false, CancellationToken.None, cpuEngine: "openvino");

        Assert.Empty(loads);
        Assert.Contains("whole machine", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
        Assert.True(_state.Probe(Pin)!.Ok);
        Assert.Empty(Loading());
    }

    private OnnxPageUpscaler Plain() =>
        new(_catalog, Store(), _settings, NullLogger<OnnxPageUpscaler>.Instance);

    private UpscaleModelStore Store() =>
        new(new UpscaleTestKit.NoHttp(), new AppPaths(_config), _settings, _catalog, NullLogger<UpscaleModelStore>.Instance);

    /// <summary>
    /// An upscaler whose OpenVINO stand-in is ONNX Runtime under another name, failing where asked: OpenVINO's own
    /// failures at <c>load</c>, <c>compile</c> or <c>run</c>, or a model fault at <c>model-load</c> or <c>model-run</c>.
    /// </summary>
    private (OnnxPageUpscaler Upscaler, List<EngineChoice> Loads) Upscaler(string? failAt, Action? onPrepare = null)
    {
        var loads = new List<EngineChoice>();
        var upscaler = new OnnxPageUpscaler(_catalog, Store(), _settings, _upscalerLog, New())
        {
            LoadEngine = (info, choice, path) =>
            {
                var ort = OnnxTileModel.Load(path, info.InputName);
                if (choice.Kind == UpscaleEngineKind.OnnxCpu)
                {
                    return ort;
                }

                loads.Add(choice);
                if (failAt is "load" or "model-load")
                {
                    ort.Dispose();
                    throw failAt == "load"
                        ? new OpenVinoException("OpenVINO failed reading the model (status -1): test")
                        : new InvalidDataException("The model crops 16 px, past the 12 px pad.");
                }

                return new StandIn(ort, failAt, onPrepare);
            },
        };
        return (upscaler, loads);
    }

    private sealed class StandIn(OnnxTileModel inner, string? failAt, Action? onPrepare) : TileModel
    {
        public override UpscaleEngineKind Kind => UpscaleEngineKind.OpenVinoCpu;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;

        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers)
        {
            onPrepare?.Invoke();
            return failAt == "compile"
                ? throw new OpenVinoException("OpenVINO failed compiling the model (status -1): test")
                : new Page(inner.Prepare(contextWidth, contextHeight, modelScale, workers), failAt);
        }

        public override void Dispose() => inner.Dispose();

        private sealed class Page(TilePage inner, string? failAt) : TilePage
        {
            public override int Concurrency => inner.Concurrency;

            public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
                failAt is "run" or "model-run" ? new Failing(failAt) : inner.CreateRunner(buffers, stop);

            public override void Dispose() => inner.Dispose();
        }

        private sealed class Failing(string failAt) : TileRunner
        {
            public override void Run(CancellationToken ct) => throw (failAt == "run"
                ? new OpenVinoException("OpenVINO failed running a tile (status -1): test")
                : new InvalidDataException("Resizing a tile gave 0x0."));

            public override void Dispose()
            {
            }
        }
    }
}
