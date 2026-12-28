using System.Globalization;
using Maki.Core.Paths;
using Maki.Api.Localization;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class HealthWorker(IServiceScopeFactory scopes, ILogger<HealthWorker> logger,
    Maki.Api.Jobs.ArtifactBuildGate? buildGate = null) : BackgroundService
{
    internal static readonly TimeSpan BusyInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The pass interval with no scan queued, no repair downloading and nothing new to analyse. Four
    /// passes a minute were 20 to 25 queries and a <c>Directory.Exists</c> per root, which can keep
    /// a NAS array from spinning down. A queued scan does not wait for it: see <see cref="Wake"/>.
    /// </summary>
    internal static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(60);

    private static readonly SemaphoreSlim Wakeup = new(0, 1);

    /// <summary>Starts the next pass now. Call after queueing a scan.</summary>
    public static void Wake()
    {
        try
        {
            Wakeup.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake is already pending.
        }
    }

    /// <summary>
    /// How often a scan may fail before it is given up. The oldest scan runs first, so one that can never finish held
    /// back every later one for good, and a busy database is worth another try.
    /// </summary>
    internal const int ScanTries = 3;

    private readonly Dictionary<int, int> _failedScans = [];

    private bool ScanGivenUp(int id)
    {
        var tries = _failedScans[id] = _failedScans.GetValueOrDefault(id) + 1;
        return tries >= ScanTries && _failedScans.Remove(id);
    }

    internal static Task FailAsync(MakiDbContext db, int scanId, string error, CancellationToken ct) =>
        db.HealthScans.Where(s => s.Id == scanId && (s.Status == "pending" || s.Status == "running"))
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, "failed")
                .SetProperty(s => s.Error, error)
                .SetProperty(s => s.FinishedAt, DateTime.UtcNow), ct);

    private bool _zoneWarned;

    /// <summary>Repairs with a new copy that waits for somebody, for <see cref="HealthOperationService.PlaceMissingAsync"/>.</summary>
    private readonly Dictionary<int, DateTime> _repairsLeft = [];

    /// <summary>
    /// The configured scan time zone, or the host's own when that id is unknown here. Options can be
    /// saved on one host and restored onto another with a different zone database, and a throw would
    /// stop every scan on the pass.
    /// </summary>
    private TimeZoneInfo ResolveZone(string? id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id ?? TimeZoneInfo.Local.Id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (!_zoneWarned)
            {
                _zoneWarned = true;
                logger.LogWarning("Health scan time zone {Zone} is not known on this host, using the host's own", id);
            }

            return TimeZoneInfo.Local;
        }
    }

    internal static readonly TimeSpan BaselineMargin = TimeSpan.FromHours(1);

    internal static IQueryable<ChapterFile> UnanalysedSince(MakiDbContext db, DateTime baseline) =>
        db.ChapterFiles.Where(f => f.DateAdded >= baseline &&
            !db.HealthFiles.Any(h => h.ChapterFileId == f.Id && !h.Removed && h.AnalyzedAt >= f.DateAdded));

    /// <summary>
    /// Moves the incremental baseline up to the oldest file still waiting for its first analysis, or
    /// to the newest file once none is. Without it every file added since the feature first ran is
    /// probed against the inventory on every pass for as long as the library exists.
    /// <para>
    /// The move never passes <see cref="BaselineMargin"/> before <paramref name="now"/>: a download
    /// stamps DateAdded before it measures and commits later, and a restored or renamed file keeps
    /// its old DateAdded, so a row can land below the newest one already seen.
    /// </para>
    /// </summary>
    internal static async Task<DateTime> AdvanceBaselineAsync(
        MakiDbContext db, IAppSettings settings, DateTime baseline, DateTime now, CancellationToken ct)
    {
        var next = await UnanalysedSince(db, baseline).MinAsync(f => (DateTime?)f.DateAdded, ct)
                   ?? await db.ChapterFiles.Where(f => f.DateAdded >= baseline).MaxAsync(f => (DateTime?)f.DateAdded, ct);
        if (next is not { } moved)
        {
            return baseline;
        }

        var utc = DateTime.SpecifyKind(moved, DateTimeKind.Utc);
        var ceiling = DateTime.SpecifyKind(now, DateTimeKind.Utc) - BaselineMargin;
        if (utc > ceiling)
        {
            utc = ceiling;
        }

        if (utc <= baseline)
        {
            return baseline;
        }

        await settings.SetAsync(SettingKeys.HealthIncrementalSince, utc.ToString("O"), ct);
        return utc;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var busy = true;
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var settings = scope.ServiceProvider.GetRequiredService<IAppSettings>();
                var options = JsonSerializer.Deserialize<HealthOptions>(await settings.GetAsync(SettingKeys.HealthOptions, stoppingToken) ?? "{}", HealthScanService.Json) ?? new();
                var baselineText = await settings.GetAsync(SettingKeys.HealthIncrementalSince, stoppingToken);
                if (baselineText == null)
                {
                    baselineText = DateTime.UtcNow.ToString("O");
                    await settings.SetAsync(SettingKeys.HealthIncrementalSince, baselineText, stoppingToken);
                }
                var baseline = DateTime.Parse(baselineText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                var arrivals = false;
                if (options.AutomaticScanning)
                {
                    var zone = ResolveZone(options.TimeZone);
                    var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
                    var date = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (local.Hour >= options.ScanHour && await settings.GetAsync(SettingKeys.HealthLastScheduled, stoppingToken) != date)
                    {
                        db.HealthScans.Add(new());
                        await db.SaveChangesAsync(stoppingToken);
                        await settings.SetAsync(SettingKeys.HealthLastScheduled, date, stoppingToken);
                    }
                    // Imports and downloads change ChapterFile.DateAdded or add a new row.
                    // A scan skips a series while it has queue rows in flight and an offline root cannot
                    // be read at all, so neither would ever move AnalyzedAt and the same scan would be
                    // queued again on every pass. The roots are only touched when something is waiting.
                    var unanalysed = UnanalysedSince(db, baseline);
                    arrivals = await unanalysed.AnyAsync(stoppingToken);
                    var onlineRoots = new List<int>();
                    foreach (var root in !arrivals ? [] : await db.RootFolders.Select(r => new { r.Id, r.Path }).ToListAsync(stoppingToken))
                        if (await RootAvailability.IsOnlineAsync(root.Path, holdsFiles: true, stoppingToken)) onlineRoots.Add(root.Id);
                    var series = !arrivals ? [] : await unanalysed
                        .Where(f => db.Series.Any(s => s.Id == f.SeriesId && onlineRoots.Contains(s.RootFolderId)))
                        .Where(f => !db.DownloadQueue.Any(q => q.SeriesId == f.SeriesId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting))
                        // An import still waiting on its match rewrites every file's ComicInfo when it
                        // links, so verifying the bytes before that reads them twice for nothing.
                        .Where(f => !db.Series.Any(s => s.Id == f.SeriesId && (s.SourceMatchPending || s.PendingImportLink != PendingImportLink.None)))
                        .Select(f => f.SeriesId).Distinct().Order().Take(100).ToListAsync(stoppingToken);
                    // Verified, unlike the scheduled sweep. These are the chapters that just
                    // arrived, so reading them costs a read of what was just written rather than of
                    // the whole library - and a download that fetched a truncated page is exactly
                    // what reading the bytes catches. Everything is verified once, as it lands.
                    foreach (var seriesId in series)
                        if (!await db.HealthScans.AnyAsync(s => s.SeriesId == seriesId && (s.Status == "pending" || s.Status == "running"), stoppingToken))
                            db.HealthScans.Add(new() { SeriesId = seriesId, Verify = true });
                    await db.SaveChangesAsync(stoppingToken);
                    await AdvanceBaselineAsync(db, settings, baseline, DateTime.UtcNow, stoppingToken);
                }
                var active = db.HealthScans.Where(s => s.Status == "pending" || s.Status == "running");
                // A verify reads every byte; while an artifact build runs it waits for a later pass
                // (15 s while a scan is queued) rather than holding this one, so a cancel still lands.
                // Scans that only stat files go ahead of it meanwhile.
                var building = buildGate is { IsIdle: false };
                var scan = await (building ? active.Where(s => !s.Verify) : active).OrderBy(s => s.Id).FirstOrDefaultAsync(stoppingToken);
                var deferred = building && scan == null && await active.AnyAsync(s => s.Verify, stoppingToken);
                if (scan != null)
                {
                    var before = await db.HealthFindings.MaxAsync(f => (int?)f.Id, stoppingToken) ?? 0;
                    using var scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    HealthScanService.Running[scan.Id] = scanCancellation;
                    try { await scope.ServiceProvider.GetRequiredService<HealthScanService>().RunAsync(scan, scanCancellation.Token, options.ScanWorkers); }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { db.ChangeTracker.Clear(); }
                    catch (Exception ex) when (ex is not OperationCanceledException && ScanGivenUp(scan.Id))
                    {
                        logger.LogError(ex, "Health scan {Scan} failed {Tries} times in a row; giving up on it", scan.Id, ScanTries);
                        db.ChangeTracker.Clear();
                        await FailAsync(db, scan.Id, ex.Message, stoppingToken);
                    }
                    finally { HealthScanService.Running.TryRemove(scan.Id, out _); }
                    // Before the count below, so the files it relinks are not reported as missing.
                    if (scan.Status is "completed" or "partial" && scan.FileIdsJson == "[]")
                    {
                        var rootId = scan.RootFolderId
                            ?? await db.Series.Where(s => s.Id == scan.SeriesId).Select(s => (int?)s.RootFolderId).FirstOrDefaultAsync(stoppingToken);
                        var relinked = scan.SeriesId != null && rootId == null ? 0
                            : await scope.ServiceProvider.GetRequiredService<HealthOperationService>().RelinkFoundMovesAsync(rootId, stoppingToken, scan.SeriesId);
                        if (relinked > 0) logger.LogInformation("Relinked {Count} missing files found at a new path", relinked);
                    }
                    var found = await db.HealthFindings.CountAsync(f => f.Id > before && f.State == "open", stoppingToken);
                    if (found > 0)
                    {
                        scope.ServiceProvider.GetRequiredService<InboxService>().Raise(
                            InboxEventType.HealthIssue,
                            new InboxMessage(
                                Key: "inbox.scan.findings",
                                Params: InboxMessage.Args(new { count = found }),
                                Url: "/health?tab=files"),
                            InboxAudience.Admins);

                        // Outbound to a chat channel, which has no language of its own to consult.
                        var localizer = scope.ServiceProvider.GetRequiredService<IMessageCatalog>();
                        var locale = await scope.ServiceProvider.GetRequiredService<IUserLocaleResolver>()
                            .DefaultAsync(stoppingToken);
                        scope.ServiceProvider.GetRequiredService<NotificationService>().Dispatch(
                            NotificationEventType.HealthIssue,
                            new(NotificationEventType.HealthIssue,
                                localizer.GetFor(locale, "notify.scan.findings.title"),
                                localizer.GetFor(locale, "notify.scan.findings.body", new { count = found })));
                    }
                }
                await HealthOperationService.CancelAbandonedAsync(db, stoppingToken);
                var downloading = await db.HealthOperations.Where(o => o.Kind == "repair" && o.Status == "downloading").ToListAsync(stoppingToken);
                busy = scan != null || deferred || arrivals || downloading.Count > 0;
                var operations = scope.ServiceProvider.GetRequiredService<HealthOperationService>();
                foreach (var op in downloading) await operations.AdvanceAsync(op, stoppingToken);
                await db.SaveChangesAsync(stoppingToken);
                await operations.PlaceMissingAsync(_repairsLeft, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Health worker pass failed; retrying"); }
            await Wakeup.WaitAsync(busy ? BusyInterval : IdleInterval, stoppingToken);
        }
    }
}
