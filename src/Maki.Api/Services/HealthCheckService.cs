using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Maki.Core.Paths;

namespace Maki.Api.Services;

/// <summary>One health problem surfaced on the System status page and to notifications.</summary>
/// <param name="MessageKey">
/// A catalogue key. These checks run on a timer and land on a page read later by whoever opens it,
/// so nothing here is worded at the moment it is found.
/// </param>
/// <param name="Params">An anonymous object filling the message's placeholders, or null.</param>
/// <param name="Key">
/// Stable identity for the issue, so the same problem found twice is the same row. Also what
/// <see cref="HealthState"/> diffs on, which the rendered message used to do badly: two series with
/// the same problem produced two different sentences and so read as two unrelated issues.
/// </param>
/// <param name="Covers">Mapping ids folded into this issue, whose own rows it replaces.</param>
/// <param name="Source">The source a failing mapping belongs to.</param>
public record HealthIssue(
    string Type, string Severity, string MessageKey, object? Params = null,
    int? SeriesId = null, string? Key = null, IReadOnlyList<int>? Covers = null, string? Source = null)
{
    /// <summary>What makes this issue the same issue across two checks.</summary>
    public string Identity => Key ?? $"{Type}:{SeriesId}:{MessageKey}";
}

/// <summary>
/// Computes the current set of health problems. Shared by <c>SystemController</c> (on-demand)
/// and <c>HealthCheckJob</c> (periodic, diffed for notifications).
/// </summary>
public class HealthCheckService(
    MakiDbContext db,
    SourceAvailability sourceAvailability,
    SourceRegistry sources,
    MangaBakaDumpService mangaBakaDump)
{
    /// <summary>
    /// Failing mappings on one source at which they read as the site being down rather than as that
    /// many separate series problems.
    /// </summary>
    public const int SourceOutageThreshold = 3;

    public async Task<List<HealthIssue>> GetIssuesAsync(CancellationToken ct = default)
    {
        var issues = new List<HealthIssue>();

        // A globally switched-off source is not "failing" and cannot satisfy a monitored
        // series' need for a mapping, so it drops out of both checks below.
        var disabledSources = await sourceAvailability.DisabledAsync(ct);

        var failingMappings = await db.SourceMappings
            .Where(m => m.Enabled && m.LastError != null && !disabledSources.Contains(m.SourceName))
            .Where(m => m.Series!.ArchivedAt == null)
            .Include(m => m.Series)
            .ToListAsync(ct);
        foreach (var group in failingMappings.GroupBy(m => m.SourceName, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() >= SourceOutageThreshold)
            {
                issues.Add(new HealthIssue("source", "warning", "health.issue.sourceUnstable",
                    new { source = sources.Find(group.Key)?.DisplayName ?? group.Key, count = group.Count() },
                    Key: $"source:{group.Key}", Covers: group.Select(m => m.Id).ToList()));
                continue;
            }

            foreach (var mapping in group)
            {
                // {detail} is the source's own error text and is not translated.
                issues.Add(new HealthIssue("sourceMapping", "warning", "health.issue.mappingFailing",
                    new { series = mapping.Series?.Title ?? "", source = mapping.SourceName, detail = mapping.LastError ?? "" },
                    mapping.SeriesId, $"mapping:{mapping.Id}", Source: group.Key));
            }
        }

        foreach (var folder in await db.RootFolders.ToListAsync(ct))
        {
            if (!await RootAvailability.IsOnlineAsync(folder.Path, holdsFiles: false, ct))
            {
                issues.Add(new HealthIssue("rootFolder", "error", "health.issue.rootInaccessible",
                    new { path = folder.Path }, Key: $"root:{folder.Id}"));
            }
        }

        // Only worth flagging when the series is actually monitored — a "Monitor: none" series
        // with no source isn't waiting on anything. One whose first match still runs isn't without yet.
        var noMappings = await db.Series
            .Active()
            .Where(s => s.MonitorNewItems != NewChapterMonitorMode.None && !s.SourceMatchPending &&
                        !s.SourceMappings.Any(m => m.Enabled && !disabledSources.Contains(m.SourceName)))
            .Select(s => new { s.Id, s.Title })
            .ToListAsync(ct);
        foreach (var series in noMappings)
        {
            issues.Add(new HealthIssue("series", "warning", "health.issue.noSourceMappings",
                new { series = series.Title }, series.Id));
        }

        var dump = await mangaBakaDump.GetStatusAsync(ct);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var uptime = DateTime.UtcNow - process.StartTime.ToUniversalTime();
        if (!dump.Present && uptime > TimeSpan.FromHours(1))
        {
            issues.Add(new HealthIssue("mangaBakaDump", "warning", "health.issue.dumpMissing"));
        }
        else if (dump.Present && mangaBakaDump.Damaged)
        {
            issues.Add(new HealthIssue("mangaBakaDump", "error", "health.issue.dumpDamaged"));
        }
        else if (dump.Present && dump.RefreshedAt < DateTime.UtcNow.AddHours(-72))
        {
            issues.Add(new HealthIssue("mangaBakaDump", "warning", "health.issue.dumpStale",
                new { at = dump.RefreshedAt }));
        }

        return issues;
    }
}

/// <summary>
/// The set of health-issue messages seen on the last check, so <c>HealthCheckJob</c> only
/// notifies on newly-appeared issues rather than every tick. In-memory: a restart re-notifies
/// on anything still wrong, which is acceptable.
/// </summary>
public class HealthState
{
    private HashSet<string> _lastSeen = [];

    /// <summary>Records the current issues and returns those not present on the previous check.</summary>
    public List<HealthIssue> Diff(IReadOnlyList<HealthIssue> current)
    {
        var currentKeys = current.Select(i => i.Identity).ToHashSet();
        var fresh = current.Where(i => !_lastSeen.Contains(i.Identity)).ToList();
        _lastSeen = currentKeys;
        return fresh;
    }
}
