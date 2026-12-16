using System.Diagnostics;
using System.Globalization;
using Maki.Api.Auth;
using Maki.Api.Localization;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Images.Upscaling;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Controllers;

/// <summary>Server page upscaling: the tier switch, the models, the engines, the cache and a speed test.</summary>
[ApiController]
[Route("api/v1/upscaling")]
[Authorize(Policy = Policies.Admin)]
public class UpscalingController(
    IAppSettings settings,
    UpscaleModelCatalog catalog,
    UpscaleModelStore store,
    OnnxPageUpscaler upscaler,
    UpscaleCache cache,
    UpscaleQueue queue,
    ILocalizer localizer,
    UpscalePrepareService? prepare = null,
    UpscaleCalibration? calibration = null,
    UpscaleEngines? engines = null,
    UpscaleSetup? setup = null) : ControllerBase
{
    /// <param name="MaxThreads">The highest thread count the server accepts (its processor count).</param>
    /// <param name="JpegXlAvailable">Whether libjxl loaded, without which <paramref name="JpegXl"/> changes nothing.</param>
    /// <param name="Device">"auto", "cpu", "gpu:discrete" or "gpu:integrated".</param>
    /// <param name="CpuEngine">"auto", "onnxruntime" or "openvino".</param>
    public record SettingsDto(
        bool Enabled, IReadOnlyList<string> Models, int Threads, int CacheMb, int MaxThreads, bool JpegXl, bool JpegXlAvailable,
        PrepareDto Prepare, string Device, string CpuEngine);

    /// <summary>Prepare chapters ahead. See <see cref="PrepareOptions"/>.</summary>
    public record PrepareDto(bool Enabled, int Days, int Series, int Chapters, int Mb);

    /// <param name="Chapters">Chapters the last plan held.</param>
    /// <param name="Pages">Their pages, made or not.</param>
    /// <param name="Waiting">Pages of them still to make.</param>
    /// <param name="Bytes">What their made pages take up.</param>
    public record PreparedDto(int Chapters, int Pages, int Waiting, long Bytes);

    /// <param name="Status">"missing", "downloading", "ready" or "failed".</param>
    /// <param name="Error">Why the download failed, in the caller's language. Null unless failed.</param>
    /// <param name="Bundled">Ships with Maki: never downloaded, cannot be deleted.</param>
    /// <param name="GpuOnly">The model runs only on an Intel GPU; its pages are skipped while the GPU cannot take them.</param>
    public record CatalogEntryDto(
        string Id, string Name, long? Bytes, string License, string Author, string Source, string Status, string? Error,
        bool Bundled, bool GpuOnly);

    public record CacheDto(long Bytes, int Files);

    public record QueueDto(int Pending, int Working);

    public record StatusDto(
        SettingsDto Settings, IReadOnlyList<CatalogEntryDto> Catalog, CacheDto Cache, QueueDto Queue, PreparedDto Prepared,
        EngineDto Engine, SetupDto Setup);

    /// <summary>The setup wizard's state and what it chose.</summary>
    /// <param name="State">"none" (never run, tier off), "notRun" (tier on from before the wizard) or "done".</param>
    /// <param name="Device">What setup chose: "cpu", "gpu:discrete" or "gpu:integrated". Null unless done.</param>
    /// <param name="Engine">The CPU engine setup measured fastest, "openvino" or "onnxruntime"; null for a GPU or nothing measured.</param>
    /// <param name="Seconds">Maki 2x's time for the sample page as setup measured it.</param>
    /// <param name="Ratio">How many times as fast OpenVINO measured against ONNX Runtime, when it won.</param>
    /// <param name="OpenVinoFailed">OpenVINO failed its test at setup, so ONNX Runtime is used.</param>
    /// <param name="Pending">Setup finished before measuring did.</param>
    /// <param name="GpuName">OpenVINO's name for the GPU setup chose.</param>
    /// <param name="DefaultModel">The model readers get while they have not picked one; null when none is ready.</param>
    /// <param name="Measure">The wizard's measure step, while one ran.</param>
    public record SetupDto(
        string State, string? Device, string? Engine, double? Seconds, double? Ratio, bool OpenVinoFailed, bool Pending, string? GpuName,
        string? DefaultModel, UpscaleMeasureSnapshot? Measure);

    /// <param name="Device">"cpu", "gpu:discrete" or "gpu:integrated".</param>
    /// <param name="RunId">The run's id, chosen by the wizard so it can cancel the run before this answers.</param>
    public record SetupMeasureRequest(string Device, string RunId);

    /// <param name="Device">"cpu", "gpu:discrete" or "gpu:integrated".</param>
    /// <param name="Models">The models readers can pick; at least one.</param>
    /// <param name="Offered">The PCI addresses of the GPUs the wizard's device step offered.</param>
    /// <param name="RunId">The measure run whose result to keep; null takes the current one.</param>
    public record SetupApplyRequest(string Device, IReadOnlyList<string> Models, IReadOnlyList<string>? Offered = null, string? RunId = null);

    /// <param name="OpenVino">Whether this build can run OpenVINO at all: x64, and its libraries beside the app.</param>
    /// <param name="Forced">"onnxruntime" or "openvino" when MAKI_UPSCALE_ENGINE is set, else null.</param>
    /// <param name="Gpus">Intel GPUs found, usable or not.</param>
    /// <param name="GpuRuntime">Null when no Intel GPU was found.</param>
    /// <param name="Models">What each enabled, ready model runs on now.</param>
    /// <param name="Calibration">"idle", "due" or "running".</param>
    /// <param name="Platform">"linux" (x64 Linux, where an Intel GPU can be used), "arm" or "other".</param>
    public record EngineDto(
        bool OpenVino, string? Forced, IReadOnlyList<GpuDto> Gpus, GpuRuntimeDto? GpuRuntime, IReadOnlyList<ModelEngineDto> Models,
        string Calibration, string Platform);

    /// <param name="Kind">"discrete" or "integrated".</param>
    /// <param name="Name">OpenVINO's name for it. Null until the runtime is installed and the device list has been read.</param>
    /// <param name="Pci">Its PCI address, which setup records for the GPUs it offered.</param>
    /// <param name="Problem">
    /// Null when usable or not tried yet, else "noAccess", "noDriver", "crashed", "timedOut", "wrongOutput", "failed" or "disabled".
    /// </param>
    public record GpuDto(string Kind, string? Name, string? Problem, string? Pci = null);

    /// <param name="State">"notNeeded", "missing", "installing", "installed" or "failed".</param>
    /// <param name="Percent">0 to 100 while installing, else null.</param>
    /// <param name="Source">"download", "system" or "folder" when installed.</param>
    /// <param name="Bytes">What a downloaded runtime takes on disk, else null.</param>
    /// <param name="Problem">A reason code when failed, such as "noSpace" or "downloadFailed".</param>
    public record GpuRuntimeDto(string State, int? Percent, string? Version, string? Source, long? Bytes, string? Problem);

    /// <param name="Engine">"onnxruntime", "openvino-cpu", "openvino-gpu", or "none" for a GPU-only model the GPU does not take now.</param>
    /// <param name="Device">"CPU", the GPU's name, or empty with "none".</param>
    /// <param name="Streams">OpenVINO CPU streams, else null.</param>
    /// <param name="Pinned">OpenVINO CPU pinning, else null.</param>
    /// <param name="Measured">Calibration scores in tiles per second by candidate, when there are any.</param>
    /// <param name="Waiting">With "none": "checking", "failed" or "noGpu"; else null.</param>
    public record ModelEngineDto(
        string Model, string Engine, string Device, int? Streams, bool? Pinned, IReadOnlyDictionary<string, double>? Measured,
        string? Waiting = null);

    /// <param name="JpegXl">Null leaves the stored value alone, for a client that predates the setting.</param>
    /// <param name="Prepare">Null leaves the stored values alone, for a client that predates them.</param>
    /// <param name="Device">Null leaves the stored value alone, for a client that predates the setting.</param>
    /// <param name="CpuEngine">Null leaves the stored value alone, for a client that predates the setting.</param>
    public record SaveSettingsRequest(
        bool Enabled, IReadOnlyList<string>? Models, int Threads, int CacheMb, bool? JpegXl = null, PrepareDto? Prepare = null,
        string? Device = null, string? CpuEngine = null);

    public record BenchmarkRequest(string? Model);

    /// <param name="Engine">What the timed page ran on: "onnxruntime", "openvino-cpu" or "openvino-gpu".</param>
    /// <param name="Device">"CPU", or the GPU's name.</param>
    public record BenchmarkDto(double Seconds, string Engine, string Device);

    private static readonly string[] Devices = [UpscaleOptions.Auto, "cpu", "gpu:discrete", "gpu:integrated"];
    private static readonly string[] CpuEngines = [UpscaleOptions.Auto, UpscaleOptions.OnnxRuntimeEngine, UpscaleOptions.OpenVinoEngine];

    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        // The wizard polls this while it measures; a run nobody polls is stopped (UpscaleSetup.Lease).
        setup?.Touch();
        return Ok(await StatusAsync(ct));
    }

    [HttpPut("settings")]
    public async Task<IActionResult> Save([FromBody] SaveSettingsRequest request, CancellationToken ct)
    {
        if (request.Threads < 1 || request.Threads > Math.Max(Environment.ProcessorCount, 1))
        {
            return this.Fail(localizer, "error.upscaling.invalidThreads", new { min = 1, max = Math.Max(Environment.ProcessorCount, 1) });
        }

        if (request.CacheMb is < UpscaleOptions.MinCacheMb or > UpscaleOptions.MaxCacheMb)
        {
            return this.Fail(localizer, "error.upscaling.invalidCache", new { min = UpscaleOptions.MinCacheMb, max = UpscaleOptions.MaxCacheMb });
        }

        if (request.Prepare is { } ahead && (ahead.Days is < 1 or > PrepareOptions.MaxDays
                || ahead.Series is < 1 or > PrepareOptions.MaxSeries
                || ahead.Chapters is < 1 or > PrepareOptions.MaxChapters
                || ahead.Mb is < PrepareOptions.MinMb or > PrepareOptions.MaxMb))
        {
            return this.Fail(localizer, "error.upscaling.invalidPrepare");
        }

        if ((request.Device is { } device && !Devices.Contains(device))
            || (request.CpuEngine is { } cpuEngine && !CpuEngines.Contains(cpuEngine)))
        {
            return this.Fail(localizer, "error.upscaling.invalidDevice");
        }

        var models = new List<UpscaleModelId>();
        foreach (var raw in request.Models ?? [])
        {
            if (!UpscaleModelId.TryParse(raw, out var id))
            {
                return this.Fail(localizer, "error.upscaling.unknownModel");
            }

            if (!models.Contains(id))
            {
                models.Add(id);
            }
        }

        // Stored empty, the setting would be deleted and read back as "never saved", which ticks Maki 2x.
        if (models.Count == 0)
        {
            return this.Fail(localizer, "error.upscaling.noModel");
        }

        bool firstSave;
        UpscaleOptions before;
        await UpscaleOptions.WriteGate.WaitAsync(ct);
        try
        {
            firstSave = await settings.GetAsync(SettingKeys.UpscalingModels, ct) is null;
            before = await UpscaleOptions.LoadAsync(settings, ct);
            await settings.SetAsync(SettingKeys.UpscalingEnabled, request.Enabled ? "true" : "false", ct);
            await settings.SetAsync(SettingKeys.UpscalingModels, string.Join(',', models.Select(m => m.Value)), ct);
            await settings.SetAsync(SettingKeys.UpscalingThreads, request.Threads.ToString(CultureInfo.InvariantCulture), ct);
            await settings.SetAsync(SettingKeys.UpscalingCacheMb, request.CacheMb.ToString(CultureInfo.InvariantCulture), ct);
            if (request.JpegXl is { } jpegXl)
            {
                await settings.SetAsync(SettingKeys.UpscalingJpegXl, jpegXl ? "true" : "false", ct);
            }

            if (request.Device is { } newDevice)
            {
                await settings.SetAsync(SettingKeys.UpscalingDevice, newDevice, ct);
            }

            if (request.CpuEngine is { } newCpuEngine)
            {
                await settings.SetAsync(SettingKeys.UpscalingCpuEngine, newCpuEngine, ct);
            }

            if (request.Prepare is { } p)
            {
                await settings.SetAsync(SettingKeys.UpscalingPrepare, p.Enabled ? "true" : "false", ct);
                await settings.SetAsync(SettingKeys.UpscalingPrepareDays, p.Days.ToString(CultureInfo.InvariantCulture), ct);
                await settings.SetAsync(SettingKeys.UpscalingPrepareSeries, p.Series.ToString(CultureInfo.InvariantCulture), ct);
                await settings.SetAsync(SettingKeys.UpscalingPrepareChapters, p.Chapters.ToString(CultureInfo.InvariantCulture), ct);
                await settings.SetAsync(SettingKeys.UpscalingPrepareMb, p.Mb.ToString(CultureInfo.InvariantCulture), ct);
            }

        }
        finally
        {
            UpscaleOptions.WriteGate.Release();
        }

        await AfterSaveAsync(before, await UpscaleOptions.LoadAsync(settings, ct), firstSave, ct);
        return Ok(await StatusAsync(ct));
    }

    /// <summary>Starts what a save needs: downloads of newly ticked models, the calibration and the GPU runtime's trigger.</summary>
    private async Task AfterSaveAsync(UpscaleOptions before, UpscaleOptions after, bool firstSave, CancellationToken ct)
    {
        foreach (var id in after.Models.Where(m => firstSave || !before.Models.Contains(m)))
        {
            if (store.GetStatus(id).State is UpscaleModelState.Missing or UpscaleModelState.Failed)
            {
                StartDownload(id);
            }
        }

        // Measures the CPU engines for Maki 2x in the background when this machine has no valid result yet. A run
        // measuring under the old settings, or with the tier now off, stops.
        calibration?.SettingsSaved(before, after);
        if (calibration is not null)
        {
            await calibration.SettleSetupAsync(after, ct);
        }

        // Downloads Intel's GPU runtime in the background when a GPU would now be used and none is installed.
        engines?.SettingsSaved(after);

        queue.Wake();
        prepare?.Nudge();
        if (after.CacheMb < before.CacheMb)
        {
            await cache.EnforceCapAsync(ct);
        }
    }

    /// <summary>Reads the Intel GPUs and their runtime again now, for setup's Check again.</summary>
    [HttpPost("setup/rescan")]
    public async Task<IActionResult> Rescan(CancellationToken ct)
    {
        engines?.RescanGpus();
        return Ok(await StatusAsync(ct));
    }

    /// <summary>Starts setup's measure step on a device, stopping one already running. Poll <c>GET upscaling</c> for it.</summary>
    [HttpPost("setup/measure")]
    public async Task<IActionResult> StartMeasure([FromBody] SetupMeasureRequest request, CancellationToken ct)
    {
        if (!UpscaleSetup.IsDevice(request.Device) || !ValidRunId(request.RunId))
        {
            return this.Fail(localizer, "error.upscaling.invalidDevice");
        }

        setup?.Start(request.Device, request.RunId);
        return Ok(await StatusAsync(ct));
    }

    /// <summary>Continues without waiting for the measurement, which finishes in the background once setup saves.</summary>
    [HttpPost("setup/measure/skip")]
    public async Task<IActionResult> SkipMeasure([FromQuery] string? runId, CancellationToken ct)
    {
        setup?.Skip(runId);
        return Ok(await StatusAsync(ct));
    }

    /// <summary>
    /// Stops run <paramref name="runId"/> when the wizard closes, unmounts or the page goes away; one that has not started
    /// yet is refused when its start arrives.
    /// </summary>
    [HttpDelete("setup/measure")]
    public async Task<IActionResult> CancelMeasure([FromQuery] string? runId, CancellationToken ct)
    {
        if (runId is not null && !ValidRunId(runId))
        {
            return this.Fail(localizer, "error.upscaling.invalidDevice");
        }

        setup?.Cancel(runId);
        return Ok(await StatusAsync(ct));
    }

    private static bool ValidRunId(string? id) =>
        id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>
    /// Saves what setup chose and turns upscaling on: the device, the CPU engine back to Automatic, the models and the
    /// readers' default model. Threads, JPEG XL, the cache and prepare-ahead stay as they are.
    /// </summary>
    [HttpPost("setup/apply")]
    public async Task<IActionResult> ApplySetup([FromBody] SetupApplyRequest request, CancellationToken ct)
    {
        if (!UpscaleSetup.IsDevice(request.Device))
        {
            return this.Fail(localizer, "error.upscaling.invalidDevice");
        }

        var models = new List<UpscaleModelId>();
        foreach (var raw in request.Models ?? [])
        {
            if (!UpscaleModelId.TryParse(raw, out var id))
            {
                return this.Fail(localizer, "error.upscaling.unknownModel");
            }

            if (!models.Contains(id))
            {
                models.Add(id);
            }
        }

        if (models.Count == 0)
        {
            return this.Fail(localizer, "error.upscaling.unknownModel");
        }

        var offered = request.Offered ?? [];
        if (offered.Count > 16 || offered.Any(p => !UpscaleSetup.PciAddress().IsMatch(p ?? "")))
        {
            return this.Fail(localizer, "error.upscaling.invalidDevice");
        }

        bool firstSave;
        UpscaleOptions before, after;
        await UpscaleOptions.WriteGate.WaitAsync(ct);
        try
        {
            firstSave = await settings.GetAsync(SettingKeys.UpscalingModels, ct) is null;
            (before, after) = setup is not null
                ? await setup.ApplyAsync(request.Device, models, offered, request.RunId, ct)
                : await UpscaleSetup.ApplyAsync(settings, request.Device, models, null, offered, DateTimeOffset.UtcNow, ct);
        }
        finally
        {
            UpscaleOptions.WriteGate.Release();
        }

        await AfterSaveAsync(before, after, firstSave, ct);
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("models/{id}/download")]
    public async Task<IActionResult> Download(string id, CancellationToken ct)
    {
        if (!UpscaleModelId.TryParse(id, out var model))
        {
            return this.NotFoundMessage(localizer, "error.upscaling.unknownModel");
        }

        StartDownload(model);
        return Ok(await StatusAsync(ct));
    }

    /// <summary>Unloads the model, deletes its file and every page it made.</summary>
    [HttpDelete("models/{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        if (!UpscaleModelId.TryParse(id, out var model))
        {
            return this.NotFoundMessage(localizer, "error.upscaling.unknownModel");
        }

        if (store.IsBundled(model))
        {
            return this.Conflict(localizer, "error.upscaling.modelBundled");
        }

        upscaler.ReleaseModel(model);
        try
        {
            await store.DeleteAsync(model);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return this.Conflict(localizer, "error.upscaling.modelInUse");
        }

        queue.ForgetModel(model.Value);
        await cache.RemoveModelAsync(model.Value, ct);
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("cache/clear")]
    public async Task<IActionResult> ClearCache(CancellationToken ct)
    {
        await cache.ClearAsync(ct);
        return Ok(await StatusAsync(ct));
    }

    /// <summary>
    /// Times one built-in sample page through a downloaded model. Advice for the admin, never a gate. The model is loaded
    /// and compiled first, and on a GPU the sample page's shape verified, so the time is a page's and not a load's.
    /// </summary>
    [HttpPost("benchmark")]
    public async Task<IActionResult> Benchmark([FromBody] BenchmarkRequest request, CancellationToken ct)
    {
        if (!UpscaleModelId.TryParse(request.Model, out var model) || !store.IsReady(model))
        {
            return this.Conflict(localizer, "error.enhance.modelUnavailable");
        }

        var prepared = await upscaler.PrepareAsync(model, UpscaleSamplePage.Width, UpscaleSamplePage.Height, ct);
        if (catalog.Get(model).GpuOnly && prepared.Kind != UpscaleEngineKind.OpenVinoGpu)
        {
            return this.Conflict(localizer, "error.upscaling.gpuRequired");
        }

        var page = UpscaleSamplePage.Create();
        UpscaleStarted? started = null;
        var run = new UpscaleRun { Started = s => started = s };
        var watch = Stopwatch.StartNew();
        var result = await upscaler.UpscaleAsync(page, model, run, ct);
        watch.Stop();
        if (result.Outcome != UpscaleOutcome.Ready)
        {
            return this.Conflict(localizer, "error.upscaling.benchmarkFailed");
        }

        var kind = Enum.TryParse<UpscaleEngineKind>(started?.Engine, out var ran) ? ran : prepared.Kind;
        var device = kind == UpscaleEngineKind.OpenVinoGpu && prepared.Kind == UpscaleEngineKind.OpenVinoGpu ? prepared.DeviceName : "CPU";
        return Ok(new BenchmarkDto(Math.Round(watch.Elapsed.TotalSeconds, 2), EngineName(kind), device));
    }

    /// <summary>Forgets the CPU engines' measurements and failures and measures them again in the background.</summary>
    [HttpPost("calibrate")]
    public async Task<IActionResult> Calibrate(CancellationToken ct)
    {
        engines?.Recalibrate(await UpscaleOptions.LoadAsync(settings, ct));
        return Ok(await StatusAsync(ct));
    }

    /// <summary>Installs Intel's GPU runtime now, skipping the back-off after a failure, when an Intel GPU is there.</summary>
    [HttpPost("gpu-runtime/install")]
    public async Task<IActionResult> InstallGpuRuntime(CancellationToken ct)
    {
        engines?.InstallGpuRuntime();
        return Ok(await StatusAsync(ct));
    }

    /// <summary>
    /// Stops the GPU worker and deletes the downloaded GPU runtime. Only while the device setting is the CPU, or the next
    /// page would download it again. A system driver and <c>MAKI_GPU_RUNTIME_DIR</c> are never touched.
    /// </summary>
    [HttpDelete("gpu-runtime")]
    public async Task<IActionResult> RemoveGpuRuntime(CancellationToken ct)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (options.Device != "cpu" || engines?.RemoveGpuRuntime() == false)
        {
            return this.Conflict(localizer, "error.upscaling.gpuRuntimeInUse");
        }

        return Ok(await StatusAsync(ct));
    }

    private static string EngineName(UpscaleEngineKind kind) => kind switch
    {
        UpscaleEngineKind.OpenVinoCpu => "openvino-cpu",
        UpscaleEngineKind.OpenVinoGpu => "openvino-gpu",
        _ => UpscaleOptions.OnnxRuntimeEngine,
    };

    private EngineDto Engine(UpscaleOptions options)
    {
        if (engines is null)
        {
            return new EngineDto(false, null, [], null, [], "idle", UpscaleEngines.Platform);
        }

        var status = engines.Status(options, catalog, store);
        return new EngineDto(
            status.OpenVino,
            status.Forced,
            status.Gpus.Select(g => new GpuDto(g.Kind, g.Name, g.Problem, g.Pci)).ToList(),
            status.GpuRuntime is { } r ? new GpuRuntimeDto(r.State, r.Percent, r.Version, r.Source, r.Bytes, r.Problem) : null,
            status.Models.Select(m => m.Waiting is { } waiting
                ? new ModelEngineDto(m.Model.Value, "none", "", null, null, null, waiting)
                : new ModelEngineDto(
                    m.Model.Value,
                    EngineName(m.Choice.Kind),
                    m.Choice.Kind == UpscaleEngineKind.OpenVinoGpu ? m.Choice.DeviceName : "CPU",
                    m.Choice.Kind == UpscaleEngineKind.OpenVinoCpu ? m.Choice.Streams : null,
                    m.Choice.Kind == UpscaleEngineKind.OpenVinoCpu ? m.Choice.Pinned : null,
                    m.Measured)).ToList(),
            status.Calibration,
            UpscaleEngines.Platform);
    }

    private void StartDownload(UpscaleModelId id)
    {
        queue.ForgetModel(id.Value);
        _ = store.DownloadAsync(id, CancellationToken.None);
    }

    private async Task<StatusDto> StatusAsync(CancellationToken ct)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        var entries = catalog.All.Select(info =>
        {
            var status = store.GetStatus(info.Id);
            return new CatalogEntryDto(
                info.Id.Value,
                info.DisplayName,
                status.Bytes,
                info.License,
                info.Author,
                info.SourceUrl,
                status.State switch
                {
                    UpscaleModelState.Downloading => "downloading",
                    UpscaleModelState.Ready => "ready",
                    UpscaleModelState.Failed => "failed",
                    _ => "missing"
                },
                status is { State: UpscaleModelState.Failed, ErrorKey: { } key } ? localizer.Get(key) : null,
                store.IsBundled(info.Id),
                info.GpuOnly);
        }).ToList();

        var (bytes, files) = cache.Stats();
        var (heldBytes, _, _) = cache.HeldStats();
        var snapshot = queue.Snapshot();
        var ahead = options.PrepareAhead;
        var last = prepare?.Last ?? PrepareSnapshot.Empty;
        return new StatusDto(
            new SettingsDto(options.Enabled, options.Models.Select(m => m.Value).ToList(), options.Threads, options.CacheMb,
                Math.Max(Environment.ProcessorCount, 1), options.JpegXl, Maki.Core.Images.JpegXl.IsAvailable,
                new PrepareDto(ahead.Enabled, ahead.Days, ahead.Series, ahead.Chapters, ahead.Mb), options.Device, options.CpuEngine),
            entries,
            new CacheDto(bytes, files),
            new QueueDto(snapshot.Pending, snapshot.Working),
            new PreparedDto(last.Chapters, last.Pages, snapshot.Background, heldBytes),
            Engine(options),
            await SetupAsync(options, ct));
    }

    private async Task<SetupDto> SetupAsync(UpscaleOptions options, CancellationToken ct)
    {
        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(SettingKeys.UpscalingSetup, ct));
        var defaultModel = await UpscaleSetup.DefaultModelAsync(settings, store, catalog, engines, ct);
        return new SetupDto(
            UpscaleSetup.StateOf(options.Enabled, record), record?.Device, record?.Engine, record?.Seconds, record?.Ratio,
            record?.OpenVinoFailed ?? false, record?.Pending ?? false, record?.GpuName, defaultModel?.Value, setup?.Measure);
    }
}
