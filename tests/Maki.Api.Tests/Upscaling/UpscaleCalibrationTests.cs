using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests.Upscaling;

/// <summary>Answers probes from a script, records them, and can hold one until it is cancelled or released.</summary>
internal sealed class FakeProbe : IUpscaleProbe
{
    private readonly Lock _gate = new();
    private readonly List<UpscaleProbeRequest> _requests = [];

    /// <summary>Tiles a second by candidate key (<c>ort</c>, <c>ovcpu|s4|pin</c>, ...); 100 when missing.</summary>
    public Dictionary<string, double> Scores { get; } = [];

    /// <summary>Candidate keys (<c>sample</c> for the first measurement) whose probes fail, with the reason.</summary>
    public Dictionary<string, string> Failures { get; } = [];

    /// <summary>What the first measurement reports: seconds a tile on ONNX Runtime, over <see cref="PageTiles"/> tiles.</summary>
    public double SecondsPerTile { get; set; } = 0.01;

    public int PageTiles { get; set; } = 100;

    /// <summary>Set to hold the next probe until it is cancelled; it is completed when that probe starts.</summary>
    public TaskCompletionSource? HoldNext { get; set; }

    /// <summary>Set to hold the next probe, cancelled or not, until <c>Release</c> completes; <c>Started</c> completes as it starts.</summary>
    public (TaskCompletionSource Started, TaskCompletionSource Release)? HoldNextRegardless { get; set; }

    /// <summary>Called with each request as it starts.</summary>
    public Action<UpscaleProbeRequest>? OnRun { get; set; }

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

    /// <summary>What a <c>devices</c> probe lists.</summary>
    public List<UpscaleGpuDevice> GpuDevices { get; } = [GpuTestKit.DiscreteDevice];

    /// <summary>A reason to fail a request with, from the request and its environment, before <see cref="Failures"/>.</summary>
    public Func<UpscaleProbeRequest, IReadOnlyDictionary<string, string>?, string?>? FailFor { get; set; }

    /// <summary>Shapes (<c>WxH</c>) a batch <c>verify</c> reports as wrong output.</summary>
    public HashSet<string> WrongShapes { get; } = [];

    /// <summary>The environment each request was started with, in order.</summary>
    public List<IReadOnlyDictionary<string, string>?> Environments { get; } = [];

    /// <summary>
    /// <c>sample</c>, <c>ort</c>, <c>ovcpu|s4|pin</c>; for the GPU <c>devices</c>, <c>ovgpu|maki-2x</c> and
    /// <c>verify|maki-2x|176x196</c>.
    /// </summary>
    public static string KeyOf(UpscaleProbeRequest request) =>
        request.Kind == UpscaleProbeRequest.DevicesKind ? "devices"
        : request.Kind == UpscaleProbeRequest.VerifyKind ? $"verify|{request.Model}|{request.ContextWidth}x{request.ContextHeight}"
        : request.SampleTiles > 0 ? "sample"
        : request.Engine == UpscaleOptions.OnnxRuntimeEngine ? "ort"
        : request.Device.StartsWith("GPU", StringComparison.Ordinal) ? $"ovgpu|{request.Model}"
        : $"ovcpu|s{request.Streams}|{(request.Pinned ? "pin" : "nopin")}";

    public Task<UpscaleProbeResult> RunAsync(UpscaleProbeRequest request, CancellationToken ct) => RunAsync(request, null, ct);

    public async Task<UpscaleProbeResult> RunAsync(
        UpscaleProbeRequest request, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        lock (_gate)
        {
            _requests.Add(request);
            Environments.Add(environment);
        }

        OnRun?.Invoke(request);
        if (HoldNext is { } hold)
        {
            HoldNext = null;
            hold.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }

        if (HoldNextRegardless is { } regardless)
        {
            HoldNextRegardless = null;
            regardless.Started.TrySetResult();
            await regardless.Release.Task;
        }
        else
        {
            ct.ThrowIfCancellationRequested();
        }

        var key = KeyOf(request);
        if (FailFor?.Invoke(request, environment) is { } scripted)
        {
            return UpscaleProbeResult.Fail(scripted, "scripted");
        }

        if (Failures.TryGetValue(key, out var reason))
        {
            return UpscaleProbeResult.Fail(reason, "scripted");
        }

        if (key == "devices")
        {
            return new UpscaleProbeResult(true, null, new UpscaleProbeOutput(true, Devices: [.. GpuDevices]), null);
        }

        if (request.Kind == UpscaleProbeRequest.VerifyKind && request.Shapes is { } shapes)
        {
            var checks = shapes.Select(shape => new UpscaleShapeCheck(shape[0], shape[1],
                WrongShapes.Contains($"{shape[0]}x{shape[1]}") ? 99 : 1)).ToList();
            var wrong = checks.Any(c => c.MaxDifference > UpscaleProbe.GpuLevels);
            return new UpscaleProbeResult(!wrong, wrong ? UpscaleProbe.WrongOutput : null,
                new UpscaleProbeOutput(!wrong, wrong ? UpscaleProbe.WrongOutput : null, MaxDifference: checks.Max(c => c.MaxDifference),
                    ShapeChecks: checks), wrong ? "scripted" : null);
        }

        if (key == "sample")
        {
            return new UpscaleProbeResult(true, null,
                new UpscaleProbeOutput(true, SecondsPerTile: SecondsPerTile, PageTiles: PageTiles, Tiles: request.SampleTiles), null);
        }

        return new UpscaleProbeResult(true, null,
            new UpscaleProbeOutput(true, FirstPassSeconds: 0.5, TilesPerSecond: Scores.GetValueOrDefault(key, 100)), null);
    }
}

/// <summary>Settings that throw on their first reads, as a busy database would.</summary>
internal sealed class FlakySettings(IAppSettings inner, int failures) : IAppSettings
{
    private int _failures = failures;

    public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
        Interlocked.Decrement(ref _failures) >= 0 ? throw new IOException("database is locked") : inner.GetAsync(key, ct);

    public Task SetAsync(string key, string? value, CancellationToken ct = default) => inner.SetAsync(key, value, ct);
}

public sealed class UpscaleCalibrationTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-calibration-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new FakeAppSettings()
        .Set(SettingKeys.UpscalingEnabled, "true")
        .Set(SettingKeys.UpscalingModels, "maki-2x,span-s")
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

    private string Model => ModelFingerprint.Of(_model)!;

    private UpscaleCalibration New(string? variable = null, UpscaleQueue? queue = null, IAppSettings? settings = null)
    {
        _calibration = new UpscaleCalibration(_probe, _state, _catalog, _ => _model, settings ?? _settings, queue, _runtime, variable,
            () => _topology, _log)
        {
            QuietBefore = TimeSpan.Zero,
            Poll = TimeSpan.FromMilliseconds(10),
        };
        return _calibration;
    }

    private async Task<UpscaleOptions> Options() => await UpscaleOptions.LoadAsync(_settings, default);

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
    public async Task A_quick_sample_then_safety_probes_then_two_rounds_the_second_reversed()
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
            ["sample", "ovcpu|s4|nopin", "ovcpu|s4|pin", "ort", "ovcpu|s4|nopin", "ovcpu|s4|pin", "ovcpu|s4|pin", "ovcpu|s4|nopin", "ort"],
            requests.Select(FakeProbe.KeyOf));
        Assert.Equal(UpscaleCalibration.SampleTiles(4), requests[0].SampleTiles);
        Assert.All(requests.Take(3), r => Assert.Equal(0, r.Seconds));
        Assert.All(requests.Skip(3), r => Assert.Equal(2, r.Seconds));
        Assert.All(requests, r => Assert.Equal((_model, 4, false), (r.Path, r.Threads, r.Half)));
        Assert.All(requests.Skip(1), r => Assert.Equal(1, r.ExpectedSeconds));
        Assert.All(requests.Where(r => r.Engine == "openvino"), r => Assert.True(r.Square));
        Assert.All(requests.Where(r => r.Engine == "onnxruntime"), r => Assert.False(r.Square));
        Assert.Equal((true, Model), (_state.Probe("ovcpu|maki-2x|s4|pin")!.Ok, _state.Probe("ovcpu|maki-2x|s4|pin")!.Model));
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
        Assert.Equal((winner, 4, Model), (entry.Winner, entry.Threads, entry.Model));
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
        var pinned = _state.Probe("ovcpu|maki-2x|s4|pin")!;
        Assert.Equal((UpscaleProbe.Crashed, null), (pinned.Reason, pinned.RetryAfter));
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
        Assert.Equal(10, _probe.Requests.Count);
    }

    [Fact]
    public async Task A_page_that_starts_while_the_settings_are_read_keeps_the_child_from_starting()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        IDisposable? page = null;
        calibration.AfterQuiet = () => page ??= calibration.BeginForeground();
        calibration.Request(UpscaleModelId.Maki2x);
        await WaitUntil(() => page is not null);

        await Task.Delay(300);
        Assert.Empty(_probe.Requests);
        Assert.False(calibration.HoldsBackground);

        page!.Dispose();
        await Settled(calibration);
        Assert.NotNull(_state.Calibration(UpscaleModelId.Maki2x));
    }

    [Fact]
    public async Task A_foreground_lease_keeps_calibration_off_for_as_long_as_it_is_held()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        calibration.QuietBefore = TimeSpan.FromMilliseconds(50);
        var benchmark = calibration.BeginForeground();
        calibration.Request(UpscaleModelId.Maki2x);

        await Task.Delay(400);
        Assert.Empty(_probe.Requests);
        Assert.False(calibration.HoldsBackground);

        benchmark.Dispose();
        await Settled(calibration);
        Assert.NotEmpty(_probe.Requests);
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
    public async Task A_threads_change_makes_the_entry_stale()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);
        var before = _probe.Requests.Count;

        calibration.RequestIfStale(await Options());
        await Settled(calibration);
        Assert.Equal(before, _probe.Requests.Count);

        _settings.Set(SettingKeys.UpscalingThreads, "2");
        calibration.RequestIfStale(await Options());
        await Settled(calibration);

        Assert.Equal(2, _state.Calibration(UpscaleModelId.Maki2x)!.Threads);
        Assert.Contains(_probe.Requests.Skip(before), r => r.Model == "maki-2x");
    }

    [Fact]
    public async Task Turning_the_tier_off_mid_run_kills_the_child_and_drops_every_due_model()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await held.Task.WaitAsync(Wait);
        var before = await Options();

        _settings.Set(SettingKeys.UpscalingEnabled, "false");
        calibration.SettingsSaved(before, await Options());

        await WaitUntil(() => !calibration.Running && calibration.Loop.IsCompleted);
        Assert.Empty(calibration.Due);
        Assert.Single(_probe.Requests);
        Assert.Null(_state.Calibration(UpscaleModelId.Maki2x));
    }

    [Fact]
    public async Task A_threads_change_mid_run_starts_over_and_the_old_run_stores_nothing()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        // The old run's first safety probe comes back after the save, as a child that ignored the kill would.
        var held = (Started: new TaskCompletionSource(), Release: new TaskCompletionSource());
        _probe.OnRun = request =>
        {
            if (FakeProbe.KeyOf(request) == "ovcpu|s4|nopin" && _probe.Requests.Count == 2)
            {
                _probe.HoldNextRegardless = held;
            }
        };
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await held.Started.Task.WaitAsync(Wait);
        var before = await Options();

        _settings.Set(SettingKeys.UpscalingThreads, "2");
        calibration.SettingsSaved(before, await Options());
        Assert.Contains(UpscaleModelId.Maki2x, calibration.Due);
        held.Release.SetResult();
        await Settled(calibration);

        Assert.Null(_state.Probe("ovcpu|maki-2x|s4|nopin"));
        Assert.True(_state.Probe("ovcpu|maki-2x|s2|nopin")!.Ok);
        Assert.Equal(2, _state.Calibration(UpscaleModelId.Maki2x)!.Threads);
        Assert.All(_probe.Requests.Skip(2), r => Assert.Equal(2, r.Threads));
    }

    [Fact]
    public async Task A_result_is_dropped_when_the_cpus_changed_while_its_child_ran()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.OnRun = request =>
        {
            if (FakeProbe.KeyOf(request) == "ovcpu|s4|nopin")
            {
                _topology = new CpuTopology.Snapshot(2, false, "2 of 16 online CPUs allowed", "Test CPU | 0-1 | max");
            }
        };
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.Null(_state.Probe("ovcpu|maki-2x|s4|nopin"));
        Assert.True(_state.Probe("ovcpu|maki-2x|s2|nopin")!.Ok);
        Assert.Equal(["ort", "ovcpu|s2|nopin"], _state.Calibration(UpscaleModelId.Maki2x)!.TilesPerSecond.Keys.Order());
    }

    [Fact]
    public async Task Nothing_runs_while_the_tier_is_off()
    {
        _settings.Set(SettingKeys.UpscalingEnabled, "false");
        var calibration = New();

        calibration.RequestIfStale(await Options());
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

        calibration.RequestIfStale(await Options());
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

        Assert.Equal(["sample", "ovcpu|s4|nopin", "ovcpu|s4|pin"], _probe.Requests.Select(FakeProbe.KeyOf));
        Assert.All(_probe.Requests.Skip(1), r => Assert.Equal((0d, "openvino"), (r.Seconds, r.Engine)));
        Assert.Null(_state.Calibration(UpscaleModelId.Maki2x));

        // Both known now: another request runs nothing.
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);
        Assert.Equal(3, _probe.Requests.Count);
    }

    [Fact]
    public async Task A_slow_machine_runs_every_probe_of_the_model_on_half_the_page_with_longer_timeouts()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        // 0.3 s a tile over 100 tiles: 30 s a page, past the 20 s line.
        _probe.SecondsPerTile = 0.3;
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        var requests = _probe.Requests;
        Assert.False(requests[0].Half);
        Assert.Equal(9, requests.Count);
        Assert.All(requests.Skip(1), r => Assert.Equal((true, 15d), (r.Half, r.ExpectedSeconds)));
        Assert.True(_state.Calibration(UpscaleModelId.Maki2x)!.Half);
        Assert.Equal(TimeSpan.FromSeconds(60 + 2 + (4 * 15)), UpscaleProbe.DefaultTimeout(requests[^1]));
    }

    [Fact]
    public async Task A_timed_out_safety_probe_is_tried_again_after_a_back_off_never_failed_for_good()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.Failures["ovcpu|s4|nopin"] = UpscaleProbe.TimedOut;
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        var first = _state.Probe("ovcpu|maki-2x|s4|nopin")!;
        Assert.Equal((false, UpscaleProbe.TimedOut, 1), (first.Ok, first.Reason, first.Attempts));
        Assert.InRange(first.RetryAfter!.Value, DateTimeOffset.UtcNow.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Equal(["ort", "ovcpu|s4|pin"], _state.Calibration(UpscaleModelId.Maki2x)!.TilesPerSecond.Keys.Order());

        // While it backs off, nothing runs again.
        var count = _probe.Requests.Count;
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);
        Assert.Equal(count, _probe.Requests.Count);

        // Once it ran out the candidate is unknown again and probed again; another timeout waits four times as long.
        _state.SetProbe("ovcpu|maki-2x|s4|nopin", first with { RetryAfter = DateTimeOffset.UtcNow.AddSeconds(-1) });
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);
        var second = _state.Probe("ovcpu|maki-2x|s4|nopin")!;
        Assert.Contains(_probe.Requests.Skip(count), r => FakeProbe.KeyOf(r) == "ovcpu|s4|nopin" && r.Seconds == 0);
        Assert.Equal(2, second.Attempts);
        Assert.InRange(second.RetryAfter!.Value, DateTimeOffset.UtcNow.AddHours(3.9), DateTimeOffset.UtcNow.AddHours(4.1));
    }

    [Theory]
    [InlineData("sample")]
    [InlineData("ort")]
    public async Task Onnx_runtime_failing_its_measurement_backs_off_instead_of_running_after_every_quiet_spell(string failing)
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _probe.Failures[failing] = UpscaleProbe.TimedOut;
        _settings.Set(SettingKeys.UpscalingModels, "maki-2x");
        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        var entry = _state.Calibration(UpscaleModelId.Maki2x)!;
        Assert.Equal(("ort", 1, 0), (entry.Winner, entry.Attempts, entry.TilesPerSecond.Count));
        Assert.True(entry.RetryAfter > DateTimeOffset.UtcNow.AddMinutes(59));
        Assert.Contains(_log.Entries, e => e.Message.Contains("ONNX Runtime", StringComparison.Ordinal));

        var count = _probe.Requests.Count;
        calibration.Request(UpscaleModelId.Maki2x);
        calibration.RequestIfStale(await Options());
        await Settled(calibration);
        Assert.Equal(count, _probe.Requests.Count);
    }

    [Fact]
    public async Task An_error_before_the_child_starts_is_logged_and_the_loop_carries_on()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New(settings: new FlakySettings(_settings, failures: 3));
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.NotNull(_state.Calibration(UpscaleModelId.Maki2x));
        Assert.Single(_log.Entries, e => e.Message.Contains("could not start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_loop_that_ended_leaves_room_for_the_next_request()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);
        var first = calibration.Loop;

        _settings.Set(SettingKeys.UpscalingThreads, "2");
        calibration.Request(UpscaleModelId.Maki2x);
        await Settled(calibration);

        Assert.True(first.IsCompleted);
        Assert.Equal(2, _state.Calibration(UpscaleModelId.Maki2x)!.Threads);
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
        Assert.Equal("ort", UpscaleEngines.Winner(new Dictionary<string, double>()));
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

    [Fact]
    public async Task Setup_measures_now_with_the_tier_off_and_reports_each_candidate()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        _settings.Set(SettingKeys.UpscalingEnabled, "false");
        _probe.Scores["ovcpu|s4|pin"] = 150;
        var calibration = New();
        calibration.QuietBefore = TimeSpan.FromHours(1);
        var steps = new List<CalibrationProgress>();
        var paused = new List<bool>();

        var (entry, tiles, _) = await calibration.MeasureNowAsync(UpscaleModelId.Maki2x, await Options(), p =>
        {
            lock (steps)
            {
                steps.Add(p);
            }
        }, paused.Add, default).WaitAsync(Wait);

        Assert.Equal(("ovcpu|s4|pin", 100), (entry!.Winner, tiles));
        Assert.Empty(paused);
        Assert.Equal(100, Assert.Single(steps, s => s.PageTiles > 0).PageTiles);
        Assert.Equal(["ort", "ovcpu|s4|nopin", "ovcpu|s4|pin"],
            steps.Where(s => s.State == CalibrationProgress.Score).Select(s => s.Candidate).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(150, steps.Last(s => s.Candidate == "ovcpu|s4|pin").TilesPerSecond);
    }

    [Fact]
    public async Task A_readers_page_pauses_setups_measurement_and_it_runs_again_after()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        var paused = new List<bool>();
        var measuring = calibration.MeasureNowAsync(UpscaleModelId.Maki2x, await Options(), _ => { }, p =>
        {
            lock (paused)
            {
                paused.Add(p);
            }
        }, default);
        await held.Task.WaitAsync(Wait);
        Assert.True(calibration.HoldsBackground);

        var lease = calibration.BeginForeground();
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            lock (paused)
            {
                if (paused.Count > 0)
                {
                    break;
                }
            }

            await Task.Delay(10);
        }

        lease.Dispose();
        var (entry, _, _) = await measuring.WaitAsync(Wait);

        Assert.NotNull(entry);
        Assert.Equal([true, false], paused);
        Assert.Equal(2, _probe.Requests.Count(r => FakeProbe.KeyOf(r) == "sample"));
        Assert.False(calibration.HoldsBackground);
    }

    [Fact]
    public async Task The_background_loop_waits_while_setup_measures()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        using var stop = new CancellationTokenSource();
        var measuring = calibration.MeasureNowAsync(UpscaleModelId.Maki2x, await Options(), _ => { }, _ => { }, stop.Token);
        await held.Task.WaitAsync(Wait);

        calibration.Request(UpscaleModelId.Maki2x);
        await Task.Delay(200);
        Assert.Single(_probe.Requests);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => measuring.WaitAsync(Wait));
        await Settled(calibration);
    }

    [Fact]
    public async Task A_settings_save_while_setup_measures_ends_the_run()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var calibration = New();
        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        var measuring = calibration.MeasureNowAsync(UpscaleModelId.Maki2x, await Options(), _ => { }, _ => { }, default);
        await held.Task.WaitAsync(Wait);

        calibration.SettingsSaved(await Options(), (await Options()) with { Threads = 2 });
        var run = await measuring.WaitAsync(Wait);

        Assert.True(run.Superseded);
        Assert.Null(_state.Calibration(UpscaleModelId.Maki2x));
    }

    [Fact]
    public async Task A_cancelled_measure_keeps_the_stored_calibration_and_a_crashed_configuration_stays_out()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return;
        }

        var stored = new UpscaleCalibrationEntry(4, Model, "ovcpu|s4|nopin", new Dictionary<string, double> { ["ort"] = 100, ["ovcpu|s4|nopin"] = 130 },
            DateTimeOffset.UtcNow);
        _state.SetCalibration(UpscaleModelId.Maki2x, stored);
        _state.SetProbe("ovcpu|maki-2x|s4|pin", new UpscaleProbeEntry(false, DateTimeOffset.UtcNow, UpscaleEngineState.CrashedServer, Model: Model));
        var calibration = New();
        var held = new TaskCompletionSource();
        _probe.HoldNext = held;
        using var stop = new CancellationTokenSource();
        var measuring = calibration.MeasureNowAsync(UpscaleModelId.Maki2x, await Options(), _ => { }, _ => { }, stop.Token);
        await held.Task.WaitAsync(Wait);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => measuring.WaitAsync(Wait));
        Assert.Equal(stored.Winner, _state.Calibration(UpscaleModelId.Maki2x)!.Winner);

        var run = await calibration.MeasureNowAsync(UpscaleModelId.Maki2x, await Options(), _ => { }, _ => { }, default).WaitAsync(Wait);
        Assert.DoesNotContain(_probe.Requests, r => FakeProbe.KeyOf(r) == "ovcpu|s4|pin");
        Assert.False(run.Entry!.TilesPerSecond.ContainsKey("ovcpu|s4|pin"));
        Assert.Equal(UpscaleEngineState.CrashedServer, _state.Probe("ovcpu|maki-2x|s4|pin")!.Reason);
    }
}
