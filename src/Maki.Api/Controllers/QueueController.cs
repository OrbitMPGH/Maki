namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/queue")]
public class QueueController(
    ILocalizer localizer, MakiDbContext db, DownloadQueueService queue, DownloadBatchNotifier batches,
    DownloadPauseService pauses, SourceRegistry sourceRegistry, TorrentImportService importer, EventBroadcaster events,
    ISchedulerFactory schedulerFactory, ILogger<QueueController> logger, DownloadDiskHold? diskHold = null,
    RemovedQueueRows? removedRows = null)
    : MakiControllerBase(localizer) {
    [HttpGet]
    public async Task<IActionResult> List(
        int page = 1, int pageSize = 200, int? seriesId = null, CancellationToken ct = default) {
        pageSize = Clamp(pageSize, 1, 200);
        page = Clamp(page, 1, int.MaxValue / pageSize);
        var query = db.DownloadQueue.Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled);
        if (seriesId is { } onlySeries) query = query.Where(q => q.SeriesId == onlySeries);
        var total = await query.CountAsync(ct);

        var rows = await Rows(
        query.OrderBy(q => q.Status == QueueStatus.AwaitingImport ? 0 : 1).ThenBy(q => q.Priority).ThenBy(q => q.SortOrder).ThenBy(q => q.QueuedAt).Skip((page - 1) * pageSize).Take(pageSize))
            .ToListAsync(ct);
        var dtos = rows.Where(r => r.Series != null)
            .Select(r => QueueItemDto.FromEntity(r.Item, r.Chapter, r.Series!, r.SourceName))
            .ToList();
        return Ok(new QueueHistoryDto(dtos, total, page, pageSize));
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(
        int page = 1, int pageSize = 25, string? status = null,
        string? search = null, CancellationToken ct = default) {
        pageSize = Clamp(pageSize, 1, 100);
        page = Clamp(page, 1, int.MaxValue / pageSize);
        var query = HistoryQuery(status, search);
        var total = await query.CountAsync(ct);

        var rows = await Rows(
        query.OrderByDescending(q => q.CompletedAt ?? q.QueuedAt).ThenByDescending(q => q.Id).Skip((page - 1) * pageSize).Take(pageSize))
            .ToListAsync(ct);
        return Ok(new QueueHistoryDto(await HistoryDtosAsync(rows, ct), total, page, pageSize));
    }

    [HttpGet("history/grouped")]
    public async Task<IActionResult> GroupedHistory(
        int page = 1, int pageSize = 25, string? status = null,
        string? search = null, CancellationToken ct = default) {
        pageSize = Clamp(pageSize, 1, 100);
        page = Clamp(page, 1, int.MaxValue / pageSize);

        var slim = await HistoryQuery(status, search).OrderByDescending(q => q.CompletedAt ?? q.QueuedAt).ThenByDescending(q => q.Id)
            .Select(
        q => new QueueHistoryRuns.Row(
            q.Id, q.SeriesId, q.Status, q.CompletedAt ?? q.QueuedAt,
            q.ChapterId == null ? QueueHistoryRuns.Kind.Alone : q.UpgradeInfoJson != null ? QueueHistoryRuns.Kind.Upgrade : QueueHistoryRuns.Kind.Download))
            .ToListAsync(ct);
        var runs = QueueHistoryRuns.Group(slim);
        var pageRuns = runs.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        List<QueueRow> rows = [];
        foreach (var chunk in pageRuns.SelectMany(r => r).Chunk(500))
            rows.AddRange(await Rows(db.DownloadQueue.Where(q => chunk.Contains(q.Id))).ToListAsync(ct));
        var byId = (await HistoryDtosAsync(rows, ct)).ToDictionary(d => d.Id);
        var entries = pageRuns.Select(run => run.Select(id => byId.GetValueOrDefault(id)).OfType<QueueItemDto>().ToList())
            .Where(items => items.Count > 0)
            .Select(items => new QueueHistoryEntryDto(items))
            .ToList();
        return Ok(new QueueHistoryGroupsDto(entries, runs.Count, slim.Count, page, pageSize));
    }

    IQueryable<DownloadQueueItem> HistoryQuery(string? status, string? search) {
        var query = status?.ToLowerInvariant() switch {
            "completed" => db.DownloadQueue.Where(q => q.Status == QueueStatus.Completed),
            "cancelled" => db.DownloadQueue.Where(q => q.Status == QueueStatus.Cancelled),
            "upgrades" => db.DownloadQueue.Where(q => (q.Status == QueueStatus.Completed || q.Status == QueueStatus.Cancelled) && q.UpgradeInfoJson != null),
            _ => db.DownloadQueue.Where(q => q.Status == QueueStatus.Completed || q.Status == QueueStatus.Cancelled),
        };
        if (!Blank(search)) {
            var pattern = "%" + LikeEscape(search.Trim()) + "%";
            query = query.Where(q => q.Series != null && EF.Functions.Like(q.Series.Title, pattern, "\\"));
        }
        return query;
    }

    static string LikeEscape(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    async Task<List<QueueItemDto>> HistoryDtosAsync(List<QueueRow> rows, CancellationToken ct) {
        var items = rows.Select(r => r.Item).ToList();
        var historyIds = items.Where(q => q.UpgradeInfoJson != null && !TorrentUpgradeInfo.IsTorrent(q.UpgradeInfoJson))
            .Select(q => UpgradeInfo.Parse(q.UpgradeInfoJson)?.HistoryId)
            .OfType<int>()
            .ToList();
        var upgrades = await UpgradeHistoryStates.LoadAsync(db, historyIds, ct);
        var groupIds = items.Select(q => TorrentUpgradeInfo.Parse(q.UpgradeInfoJson)?.HistoryGroupId).OfType<Guid>().ToList();
        var groups = await UpgradeHistoryStates.LoadGroupsAsync(db, groupIds, ct);
        return rows.Where(r => r.Series != null)
            .Select(
        r => QueueItemDto.FromEntity(
            r.Item, r.Chapter, r.Series!, r.SourceName,
            TorrentUpgradeInfo.Parse(r.Item.UpgradeInfoJson) is { } torrent ? torrent.HistoryGroupId is { } groupId ? groups.GetValueOrDefault(groupId) : null : UpgradeInfo.Parse(r.Item.UpgradeInfoJson)?.HistoryId is { } historyId ? upgrades.GetValueOrDefault(historyId) : null))
            .ToList();
    }

    [HttpGet("summary")]
    public async Task<IActionResult> Summary(CancellationToken ct) {
        var counts = await db.DownloadQueue.Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .GroupBy(q => q.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Status, x => x.Count, ct);
        return Ok(
        new QueueSummaryDto(
            Active: counts.Where(kv => kv.Key is not (QueueStatus.Failed or QueueStatus.AwaitingImport or QueueStatus.Waiting)).Sum(kv => kv.Value),
            AwaitingImport: counts.GetValueOrDefault(QueueStatus.AwaitingImport),
            Failed: counts.GetValueOrDefault(QueueStatus.Failed), Waiting: counts.GetValueOrDefault(QueueStatus.Waiting),
            Queued: counts.GetValueOrDefault(QueueStatus.Queued)));
    }

    [HttpGet("series/{seriesId:int}/chapters")]
    public async Task<IActionResult> SeriesChapters(int seriesId, CancellationToken ct) {
        var rows = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.SeriesId == seriesId && q.ChapterId != null && q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .OrderBy(q => q.Id)
            .Select(q => new { q.Id, ChapterId = q.ChapterId!.Value, q.Status })
            .ToListAsync(ct);
        return Ok(rows.Select(r => new QueueChapterStateDto(r.Id, r.ChapterId, r.Status.ToString())).ToList());
    }

    [HttpGet("pause")]
    public async Task<IActionResult> GetPause(CancellationToken ct) =>
        Ok(await QueuePauseDto.CreateAsync(await pauses.ActiveAsync(ct), diskHold?.Current, db, ct));
    [Authorize(ManageDownloadQueue), HttpPut("pause")]
    public async Task<IActionResult> Pause(QueuePauseRequestDto request, CancellationToken ct) {
        string? source = null;
        if (!Blank(request.Source)) {
            source = sourceRegistry.Find(request.Source)?.Name;
            if (source is null) return Fail("error.queue.pauseUnknownSource");
        }
        DateTime? until = request.ResumeAt is { } at
            ? at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime()
            : null;
        if (until <= UtcNow) return Fail("error.queue.pauseResumeInPast");
        return Ok(await ChangePauseAsync(await pauses.PauseAsync(source, until, ct), ct));
    }

    [Authorize(ManageDownloadQueue), HttpDelete("pause")]
    public async Task<IActionResult> Resume(string? source, CancellationToken ct) {

        var name = Blank(source) ? null : sourceRegistry.Find(source)?.Name ?? source;
        return Ok(await ChangePauseAsync(await pauses.ResumeAsync(name, ct), ct));
    }

    [Authorize(ManageDownloadQueue), HttpPut("pause/series")]
    public async Task<IActionResult> PauseSeries(QueueSeriesPauseRequestDto request, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == request.SeriesId, ct)) return NotFound();
        DateTime? until = request.ResumeAt is { } at
            ? at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime()
            : null;
        if (until <= UtcNow) return Fail("error.queue.pauseResumeInPast");
        return Ok(await ChangePauseAsync(await pauses.PauseSeriesAsync(request.SeriesId, until, ct), ct));
    }

    [Authorize(ManageDownloadQueue), HttpDelete("pause/series/{seriesId:int}")]
    public async Task<IActionResult> ResumeSeries(int seriesId, CancellationToken ct) =>
        Ok(await ChangePauseAsync(await pauses.ResumeSeriesAsync(seriesId, ct), ct));
    [HttpGet("eta")]
    public async Task<IActionResult> Eta([FromServices] DownloadQueueEta eta, CancellationToken ct) =>
        Ok(await eta.EstimateAsync(db, ct));
    async Task<QueuePauseDto> ChangePauseAsync(DownloadPauseState state, CancellationToken ct) {
        var dto = await QueuePauseDto.CreateAsync(state, diskHold?.Current, db, ct);
        try { await events.QueuePauseChanged(); } catch (Exception ex) when (ex is not OperationCanceledException) {

            logger.LogWarning(ex, "Could not broadcast the download pause change");
        }
        queue.WakePoll();
        await queue.WakeWorkersAsync(ct);
        return dto;
    }

    record QueueRow(DownloadQueueItem Item, Chapter? Chapter, Series? Series, string SourceName);
    static IQueryable<QueueRow> Rows(IQueryable<DownloadQueueItem> query) =>
        query.AsNoTracking().Select(
        q => new QueueRow(q, q.Chapter == null ? null : new Chapter { Id = q.Chapter.Id, Number = q.Chapter.Number, Volume = q.Chapter.Volume, Title = q.Chapter.Title, IsOneShot = q.Chapter.IsOneShot}, q.Series == null ? null : new Series {
        Id = q.Series.Id, Title = q.Series.Title, CoverPath = q.Series.CoverPath,
        LastMetadataRefresh = q.Series.LastMetadataRefresh, RootFolderId = q.Series.RootFolderId}, q.SourceMapping != null ? q.SourceMapping.SourceName : q.Protocol == AcquisitionProtocol.Torrent ? "torrent" : "?"));
    [Authorize(ManageDownloadQueue), HttpPut("reorder")]
    public async Task<IActionResult> Reorder(ReorderQueueDto request, CancellationToken ct) {
        await queue.ReorderAsync(request.OrderedIds, ct, request.MovedId);
        return NoContent();
    }

    [Authorize(ManageDownloadQueue), HttpPost("{id:int}/retry")]
    public async Task<IActionResult> Retry(int id, CancellationToken ct, [FromServices] TorrentPollState? pollState = null) {
        var item = await db.DownloadQueue.FindAsync([id], ct);
        if (item is null) return NotFound();
        if (item.Status != QueueStatus.Failed) return ConflictMsg("error.queue.onlyFailedCanRetry");

        if (item.ChapterId is { } retryChapterId &&
            await db.DownloadQueue.AnyAsync(q => q.ActiveChapterId == retryChapterId, ct))
            return ConflictMsg("error.chapter.alreadyQueued");
        if ((await queue.ReleaseOutrankedSourcesAsync(db, [item], ct)).Contains(item.Id))
            return ConflictMsg("error.queue.onlyFailedCanRetry");

        if (item.Protocol == AcquisitionProtocol.Scraper && item.SourceMappingId is null) {
            if (item.ChapterId is not { } unresolvedChapterId) return ConflictMsg("error.queue.noChapterToResolve");
            item.Status = QueueStatus.Resolving;
            item.ClearError();
            item.NextAttempt = null;
            if (await RetryConflictAsync(item, ct) is { } resolveConflict) return resolveConflict;
            _ = queue.ResolveAndActivateAsync(item.Id, unresolvedChapterId, CancellationToken.None);
            return NoContent();
        }

        var sourceName = item.SourceMappingId is { } mappingId
            ? await db.SourceMappings.Where(m => m.Id == mappingId).Select(m => m.SourceName).FirstOrDefaultAsync(ct)
            : null;
        var cooldownUntil = sourceName is not null ? queue.CooldownUntil(sourceName) : null;
        item.Status = cooldownUntil is null ? QueueStatus.Queued : QueueStatus.RateLimited;
        item.NextAttempt = cooldownUntil;
        if (cooldownUntil is null) item.ClearError();
        else item.SetError("error.download.rateLimited", new { source = sourceName });
        if (await RetryConflictAsync(item, ct) is { } conflict) return conflict;
        if (item.Protocol == AcquisitionProtocol.Torrent) pollState?.TorrentAdded();
        await queue.SignalAsync(item.Id, ct);
        return NoContent();
    }

    async Task<IActionResult?> RetryConflictAsync(DownloadQueueItem item, CancellationToken ct) {
        if (await DownloadQueueService.SaveRequeueAsync(db, item, ct)) return null;
        return item.ChapterId is { } chapterId &&
               await db.DownloadQueue.AnyAsync(q => q.ActiveChapterId == chapterId && q.Id != item.Id, ct)
            ? ConflictMsg("error.chapter.alreadyQueued")
            : ConflictMsg("error.queue.onlyFailedCanRetry");
    }

    [Authorize(ManageDownloadQueue), HttpGet("{id:int}/import-plan")]
    public async Task<IActionResult> ImportPlan(int id, CancellationToken ct) {
        var item = await db.DownloadQueue.Include(q => q.Series).FirstOrDefaultAsync(q => q.Id == id, ct);
        if (item?.Series is null) return NotFound();
        if (item.Protocol != AcquisitionProtocol.Torrent) return ConflictMsg("error.queue.onlyTorrentImportable");
        var parsingFingerprint = NameParsingProfile.Current.Fingerprint;
        var contentPath = await importer.ResolveContentPathAsync(item, ct);
        var plan = await importer.PlanAsync(item, item.Series, contentPath, ct);
        return Ok(
        new { parsingFingerprint, plan.QueueItemId, plan.SeriesId, plan.SeriesTitle, plan.ReleaseName, plan.Files, error = plan.ErrorKey is not null ? Localizer.Get(plan.ErrorKey, plan.ErrorArgs) : null, plan.HasConflicts, plan.NewChapterCount, plan.ReplacedFileCount, plan.IsUpgrade, plan.SuggestedSkips, plan.Chapters});
    }

    [Authorize(ManageDownloadQueue), HttpPost("{id:int}/import")]
    public async Task<IActionResult> Import(int id, ImportDecisionDto request, CancellationToken ct) {
        var item = await db.DownloadQueue.Include(q => q.Series)!.ThenInclude(s => s!.RootFolder)
            .FirstOrDefaultAsync(q => q.Id == id, ct);
        if (item?.Series is null) return NotFound();
        if (item.Status != QueueStatus.AwaitingImport || !TorrentImportService.TryBeginManualImport(item.Id))
            return ConflictMsg("error.queue.notAwaitingImport");
        try {
            if (request.Mode != ImportDecision.Reject && request.ParsingFingerprint is { } reviewed &&
                reviewed != NameParsingProfile.Current.Fingerprint)
                return ConflictMsg("error.queue.planStale");

            var claimed = await TorrentImportService.UnderImportGateAsync(() => db.DownloadQueue.Where(q => q.Id == id && q.Status == QueueStatus.AwaitingImport)
                .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Importing), ct), ct);
            if (claimed == 0) return ConflictMsg("error.queue.notAwaitingImport");

            db.Entry(item).Property(q => q.Status).OriginalValue = QueueStatus.Importing;
            item.Status = QueueStatus.Importing;
            return await SettleImportAsync(item, request, ct);
        } finally { TorrentImportService.EndManualImport(item.Id); }
    }

    async Task<IActionResult> SettleImportAsync(DownloadQueueItem item, ImportDecisionDto request, CancellationToken ct) {
        if (request.Mode == ImportDecision.Reject) {
            item.Status = QueueStatus.Cancelled;
            item.CompletedAt = UtcNow;
            item.SetError("error.download.importRejected");
            if (TorrentUpgradeInfo.Parse(item.UpgradeInfoJson) is { } rejected) {
                rejected.Outcome = TorrentUpgradeOutcomes.Rejected;
                item.UpgradeInfoJson = rejected.Serialize();
            }
            await db.SaveChangesAsync(ct);
            await batches.DiscardAsync(item.SeriesId, item.Id);
            await Broadcast(item);
            return NoContent();
        }
        var mode = request.Mode == ImportDecision.Replace ? TorrentImportMode.Replace : TorrentImportMode.SkipExisting;
        await Broadcast(item);
        TorrentImportOutcome outcome;
        try {
            var contentPath = await importer.ResolveContentPathAsync(item, ct);
            var skipFiles = request.SkipFiles is { Count: > 0 } skip ? skip.ToHashSet(Ord) : null;
            outcome = await importer.ImportAsync(item, item.Series!, contentPath, mode, ct, skipFiles: skipFiles);
        } catch (Exception ex) {

            item.Status = QueueStatus.AwaitingImport;
            item.SetRawError(ex.Message);
            await db.SaveChangesAsync(CancellationToken.None);
            await Broadcast(item);
            throw;
        }
        if (outcome.ErrorKey == TorrentImportService.NoLongerImportingKey) {

            db.Entry(item).State = EntityState.Detached;
            return ConflictMsg(outcome.ErrorKey);
        }
        if (outcome.ErrorKey == TorrentImportService.SeriesChangedKey) {

            if (await db.DownloadQueue.AnyAsync(q => q.Id == item.Id, ct)) {
                item.Status = QueueStatus.AwaitingImport;
                item.SetError(outcome.ErrorKey);
                await db.SaveChangesAsync(ct);
                await Broadcast(item);
            }
            return ConflictMsg(outcome.ErrorKey);
        }
        if (!outcome.Applied) {
            item.Status = QueueStatus.Failed;
            var rendered = outcome.ErrorKey is not null
                ? Localizer.Get(outcome.ErrorKey, outcome.ErrorArgs) + (outcome.Error is null ? "" : $": {outcome.Error}")
                : outcome.Error;
            if (outcome.ErrorKey is not null) item.SetError(outcome.ErrorKey, outcome.ErrorArgs, outcome.Error);
            else item.SetRawError(outcome.Error);
            await db.SaveChangesAsync(CancellationToken.None);
            await Broadcast(item);
            return Conflict(new { error = rendered });
        }

        item.Status = QueueStatus.Completed;
        item.CompletedAt = UtcNow;
        item.PagesDone = item.PagesTotal;
        item.ClearError();
        await importer.TryMarkForClientRemovalAsync(item, outcome, settledByUser: true);

        await db.SaveChangesAsync(CancellationToken.None);
        await Broadcast(item);
        try { await importer.ApplyNamingAsync(item.Series!, outcome.ImportedPaths, ct); } finally {
            if (outcome.Imported > 0 || outcome.Linked > 0 || outcome.Deleted > 0)
                await events.ChapterImported(item.SeriesId, 0, item.Series!.RootFolderId);
        }
        if (outcome.Imported > 0) await ChapterFileMeasureJob.TriggerAsync(schedulerFactory, logger);
        return Ok(new ImportDecisionResultDto(outcome.Imported, outcome.Linked, outcome.Skipped, outcome.Deleted));
    }

    Task Broadcast(DownloadQueueItem item) =>
        events.QueueUpdated(QueueItemDto.FromEntity(item, chapter: null, item.Series!, "torrent"));
    [Authorize(ManageDownloadQueue), HttpDelete("{id:int}")]
    public async Task<IActionResult> Remove(int id, CancellationToken ct = default, bool blockRelease = true, [FromServices] ICurrentUser? user = null) {

        var row = await db.DownloadQueue.AsNoTracking().FirstOrDefaultAsync(q => q.Id == id, ct);
        if (row is null) return NotFound();

        var torrent = row.Protocol == AcquisitionProtocol.Torrent;
        if (torrent && TorrentImportService.IsImportRunning(id)) return ConflictMsg("error.queue.importInProgress");
        var (removal, removedFrom) = await QueueItemCancellation.RemoveOrCancelReadingAsync(db, queue, id, ct, spareImporting: torrent);
        if (removal == RowCancellation.Importing) return ConflictMsg("error.queue.importInProgress");
        if (removal is not RowCancellation.Settled) {
            if (blockRelease && row.Protocol == AcquisitionProtocol.Torrent)
                await BlockReleasesAsync([(row.SeriesId, row.ReleaseInfoJson)], user, ct);

            await batches.DiscardAsync(row.SeriesId, id);

            if (!torrent && removedFrom is { } from)
                removedRows?.Remember(row, from, deleted: removal == RowCancellation.Removed);
        }
        return NoContent();
    }

    [Authorize(ManageDownloadQueue), HttpPost("{id:int}/restore")]
    public async Task<IActionResult> Restore(int id, CancellationToken ct) {

        if (removedRows is null || !removedRows.TryPeek(id, out var peeked) ||
            !await db.Series.AnyAsync(s => s.Id == peeked.Row.SeriesId, ct) ||
            !removedRows.TryTake(id, out var removed))
            return NotFound();
        if (!removed.Deleted && !await db.DownloadQueue.AnyAsync(q => q.Id == id && q.Status == QueueStatus.Cancelled, ct)) {

            return NotFound();
        }
        var item = removed.Row;
        item.Id = 0;
        db.DownloadQueue.Add(item);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) when (item.ChapterId is { } chapterId) {

            db.ChangeTracker.Clear();
            return await db.DownloadQueue.AnyAsync(q => q.ActiveChapterId == chapterId, ct)
                ? ConflictMsg("error.chapter.alreadyQueued")
                : NotFound();
        }
        if (!removed.Deleted && !queue.IsOwned(id)) {

            await db.DownloadQueue.Where(q => q.Id == id && q.Status == QueueStatus.Cancelled)
                .ExecuteDeleteAsync(CancellationToken.None);
        }
        await queue.SignalAsync(item.Id, ct);
        return NoContent();
    }

    async Task BlockReleasesAsync(IEnumerable<(int SeriesId, string? ReleaseInfoJson)> releases, ICurrentUser? user, CancellationToken ct) {
        int? userId = user is { IsAuthenticated: true } ? user.UserId : null;
        var now = UtcNow;
        foreach (var (seriesId, json) in releases)
            await TorrentUpgradeService.DeclineAsync(db, seriesId, json, userId, now, ct);
        await db.SaveChangesAsync(ct);
    }

    [HttpGet("failed")]
    public async Task<IActionResult> Failed(CancellationToken ct) {
        var groups = await db.DownloadQueue.Where(q => q.Status == QueueStatus.Failed)
            .GroupBy(
        q => new { q.ErrorKey, Source = q.SourceMapping != null ? q.SourceMapping.SourceName : q.Protocol == AcquisitionProtocol.Torrent ? DownloadQueueService.TorrentSourceName : DownloadQueueService.UnknownSourceName})
            .Select(g => new QueueFailureGroupDto(g.Key.ErrorKey, g.Key.Source, g.Count()))
            .ToListAsync(ct);
        return Ok(groups.OrderByDescending(g => g.Count).ThenBy(g => g.SourceName, Ord).ToList());
    }

    [Authorize(ManageDownloadQueue), HttpPost("retry-failed")]
    public async Task<IActionResult> RetryFailed(QueueFailedActionDto? request, CancellationToken ct) {
        var retried = await queue.RetryFailedAsync(request?.Reason, request?.Source, db.Scope, ct);
        return Ok(new QueueBulkResultDto(retried));
    }

    [Authorize(ManageDownloadQueue), HttpPost("remove-failed")]
    public async Task<IActionResult> RemoveFailed(QueueFailedActionDto? request, [FromServices] ICurrentUser? user, CancellationToken ct) {
        var rows = await DownloadQueueService.FailedWhere(db.DownloadQueue.AsNoTracking(), request?.Reason, request?.Source)
            .Select(q => new { q.Id, q.SeriesId, q.Protocol, q.ReleaseInfoJson })
            .ToListAsync(ct);
        var removed = new List<(int Id, int SeriesId, string? ReleaseInfoJson, AcquisitionProtocol Protocol)>();
        foreach (var chunk in rows.Chunk(500)) {
            var ids = chunk.Select(r => r.Id).ToList();

            await db.DownloadQueue.Where(q => ids.Contains(q.Id) && q.Status == QueueStatus.Failed).ExecuteDeleteAsync(ct);
            var remaining = (await db.DownloadQueue.AsNoTracking().Where(q => ids.Contains(q.Id)).Select(q => q.Id).ToListAsync(ct))
                .ToHashSet();
            removed.AddRange(chunk.Where(r => !remaining.Contains(r.Id)).Select(r => (r.Id, r.SeriesId, r.ReleaseInfoJson, r.Protocol)));
        }
        if (request?.BlockReleases ?? true)
            await BlockReleasesAsync(
                removed.Where(r => r.Protocol == AcquisitionProtocol.Torrent).Select(r => (r.SeriesId, r.ReleaseInfoJson)),
                user, ct);
        foreach (var row in removed) await batches.DiscardAsync(row.SeriesId, row.Id);
        return Ok(new QueueBulkResultDto(removed.Count));
    }

    [Authorize(ManageDownloadQueue), HttpDelete]
    public async Task<IActionResult> Clear(CancellationToken ct) {
        var items = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .Select(q => new { q.Id, q.SeriesId })
            .ToListAsync(ct);

        var pending = new[] { QueueStatus.Queued, QueueStatus.Failed, QueueStatus.RateLimited, QueueStatus.Resolving, QueueStatus.Waiting };
        var terminal = new[] { QueueStatus.Completed, QueueStatus.Cancelled };
        var ids = items.Select(i => i.Id).ToList();
        for (var pass = 0; pass < 3; pass++) {
            var changed = 0;
            foreach (var chunk in ids.Chunk(500)) {
                foreach (var id in chunk) queue.CancelWork(id);
                var rows = db.DownloadQueue.Where(q => chunk.Contains(q.Id));
                changed += await rows.Where(q => pending.Contains(q.Status)).ExecuteDeleteAsync(ct);
                changed += await rows
                    .Where(q => !pending.Contains(q.Status) && !terminal.Contains(q.Status) &&
                                !(q.Protocol == AcquisitionProtocol.Torrent && q.Status == QueueStatus.Importing))
                    .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct);
            }
            if (changed == 0) break;
        }

        foreach (var chunk in ids.Chunk(500))
            foreach (var orphan in await db.DownloadQueue.AsNoTracking()
                         .Where(q => chunk.Contains(q.Id) && q.Protocol == AcquisitionProtocol.Torrent && q.Status == QueueStatus.Importing)
                         .Select(q => q.Id)
                         .ToListAsync(ct))
                await TorrentImportService.UnderImportGateAsync(
                    async () => !TorrentImportService.IsImportRunning(orphan) && await db.DownloadQueue.Where(q => q.Id == orphan && q.Status == QueueStatus.Importing).ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct) > 0,
                    ct);
        Dictionary<int, QueueStatus> statuses = [];
        foreach (var chunk in ids.Chunk(500))
            foreach (var row in await db.DownloadQueue.AsNoTracking().Where(q => chunk.Contains(q.Id)).Select(q => new { q.Id, q.Status })
                         .ToListAsync(ct))
                statuses[row.Id] = row.Status;
        var cleared = 0;
        foreach (var item in items) {
            if (statuses.TryGetValue(item.Id, out var status) && status != QueueStatus.Cancelled) continue;
            cleared++;
            await batches.DiscardAsync(item.SeriesId, item.Id);
        }
        return Ok(new QueueClearDto(cleared));
    }
}
