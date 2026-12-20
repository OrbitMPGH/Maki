using System.Text.Json.Nodes;
using Maki.Core.Images.Upscaling;
using Microsoft.Extensions.Logging;
namespace Maki.Api.Tests.Upscaling;
public sealed class UpscaleEnginesTests : IDisposable {
    private const string Pin = "ovcpu|maki-2x|s2|pin";
    private const string NoPin = "ovcpu|maki-2x|s2|nopin";
    private readonly string _dir = Combine(GetTempPath(), "maki-engines-" + Guid.NewGuid().ToString("N"));
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly FakeProbe _probe = new();
    private readonly OpenVinoTests.ListLogger<UpscaleEngines> _log = new();
    private readonly OpenVinoTests.ListLogger<OnnxPageUpscaler> _upscalerLog = new();
    private readonly FakeAppSettings _settings = new FakeAppSettings().Set(SettingKeys.UpscalingEnabled, "true").Set(SettingKeys.UpscalingModels, "maki-2x").Set(SettingKeys.UpscalingThreads, "2");
    private readonly UpscaleEngineState _state;
    private readonly UpscaleCalibration _calibration;
    private readonly OpenVinoRuntime _runtime;
    private readonly UpscaleModelInfo _maki;
    private readonly string _config;
    private readonly string _modelFile;
    private CpuTopology.Snapshot _topology = new(8, true, "the whole machine", "Test CPU | 0-15 | max");
    private CpuTopology.Snapshot? _fresh;
    public UpscaleEnginesTests() {
        _state = new UpscaleEngineState(Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => _topology.Signature, NullLogger.Instance);
        var library = Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Combine(library, OpenVinoNative.FileName), "");
        _runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        _calibration = new UpscaleCalibration(_probe, _state, _catalog, _ => null, _settings, null, _runtime, null, () => _topology, NullLogger.Instance) { QuietBefore = Hours(1) };
        _maki = _catalog.Get(UpscaleModelId.Maki2x);
        _config = Combine(_dir, "config");
        var models = Combine(_config, "models", "upscale");
        Directory.CreateDirectory(models);
        _modelFile = Combine(models, _maki.FileName);
        File.Copy(Combine(GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx"), _modelFile);
    }
    public void Dispose() { _calibration.Dispose(); UpscaleTestKit.TryDelete(_dir); }
    private string Model => ModelFingerprint.Of(_modelFile)!;
    private UpscaleEngines New(string? variable = null) => new(_runtime, _log, variable, () => _topology, _state, _calibration, _ => _modelFile, () => _fresh ?? _topology);
    private void Passed(params string[] keys) {
        foreach (var key in keys) { _state.SetProbe(key, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: Model)); }
    }
    private void Calibrated(string winner, double ort = 100, double pin = 150, double noPin = 120, int threads = 2) => _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(threads, Model, winner, new Dictionary<string, double> { ["ort"] = ort, ["ovcpu|s2|pin"] = pin, ["ovcpu|s2|nopin"] = noPin }, DateTimeOffset.UtcNow));
    private JsonArray Loading(string? json = null) => JsonNode.Parse(json ?? File.ReadAllText(_state.FilePath))!["loading"]!.AsArray();
    [Theory] [InlineData(null, "onnxruntime")]
    [InlineData("onnxruntime", "openvino")]
    public void Onnx_runtime_by_setting_or_variable_schedules_nothing(string? variable, string setting) { Passed(Pin, NoPin); Calibrated("ovcpu|s2|pin"); var choice = New(variable).Choose(_maki, threads: 2, setting); Same(EngineChoice.OnnxRuntime, choice); Empty(_calibration.Due); }
    [Theory] [InlineData("span-s")]
    public void Other_models_stay_on_onnx_runtime_and_schedule_nothing(string model) { var choice = New("openvino").Choose(_catalog.Get(UpscaleModelId.Parse(model)), threads: 2); Same(EngineChoice.OnnxRuntime, choice); Empty(_calibration.Due); }
    [Fact] public void Auto_without_a_calibration_runs_onnx_runtime_now_and_schedules_one_once() { var engines = New(); Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2)); Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2, "auto")); Equal(OpenVinoRuntime.Shipped ? 1 : 0, _calibration.Due.Count); }
    [Fact] public void Auto_takes_the_valid_winner() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin, NoPin);
        Calibrated("ovcpu|s2|pin");
        var choice = New().Choose(_maki, threads: 2);
        Equal((UpscaleEngineKind.OpenVinoCpu, 2, true, true), (choice.Kind, choice.Streams, choice.Pinned, choice.SquareContext));
        Empty(_calibration.Due);
    }
    [Fact] public void Auto_with_onnx_runtime_as_the_winner_stays_there_and_schedules_nothing() { Passed(Pin, NoPin); Calibrated("ort", ort: 100, pin: 104, noPin: 101); Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2)); Empty(_calibration.Due); }
    [Theory] [InlineData("no probe")]
    [InlineData("probe of another file")]
    [InlineData("no scores")]
    public void Auto_never_takes_openvino_without_a_probe_that_passed_on_this_file(string case_) {
        if (!OpenVinoRuntime.Shipped) { return; }
        switch (case_) {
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
                _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(2, Model, "ovcpu|s2|pin", new Dictionary<string, double>(), DateTimeOffset.UtcNow));
                break;
        }
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
    }
    [Theory] [InlineData("threads")]
    [InlineData("model")]
    public void A_calibration_for_other_threads_or_another_model_file_is_stale(string change) {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin, NoPin);
        Calibrated("ovcpu|s2|pin", threads: change == "threads" ? 4 : 2);
        if (change == "model") { File.AppendAllText(_modelFile, "new weights"); }
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }
    [Fact] public void A_replaced_model_file_does_not_reuse_the_old_safety_pass() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin, NoPin);
        True(New().Choose(_maki, threads: 2, "openvino").Pinned);
        File.WriteAllBytes(_modelFile, [.. File.ReadAllBytes(_modelFile), 0]);
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }
    [Fact] public void A_winner_that_failed_since_gives_way_to_the_next_best() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(NoPin);
        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleEngineState.FailedAtRuntime, Model: Model));
        Calibrated("ovcpu|s2|pin", ort: 100, pin: 150, noPin: 120);
        var choice = New().Choose(_maki, threads: 2);
        Equal((UpscaleEngineKind.OpenVinoCpu, false), (choice.Kind, choice.Pinned));
        Calibrated("ovcpu|s2|pin", ort: 100, pin: 150, noPin: 104);
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
    }
    [Fact] public void The_openvino_setting_takes_pinned_then_unpinned_by_their_probes() {
        if (!OpenVinoRuntime.Shipped) { return; }
        var engines = New();
        Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2, "openvino"));
        Same(EngineChoice.OnnxRuntime, engines.Choose(_maki, threads: 2, "openvino"));
        Equal([UpscaleModelId.Maki2x], _calibration.Due);
        Passed(NoPin);
        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.Crashed, Model: Model));
        var unpinned = engines.Choose(_maki, threads: 2, "openvino");
        Equal((UpscaleEngineKind.OpenVinoCpu, false), (unpinned.Kind, unpinned.Pinned));
        Passed(Pin);
        True(engines.Choose(_maki, threads: 2, "openvino").Pinned);
        True(New("openvino").Choose(_maki, threads: 2, "auto").Pinned);
    }
    [Fact] public void A_timed_out_probe_is_unknown_again_once_its_back_off_runs_out() {
        if (!OpenVinoRuntime.Shipped) { return; }
        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.TimedOut, Model: Model, Attempts: 1, RetryAfter: DateTimeOffset.UtcNow.AddHours(1)));
        _state.SetProbe(NoPin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.Crashed, Model: Model));
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Empty(_calibration.Due);
        _state.SetProbe(Pin, new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleProbe.TimedOut, Model: Model, Attempts: 1, RetryAfter: DateTimeOffset.UtcNow.AddSeconds(-1)));
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }
    [Fact] public void Onnx_runtime_backing_off_schedules_nothing_until_it_runs_out() {
        if (!OpenVinoRuntime.Shipped) { return; }
        _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(2, Model, "ort", new Dictionary<string, double>(), DateTimeOffset.UtcNow, RetryAfter: DateTimeOffset.UtcNow.AddHours(1), Attempts: 1));
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2, "openvino"));
        Empty(_calibration.Due);
        _state.SetCalibration(UpscaleModelId.Maki2x, new UpscaleCalibrationEntry(2, Model, "ort", new Dictionary<string, double>(), DateTimeOffset.UtcNow, RetryAfter: DateTimeOffset.UtcNow.AddSeconds(-1), Attempts: 1));
        Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2));
        Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }
    [Fact] public void The_back_off_grows_fourfold_up_to_a_week() { Equal([1d, 4, 16, 64, 168, 168], Enumerable.Range(1, 6).Select(attempts => UpscaleEngines.Backoff(attempts).TotalHours)); }
    [Fact] public void Without_the_whole_machine_pinned_is_never_chosen_even_after_it_passed_once() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin, NoPin);
        _topology = new CpuTopology.Snapshot(8, false, "8 of 16 online CPUs allowed", "Test CPU | 0-15 | max");
        var choice = New().Choose(_maki, threads: 2, "openvino");
        Equal((UpscaleEngineKind.OpenVinoCpu, false), (choice.Kind, choice.Pinned));
    }
    [Fact] public void Without_the_libraries_nothing_is_scheduled() { File.Delete(Combine(_dir, "openvino", OpenVinoNative.FileName)); Same(EngineChoice.OnnxRuntime, New("openvino").Choose(_maki, threads: 2)); Same(EngineChoice.OnnxRuntime, New().Choose(_maki, threads: 2)); Empty(_calibration.Due); }
    [Theory] [InlineData(null, "auto", "auto")]
    [InlineData("openvino", "OpenVINO ", "openvino")]
    [InlineData("cpu", "onnxruntime", "onnxruntime")]
    [InlineData("gpu:integrated", "fast", "auto")]
    public async Task The_two_settings_read_leniently(string? device, string? cpuEngine, string expectedEngine) {
        if (device is not null) { _settings.Set(SettingKeys.UpscalingDevice, device); }
        if (cpuEngine is not null) { _settings.Set(SettingKeys.UpscalingCpuEngine, cpuEngine); }
        var options = await UpscaleOptions.LoadAsync(_settings, default);
        Equal(device is "cpu" or "gpu:integrated" ? device : "auto", options.Device);
        Equal(expectedEngine, options.CpuEngine);
    }
    public static TheoryData<string> Failures() => ["load", "compile", "run"];
    [Theory] [MemberData(nameof(Failures))]
    public void An_openvino_failure_reruns_the_page_on_the_next_engine_and_is_not_tried_again(string where) {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin);
        var (upscaler, loads) = Upscaler(where);
        var source = TileConformanceTests.Page(300, 513, 3);
        var expected = Plain().Run(source, _maki, threads: 2, luma: false, default);
        var page = upscaler.Run(source, _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Equal(expected.Pixels, page.Pixels);
        Equal((false, UpscaleEngineState.FailedAtRuntime, Model), (_state.Probe(Pin)!.Ok, _state.Probe(Pin)!.Reason, _state.Probe(Pin)!.Model));
        Null(upscaler.LoadedModelOf(UpscaleModelId.Maki2x, UpscaleEngineKind.OpenVinoCpu));
        var line = Single(_log.Entries);
        Equal(LogLevel.Information, line.Level);
        Contains(Pin, line.Message, Ordinal);
        Empty(Loading());
        upscaler.Run(source, _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Single(loads);
        Single(_log.Entries);
        Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }
    public static TheoryData<string> NotTheEngine() => ["model-load", "model-run", "cancel"];
    [Theory] [MemberData(nameof(NotTheEngine))]
    public void A_model_fault_or_a_cancellation_on_openvino_is_not_marked_failed_and_clears_the_tripwire(string where) {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin);
        using var cancel = new CancellationTokenSource();
        var (upscaler, _) = Upscaler(where, onPrepare: where == "cancel" ? cancel.Cancel : null);
        var source = TileConformanceTests.Page(300, 513, 3);
        var thrown = Record.Exception(() => upscaler.Run(source, _maki, threads: 2, luma: false, cancel.Token, cpuEngine: "openvino"));
        NotNull(thrown);
        if (where == "cancel") { IsAssignableFrom<OperationCanceledException>(thrown); }
        True(_state.Probe(Pin)!.Ok);
        Empty(_log.Entries);
        Empty(Loading());
        var restarted = new UpscaleEngineState(_state.FilePath, () => "ov", () => _topology.Signature, NullLogger.Instance);
        True(restarted.Probe(Pin)!.Ok);
    }
    [JpegXlTheory]
    [MemberData(nameof(Failures))]
    public async Task A_streamed_page_whose_engine_fails_is_run_again_whole(string where) {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin);
        _settings.Set(SettingKeys.UpscalingCpuEngine, "openvino");
        var (upscaler, _) = Upscaler(where);
        var streamed = 0;
        upscaler.StreamStarted = _ => streamed++;
        var colour = TileConformanceTests.Page(300, 400, 3).EncodePng();
        var result = await upscaler.UpscaleAsync(colour, UpscaleModelId.Maki2x, default);
        Equal(1, streamed);
        Equal(UpscaleOutcome.Ready, result.Outcome);
        Equal("jxl", result.Extension);
        Equal(UpscaleEngineState.FailedAtRuntime, _state.Probe(Pin)!.Reason);
        DoesNotContain(_upscalerLog.Entries, e => e.Message.Contains("JPEG XL", Ordinal));
        Empty(Loading());
    }
    [JpegXlFact] public async Task A_model_fault_on_a_streamed_page_is_model_unavailable_without_a_whole_retry() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin);
        _settings.Set(SettingKeys.UpscalingCpuEngine, "openvino");
        var (upscaler, loads) = Upscaler("model-load");
        var streamed = 0;
        upscaler.StreamStarted = _ => streamed++;
        var result = await upscaler.UpscaleAsync(TileConformanceTests.Page(300, 400, 3).EncodePng(), UpscaleModelId.Maki2x, default);
        Equal(1, streamed);
        Equal((UpscaleOutcome.Failed, UpscaleReasons.ModelUnavailable), (result.Outcome, result.Reason));
        Single(loads);
        True(_state.Probe(Pin)!.Ok);
        DoesNotContain(_upscalerLog.Entries, e => e.Message.Contains("JPEG XL", Ordinal));
    }
    [Fact] public void The_tripwire_is_set_before_the_first_load_and_cleared_by_the_first_page() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin);
        string? during = null;
        var (upscaler, loads) = Upscaler(null, onPrepare: () => during = File.ReadAllText(_state.FilePath));
        var source = TileConformanceTests.Page(300, 513, 3);
        upscaler.Run(source, _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        var loading = Loading(during);
        Equal((Pin, Model), (Single(loading)!["key"]!.GetValue<string>(), loading[0]!["model"]!.GetValue<string>()));
        Empty(Loading());
        True(_state.Probe(Pin)!.Ok);
        upscaler.ReleaseModel(UpscaleModelId.Maki2x);
        during = null;
        upscaler.Run(source, _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Equal(2, loads.Count);
        Empty(Loading(during));
    }
    [Fact] public void Only_a_page_that_ran_an_inference_confirms_the_configuration() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin);
        string? during = null;
        var (upscaler, loads) = Upscaler(null, onPrepare: () => during = File.ReadAllText(_state.FilePath));
        var white = new Raster(300, 300, 3);
        white.Pixels.AsSpan().Fill(255);
        upscaler.Run(white, _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Null(during);
        Single(loads);
        Empty(Loading());
        upscaler.Run(TileConformanceTests.Page(300, 513, 3), _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Single(loads);
        Equal(Pin, Single(Loading(during))!["key"]!.GetValue<string>());
        during = null;
        upscaler.Run(TileConformanceTests.Page(300, 513, 3), _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Empty(Loading(during));
    }
    [Fact] public void A_tripwire_that_cannot_be_saved_keeps_the_page_on_onnx_runtime_and_logs_once() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin);
        Directory.CreateDirectory(_state.FilePath + ".tmp");
        var (upscaler, loads) = Upscaler(null);
        var source = TileConformanceTests.Page(300, 513, 3);
        var expected = Plain().Run(source, _maki, threads: 2, luma: false, default);
        var page = upscaler.Run(source, _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        upscaler.Run(source, _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Equal(expected.Pixels, page.Pixels);
        Empty(loads);
        Contains("crash marker", Single(_log.Entries).Message, Ordinal);
        True(_state.Probe(Pin)!.Ok);
    }
    [Fact] public void Loading_checks_the_probe_ran_this_very_file() {
        if (!OpenVinoRuntime.Shipped) { return; }
        _state.SetProbe(Pin, new UpscaleProbeEntry(true, DateTimeOffset.UtcNow, Model: "the file before"));
        var (upscaler, loads) = Upscaler(null);
        upscaler.ChooseEngine = _ => UpscaleEngines.OpenVinoCandidates(_maki, 2, _topology)[0];
        var source = TileConformanceTests.Page(300, 513, 3);
        var expected = Plain().Run(source, _maki, threads: 2, luma: false, default);
        var page = upscaler.Run(source, _maki, threads: 2, luma: false, default);
        Equal(expected.Pixels, page.Pixels);
        Empty(loads);
        True(_state.Probe(Pin)!.Ok);
        Equal([UpscaleModelId.Maki2x], _calibration.Due);
    }
    [Fact] public void A_pinned_load_reads_the_cpus_again_and_stays_off_without_the_whole_machine() {
        if (!OpenVinoRuntime.Shipped) { return; }
        Passed(Pin, NoPin);
        _fresh = new CpuTopology.Snapshot(8, false, "8 of 16 online CPUs allowed", "Test CPU | 0-15 | max");
        var (upscaler, loads) = Upscaler(null);
        True(New().Choose(_maki, threads: 2, "openvino").Pinned);
        upscaler.Run(TileConformanceTests.Page(300, 513, 3), _maki, threads: 2, luma: false, default, cpuEngine: "openvino");
        Empty(loads);
        Contains("whole machine", Single(_log.Entries).Message, Ordinal);
        True(_state.Probe(Pin)!.Ok);
        Empty(Loading());
    }
    private OnnxPageUpscaler Plain() => new(_catalog, Store(), _settings, NullLogger<OnnxPageUpscaler>.Instance);
    private UpscaleModelStore Store() => new(new UpscaleTestKit.NoHttp(), new AppPaths(_config), _settings, _catalog, NullLogger<UpscaleModelStore>.Instance);
    private (OnnxPageUpscaler Upscaler, List<EngineChoice> Loads) Upscaler(string? failAt, Action? onPrepare = null) {
        var loads = new List<EngineChoice>();
        var upscaler = new OnnxPageUpscaler(_catalog, Store(), _settings, _upscalerLog, New()) {
            LoadEngine = (info, choice, path) => {
                var ort = OnnxTileModel.Load(path, info.InputName);
                if (choice.Kind == UpscaleEngineKind.OnnxCpu) { return ort; }
                loads.Add(choice);
                if (failAt is "load" or "model-load") { ort.Dispose(); throw failAt == "load" ? new OpenVinoException("OpenVINO failed reading the model (status -1): test") : new InvalidDataException("The model crops 16 px, past the 12 px pad."); }
                return new StandIn(ort, failAt, onPrepare);
            },
        };
        return (upscaler, loads);
    }
    private sealed class StandIn(OnnxTileModel inner, string? failAt, Action? onPrepare) : TileModel {
        public override UpscaleEngineKind Kind => UpscaleEngineKind.OpenVinoCpu;
        public override int ContextCrop => inner.ContextCrop;
        public override bool HalfInput => inner.HalfInput;
        public override bool HalfOutput => inner.HalfOutput;
        public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers) { onPrepare?.Invoke(); return failAt == "compile" ? throw new OpenVinoException("OpenVINO failed compiling the model (status -1): test") : new Page(inner.Prepare(contextWidth, contextHeight, modelScale, workers), failAt); }
        public override void Dispose() => inner.Dispose();
        private sealed class Page(TilePage inner, string? failAt) : TilePage {
            public override int Concurrency => inner.Concurrency;
            public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) => failAt is "run" or "model-run" ? new Failing(failAt) : inner.CreateRunner(buffers, stop);
            public override void Dispose() => inner.Dispose();
        }
        private sealed class Failing(string failAt) : TileRunner {
            public override void Run(CancellationToken ct) => throw (failAt == "run" ? new OpenVinoException("OpenVINO failed running a tile (status -1): test") : new InvalidDataException("Resizing a tile gave 0x0."));
            public override void Dispose() {
            }
        }
    }
}
