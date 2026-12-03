using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Configuration;
using Maki.Core.Entities;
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
/// <param name="Offered">The PCI addresses of the GPUs the device step offered, as the wizard showed them.</param>
/// <param name="Notified">GPUs an admin was told about since: never again for these.</param>
public sealed record UpscaleSetupRecord(
    DateTimeOffset At, string Device, string? Engine, double? Seconds, double? Ratio, bool OpenVinoFailed, bool Pending, string? GpuName,
    IReadOnlyList<string> Offered, IReadOnlyList<string> Notified)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Earliest = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A stored record, or null when there is none, it does not parse, or its device or time is not one setup writes.</summary>
    public static UpscaleSetupRecord? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UpscaleSetupRecord>(json, Json) is { } record
                && UpscaleSetup.IsDevice(record.Device)
                && record.At >= Earliest && record.At <= DateTimeOffset.UtcNow.AddDays(1)
                ? record with { Offered = record.Offered ?? [], Notified = record.Notified ?? [] }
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
/// <param name="Id">"runtime", "test", "compare" and "time" on a GPU; "ort", "openvino" and "pinned" on a CPU with OpenVINO
/// ("openvino" and "time" when <c>MAKI_UPSCALE_ENGINE=openvino</c> forces it); "time" without.</param>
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
/// <param name="Id">The run's id, chosen by the wizard that started it.</param>
/// <param name="State">"running", "paused" (a reader's page went first), "done" or "failed".</param>
/// <param name="FailedStep">The row that failed.</param>
/// <param name="Problem">Why: a GPU problem code, a runtime failure code, "timedOut", "superseded" or "failed".</param>
public sealed record UpscaleMeasureSnapshot(
    string Id, string Device, string State, IReadOnlyList<UpscaleMeasureStep> Steps, string? FailedStep, string? Problem,
    UpscaleMeasureResult? Result);

/// <summary>
/// The upscaling setup wizard's server side: the stored setup record and its state, the measure step (one run at a time,
/// polled by the client and cancelled when nobody polls it), applying what setup chose, the readers' default model, and
/// the one-time notice when an Intel GPU turns up that the finished setup did not offer.
/// </summary>
public sealed partial class UpscaleSetup : IDisposable
{
    /// <summary>Setup never ran and the tier is off: turning it on opens the wizard.</summary>
    public const string StateNone = "none";

    /// <summary>The tier is on but setup never ran: an install from before the wizard keeps its settings.</summary>
    public const string StateNotRun = "notRun";

    public const string StateDone = "done";

    /// <summary>A settings save landed while the CPU was measured, so the run ended.</summary>
    public const string Superseded = "superseded";

    /// <summary>How long a run lives without the wizard polling it.</summary>
    internal TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a CPU measurement may take in all, pauses for readers included.</summary>
    internal TimeSpan CpuDeadline { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long a GPU setup may take in all, the runtime's download included.</summary>
    internal TimeSpan GpuDeadline { get; set; } = TimeSpan.FromMinutes(40);

    /// <summary>How often the measure run looks at the runtime's install, a probing device and the lease.</summary>
    internal TimeSpan Poll { get; set; } = TimeSpan.FromMilliseconds(500);

    private static readonly string[] Devices = ["cpu", "gpu:discrete", "gpu:integrated"];
    private const int MaxForgotten = 32;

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
    private readonly Queue<string> _cancelled = new();
    private Run? _run;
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

    /// <summary><see cref="StateDone"/> with a record; else <see cref="StateNotRun"/> when the tier is on, <see cref="StateNone"/> when off.</summary>
    public static string StateOf(bool enabled, UpscaleSetupRecord? record) =>
        record is not null ? StateDone : enabled ? StateNotRun : StateNone;

    /// <summary>The model setup recommends: Real-ESRGAN on a discrete GPU, Maki 2x everywhere else.</summary>
    public static UpscaleModelId Recommended(string device) =>
        device == "gpu:discrete" ? UpscaleModelId.RealEsrganAv3 : UpscaleModelId.Maki2x;

    public static bool IsDevice(string? device) => device is not null && Devices.Contains(device);

    // ---- The readers' default model ----

    /// <summary>
    /// The model readers get while they have not picked a method. Setup's recommendation counts only once setup finished
    /// with a result, while that model is enabled and ready, and, for any model but Maki 2x, while it runs on the GPU now:
    /// a reader is never left on a slow model. Otherwise Maki 2x when it is enabled and ready, else none, so a server whose
    /// Maki 2x is off shows readers the browser fallback, as before setup existed.
    /// </summary>
    public static UpscaleModelId? DefaultModel(
        UpscaleSetupRecord? record, string? stored, IReadOnlyList<UpscaleModelId> enabled, Func<UpscaleModelId, bool> ready,
        Func<UpscaleModelId, bool> onGpu)
    {
        if (record is { Pending: false } && UpscaleModelId.TryParse(stored, out var picked) && enabled.Contains(picked) && ready(picked)
            && (picked == UpscaleModelId.Maki2x || onGpu(picked)))
        {
            return picked;
        }

        return enabled.Contains(UpscaleModelId.Maki2x) && ready(UpscaleModelId.Maki2x) ? UpscaleModelId.Maki2x : null;
    }

    /// <summary><see cref="DefaultModel(UpscaleSetupRecord?, string?, IReadOnlyList{UpscaleModelId}, Func{UpscaleModelId, bool}, Func{UpscaleModelId, bool})"/> from the settings; null while the tier is off.</summary>
    public static async Task<UpscaleModelId?> DefaultModelAsync(
        IAppSettings settings, UpscaleModelStore store, UpscaleModelCatalog? catalog, UpscaleEngines? engines, CancellationToken ct)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled)
        {
            return null;
        }

        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup, ct));
        return DefaultModel(record, await settings.GetAsync(SettingKeys.UpscalingDefaultModel, ct), options.Models, store.IsReady,
            id => engines is not null && catalog is not null && catalog.TryGet(id, out var info) && engines.RunsOnGpu(info, options));
    }

    public Task<UpscaleModelId?> DefaultModelAsync(CancellationToken ct) => DefaultModelAsync(_settings, _store, _catalog, _engines, ct);

    // ---- Applying ----

    /// <summary>
    /// Writes what setup chose in one go: the device, the CPU engine back to Automatic (setup measured it), the models,
    /// the readers' default model, the record and, last, the tier on. Threads, JPEG XL, the cache and prepare-ahead are
    /// the admin's limits and stay as they are. A GPU notified before stays notified. The caller holds
    /// <see cref="UpscaleOptions.WriteGate"/>.
    /// </summary>
    /// <param name="offered">The PCI addresses of the GPUs the wizard's device step offered.</param>
    internal static async Task<(UpscaleOptions Before, UpscaleOptions After)> ApplyAsync(
        IAppSettings settings, string device, IReadOnlyList<UpscaleModelId> models, UpscaleMeasureResult? measured,
        IReadOnlyList<string> offered, DateTimeOffset now, CancellationToken ct)
    {
        var before = await UpscaleOptions.LoadAsync(settings, ct);
        var previous = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup, ct));
        var result = measured is not null && measured.Device == device ? measured : null;
        var record = new UpscaleSetupRecord(
            now, device, result?.Engine, result?.Seconds, result?.Ratio, result?.OpenVinoFailed ?? false, result?.Pending ?? true,
            result?.GpuName, [.. offered.Distinct(StringComparer.OrdinalIgnoreCase)], previous?.Notified ?? []);

        await settings.SetManyAsync(
        [
            new(SettingKeys.UpscalingDevice, device),
            new(SettingKeys.UpscalingCpuEngine, UpscaleOptions.Auto),
            new(SettingKeys.UpscalingModels, string.Join(',', models.Select(m => m.Value))),
            new(SettingKeys.UpscalingDefaultModel, Recommended(device).Value),
            new(SettingKeys.UpscalingSetup, record.Serialize()),
            new(SettingKeys.UpscalingEnabled, "true"),
        ], ct);
        return (before, await UpscaleOptions.LoadAsync(settings, ct));
    }

    /// <summary>
    /// A CPU setup continued before measuring finished, settled by the background calibration of Maki 2x that ran after
    /// it: the engine it picked, OpenVINO's lead when OpenVINO won. Null when there is nothing to settle: no pending CPU
    /// record, a record saved after <paramref name="measuringFrom"/> (a newer setup, which measures on its own), or a
    /// calibration that could not measure ONNX Runtime.
    /// </summary>
    internal static UpscaleSetupRecord? Settled(UpscaleSetupRecord? record, UpscaleCalibrationEntry? entry, DateTimeOffset measuringFrom)
    {
        if (record is not { Pending: true, Device: "cpu" } || record.At > measuringFrom || entry is not { RetryAfter: null })
        {
            return null;
        }

        var scores = entry.TilesPerSecond;
        var ort = scores.GetValueOrDefault(UpscaleEngines.OrtKey);
        var won = entry.Winner != UpscaleEngines.OrtKey && scores.ContainsKey(entry.Winner);
        return record with
        {
            Pending = false,
            Engine = won ? UpscaleOptions.OpenVinoEngine : UpscaleOptions.OnnxRuntimeEngine,
            Ratio = won && ort > 0 ? Math.Round(scores[entry.Winner] / ort, 1) : null,
            OpenVinoFailed = !scores.Keys.Any(k => k != UpscaleEngines.OrtKey),
        };
    }

    /// <summary><see cref="Settled"/> on the stored record, saved under <see cref="UpscaleOptions.WriteGate"/> so a setup applied meanwhile is never overwritten.</summary>
    internal static async Task SettlePendingAsync(
        IAppSettings settings, UpscaleCalibrationEntry? entry, DateTimeOffset measuringFrom, CancellationToken ct)
    {
        await UpscaleOptions.WriteGate.WaitAsync(ct);
        try
        {
            if (Settled(UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup, ct)), entry, measuringFrom) is { } settled)
            {
                await settings.SetAsync(SettingKeys.UpscalingSetup, settled.Serialize(), ct);
            }
        }
        finally
        {
            UpscaleOptions.WriteGate.Release();
        }
    }

    /// <summary>A PCI address as sysfs writes it, such as <c>0000:03:00.0</c>.</summary>
    [GeneratedRegex(@"^[0-9a-fA-F]{4}:[0-9a-fA-F]{2}:[0-9a-fA-F]{2}\.[0-7]$")]
    internal static partial Regex PciAddress();

    /// <summary>
    /// <see cref="ApplyAsync(IAppSettings, string, IReadOnlyList{UpscaleModelId}, UpscaleMeasureResult?, IReadOnlyList{string}, DateTimeOffset, CancellationToken)"/>
    /// with the result of run <paramref name="runId"/>, then the run is let go.
    /// </summary>
    public async Task<(UpscaleOptions Before, UpscaleOptions After)> ApplyAsync(
        string device, IReadOnlyList<UpscaleModelId> models, IReadOnlyList<string> offered, string? runId, CancellationToken ct)
    {
        var measure = Measure;
        var measured = measure is not null && (runId is null || measure.Id == runId) ? measure.Result : null;
        await _record.WaitAsync(ct);
        try
        {
            var applied = await ApplyAsync(_settings, device, models, measured, offered, DateTimeOffset.UtcNow, ct);
            Cancel(null);
            return applied;
        }
        finally
        {
            _record.Release();
        }
    }

    // ---- The GPU notice ----

    /// <summary>
    /// The GPUs to tell admins about: ones this process can open now that setup's device step did not offer, and that
    /// nobody was told about yet.
    /// </summary>
    internal static IReadOnlyList<IntelGpu> ToNotify(UpscaleSetupRecord record, IReadOnlyList<IntelGpu> gpus) =>
        gpus.Where(g => !g.NoAccess
                && !record.Offered.Contains(g.PciAddress, StringComparer.OrdinalIgnoreCase)
                && !record.Notified.Contains(g.PciAddress, StringComparer.OrdinalIgnoreCase))
            .ToList();

    /// <summary>
    /// Once setup has finished: raises one notice for each GPU <see cref="ToNotify"/> names. <paramref name="raise"/> gets
    /// the record with that GPU marked notified and must save it together with the notice, so a notice is neither lost
    /// (marked but never written) nor raised twice (written but not marked).
    /// </summary>
    /// <returns>The GPUs raised for.</returns>
    internal static async Task<IReadOnlyList<IntelGpu>> NotifyNewGpusAsync(
        IAppSettings settings, IReadOnlyList<IntelGpu> gpus, Func<IntelGpu, string, Task> raise, CancellationToken ct)
    {
        if (UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup, ct)) is not { } record)
        {
            return [];
        }

        var raised = new List<IntelGpu>();
        foreach (var gpu in ToNotify(record, gpus))
        {
            record = record with { Notified = [.. record.Notified, gpu.PciAddress] };
            await raise(gpu, record.Serialize());
            raised.Add(gpu);
        }

        return raised;
    }

    /// <summary>
    /// For the health check's tick: with the tier on, setup finished and the GPU usable on this build, tells admins once
    /// about each Intel GPU the finished setup did not offer. Reading sysfs starts nothing (and finds none off Linux).
    /// </summary>
    public async Task CheckNewGpusAsync(CancellationToken ct)
    {
        if (_engines?.Gpu is not { TurnedOff: false } || !_engines.OpenVinoUsable
            || !(await UpscaleOptions.LoadAsync(_settings, ct)).Enabled || _inbox is null)
        {
            return;
        }

        await _record.WaitAsync(ct);
        try
        {
            var raised = await NotifyNewGpusAsync(_settings, _findGpus(), async (gpu, record) =>
            {
                var message = new InboxMessage("inbox.upscaling.gpuFound",
                    InboxMessage.Args(new { kind = gpu.Integrated ? "integrated" : "discrete", pci = gpu.PciAddress }),
                    Url: "/settings?tab=library&s=upscaling");
                await _inbox.RaiseAlongsideAsync(InboxEventType.UpscalingGpuFound, message, InboxAudience.Admins, db =>
                {
                    if (db.AppConfig.Find(SettingKeys.UpscalingSetup) is { } row)
                    {
                        row.Value = record;
                    }
                    else
                    {
                        db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.UpscalingSetup, Value = record });
                    }
                }, ct);
                (_settings as SettingsService)?.Invalidate();
            }, ct);
            foreach (var gpu in raised)
            {
                _logger.LogInformation("Found an Intel GPU at {Pci} that upscaling setup did not offer; admins were told", gpu.PciAddress);
            }
        }
        finally
        {
            _record.Release();
        }
    }

    // ---- Measuring ----

    private sealed class Run(string id, string device)
    {
        public string Id { get; } = id;
        public string Device { get; } = device;
        public CancellationTokenSource Cancel { get; } = new();
        public long LastSeen = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Starts run <paramref name="id"/> on <paramref name="device"/>, stopping a run already going. Returns at once; poll
    /// <see cref="Measure"/>. False when the wizard already cancelled that id, as a close that overtook its start.
    /// </summary>
    public bool Start(string device, string id)
    {
        Run run;
        CancellationToken token;
        lock (_gate)
        {
            if (_cancelled.Contains(id))
            {
                return false;
            }

            StopUnlocked();
            run = _run = new Run(id, device);
            token = run.Cancel.Token;
            _measure = new UpscaleMeasureSnapshot(id, device, "running", Plan(device), null, null, null);
        }

        _ = Task.Run(() => RunAsync(run, token));
        _ = Task.Run(() => WatchLeaseAsync(run, token));
        return true;
    }

    /// <summary>The wizard is still looking at the run: <see cref="Lease"/> starts again.</summary>
    public void Touch()
    {
        lock (_gate)
        {
            if (_run is { } run)
            {
                run.LastSeen = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// The admin continues without waiting: a running or paused measurement, or a CPU one that failed. Paused or running,
    /// the result is pending and Maki finishes measuring in the background once setup has saved; after a CPU failure the
    /// result is ONNX Runtime. False when there is nothing to skip.
    /// </summary>
    public bool Skip(string? id)
    {
        lock (_gate)
        {
            if (_measure is not { } measure || (id is not null && measure.Id != id))
            {
                return false;
            }

            var cpu = measure.Device == "cpu";
            var failedCpu = cpu && measure.State == "failed";
            if (measure.State is not ("running" or "paused") && !failedCpu)
            {
                return false;
            }

            _run?.Cancel.Cancel();
            _measure = measure with
            {
                State = "done",
                FailedStep = null,
                Problem = null,
                Steps = [.. measure.Steps.Select(s => s.State is "run" or "pause" ? s with { State = "wait", Percent = null } : s)],
                Result = new UpscaleMeasureResult(measure.Device, cpu ? UpscaleOptions.OnnxRuntimeEngine : null, null, null, false,
                    Pending: !failedCpu, null),
            };
            return true;
        }
    }

    /// <summary>
    /// Stops run <paramref name="id"/> (any run when null) and forgets it. An id that is not running yet is remembered, so
    /// its start, if it arrives after, is refused.
    /// </summary>
    public void Cancel(string? id)
    {
        lock (_gate)
        {
            if (id is null || _run?.Id == id || _measure?.Id == id)
            {
                StopUnlocked();
                _measure = null;
            }

            if (id is not null && !_cancelled.Contains(id))
            {
                _cancelled.Enqueue(id);
                while (_cancelled.Count > MaxForgotten)
                {
                    _cancelled.Dequeue();
                }
            }
        }
    }

    public void Dispose()
    {
        Cancel(null);
        _record.Dispose();
    }

    private void StopUnlocked()
    {
        if (_run is { } run)
        {
            run.Cancel.Cancel();
            run.Cancel.Dispose();
            _run = null;
        }
    }

    private async Task WatchLeaseAsync(Run run, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(Poll, ct);
                bool expired;
                lock (_gate)
                {
                    expired = _run == run && Stopwatch.GetElapsedTime(run.LastSeen) > Lease;
                }

                if (expired)
                {
                    _logger.LogDebug("Upscaling setup's measurement {Id} stopped: the wizard stopped asking for it", run.Id);
                    Cancel(run.Id);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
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

        if (_engines.Forced == UpscaleOptions.OpenVinoEngine)
        {
            return [new("openvino", "run"), new("time", "wait")];
        }

        return _engines.MayPin
            ? [new("ort", "run"), new("openvino", "wait"), new("pinned", "wait")]
            : [new("ort", "run"), new("openvino", "wait")];
    }

    /// <summary>Changes the run's snapshot, unless the run was stopped or replaced.</summary>
    private void Update(Run run, Func<UpscaleMeasureSnapshot, UpscaleMeasureSnapshot> change)
    {
        lock (_gate)
        {
            if (_run == run && !run.Cancel.IsCancellationRequested && _measure is { } measure && measure.Id == run.Id)
            {
                _measure = change(measure);
            }
        }
    }

    private void Step(Run run, string id, Func<UpscaleMeasureStep, UpscaleMeasureStep> change) =>
        Update(run, m => m with { Steps = [.. m.Steps.Select(s => s.Id == id ? change(s) : s)] });

    private void Fail(Run run, string step, string problem) =>
        Update(run, m => m with
        {
            State = "failed",
            FailedStep = step,
            Problem = problem,
            Steps = [.. m.Steps.Select(s => s.Id == step ? s with { State = "fail", Percent = null } : s)],
        });

    private void Finish(Run run, UpscaleMeasureResult result) =>
        Update(run, m => m with { State = "done", Result = result });

    private string RunningStep(Run run) =>
        Measure is { } m && m.Id == run.Id ? m.Steps.FirstOrDefault(s => s.State is "run" or "pause")?.Id ?? m.Steps[0].Id : "time";

    private async Task RunAsync(Run run, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(run.Device == "cpu" ? CpuDeadline : GpuDeadline);
        var ct = deadline.Token;
        try
        {
            if (!_catalog.TryGet(UpscaleModelId.Maki2x, out var info) || !_store.IsReady(UpscaleModelId.Maki2x))
            {
                Fail(run, Plan(run.Device)[0].Id, UpscaleProbe.Failed);
                return;
            }

            if (run.Device != "cpu")
            {
                await GpuAsync(run, info, ct);
            }
            else if (_engines is { OpenVinoUsable: true, Calibration: not null })
            {
                await CpuAsync(run, info, ct);
            }
            else
            {
                var timed = await TimeAsync(info, "cpu", ct);
                if (timed is null)
                {
                    Fail(run, "time", UpscaleProbe.Failed);
                    return;
                }

                Step(run, "time", s => s with { State = "done", Seconds = timed.Value.Seconds });
                Finish(run, new UpscaleMeasureResult("cpu", UpscaleOptions.OnnxRuntimeEngine, timed.Value.Seconds, null, false, false, null));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _logger.LogInformation("Upscaling setup's measurement of {Device} took too long and stopped", run.Device);
            Fail(run, RunningStep(run), UpscaleProbe.TimedOut);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Upscaling setup could not measure {Device}", run.Device);
            Fail(run, RunningStep(run), UpscaleProbe.Failed);
        }
    }

    /// <summary>
    /// ONNX Runtime against OpenVINO, unpinned and pinned, measured afresh by the calibration, which keeps what it stored
    /// before until the new measurement lands. With <c>MAKI_UPSCALE_ENGINE=openvino</c> OpenVINO's probes run, then a page
    /// is timed on whatever engine the forced setting gives.
    /// </summary>
    private async Task CpuAsync(Run run, UpscaleModelInfo info, CancellationToken ct)
    {
        var options = (await UpscaleOptions.LoadAsync(_settings, ct)) with { Enabled = true, Device = "cpu", CpuEngine = UpscaleOptions.Auto };
        var forced = _engines!.Forced == UpscaleOptions.OpenVinoEngine;
        var rows = Plan("cpu").Count;
        var planned = forced ? 4 : 1 + 2 * rows + (rows - 1);
        var started = 0;
        var pageTiles = 0;

        string? RowOf(string candidate) =>
            forced ? candidate == UpscaleEngines.OrtKey ? null : "openvino"
            : candidate == UpscaleEngines.OrtKey ? "ort" : candidate.EndsWith("|pin", StringComparison.Ordinal) ? "pinned" : "openvino";

        double? SecondsOf(double? tilesPerSecond) =>
            tilesPerSecond is > 0 && pageTiles > 0 ? Math.Round(pageTiles / tilesPerSecond.Value, 2) : null;

        var measured = await _engines.Calibration!.MeasureNowAsync(info.Id, options, progress =>
        {
            if (progress.PageTiles > 0)
            {
                pageTiles = progress.PageTiles;
            }

            if (RowOf(progress.Candidate) is not { } row)
            {
                return;
            }

            switch (progress.State)
            {
                case CalibrationProgress.Run:
                    var percent = (int)Math.Round(100.0 * Math.Min(started++, planned - 1) / planned);
                    Update(run, m => m with
                    {
                        State = "running",
                        Steps = [.. m.Steps.Select(s => s.Id == row ? s with { State = "run", Percent = percent }
                            : s.State == "run" ? s with { State = s.Seconds is null ? "wait" : "done", Percent = null } : s)],
                    });
                    break;
                case CalibrationProgress.Score when !forced:
                    Step(run, row, s => s with { State = "done", Seconds = SecondsOf(progress.TilesPerSecond), Percent = null });
                    break;
                case CalibrationProgress.Fail:
                    Step(run, row, s => s with { State = "fail", Percent = null, Seconds = null });
                    break;
            }
        }, paused => Update(run, m => m with
        {
            State = paused ? "paused" : "running",
            Steps = [.. m.Steps.Select(s => paused && s.State == "run" ? s with { State = "pause" }
                : !paused && s.State == "pause" ? s with { State = "run" } : s)],
        }), ct);

        if (measured.Superseded)
        {
            Fail(run, RunningStep(run), Superseded);
            return;
        }

        if (forced)
        {
            Step(run, "openvino", s => s.State == "fail" ? s : s with { State = "done", Percent = null });
            Step(run, "time", s => s with { State = "run" });
            var timed = await TimeAsync(info, "cpu", ct);
            if (timed is null)
            {
                Fail(run, "time", UpscaleProbe.Failed);
                return;
            }

            var onOpenVino = timed.Value.Engine == nameof(UpscaleEngineKind.OpenVinoCpu);
            if (!onOpenVino)
            {
                Step(run, "openvino", s => s with { State = "fail" });
            }

            Step(run, "time", s => s with { State = "done", Seconds = timed.Value.Seconds });
            Finish(run, new UpscaleMeasureResult("cpu", onOpenVino ? UpscaleOptions.OpenVinoEngine : UpscaleOptions.OnnxRuntimeEngine,
                timed.Value.Seconds, null, !onOpenVino, false, null));
            return;
        }

        pageTiles = measured.PageTiles > 0 ? measured.PageTiles : pageTiles;
        if (measured.Entry is not { RetryAfter: null } entry)
        {
            Fail(run, "ort", UpscaleProbe.Failed);
            return;
        }

        var scores = entry.TilesPerSecond;
        var ort = scores.GetValueOrDefault(UpscaleEngines.OrtKey);
        var openVino = scores.Where(s => s.Key != UpscaleEngines.OrtKey).ToList();
        var won = entry.Winner != UpscaleEngines.OrtKey && scores.ContainsKey(entry.Winner);
        Update(run, m => m with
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
        Finish(run, new UpscaleMeasureResult("cpu", won ? UpscaleOptions.OpenVinoEngine : UpscaleOptions.OnnxRuntimeEngine, seconds,
            won && ort > 0 ? Math.Round(scores[entry.Winner] / ort, 1) : null, openVino.Count == 0, false, null));
    }

    /// <summary>
    /// Intel's runtime, then setup's own device, engine and shape probes on the run's token, then a timed page on the GPU,
    /// taken once no probe holds the device and tried again once if it still landed on the CPU.
    /// </summary>
    private async Task GpuAsync(Run run, UpscaleModelInfo info, CancellationToken ct)
    {
        var gpu = _engines?.Gpu;
        if (gpu is null || _engines is not { OpenVinoUsable: true })
        {
            Fail(run, "test", UpscaleProbe.Failed);
            return;
        }

        var options = (await UpscaleOptions.LoadAsync(_settings, ct)) with { Enabled = true, Device = run.Device };
        var page = new GpuPage(options, UpscaleSamplePage.Width, UpscaleSamplePage.Height);
        var gpus = gpu.FreshGpus();
        var early = gpu.SetupStage(info, page);
        if (early is { Problem: not null, Step: GpuSetupStage.Devices } && gpu.FreshRuntime() is null)
        {
            Fail(run, "test", early.Problem);
            return;
        }

        if (!await RuntimeAsync(run, gpu, options, gpus, ct))
        {
            return;
        }

        var stage = await gpu.SetupProbeAsync(info, options.Threads, page, step =>
        {
            if (step == GpuSetupStage.Verify)
            {
                Update(run, m => m with
                {
                    Steps = [.. m.Steps.Select(s => s.Id == "test" ? s with { State = "done" } : s.Id == "compare" ? s with { State = "run" } : s)],
                });
            }
            else
            {
                Step(run, "test", s => s with { State = "run" });
            }
        }, ct);

        if (stage.Step == GpuSetupStage.Runtime)
        {
            Fail(run, "runtime", GpuRuntime.DownloadFailed);
            return;
        }

        if (stage.Problem is not null)
        {
            Fail(run, stage.Step == GpuSetupStage.Verify ? "compare" : "test", stage.Problem);
            return;
        }

        Update(run, m => m with
        {
            Steps = [.. m.Steps.Select(s => s.Id is "test" or "compare" ? s with { State = "done" } : s.Id == "time" ? s with { State = "run" } : s)],
        });

        (double Seconds, string Engine)? timed = null;
        for (var attempt = 0; attempt < 2 && timed?.Engine != nameof(UpscaleEngineKind.OpenVinoGpu); attempt++)
        {
            await WhileProbingAsync(gpu, stage.DeviceKey, ct);
            timed = await TimeAsync(info, run.Device, ct);
        }

        if (timed is not { Engine: nameof(UpscaleEngineKind.OpenVinoGpu) } onGpu)
        {
            Fail(run, "time", UpscaleProbe.Failed);
            return;
        }

        Step(run, "time", s => s with { State = "done", Seconds = onGpu.Seconds });
        Finish(run, new UpscaleMeasureResult(run.Device, null, onGpu.Seconds, null, false, false, stage.DeviceName));
    }

    /// <summary>Waits, a minute at most, while a background probe holds the device, which would send the timed page to the CPU.</summary>
    private async Task WhileProbingAsync(UpscaleGpu gpu, string? deviceKey, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (deviceKey is not null && gpu.DeviceProbing(deviceKey) && clock.Elapsed < TimeSpan.FromMinutes(1))
        {
            await Task.Delay(Poll, ct);
        }
    }

    /// <summary>The runtime row: a driver or runtime already there, or Intel's runtime downloaded now.</summary>
    private async Task<bool> RuntimeAsync(Run run, UpscaleGpu gpu, UpscaleOptions options, IReadOnlyList<IntelGpu> gpus, CancellationToken ct)
    {
        var runtime = gpu.Runtime;
        if (gpu.FreshRuntime() is { } found)
        {
            var bytes = runtime.Snapshot().Bytes;
            Step(run, "runtime", s => s with
            {
                State = "done",
                Detail = found.Source == GpuRuntime.SourceDownload ? "installed" : "found",
                Bytes = bytes,
            });
            return true;
        }

        Step(run, "runtime", s => s with { State = "run", Detail = "download", Percent = 0 });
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
                    Step(run, "runtime", s => s with { Percent = snapshot.Percent ?? 0 });
                    continue;
                case "installed":
                    gpu.FreshRuntime();
                    Step(run, "runtime", s => s with { State = "done", Percent = null, Detail = "installed", Bytes = snapshot.Bytes });
                    return true;
                case "failed":
                    Fail(run, "runtime", snapshot.Problem ?? GpuRuntime.DownloadFailed);
                    return false;
                default:
                    // Nothing started the install: a run that never began counts as a failed download.
                    if (++idle > 20)
                    {
                        Fail(run, "runtime", GpuRuntime.DownloadFailed);
                        return false;
                    }

                    continue;
            }
        }
    }

    /// <summary>
    /// Times the sample page with Maki 2x under <paramref name="device"/>, loaded and compiled first as the speed test does,
    /// without a foreground lease, so readers keep their priority. The engine is the one the page's tiles started on.
    /// </summary>
    private async Task<(double Seconds, string Engine)?> TimeAsync(UpscaleModelInfo info, string device, CancellationToken ct)
    {
        if (_upscaler is null)
        {
            return null;
        }

        await _upscaler.PrepareAsync(info.Id, UpscaleSamplePage.Width, UpscaleSamplePage.Height, ct, device, quiet: true);
        var sample = UpscaleSamplePage.Create();
        var engine = nameof(UpscaleEngineKind.OnnxCpu);
        var run = new UpscaleRun { Device = device, Quiet = true, Started = s => engine = s.Engine };
        var watch = Stopwatch.StartNew();
        var result = await _upscaler.UpscaleAsync(sample, info.Id, run, ct);
        watch.Stop();
        return result.Outcome == UpscaleOutcome.Ready ? (Math.Round(watch.Elapsed.TotalSeconds, 2), engine) : null;
    }
}
