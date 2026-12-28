using Maki.Api.Jobs;
using Maki.Api.Localization;
using Maki.Api.Services.NeedsYou;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;
using Quartz.Impl.Matchers;

namespace Maki.Api.Services;

/// <summary>One of the six areas the Health page opens on. Codes and numbers only: the page words them.</summary>
/// <param name="State">One of <see cref="HealthAreaState"/>.</param>
/// <param name="Figure">What <paramref name="Value"/> counts, for example <c>noSource</c> or <c>series</c>.</param>
/// <param name="Total">Set where the figure reads "3 of 4".</param>
/// <param name="Name">The drive the free space is measured on.</param>
public sealed record HealthArea(string Id, string State, string Figure, long? Value = null, int? Total = null, string? Name = null);

/// <param name="CheckedAt">When the last whole check ran, null before the first one.</param>
/// <param name="Needs">
/// The "Needs you" entries, by id, and with <paramref name="OpenChecks"/> what the states were worked out from.
/// The page lists both too, and holds the areas back until they agree.
/// </param>
public sealed record HealthAreas(
    DateTime? CheckedAt, DateTime? NextCheckAt, bool Checking,
    IReadOnlyList<HealthArea> Areas, IReadOnlyList<string> Needs, IReadOnlyList<string> OpenChecks);

/// <summary>A problem that went away.</summary>
public sealed record HealthFixed(long Id, string Message, DateTime At);

public static class HealthAreaState
{
    public const string Fine = "fine";
    public const string Look = "look";
    public const string Broken = "broken";

    /// <summary>Its folder is offline, so nothing in it can be judged.</summary>
    public const string Hold = "hold";

    public const string Unchecked = "unchecked";
}

/// <summary>
/// What the Health page opens on: a state and one figure for each area, and what went away lately. Reads only
/// what the last check, scan and job runs left behind: no disk, no network.
/// </summary>
public sealed class HealthAreaService(
    MakiDbContext db, NeedsYouService needsYou, ISchedulerFactory schedulers, HealthRefreshGate gate, TimeProvider time,
    ILocalizer localizer)
{
    public const string Library = "library";
    public const string Files = "files";
    public const string Storage = "storage";
    public const string Connections = "connections";
    public const string Downloads = "downloads";
    public const string Jobs = "jobs";

    /// <summary>The check on Maki's own folder. Every run writes it, so it tells when the last one was.</summary>
    private const string EveryRun = "config";

    private const int MaxFixed = 4;
    private static readonly TimeSpan Lately = TimeSpan.FromDays(30);

    /// <summary>What a service's check says once its address is filled in.</summary>
    private static readonly HashSet<string?> SetUp =
        ["health.check.connected", "health.check.connectionFailed", "health.check.incompleteConfig", "health.check.kavitaAccountGone"];

    private static readonly Func<HealthCheckRecord, bool> Unattended = HealthTransitions.Unattended.Compile();

    /// <summary>The area a check belongs to. The page sorts them the same way in <c>lib/healthAreas.ts</c>.</summary>
    internal static string AreaOf(string checkId, string category) => category switch
    {
        _ when checkId.StartsWith("legacy:root:", StringComparison.Ordinal) => Storage,
        _ when checkId == "browser" => Downloads,
        _ when checkId is "scheduler" or "upscaler" => Jobs,
        "library" => Library,
        "connections" => Connections,
        "downloads" => Downloads,
        "job" => Jobs,
        _ => Storage,
    };

    /// <summary>The area an entry of the "Needs you" list belongs to, or null for a kind that is one check of any area.</summary>
    internal static string? AreaOfKind(string kind) => kind switch
    {
        "series-no-source" or "source-failing" => Library,
        "file-problem" or "repair-review" or "repair-failed" => Files,
        "folder-offline" or "disk-low" => Storage,
        "connection-down" => Connections,
        _ => null,
    };

    public async Task<HealthAreas> ReadAsync(CancellationToken ct)
    {
        var needs = await needsYou.ListAsync(NeedsYouArea.Health, ct);
        var checks = await db.HealthChecks.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
        var open = checks.Where(Unattended).ToList();
        var checkedAt = checks.Find(c => c.Id == EveryRun)?.CheckedAt;
        // An entry that is one check gets its area from that check, which is among the open ones.
        var problems = open.Select(c => (Area: AreaOf(c.Id, c.Category), Broken: c.Status == "error"))
            .Concat(needs.Where(n => AreaOfKind(n.Kind) is not null)
                .Select(n => (Area: AreaOfKind(n.Kind)!, Broken: n.Severity == NeedsYouSeverity.Blocked)))
            .ToLookup(p => p.Area, p => p.Broken);
        string State(string area) =>
            problems[area].Any(broken => broken) ? HealthAreaState.Broken
            : problems.Contains(area) ? HealthAreaState.Look
            : checkedAt is null ? HealthAreaState.Unchecked
            : HealthAreaState.Fine;

        var scheduler = await schedulers.GetScheduler(ct);
        var registered = (await scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), ct)).Select(k => $"job:{k}").ToHashSet(StringComparer.Ordinal);
        var next = (await scheduler.GetTriggersOfJob(HealthCheckJob.Key, ct))
            .Select(t => t.GetNextFireTimeUtc()).Where(t => t is not null).Min();

        return new HealthAreas(
            checkedAt, next?.UtcDateTime, gate.IsRunning,
            [
                await LibraryAsync(State(Library), needs, open, ct),
                await FilesAsync(State(Files), ct),
                StorageArea(State(Storage), checks, checkedAt),
                ConnectionsArea(State(Connections), checks),
                await DownloadsAsync(State(Downloads), open, ct),
                JobsArea(State(Jobs), checks, open, registered),
            ],
            needs.Select(n => n.Id).ToList(),
            open.Select(c => c.Id).ToList());
    }

    private async Task<HealthArea> LibraryAsync(
        string state, IReadOnlyList<NeedsYouEntry> needs, List<HealthCheckRecord> open, CancellationToken ct)
    {
        // The entry knows which of them found a source since the check ran.
        var without = needs.FirstOrDefault(n => n.Kind == "series-no-source")?.Count
            ?? open.Count(c => c.Id.StartsWith("legacy:series:", StringComparison.Ordinal));
        return without > 0
            ? new(Library, state, "noSource", without)
            : new(Library, state, "series", await db.Series.Active().CountAsync(ct));
    }

    /// <summary>Counted as <see cref="Controllers.HealthController.Overview"/> counts them.</summary>
    private async Task<HealthArea> FilesAsync(string state, CancellationToken ct)
    {
        var open = await db.HealthFindings
            .Where(i => i.State == "open" && db.HealthFiles.Any(f => f.Id == i.FileId && f.Version == i.Version && !f.Removed))
            .Select(i => i.FileId).Distinct().CountAsync(ct);
        var look = state is HealthAreaState.Look or HealthAreaState.Broken;
        if (look && open > 0)
        {
            return new(Files, state, "openFiles", open);
        }

        var offline = look ? [] : await HealthMonitor.OfflineRootsAsync(db, ct);
        if (offline.Count > 0)
        {
            var waiting = db.HealthFiles.Where(f => !f.Removed && offline.Contains(f.RootFolderId));
            var missing = await waiting.CountAsync(
                f => db.HealthFindings.Any(i => i.FileId == f.Id && i.Version == f.Version && i.Kind == "missing" && i.State == "open"), ct);
            // Until a scan has looked at the folder nothing in it is called missing.
            if ((missing > 0 ? missing : await waiting.CountAsync(ct)) is > 0 and var held)
            {
                return new(Files, HealthAreaState.Hold, "onHold", held);
            }
        }

        // Open, and yet nothing anyone has to do: a second copy of the same file.
        if (open > 0)
        {
            return new(Files, state, "copies", open);
        }

        // Every path is at least "", which lets SQLite count in the index of files still there.
        var files = await db.HealthFiles.CountAsync(f => !f.Removed && string.Compare(f.RelativePath, "") >= 0, ct);
        return new(Files, files == 0 && !look ? HealthAreaState.Unchecked : state, "files", files);
    }

    private static HealthArea StorageArea(string state, List<HealthCheckRecord> checks, DateTime? checkedAt)
    {
        // The row of a drive that is no longer used stays as its last check left it.
        var drives = checks
            .Where(c => c.MessageKey == "health.check.diskFree" && (Unattended(c) || c.CheckedAt >= checkedAt - TimeSpan.FromMinutes(1)))
            .Select(c => HealthMonitor.HealthParams(c.ParamsJson))
            .Select(p => (Drive: p.GetValueOrDefault("drive") as string, Free: Number(p, "gib")))
            .Where(d => d.Free is not null).ToList();
        if (drives.Count == 0)
        {
            return new(Storage, state, "unknown");
        }

        var (drive, free) = drives.MinBy(d => d.Free);
        return new(Storage, state, "free", (long)(free!.Value * Math.Pow(1024, 3)), Name: drive);
    }

    private static double? Number(Dictionary<string, object?> values, string name) =>
        values.GetValueOrDefault(name) switch { double number => number, long number => number, _ => null };

    private static HealthArea ConnectionsArea(string state, List<HealthCheckRecord> checks)
    {
        var services = checks.Where(c => c.Category == Connections && !c.Acknowledged && SetUp.Contains(c.MessageKey)).ToList();
        return new(Connections, state, "answered", services.Count(c => c.Status == "healthy"), services.Count);
    }

    private async Task<HealthArea> DownloadsAsync(string state, List<HealthCheckRecord> open, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (open.Find(c => c.Id == "downloads") is { } check)
        {
            long failed = await HousekeepingJob.RecentFailures(db.DownloadQueue, now, now - Lately).CountAsync(ct);
            // Retried since the check ran, while its row still says what it counted.
            return new(Downloads, state, "failed", failed > 0 ? failed : (long)(Number(HealthMonitor.HealthParams(check.ParamsJson), "count") ?? 0));
        }

        var since = now - Lately;
        return new(Downloads, state, "finished",
            await db.DownloadQueue.CountAsync(q => q.Status == QueueStatus.Completed && (q.CompletedAt ?? q.QueuedAt) >= since, ct));
    }

    private static HealthArea JobsArea(
        string state, List<HealthCheckRecord> checks, List<HealthCheckRecord> open, HashSet<string> registered)
    {
        var failed = open.Count(c => c.Category == "job");
        return failed > 0
            ? new(Jobs, state, "failedJobs", failed)
            : new(Jobs, state, "ranJobs", checks.Count(c => c.Category == "job" && c.Status == "healthy" && registered.Contains(c.Id)));
    }

    /// <summary>Up to four problems that went away in the last 30 days and are still away, newest first.</summary>
    public async Task<IReadOnlyList<HealthFixed>> FixedAsync(CancellationToken ct)
    {
        var since = time.GetUtcNow().UtcDateTime - Lately;
        var rows = await db.HealthHistory.AsNoTracking()
            .Where(h => h.CreatedAt >= since &&
                (h.Kind == "job" && h.MessageKey == "health.check.jobSucceeded" ||
                 h.Kind == "transition" && h.ParamsJson!.Contains("\"status\":\"healthy\"")))
            .OrderByDescending(h => h.Id).Take(200).ToListAsync(ct);
        if (rows.Count == 0)
        {
            return [];
        }

        var left = (await db.HealthChecks.AsNoTracking()
                .Where(c => c.Status == "warning" || c.Status == "error" || c.Status == "unavailable" || c.Acknowledged).ToListAsync(ct))
            .Where(c => HealthTransitions.IsIssue(c.Status) || HealthTransitions.HiddenForGood(c))
            .Select(c => c.Category == "job" ? HealthMonitor.HealthParams(c.ParamsJson).GetValueOrDefault("job") as string : c.Id)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var found = new List<HealthFixed>();
        foreach (var row in rows)
        {
            var values = HealthMonitor.HealthParams(row.ParamsJson);
            var id = values.GetValueOrDefault(row.Kind == "job" ? "job" : "check") as string;
            if (row.Kind == "transition" && !HealthTransitions.IsIssue(values.GetValueOrDefault("from") as string ?? ""))
            {
                continue;
            }

            // The folder's own check says the same.
            if (id is null || id.StartsWith("legacy:root:", StringComparison.Ordinal) || !left.Add(id))
            {
                continue;
            }

            var message = row.Kind == "job"
                ? Worded("health.fixed.job", row.ParamsJson)
                : FixedMessage(id, values);
            if (message.Length == 0)
            {
                continue;
            }

            found.Add(new HealthFixed(row.Id, message, row.CreatedAt));
            if (found.Count == MaxFixed)
            {
                break;
            }
        }

        return found;
    }

    private string FixedMessage(string checkId, Dictionary<string, object?> values)
    {
        var key = values.GetValueOrDefault("detailKey") as string;
        var paramsJson = values.GetValueOrDefault("detailParams") as string;
        return key switch
        {
            "health.check.diskFree" => Worded("health.fixed.drive", paramsJson),
            "health.check.connected" => Worded("health.fixed.service", paramsJson),
            "health.check.databaseCurrent" => Worded("health.fixed.database", paramsJson),
            "health.check.writable" when checkId != EveryRun => Worded("health.fixed.folder", paramsJson),
            "health.issue.dumpStale" or "health.issue.dumpMissing" or "health.issue.dumpDamaged" => Worded("health.fixed.dump", paramsJson),
            "health.issue.noSourceMappings" => Worded("health.fixed.series", paramsJson),
            "health.issue.mappingFailing" => Worded("health.fixed.mapping", paramsJson),
            "health.issue.sourceUnstable" => Worded("health.fixed.source", paramsJson),
            // These rows keep saying what was wrong after it went away.
            _ when checkId.StartsWith("legacy:", StringComparison.Ordinal) => "",
            { Length: > 0 } => Worded(key, paramsJson),
            _ => values.GetValueOrDefault("detailMessage") as string ?? "",
        };
    }

    private string Worded(string key, string? paramsJson) =>
        localizer.Get(key, HealthMonitor.WordedKeys(JobLabels.Worded(HealthMonitor.HealthParams(paramsJson), localizer), k => localizer.Get(k)));
}
