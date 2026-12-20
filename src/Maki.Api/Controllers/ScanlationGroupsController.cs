namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/scanlationgroups")]
public class ScanlationGroupsController(
    MakiDbContext db, IAppSettings settings, SourceRegistry sourceRegistry, SourceAvailability sourceAvailability,
    ILocalizer localizer, ILogger<ScanlationGroupsController> logger, SourceChapterListCache chapterLists,
    IDownloadCooldown cooldown) : MakiControllerBase(localizer) {
    public record GroupLists(IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked);
    public record SeenGroup(string Name, int Chapters, bool MachineTranslation = false);
    public record TakenGroup(string? Name, int Chapters, bool Preferred, bool MainGroup, bool MachineTranslation);
    public record TakenNow(IReadOnlyList<TakenGroup> Groups, int Kept, int Incomplete, int Machine);
    public record GlobalGroups(IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked, IReadOnlyList<SeenGroup> Seen);
    public record SeriesGroups(
        IReadOnlyList<string> Preferred, IReadOnlyList<string> Blocked, GroupLists Global, IReadOnlyList<SeenGroup> Seen,
        IReadOnlyList<string> Sources, IReadOnlyList<string> Unreachable, TakenNow Taken);
    const int MaxSeen = 200;
    const int MaxTaken = 20;
    [AdminOnly, HttpGet]
    public async Task<IActionResult> GetGlobal(CancellationToken ct) {
        var global = await ScanlationGroupSettings.GlobalAsync(settings, ct);
        var sourceNames = GroupSources().Select(s => s.Name).ToList();
        var credits = await db.ChapterSourceLinks.AsNoTracking()
            .Where(l => l.Group != null && sourceNames.Contains(l.SourceMapping!.SourceName))
            .GroupBy(l => l.Group!)
            .Select(g => new { Group = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var seen = credits.SelectMany(c => ScanlationGroupPreference.Members(c.Group).Select(name => (name, c.Count)))
            .GroupBy(x => x.name, OrdIgnoreCase)
            .Select(g => new SeenGroup(g.First().name, g.Sum(x => x.Count)))
            .OrderByDescending(g => g.Chapters)
            .ThenBy(g => g.Name, OrdIgnoreCase)
            .Take(MaxSeen)
            .ToList();
        return Ok(new GlobalGroups(global.Preferred, global.Blocked, seen));
    }

    [AdminOnly, HttpPut]
    public async Task<IActionResult> SetGlobal(GroupLists request, CancellationToken ct) {
        var groups = ScanlationGroupPreference.Of(request.Preferred, request.Blocked);
        await ScanlationGroupSettings.SaveGlobalAsync(settings, groups, ct);
        await ReleaseQueuedUploadsAsync(null, ct);
        return Ok(new GroupLists(groups.Preferred, groups.Blocked));
    }

    [Authorize(ManageSources), HttpGet("series/{id:int}")]
    public async Task<IActionResult> GetSeries(int id, CancellationToken ct) {
        var series = await db.Series.AsNoTracking().Include(s => s.SourceMappings).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (series is null) return NotFound();
        if (series.ArchivedAt is not null) return ConflictMsg("error.series.archived");
        var global = await ScanlationGroupSettings.GlobalAsync(settings, ct);
        var own = ScanlationGroupSettings.OfSeries(series);
        var groups = ScanlationGroupPreference.Combine(global, own);
        var disabled = await sourceAvailability.DisabledAsync(ct);
        List<SourceChapter> uploads = [];
        List<UploadPick> picks = [];
        var keptFiles = new HashSet<string>(Ord);
        List<string> sources = [];
        List<string> unreachable = [];
        foreach (var mapping in series.SourceMappings.Where(m => m.Enabled && !disabled.Contains(m.SourceName))) {
            if (sourceRegistry.Find(mapping.SourceName) is not IScanlationGroupSource source) continue;
            sources.Add(source.DisplayName);

            if (cooldown.Remaining(mapping.SourceName) > TimeSpan.Zero) {
                unreachable.Add(source.DisplayName);
                continue;
            }

            var kept = await ScanlationGroupSettings.KeptAsync(db, mapping, null, ct);
            var folds = await db.ChapterFolds.AsNoTracking().Where(f => f.SourceMappingId == mapping.Id).ToListAsync(ct);
            try {

                var listed = await chapterLists.GetUploadsAsync(source, mapping.SourceSeriesId, mapping.LanguageFilter, ct);
                uploads.AddRange(listed);
                var decided = ScanlationGroupChoice.Decide(listed, groups, kept.Ids);

                var chapters = ChapterFoldListing.Rewrite([.. decided.Select(p => p.Upload)], folds, complete: true)
                    .Chapters.Select(c => c.SourceChapterId)
                    .ToHashSet(Ord);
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

    static TakenNow Taken(IReadOnlyCollection<UploadPick> picks, IReadOnlySet<string> keptFiles) {
        var groups = picks.GroupBy(p => p.Upload.Group, OrdIgnoreCase)
            .Select(
            g => new TakenGroup(
            g.Key, g.Count(), g.Any(p => p.Reason == UploadPickReason.Preferred),
            g.Any(p => p.Reason == UploadPickReason.MainGroup),
            ScanlationGroupMachineTranslation.Of(g.Key) != MachineTranslation.None))
            .OrderByDescending(g => g.Chapters)
            .ThenBy(g => g.Name, OrdIgnoreCase)
            .Take(MaxTaken)
            .ToList();
        return new TakenNow(groups,
            picks.Count(p => p.Reason == UploadPickReason.Kept && keptFiles.Contains(p.Upload.SourceChapterId)),
            picks.Count(p => p.Reason == UploadPickReason.Complete),
            picks.Count(p => p.Reason == UploadPickReason.HumanTranslation));
    }

    [Authorize(ManageSources), HttpPut("series/{id:int}")]
    public async Task<IActionResult> SetSeries(int id, GroupLists request, CancellationToken ct) {
        var series = await db.Series.FindAsync([id], ct);
        if (series is null) return NotFound();
        var groups = ScanlationGroupPreference.Of(request.Preferred, request.Blocked);
        series.PreferredGroups = [.. groups.Preferred];
        series.BlockedGroups = [.. groups.Blocked];
        await db.SaveChangesAsync(ct);
        await ReleaseQueuedUploadsAsync(id, ct);
        return Ok(new GroupLists(groups.Preferred, groups.Blocked));
    }

    async Task ReleaseQueuedUploadsAsync(int? seriesId, CancellationToken ct) {
        var sourceNames = GroupSources().Select(s => s.Name).ToList();
        await db.DownloadQueue.Where(q => seriesId == null || q.SeriesId == seriesId)
            .Where(q => q.Status == QueueStatus.Queued || q.Status == QueueStatus.Waiting || q.Status == QueueStatus.RateLimited)
            .Where(q => q.HealthOperationId == null && q.UpgradeInfoJson == null && q.PreferredMappingId == null)
            .Where(q => q.SourceChapterId != null && q.SourceMapping != null && sourceNames.Contains(q.SourceMapping.SourceName))
            .ExecuteUpdateAsync(u => u.SetProperty(q => q.SourceChapterId, (string?)null), ct);
    }

    IEnumerable<ISource> GroupSources() => sourceRegistry.All.Where(s => s is IScanlationGroupSource);
}
