namespace Maki.Api.Services;

public class SourceMatchWorkerHostedService(SourceMatchQueue queue, IServiceScopeFactory scopeFactory, ILogger<SourceMatchWorkerHostedService> logger) : BackgroundService {
    internal const int MatchReaders = 2;
    internal static TimeSpan UnreachableRetry { get; set; } = Secs(30);
    internal static readonly TimeSpan UnreachableRetryMax = Mins(30);
    readonly SourceFailureStreaks failureStreaks = new();

    readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> unreachableAttempts = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> retryScheduled = new();
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        await RecoverAsync(stoppingToken);
        var loops = Enumerable.Range(0, MatchReaders).Select(_ => MatchLoopAsync(stoppingToken))
            .Append(LinkLoopAsync(stoppingToken));
        await Task.WhenAll(loops);
    }

    async Task MatchLoopAsync(CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            int seriesId;
            try { seriesId = await queue.ReadMatchAsync(ct); } catch (OperationCanceledException) { return; }
            try { await RunExclusiveAsync(seriesId, ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } catch (Exception ex) {

                logger.LogError(ex, "Background source matching crashed for series {Id}", seriesId);
            }
        }
    }

    async Task RunExclusiveAsync(int seriesId, CancellationToken ct) {
        while (true) {
            var run = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (queue.TryBeginMatch(seriesId, run.Task)) {
                try { await MatchAsync(seriesId, ct); } finally {
                    queue.EndMatch(seriesId);
                    run.SetResult();
                }
                return;
            }
            await queue.MatchInProgress(seriesId).WaitAsync(ct);
        }
    }

    async Task LinkLoopAsync(CancellationToken ct) {
        try {
            await foreach (var seriesId in queue.LinkReader.ReadAllAsync(ct))
                try { await LinkAsync(seriesId, ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } catch (Exception ex) { logger.LogError(ex, "Linking imported files crashed for series {Id}", seriesId); }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    async Task RecoverAsync(CancellationToken ct) {
        try {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var pending = await db.Series.Active().Where(s => s.SourceMatchPending || s.PendingImportLink != PendingImportLink.None)
                .Select(s => new { s.Id, s.SourceMatchPending, s.PendingImportLink })
                .ToListAsync(ct);
            foreach (var s in pending)
                if (!s.SourceMatchPending) queue.EnqueueLink(s.Id);
                else
                    queue.Enqueue(s.Id, s.PendingImportLink == PendingImportLink.None ? SourceMatchLane.Interactive : SourceMatchLane.Background);
            if (pending.Count > 0)
                logger.LogInformation("Re-queued {Count} series for source matching from a previous run", pending.Count);
        } catch (Exception ex) { logger.LogWarning(ex, "Could not re-queue pending source matches"); }
    }

    internal async Task MatchAsync(int seriesId, CancellationToken ct) {
        var volumeFirst = new VolumeFirstHandoff();
        try { await MatchCoreAsync(seriesId, volumeFirst, ct); } finally {
            if (volumeFirst.Hold is { } hold)
                if (volumeFirst.Ready) StartVolumeFirstSearch(seriesId, hold, ct);
                else hold.Dispose();
        }
    }

    class VolumeFirstHandoff {
        public IDisposable? Hold { get; set; }
        public bool Ready { get; set; }
    }

    async Task MatchCoreAsync(int seriesId, VolumeFirstHandoff volumeFirst, CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var paced = queue.TakeQueuedInBackground(seriesId);
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return;
        if (!series.SourceMatchPending) {

            if (series.PendingImportLink != PendingImportLink.None) queue.EnqueueLink(series.Id);
            return;
        }
        var events = scope.ServiceProvider.GetRequiredService<EventBroadcaster>();
        var progress = new FailureCollector(new HubProgress(events, series.Id, series.RootFolderId));
        List<string> mapped = [];
        var failed = false;
        try {
            var matcher = scope.ServiceProvider.GetRequiredService<SourceMatchService>();
            mapped = await matcher.AutoMatchAsync(series, ct, progress);
            if (mapped.Count > 0) {

                if (await scope.ServiceProvider.GetRequiredService<IAppSettings>().GetAsync(DownloadsVolumeFirst, ct) == "true" &&
                    !await db.ChapterFiles.AnyAsync(f => f.SeriesId == series.Id, ct) &&
                    await scope.ServiceProvider.GetRequiredService<TorrentUpgradeService>()
                        .VolumeFirstCanTakeVolumesAsync(series.Id, ct))
                    if (paced) {
                        series.VolumeFirstPendingAt = UtcNow;
                        await db.SaveChangesAsync(ct);
                    } else volumeFirst.Hold = scope.ServiceProvider.GetRequiredService<VolumeFirstSearches>().Begin(series.Id);

                var foldChecks = scope.ServiceProvider.GetService<ChapterFoldChecks>();
                foldChecks?.Expect(series.Id);
                try { await scope.ServiceProvider.GetRequiredService<ChapterSyncService>().SyncSeriesAsync(series.Id, ct); } catch {
                    foldChecks?.Forget(series.Id);
                    throw;
                }
                foldChecks?.Start(series.Id);
                var scouting = await scope.ServiceProvider.GetRequiredService<SourceScoutService>().StartIfEnabledAsync(db, series.Id, ct);

                if (!scouting && series.MonitorNewItems == NewChapterMonitorMode.Smart &&
                    scope.ServiceProvider.GetService<ISchedulerFactory>() is { } schedulerFactory)
                    await SmartDownloadJob.TriggerAsync(schedulerFactory, logger);
            }
        } catch (Exception ex) {

            logger.LogWarning(ex, "Auto source matching failed for {Title}", series.Title);
            failed = true;
        }
        try {
            if (failed) {

                db.ChangeTracker.Clear();
                series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
                if (series is null) {
                    logger.LogInformation("Series {Id} was deleted during source matching", seriesId);
                    return;
                }
            }
            series.SourceMatchPending = false;
            await db.SaveChangesAsync(ct);
        } catch (DbUpdateConcurrencyException) {

            logger.LogInformation("Series {Id} was deleted during source matching", seriesId);
            return;
        }
        volumeFirst.Ready = !failed;

        var linkOwed = await db.Series.Where(s => s.Id == seriesId).Select(s => s.PendingImportLink).FirstOrDefaultAsync(ct) != PendingImportLink.None;

        var unsearched = progress.Failed.Except(mapped, OrdIgnoreCase).ToList();
        failureStreaks.Record(progress.Answered, unsearched);
        await events.SourceMatchFinished(series.Id, series.RootFolderId, mapped.Count, unsearched);
        var registry = scope.ServiceProvider.GetRequiredService<SourceRegistry>();
        if (unsearched.Any(name => registry.Find(name) is SuwayomiSource) &&
            scope.ServiceProvider.GetService<ISchedulerFactory>() is { } schedulers) {

            await HealthCheckJob.RequestSoonAsync(schedulers, logger);
        }

        if (mapped.Count == 0 && !failed && failureStreaks.AllowsManualMatchAlert(progress.Answered, unsearched))
            await NotifyManualMatchNeededAsync(
                scope.ServiceProvider.GetRequiredService<NotificationService>(),
                scope.ServiceProvider.GetRequiredService<IUserLocaleResolver>(),
                scope.ServiceProvider.GetRequiredService<IMessageCatalog>(), series, logger, ct);
        if (linkOwed) {

            queue.EnqueueLink(series.Id);
            return;
        }

        string Names(IEnumerable<string> names) =>
            string.Join(", ", names.Select(name => registry.Find(name)?.DisplayName ?? name));
        var inbox = scope.ServiceProvider.GetRequiredService<InboxService>();
        inbox.Raise(InboxEventType.SourceMatchFinished, new InboxMessage(
                Key: (mapped.Count > 0, unsearched.Count > 0) switch {
                    (true, true) => "inbox.sourceMatch.matchedSomeFailed",
                    (true, false) => "inbox.sourceMatch.matched",
                    (false, true) => "inbox.sourceMatch.failed",
                    _ => "inbox.sourceMatch.none"
                },

                Params: InboxMessage.Args(new { sources = Names(mapped), failed = Names(unsearched) }),
                Level: mapped.Count > 0 && unsearched.Count == 0 ? NotificationLevel.Info : NotificationLevel.Warning,
                SeriesId: series.Id,
                Url: $"/series/{series.Id}"),
            InboxAudience.SeriesTrackers(series.Id, series.RootFolderId));
    }

    internal async Task LinkAsync(int seriesId, CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        int linked = 0, total = 0, rootFolderId;
        using (await SeriesLocks.SeriesAsync(seriesId, ct)) {
            var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);

            if (series is null || series.PendingImportLink == PendingImportLink.None || series.SourceMatchPending) {
                if (series is null || series.PendingImportLink == PendingImportLink.None) {

                    unreachableAttempts.TryRemove(seriesId, out _);
                }
                return;
            }
            rootFolderId = series.RootFolderId;
            var rootPath = series.RootFolder?.Path;
            if (rootPath is null || !Directory.Exists(rootPath)) {

                var delay = RetryUnreachableLater(seriesId, ct);
                logger.LogWarning(
                    "Not linking the imported files of {Title} yet: root folder {Root} is not reachable. Trying again in {Delay}",
                    series.Title, rootPath, delay);
                return;
            }
            unreachableAttempts.TryRemove(seriesId, out _);
            try {
                var cbz = scope.ServiceProvider.GetRequiredService<CbzLinkService>();
                var updateComicInfo = series.PendingImportLink == PendingImportLink.LinkAndComicInfo;
                var paths = await db.ChapterFiles.Where(f => f.SeriesId == seriesId).Select(f => f.RelativePath).ToListAsync(ct);
                foreach (var folder in paths.GroupBy(p => LibraryPaths.TopFolder(p) ?? "", LibraryPaths.FolderComparer)) {
                    var dir = folder.Key.Length == 0 ? null : LibraryPaths.ResolveNoLinks(rootPath, folder.Key);
                    if (dir is null || !Directory.Exists(dir)) continue;

                    var files = folder.Select(p => LibraryPaths.ResolveNoLinks(rootPath, p)).OfType<string>().Where(File.Exists).ToList();
                    await cbz.LinkFilesAsync(series, dir, files, "import", updateComicInfo: updateComicInfo, ct: ct);
                }

                total = await db.ChapterFiles.CountAsync(f => f.SeriesId == seriesId, ct);
                linked = await db.Chapters.Where(c => c.SeriesId == seriesId && c.ChapterFileId != null).Select(c => c.ChapterFileId!.Value)
                    .Distinct()
                    .CountAsync(ct);
            } catch (Exception ex) when (ex is not OperationCanceledException) {

                logger.LogWarning(ex,
                    "Linking the imported files of {Title} failed. A rescan from the series page links what it can, but does not rewrite ComicInfo for files it already knows",
                    series.Title);
                db.ChangeTracker.Clear();
                series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
                if (series is null) return;
            }
            series.PendingImportLink = PendingImportLink.None;
            await ImportOperations.SetChapterIdCeilingAsync(db, seriesId, ct);
            await db.SaveChangesAsync(ct);
        }
        var events = scope.ServiceProvider.GetRequiredService<EventBroadcaster>();
        await events.SeriesFilesLinked(seriesId, rootFolderId, linked, total);

        if (scope.ServiceProvider.GetService<ISchedulerFactory>() is { } scheduler)
            await ChapterFileMeasureJob.TriggerAsync(scheduler, logger);
    }

    TimeSpan RetryUnreachableLater(int seriesId, CancellationToken ct) {

        var scheduling = retryScheduled.TryAdd(seriesId, 0);
        var attempt = scheduling
            ? unreachableAttempts.AddOrUpdate(seriesId, 0, (_, n) => n + 1)
            : unreachableAttempts.GetValueOrDefault(seriesId);
        var delay = TimeSpan.FromTicks(Min(UnreachableRetry.Ticks * (1L << Min(attempt, 16)), UnreachableRetryMax.Ticks));
        if (scheduling) _ = RetryAsync();
        return delay;
        async Task RetryAsync() {
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; } finally { retryScheduled.TryRemove(seriesId, out _); }
            queue.EnqueueLink(seriesId);
        }
    }

    internal static async Task NotifyManualMatchNeededAsync(
        NotificationService notifications, IUserLocaleResolver locales, IMessageCatalog catalog,
        Series series, ILogger logger, CancellationToken ct) {
        try {
            var locale = await locales.DefaultAsync(ct);
            notifications.Dispatch(
        NotificationEventType.ManualMatchNeeded,
        new NotificationMessage(
                NotificationEventType.ManualMatchNeeded, Title: catalog.GetFor(locale, "notify.sourceMatch.none.title"),
                Body: catalog.GetFor(locale, "notify.sourceMatch.none.body", new { series = series.Title }),
                Level: NotificationLevel.Warning, SeriesTitle: series.Title, SeriesId: series.Id, Url: $"/series/{series.Id}"));
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.LogWarning(ex, "Could not send the manual match notification for {Title}", series.Title);
        }
    }

    class FailureCollector(IProgress<SourceMatchStep> inner) : IProgress<SourceMatchStep> {
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _failed =
            new(OrdIgnoreCase);
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _answered =
            new(OrdIgnoreCase);
        public IEnumerable<string> Failed => _failed.Keys;
        public IEnumerable<string> Answered => _answered.Keys;
        public void Report(SourceMatchStep step) {
            if (step.State == SourceMatchState.Failed) _failed.TryAdd(step.SourceName, 0);
            else if (step.State is SourceMatchState.Matched or SourceMatchState.NoMatch) _answered.TryAdd(step.SourceName, 0);
            inner.Report(step);
        }
    }

    class HubProgress(EventBroadcaster events, int seriesId, int rootFolderId)
        : IProgress<SourceMatchStep> {
        public void Report(SourceMatchStep step) => _ = SendAsync(step);
        async Task SendAsync(SourceMatchStep step) {
            try { await events.SourceMatchProgress(seriesId, rootFolderId, step.SourceName, step.State.ToString()); } catch {

            }
        }
    }

    void StartVolumeFirstSearch(int seriesId, IDisposable hold, CancellationToken ct) =>
        _ = Task.Run(() => RunVolumeFirstAsync(seriesId, hold, ct), CancellationToken.None);
    async Task RunVolumeFirstAsync(int seriesId, IDisposable hold, CancellationToken ct) {
        try {
            using (hold) {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(VolumeFirstSearches.Deadline);
                using var scope = scopeFactory.CreateScope();
                try {
                    await scope.ServiceProvider.GetRequiredService<TorrentUpgradeService>()
                        .SearchSeriesAsync(seriesId, deadline.Token, volumeFirst: true);
                } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                    logger.LogWarning("Volume-first search for series {SeriesId} ran past {Deadline}; sources take over",
                        seriesId, VolumeFirstSearches.Deadline);
                }
            }

            using var after = scopeFactory.CreateScope();
            var smart = await after.ServiceProvider.GetRequiredService<MakiDbContext>().Series
                .AnyAsync(s => s.Id == seriesId && s.MonitorNewItems == NewChapterMonitorMode.Smart, ct);
            if (smart && after.ServiceProvider.GetService<ISchedulerFactory>() is { } schedulerFactory)
                await SmartDownloadJob.TriggerAsync(schedulerFactory, logger);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { } catch (Exception ex) { logger.LogWarning(ex, "Volume-first search failed for series {SeriesId}", seriesId); }
    }
}

internal sealed class SourceFailureStreaks {
    internal const int Threshold = 3;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _streaks =
        new(OrdIgnoreCase);
    public void Record(IEnumerable<string> answered, IEnumerable<string> failed) {
        foreach (var name in answered) _streaks.TryRemove(name, out _);
        foreach (var name in failed) _streaks.AddOrUpdate(name, 1, (_, n) => n + 1);
    }

    public bool IsPersistent(string source) => _streaks.TryGetValue(source, out var n) && n >= Threshold;
    public bool AllowsManualMatchAlert(IEnumerable<string> answered, IReadOnlyCollection<string> unsearched) =>
        unsearched.Count == 0 || (answered.Any() && unsearched.All(IsPersistent));
}
