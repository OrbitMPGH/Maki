namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/scanlationgroups")]
public class ScanlationGroupsController(
    MakiDbContext db, IAppSettings settings, SourceRegistry sourceRegistry, SourceAvailability sourceAvailability,
    ILocalizer localizer, ILogger<ScanlationGroupsController> logger, SourceChapterListCache chapterLists,
    Maki.Core.Http.IDownloadCooldown cooldown) : ControllerBase {
    public record GroupLists(IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked);
    public record SeenGroup(string Name, int Chapters, bool MachineTranslation = false);
    public record TakenGroup(string? Name, int Chapters, bool Preferred, bool MainGroup, bool MachineTranslation);
    public record TakenNow(IReadOnlyList<TakenGroup> Groups, int Kept, int Incomplete, int Machine);
    public record GlobalGroups(IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked, IReadOnlyList<SeenGroup> Seen);
    public record SeriesGroups(
        IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked, GroupLists Global, IReadOnlyList<SeenGroup> Seen,
        IReadOnlyList<string> Sources, IReadOnlyList<string> Unreachable, TakenNow Taken);
    private const int MaxSeen = 200;
    private const int MaxTaken = 20;
    [Authorize(Policy = Policies.Admin), HttpGet]
    public async Task<IActionResult> GetGlobal(CancellationToken ct) {
        var global = await ScanlationGroupSettings.GlobalAsync(settings, ct);
        var sourceNames = GroupSources().Select(s => s.Name).ToList();
        var credits = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.Group != null && sourceNames.Contains(l.SourceMapping!.SourceName))
            .GroupBy(l => l.Group!)
            .Select(g => new { Group = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var seen = credits.SelectMany(c => ScanlationGroupPreference.Members(c.Group).Select(name => (name, c.Count)))
            .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SeenGroup(g.First().name, g.Sum(x => x.Count)))
            .OrderByDescending(g => g.Chapters)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxSeen)
            .ToList();
        return Ok(new GlobalGroups(global.Preferred, global.Blocked, seen));
    }

    [Authorize(Policy = Policies.Admin), HttpPut]
    public async Task<IActionResult> SetGlobal([FromBody] GroupLists request, CancellationToken ct) {
        var groups = ScanlationGroupPreference.Of(request.Preferred, request.Blocked);
        await ScanlationGroupSettings.SaveGlobalAsync(settings, groups, ct);
        await ReleaseQueuedUploadsAsync(null, ct);
        return Ok(new GroupLists(groups.Preferred, groups.Blocked));
    }

    [Authorize(Policy = Policies.ManageSources), HttpGet("series/{id:int}")]
    public async Task<IActionResult> GetSeries(int id, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().Include(s => s.SourceMappings).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.ArchivedAt is not null) return this.Conflict(localizer, "error.series.archived");
        var global = await ScanlationGroupSettings.GlobalAsync(settings, ct);
        var own = ScanlationGroupSettings.OfSeries(series);
        var groups = ScanlationGroupPreference.Combine(global, own);
        var disabled = await sourceAvailability.DisabledAsync(ct);
        var uploads = new List<SourceChapter>();
        var picks = new List<UploadPick>();
        var keptFiles = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<string>();
        var unreachable = new List<string>();
        foreach (var mapping in series.SourceMappings.Where(m => m.Enabled && !disabled.Contains(m.SourceName))) {
            if (sourceRegistry.Find(mapping.SourceName) is not IScanlationGroupSource source) continue;
            sources.Add(source.DisplayName);
            // A source still cooling down after a 429 is not asked again for a dialog; it reads as unreachable.
            if (cooldown.Remaining(mapping.SourceName) > TimeSpan.Zero) {
                unreachable.Add(source.DisplayName);
                continue;
            }
            // Read before the listing: a database failure is not the source being unreachable.
            var kept = await ScanlationGroupSettings.KeptAsync(db, mapping, null, ct);
            var folds = await db.ChapterFolds.AsNoTracking().Where(f => f.SourceMappingId == mapping.Id).ToListAsync(ct);
            try {
                // Through the listing cache every sync seeds, so reopening the dialog does not walk the feed again.
                var listed = await chapterLists.GetUploadsAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct);
                uploads.AddRange(listed);
                var decided = ScanlationGroupChoice.Decide(listed, groups, kept.Ids);
                // One row per Maki chapter: a folded chapter's parts count once, as the sync lists them.
                var chapters = ChapterFoldListing.Rewrite([.. decided.Select(p => p.Upload)], folds, complete: true)
                    .Chapters.Select(c => c.SourceChapterId)
                    .ToHashSet(StringComparer.Ordinal);
                picks.AddRange(decided.Where(p => chapters.Contains(p.Upload.SourceChapterId)));
                keptFiles.UnionWith(kept.Files);
            } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
                logger.LogInformation(ex, "Could not list {Source} uploads of series {SeriesId}", source.Name, id);
                unreachable.Add(source.DisplayName);
            }
        }
        var seen = ScanlationGroupChoice.Seen(uploads).Take(MaxSeen)
            .Select(s => new SeenGroup(s.Name, s.Chapters, ScanlationGroupMachineTranslation.OfName(s.Name) != MachineTranslation.None))
            .ToList();
        return Ok(new SeriesGroups(own.Preferred, own.Blocked, new GroupLists(global.Preferred, global.Blocked),
            seen, sources.Distinct().ToList(), unreachable.Distinct().ToList(), Taken(picks, keptFiles)));
    }

    private static TakenNow Taken(IReadOnlyCollection<UploadPick> picks, IReadOnlySet<string> keptFiles) {
        var groups = picks.GroupBy(p => p.Upload.Group, StringComparer.OrdinalIgnoreCase)
            .Select(
            g => new TakenGroup(
            g.Key, g.Count(), g.Any(p => p.Reason == UploadPickReason.Preferred),
            g.Any(p => p.Reason == UploadPickReason.MainGroup),
            ScanlationGroupMachineTranslation.Of(g.Key) != MachineTranslation.None))
            .OrderByDescending(g => g.Chapters)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxTaken)
            .ToList();
        return new TakenNow(groups,
            picks.Count(p => p.Reason == UploadPickReason.Kept && keptFiles.Contains(p.Upload.SourceChapterId)),
            picks.Count(p => p.Reason == UploadPickReason.Complete),
            picks.Count(p => p.Reason == UploadPickReason.HumanTranslation));
    }

    [Authorize(Policy = Policies.ManageSources), HttpPut("series/{id:int}")]
    public async Task<IActionResult> SetSeries(int id, [FromBody] GroupLists request, CancellationToken ct) {
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return NotFound();
        var groups = ScanlationGroupPreference.Of(request.Preferred, request.Blocked);
        series.PreferredGroups = [.. groups.Preferred];
        series.BlockedGroups = [.. groups.Blocked];
        await db.SaveChangesAsync(ct);
        await ReleaseQueuedUploadsAsync(id, ct);
        return Ok(new GroupLists(groups.Preferred, groups.Blocked));
    }

    private async Task ReleaseQueuedUploadsAsync(int? seriesId, CancellationToken ct) {
        var sourceNames = GroupSources().Select(s => s.Name).ToList();
        await db.DownloadQueue.Where(q => seriesId == null || q.SeriesId == seriesId)
            .Where(q => q.Status == QueueStatus.Queued || q.Status == QueueStatus.Waiting || q.Status == QueueStatus.RateLimited)
            .Where(q => q.HealthOperationId == null && q.UpgradeInfoJson == null && q.PreferredMappingId == null)
            .Where(q => q.SourceChapterId != null && q.SourceMapping != null && sourceNames.Contains(q.SourceMapping.SourceName))
            .ExecuteUpdateAsync(u => u.SetProperty(q => q.SourceChapterId, (string?)null), ct);
    }

    private IEnumerable<ISource> GroupSources() => sourceRegistry.All.Where(s => s is IScanlationGroupSource);
}
