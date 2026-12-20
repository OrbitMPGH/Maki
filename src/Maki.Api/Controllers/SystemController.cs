namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/system")]
public class SystemController(
    AppPaths paths, BackupService backups, UpdateCheckService updateCheck, MemoryDiagnostics memory,
    ImageCacheRebuildService imageCache, ImageCacheRebuildStatus imageCacheStatus, ISchedulerFactory schedulerFactory,
    ICurrentUser currentUser, HostRestarter restarter, ConfigFileProvider configFile, ILocalizer localizer,
    IAppSettings settings, ILogger<SystemController> logger) : MakiControllerBase(localizer) {
    const long RestoreUploadLimit = 1_073_741_824;
    [AdminOnly, HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken ct) {
        var rows = await HttpContext.RequestServices.GetRequiredService<MakiDbContext>().HealthChecks
            .Where(HealthTransitions.Unattended)
            .Select(i => new { i.Category, i.Status, i.MessageKey, i.ParamsJson, i.Message }).ToListAsync(ct);
        return Ok(rows.Select(
        i => new { type = i.Category, severity = i.Status, message = i.MessageKey is { Length: > 0 } key ? Localizer.Get(key, HealthMonitor.WordedKeys(JobLabels.Worded(HealthMonitor.HealthParams(i.ParamsJson), Localizer), k => Localizer.Get(k))) : i.Message}));
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct) {
        var upgradedFrom = await settings.GetAsync(VersionUpgradedFrom, ct);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return Ok(new {
            appName = "Maki",
            version = VersionInfo.Version,
            commit = VersionInfo.Commit,
            isDevBuild = VersionInfo.IsDevBuild,
            upgradedFrom,
            osName = Environment.OSVersion.Platform.ToString(),

            configDir = currentUser.Has(MakiPermission.Admin) ? paths.ConfigDir : null,
            startTime = process.StartTime.ToUniversalTime()
        });
    }

    [HttpGet("update")]
    public IActionResult UpdateStatus() =>
        Ok(updateCheck.GetStatus() with { UpdateReady = restarter.ReadyUpdateVersion() is not null });
    [AdminOnly, HttpPost("update/apply")]
    public IActionResult ApplyUpdate() =>
        restarter.TryRestartForUpdate() ? Accepted() : Fail("error.system.noUpdateReady");
    [AdminOnly, HttpGet("host")]
    public IActionResult Host() => Ok(HostInfo());
    [AdminOnly, HttpPut("host/network")]
    public IActionResult SetNetworkAccess(NetworkAccessRequest request) {

        if (HostRuntime.Kind == HostRuntimeKind.Docker) return Fail("error.system.networkAccessDocker");
        configFile.UpdateOnDisk(c => c.BindAddress = request.AllowNetwork ? "*" : "localhost");
        return Ok(HostInfo());
    }

    [AdminOnly, HttpPost("restart")]
    public IActionResult Restart() {
        if (!HostRuntime.IsSupervised) return Fail("error.system.restartUnsupervised");
        restarter.Restart("an administrator asked for a restart");
        return Accepted();
    }

    public record NetworkAccessRequest(bool AllowNetwork);
    object HostInfo() {
        var configured = configFile.ReadOnDisk().BindAddress;
        return new {
            runtime = HostRuntime.Name(HostRuntime.Kind),
            supervised = HostRuntime.IsSupervised,
            port = configFile.Config.Port,
            bindAddress = configFile.Config.BindAddress,

            configuredBindAddress = configured,
            networkAccess = IsNetworkWide(configFile.Config.BindAddress),
            configuredNetworkAccess = IsNetworkWide(configured),
        };
    }

    static bool IsNetworkWide(string bindAddress) {
        var address = bindAddress.Trim();
        return !address.Equals("localhost", OrdinalIgnoreCase)
            && !(System.Net.IPAddress.TryParse(address, out var ip) && System.Net.IPAddress.IsLoopback(ip));
    }

    [AdminOnly, HttpGet("memory")]
    public IActionResult Memory(bool collect = false) => Ok(memory.Snapshot(collect));
    [AdminOnly, HttpGet("image-cache")]
    public async Task<IActionResult> ImageCache(CancellationToken ct) =>
        Ok(new { status = imageCacheStatus.Snapshot(), usage = await imageCache.UsageAsync(ct) });
    public record RebuildImageCacheRequest(bool Force);
    [AdminOnly, HttpPost("image-cache/rebuild")]
    public async Task<IActionResult> RebuildImageCache(RebuildImageCacheRequest request, CancellationToken ct) {
        if (imageCacheStatus.Running) return Ok(new { started = false, message = Localizer.Get("error.system.rebuildRunning") });
        var scheduler = await schedulerFactory.GetScheduler(ct);
        var data = new JobDataMap { { ImageCacheRebuildJob.ForceKey, request.Force } };
        await scheduler.TriggerJob(ImageCacheRebuildJob.Key, data, ct);
        return Ok(new { started = true });
    }

    [AdminOnly, HttpGet("backups")]
    public IActionResult ListBackups() => Ok(backups.List());
    [AdminOnly, HttpPost("backups")]
    public async Task<IActionResult> CreateBackup(CancellationToken ct) {
        try { return Ok(await backups.CreateAsync("manual", ct)); } catch (BackupCreateException ex) { return Fail(ex.Key); }
    }

    [AdminOnly, CookieSessionOnly, HttpGet("backups/{name}")]
    public IActionResult DownloadBackup(string name) {
        try { return PhysicalFile(backups.PathFor(name), "application/zip", name); } catch (ArgumentException) { return NotFoundMsg("error.system.backupNameInvalid"); } catch (FileNotFoundException) { return NotFoundMsg("error.system.backupNotFound", new { name }); }
    }

    [AdminOnly, HttpDelete("backups/{name}")]
    public IActionResult DeleteBackup(string name) {
        try {
            backups.Delete(name);
            return NoContent();
        } catch (ArgumentException) { return NotFoundMsg("error.system.backupNameInvalid"); } catch (FileNotFoundException) { return NotFoundMsg("error.system.backupNotFound", new { name }); }
    }

    [AdminOnly, CookieSessionOnly, HttpPost("backups/{name}/restore")]
    public async Task<IActionResult> RestoreBackup(string name, CancellationToken ct) {
        try { await backups.StagePendingRestoreFromFileAsync(name, ct); } catch (BackupRestoreException ex) { return Fail(ex.Key, ex.Args); } catch (ArgumentException) { return NotFoundMsg("error.system.backupNameInvalid"); } catch (FileNotFoundException) { return NotFoundMsg("error.system.backupNotFound", new { name }); } catch (InvalidOperationException ex) {
            logger.LogWarning(ex, "Could not stage the restore of backup {Name}", name);
            return Fail("error.system.restoreFailed");
        }
        return RestartForRestore();
    }

    [AdminOnly]
    [CookieSessionOnly]
    [HttpPost("backups/restore-upload")]
    [RequestSizeLimit(RestoreUploadLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = RestoreUploadLimit)]
    public async Task<IActionResult> RestoreUpload(IFormFile file, CancellationToken ct) {
        if (file is null || file.Length == 0) return Fail("error.system.noFileUploaded");
        try {
            await using var stream = file.OpenReadStream();
            await backups.StagePendingRestoreFromUploadAsync(stream, ct);
        } catch (BackupRestoreException ex) { return Fail(ex.Key, ex.Args); } catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) {
            logger.LogWarning(ex, "Could not stage the uploaded restore");
            return Fail("error.system.restoreFailed");
        }
        return RestartForRestore();
    }

    IActionResult RestartForRestore() {
        restarter.Restart("a restore was staged");
        return Accepted(new {
            message = Localizer.Get(HostRuntime.IsSupervised ? "error.system.restoreStaged" : "error.system.restoreStagedManualStart")});
    }
}
