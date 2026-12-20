namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/sourcemapping"), Authorize(ManageSources)]
public class SourceMappingController(
    ILocalizer localizer, MakiDbContext db, SourceRegistry sourceRegistry, IAppSettings settings,
    SourceAvailability sourceAvailability, SourceMatchQueue sourceMatchQueue, SourceComparePreviewService comparePreviews,
    ChapterSyncService chapterSync, SourceMappingRemovalService removalService, SourceOrderService sourceOrder,
    SourceScoutService scout, ICurrentUser currentUser, ILogger<SourceMappingController> logger) : MakiControllerBase(localizer) {
    public record CreateMappingRequest(int SeriesId, string SourceName, string SourceSeriesId, string? Url, string? LanguageFilter = null, int? Priority = null);
    public record AutoMatchRequest(int[] SeriesIds);
    public record CompareRequest(int SeriesId, decimal? ChapterNumber = null);
    public record ReorderRequest(int SeriesId, List<int> OrderedMappingIds);
    public record RemoveMappingRequest(bool DeleteFiles = false);
    public record RefreshSnapshotsRequest(int SeriesId, int ExcludeMappingId);
    [HttpGet]
    public async Task<IActionResult> List(int seriesId, CancellationToken ct) {
        var mappings = await db.SourceMappings.AsNoTracking().Where(m => m.SeriesId == seriesId).ToListAsync(ct);
        return Ok(mappings);
    }

    public record NearMissDto(
        int Id, string SourceName, string SourceSeriesId, string Title, string Url,
        string? CoverUrl, string? Author, string? Language, string? Description, double Score);
    [HttpGet("nearmisses")]
    public async Task<IActionResult> NearMisses(int seriesId, CancellationToken ct) {
        var mapped = await db.SourceMappings.AsNoTracking().Where(m => m.SeriesId == seriesId).Select(m => m.SourceName).ToListAsync(ct);
        var rows = await db.SourceNearMisses.AsNoTracking().Where(n => n.SeriesId == seriesId && n.DismissedAt == null)
            .OrderByDescending(n => n.Score)
            .ToListAsync(ct);
        return Ok(
        rows.Where(n => !mapped.Contains(n.SourceName, OrdIgnoreCase)).Select(n => new NearMissDto(
            n.Id, n.SourceName, n.SourceSeriesId, n.Title, n.Url, SearchController.ProxiedCoverUrl(n.SourceName, n.CoverUrl),
            n.Author, n.Language, n.Description, n.Score)));
    }

    [HttpPost("nearmisses/{id:int}/dismiss")]
    public async Task<IActionResult> DismissNearMiss(int id, CancellationToken ct) {
        var row = await db.SourceNearMisses.FirstOrDefaultAsync(n => n.Id == id, ct);
        if (row is null) return NotFound();
        row.DismissedAt ??= UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateMappingRequest request, CancellationToken ct) {
        if (sourceRegistry.Find(request.SourceName) is not { } source)
            return Fail("error.sourceMapping.unknownSource", new { name = request.SourceName });

        var sourceName = source.Name;

        if (!await db.Series.AnyAsync(s => s.Id == request.SeriesId, ct)) return NotFound();

        if (!await sourceAvailability.IsEnabledAsync(sourceName, ct))
            return Fail("error.sourceMapping.sourceDisabled", new { name = sourceName });
        if (await db.SourceMappings.AnyAsync(m => m.SeriesId == request.SeriesId && m.SourceName == sourceName, ct))
            return ConflictMsg("error.sourceMapping.alreadyMapped");
        var mapping = new SourceMapping {
            SeriesId = request.SeriesId, SourceName = sourceName, SourceSeriesId = request.SourceSeriesId,
            Url = request.Url ?? "",
            LanguageFilter = Blank(request.LanguageFilter) ? SourceLanguagePreference.SeedFilter(source, await SourceLanguagePreference.LoadAsync(settings, ct)) : SourceLanguages.Serialize(SourceLanguages.Parse(request.LanguageFilter)),
            Priority = request.Priority ?? await PriorityForAsync(sourceName, ct), Enabled = true,
            Origin = SourceMappingOrigin.Manual};
        db.SourceMappings.Add(mapping);
        db.SourceNearMisses.RemoveRange(
            await db.SourceNearMisses.Where(n => n.SeriesId == request.SeriesId && n.SourceName == sourceName && n.DismissedAt == null).ToListAsync(ct));
        await db.SaveChangesAsync(ct);

        if (!await db.Series.AnyAsync(s => s.Id == request.SeriesId && s.ArchivedAt != null, ct))
            try { await chapterSync.SyncMappingsAsync(request.SeriesId, [mapping.Id], ct); } catch (Exception ex) when (!ct.IsCancellationRequested) {

                logger.LogWarning(ex, "Chapter sync after linking {Source} to series {SeriesId} failed", sourceName, request.SeriesId);
            }

        return Ok(await db.SourceMappings.AsNoTracking().FirstAsync(m => m.Id == mapping.Id, ct));
    }

    [HttpPost("automatch")]
    public async Task<IActionResult> AutoMatch(AutoMatchRequest request, CancellationToken ct) {
        var ids = (request.SeriesIds ?? []).Distinct().ToList();
        if (ids.Count == 0) return Fail("error.sourceMapping.noSeriesGiven");

        var matching = await db.Series.Where(s => ids.Contains(s.Id) && !s.SourceMatchPending).ToListAsync(ct);
        var pending = matching.Where(s => s.ArchivedAt is null).ToList();
        if (matching.Count > 0 && pending.Count == 0) return ConflictMsg("error.series.archived");
        foreach (var series in pending) series.SourceMatchPending = true;

        await db.SaveChangesAsync(ct);

        var lane = pending.Count == 1 ? SourceMatchLane.Interactive : SourceMatchLane.Background;
        foreach (var series in pending) sourceMatchQueue.Enqueue(series.Id, lane);
        return Ok(new { queued = pending.Count });
    }

    [HttpPost("snapshots/refresh")]
    public async Task<IActionResult> RefreshSnapshots(RefreshSnapshotsRequest request, CancellationToken ct) {
        if (await MissingOrArchivedAsync(request.SeriesId, ct) is { } blocked) return blocked;
        var disabled = await sourceAvailability.DisabledAsync(ct);
        var missingMappingIds = await db.SourceMappings
            .Where(
        m => m.SeriesId == request.SeriesId && m.Id != request.ExcludeMappingId && m.Enabled && !disabled.Contains(m.SourceName) && m.ChapterSnapshotAt == null)
            .Select(m => m.Id)
            .ToListAsync(ct);
        var newChapters = await chapterSync.SyncMappingsAsync(request.SeriesId, missingMappingIds, ct);
        var failed = await db.SourceMappings.Where(m => missingMappingIds.Contains(m.Id) && m.ChapterSnapshotAt == null)
            .Select(m => new MissingChapterSnapshot(m.Id, m.SourceName))
            .ToListAsync(ct);
        if (failed.Count > 0)
            return Conflict(
        new { code = "error.sourceMapping.snapshotRefreshFailed", error = Localizer.Get("error.sourceMapping.snapshotRefreshFailed"), missingSnapshots = failed});
        return Ok(new { newChapters = newChapters.Count });
    }

    [HttpPost("compare")]
    public async Task<IActionResult> StartCompare(CompareRequest request, CancellationToken ct) {

        if (await MissingOrArchivedAsync(request.SeriesId, ct) is { } blocked) return blocked;
        var disabled = await sourceAvailability.DisabledAsync(ct);
        var candidates = await db.SourceMappings.Where(m => m.SeriesId == request.SeriesId && m.Enabled && !disabled.Contains(m.SourceName))
            .OrderBy(m => m.Priority)
            .Select(m => new SourceCompareCandidate(m.Id, m.SourceName, m.SourceSeriesId, m.LanguageFilter))
            .ToListAsync(ct);
        if (candidates.Count < 2) return Fail("error.sourceMapping.needsTwoSources");
        try { return Ok(comparePreviews.Start(request.SeriesId, candidates, request.ChapterNumber, Localizer)); } catch (InvalidOperationException) { return ConflictMsg("error.sourceMapping.compareAlreadyRunning"); }
    }

    [HttpGet("quality")]
    public async Task<IActionResult> Quality(
        int seriesId, [FromServices] UpgradeEvaluationService upgrades, [FromServices] ChapterFoldChecks foldChecks,
        CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        var estimates = await SourceQualitySamples.EstimatesAsync(db, seriesId, ct);
        var profile = (await upgrades.ForSeriesAsync(seriesId, ct))?.Profile;
        var now = UtcNow;
        var mappings = await db.SourceMappings.AsNoTracking().Where(m => m.SeriesId == seriesId).ToListAsync(ct);
        var disabled = await sourceAvailability.DisabledAsync(ct);
        var usable = mappings.Where(m => m.Enabled && !disabled.Contains(m.SourceName)).ToList();
        var order = await sourceOrder.OrderAsync(db, seriesId, usable, ct);
        var qualityOrder = order.Mode == SourceOrderMode.Quality
            ? order
            : await sourceOrder.OrderAsync(db, seriesId, usable, ct, SourceOrderMode.Quality);
        var rest = mappings.Except(usable).OrderBy(m => m.Priority).ThenBy(m => m.Id);
        return Ok(
        new SourceOrderDto(
            order.SeriesMode is { } own ? SourceOrderService.Name(own) : null, SourceOrderService.Name(order.DefaultMode),
            SourceOrderService.Name(order.Mode), [.. order.Ordered.Concat(rest).Select(m => m.Id)],
            [.. estimates.Select(e => SourceQualityDto.From(e.Key, e.Value, profile, now))], scout.Snapshot(seriesId),
            [.. qualityOrder.Ordered.Select(m => m.Id)],
            mappings.ToDictionary(m => m.Id, m => QualityNames.Tier(qualityOrder.Scores.GetValueOrDefault(m.Id)?.Tier ?? QualityTierResolver.Resolve(sourceRegistry.Find(m.SourceName)?.Kind, null, "", false))),
            qualityOrder.Demoted.ToDictionary(d => d.Key, d => d.Value == SourceDemotion.Unreliable ? "unreliable" : "truncated"),
            foldChecks.Snapshot(seriesId)));
    }

    public record ScoutRequest(int SeriesId);
    async Task<IActionResult?> MissingOrArchivedAsync(int seriesId, CancellationToken ct) {
        var target = await db.Series.Where(s => s.Id == seriesId).Select(s => new { s.ArchivedAt }).FirstOrDefaultAsync(ct);
        if (target is null) return NotFound();
        return target.ArchivedAt is null ? null : ConflictMsg("error.series.archived");
    }

    [HttpPost("scout")]
    public async Task<IActionResult> Scout(ScoutRequest request, CancellationToken ct) {
        if (await MissingOrArchivedAsync(request.SeriesId, ct) is { } blocked) return blocked;
        return Accepted(scout.Start(request.SeriesId));
    }

    public record OrderModeRequest(int SeriesId, string? Mode);
    [HttpPut("ordermode")]
    public async Task<IActionResult> SetOrderMode(OrderModeRequest request, CancellationToken ct) {
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == request.SeriesId, ct);
        if (series is null) return NotFound();
        var mode = SourceOrderService.Parse(request.Mode);
        if (request.Mode is not null && mode is null)
            return Fail("error.sourceMapping.unknownOrderMode", new { mode = request.Mode });
        series.SourceOrderMode = mode;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpGet("compare")]
    public async Task<IActionResult> Compare(int seriesId, [FromServices] UpgradeEvaluationService upgrades, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        return comparePreviews.Snapshot(seriesId, Localizer) is { } snapshot
            ? Ok(await SourceCompareQuality.FillAsync(db, upgrades, sourceRegistry, snapshot, ct))
            : NotFound();
    }

    [HttpGet("compare/image/{seriesId:int}/{sourceName}/{index:int}")]
    public async Task<IActionResult> CompareImage(int seriesId, string sourceName, int index, CancellationToken ct) {
        if (sourceRegistry.Find(sourceName) is not { } source || !await db.Series.AnyAsync(s => s.Id == seriesId, ct))
            return NotFound();
        if (comparePreviews.PageFile(seriesId, source.Name, index) is not { } path) return NotFound();

        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, ContentTypeFor(path));
    }

    static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".avif" => "image/avif",
        ".bmp" => "image/bmp",
        _ => "image/jpeg"
    };
    [HttpPut("priority")]
    public async Task<IActionResult> Reorder(ReorderRequest request, CancellationToken ct) {
        var ids = request.OrderedMappingIds ?? [];
        if (ids.Count == 0) return Fail("error.sourceMapping.noMappingsGiven");

        var all = await db.SourceMappings.Where(m => m.SeriesId == request.SeriesId).ToListAsync(ct);
        var ranked = ids.Distinct().ToList();
        var byId = all.ToDictionary(m => m.Id);
        var rankedIds = ranked.ToHashSet();
        if (ranked.Any(id => !byId.ContainsKey(id))) return Fail("error.sourceMapping.mappingMismatch");

        for (var i = 0; i < ranked.Count; i++) byId[ranked[i]].Priority = i + 1;

        var next = ranked.Count + 1;
        foreach (var mapping in all.Where(m => !rankedIds.Contains(m.Id)).OrderBy(m => m.Priority).ThenBy(m => m.Id))
            mapping.Priority = next++;
        await db.SaveChangesAsync(ct);
        return Ok(ranked.Select(id => byId[id]).ToList());
    }

    async Task<int> PriorityForAsync(string sourceName, CancellationToken ct) {
        var baseOrder = SourceMatchService.OrderSources(sourceRegistry.All, await settings.GetAsync(SourcePriorityOrder, ct));
        var languages = await SourceLanguagePreference.LoadAsync(settings, ct);
        bool IsWanted(ISource s) => EqI(s.Name, sourceName);
        var ranked = SourceLanguagePreference.Rank(baseOrder, languages);
        var index = ranked.FindIndex(IsWanted);
        if (index >= 0) return index + 1;
        var unranked = SourceLanguagePreference.Unranked(baseOrder, languages);
        var tail = unranked.FindIndex(IsWanted);
        return ranked.Count + (tail < 0 ? unranked.Count : tail) + 1;
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, SourceMapping update, CancellationToken ct) {
        var mapping = await db.SourceMappings.FindAsync([id], ct);
        if (mapping is null) return NotFound();
        mapping.Priority = update.Priority;
        mapping.Enabled = update.Enabled;

        var languageFilter = SourceLanguages.Serialize(SourceLanguages.Parse(update.LanguageFilter));
        if (!EqI(mapping.LanguageFilter, languageFilter)) {

            mapping.ChapterSnapshotAt = null;
        }
        mapping.LanguageFilter = languageFilter;
        if (!mapping.Enabled) {
            var series = await db.Series.FindAsync([mapping.SeriesId], ct);
            if (series is not null)
                series.NumberingClash = NumberingClashDetector.WithoutSource(series.NumberingClash, mapping.SourceName);
        }
        await db.SaveChangesAsync(ct);
        return Ok(mapping);
    }

    [HttpPost("{id:int}/remove")]
    public async Task<IActionResult> RemoveWithCleanup(int id, RemoveMappingRequest request, CancellationToken ct) {
        if (request.DeleteFiles && !currentUser.Has(MakiPermission.DeleteSeries)) return Forbid();
        try {
            var result = await removalService.RemoveAsync(id, request.DeleteFiles, ct);
            return result is null ? NotFound() : Ok(result);
        } catch (MissingChapterSnapshotsException ex) {
            return Conflict(
        new { code = "error.sourceMapping.refreshBeforeRemove", error = Localizer.Get("error.sourceMapping.refreshBeforeRemove"), missingSnapshots = ex.Mappings});
        }
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var mapping = await db.SourceMappings.FindAsync([id], ct);
        if (mapping is null) return NotFound();
        db.SourceMappings.Remove(mapping);
        var series = await db.Series.FindAsync([mapping.SeriesId], ct);
        if (series is not null)
            series.NumberingClash = NumberingClashDetector.WithoutSource(series.NumberingClash, mapping.SourceName);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
