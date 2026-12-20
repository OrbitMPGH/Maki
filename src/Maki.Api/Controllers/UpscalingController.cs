namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/upscaling"), AdminOnly]
public class UpscalingController(
    IAppSettings settings, UpscaleModelCatalog catalog, UpscaleModelStore store, OnnxPageUpscaler upscaler, UpscaleCache cache,
    UpscaleQueue queue, ILocalizer localizer, UpscalePrepareService? prepare = null, UpscaleCalibration? calibration = null,
    UpscaleEngines? engines = null, UpscaleSetup? setup = null) : MakiControllerBase(localizer) {
    public record SettingsDto(
        bool Enabled, IReadOnlyList<string> Models, int Threads, int CacheMb, int MaxThreads, bool JpegXl, bool JpegXlAvailable,
        PrepareDto Prepare, string Device, string CpuEngine);
    public record PrepareDto(bool Enabled, int Days, int Series, int Chapters, int Mb);
    public record PreparedDto(int Chapters, int Pages, int Waiting, long Bytes);
    public record CatalogEntryDto(
        string Id, string Name, long? Bytes, string License, string Author, string Source, string Status, string? Error,
        bool Bundled);
    public record CacheDto(long Bytes, int Files);
    public record QueueDto(int Pending, int Working);
    public record StatusDto(
        SettingsDto Settings, IReadOnlyList<CatalogEntryDto> Catalog, CacheDto Cache, QueueDto Queue, PreparedDto Prepared,
        EngineDto Engine, SetupDto Setup);
    public record SetupDto(
        string State, string? Device, string? Engine, double? Seconds, double? Ratio, bool OpenVinoFailed, bool Pending, string? GpuName,
        string? DefaultModel, UpscaleMeasureSnapshot? Measure);
    public record SetupMeasureRequest(string Device, string RunId);
    public record SetupApplyRequest(string Device, IReadOnlyList<string> Models, IReadOnlyList<string>? Offered = null, string? RunId = null);
    public record EngineDto(
        bool OpenVino, string? Forced, IReadOnlyList<GpuDto> Gpus, GpuRuntimeDto? GpuRuntime, IReadOnlyList<ModelEngineDto> Models,
        string Calibration, string Platform);
    public record GpuDto(string Kind, string? Name, string? Problem, string? Pci = null);
    public record GpuRuntimeDto(string State, int? Percent, string? Version, string? Source, long? Bytes, string? Problem);
    public record ModelEngineDto(string Model, string Engine, string Device, int? Streams, bool? Pinned, IReadOnlyDictionary<string, double>? Measured);
    public record SaveSettingsRequest(
        bool Enabled, IReadOnlyList<string>? Models, int Threads, int CacheMb, bool? JpegXl = null, PrepareDto? Prepare = null,
        string? Device = null, string? CpuEngine = null);
    public record BenchmarkRequest(string? Model);
    public record BenchmarkDto(double Seconds, string Engine, string Device);
    static readonly string[] Devices = [UpscaleOptions.Auto, "cpu", "gpu:discrete", "gpu:integrated"];
    static readonly string[] CpuEngines = [UpscaleOptions.Auto, UpscaleOptions.OnnxRuntimeEngine, UpscaleOptions.OpenVinoEngine];
    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken ct) {

        setup?.Touch();
        return Ok(await StatusAsync(ct));
    }

    [HttpPut("settings")]
    public async Task<IActionResult> Save(SaveSettingsRequest request, CancellationToken ct) {
        if (request.Threads < 1 || request.Threads > Max(Environment.ProcessorCount, 1))
            return Fail("error.upscaling.invalidThreads", new { min = 1, max = Max(Environment.ProcessorCount, 1) });
        if (request.CacheMb is < UpscaleOptions.MinCacheMb or > UpscaleOptions.MaxCacheMb)
            return Fail("error.upscaling.invalidCache", new { min = UpscaleOptions.MinCacheMb, max = UpscaleOptions.MaxCacheMb });
        if (request.Prepare is { } ahead && (ahead.Days is < 1 or > PrepareOptions.MaxDays || ahead.Series is < 1 or > PrepareOptions.MaxSeries
                || ahead.Chapters is < 1 or > PrepareOptions.MaxChapters
                || ahead.Mb is < PrepareOptions.MinMb or > PrepareOptions.MaxMb))
            return Fail("error.upscaling.invalidPrepare");
        if ((request.Device is { } device && !Devices.Contains(device))
            || (request.CpuEngine is { } cpuEngine && !CpuEngines.Contains(cpuEngine)))
            return Fail("error.upscaling.invalidDevice");
        List<UpscaleModelId> models = [];
        foreach (var raw in request.Models ?? []) {
            if (!UpscaleModelId.TryParse(raw, out var id)) return Fail("error.upscaling.unknownModel");
            if (!models.Contains(id)) models.Add(id);
        }

        if (models.Count == 0) return Fail("error.upscaling.noModel");
        bool firstSave;
        UpscaleOptions before;
        await UpscaleOptions.WriteGate.WaitAsync(ct);
        try {
            firstSave = await settings.GetAsync(UpscalingModels, ct) is null;
            before = await UpscaleOptions.LoadAsync(settings, ct);
            await settings.SetAsync(UpscalingEnabled, request.Enabled ? "true" : "false", ct);
            await settings.SetAsync(UpscalingModels, string.Join(',', models.Select(m => m.Value)), ct);
            await settings.SetAsync(UpscalingThreads, request.Threads.ToString(Inv), ct);
            await settings.SetAsync(UpscalingCacheMb, request.CacheMb.ToString(Inv), ct);
            if (request.JpegXl is { } jpegXl) await settings.SetAsync(UpscalingJpegXl, jpegXl ? "true" : "false", ct);
            if (request.Device is { } newDevice) await settings.SetAsync(UpscalingDevice, newDevice, ct);
            if (request.CpuEngine is { } newCpuEngine) await settings.SetAsync(UpscalingCpuEngine, newCpuEngine, ct);
            if (request.Prepare is { } p) {
                await settings.SetAsync(UpscalingPrepare, p.Enabled ? "true" : "false", ct);
                await settings.SetAsync(UpscalingPrepareDays, p.Days.ToString(Inv), ct);
                await settings.SetAsync(UpscalingPrepareSeries, p.Series.ToString(Inv), ct);
                await settings.SetAsync(UpscalingPrepareChapters, p.Chapters.ToString(Inv), ct);
                await settings.SetAsync(UpscalingPrepareMb, p.Mb.ToString(Inv), ct);
            }
        } finally { UpscaleOptions.WriteGate.Release(); }
        await AfterSaveAsync(before, await UpscaleOptions.LoadAsync(settings, ct), firstSave, ct);
        return Ok(await StatusAsync(ct));
    }

    async Task AfterSaveAsync(UpscaleOptions before, UpscaleOptions after, bool firstSave, CancellationToken ct) {
        foreach (var id in after.Models.Where(m => firstSave || !before.Models.Contains(m)))
            if (store.GetStatus(id).State is UpscaleModelState.Missing or UpscaleModelState.Failed) StartDownload(id);

        calibration?.SettingsSaved(before, after);
        if (calibration is not null) await calibration.SettleSetupAsync(after, ct);

        engines?.SettingsSaved(after);
        queue.Wake();
        prepare?.Nudge();
        if (after.CacheMb < before.CacheMb) await cache.EnforceCapAsync(ct);
    }

    [HttpPost("setup/rescan")]
    public async Task<IActionResult> Rescan(CancellationToken ct) {
        engines?.RescanGpus();
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("setup/measure")]
    public async Task<IActionResult> StartMeasure(SetupMeasureRequest request, CancellationToken ct) {
        if (!UpscaleSetup.IsDevice(request.Device) || !ValidRunId(request.RunId))
            return Fail("error.upscaling.invalidDevice");
        setup?.Start(request.Device, request.RunId);
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("setup/measure/skip")]
    public async Task<IActionResult> SkipMeasure(string? runId, CancellationToken ct) {
        setup?.Skip(runId);
        return Ok(await StatusAsync(ct));
    }

    [HttpDelete("setup/measure")]
    public async Task<IActionResult> CancelMeasure(string? runId, CancellationToken ct) {
        if (runId is not null && !ValidRunId(runId)) return Fail("error.upscaling.invalidDevice");
        setup?.Cancel(runId);
        return Ok(await StatusAsync(ct));
    }

    static bool ValidRunId(string? id) =>
        id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    [HttpPost("setup/apply")]
    public async Task<IActionResult> ApplySetup(SetupApplyRequest request, CancellationToken ct) {
        if (!UpscaleSetup.IsDevice(request.Device)) return Fail("error.upscaling.invalidDevice");
        List<UpscaleModelId> models = [];
        foreach (var raw in request.Models ?? []) {
            if (!UpscaleModelId.TryParse(raw, out var id)) return Fail("error.upscaling.unknownModel");
            if (!models.Contains(id)) models.Add(id);
        }
        if (models.Count == 0) return Fail("error.upscaling.unknownModel");
        var offered = request.Offered ?? [];
        if (offered.Count > 16 || offered.Any(p => !UpscaleSetup.PciAddress().IsMatch(p ?? "")))
            return Fail("error.upscaling.invalidDevice");
        bool firstSave;
        UpscaleOptions before, after;
        await UpscaleOptions.WriteGate.WaitAsync(ct);
        try {
            firstSave = await settings.GetAsync(UpscalingModels, ct) is null;
            (before, after) = setup is not null
                ? await setup.ApplyAsync(request.Device, models, offered, request.RunId, ct)
                : await UpscaleSetup.ApplyAsync(settings, request.Device, models, null, offered, DateTimeOffset.UtcNow, ct);
        } finally { UpscaleOptions.WriteGate.Release(); }
        await AfterSaveAsync(before, after, firstSave, ct);
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("models/{id}/download")]
    public async Task<IActionResult> Download(string id, CancellationToken ct) {
        if (!UpscaleModelId.TryParse(id, out var model)) return NotFoundMsg("error.upscaling.unknownModel");
        StartDownload(model);
        return Ok(await StatusAsync(ct));
    }

    [HttpDelete("models/{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct) {
        if (!UpscaleModelId.TryParse(id, out var model)) return NotFoundMsg("error.upscaling.unknownModel");
        if (store.IsBundled(model)) return ConflictMsg("error.upscaling.modelBundled");
        upscaler.ReleaseModel(model);
        try { await store.DeleteAsync(model); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return ConflictMsg("error.upscaling.modelInUse");
        }
        queue.ForgetModel(model.Value);
        await cache.RemoveModelAsync(model.Value, ct);
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("cache/clear")]
    public async Task<IActionResult> ClearCache(CancellationToken ct) {
        await cache.ClearAsync(ct);
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("benchmark")]
    public async Task<IActionResult> Benchmark(BenchmarkRequest request, CancellationToken ct) {
        if (!UpscaleModelId.TryParse(request.Model, out var model) || !store.IsReady(model))
            return ConflictMsg("error.enhance.modelUnavailable");
        var prepared = await upscaler.PrepareAsync(model, UpscaleSamplePage.Width, UpscaleSamplePage.Height, ct);
        var page = UpscaleSamplePage.Create();
        UpscaleStarted? started = null;
        var run = new UpscaleRun { Started = s => started = s };
        var watch = Stopwatch.StartNew();
        var result = await upscaler.UpscaleAsync(page, model, run, ct);
        watch.Stop();
        if (result.Outcome != UpscaleOutcome.Ready) return ConflictMsg("error.upscaling.benchmarkFailed");
        var kind = Enum.TryParse<UpscaleEngineKind>(started?.Engine, out var ran) ? ran : prepared.Kind;
        var device = kind == UpscaleEngineKind.OpenVinoGpu && prepared.Kind == UpscaleEngineKind.OpenVinoGpu ? prepared.DeviceName : "CPU";
        return Ok(new BenchmarkDto(Round(watch.Elapsed.TotalSeconds, 2), EngineName(kind), device));
    }

    [HttpPost("calibrate")]
    public async Task<IActionResult> Calibrate(CancellationToken ct) {
        engines?.Recalibrate(await UpscaleOptions.LoadAsync(settings, ct));
        return Ok(await StatusAsync(ct));
    }

    [HttpPost("gpu-runtime/install")]
    public async Task<IActionResult> InstallGpuRuntime(CancellationToken ct) {
        engines?.InstallGpuRuntime();
        return Ok(await StatusAsync(ct));
    }

    [HttpDelete("gpu-runtime")]
    public async Task<IActionResult> RemoveGpuRuntime(CancellationToken ct) {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (options.Device != "cpu" || engines?.RemoveGpuRuntime() == false)
            return ConflictMsg("error.upscaling.gpuRuntimeInUse");
        return Ok(await StatusAsync(ct));
    }

    static string EngineName(UpscaleEngineKind kind) => kind switch {
        UpscaleEngineKind.OpenVinoCpu => "openvino-cpu",
        UpscaleEngineKind.OpenVinoGpu => "openvino-gpu",
        _ => UpscaleOptions.OnnxRuntimeEngine,
    };
    EngineDto Engine(UpscaleOptions options) {
        if (engines is null) return new EngineDto(false, null, [], null, [], "idle", UpscaleEngines.Platform);
        var status = engines.Status(options, catalog, store);
        return new EngineDto(
        status.OpenVino, status.Forced, status.Gpus.Select(g => new GpuDto(g.Kind, g.Name, g.Problem, g.Pci)).ToList(),
        status.GpuRuntime is { } r ? new GpuRuntimeDto(r.State, r.Percent, r.Version, r.Source, r.Bytes, r.Problem) : null,
        status.Models.Select(m => new ModelEngineDto(
            m.Model.Value, EngineName(m.Choice.Kind),
            m.Choice.Kind == UpscaleEngineKind.OpenVinoGpu ? m.Choice.DeviceName : "CPU",
            m.Choice.Kind == UpscaleEngineKind.OpenVinoCpu ? m.Choice.Streams : null,
            m.Choice.Kind == UpscaleEngineKind.OpenVinoCpu ? m.Choice.Pinned : null, m.Measured)).ToList(),
        status.Calibration, UpscaleEngines.Platform);
    }

    void StartDownload(UpscaleModelId id) {
        queue.ForgetModel(id.Value);
        _ = store.DownloadAsync(id, CancellationToken.None);
    }

    async Task<StatusDto> StatusAsync(CancellationToken ct) {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        var entries = catalog.All.Select(info => {
            var status = store.GetStatus(info.Id);
            return new CatalogEntryDto(
                info.Id.Value,
                info.DisplayName,
                status.Bytes,
                info.License,
                info.Author,
                info.SourceUrl,
                status.State switch {
                    UpscaleModelState.Downloading => "downloading",
                    UpscaleModelState.Ready => "ready",
                    UpscaleModelState.Failed => "failed",
                    _ => "missing"
                },
                status is { State: UpscaleModelState.Failed, ErrorKey: { } key } ? Localizer.Get(key) : null,
                store.IsBundled(info.Id));
        }).ToList();
        var (bytes, files) = cache.Stats();
        var (heldBytes, _, _) = cache.HeldStats();
        var snapshot = queue.Snapshot();
        var ahead = options.PrepareAhead;
        var last = prepare?.Last ?? PrepareSnapshot.Empty;
        return new StatusDto(
            new SettingsDto(
            options.Enabled, options.Models.Select(m => m.Value).ToList(), options.Threads, options.CacheMb,
            Max(Environment.ProcessorCount, 1), options.JpegXl, JpegXl.IsAvailable,
            new PrepareDto(ahead.Enabled, ahead.Days, ahead.Series, ahead.Chapters, ahead.Mb), options.Device, options.CpuEngine),
            entries, new CacheDto(bytes, files), new QueueDto(snapshot.Pending, snapshot.Working),
            new PreparedDto(last.Chapters, last.Pages, snapshot.Background, heldBytes), Engine(options),
            await SetupAsync(options, ct));
    }

    async Task<SetupDto> SetupAsync(UpscaleOptions options, CancellationToken ct) {
        var record = UpscaleSetupRecord.Parse(await settings.GetAsync(UpscalingSetup, ct));
        var defaultModel = await UpscaleSetup.DefaultModelAsync(settings, store, catalog, engines, ct);
        return new SetupDto(
            UpscaleSetup.StateOf(options.Enabled, record), record?.Device, record?.Engine, record?.Seconds, record?.Ratio,
            record?.OpenVinoFailed ?? false, record?.Pending ?? false, record?.GpuName, defaultModel?.Value, setup?.Measure);
    }
}
