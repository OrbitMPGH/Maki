using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.NeedsYou;

/// <summary>Root folders the last health check could not use, each with the downloads that wait for it.</summary>
internal sealed class FolderOfflineCollector : INeedsYouCollector
{
    public string Kind => "folder-offline";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var checks = (await context.UnattendedAsync(ct))
            .Select(c => (Check: c, Missing: NeedsYouContext.IdAfter(c.Id, "legacy:root:"), Unusable: NeedsYouContext.IdAfter(c.Id, "root:")))
            .Where(c => (c.Missing ?? c.Unusable) is not null)
            .GroupBy(c => (c.Missing ?? c.Unusable)!.Value)
            .ToList();
        if (checks.Count == 0)
        {
            return [];
        }

        var roots = await context.RootsAsync(ct);
        var waiting = await HeldDownloads.CountByRootAsync(HeldDownloads.Waiting(context.Queue), ct);
        var findings = new List<NeedsYouFinding>();
        foreach (var group in checks)
        {
            // Pointed somewhere else or removed since the check ran.
            if (!roots.TryGetValue(group.Key, out var root) ||
                !group.Any(c => Equals(HealthMonitor.HealthParams(c.Check.ParamsJson).GetValueOrDefault("path"), root.Path)))
            {
                continue;
            }

            var held = waiting.GetValueOrDefault(root.Id);
            findings.Add(new NeedsYouFinding($"{Kind}:{root.Id}", held?.Count ?? 0,
                new("checks.refresh", []), NeedsYouStep.Open(HeldDownloads.RootFolderSettings))
            {
                Severity = NeedsYouSeverity.Blocked,
                Since = group.Min(c => c.Check.ChangedAt),
                Facts = new()
                {
                    ["rootFolderId"] = root.Id, ["path"] = root.Path,
                    ["reason"] = group.Any(c => c.Missing is not null) ? "missing" : "notWritable",
                    [HealthChecks.Ids] = group.Select(c => c.Check.Id).ToList(),
                },
                SeriesIds = held?.SeriesIds ?? [],
            });
        }

        return findings;
    }
}

/// <summary>Drives running low, unless <see cref="DiskFullCollector"/> already names a folder on them.</summary>
internal sealed class DiskLowCollector(DownloadDiskHold diskHold) : INeedsYouCollector
{
    public string Kind => "disk-low";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var low = (await context.UnattendedAsync(ct)).Where(c => c.MessageKey == "health.check.diskFree").ToList();
        if (low.Count == 0)
        {
            return [];
        }

        var drives = await context.DrivesAsync(ct);
        var full = (await HeldDownloads.FullAsync(diskHold, context, ct)).Keys
            .Select(h => HeldDownloads.DriveOf(h.Path, drives)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // The check has no place of its own. How much room a folder keeps free is set where the folders are.
        return low.Where(c => !full.Contains(c.Id["disk:".Length..]))
            .Select(c => HealthChecks.Finding(Kind, c) with { Actions = [NeedsYouStep.Open(HeldDownloads.RootFolderSettings)] }).ToList();
    }
}

/// <summary>Services Maki cannot reach, once health calls them down rather than on the first miss.</summary>
internal sealed class ConnectionDownCollector : INeedsYouCollector
{
    public string Kind => "connection-down";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct) =>
        (await context.UnattendedAsync(ct))
        .Where(c => c.Category == HealthChecks.Connections && c.Id != KavitaDownCollector.CheckId &&
                    HealthTransitions.IsIssue(c.NotifiedStatus))
        .Select(c => HealthChecks.Finding(Kind, c)).ToList();
}

/// <summary>Every other health check that wants someone and has no kind of its own.</summary>
internal sealed class CheckFailedCollector : INeedsYouCollector
{
    /// <summary>
    /// Counted by their own collectors, or nothing to do about: job failures run again on their schedule, and
    /// the two bins only say that a low drive has something to empty.
    /// </summary>
    private static readonly string[] Elsewhere =
    [
        "root:", "legacy:root:", "legacy:series:", "legacy:source:", "legacy:mapping:", "downloads", "upgrade-trash", "recycle-bin",
    ];

    public string Kind => "check-failed";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var failingRoots = await context.FailingRootsAsync(ct);
        return (await context.UnattendedAsync(ct))
            .Where(c => c.Category is not ("job" or HealthChecks.Connections) && c.MessageKey != "health.check.diskFree" &&
                        !Elsewhere.Any(id => c.Id.StartsWith(id, StringComparison.Ordinal)) &&
                        // What could not be measured on an offline folder is that folder's entry.
                        !((NeedsYouContext.IdAfter(c.Id, "staging:") ?? NeedsYouContext.IdAfter(c.Id, "disk:root:")) is { } root &&
                          failingRoots.Contains(root)))
            .Select(c => c.Id.StartsWith("legacy:mangaBakaDump:", StringComparison.Ordinal)
                ? HealthChecks.Finding(Kind, c) with { Actions = [new("catalogue.refresh", [])] }
                : HealthChecks.Finding(Kind, c))
            .ToList();
    }
}

/// <summary>Monitored series no enabled source is linked to, as health last listed them and still true now.</summary>
internal sealed class SeriesWithoutSourceCollector(SourceAvailability availability) : INeedsYouCollector
{
    public string Kind => "series-no-source";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.ManageSources;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var since = (await context.UnattendedAsync(ct))
            .Select(c => (Id: NeedsYouContext.IdAfter(c.Id, "legacy:series:"), c.ChangedAt))
            .Where(c => c.Id is not null)
            .ToDictionary(c => c.Id!.Value, c => c.ChangedAt);
        if (since.Count == 0)
        {
            return [];
        }

        var ids = since.Keys.ToList();
        var disabled = await availability.DisabledAsync(ct);
        var still = await context.Series.Active()
            .Where(s => ids.Contains(s.Id) && !s.SourceMatchPending && s.MonitorNewItems != NewChapterMonitorMode.None &&
                        !s.SourceMappings.Any(m => m.Enabled && !disabled.Contains(m.SourceName)))
            .Select(s => s.Id).ToListAsync(ct);
        if (still.Count == 0)
        {
            return [];
        }

        var oldestFirst = still.OrderBy(id => since[id]).ThenBy(id => id).ToList();
        return
        [
            new NeedsYouFinding(Kind, still.Count, new NeedsYouStep("sources.autoMatch", new() { ["seriesIds"] = oldestFirst }))
            {
                Facts = new() { [HealthChecks.Ids] = oldestFirst.Select(id => $"legacy:series:{id}").ToList() },
                Since = since[oldestFirst[0]],
                SeriesIds = oldestFirst,
            },
        ];
    }
}

/// <summary>
/// Sources whose linked series have not listed for a day. Every refresh tries again, so a shorter outage is
/// left to clear by itself.
/// </summary>
internal sealed class SourceFailingCollector(SourceAvailability availability) : INeedsYouCollector
{
    internal static readonly TimeSpan Patience = TimeSpan.FromDays(1);

    private const string SourcePrefix = "legacy:source:";
    private const string MappingPrefix = "legacy:mapping:";

    public string Kind => "source-failing";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var unattended = await context.UnattendedAsync(ct);
        var old = unattended.Where(c => c.ChangedAt <= context.Now - Patience).ToList();
        var sources = old.Where(c => c.Id.StartsWith(SourcePrefix, StringComparison.Ordinal))
            .ToDictionary(c => c.Id[SourcePrefix.Length..], c => c.ChangedAt, StringComparer.OrdinalIgnoreCase);
        var mappings = old.Select(c => (Id: NeedsYouContext.IdAfter(c.Id, MappingPrefix), c.ChangedAt))
            .Where(c => c.Id is not null).ToDictionary(c => c.Id!.Value, c => c.ChangedAt);
        if (sources.Count == 0 && mappings.Count == 0)
        {
            return [];
        }

        var disabled = await availability.DisabledAsync(ct);
        var failing = await context.Series.Active()
            .SelectMany(s => s.SourceMappings)
            .Where(m => m.Enabled && m.LastError != null && !disabled.Contains(m.SourceName))
            .Select(m => new { m.Id, m.SeriesId, m.SourceName, m.LastError })
            .ToListAsync(ct);
        var behind = unattended.ToDictionary(c => c.Id, c => c.Id, StringComparer.OrdinalIgnoreCase);
        // The younger checks of the same source too, or hiding the entry would only bring it back a day later.
        var checks = failing.ToLookup(m => m.SourceName, m => $"{MappingPrefix}{m.Id}", StringComparer.OrdinalIgnoreCase);
        return failing
            .Where(m => sources.ContainsKey(m.SourceName) || mappings.ContainsKey(m.Id))
            .OrderBy(m => m.Id)
            .GroupBy(m => m.SourceName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new NeedsYouFinding($"{Kind}:{g.Key}", g.Count(),
                new NeedsYouStep("checks.refreshSource", new() { ["source"] = g.Key }))
            {
                Since = sources.TryGetValue(g.Key, out var at) ? at : g.Min(m => mappings[m.Id]),
                Facts = new()
                {
                    ["source"] = g.Key,
                    [HealthChecks.Ids] = checks[g.Key].Prepend(SourcePrefix + g.Key).Select(id => behind.GetValueOrDefault(id)).OfType<string>().ToList(),
                },
                Detail = g.First().LastError,
                SeriesIds = g.Select(m => m.SeriesId).Distinct().Take(NeedsYouService.MaxExamples).ToList(),
            })
            .ToList();
    }
}

/// <summary>Open findings of the file scan, one per kind of problem.</summary>
internal sealed class FileProblemCollector : INeedsYouCollector
{
    public string Kind => "file-problem";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        // Nothing on a folder that is offline can be judged or repaired; the folder has its own entry.
        var failing = await context.FailingRootsAsync(ct);
        var roots = (await context.RootsAsync(ct)).Keys.Where(id => !failing.Contains(id)).ToList();
        var open =
            from finding in context.Db.HealthFindings.AsNoTracking()
            // Two copies of one file harm nothing: that finding is a tip to save space.
            where finding.State == "open" && finding.Kind != "duplicate"
            join file in context.Db.HealthFiles.AsNoTracking()
                on new { Id = finding.FileId, finding.Version } equals new { file.Id, file.Version }
            where !file.Removed && roots.Contains(file.RootFolderId) &&
                  // A missing file also differs from its record in size.
                  (finding.Kind != "sizeMismatch" || file.Size >= 0)
            select new { finding.Kind, finding.CreatedAt, file.SeriesId };
        var kinds = await open.GroupBy(f => f.Kind)
            .Select(g => new { Kind = g.Key, Count = g.Count(), Since = g.Min(f => f.CreatedAt) }).ToListAsync(ct);
        return kinds
            .Select(k => NeedsYouFinding.ToOpen($"{Kind}:{k.Kind}", k.Count, $"/health?tab=files&kind={k.Kind}") with
            {
                Since = k.Since,
                Facts = new() { ["problem"] = k.Kind },
                LoadSeriesIds = async token => await open.Where(f => f.Kind == k.Kind && f.SeriesId != null)
                    .GroupBy(f => f.SeriesId!.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                    .Select(g => g.Key).Take(NeedsYouService.MaxExamples).ToListAsync(token),
            })
            .ToList();
    }
}

/// <summary>Repairs with a replacement ready that someone has to look at.</summary>
internal sealed class RepairReviewCollector : INeedsYouCollector
{
    public string Kind => "repair-review";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        // A delete in review is only a dialog someone opened, and closing it leaves the row behind.
        var rows = await Repairs.WithSeriesAsync(
            context, context.Db.HealthOperations.Where(o => o.Status == "review" && o.Kind != "delete" && o.DismissedAt == null), ct);
        return rows.Count == 0
            ? []
            :
            [
                NeedsYouFinding.ToOpen(Kind, rows.Count, Repairs.Page) with
                {
                    Since = rows.Min(r => r.CreatedAt),
                    Facts = rows.Count == 1 ? new() { ["operationId"] = rows[0].Id } : [],
                    SeriesIds = Repairs.Examples(rows),
                },
            ];
    }
}

/// <summary>Repairs, deletes and relinks that failed and can still be tried again, one finding per reason.</summary>
internal sealed class RepairFailedCollector : INeedsYouCollector
{
    public string Kind => "repair-failed";
    public string Area => NeedsYouArea.Health;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        // One whose file changed since can never run again; HealthController.Listed drops it the same way.
        var db = context.Db;
        var rows = await Repairs.WithSeriesAsync(context, db.HealthOperations.Where(o =>
            o.Status == "failed" && o.DismissedAt == null &&
            !db.HealthFiles.Any(f => f.Id == o.FileId && (f.Removed || f.Version != o.Version))), ct);
        return rows.GroupBy(r => (r.Kind, r.ErrorKey))
            .Select(g =>
            {
                var newest = g.First();
                var retry = g.Count() == 1 && newest.Kind == "repair";
                return new NeedsYouFinding(
                    $"{Kind}:{g.Key.Kind}:{g.Key.ErrorKey ?? "message"}", g.Count(),
                    retry ? new("checks.retryOperation", new() { ["operationId"] = newest.Id }) : NeedsYouStep.Open(Repairs.Page))
                {
                    Since = g.Min(r => r.FinishedAt ?? r.CreatedAt),
                    Facts = new()
                    {
                        ["operation"] = g.Key.Kind, ["reason"] = g.Key.ErrorKey,
                        ["params"] = HealthMonitor.HealthParams(newest.ErrorParamsJson),
                    },
                    Detail = newest.Error,
                    SeriesIds = Repairs.Examples(g),
                };
            })
            .ToList();
    }
}

internal static class Repairs
{
    public const string Page = "/health?tab=repairs";

    public sealed record Row(
        int Id, string Kind, string? ErrorKey, string? ErrorParamsJson, string? Error, DateTime CreatedAt, DateTime? FinishedAt,
        int? SeriesId);

    /// <summary>Newest first, on the root folders the caller has.</summary>
    public static async Task<List<Row>> WithSeriesAsync(
        NeedsYouContext context, IQueryable<HealthOperation> operations, CancellationToken ct)
    {
        var roots = (await context.RootsAsync(ct)).Keys.ToList();
        return await (
                from o in operations.AsNoTracking()
                join f in context.Db.HealthFiles.AsNoTracking() on o.FileId equals f.Id
                where roots.Contains(f.RootFolderId)
                orderby o.Id descending
                select new Row(o.Id, o.Kind, o.ErrorKey, o.ErrorParamsJson, o.Error, o.CreatedAt, o.FinishedAt, f.SeriesId))
            .ToListAsync(ct);
    }

    public static IReadOnlyList<int> Examples(IEnumerable<Row> rows) =>
        rows.Select(r => r.SeriesId).OfType<int>().Distinct().Take(NeedsYouService.MaxExamples).ToList();
}

internal static class HealthChecks
{
    public const string Connections = "connections";
    public const string FlareSolverr = "FlareSolverr";

    /// <summary>The fact with the ids of the checks behind an entry, for the Health page to hide them.</summary>
    public const string Ids = "checkIds";

    /// <summary>One check as one finding: the place the check itself links to, or a new look where it has none.</summary>
    public static NeedsYouFinding Finding(string kind, HealthCheckRecord check) =>
        new($"{kind}:{check.Id}", 1, check.Url is { } url ? NeedsYouStep.Open(url) : new("checks.refresh", []))
        {
            Severity = check.Status == "error" && check.Category != Connections ? NeedsYouSeverity.Blocked : NeedsYouSeverity.Attention,
            Since = check.ChangedAt,
            Facts = new()
            {
                ["check"] = check.Id, ["reason"] = check.MessageKey, ["params"] = HealthMonitor.HealthParams(check.ParamsJson),
                [Ids] = new List<string> { check.Id },
            },
            // A row from before checks had keys holds its sentence here.
            Detail = check.Message is { Length: > 0 } text ? text : null,
        };
}
