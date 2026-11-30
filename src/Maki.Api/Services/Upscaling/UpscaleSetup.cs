using System.Diagnostics;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Images.Upscaling;
using Maki.Core.Inbox;

namespace Maki.Api.Services.Upscaling;

/// <summary>What the upscaling setup chose when it last finished, stored as JSON under <see cref="SettingKeys.UpscalingSetup"/>.</summary>
/// <param name="Device">"cpu", "gpu:discrete" or "gpu:integrated".</param>
/// <param name="Engine">The CPU engine measured fastest, "openvino" or "onnxruntime"; null for a GPU or nothing measured.</param>
/// <param name="Seconds">Maki 2x's time for the sample page as measured, else null.</param>
/// <param name="Ratio">How many times as fast OpenVINO measured against ONNX Runtime, when OpenVINO won.</param>
/// <param name="OpenVinoFailed">OpenVINO failed its test, so ONNX Runtime was kept.</param>
/// <param name="Pending">Setup finished before measuring did; Maki measures in the background.</param>
/// <param name="GpuName">OpenVINO's name for the GPU setup chose.</param>
/// <param name="Gpus">The PCI addresses of the Intel GPUs sysfs listed at setup.</param>
/// <param name="Usable">Of those, the ones this process could open: setup offered them.</param>
/// <param name="Notified">GPUs an admin was told about since: never again for these.</param>
public sealed record UpscaleSetupRecord(
    DateTimeOffset At, string Device, string? Engine, double? Seconds, double? Ratio, bool OpenVinoFailed, bool Pending, string? GpuName,
    IReadOnlyList<string> Gpus, IReadOnlyList<string> Usable, IReadOnlyList<string> Notified)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A stored record, or null when there is none or it does not parse.</summary>
    public static UpscaleSetupRecord? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UpscaleSetupRecord>(json, Json) is { } record
                ? record with { Gpus = record.Gpus ?? [], Usable = record.Usable ?? [], Notified = record.Notified ?? [] }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string Serialize() => JsonSerializer.Serialize(this, Json);
}

/// <summary>One row of the measure step.</summary>
/// <param name="Id">"runtime", "test", "compare" and "time" on a GPU; "ort", "openvino" and "pinned" on a CPU with OpenVINO; "time" without.</param>
/// <param name="State">"wait", "run", "pause", "done" or "fail".</param>
/// <param name="Percent">0 to 100 while it runs, when known.</param>
/// <param name="Seconds">A page's time, for a timing row.</param>
/// <param name="Bytes">The GPU runtime's size on disk, for the runtime row.</param>
/// <param name="Detail">For the runtime row: "download" while it downloads, "installed" once downloaded, "found" for a driver already there.</param>
public sealed record UpscaleMeasureStep(string Id, string State, int? Percent = null, double? Seconds = null, long? Bytes = null, string? Detail = null);

/// <summary>What the measure step found.</summary>
/// <param name="Engine">On a CPU: "openvino" or "onnxruntime"; null on a GPU.</param>
/// <param name="Seconds">Maki 2x's time for the sample page, when measured.</param>
/// <param name="Ratio">OpenVINO against ONNX Runtime, when OpenVINO won.</param>
/// <param name="OpenVinoFailed">OpenVINO failed its test on this server.</param>
/// <param name="Pending">Setup continues before measuring finished; it finishes in the background.</param>
public sealed record UpscaleMeasureResult(
    string Device, string? Engine, double? Seconds, double? Ratio, bool OpenVinoFailed, bool Pending, string? GpuName);

/// <summary>The measure step as the wizard polls it.</summary>
/// <param name="State">"running", "paused" (a reader's page went first), "done" or "failed".</param>
/// <param name="FailedStep">The row that failed.</param>
/// <param name="Problem">Why: a GPU problem code, a runtime failure code, or "failed".</param>
public sealed record UpscaleMeasureSnapshot(
    string Device, string State, IReadOnlyList<UpscaleMeasureStep> Steps, string? FailedStep, string? Problem, UpscaleMeasureResult? Result);

/// <summary>
/// The upscaling setup wizard's server side: the stored setup record and its state, the measure step (one run at a time,
/// polled by the client), applying what setup chose, the readers' default model, and the one-time notice when an Intel
/// GPU turns up that the finished setup did not use.
/// </summary>
public sealed class UpscaleSetup : IDisposable
{
    /// <summary>Setup never ran and the tier is off: turning it on opens the wizard.</summary>
    public const string StateNone = "none";

    /// <summary>The tier is on but setup never ran: an install from before the wizard keeps its settings.</summary>
    public const string StateNotRun = "notRun";

    public const string StateDone = "done";

    /// <summary>How long the GPU checks may take before the test counts as timed out.</summary>
    internal TimeSpan GpuChecksFor { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How often the measure run looks at the runtime's install and the GPU's probes.</summary>
    internal TimeSpan Poll { get; set; } = TimeSpan.FromMilliseconds(500);

    private static readonly string[] Devices = ["cpu", "gpu:discrete", "gpu:integrated"];

    private readonly IAppSettings _settings;
    private readonly UpscaleModelCatalog _catalog;
    private readonly UpscaleModelStore _store;
    private readonly UpscaleEngines? _engines;
    private readonly OnnxPageUpscaler? _upscaler;
    private readonly InboxService? _inbox;
    private readonly Func<IReadOnlyList<IntelGpu>> _findGpus;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _record = new(1, 1);
    private CancellationTokenSource? _run;
    private UpscaleMeasureSnapshot? _measure;

    public UpscaleSetup(
        IAppSettings settings, UpscaleModelCatalog catalog, UpscaleModelStore store, UpscaleEngines engines, OnnxPageUpscaler upscaler,
        InboxService inbox, ILogger<UpscaleSetup> logger)
        : this(settings, catalog, store, engines, upscaler, inbox, null, logger)
    {
    }

    /// <param name="findGpus">The sysfs list for the GPU notice; the GPU step's own, or none without one, when null. Tests only.</param>
    internal UpscaleSetup(
        IAppSettings settings, UpscaleModelCatalog catalog, UpscaleModelStore store, UpscaleEngines? engines, OnnxPageUpscaler? upscaler,
        InboxService? inbox, Func<IReadOnlyList<IntelGpu>>? findGpus, ILogger logger)
    {
        _settings = settings;
        _catalog = catalog;
        _store = store;
        _engines = engines;
        _upscaler = upscaler;
        _inbox = inbox;
        _findGpus = findGpus ?? (() => engines?.Gpu?.FreshGpus() ?? []);
        _logger = logger;
    }

    /// <summary>The measure step's run, null when none ran since the last cancel.</summary>
    public UpscaleMeasureSnapshot? Measure
    {
        get
        {
            lock (_gate)
            {
                return _measure;
            }
        }
    }

    /// <summary>The setup record, null when setup never finished.</summary>
    public async Task<UpscaleSetupRecord?> RecordAsync(CancellationToken ct) =>
        UpscaleSetupRecord.Parse(await _settings.GetAsync(SettingKeys.UpscalingSetup, ct));

    /// <summary><see cref="StateDone"/> with a record; else <see cref="StateNotRun"/> when the tier is on, <see cref="StateNone"/> when off.</summary>
    public static string StateOf(bool enabled, UpscaleSetupRecord? record) =>
        record is not null ? StateDone : enabled ? StateNotRun : StateNone;

    /// <summary>The model setup recommends: Real-ESRGAN on a discrete GPU, Maki 2x everywhere else.</summary>
    public static UpscaleModelId Recommended(string device) =>
        device == "gpu:discrete" ? UpscaleModelId.RealEsrganAv3 : UpscaleModelId.Maki2x;

    /// <summary>
    /// The model readers get while they have not picked a method: the stored default (setup's recommendation) when it is
    /// enabled and ready, else Maki 2x when it is, else the first enabled model that is ready. Null when none is.
    /// </summary>
    public static UpscaleModelId? DefaultModel(string? stored, IReadOnlyList<UpscaleModelId> enabled, Func<UpscaleModelId, bool> ready)
    {
        var order = new List<UpscaleModelId>();
        if (UpscaleModelId.TryParse(stored, out var picked))
        {
            order.Add(picked);
        }

        order.Add(UpscaleModelId.Maki2x);
        order.AddRange(enabled);
        foreach (var id in order)
        {
            if (enabled.Contains(id) && ready(id))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary><see cref="DefaultModel(string?, IReadOnlyList{UpscaleModelId}, Func{UpscaleModelId, bool})"/> from the settings.</summary>
    public static async Task<UpscaleModelId?> DefaultModelAsync(IAppSettings settings, UpscaleModelStore store, CancellationToken ct)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        return options.Enabled ? DefaultModel(await settings.GetAsync(SettingKeys.UpscalingDefaultModel, ct), options.Models, store.IsReady) : null;
    }

    public static bool IsDevice(string? device) => device is not null && Devices.Contains(device);

    // ---- Applying ----

    /// <summary>
    /// Writes what setup chose: the tier on, the device, the CPU engine back to Automatic (setup measured it), the models
    /// and the readers' default model, and the record. Threads, JPEG XL, the cache and prepare-ahead are the admin's
    /// limits and stay as they are. A GPU notified before stays notified.
    /// </summary>
    internal static async Task<(UpscaleOptions Before, UpscaleOptions After)> ApplyAsync(
        IAppSettings settings, string device, IReadOnlyList<UpscaleModelId> models, UpscaleMeasureResult? measured,
        IReadOnlyList<IntelGpu> gpus, DateTimeOffset now, CancellationToken ct)
    {
        var before = await UpscaleOptions.LoadAsync(settings, ct);
        var previous = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup, ct));
        var result = measured is not null && measured.Device == device ? measured : null;
        var record = new UpscaleSetupRecord(
            now, device, result?.Engine, result?.Seconds, result?.Ratio, result?.OpenVinoFailed ?? false, result?.Pending ?? true,
            result?.GpuName,
            [.. gpus.Select(g => g.PciAddress)],
            [.. gpus.Where(g => !g.NoAccess).Select(g => g.PciAddress)],
            previous?.Notified ?? []);

        await settings.SetAsync(SettingKeys.UpscalingEnabled, "true", ct);
        await settings.SetAsync(SettingKeys.UpscalingDevice, device, ct);
        await settings.SetAsync(SettingKeys.UpscalingCpuEngine, UpscaleOptions.Auto, ct);
        await settings.SetAsync(SettingKeys.UpscalingModels, string.Join(',', models.Select(m => m.Value)), ct);
        await settings.SetAsync(SettingKeys.UpscalingDefaultModel, Recommended(device).Value, ct);
        await settings.SetAsync(SettingKeys.UpscalingSetup, record.Serialize(), ct);
        return (before, await UpscaleOptions.LoadAsync(settings, ct));
    }

    /// <summary><see cref="ApplyAsync(IAppSettings, string, IReadOnlyList{UpscaleModelId}, UpscaleMeasureResult?, IReadOnlyList{IntelGpu}, DateTimeOffset, CancellationToken)"/> with this run's result, then the run is let go.</summary>
    public async Task<(UpscaleOptions Before, UpscaleOptions After)> ApplyAsync(string device, IReadOnlyList<UpscaleModelId> models, CancellationToken ct)
    {
        var measured = Measure?.Result;
        await _record.WaitAsync(ct);
        try
        {
            var applied = await ApplyAsync(_settings, device, models, measured, _findGpus(), DateTimeOffset.UtcNow, ct);
            Cancel();
            return applied;
        }
        finally
        {
            _record.Release();
        }
    }

    // ---- The GPU notice ----

    /// <summary>
    /// The GPUs to tell admins about: ones this process can open now that setup did not offer (not listed, or listed but
    /// not openable then), and that nobody was told about yet.
    /// </summary>
    internal static IReadOnlyList<IntelGpu> ToNotify(UpscaleSetupRecord record, IReadOnlyList<IntelGpu> gpus) =>
        gpus.Where(g => !g.NoAccess
                && !record.Usable.Contains(g.PciAddress, StringComparer.OrdinalIgnoreCase)
                && !record.Notified.Contains(g.PciAddress, StringComparer.OrdinalIgnoreCase))
            .ToList();

    /// <summary>
    /// Once setup has finished: marks each GPU <see cref="ToNotify"/> names as notified, then raises one notice for each.
    /// The mark is saved first, so a notice is never raised twice for one GPU, even when raising fails.
    /// </summary>
    /// <returns>The GPUs raised for.</returns>
    internal static async Task<IReadOnlyList<IntelGpu>> NotifyNewGpusAsync(
        IAppSettings settings, IReadOnlyList<IntelGpu> gpus, Func<IntelGpu, Task> raise, CancellationToken ct)
    {
        if (UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup, ct)) is not { } record)
        {
            return [];
        }

        var fresh = ToNotify(record, gpus);
        if (fresh.Count == 0)
        {
            return [];
        }

        var notified = record.Notified.Concat(fresh.Select(g => g.PciAddress)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await settings.SetAsync(SettingKeys.UpscalingSetup, (record with { Notified = notified }).Serialize(), ct);
        foreach (var gpu in fresh)
        {
            await raise(gpu);
        }

        return fresh;
    }

    /// <summary>
    /// For the health check's tick: with the tier on, setup finished and the GPU usable on this build, tells admins once
    /// about each Intel GPU the finished setup did not use. Reading sysfs starts nothing.
    /// </summary>
    public async Task CheckNewGpusAsync(CancellationToken ct)
    {
        if (_engines?.Gpu is not { TurnedOff: false } || !_engines.OpenVinoUsable || UpscaleEngines.Platform != "linux"
            || !(await UpscaleOptions.LoadAsync(_settings, ct)).Enabled)
        {
            return;
        }

        await _record.WaitAsync(ct);
        try
        {
            var raised = await NotifyNewGpusAsync(_settings, _findGpus(), gpu => _inbox?.RaiseAsync(InboxEventType.UpscalingGpuFound,
                new InboxMessage("inbox.upscaling.gpuFound", Url: "/settings?tab=library&s=upscaling"), InboxAudience.Admins, ct)
                ?? Task.CompletedTask, ct);
            foreach (var gpu in raised)
            {
                _logger.LogInformation("Found an Intel GPU at {Pci} that upscaling setup did not use; admins were told", gpu.PciAddress);
            }
        }
        finally
        {
            _record.Release();
        }
    }

    // ---- Measuring ----

    /// <summary>Starts measuring <paramref name="device"/>, stopping a run already going. Returns at once; poll <see cref="Measure"/>.</summary>
    public void Start(string device)
    {
        CancellationTokenSource run;
        lock (_gate)
        {
            _run?.Cancel();
            _run?.Dispose();
            run = _run = new CancellationTokenSource();
            _measure = new UpscaleMeasureSnapshot(device, "running", Plan(device), null, null, null);
        }

        _ = Task.Run(() => RunAsync(device, run.Token));
    }

    /// <summary>
    /// The admin continues without waiting for a paused or running measurement: the result is pending, and Maki finishes
    /// measuring in the background once setup has saved. False when there is nothing to skip.
    /// </summary>
    public bool Skip()
    {
        lock (_gate)
        {
            if (_measure is not { State: "running" or "paused" } measure)
            {
                return false;
            }

            _run?.Cancel();
            var gpu = measure.Device != "cpu";
            _measure = measure with
            {
                State = "done",
                Steps = [.. measure.Steps.Select(s => s.State is "run" or "pause" ? s with { State = "wait", Percent = null } : s)],
                Result = new UpscaleMeasureResult(measure.Device, gpu ? null : UpscaleOptions.OnnxRuntimeEngine, null, null, false, true, null),
            };
            return true;
        }
    }

    /// <summary>Stops a run and forgets it, when the wizard closes.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _run?.Cancel();
            _run?.Dispose();
            _run = null;
            _measure = null;
        }
    }

    public void Dispose()
    {
        Cancel();
        _record.Dispose();
    }

    private IReadOnlyList<UpscaleMeasureStep> Plan(string device)
    {
        if (device != "cpu")
        {
            return [new("runtime", "run"), new("test", "wait"), new("compare", "wait"), new("time", "wait")];
        }

        if (_engines is not { OpenVinoUsable: true })
        {
            return [new("time", "run")];
        }

        return CpuTopology.Current.MayPin
            ? [new("ort", "run"), new("openvino", "wait"), new("pinned", "wait")]
            : [new("ort", "run"), new("openvino", "wait")];
    }

    /// <summary>Changes the run's snapshot, unless a newer run replaced it.</summary>
    private void Update(CancellationToken token, Func<UpscaleMeasureSnapshot, UpscaleMeasureSnapshot> change)
    {
        lock (_gate)
        {
            if (_run is { } run && run.Token == token && !token.IsCancellationRequested && _measure is { } measure)
            {
                _measure = change(measure);
            }
        }
    }

    private void Step(CancellationToken token, string id, Func<UpscaleMeasureStep, UpscaleMeasureStep> change) =>
        Update(token, m => m with { Steps = [.. m.Steps.Select(s => s.Id == id ? change(s) : s)] });

    private void Fail(CancellationToken token, string step, string problem) =>
        Update(token, m => m with
        {
            State = "failed",
            FailedStep = step,
            Problem = problem,
            Steps = [.. m.Steps.Select(s => s.Id == step ? s with { State = "fail", Percent = null } : s)],
        });

    private void Finish(CancellationToken token, UpscaleMeasureResult result) =>
        Update(token, m => m with { State = "done", Result = result });

    private async Task RunAsync(string device, CancellationToken ct)
    {
        try
        {
            if (!_catalog.TryGet(UpscaleModelId.Maki2x, out var info) || !_store.IsReady(UpscaleModelId.Maki2x))
            {
                Fail(ct, Plan(device)[0].Id, UpscaleProbe.Failed);
                return;
            }

            if (device != "cpu")
            {
                await GpuAsync(device, info, ct);
            }
            else if (_engines is { OpenVinoUsable: true, Calibration: not null })
            {
                await CpuAsync(info, ct);
            }
            else
            {
                var seconds = await TimeAsync(info, "cpu", ct);
                if (seconds is null)
                {
                    Fail(ct, "time", UpscaleProbe.Failed);
                    return;
                }

                Step(ct, "time", s => s with { State = "done", Seconds = seconds.Value.Seconds });
                Finish(ct, new UpscaleMeasureResult(device, UpscaleOptions.OnnxRuntimeEngine, seconds.Value.Seconds, null, false, false, null));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Upscaling setup could not measure {Device}", device);
            var running = Measure?.Steps.FirstOrDefault(s => s.State is "run" or "pause")?.Id ?? Plan(device)[0].Id;
            Fail(ct, running, UpscaleProbe.Failed);
        }
    }

    /// <summary>ONNX Runtime against OpenVINO, unpinned and pinned, measured afresh by the calibration.</summary>
    private async Task CpuAsync(UpscaleModelInfo info, CancellationToken ct)
    {
        var options = (await UpscaleOptions.LoadAsync(_settings, ct)) with { Enabled = true, Device = "cpu", CpuEngine = UpscaleOptions.Auto };
        _engines!.ClearCpu();
        var rows = Plan("cpu").Count;
        var planned = 1 + 2 * rows + (rows - 1);
        var started = 0;
        var pageTiles = 0;

        static string RowOf(string candidate) =>
            candidate == UpscaleEngines.OrtKey ? "ort" : candidate.EndsWith("|pin", StringComparison.Ordinal) ? "pinned" : "openvino";

        double? SecondsOf(double? tilesPerSecond) =>
            tilesPerSecond is > 0 && pageTiles > 0 ? Math.Round(pageTiles / tilesPerSecond.Value, 2) : null;

        var (entry, tiles) = await _engines.Calibration!.MeasureNowAsync(info.Id, options, progress =>
        {
            if (progress.PageTiles > 0)
            {
                pageTiles = progress.PageTiles;
            }

            var row = RowOf(progress.Candidate);
            switch (progress.State)
            {
                case CalibrationProgress.Run:
                    var percent = (int)Math.Round(100.0 * Math.Min(started++, planned - 1) / planned);
                    Update(ct, m => m with
                    {
                        State = "running",
                        Steps = [.. m.Steps.Select(s => s.Id == row ? s with { State = "run", Percent = percent }
                            : s.State == "run" ? s with { State = s.Seconds is null ? "wait" : "done", Percent = null } : s)],
                    });
                    break;
                case CalibrationProgress.Score:
                    Step(ct, row, s => s with { State = "done", Seconds = SecondsOf(progress.TilesPerSecond), Percent = null });
                    break;
                case CalibrationProgress.Fail:
                    Step(ct, row, s => s with { State = "fail", Percent = null, Seconds = null });
                    break;
            }
        }, paused => Update(ct, m => m with
        {
            State = paused ? "paused" : "running",
            Steps = [.. m.Steps.Select(s => paused && s.State == "run" ? s with { State = "pause" }
                : !paused && s.State == "pause" ? s with { State = "run" } : s)],
        }), ct);

        pageTiles = tiles > 0 ? tiles : pageTiles;
        if (entry is null || entry.RetryAfter is not null)
        {
            Fail(ct, "ort", UpscaleProbe.Failed);
            return;
        }

        var scores = entry.TilesPerSecond;
        var ort = scores.GetValueOrDefault(UpscaleEngines.OrtKey);
        var openVino = scores.Where(s => s.Key != UpscaleEngines.OrtKey).ToList();
        var won = entry.Winner != UpscaleEngines.OrtKey && scores.ContainsKey(entry.Winner);
        Update(ct, m => m with
        {
            Steps = [.. m.Steps.Select(s =>
            {
                if (s.Id == "ort")
                {
                    return s with { State = "done", Percent = null, Seconds = SecondsOf(ort > 0 ? ort : null) ?? s.Seconds };
                }

                var key = openVino.FirstOrDefault(o => RowOf(o.Key) == s.Id);
                return key.Key is null
                    ? s with { State = "fail", Percent = null, Seconds = null }
                    : s with { State = "done", Percent = null, Seconds = SecondsOf(key.Value) };
            })],
        });

        var final = Measure?.Steps ?? [];
        var winnerRow = won ? RowOf(entry.Winner) : "ort";
        var seconds = final.FirstOrDefault(s => s.Id == winnerRow)?.Seconds;
        Finish(ct, new UpscaleMeasureResult("cpu", won ? UpscaleOptions.OpenVinoEngine : UpscaleOptions.OnnxRuntimeEngine, seconds,
            won && ort > 0 ? Math.Round(scores[entry.Winner] / ort, 1) : null, openVino.Count == 0, false, null));
    }

    /// <summary>Intel's runtime, the device and engine probes, the sample page's shape, then a timed page, all on the GPU.</summary>
    private async Task GpuAsync(string device, UpscaleModelInfo info, CancellationToken ct)
    {
        var gpu = _engines?.Gpu;
        if (gpu is null || _engines is not { OpenVinoUsable: true })
        {
            Fail(ct, "test", UpscaleProbe.Failed);
            return;
        }

        var options = (await UpscaleOptions.LoadAsync(_settings, ct)) with { Enabled = true, Device = device };
        var page = new GpuPage(options, UpscaleSamplePage.Width, UpscaleSamplePage.Height);
        var gpus = gpu.FreshGpus();

        // The admin asked for this run, so a failure stored earlier and its back-off do not stand in for it.
        gpu.ForgetFailures(device);
        var stage = gpu.SetupStage(info, page);
        if (stage.Problem is not null && stage.Step == GpuSetupStage.Devices && gpu.FreshRuntime() is null)
        {
            Fail(ct, "test", stage.Problem);
            return;
        }

        if (!await RuntimeAsync(gpu, options, gpus, ct))
        {
            return;
        }

        Step(ct, "test", s => s with { State = "run" });
        var clock = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            gpu.Choose(info, options.Threads, page, schedule: true);
            stage = gpu.SetupStage(info, page);
            var row = stage.Step == GpuSetupStage.Verify ? "compare" : "test";
            if (stage.Problem is not null)
            {
                if (row == "compare")
                {
                    Step(ct, "test", s => s with { State = "done" });
                }

                Fail(ct, row, stage.Problem);
                return;
            }

            if (stage.Step == GpuSetupStage.Ready)
            {
                break;
            }

            if (row == "compare")
            {
                Update(ct, m => m with
                {
                    Steps = [.. m.Steps.Select(s => s.Id == "test" ? s with { State = "done" } : s.Id == "compare" ? s with { State = "run" } : s)],
                });
            }

            if (clock.Elapsed > GpuChecksFor)
            {
                Fail(ct, row, UpscaleProbe.TimedOut);
                return;
            }

            try
            {
                await gpu.Probing.WaitAsync(Poll, ct);
            }
            catch (TimeoutException)
            {
            }

            await Task.Delay(Poll, ct);
        }

        Update(ct, m => m with
        {
            Steps = [.. m.Steps.Select(s => s.Id is "test" or "compare" ? s with { State = "done" } : s.Id == "time" ? s with { State = "run" } : s)],
        });
        var timed = await TimeAsync(info, device, ct);
        if (timed is not { Gpu: true } onGpu)
        {
            Fail(ct, "time", UpscaleProbe.Failed);
            return;
        }

        Step(ct, "time", s => s with { State = "done", Seconds = onGpu.Seconds });
        Finish(ct, new UpscaleMeasureResult(device, null, onGpu.Seconds, null, false, false, stage.DeviceName));
    }

    /// <summary>The runtime row: a driver or runtime already there, or Intel's runtime downloaded now.</summary>
    private async Task<bool> RuntimeAsync(UpscaleGpu gpu, UpscaleOptions options, IReadOnlyList<IntelGpu> gpus, CancellationToken ct)
    {
        var runtime = gpu.Runtime;
        if (gpu.FreshRuntime() is { } found)
        {
            var bytes = runtime.Snapshot().Bytes;
            Step(ct, "runtime", s => s with
            {
                State = "done",
                Detail = found.Source == GpuRuntime.SourceDownload ? "installed" : "found",
                Bytes = bytes,
            });
            return true;
        }

        Step(ct, "runtime", s => s with { State = "run", Detail = "download", Percent = 0 });
        if (!runtime.RequestInstall(options, gpus) && runtime.Snapshot().State != "installing")
        {
            _ = runtime.TryAgain();
        }

        var idle = 0;
        while (true)
        {
            await Task.Delay(Poll, ct);
            var snapshot = runtime.Snapshot();
            switch (snapshot.State)
            {
                case "installing":
                    idle = 0;
                    Step(ct, "runtime", s => s with { Percent = snapshot.Percent ?? 0 });
                    continue;
                case "installed":
                    gpu.FreshRuntime();
                    Step(ct, "runtime", s => s with { State = "done", Percent = null, Detail = "installed", Bytes = snapshot.Bytes });
                    return true;
                case "failed":
                    Fail(ct, "runtime", snapshot.Problem ?? GpuRuntime.DownloadFailed);
                    return false;
                default:
                    // Nothing started the install: a run that never began counts as a failed download.
                    if (++idle > 20)
                    {
                        Fail(ct, "runtime", GpuRuntime.DownloadFailed);
                        return false;
                    }

                    continue;
            }
        }
    }

    /// <summary>Times the sample page with Maki 2x under <paramref name="device"/>, loaded and compiled first as the speed test does.</summary>
    private async Task<(double Seconds, bool Gpu)?> TimeAsync(UpscaleModelInfo info, string device, CancellationToken ct)
    {
        if (_upscaler is null)
        {
            return null;
        }

        await _upscaler.PrepareAsync(info.Id, UpscaleSamplePage.Width, UpscaleSamplePage.Height, ct, device);
        var sample = UpscaleSamplePage.Create();
        var gpu = false;
        var run = new UpscaleRun { Device = device, Started = s => gpu = s.Gpu };
        var watch = Stopwatch.StartNew();
        var result = await _upscaler.UpscaleAsync(sample, info.Id, run, ct);
        watch.Stop();
        return result.Outcome == UpscaleOutcome.Ready ? (Math.Round(watch.Elapsed.TotalSeconds, 2), gpu) : null;
    }
}
