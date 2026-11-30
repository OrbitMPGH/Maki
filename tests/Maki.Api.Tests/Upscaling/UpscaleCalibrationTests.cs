using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>Answers probes from a script, records them, and can hold one until it is cancelled.</summary>
internal sealed class FakeProbe : IUpscaleProbe
{
    private readonly Lock _gate = new();
    private readonly List<UpscaleProbeRequest> _requests = [];

    /// <summary>Tiles a second by candidate key (<c>ort</c>, <c>ovcpu|s4|pin</c>, ...); 100 when missing.</summary>
    public Dictionary<string, double> Scores { get; } = [];

    /// <summary>Candidate keys whose probes fail, with the reason.</summary>
    public Dictionary<string, string> Failures { get; } = [];

    /// <summary>ONNX Runtime's first pass in seconds.</summary>
    public double OrtFirstPass { get; set; } = 1;

    /// <summary>Set to hold the next probe until it is cancelled; it is completed when that probe starts.</summary>
    public TaskCompletionSource? HoldNext { get; set; }

    public IReadOnlyList<UpscaleProbeRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public static string KeyOf(UpscaleProbeRequest request) =>
        request.Engine == UpscaleOptions.OnnxRuntimeEngine ? "ort" : $"ovcpu|s{request.Streams}|{(request.Pinned ? "pin" : "nopin")}";

    public async Task<UpscaleProbeResult> RunAsync(UpscaleProbeRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            _requests.Add(request);
        }

        if (HoldNext is { } hold)
        {
            HoldNext = null;
            hold.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }

        ct.ThrowIfCancellationRequested();
        var key = KeyOf(request);
        if (Failures.TryGetValue(key, out var reason))
        {
            return UpscaleProbeResult.Fail(reason, "scripted");
        }

        var first = key == "ort" ? OrtFirstPass : 0.5;
        return new UpscaleProbeResult(true, null,
            new UpscaleProbeOutput(true, FirstPassSeconds: first, TilesPerSecond: Scores.GetValueOrDefault(key, 100)), null);
    }
}

public sealed class UpscaleCalibrationTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-calibration-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new FakeAppSettings()
        .Set(SettingKeys.UpscalingEnabled, "true")
        .Set(SettingKeys.UpscalingModels, "maki-2x,maki-2x-hq")
        .Set(SettingKeys.UpscalingThreads, "4");
    private readonly UpscaleModelCatalog _catalog = new();
    private readonly FakeProbe _probe = new();
    private readonly OpenVinoTests.ListLogger<UpscaleCalibration> _log = new();
    private readonly UpscaleEngineState _state;
    private readonly OpenVinoRuntime _runtime;
    private readonly string _model;
    private CpuTopology.Snapshot _topology = new(8, true, "the whole machine", "Test CPU | 0-15 | max");
    private UpscaleCalibration? _calibration;

    public UpscaleCalibrationTests()
    {
        _state = new UpscaleEngineState(Path.Combine(_dir, UpscaleEngineState.FileName), () => "ov", () => _topology.Signature,
            NullLogger.Instance);
        var library = Path.Combine(_dir, "openvino");
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(library, OpenVinoNative.FileName), "");
        _runtime = new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, library);
        _model = Path.Combine(_dir, "maki-2x.onnx");
        File.WriteAllBytes(_model, new byte[1000]);
    }

    public void Dispose()
    {
        _calibration?.Dispose();
        UpscaleTestKit.TryDelete(_dir);
    }

    private UpscaleCalibration New(string? variable = null, UpscaleQueue? queue = null)
    {
        _calibration = new UpscaleCalibration(_probe, _state, _catalog, _ => _model, _settings, queue, _runtime, variable,
            () => _topology, _log)
        {
            QuietBefore = TimeSpan.Zero,
            Poll = TimeSpan.FromMilliseconds(10),
        };
        return _calibration;
    }

    private static async Task Settled(UpscaleCalibration calibration)
    {
        var deadline = DateTime.UtcNow + Wait;
        while ((calibration.Due.Count > 0 || !calibration.Loop.IsCompleted) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Empty(calibration.Due);
    }

    [Fact]
    public async Task Safety_probes_come_first_then_two_rounds_the_second_reversed()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        var requests = _probe.Requests;
        Assert.Equal(
            ["ovcpu|s4|nopin", "ovcpu|s4|pin", "ort", "ovcpu|s4|nopin", "ovcpu|s4|pin", "ovcpu|s4|pin", "ovcpu|s4|nopin", "ort"],
            requests.Select(FakeProbe.KeyOf));
        Assert.All(requests.Take(2), r => Assert.Equal(0, r.Seconds));
        Assert.All(requests.Skip(2), r => Assert.Equal(2, r.Seconds));
        Assert.All(requests, r => Assert.Equal((_model, 4, false), (r.Path, r.Threads, r.Half)));
        Assert.All(requests.Where(r => r.Engine == "openvino"), r => Assert.True(r.Square));
        Assert.False(requests.First(r => r.Engine == "onnxruntime").Square);
        Assert.True(_state.Probe("ovcpu|maki-2x|s4|pin")!.Ok);
        Assert.True(_state.Probe("ovcpu|maki-2x|s4|nopin")!.Ok);
        var line = Assert.Single(_log.Entries, e => e.Message.Contains("Measured", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
    }

    [Theory]
    [InlineData(104, "ort")]
    [InlineData(106, "ovcpu|s4|pin")]
    public async Task Openvino_must_beat_onnx_runtime_by_five_percent(double openVino, string winner)
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.Scores["ort"] = 100;
        _probe.Scores["ovcpu|s4|nopin"] = openVino - 2;
        _probe.Scores["ovcpu|s4|pin"] = openVino;
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        var entry = _state.Calibration(UpscaleModelId.Maki2x)!;
        Assert.Equal((winner, 4, 1000L), (entry.Winner, entry.Threads, entry.ModelLength));
        Assert.Equal(openVino, entry.TilesPerSecond["ovcpu|s4|pin"]);
    }

    [Fact]
    public async Task A_failed_pinned_probe_leaves_unpinned_and_onnx_runtime()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.Failures["ovcpu|s4|pin"] = UpscaleProbe.Crashed;
        _probe.Scores["ovcpu|s4|nopin"] = 150;
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.Equal(1, _probe.Requests.Count(r => r.Pinned));
        var entry = _state.Calibration(UpscaleModelId.Maki2x)!;
        Assert.Equal("ovcpu|s4|nopin", entry.Winner);
        Assert.Equal(["ort", "ovcpu|s4|nopin"], entry.TilesPerSecond.Keys.Order());
        Assert.Equal(UpscaleProbe.Crashed, _state.Probe("ovcpu|maki-2x|s4|pin")!.Reason);
    }

    [Fact]
    public async Task Pinning_is_never_tried_without_the_whole_machine()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _topology = new CpuTopology.Snapshot(4, false, "4 of 16 online CPUs allowed", "Test CPU | 0,2,4,6 | max");
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.DoesNotContain(_probe.Requests, r => r.Pinned);
        Assert.Equal(["ort", "ovcpu|s4|nopin"], _state.Calibration(UpscaleModelId.Maki2x)!.TilesPerSecond.Keys.Order());
    }

    [Fact]
    public async Task A_foreground_page_kills_the_probe_and_the_model_runs_again_later()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        var calibration = New();
        calibration.QuietBefore = TimeSpan.FromMilliseconds(300);
        calibration.Request(UpscaleModelId.Maki2x);
        await held.Task.WaitAsync(Wait);
        Assert.True(calibration.Running);
        Assert.True(calibration.HoldsBackground);

        calibration.Preempt();

        await WaitUntil(() => !calibration.Running);
        Assert.Equal([UpscaleModelId.Maki2x], calibration.Due);
        Assert.Null(_state.Probe("ovcpu|maki-2x|s4|nopin"));
        Assert.False(calibration.HoldsBackground);
        await Settled(calibration);
        Assert.NotNull(_state.Calibration(UpscaleModelId.Maki2x));
        Assert.Equal(9, _probe.Requests.Count);
    }

    [Fact]
    public async Task It_waits_for_the_queue_to_have_no_foreground_work()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var queue = new UpscaleQueue();
        queue.Replace(1, 7, "maki-2x", [UpscaleTestKit.Item(1, model: "maki-2x")]);
        var calibration = New(queue: queue);
        calibration.QuietBefore = TimeSpan.FromMilliseconds(100);
        calibration.Request(UpscaleModelId.Maki2x);
        await Task.Delay(200);
        Assert.Empty(_probe.Requests);
        Assert.False(calibration.HoldsBackground);

        queue.Cancel(1);

        await Settled(calibration);
        Assert.NotEmpty(_probe.Requests);
    }

    [Fact]
    public async Task A_threads_change_makes_the_entry_stale_for_both_models()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        calibration.Request(UpscaleModelId.Maki2xHq);
        await Settled(calibration);
        var before = _probe.Requests.Count;

        calibration.RequestIfStale(await UpscaleOptions.LoadAsync(_settings, default));
        await Settled(calibration);
        Assert.Equal(before, _probe.Requests.Count);

        _settings.Set(SettingKeys.UpscalingThreads, "2");
        calibration.RequestIfStale(await UpscaleOptions.LoadAsync(_settings, default));
        await Settled(calibration);

        Assert.Equal(2, _state.Calibration(UpscaleModelId.Maki2x)!.Threads);
        Assert.Equal(2, _state.Calibration(UpscaleModelId.Maki2xHq)!.Threads);
        Assert.Contains(_probe.Requests.Skip(before), r => r.Model == "maki-2x");
        Assert.Contains(_probe.Requests.Skip(before), r => r.Model == "maki-2x-hq");
    }

    [Fact]
    public async Task Nothing_runs_while_the_tier_is_off()
    {
        _settings.Set(SettingKeys.UpscalingEnabled, "false");
        var calibration = New();

        calibration.RequestIfStale(await UpscaleOptions.LoadAsync(_settings, default));
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.Empty(_probe.Requests);
        Assert.Null(_state.Calibration(UpscaleModelId.Maki2x));
    }

    [Theory]
    [InlineData(null, "onnxruntime")]
    [InlineData("onnxruntime", "openvino")]
    public async Task Onnx_runtime_by_setting_or_variable_never_probes(string? variable, string setting)
    {
        _settings.Set(SettingKeys.UpscalingCpuEngine, setting);
        var calibration = New(variable);

        calibration.RequestIfStale(await UpscaleOptions.LoadAsync(_settings, default));
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.Empty(_probe.Requests);
    }

    [Fact]
    public async Task The_openvino_setting_tests_safety_and_times_nothing()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _settings.Set(SettingKeys.UpscalingCpuEngine, "openvino");
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.Equal(2, _probe.Requests.Count);
        Assert.All(_probe.Requests, r => Assert.Equal((0d, "openvino"), (r.Seconds, r.Engine)));
        Assert.Null(_state.Calibration(UpscaleModelId.Maki2x));
    }

    [Fact]
    public async Task A_slow_machine_measures_every_candidate_on_half_the_page()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.OrtFirstPass = 25;
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        var timed = _probe.Requests.Where(r => r.Seconds > 0).ToList();
        Assert.False(timed[0].Half);
        Assert.All(timed.Skip(1), r => Assert.True(r.Half));
        Assert.Equal(7, timed.Count);
        Assert.True(_state.Calibration(UpscaleModelId.Maki2x)!.Half);
    }

    [Fact]
    public async Task Onnx_runtime_failing_its_measurement_stores_nothing()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.Failures["ort"] = UpscaleProbe.TimedOut;
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.Null(_state.Calibration(UpscaleModelId.Maki2x));
        Assert.Contains(_log.Entries, e => e.Message.Contains("ONNX Runtime", StringComparison.Ordinal));
    }

    [Fact]
    public void The_winner_rule()
    {
        Assert.Equal("ort", UpscaleEngines.Winner(new Dictionary<string, double> { ["ort"] = 100, ["ovcpu|s4|pin"] = 104.9 }));
        Assert.Equal("ovcpu|s4|pin", UpscaleEngines.Winner(new Dictionary<string, double> { ["ort"] = 100, ["ovcpu|s4|pin"] = 105 }));
        Assert.Equal("ovcpu|s4|nopin", UpscaleEngines.Winner(new Dictionary<string, double>
        {
            ["ort"] = 100, ["ovcpu|s4|pin"] = 110, ["ovcpu|s4|nopin"] = 111,
        }));
        Assert.Equal("ort", UpscaleEngines.Winner(new Dictionary<string, double> { ["ort"] = 100 }));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
