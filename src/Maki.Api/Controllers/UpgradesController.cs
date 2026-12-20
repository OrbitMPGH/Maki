namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/upgrades")]
public class UpgradesController(UpgradeEvaluationService upgrades, MakiDbContext db, ILocalizer localizer, ILogger<UpgradesController> logger)
    : MakiControllerBase(localizer) {
    [HttpGet("scan/status")]
    public async Task<IActionResult> ScanStatus(int seriesId, [FromServices] UpgradeScanTracker tracker, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        return tracker.Status(seriesId) is { } status ? Ok(status) : NoContent();
    }

    [HttpGet("cutoff-unmet")]
    public async Task<IActionResult> CutoffUnmet(
        int? seriesId, int page = 1,
        int pageSize = UpgradeEvaluationService.DefaultPageSize, CancellationToken ct = default) =>
        Ok(await upgrades.CutoffUnmetAsync(seriesId, page, pageSize, ct));
    [HttpGet("summary")]
    public async Task<IActionResult> Summary([FromServices] UpgradeTrashService trash, [FromServices] IAppSettings settings, CancellationToken ct) {
        var summary = await upgrades.SummaryAsync(ct);
        var (bytes, files) = await trash.SizeAsync(ct);
        return Ok(
            summary with {
            TrashBytes = bytes, TrashFiles = files, LastScanDate = await settings.GetAsync(UpgradesLastScanDate, ct),
            ScanRunning = UpgradeScanService.IsRunning,
            PendingProposals = await db.TorrentProposals.CountAsync(p => p.Status == TorrentProposalStatus.Pending, ct),
            LastVolumeSearchDate = await settings.GetAsync(UpgradesLastVolumeSearchDate, ct)});
    }

    [Authorize(DownloadChapters), HttpGet("proposals")]
    public async Task<IActionResult> Proposals(int? seriesId, string? status = "pending", CancellationToken ct = default) {
        var query = db.TorrentProposals.AsNoTracking();
        if (seriesId is { } only) query = query.Where(p => p.SeriesId == only);
        if (!Blank(status) && !status.Equals("all", OrdinalIgnoreCase)) {
            if (!Enum.TryParse<TorrentProposalStatus>(status, ignoreCase: true, out var wanted) ||
                !Enum.IsDefined(wanted) || int.TryParse(status, out _))
                return Ok(Array.Empty<object>());
            query = query.Where(p => p.Status == wanted);
        }
        var rows = await query.OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
            .Select(
        p => new { Proposal = p, Series = db.Series.Where(s => s.Id == p.SeriesId).Select(s => new { s.Title, s.CoverPath, s.LastMetadataRefresh }).FirstOrDefault()})
            .ToListAsync(ct);
        return Ok(rows.Select(r => ProposalDto(r.Proposal, r.Series?.Title,
            SeriesDto.CoverUrlFor(r.Proposal.SeriesId, r.Series?.CoverPath, r.Series?.LastMetadataRefresh))).ToList());
    }

    [Authorize(DownloadChapters), HttpPost("proposals/{id:int}/grab")]
    public async Task<IActionResult> GrabProposal(int id, [FromServices] TorrentUpgradeService torrents, [FromServices] ICurrentUser user, CancellationToken ct) {
        try {
            var (queueItemId, error) = await torrents.GrabProposalAsync(id, user.UserId, ct);
            return error switch {
                ProposalActionError.NotFound => NotFoundMsg("error.upgrades.proposalNotFound"),
                ProposalActionError.Resolved => ConflictMsg("error.upgrades.proposalResolved"),
                _ => Ok(new { queueItemId })
            };
        } catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) {
            return Fail("error.upgrades.grabFailed", new { detail = ex.Message });
        }
    }

    [Authorize(DownloadChapters), HttpPost("proposals/{id:int}/dismiss")]
    public async Task<IActionResult> DismissProposal(int id, [FromServices] TorrentUpgradeService torrents, [FromServices] ICurrentUser user, CancellationToken ct) =>
        await torrents.DismissAsync(id, user.UserId, ct) switch {
            ProposalActionError.NotFound => NotFoundMsg("error.upgrades.proposalNotFound"),
            ProposalActionError.Resolved => ConflictMsg("error.upgrades.proposalResolved"),
            _ => NoContent()
        };
    [Authorize(DownloadChapters), HttpPost("proposals/{id:int}/unblock")]
    public async Task<IActionResult> UnblockProposal(int id, CancellationToken ct) {
        var row = await db.TorrentProposals.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (row is null) return NotFoundMsg("error.upgrades.proposalNotFound");
        if (row.Status != TorrentProposalStatus.Dismissed) return ConflictMsg("error.upgrades.proposalResolved");
        row.Status = TorrentProposalStatus.Expired;
        row.ResolvedAtUtc = UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [Authorize(DownloadChapters), HttpPost("volume-search")]
    public async Task<IActionResult> VolumeSearch(
        VolumeSearchRequest? request, [FromServices] TorrentUpgradeService torrents,
        [FromServices] ISchedulerFactory schedulerFactory, [FromServices] ICurrentUser user, CancellationToken ct) {
        if (request?.SeriesId is not { } seriesId) {
            if (!user.Permissions.Grants(MakiPermission.Admin)) return Forbid();
            if (UpgradeVolumeSearchJob.IsRunning) return ConflictMsg("error.upgrades.scanRunning");
            await UpgradeVolumeSearchJob.TriggerAsync(schedulerFactory, logger);
            return Accepted(new { started = true });
        }
        var target = await db.Series.Where(s => s.Id == seriesId).Select(s => new { s.ArchivedAt }).FirstOrDefaultAsync(ct);
        if (target is null) return NotFound();
        if (target.ArchivedAt is not null) return ConflictMsg("error.series.archived");
        if (UpgradeVolumeSearchJob.IsRunning) return ConflictMsg("error.upgrades.scanRunning");
        var result = await torrents.SearchSeriesAsync(seriesId, ct, ignoreGlobalSwitch: true, missing: true);
        return Ok(new SeriesVolumeSearchResultDto(result.Searched, result.ResultCount, result.Grabbed, result.ProposalId, result.Reason));
    }

    static TorrentProposalDto ProposalDto(TorrentProposal p, string? seriesTitle, string? coverUrl) {
        var stored = Deserialize<StoredReleaseSpan>(p.SpanJson) ?? new StoredReleaseSpan(null, []);
        var tier = QualityTierResolver.Resolve(null, p.Title, p.Title, stored.Volumes is not null || stored.WholeSeries);
        return new TorrentProposalDto(
            p.Id, p.SeriesId, seriesTitle ?? "", p.Title, p.Indexer, p.SizeBytes,
            ReleaseSpanDto.From(stored.ToSpan(), stored.WholeSeries), Deserialize<List<string>>(p.ReasonsJson) ?? [],
            p.UpgradeCount, p.AlreadyMetCount, p.SkippedCount, p.MissingCount, p.UnknownCount, p.Score, QualityNames.Tier(tier),
            p.Status.ToString().ToLowerInvariant(), p.CreatedAtUtc, p.ResolvedAtUtc, p.QueueItemId, coverUrl);
    }

    static T? Deserialize<T>(string json) {
        try { return System.Text.Json.JsonSerializer.Deserialize<T>(json, QualitySnapshot.Json); } catch (System.Text.Json.JsonException) { return default; }
    }

    [Authorize(DownloadChapters), HttpPost("scan")]
    public async Task<IActionResult> Scan(
        UpgradeScanRequest? request, [FromServices] UpgradeScanService scans,
        [FromServices] ISchedulerFactory schedulerFactory, [FromServices] ICurrentUser user,
        [FromServices] UpgradeScanTracker tracker, CancellationToken ct) {
        if (request is { SeriesId: not null, ChapterId: not null })
            return Fail("error.upgrades.scanTargetAmbiguous");
        if (request is null || (request.SeriesId is null && request.ChapterId is null)) {
            if (!user.Permissions.Grants(MakiPermission.Admin)) return Forbid();
            if (UpgradeScanService.IsRunning) return ConflictMsg("error.upgrades.scanRunning");
            await UpgradeScanJob.TriggerAsync(schedulerFactory, logger);
            return Accepted(new { started = true });
        }
        if (request.ChapterId is { } chapterId) {
            if (await db.Chapters.AnyAsync(c => c.Id == chapterId && c.Series!.ArchivedAt != null, ct))
                return ConflictMsg("error.series.archived");
            if (!await db.Chapters.AnyAsync(c => c.Id == chapterId && c.ChapterFileId != null, ct))
                return NotFoundMsg("error.upgrades.chapterHasNoFile");
        } else if (request.SeriesId is { } seriesId) {
            var target = await db.Series.Where(s => s.Id == seriesId).Select(s => new { s.ArchivedAt }).FirstOrDefaultAsync(ct);
            if (target is null) return NotFound();
            if (target.ArchivedAt is not null) return ConflictMsg("error.series.archived");
            if (UpgradeScanService.IsRunning) return ConflictMsg("error.upgrades.scanRunning");
            tracker.Queued(seriesId);
            if (!await UpgradeScanJob.TriggerSeriesAsync(schedulerFactory, logger, seriesId)) tracker.Ended(seriesId, "failed");
            return Accepted(new { started = true });
        }
        try { return Ok(UpgradeScanResultDto.From(await scans.ScanChapterAsync(request.ChapterId!.Value, user.UserId, ct))); } catch (UpgradeScanBusyException) { return ConflictMsg("error.upgrades.scanRunning"); }
    }

    [HttpGet("history")]
    public async Task<IActionResult> History(
        int? seriesId, int page = 1,
        int pageSize = UpgradeEvaluationService.DefaultPageSize, CancellationToken ct = default) {
        pageSize = Clamp(pageSize, 1, UpgradeEvaluationService.MaxPageSize);
        page = Clamp(page, 1, int.MaxValue / pageSize);
        var query = db.UpgradeHistory.AsNoTracking();
        if (seriesId is { } only) query = query.Where(h => h.SeriesId == only);
        var total = await query.CountAsync(ct);
        var ids = await query.OrderByDescending(h => h.CreatedAtUtc).ThenByDescending(h => h.Id).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(h => h.Id)
            .ToListAsync(ct);
        var rows = await RowsAsync(ids, ct);
        return Ok(new UpgradeHistoryPageDto([.. ids.Select(id => rows[id])], total, page, pageSize));
    }

    [Authorize(DownloadChapters), HttpPost("history/{id:int}/revert")]
    public async Task<IActionResult> Revert(int id, [FromServices] UpgradeRevertService reverts, [FromServices] ICurrentUser user, CancellationToken ct) {
        var (_, error) = await reverts.RevertAsync(id, user.UserId, ct);
        return error switch {
            UpgradeRevertError.NotFound => NotFoundMsg("error.upgrades.historyNotFound"),
            UpgradeRevertError.AlreadyReverted => ConflictMsg("error.upgrades.alreadyReverted"),
            UpgradeRevertError.NotLatest => ConflictMsg("error.upgrades.notLatest"),
            UpgradeRevertError.TrashGone => ConflictMsg("error.upgrades.trashGone"),
            UpgradeRevertError.MoveFailed => ConflictMsg("error.upgrades.revertMoveFailed"),
            UpgradeRevertError.FileChanged => ConflictMsg("error.upgrades.fileChangedSinceUpgrade"),
            UpgradeRevertError.DownloadInFlight => ConflictMsg("error.upgrades.revertDownloadInFlight"),
            _ => Ok((await RowsAsync([id], ct))[id])
        };
    }

    [Authorize(DownloadChapters), HttpPost("history/group/{groupId:guid}/revert")]
    public async Task<IActionResult> RevertGroup(Guid groupId, [FromServices] UpgradeRevertService reverts, [FromServices] ICurrentUser user, CancellationToken ct) {
        var (rows, error) = await reverts.RevertGroupAsync(groupId, user.UserId, ct);
        if (error == UpgradeRevertError.None) {
            var ids = rows.Select(r => r.Id).ToList();
            var dtos = await RowsAsync(ids, ct);
            return Ok(ids.Select(id => dtos[id]).ToList());
        }
        return error switch {
            UpgradeRevertError.NotFound => NotFoundMsg("error.upgrades.historyNotFound"),
            UpgradeRevertError.AlreadyReverted => ConflictMsg("error.upgrades.alreadyReverted"),
            UpgradeRevertError.NotLatest => ConflictMsg("error.upgrades.notLatest"),
            UpgradeRevertError.TrashGone => ConflictMsg("error.upgrades.trashGone"),
            UpgradeRevertError.DownloadInFlight => ConflictMsg("error.upgrades.revertDownloadInFlight"),
            _ => ConflictMsg("error.upgrades.revertMoveFailed")
        };
    }

    async Task<Dictionary<int, UpgradeHistoryRowDto>> RowsAsync(IReadOnlyCollection<int> ids, CancellationToken ct) {
        var rows = await db.UpgradeHistory.AsNoTracking().Where(h => ids.Contains(h.Id))
            .Select(
        h => new { History = h, Series = db.Series.Where(s => s.Id == h.SeriesId).Select(s => new { s.Title, s.CoverPath, s.LastMetadataRefresh }).FirstOrDefault(), RootPath = db.Series.Where(s => s.Id == h.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault(), Chapter = db.Chapters.Where(c => c.Id == h.ChapterId).Select(c => new { c.Number, c.Title }).FirstOrDefault(), RelativePath = db.ChapterFiles.Where(f => f.Id == h.ChapterFileId).Select(f => f.RelativePath).FirstOrDefault(), ProfileName = db.UpgradeProfiles.Where(p => p.Id == h.ProfileId).Select(p => p.Name).FirstOrDefault(), GroupSize = h.GroupId == null ? 1 : db.UpgradeHistory.Count(g => g.GroupId == h.GroupId)})
            .ToListAsync(ct);
        var replacementIds = rows.Select(r => VolumeReplacementDetail.Parse(r.History.DetailJson)?.ReplacementFileId).OfType<int>()
            .Distinct()
            .ToList();
        var replacementPaths = await db.ChapterFiles.AsNoTracking().Where(f => replacementIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, f => f.RelativePath, ct);
        return rows.ToDictionary(r => r.History.Id, r => {
            var h = r.History;
            var trashAvailable = h.RevertedAtUtc is null && h.TrashPath is { } trash && r.RootPath is { } root &&
                                 LibraryPaths.Resolve(root, trash) is { } path && System.IO.File.Exists(path);
            var detail = VolumeReplacementDetail.Parse(h.DetailJson);
            var fileName = detail is null
                ? Path.GetFileName(r.RelativePath ?? "")
                : Path.GetFileName(replacementPaths.GetValueOrDefault(detail.ReplacementFileId)
                                   ?? QualitySnapshot.Parse(h.AfterJson)?.ReleaseName ?? detail.RelativePath);
            return new UpgradeHistoryRowDto(
                h.Id, h.SeriesId, r.Series?.Title ?? "", h.ChapterId, r.Chapter?.Number, r.Chapter?.Title,
                h.ChapterFileId, fileName, QualitySnapshotDto.From(QualitySnapshot.Parse(h.BeforeJson) ?? new QualitySnapshot()),
                QualitySnapshotDto.From(QualitySnapshot.Parse(h.AfterJson) ?? new QualitySnapshot()),
                r.ProfileName ?? "", h.TrashBytes, trashAvailable, h.CreatedAtUtc, h.RevertedAtUtc,
                h.GroupId?.ToString(), r.GroupSize,
                SeriesDto.CoverUrlFor(h.SeriesId, r.Series?.CoverPath, r.Series?.LastMetadataRefresh));
        });
    }
}
