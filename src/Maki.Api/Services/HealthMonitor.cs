using Maki.Api.Localization;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Http;
using Maki.Core.Inbox;
using Maki.Core.Indexers;
using Maki.Core.Naming;
using Maki.Core.Notifications;
using Maki.Core.Paths;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Sources.Suwayomi;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Services;

/// <param name="ScanWorkers">Pages decoded at once during a scan; 0 sizes it to the machine.
/// Analysis is almost entirely image decoding, so this is directly how much CPU a background scan
/// is allowed to take, and the only performance knob worth exposing.</param>
public record HealthOptions(double WarningPercent = 10, double ErrorPercent = 2,
    double WarningGiB = 10, double ErrorGiB = 1, int BackupDays = 7,
    string? TimeZone = null, int ScanHour = 3, bool AutomaticScanning = true, int ScanWorkers = 0);

public class HealthMonitor(MakiDbContext db, HealthCheckService legacy, IAppSettings settings,
    AppPaths paths, SourceRegistry sources, SourceAvailability availability, IServiceProvider services,
    NotificationService notifications, InboxService inbox, ILocalizer localizer,
    IUserLocaleResolver locales, ISchedulerFactory schedulerFactory, HealthRefreshGate gate)
{
    private readonly HealthWriteProbe writeProbe = HealthWriteProbe.Shared;
    private const string UnmeasuredFilesId = "unmeasured-files";
    private const string UpgradeTrashId = "upgrade-trash";
    private const string RecycleBinId = "recycle-bin";
    private const string NotificationCheckPrefix = "notification:";
    private const string SuwayomiCheckId = "Suwayomi";
    private const string SuwayomiMissingPrefix = "suwayomi:missing:";
    private const string SuwayomiLink = "/settings?tab=integrations&s=suwayomi";
    private const string UpscalerCheckId = "upscaler";

    /// <summary>The server upscaling row's values that are themselves keys, worded when the row is read in the reader's language.</summary>
    private static readonly HashSet<string> WordedValues =
    [
        "health.check.upscalerDevice.discrete", "health.check.upscalerDevice.integrated",
        "health.check.upscalerReason.noAccess", "health.check.upscalerReason.noDriver", "health.check.upscalerReason.crashed",
        "health.check.upscalerReason.timedOut", "health.check.upscalerReason.wrongOutput", "health.check.upscalerReason.failed",
        "health.check.upscalerReason.noSpace", "health.check.upscalerReason.downloadFailed", "health.check.upscalerReason.checksum",
        "health.check.upscalerReason.unpackFailed", "health.check.upscalerReason.runtimeNotLoadable",
        "health.check.upscalerReason.releaseUnavailable",
    ];

    /// <summary>
    /// With the schedule off nothing keeps a backup fresh, so a stale or missing one is reported as
    /// disabled rather than warned about forever; a fresh one still reads as healthy.
    /// </summary>
    public static (string Status, string Key) BackupCheck(DateTime latestUtc, DateTime nowUtc, int backupDays, bool scheduled)
    {
        var key = latestUtc == DateTime.MinValue ? "health.check.noBackup" : "health.check.lastBackup";
        if (latestUtc >= nowUtc.AddDays(-backupDays)) return ("healthy", key);
        return scheduled ? ("warning", key) : ("disabled", "health.check.backupScheduleOff");
    }

    /// <summary>Bytes a drive has to free before its disk row stops warning.</summary>
    public static long Shortfall(long free, long total, HealthOptions options) =>
        Math.Max(0, (long)Math.Ceiling(Math.Max(options.WarningGiB * Math.Pow(1024, 3), options.WarningPercent / 100.0 * total)) - free);

    /// <summary>
    /// The disk row already reports a low drive, so a bin only warns when emptying it alone would
    /// lift a drive out of that warning.
    /// </summary>
    public static string ReclaimStatus(IReadOnlyDictionary<string, long> bytesByDrive, IReadOnlyDictionary<string, long> shortfallByDrive) =>
        shortfallByDrive.Any(d => d.Value > 0 && bytesByDrive.TryGetValue(d.Key, out var bytes) && bytes >= d.Value) ? "warning" : "healthy";

    /// <summary>
    /// The root folders the last check could not find on disk. A folder that is there but refuses a
    /// write fails the same check without being offline, so its files can still be judged.
    /// </summary>
    public static async Task<HashSet<int>> OfflineRootsAsync(MakiDbContext db, CancellationToken ct) =>
        (await db.HealthChecks.AsNoTracking().Where(c => c.Id.StartsWith(RootCheckPrefix) && c.Status != "healthy")
            .Select(c => new { c.Id, c.ParamsJson }).ToListAsync(ct))
        .Where(c => IsOffline(c.ParamsJson))
        .Select(c => int.Parse(c.Id.AsSpan(RootCheckPrefix.Length), System.Globalization.CultureInfo.InvariantCulture))
        .ToHashSet();

    private const string RootCheckPrefix = "root:";
    private const string RootFolderSettings = "/settings?tab=library&s=root-folders";

    /// <summary>
    /// The applied migrations only a newer version can have written, oldest first. One that sorts before the
    /// newest known one came from a branch that was dropped, which says nothing about the version.
    /// </summary>
    internal static List<string> NewerMigrations(IEnumerable<string> applied, IEnumerable<string> known)
    {
        var newest = known.Max(StringComparer.OrdinalIgnoreCase);
        return applied.Where(id => StringComparer.OrdinalIgnoreCase.Compare(id, newest) > 0)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsOffline(string? paramsJson) => HealthParams(paramsJson).GetValueOrDefault("offline") is true;

    /// <summary>Runs the checks, or returns false at once when another run already holds the gate.</summary>
    /// <param name="asked">Someone pressed the button, rather than the timer running it.</param>
    public async Task<bool> RefreshAsync(CancellationToken ct, bool asked = false)
    {
        if (!gate.TryEnter(ct)) return false;
        try
        {
            var options = System.Text.Json.JsonSerializer.Deserialize<HealthOptions>(await settings.GetAsync(SettingKeys.HealthOptions, ct) ?? "{}", HealthScanService.Json) ?? new();
            var checks = new List<(string Id, string Category, string Status, string MessageKey, string? ParamsJson, string? Url, bool Connectivity)>();
            // Key and values, never a sentence: a check runs on a timer with nobody attached, and
            // the page it lands on is read later by whoever opens it. The em dash strip this used to
            // do is gone with the English it was guarding.
            void Add(
                string id, string category, string status, string key, object? args = null,
                string? url = null, bool connection = false) =>
                checks.Add((id, category, status, key, args is null ? null : JsonSerializer.Serialize(args), url, connection));
            var folded = new HashSet<string>(StringComparer.Ordinal);
            var stillFailingSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var issue in await legacy.GetIssuesAsync(ct))
                {
                    Add($"legacy:{issue.Key ?? $"{issue.Type}:{issue.SeriesId}"}", "library", issue.Severity,
                        issue.MessageKey, issue.Params,
                        issue.SeriesId is {} id ? $"/series/{id}"
                            : issue.Type == "rootFolder" ? RootFolderSettings
                            : issue.Covers is null ? "/settings" : null);
                    foreach (var mappingId in issue.Covers ?? []) folded.Add($"legacy:mapping:{mappingId}");
                    if (issue.Source is { } failingSource) stillFailingSources.Add($"legacy:source:{failingSource}");
                }
            }
            catch { Add("library-check", "library", "unavailable", "health.check.libraryUnavailable"); }
            var roots = await db.RootFolders.ToListAsync(ct);
            var rootsWithFiles = (await db.Series.IgnoreQueryFilters()
                .Where(s => db.ChapterFiles.Any(f => f.SeriesId == s.Id))
                .Select(s => s.RootFolderId).Distinct().ToListAsync(ct))
                .Select(rootId => $"{RootCheckPrefix}{rootId}").ToHashSet(StringComparer.Ordinal);
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var shortfalls = new Dictionary<string, long>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var drives = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var (id, directory) in roots.Select(r => ($"{RootCheckPrefix}{r.Id}", r.Path)).Append(("config", paths.ConfigDir)))
            {
                string? probe = null;
                var online = false;
                var probedAt = DateTime.UtcNow;
                try
                {
                    // An empty folder that should hold files is the mount point of a share that dropped off.
                    online = await RootAvailability.IsOnlineAsync(directory, rootsWithFiles.Contains(id), ct);
                    if (!online) throw new IOException();
                    if (writeProbe.WriteDue(directory, probedAt))
                    {
                        HealthPaths.Resolve(directory, ".maki-health-check");
                        probe = Path.Combine(directory, $".maki-health-{Guid.NewGuid():N}.tmp");
                        await using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            await stream.WriteAsync(new byte[] { 1 }, ct);
                        File.Delete(probe);
                        if (id != "config" && !FileNameSanitizer.LongNamesFit(directory))
                        {
                            FileNameSanitizer.UseShortNames();
                        }

                        writeProbe.RecordWrite(directory, true, probedAt);
                    }
                    Add(id, "storage", "healthy", "health.check.writable", new { path = directory });
                }
                catch
                {
                    writeProbe.RecordWrite(directory, false, probedAt);
                    Add(id, "storage", "error", "health.check.notWritable", new { path = directory, offline = !online },
                        id.StartsWith(RootCheckPrefix, StringComparison.Ordinal) ? RootFolderSettings : "/settings");
                }
                finally { if (probe != null) { try { File.Delete(probe); } catch { } } }
                // Asking a share that does not answer for its free space would hang this run as well.
                if (RootAvailability.IsStalled(directory)) continue;
                try
                {
                    var full = Path.GetFullPath(directory);
                    var allDrives = DriveInfo.GetDrives();
                    var mount = Maki.Core.Storage.DiskSpace.LongestMount(full, allDrives.Select(d => d.Name),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                    var drive = allDrives.FirstOrDefault(d => d.Name == mount);
                    if (drive == null || !drives.Add(drive.Name)) continue;
                    var gib = drive.AvailableFreeSpace / Math.Pow(1024, 3);
                    var percent = 100.0 * drive.AvailableFreeSpace / drive.TotalSize;
                    var status = gib < options.ErrorGiB || percent < options.ErrorPercent ? "error" : gib < options.WarningGiB || percent < options.WarningPercent ? "warning" : "healthy";
                    if (id.StartsWith(RootCheckPrefix, StringComparison.Ordinal) && status != "healthy")
                        shortfalls[drive.Name] = Shortfall(drive.AvailableFreeSpace, drive.TotalSize, options);
                    Add($"disk:{drive.Name}", "storage", status, "health.check.diskFree", new
                    {
                        drive = drive.Name,
                        gib = Math.Round(gib, 1),
                        percent = Math.Round(percent, 1),
                    }, RootFolderSettings);
                }
                catch { Add($"disk:{id}", "storage", "unavailable", "health.check.diskUnavailable", url: RootFolderSettings); }
            }
            if (ConfigFolderChecks.NetworkFileSystem(paths.ConfigDir) is { } share)
                Add("config-share", "storage", "warning", "health.check.configOnShare", new { path = paths.ConfigDir, share });
            var disabled = await availability.DisabledAsync(ct);
            var needsFlare = sources.All.Any(s => !disabled.Contains(s.Name) && s.Capabilities.HasFlag(SourceCapabilities.NeedsFlareSolverr));
            await Probe("FlareSolverr", SettingKeys.FlareSolverrUrl, null, needsFlare,
                (url, _, token) => services.GetRequiredService<FlareSolverrClient>().PingAsync(url, token));
            var browserSources = sources.All
                .Where(s => !disabled.Contains(s.Name) && s.Capabilities.HasFlag(SourceCapabilities.NeedsBrowser))
                .Select(s => s.DisplayName).ToList();
            if (browserSources.Count > 0)
            {
                // The Docker image ships the browser, so this only ever says something on a native build.
                var browser = services.GetRequiredService<Maki.Sources.Common.BrowserInstaller>();
                if (browser.IsInstalled())
                    Add("browser", "system", "healthy", "health.check.browserInstalled");
                else if (browser.State == Maki.Sources.Common.BrowserInstallState.Installing)
                    Add("browser", "system", "pending", "health.check.browserInstalling", new { percent = browser.Percent ?? 0 });
                else if (browser.State == Maki.Sources.Common.BrowserInstallState.Failed)
                    Add("browser", "system", "error", "health.check.browserFailed");
                else
                    Add("browser", "system", "pending", "health.check.browserMissing",
                        new { sources = string.Join(", ", browserSources) });
            }
            try
            {
                if (await UpscalerRowAsync(ct) is { } upscaler)
                    Add(UpscalerCheckId, "system", upscaler.Status, upscaler.Key, upscaler.Args, "/settings?tab=library&s=upscaling");
                if (services.GetService<UpscaleSetup>() is { } setup)
                    await setup.CheckNewGpusAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            var indexer = await IndexerSettingsStore.LoadAsync(settings, ct);
            var indexerKeys = IndexerSettingsStore.KeysFor(indexer.Backend);
            await Probe("indexer", indexerKeys.Url, indexerKeys.ApiKey, false,
                (url, key, token) => services.GetRequiredService<IndexerRegistry>().For(indexer.Backend)
                    .PingAsync(indexer with { Url = url, ApiKey = key! }, token),
                "indexer", indexer.Backend.DisplayName());
            await Probe("Kavita", SettingKeys.KavitaUrl, SettingKeys.KavitaApiKey, false,
                (url, key, token) => services.GetRequiredService<Maki.Core.Kavita.KavitaClient>().PingAsync(url, key!, token));
            var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
            await Probe("downloadclient", SettingKeys.DownloadClientUrl, null, false,
                async (url, _, token) =>
                {
                    await services.GetRequiredService<TorrentClientRegistry>().For(client.Kind).PingAsync(client with { Url = url }, token);
                    return true;
                }, "downloadclient", client.Kind.DisplayName());
            try
            {
                var latest = BackupService.NewestBackupUtc(paths);
                var scheduled = await settings.GetAsync(SettingKeys.BackupScheduled, ct) == "true";
                var (status, key) = BackupCheck(latest, DateTime.UtcNow, options.BackupDays, scheduled);
                Add("backup", "system", status, key,
                    key == "health.check.lastBackup" ? new { at = latest } : null,
                    "/settings?tab=system&s=backup");
            }
            catch { Add("backup", "system", "unavailable", "health.check.backupUnreadable"); }
            var failedNow = DateTime.UtcNow;
            var failed = await Maki.Api.Jobs.HousekeepingJob
                .RecentFailures(db.DownloadQueue, failedNow, failedNow.AddDays(-30)).CountAsync(ct);
            var operationCount = await db.HealthOperations.CountAsync(ct);
            var openOperations = await db.HealthOperations
                .CountAsync(o => o.Status != "completed" && o.Status != "failed" && o.Status != "cancelled", ct);
            foreach (var root in roots)
            {
                var fingerprint = $"{operationCount}:{openOperations}:{root.Path}";
                var measuredAt = DateTime.UtcNow;
                try
                {
                    var size = writeProbe.CachedStaging(root.Id, fingerprint, openOperations > 0, measuredAt);
                    if (size is null)
                    {
                        if (RootAvailability.IsStalled(root.Path)) throw new IOException();
                        var stage = HealthPaths.Resolve(root.Path, ".maki/health");
                        long measured = 0;
                        if (Directory.Exists(stage))
                            foreach (var candidate in HealthPaths.Archives(stage)) measured += new FileInfo(candidate).Length;
                        writeProbe.RecordStaging(root.Id, fingerprint, measured, measuredAt);
                        size = measured;
                    }
                    Add($"staging:{root.Id}", "storage", "healthy", "health.check.repairStaging",
                        new { root = root.Id, mib = Math.Round(size.Value / 1048576.0, 1) }, "/health?tab=repairs");
                }
                catch
                {
                    writeProbe.RecordStaging(root.Id, fingerprint, null, measuredAt);
                    Add($"staging:{root.Id}", "storage", "unavailable",
                        "health.check.repairStagingUnreadable", new { root = root.Id });
                }
            }
            Add("downloads", "downloads", failed > 0 ? "warning" : "healthy",
                "health.check.failedDownloads", new { count = failed }, "/activity");
            try
            {
                // Pending rather than a warning: the measurement job works through these on its own
                // and there is nothing for anyone to do about them.
                var unmeasured = await ChapterFileMeasureService.CountPendingAsync(db, ct);
                if (unmeasured > 0)
                    Add(UnmeasuredFilesId, "library", "pending", "health.check.unmeasuredFiles", new { count = unmeasured });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            try
            {
                // Both live under their root folder, so they only matter once that drive runs low.
                var mounts = shortfalls.Count > 0 ? DriveInfo.GetDrives().Select(d => d.Name).ToList() : [];
                Dictionary<string, long> ByDrive(IEnumerable<(string RootPath, long Bytes)> sizes)
                {
                    var result = new Dictionary<string, long>(shortfalls.Comparer);
                    foreach (var (rootPath, bytes) in sizes)
                    {
                        if (Maki.Core.Storage.DiskSpace.LongestMount(Path.GetFullPath(rootPath), mounts, pathComparison) is not { } mount) continue;
                        result[mount] = result.GetValueOrDefault(mount) + bytes;
                    }
                    return result;
                }

                var (trashBytes, trashFiles) = await UpgradeTrashService.SizeAsync(db, ct);
                if (trashFiles > 0)
                {
                    var upgradeOptions = await UpgradeOptions.LoadAsync(settings, ct);
                    var trashStatus = "healthy";
                    if (shortfalls.Count > 0)
                    {
                        var bySeries = await UpgradeTrashService.BytesBySeriesAsync(db, ct);
                        var seriesIds = bySeries.Keys.ToList();
                        var seriesRoots = await db.Series.IgnoreQueryFilters().AsNoTracking()
                            .Where(s => seriesIds.Contains(s.Id)).Select(s => new { s.Id, s.RootFolderId }).ToListAsync(ct);
                        var rootPaths = roots.ToDictionary(r => r.Id, r => r.Path);
                        trashStatus = ReclaimStatus(ByDrive(seriesRoots
                            .Where(s => rootPaths.ContainsKey(s.RootFolderId))
                            .Select(s => (rootPaths[s.RootFolderId], bySeries[s.Id]))), shortfalls);
                    }
                    Add(UpgradeTrashId, "storage", trashStatus, "health.check.upgradeTrash", new
                    {
                        gib = Math.Round(trashBytes / Math.Pow(1024, 3), 2),
                        files = trashFiles,
                        days = upgradeOptions.TrashRetentionDays,
                    }, "/activity?tab=upgrades");
                }

                var (binBytes, binFiles) = await RecycleBinService.SizeAsync(db, ct);
                if (binFiles > 0)
                {
                    var binStatus = "healthy";
                    if (shortfalls.Count > 0)
                    {
                        var byRoot = await db.RecycleBin.IgnoreQueryFilters().AsNoTracking()
                            .GroupBy(e => e.RootPath).Select(g => new { g.Key, Bytes = g.Sum(e => e.Size) }).ToListAsync(ct);
                        binStatus = ReclaimStatus(ByDrive(byRoot.Select(r => (r.Key, r.Bytes))), shortfalls);
                    }
                    Add(RecycleBinId, "storage", binStatus, "health.check.recycleBin", new
                    {
                        gib = Math.Round(binBytes / Math.Pow(1024, 3), 2),
                        files = binFiles,
                        days = await RecycleBin.RetentionDaysAsync(settings, ct),
                    }, "/settings?tab=library&s=recycle-bin");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            var queue = services.GetRequiredService<DownloadQueueService>();
            // Pending, not a warning: a cooldown is the app throttling itself and ends on its own,
            // so it must not announce or count toward the badge. Sources not cooling down get no row.
            foreach (var source in sources.All)
                if (queue.CooldownRemaining(source.Name) > TimeSpan.Zero)
                    Add($"cooldown:{source.Name}", "downloads", "pending", "health.check.coolingDown",
                        new { source = source.Name }, "/activity");
            try
            {
                var scheduler = await schedulerFactory.GetScheduler(ct);
                var running = scheduler.IsStarted && !scheduler.InStandbyMode;
                Add("scheduler", "system", running ? "healthy" : "warning",
                    running ? "health.check.schedulerRunning" : "health.check.schedulerPaused");
                var reachable = await db.Database.CanConnectAsync(ct);
                var newer = reachable
                    ? NewerMigrations(await db.Database.GetAppliedMigrationsAsync(ct), db.Database.GetMigrations())
                    : [];
                // Startup keeps running on a database a newer build wrote, so this row is the warning admins see.
                if (newer.Count > 0)
                    Add("database", "system", "error", "health.check.databaseNewer",
                        new { latest = newer[^1] }, "/settings?tab=system&s=backup");
                else
                    Add("database", "system", reachable ? "healthy" : "unavailable",
                        reachable ? "health.check.databaseCurrent" : "health.check.diagnosticsUnavailable");
                if (MigrationErrorMarker.Exists(paths.ConfigDir, DateTime.UtcNow))
                {
                    if (MigrationErrorMarker.Read(paths.ConfigDir, DateTime.UtcNow) is { } migrationError)
                        Add("migration-history", "system", "warning", "health.check.migrationFailedDetail",
                            new { error = migrationError });
                    else
                        Add("migration-history", "system", "warning", "health.check.migrationFailed");
                }
            }
            catch { Add("database", "system", "unavailable", "health.check.diagnosticsUnavailable"); }
            var old = await db.HealthChecks.Where(c => c.Category != "job").ToListAsync(ct);
            var knownConnections = old.Where(r => r.Id.StartsWith(NotificationCheckPrefix, StringComparison.Ordinal))
                .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            try
            {
                var connections = await db.Notifications.AsNoTracking()
                    .Where(n => n.Enabled)
                    .Select(n => new { n.Id, n.Name, n.ConsecutiveFailures })
                    .ToListAsync(ct);
                foreach (var connection in connections)
                {
                    var id = $"{NotificationCheckPrefix}{connection.Id}";
                    var failing = connection.ConsecutiveFailures >= NotificationDeliveryHealth.FailingThreshold;
                    if (!failing && !knownConnections.Contains(id)) continue;
                    Add(id, "connections", failing ? "warning" : "healthy",
                        failing ? "health.check.notificationFailing" : "health.check.notificationDelivering",
                        new { name = connection.Name, count = connection.ConsecutiveFailures }, "/settings?tab=integrations&s=notifications");
                }

                var current = connections.Select(c => $"{NotificationCheckPrefix}{c.Id}").ToHashSet(StringComparer.Ordinal);
                foreach (var gone in old.Where(r => knownConnections.Contains(r.Id) && !current.Contains(r.Id)).ToList())
                {
                    db.HealthChecks.Remove(gone);
                    old.Remove(gone);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            await CheckSuwayomiAsync();
            var lookAgain = false;
            var recovered = false;
            foreach (var check in checks)
            {
                var row = old.FirstOrDefault(r => r.Id == check.Id);
                if (row == null) { row = new() { Id = check.Id }; db.HealthChecks.Add(row); old.Add(row); }
                // A folder that is back: what its last scan called missing was only out of reach.
                if (check.Id.StartsWith(RootCheckPrefix, StringComparison.Ordinal) && IsOffline(row.ParamsJson) && !IsOffline(check.ParamsJson))
                {
                    if (!recovered)
                    {
                        recovered = true;
                        // A move or a swap cut off while this share was away is settled before anybody rescans or scans it.
                        var logger = services.GetService<ILogger<MoveJournal>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MoveJournal>.Instance;
                        try { await MoveJournal.RecoverAsync(db, paths, logger, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Could not recover interrupted file moves"); }
                        try { await SwapJournal.RecoverAsync(db, paths, logger, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Could not recover interrupted file swaps"); }
                    }

                    var rootId = int.Parse(check.Id.AsSpan(RootCheckPrefix.Length), System.Globalization.CultureInfo.InvariantCulture);
                    // With automatic scanning off only the files on hold are looked at, or the page would
                    // offer to clear the records of files that are back.
                    var held = asked || options.AutomaticScanning ? [] : await db.HealthFiles
                        .Where(f => !f.Removed && f.RootFolderId == rootId
                            && db.HealthFindings.Any(i => i.FileId == f.Id && i.Version == f.Version && i.Kind == "missing" && i.State == "open"))
                        .Select(f => f.Id).ToArrayAsync(ct);
                    if (asked || options.AutomaticScanning) db.HealthScans.Add(new() { RootFolderId = rootId });
                    else if (held.Length > 0) db.HealthScans.Add(new() { FileIdsJson = JsonSerializer.Serialize(held) });
                    lookAgain |= asked || options.AutomaticScanning || held.Length > 0;
                }
                row.Category = check.Category;
                row.MessageKey = check.MessageKey;
                row.ParamsJson = check.ParamsJson;
                row.Message = string.Empty;
                row.Url = check.Url;
                var announced = row.NotifiedStatus;
                if (HealthTransitions.Observe(row, check.Status, check.Connectivity, DateTime.UtcNow))
                    await NotifyAsync(row, !HealthTransitions.IsIssue(check.Status), announced, ct);
            }
            foreach (var legacyRow in old.Where(r => r.Id is "qBittorrent" or "Prowlarr").ToList())
                db.HealthChecks.Remove(legacyRow);
            foreach (var cooled in old.Where(r => r.Id.StartsWith("cooldown:", StringComparison.Ordinal) && !checks.Any(c => c.Id == r.Id)).ToList())
                db.HealthChecks.Remove(cooled);
            if (!checks.Any(c => c.Id == "migration-history") && old.FirstOrDefault(r => r.Id == "migration-history") is { } migrationRow)
                db.HealthChecks.Remove(migrationRow);
            if (!checks.Any(c => c.Id == UnmeasuredFilesId) && old.FirstOrDefault(r => r.Id == UnmeasuredFilesId) is { } measuredRow)
                db.HealthChecks.Remove(measuredRow);
            if (!checks.Any(c => c.Id == UpgradeTrashId) && old.FirstOrDefault(r => r.Id == UpgradeTrashId) is { } trashRow)
                db.HealthChecks.Remove(trashRow);
            if (!checks.Any(c => c.Id == RecycleBinId) && old.FirstOrDefault(r => r.Id == RecycleBinId) is { } binRow)
                db.HealthChecks.Remove(binRow);
            if (!checks.Any(c => c.Id == UpscalerCheckId) && old.FirstOrDefault(r => r.Id == UpscalerCheckId) is { } upscalerRow)
                db.HealthChecks.Remove(upscalerRow);
            if (!checks.Any(c => c.Id == "library-check"))
                foreach (var row in old.Where(r => r.Id.StartsWith("legacy:") && !checks.Any(c => c.Id == r.Id) && r.Status != "healthy"))
                {
                    // Still failing, now counted in its source's row. Announcing it as recovered
                    // would send one false all-clear per series the moment a site goes down.
                    // Same the other way: an outage row whose count fell under the threshold has
                    // its remaining failures back on their own rows, so the site has not recovered.
                    if (folded.Contains(row.Id) || stillFailingSources.Contains(row.Id))
                    {
                        // The row is what remembers "for good", and a source can go back and forth here for days.
                        if (HealthTransitions.HiddenForGood(row)) row.Status = row.NotifiedStatus = "healthy";
                        else db.HealthChecks.Remove(row);
                        continue;
                    }
                    HealthTransitions.Settle(row, "healthy", DateTime.UtcNow);
                    var announced = row.NotifiedStatus;
                    row.Status = row.NotifiedStatus = "healthy";
                    row.ChangedAt = row.CheckedAt = DateTime.UtcNow;
                    await NotifyAsync(row, true, announced, ct);
                }
            // A job's row is only looked at when the job runs, which may be days after its week is over.
            var over = DateTime.UtcNow;
            foreach (var row in await db.HealthChecks.Where(c => c.Acknowledged && c.HiddenUntil <= over).ToListAsync(ct))
                HealthTransitions.Show(row);
            await db.SaveChangesAsync(ct);
            if (lookAgain) HealthWorker.Wake();

            // Only while a Suwayomi source is in use: an add-on nobody switched on gets no rows at all,
            // and one switched off again takes its rows with it. One call answers both questions, since
            // listing the sources needs the server up and the credentials accepted. A source whose
            // extension is gone warns here; sync writes the mapping's own LastError, never this.
            async Task CheckSuwayomiAsync()
            {
                var inUse = sources.All.OfType<SuwayomiSource>()
                    .Where(s => !disabled.Contains(s.Name, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                var knownMissing = old.Where(r => r.Id.StartsWith(SuwayomiMissingPrefix, StringComparison.Ordinal))
                    .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
                if (inUse.Count == 0)
                {
                    foreach (var stale in old.Where(r => r.Id == SuwayomiCheckId || knownMissing.Contains(r.Id)).ToList())
                    {
                        db.HealthChecks.Remove(stale);
                        old.Remove(stale);
                    }

                    return;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                HashSet<string> installed;
                try
                {
                    installed = (await services.GetRequiredService<SuwayomiClient>().ListSourcesAsync(timeout.Token, probe: true))
                        .Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch
                {
                    // Unknown is not missing: the rows from the last answer stay as they were.
                    Add(SuwayomiCheckId, "connections", "error", "health.check.connectionFailed",
                        new { service = SuwayomiCheckId }, SuwayomiLink, true);
                    return;
                }

                Add(SuwayomiCheckId, "connections", "healthy", "health.check.connected",
                    new { service = SuwayomiCheckId }, SuwayomiLink, true);
                var current = new HashSet<string>(StringComparer.Ordinal);
                foreach (var source in inUse)
                {
                    var id = SuwayomiMissingPrefix + source.SourceId;
                    current.Add(id);
                    var missing = !installed.Contains(source.SourceId);
                    if (!missing && !knownMissing.Contains(id)) continue;
                    Add(id, "connections", missing ? "warning" : "healthy",
                        missing ? "health.check.suwayomiSourceMissing" : "health.check.suwayomiSourceInstalled",
                        new { source = source.DisplayName }, SuwayomiLink);
                }

                foreach (var gone in old.Where(r => knownMissing.Contains(r.Id) && !current.Contains(r.Id)).ToList())
                {
                    db.HealthChecks.Remove(gone);
                    old.Remove(gone);
                }
            }

            async Task Probe(string name, string urlKey, string? secretKey, bool required,
                Func<string, string?, CancellationToken, Task<bool>> ping, string? section = null, string? label = null)
            {
                var service = label ?? name;
                var link = name == "Kavita"
                    ? "/settings?tab=integrations&s=kavita"
                    : $"/settings?tab=downloads&s={section ?? name.ToLowerInvariant()}";
                var url = await settings.GetAsync(urlKey, ct);
                var secret = secretKey == null ? null : await settings.GetAsync(secretKey, ct);
                if (string.IsNullOrWhiteSpace(url))
                {
                    // Clearing the URL is how an optional service is switched off, so a key left behind is not a problem.
                    Add(name, "connections", required ? "warning" : "disabled",
                        "health.check.notConfigured", new { service }, link);
                    return;
                }
                if (secretKey != null && string.IsNullOrWhiteSpace(secret))
                {
                    Add(name, "connections", "warning", "health.check.incompleteConfig",
                        new { service }, link);
                    return;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var ok = false;
                try { ok = await ping(url, secret, timeout.Token).WaitAsync(timeout.Token); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { }
                if (ok && name == "Kavita" && await services.GetRequiredService<KavitaUserResolver>().ChosenAccountGoneAsync(ct))
                {
                    Add(name, "connections", "warning", "health.check.kavitaAccountGone", null, link);
                    return;
                }
                Add(name, "connections", ok ? "healthy" : "error",
                    ok ? "health.check.connected" : "health.check.connectionFailed",
                    new { service }, link, true);
            }
        }
        finally { gate.Exit(); }
        return true;
    }

    /// <summary>A check another job runs on its own schedule, recorded through <see cref="RecordAsync"/>.</summary>
    public record ExternalCheck(string Id, string Category, string Status, string MessageKey, object? Args, string? Url);

    /// <summary>
    /// Writes checks a job ran on its own schedule (custom sources, whose probes don't fit this
    /// refresh's 15-minute tick), announcing a change of state like every other row. Rows under
    /// <paramref name="prefix"/> that are neither reported nor in <paramref name="keep"/> are removed.
    /// </summary>
    public async Task RecordAsync(string prefix, IReadOnlyList<ExternalCheck> checks, IReadOnlySet<string> keep, CancellationToken ct)
    {
        var rows = await db.HealthChecks.Where(r => r.Id.StartsWith(prefix)).ToListAsync(ct);
        foreach (var check in checks)
        {
            var row = rows.FirstOrDefault(r => r.Id == check.Id);
            if (row == null) { row = new() { Id = check.Id }; db.HealthChecks.Add(row); rows.Add(row); }
            row.Category = check.Category;
            row.MessageKey = check.MessageKey;
            row.ParamsJson = check.Args is null ? null : JsonSerializer.Serialize(check.Args);
            row.Message = string.Empty;
            row.Url = check.Url;
            var announced = row.NotifiedStatus;
            if (HealthTransitions.Observe(row, check.Status, false, DateTime.UtcNow))
                await NotifyAsync(row, !HealthTransitions.IsIssue(check.Status), announced, ct);
        }

        foreach (var gone in rows.Where(r => !keep.Contains(r.Id) && checks.All(c => c.Id != r.Id)).ToList())
            db.HealthChecks.Remove(gone);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// One check changed state. The inbox row stores the check's own key and values and is worded
    /// per reader; the Discord copy renders once, in the instance's language. A check hidden for good
    /// only gets its line in the history.
    /// </summary>
    private async Task NotifyAsync(HealthCheckRecord row, bool recovered, string? from, CancellationToken ct)
    {
        var level = row.Status == "error" ? NotificationLevel.Error
            : recovered ? NotificationLevel.Info
            : NotificationLevel.Warning;

        // A row written before the checks were keyed still has its English, and a check whose key
        // this build does not know still has an id worth naming.
        var locale = await locales.DefaultAsync(ct);
        var detail = row.MessageKey is { Length: > 0 } key
            ? localizer.GetFor(locale, key, WordedKeys(HealthParams(row.ParamsJson), k => localizer.GetFor(locale, k)))
            : row.Message;

        var title = localizer.GetFor(locale, recovered ? "notify.health.recovered.title" : "notify.health.issue.title");
        var body = recovered
            ? localizer.GetFor(locale, "notify.health.recovered.body", new { detail })
            : detail;

        // The check's own key and values, worded per reader like the inbox row, so the audit trail
        // names the problem instead of the check's id. The page shows the move from one status to
        // the other beside it.
        db.HealthHistory.Add(new()
        {
            Kind = "transition",
            MessageKey = "health.history.transition",
            ParamsJson = JsonSerializer.Serialize(new
            {
                check = row.Id,
                from,
                status = row.Status,
                detailKey = row.MessageKey,
                detailParams = row.ParamsJson,
                detailMessage = row.Message,
            }),
        });
        if (HealthTransitions.HiddenForGood(row)) return;
        notifications.Dispatch(NotificationEventType.HealthIssue,
            new(NotificationEventType.HealthIssue, title, body, Level: level));
        inbox.Raise(
            InboxEventType.HealthIssue,
            new InboxMessage(
                Key: recovered ? "inbox.health.recovered" : "inbox.health.issue",
                Params: InboxDetailArgs(row),
                Level: level,
                Url: "/health"),
            InboxAudience.Admins);
    }

    /// <summary>
    /// The inbox row's parameters: the check's message key (or its English, on a row from before the
    /// checks were keyed) as <c>detail</c>, and the check's own values under a <c>detail.</c> prefix.
    /// <see cref="Localization.InboxRenderer"/> renders the detail per reader from those. Prefixed
    /// because the renderer owns <c>{series}</c>, and a check's own <c>{series}</c> would otherwise be
    /// replaced with the inbox's.
    /// </summary>
    private static Dictionary<string, object?> InboxDetailArgs(HealthCheckRecord row)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["detail"] = row.MessageKey ?? row.Message,
        };
        foreach (var (name, value) in HealthParams(row.ParamsJson))
        {
            args[$"detail.{name}"] = value;
        }

        return args;
    }

    /// <summary>
    /// Values for a keyed health message. Never throws: a row whose parameters cannot be read still
    /// has a message worth showing, with its placeholders unfilled.
    /// </summary>
    public static Dictionary<string, object?> HealthParams(string? json)
    {
        var into = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return into;

        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                into[property.Name] = Localization.InboxRenderer.ParamValue(property.Value);
            }
        }
        catch (JsonException)
        {
        }

        return into;
    }

    /// <summary>
    /// The server upscaling row's values that are catalogue keys (a reason, a GPU with no name yet), worded by
    /// <paramref name="word"/>. Stored as keys because the row is read later, in the reader's language.
    /// </summary>
    public static Dictionary<string, object?> WordedKeys(Dictionary<string, object?> values, Func<string, string> word)
    {
        foreach (var name in new[] { "reason", "device" })
        {
            if (values.GetValueOrDefault(name) is string value && WordedValues.Contains(value))
                values[name] = word(value);
        }
        return values;
    }

    /// <summary>The server upscaling row, while the tier is on and OpenVINO ships for this platform. Reads; never probes.</summary>
    private async Task<(string Status, string Key, object? Args)?> UpscalerRowAsync(CancellationToken ct)
    {
        if (services.GetService<UpscaleEngines>() is not { } engines) return null;
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled) return null;
        var status = engines.Status(options, services.GetRequiredService<UpscaleModelCatalog>(), services.GetRequiredService<UpscaleModelStore>());
        return status.OpenVino ? UpscalerCheck(options.Device, status) : null;
    }

    /// <summary>
    /// The first that applies: the GPU runtime installing or failed, a GPU at work, a GPU the device setting would use
    /// that cannot be used, OpenVINO at work on the CPU, OpenVINO crashed in a test run. Else no row. A GPU turned off
    /// with <c>MAKI_UPSCALE_GPU=0</c> is the admin's choice and gets no warning.
    /// </summary>
    internal static (string Status, string Key, object? Args)? UpscalerCheck(string device, UpscaleEngineStatus status)
    {
        if (status.GpuRuntime is { State: "installing" } installing)
            return ("pending", "health.check.upscalerRuntimeInstalling", new { percent = installing.Percent ?? 0 });
        if (status.GpuRuntime is { State: "failed" } failed)
            return ("warning", "health.check.upscalerRuntimeFailed", new { reason = RuntimeReasonKey(failed.Problem) });
        if (status.Models.FirstOrDefault(m => m.Choice.Kind == UpscaleEngineKind.OpenVinoGpu) is { } onGpu)
            return ("healthy", "health.check.upscalerGpu", new { device = UpscaleGpu.DisplayName(onGpu.Choice.DeviceName) });
        if (device != "cpu"
            && status.Gpus.FirstOrDefault(g => g.Problem is { } p && p != UpscaleGpu.Disabled && UsedBy(device, g.Kind)) is { } unusable)
            return ("warning", "health.check.upscalerGpuUnusable", new
            {
                device = unusable.Name is { } name ? UpscaleGpu.DisplayName(name)
                    : unusable.Kind == UpscaleGpuDevice.Integrated ? "health.check.upscalerDevice.integrated"
                    : "health.check.upscalerDevice.discrete",
                reason = GpuReasonKey(unusable.Problem),
            });
        if (status.Models.Any(m => m.Choice.Kind == UpscaleEngineKind.OpenVinoCpu))
            return ("healthy", "health.check.upscalerOpenVino", null);
        if (status.Fallback)
            return ("warning", "health.check.upscalerFallback", null);
        return null;
    }

    /// <summary>Whether the device setting would use a GPU of <paramref name="kind"/>: Automatic only takes a discrete one.</summary>
    private static bool UsedBy(string device, string kind) => device switch
    {
        "gpu:integrated" => kind == UpscaleGpuDevice.Integrated,
        _ => kind == UpscaleGpuDevice.Discrete,
    };

    private static string GpuReasonKey(string? code) => code switch
    {
        UpscaleGpu.NoAccess => "health.check.upscalerReason.noAccess",
        UpscaleGpu.NoDriver => "health.check.upscalerReason.noDriver",
        UpscaleGpu.Crashed => "health.check.upscalerReason.crashed",
        UpscaleProbe.TimedOut => "health.check.upscalerReason.timedOut",
        UpscaleProbe.WrongOutput => "health.check.upscalerReason.wrongOutput",
        _ => "health.check.upscalerReason.failed",
    };

    private static string RuntimeReasonKey(string? code) => code switch
    {
        GpuRuntime.NoSpace => "health.check.upscalerReason.noSpace",
        GpuRuntime.Checksum => "health.check.upscalerReason.checksum",
        GpuRuntime.UnpackFailed => "health.check.upscalerReason.unpackFailed",
        GpuRuntime.RuntimeNotLoadable => "health.check.upscalerReason.runtimeNotLoadable",
        GpuRuntime.ReleaseUnavailable => "health.check.upscalerReason.releaseUnavailable",
        _ => "health.check.upscalerReason.downloadFailed",
    };
}

