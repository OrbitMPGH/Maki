namespace Maki.Api.Services;

public class HealthWorker(IServiceScopeFactory scopes, ILogger<HealthWorker> logger, ArtifactBuildGate? buildGate = null) : BackgroundService {
    internal static readonly TimeSpan BusyInterval = Secs(15);
    internal static readonly TimeSpan IdleInterval = Secs(60);
    static readonly SemaphoreSlim Wakeup = new(0, 1);
    public static void Wake() {
        try { Wakeup.Release(); } catch (SemaphoreFullException) {

        }
    }

    bool _zoneWarned;
    TimeZoneInfo ResolveZone(string? id) {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id ?? TimeZoneInfo.Local.Id); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) {
            if (!_zoneWarned) {
                _zoneWarned = true;
                logger.LogWarning("Health scan time zone {Zone} is not known on this host, using the host's own", id);
            }
            return TimeZoneInfo.Local;
        }
    }

    internal static readonly TimeSpan BaselineMargin = Hours(1);
    internal static IQueryable<ChapterFile> UnanalysedSince(MakiDbContext db, DateTime baseline) =>
        db.ChapterFiles.Where(f => f.DateAdded >= baseline &&
            !db.HealthFiles.Any(h => h.ChapterFileId == f.Id && !h.Removed && h.AnalyzedAt >= f.DateAdded));
    internal static async Task<DateTime> AdvanceBaselineAsync(MakiDbContext db, IAppSettings settings, DateTime baseline, DateTime now, CancellationToken ct) {
        var next = await UnanalysedSince(db, baseline).MinAsync(f => (DateTime?)f.DateAdded, ct)
                   ?? await db.ChapterFiles.Where(f => f.DateAdded >= baseline).MaxAsync(f => (DateTime?)f.DateAdded, ct);
        if (next is not { } moved) return baseline;
        var utc = DateTime.SpecifyKind(moved, DateTimeKind.Utc);
        var ceiling = DateTime.SpecifyKind(now, DateTimeKind.Utc) - BaselineMargin;
        if (utc > ceiling) utc = ceiling;
        if (utc <= baseline) return baseline;
        await settings.SetAsync(HealthIncrementalSince, utc.ToString("O"), ct);
        return utc;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        while (!stoppingToken.IsCancellationRequested) {
            var busy = true;
            try {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
                var settings = scope.ServiceProvider.GetRequiredService<IAppSettings>();
                var options = JsonSerializer.Deserialize<Maki.Api.Services.HealthOptions>(await settings.GetAsync(SettingKeys.HealthOptions, stoppingToken) ?? "{}", HealthScanService.Json) ?? new();
                var baselineText = await settings.GetAsync(HealthIncrementalSince, stoppingToken);
                if (baselineText == null) {
                    baselineText = UtcNow.ToString("O");
                    await settings.SetAsync(HealthIncrementalSince, baselineText, stoppingToken);
                }
                var baseline = DateTime.Parse(baselineText, Inv, RoundtripKind);
                var arrivals = false;
                if (options.AutomaticScanning) {
                    var zone = ResolveZone(options.TimeZone);
                    var local = TimeZoneInfo.ConvertTimeFromUtc(UtcNow, zone);
                    var date = local.ToString("yyyy-MM-dd", Inv);
                    if (local.Hour >= options.ScanHour && await settings.GetAsync(HealthLastScheduled, stoppingToken) != date) {
                        db.HealthScans.Add(new());
                        await db.SaveChangesAsync(stoppingToken);
                        await settings.SetAsync(HealthLastScheduled, date, stoppingToken);
                    }

                    var unanalysed = UnanalysedSince(db, baseline);
                    arrivals = await unanalysed.AnyAsync(stoppingToken);
                    var onlineRoots = !arrivals ? [] : (await db.RootFolders.Select(r => new { r.Id, r.Path }).ToListAsync(stoppingToken))
                        .Where(r => Directory.Exists(r.Path)).Select(r => r.Id).ToList();
                    var series = !arrivals ? [] : await unanalysed.Where(f => db.Series.Any(s => s.Id == f.SeriesId && onlineRoots.Contains(s.RootFolderId)))
                        .Where(f => !db.DownloadQueue.Any(q => q.SeriesId == f.SeriesId && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Failed && q.Status != QueueStatus.Cancelled && q.Status != QueueStatus.Waiting))

                        .Where(f => !db.Series.Any(s => s.Id == f.SeriesId && (s.SourceMatchPending || s.PendingImportLink != PendingImportLink.None)))
                        .Select(f => f.SeriesId).Distinct().Order().Take(100).ToListAsync(stoppingToken);

                    foreach (var seriesId in series)
                        if (!await db.HealthScans.AnyAsync(s => s.SeriesId == seriesId && (s.Status == "pending" || s.Status == "running"), stoppingToken))
                            db.HealthScans.Add(new() { SeriesId = seriesId, Verify = true });
                    await db.SaveChangesAsync(stoppingToken);
                    await AdvanceBaselineAsync(db, settings, baseline, UtcNow, stoppingToken);
                }
                var active = db.HealthScans.Where(s => s.Status == "pending" || s.Status == "running");

                var building = buildGate is { IsIdle: false };
                var scan = await (building ? active.Where(s => !s.Verify) : active).OrderBy(s => s.Id).FirstOrDefaultAsync(stoppingToken);
                var deferred = building && scan == null && await active.AnyAsync(s => s.Verify, stoppingToken);
                if (scan != null) {
                    var before = await db.HealthFindings.MaxAsync(f => (int?)f.Id, stoppingToken) ?? 0;
                    using var scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    HealthScanService.Running[scan.Id] = scanCancellation;
                    try { await scope.ServiceProvider.GetRequiredService<HealthScanService>().RunAsync(scan, scanCancellation.Token, options.ScanWorkers); } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { db.ChangeTracker.Clear(); } finally { HealthScanService.Running.TryRemove(scan.Id, out _); }

                    if (scan.Status is "completed" or "partial" && scan.FileIdsJson == "[]") {
                        var rootId = scan.RootFolderId
                            ?? await db.Series.Where(s => s.Id == scan.SeriesId).Select(s => (int?)s.RootFolderId).FirstOrDefaultAsync(stoppingToken);
                        var relinked = scan.SeriesId != null && rootId == null ? 0
                            : await scope.ServiceProvider.GetRequiredService<HealthOperationService>().RelinkFoundMovesAsync(rootId, stoppingToken, scan.SeriesId);
                        if (relinked > 0) logger.LogInformation("Relinked {Count} missing files found at a new path", relinked);
                    }
                    var found = await db.HealthFindings.CountAsync(f => f.Id > before && f.State == "open", stoppingToken);
                    if (found > 0) {
                        scope.ServiceProvider.GetRequiredService<InboxService>().Raise(
                            InboxEventType.HealthIssue,
                            new InboxMessage(Key: "inbox.scan.findings", Params: InboxMessage.Args(new { count = found }), Url: "/health?tab=files"),
                            InboxAudience.Admins);

                        var localizer = scope.ServiceProvider.GetRequiredService<IMessageCatalog>();
                        var locale = await scope.ServiceProvider.GetRequiredService<IUserLocaleResolver>().DefaultAsync(stoppingToken);
                        scope.ServiceProvider.GetRequiredService<NotificationService>().Dispatch(
                            NotificationEventType.HealthIssue,
                            new(
                            NotificationEventType.HealthIssue, localizer.GetFor(locale, "notify.scan.findings.title"),
                            localizer.GetFor(locale, "notify.scan.findings.body", new { count = found })));
                    }
                }
                var downloading = await db.HealthOperations.Where(o => o.Kind == "repair" && o.Status == "downloading").ToListAsync(stoppingToken);
                busy = scan != null || deferred || arrivals || downloading.Count > 0;
                foreach (var op in downloading) {
                    var items = await db.DownloadQueue.Where(q => q.HealthOperationId == op.Id).ToListAsync(stoppingToken);
                    if (items.Any(i => i.Status is QueueStatus.Failed or QueueStatus.Cancelled)) {
                        op.Status = "failed"; op.ErrorKey = "health.operation.error.downloadFailed";
                        foreach (var item in items.Where(i => i.Status != QueueStatus.Completed)) { item.Status = QueueStatus.Cancelled; scope.ServiceProvider.GetRequiredService<DownloadQueueService>().CancelWork(item.Id); }
                    } else if (items.Count > 0 && items.All(i => i.Status == QueueStatus.Completed)) {
                        var file = await db.HealthFiles.FindAsync([op.FileId], stoppingToken);
                        var root = file == null ? null : await db.RootFolders.FindAsync([file.RootFolderId], stoppingToken);
                        if (root == null) { op.Status = "failed"; op.ErrorKey = "health.operation.error.rootMissing"; } else {
                            List<RepairCandidate> candidates = [];
                            foreach (var item in items) {
                                var relative = $".maki/health/{op.Id}/chapter-{item.ChapterId}.cbz";

                                var analysis = await ArchiveHealthAnalyzer.AnalyzeAsync(HealthPaths.Resolve(root.Path, relative), stoppingToken, verify: true);
                                candidates.Add(new(item.ChapterId!.Value, relative, analysis.Hash ?? "", analysis, SourceMappingId: item.SourceMappingId));
                            }
                            op.JournalJson = JsonSerializer.Serialize(candidates, HealthScanService.Json);
                            op.Status = "review";
                        }
                    }
                    var nextStatus = op.Status;
                    var nextJournal = op.JournalJson;
                    var nextErrorKey = op.ErrorKey;
                    await HealthOperationService.MutationGate.WaitAsync(stoppingToken);
                    try {
                        await db.Entry(op).ReloadAsync(stoppingToken);
                        if (op.Status == "downloading") {
                            op.Status = nextStatus; op.JournalJson = nextJournal; op.ErrorKey = nextErrorKey;
                            await db.SaveChangesAsync(stoppingToken);
                        }
                    } finally { HealthOperationService.MutationGate.Release(); }
                }
                await db.SaveChangesAsync(stoppingToken);
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; } catch (Exception ex) { logger.LogError(ex, "Health worker pass failed; retrying"); }
            await Wakeup.WaitAsync(busy ? BusyInterval : IdleInterval, stoppingToken);
        }
    }
}
