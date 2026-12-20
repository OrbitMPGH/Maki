namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/queue")]
public class QueueController(
    ILocalizer localizer, MakiDbContext db, DownloadQueueService queue, DownloadBatchNotifier batches,
    DownloadPauseService pauses, SourceRegistry sourceRegistry, TorrentImportService importer, EventBroadcaster events,
    ISchedulerFactory schedulerFactory, ILogger<QueueController> logger, DownloadDiskHold? diskHold = null,
    RemovedQueueRows? removedRows = null)
    : ControllerBase {
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 200, [FromQuery] int? seriesId = null, CancellationToken ct = default) {
        pageSize = Math.Clamp(pageSize, 1, 200);
        page = Math.Clamp(page, 1, int.MaxValue / pageSize);
        var query = db.DownloadQueue.Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled);
        if (seriesId is { } onlySeries) query = query.Where(q => q.SeriesId == onlySeries);
        var total = await query.CountAsync(ct);
        // A parked import sorts first: nothing settles it but the user, and past the first page its
        // row (and the review it opens) would never be drawn while the badge still counts it.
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
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, [FromQuery] string? status = null,
        [FromQuery] string? search = null, CancellationToken ct = default) {
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Clamp(page, 1, int.MaxValue / pageSize);
        var query = HistoryQuery(status, search);
        var total = await query.CountAsync(ct);
        // Id breaks ties so rows sharing a timestamp cannot repeat or vanish between pages.
        var rows = await Rows(
        query.OrderByDescending(q => q.CompletedAt ?? q.QueuedAt).ThenByDescending(q => q.Id).Skip((page - 1) * pageSize).Take(pageSize))
            .ToListAsync(ct);
        return Ok(new QueueHistoryDto(await HistoryDtosAsync(rows, ct), total, page, pageSize));
    }

    [HttpGet("history/grouped")]
    public async Task<IActionResult> GroupedHistory(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, [FromQuery] string? status = null,
        [FromQuery] string? search = null, CancellationToken ct = default) {
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Clamp(page, 1, int.MaxValue / pageSize);
        // Every settled row, slim: housekeeping keeps 30 days of them, so this stays small.
        var slim = await HistoryQuery(status, search).OrderByDescending(q => q.CompletedAt ?? q.QueuedAt).ThenByDescending(q => q.Id)
            .Select(
        q => new QueueHistoryRuns.Row(
            q.Id, q.SeriesId, q.Status, q.CompletedAt ?? q.QueuedAt,
            q.ChapterId == null ? QueueHistoryRuns.Kind.Alone : q.UpgradeInfoJson != null ? QueueHistoryRuns.Kind.Upgrade : QueueHistoryRuns.Kind.Download))
            .ToListAsync(ct);
        var runs = QueueHistoryRuns.Group(slim);
        var pageRuns = runs.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        var rows = new List<QueueRow>();
        foreach (var chunk in pageRuns.SelectMany(r => r).Chunk(500))
            rows.AddRange(await Rows(db.DownloadQueue.Where(q => chunk.Contains(q.Id))).ToListAsync(ct));
        var byId = (await HistoryDtosAsync(rows, ct)).ToDictionary(d => d.Id);
        var entries = pageRuns.Select(run => run.Select(id => byId.GetValueOrDefault(id)).OfType<QueueItemDto>().ToList())
            .Where(items => items.Count > 0)
            .Select(items => new QueueHistoryEntryDto(items))
            .ToList();
        return Ok(new QueueHistoryGroupsDto(entries, runs.Count, slim.Count, page, pageSize));
    }

    private IQueryable<DownloadQueueItem> HistoryQuery(string? status, string? search) {
        var query = status?.ToLowerInvariant() switch {
            "completed" => db.DownloadQueue.Where(q => q.Status == QueueStatus.Completed),
            "cancelled" => db.DownloadQueue.Where(q => q.Status == QueueStatus.Cancelled),
            "upgrades" => db.DownloadQueue.Where(q => (q.Status == QueueStatus.Completed || q.Status == QueueStatus.Cancelled) && q.UpgradeInfoJson != null),
            _ => db.DownloadQueue.Where(q => q.Status == QueueStatus.Completed || q.Status == QueueStatus.Cancelled),
        };
        if (!string.IsNullOrWhiteSpace(search)) {
            var pattern = "%" + LikeEscape(search.Trim()) + "%";
            query = query.Where(q => q.Series != null && EF.Functions.Like(q.Series.Title, pattern, "\\"));
        }
        return query;
    }

    private static string LikeEscape(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    private async Task<List<QueueItemDto>> HistoryDtosAsync(List<QueueRow> rows, CancellationToken ct) {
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
    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPut("pause")]
    public async Task<IActionResult> Pause([FromBody] QueuePauseRequestDto request, CancellationToken ct) {
        string? source = null;
        if (!string.IsNullOrWhiteSpace(request.Source)) {
            source = sourceRegistry.Find(request.Source)?.Name;
            if (source is null) return this.Fail(localizer, "error.queue.pauseUnknownSource");
        }
        DateTime? until = request.ResumeAt is { } at
            ? at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime()
            : null;
        if (until <= DateTime.UtcNow) return this.Fail(localizer, "error.queue.pauseResumeInPast");
        return Ok(await ChangePauseAsync(await pauses.PauseAsync(source, until, ct), ct));
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpDelete("pause")]
    public async Task<IActionResult> Resume([FromQuery] string? source, CancellationToken ct) {
        // Canonicalised like the pause, so a differently cased name lifts it; a name no source answers
        // to any more is taken as given, or a pause on a source since removed could never be lifted.
        var name = string.IsNullOrWhiteSpace(source) ? null : sourceRegistry.Find(source)?.Name ?? source;
        return Ok(await ChangePauseAsync(await pauses.ResumeAsync(name, ct), ct));
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPut("pause/series")]
    public async Task<IActionResult> PauseSeries([FromBody] QueueSeriesPauseRequestDto request, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == request.SeriesId, ct)) return NotFound();
        DateTime? until = request.ResumeAt is { } at
            ? at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime()
            : null;
        if (until <= DateTime.UtcNow) return this.Fail(localizer, "error.queue.pauseResumeInPast");
        return Ok(await ChangePauseAsync(await pauses.PauseSeriesAsync(request.SeriesId, until, ct), ct));
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpDelete("pause/series/{seriesId:int}")]
    public async Task<IActionResult> ResumeSeries(int seriesId, CancellationToken ct) =>
        Ok(await ChangePauseAsync(await pauses.ResumeSeriesAsync(seriesId, ct), ct));
    [HttpGet("eta")]
    public async Task<IActionResult> Eta([FromServices] DownloadQueueEta eta, CancellationToken ct) =>
        Ok(await eta.EstimateAsync(db, ct));
    private async Task<QueuePauseDto> ChangePauseAsync(DownloadPauseState state, CancellationToken ct) {
        var dto = await QueuePauseDto.CreateAsync(state, diskHold?.Current, db, ct);
        try { await events.QueuePauseChanged(); } catch (Exception ex) when (ex is not OperationCanceledException) {
            // The pause is already saved; open pages pick it up on their next poll.
            logger.LogWarning(ex, "Could not broadcast the download pause change");
        }
        queue.WakePoll();
        await queue.WakeWorkersAsync(ct);
        return dto;
    }

    private sealed record QueueRow(DownloadQueueItem Item, Chapter? Chapter, Series? Series, string SourceName);
    private static IQueryable<QueueRow> Rows(IQueryable<DownloadQueueItem> query) =>
        query.AsNoTracking().Select(
        q => new QueueRow(q, q.Chapter == null ? null : new Chapter { Id = q.Chapter.Id, Number = q.Chapter.Number, Volume = q.Chapter.Volume, Title = q.Chapter.Title, IsOneShot = q.Chapter.IsOneShot}, q.Series == null ? null : new Series {
        Id = q.Series.Id, Title = q.Series.Title, CoverPath = q.Series.CoverPath,
        LastMetadataRefresh = q.Series.LastMetadataRefresh, RootFolderId = q.Series.RootFolderId}, q.SourceMapping != null ? q.SourceMapping.SourceName : q.Protocol == AcquisitionProtocol.Torrent ? "torrent" : "?"));
    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPut("reorder")]
    public async Task<IActionResult> Reorder([FromBody] ReorderQueueDto request, CancellationToken ct) {
        await queue.ReorderAsync(request.OrderedIds, ct, request.MovedId);
        return NoContent();
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPost("{id:int}/retry")]
    public async Task<IActionResult> Retry(int id, CancellationToken ct, [FromServices] TorrentPollState? pollState = null) {
        var item = await db.DownloadQueue.FindAsync([id], ct);
        if (item is null) return NotFound();
        if (item.Status != QueueStatus.Failed) return this.Conflict(localizer, "error.queue.onlyFailedCanRetry");
        // The chapter was queued again after this row failed, and only one row per chapter may be active.
        if (item.ChapterId is { } retryChapterId &&
            await db.DownloadQueue.AnyAsync(q => q.ActiveChapterId == retryChapterId, ct))
            return this.Conflict(localizer, "error.chapter.alreadyQueued");
        if ((await queue.ReleaseOutrankedSourcesAsync(db, [item], ct)).Contains(item.Id))
            return this.Conflict(localizer, "error.queue.onlyFailedCanRetry");
        // Scraper item with no mapping: it failed before ResolveAndActivateAsync could set one, or the
        // release above dropped a source that is no longer the first choice. Resolving it here shows
        // the source it will use straight away, instead of a Queued row the processor resolves later.
        // Torrent items never carry a SourceMappingId.
        if (item.Protocol == AcquisitionProtocol.Scraper && item.SourceMappingId is null) {
            if (item.ChapterId is not { } unresolvedChapterId) return this.Conflict(localizer, "error.queue.noChapterToResolve");
            item.Status = QueueStatus.Resolving;
            item.ClearError();
            item.NextAttempt = null;
            if (await RetryConflictAsync(item, ct) is { } resolveConflict) return resolveConflict;
            _ = queue.ResolveAndActivateAsync(item.Id, unresolvedChapterId, CancellationToken.None);
            return NoContent();
        }
        // If this item's tracker is already cooling down from something else, land it in
        // RateLimited straight away instead of a "Queued" that never explains why it isn't moving.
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

    private async Task<IActionResult?> RetryConflictAsync(DownloadQueueItem item, CancellationToken ct) {
        if (await DownloadQueueService.SaveRequeueAsync(db, item, ct)) return null;
        return item.ChapterId is { } chapterId &&
               await db.DownloadQueue.AnyAsync(q => q.ActiveChapterId == chapterId && q.Id != item.Id, ct)
            ? this.Conflict(localizer, "error.chapter.alreadyQueued")
            : this.Conflict(localizer, "error.queue.onlyFailedCanRetry");
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpGet("{id:int}/import-plan")]
    public async Task<IActionResult> ImportPlan(int id, CancellationToken ct) {
        var item = await db.DownloadQueue.Include(q => q.Series).FirstOrDefaultAsync(q => q.Id == id, ct);
        if (item?.Series is null) return NotFound();
        if (item.Protocol != AcquisitionProtocol.Torrent) return this.Conflict(localizer, "error.queue.onlyTorrentImportable");
        var parsingFingerprint = NameParsingProfile.Current.Fingerprint;
        var contentPath = await importer.ResolveContentPathAsync(item, ct);
        var plan = await importer.PlanAsync(item, item.Series, contentPath, ct);
        return Ok(
        new { parsingFingerprint, plan.QueueItemId, plan.SeriesId, plan.SeriesTitle, plan.ReleaseName, plan.Files, error = plan.ErrorKey is not null ? localizer.Get(plan.ErrorKey, plan.ErrorArgs) : null, plan.HasConflicts, plan.NewChapterCount, plan.ReplacedFileCount, plan.IsUpgrade, plan.SuggestedSkips, plan.Chapters});
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPost("{id:int}/import")]
    public async Task<IActionResult> Import(int id, [FromBody] ImportDecisionDto request, CancellationToken ct) {
        var item = await db.DownloadQueue.Include(q => q.Series)!.ThenInclude(s => s!.RootFolder)
            .FirstOrDefaultAsync(q => q.Id == id, ct);
        if (item?.Series is null) return NotFound();
        if (item.Status != QueueStatus.AwaitingImport || !TorrentImportService.TryBeginManualImport(item.Id))
            return this.Conflict(localizer, "error.queue.notAwaitingImport");
        try {
            if (request.Mode != ImportDecision.Reject && request.ParsingFingerprint is { } reviewed &&
                reviewed != NameParsingProfile.Current.Fingerprint)
                return this.Conflict(localizer, "error.queue.planStale");
            // Conditional, so a second click or the poll job cannot take the same parked row: only
            // one caller moves it out of AwaitingImport.
            var claimed = await TorrentImportService.UnderImportGateAsync(() => db.DownloadQueue.Where(q => q.Id == id && q.Status == QueueStatus.AwaitingImport)
                .ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Importing), ct), ct);
            if (claimed == 0) return this.Conflict(localizer, "error.queue.notAwaitingImport");
            // The tracked copy has to agree with the row, or restoring AwaitingImport below would read
            // as no change and never be written.
            db.Entry(item).Property(q => q.Status).OriginalValue = QueueStatus.Importing;
            item.Status = QueueStatus.Importing;
            return await SettleImportAsync(item, request, ct);
        } finally { TorrentImportService.EndManualImport(item.Id); }
    }

    private async Task<IActionResult> SettleImportAsync(DownloadQueueItem item, ImportDecisionDto request, CancellationToken ct) {
        if (request.Mode == ImportDecision.Reject) {
            item.Status = QueueStatus.Cancelled;
            item.CompletedAt = DateTime.UtcNow;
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
            var skipFiles = request.SkipFiles is { Count: > 0 } skip ? skip.ToHashSet(StringComparer.Ordinal) : null;
            outcome = await importer.ImportAsync(item, item.Series!, contentPath, mode, ct, skipFiles: skipFiles);
        } catch (Exception ex) {
            // Back to AwaitingImport, not Failed. The guard at the top of this method is the only
            // way in, so a row left reading Importing could never be retried from here, and the
            // poll job skips it too, since parked items are the user's to settle. Restoring the
            // state it arrived in is what keeps a failed attempt retryable. That holds for a dropped
            // request too, whose token is already cancelled, hence the uncancellable save.
            item.Status = QueueStatus.AwaitingImport;
            item.SetRawError(ex.Message);
            await db.SaveChangesAsync(CancellationToken.None);
            await Broadcast(item);
            throw;
        }
        if (outcome.ErrorKey == TorrentImportService.NoLongerImportingKey) {
            // Settled by something else while this waited on the series lock; that outcome stands.
            db.Entry(item).State = EntityState.Detached;
            return this.Conflict(localizer, outcome.ErrorKey);
        }
        if (outcome.ErrorKey == TorrentImportService.SeriesChangedKey) {
            // Deleted: the row cascaded away with the series. Moved: still the user's to settle.
            if (await db.DownloadQueue.AnyAsync(q => q.Id == item.Id, ct)) {
                item.Status = QueueStatus.AwaitingImport;
                item.SetError(outcome.ErrorKey);
                await db.SaveChangesAsync(ct);
                await Broadcast(item);
            }
            return this.Conflict(localizer, outcome.ErrorKey);
        }
        if (!outcome.Applied) {
            item.Status = QueueStatus.Failed;
            var rendered = outcome.ErrorKey is not null
                ? localizer.Get(outcome.ErrorKey, outcome.ErrorArgs) + (outcome.Error is null ? "" : $": {outcome.Error}")
                : outcome.Error;
            if (outcome.ErrorKey is not null) item.SetError(outcome.ErrorKey, outcome.ErrorArgs, outcome.Error);
            else item.SetRawError(outcome.Error);
            await db.SaveChangesAsync(CancellationToken.None);
            await Broadcast(item);
            return Conflict(new { error = rendered });
        }
        // The files are in the library. A dropped request must not leave the row reading Importing, which the
        // poll hands back to the user as a release still to import.
        item.Status = QueueStatus.Completed;
        item.CompletedAt = DateTime.UtcNow;
        item.PagesDone = item.PagesTotal;
        item.ClearError();
        await importer.TryMarkForClientRemovalAsync(item, outcome, settledByUser: true);
        // Saved before the rename: its active-download check re-queries this row, and an item still
        // reading as in-flight makes it refuse to name the files it just imported.
        await db.SaveChangesAsync(CancellationToken.None);
        await Broadcast(item);
        try { await importer.ApplyNamingAsync(item.Series!, outcome.ImportedPaths, ct); } finally {
            if (outcome.Imported > 0 || outcome.Linked > 0 || outcome.Deleted > 0)
                await events.ChapterImported(item.SeriesId, 0, item.Series!.RootFolderId);
        }
        if (outcome.Imported > 0) await ChapterFileMeasureJob.TriggerAsync(schedulerFactory, logger);
        return Ok(new ImportDecisionResultDto(outcome.Imported, outcome.Linked, outcome.Skipped, outcome.Deleted));
    }

    private Task Broadcast(DownloadQueueItem item) =>
        events.QueueUpdated(QueueItemDto.FromEntity(item, chapter: null, item.Series!, "torrent"));
    [Authorize(Policy = Policies.ManageDownloadQueue), HttpDelete("{id:int}")]
    public async Task<IActionResult> Remove(int id, CancellationToken ct = default, [FromQuery] bool blockRelease = true, [FromServices] ICurrentUser? user = null) {
        // The whole row, so Undo can put a chapter row back as it was (see Restore).
        var row = await db.DownloadQueue.AsNoTracking().FirstOrDefaultAsync(q => q.Id == id, ct);
        if (row is null) return NotFound();
        // A running import writes its own outcome over whatever this would leave; it has to finish first. A row
        // left reading Importing by a restart has no import behind it and is removed like any other.
        var torrent = row.Protocol == AcquisitionProtocol.Torrent;
        if (torrent && TorrentImportService.IsImportRunning(id)) return this.Conflict(localizer, "error.queue.importInProgress");
        var (removal, removedFrom) = await QueueItemCancellation.RemoveOrCancelReadingAsync(db, queue, id, ct, spareImporting: torrent);
        if (removal == RowCancellation.Importing) return this.Conflict(localizer, "error.queue.importInProgress");
        if (removal is not RowCancellation.Settled) {
            if (blockRelease && row.Protocol == AcquisitionProtocol.Torrent)
                await BlockReleasesAsync([(row.SeriesId, row.ReleaseInfoJson)], user, ct);
            // The item will never report an outcome now, so let go of it, otherwise it holds its
            // series' download batch open and the batch's summary never fires.
            await batches.DiscardAsync(row.SeriesId, id);
            // A torrent row also comes out of the client, which an Undo could not take back.
            if (!torrent && removedFrom is { } from)
                removedRows?.Remember(row, from, deleted: removal == RowCancellation.Removed);
        }
        return NoContent();
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPost("{id:int}/restore")]
    public async Task<IActionResult> Restore(int id, CancellationToken ct) {
        // Checked through the caller's library scope before the entry is used up, as Remove found the row.
        if (removedRows is null || !removedRows.TryPeek(id, out var peeked) ||
            !await db.Series.AnyAsync(s => s.Id == peeked.Row.SeriesId, ct) ||
            !removedRows.TryTake(id, out var removed))
            return NotFound();
        if (!removed.Deleted && !await db.DownloadQueue.AnyAsync(q => q.Id == id && q.Status == QueueStatus.Cancelled, ct)) {
            // Settled some other way since (a worker that finished regardless, a cleared history).
            return NotFound();
        }
        var item = removed.Row;
        item.Id = 0;
        db.DownloadQueue.Add(item);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) when (item.ChapterId is { } chapterId) {
            // Queued again in the meantime, and only one row per chapter may be active; or the chapter has gone.
            db.ChangeTracker.Clear();
            return await db.DownloadQueue.AnyAsync(q => q.ActiveChapterId == chapterId, ct)
                ? this.Conflict(localizer, "error.chapter.alreadyQueued")
                : NotFound();
        }
        if (!removed.Deleted && !queue.IsOwned(id)) {
            // Nothing claims a Cancelled row, so one unowned now stays unowned.
            await db.DownloadQueue.Where(q => q.Id == id && q.Status == QueueStatus.Cancelled)
                .ExecuteDeleteAsync(CancellationToken.None);
        }
        await queue.SignalAsync(item.Id, ct);
        return NoContent();
    }

    private async Task BlockReleasesAsync(IEnumerable<(int SeriesId, string? ReleaseInfoJson)> releases, ICurrentUser? user, CancellationToken ct) {
        int? userId = user is { IsAuthenticated: true } ? user.UserId : null;
        var now = DateTime.UtcNow;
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
        return Ok(groups.OrderByDescending(g => g.Count).ThenBy(g => g.SourceName, StringComparer.Ordinal).ToList());
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPost("retry-failed")]
    public async Task<IActionResult> RetryFailed([FromBody] QueueFailedActionDto? request, CancellationToken ct) {
        var retried = await queue.RetryFailedAsync(request?.Reason, request?.Source, db.Scope, ct);
        return Ok(new QueueBulkResultDto(retried));
    }

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpPost("remove-failed")]
    public async Task<IActionResult> RemoveFailed([FromBody] QueueFailedActionDto? request, [FromServices] ICurrentUser? user, CancellationToken ct) {
        var rows = await DownloadQueueService.FailedWhere(db.DownloadQueue.AsNoTracking(), request?.Reason, request?.Source)
            .Select(q => new { q.Id, q.SeriesId, q.Protocol, q.ReleaseInfoJson })
            .ToListAsync(ct);
        var removed = new List<(int Id, int SeriesId, string? ReleaseInfoJson, AcquisitionProtocol Protocol)>();
        foreach (var chunk in rows.Chunk(500)) {
            var ids = chunk.Select(r => r.Id).ToList();
            // Conditional on Failed: a row retried or completed since the read is not this call's to delete.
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

    [Authorize(Policy = Policies.ManageDownloadQueue), HttpDelete]
    public async Task<IActionResult> Clear(CancellationToken ct) {
        var items = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status != QueueStatus.Completed && q.Status != QueueStatus.Cancelled)
            .Select(q => new { q.Id, q.SeriesId })
            .ToListAsync(ct);
        // Two statements per chunk instead of three queries per row. Each is conditional on the status,
        // so a worker that completed or claimed a row meanwhile is not overwritten; a row that moved
        // from pending to in-flight between the statements is picked up by the next pass.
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
        // A torrent row reading Importing with no import behind it lost that import to a restart. Read before
        // asking, since an import registers before it claims the row.
        foreach (var chunk in ids.Chunk(500))
            foreach (var orphan in await db.DownloadQueue.AsNoTracking()
                         .Where(q => chunk.Contains(q.Id) && q.Protocol == AcquisitionProtocol.Torrent && q.Status == QueueStatus.Importing)
                         .Select(q => q.Id)
                         .ToListAsync(ct))
                await TorrentImportService.UnderImportGateAsync(
                    async () => !TorrentImportService.IsImportRunning(orphan) && await db.DownloadQueue.Where(q => q.Id == orphan && q.Status == QueueStatus.Importing).ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, QueueStatus.Cancelled), ct) > 0,
                    ct);
        var statuses = new Dictionary<int, QueueStatus>();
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
