namespace Maki.Api.Services;

public record HealthIssue(
    string Type, string Severity, string MessageKey, object? Params = null,
    int? SeriesId = null, string? Key = null, IReadOnlyList<int>? Covers = null, string? Source = null) {
    public string Identity => Key ?? $"{Type}:{SeriesId}:{MessageKey}";
}

public class HealthCheckService(MakiDbContext db, SourceAvailability sourceAvailability, SourceRegistry sources, MangaBakaDumpService mangaBakaDump) {
    public const int SourceOutageThreshold = 3;
    public async Task<List<HealthIssue>> GetIssuesAsync(CancellationToken ct = default) {
        List<HealthIssue> issues = [];

        var disabledSources = await sourceAvailability.DisabledAsync(ct);
        var failingMappings = await db.SourceMappings.Where(m => m.Enabled && m.LastError != null && !disabledSources.Contains(m.SourceName))
            .Where(m => m.Series!.ArchivedAt == null)
            .Include(m => m.Series)
            .ToListAsync(ct);
        foreach (var group in failingMappings.GroupBy(m => m.SourceName, OrdIgnoreCase)) {
            if (group.Count() >= SourceOutageThreshold) {
                issues.Add(
                    new HealthIssue(
                    "source", "warning", "health.issue.sourceUnstable",
                    new { source = sources.Find(group.Key)?.DisplayName ?? group.Key, count = group.Count() },
                    Key: $"source:{group.Key}", Covers: group.Select(m => m.Id).ToList()));
                continue;
            }
            foreach (var mapping in group) {

                issues.Add(
                    new HealthIssue(
                    "sourceMapping", "warning", "health.issue.mappingFailing",
                    new { series = mapping.Series?.Title ?? "", source = mapping.SourceName, detail = mapping.LastError ?? "" },
                    mapping.SeriesId, $"mapping:{mapping.Id}", Source: group.Key));
            }
        }
        foreach (var folder in await db.RootFolders.ToListAsync(ct))
            if (!Directory.Exists(folder.Path))
                issues.Add(new HealthIssue("rootFolder", "error", "health.issue.rootInaccessible", new { path = folder.Path }, Key: $"root:{folder.Id}"));

        var noMappings = await db.Series.Active()
            .Where(s => s.MonitorNewItems != NewChapterMonitorMode.None &&
                        !s.SourceMappings.Any(m => m.Enabled && !disabledSources.Contains(m.SourceName)))
            .Select(s => new { s.Id, s.Title })
            .ToListAsync(ct);
        foreach (var series in noMappings)
            issues.Add(new HealthIssue("series", "warning", "health.issue.noSourceMappings", new { series = series.Title }, series.Id));
        var dump = await mangaBakaDump.GetStatusAsync(ct);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var uptime = UtcNow - process.StartTime.ToUniversalTime();
        if (!dump.Present && uptime > Hours(1))
            issues.Add(new HealthIssue("mangaBakaDump", "warning", "health.issue.dumpMissing"));
        else if (dump.Present && mangaBakaDump.Damaged) issues.Add(new HealthIssue("mangaBakaDump", "error", "health.issue.dumpDamaged"));
        else if (dump.Present && dump.RefreshedAt < UtcNow.AddHours(-72))
            issues.Add(new HealthIssue("mangaBakaDump", "warning", "health.issue.dumpStale", new { at = dump.RefreshedAt }));
        return issues;
    }
}

public class HealthState {
    HashSet<string> _lastSeen = [];
    public List<HealthIssue> Diff(IReadOnlyList<HealthIssue> current) {
        var currentKeys = current.Select(i => i.Identity).ToHashSet();
        var fresh = current.Where(i => !_lastSeen.Contains(i.Identity)).ToList();
        _lastSeen = currentKeys;
        return fresh;
    }
}
