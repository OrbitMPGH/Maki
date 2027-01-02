using System.Globalization;
using Maki.Api.Jobs;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.NeedsYou;

/// <summary>
/// Failed downloads no automatic retry will pick up, one finding per reason and source, with the steps
/// <see cref="DownloadFixes"/> has for that reason. The activity page also gets what Maki tries again by itself.
/// </summary>
internal sealed class FailedDownloadsCollector(IAppSettings settings) : INeedsYouCollector
{
    private const int DetailLength = 300;

    private static readonly string[] NeverAutomatic =
        [.. DownloadQueueService.PermanentErrorKeys, .. DownloadQueueService.ManualRetryOnlyErrorKeys];

    public string Kind => "download-failed";
    public string Area => NeedsYouArea.Activity;
    public MakiPermission Permission => MakiPermission.ManageDownloadQueue;

    private sealed record Row(
        int Id, int SeriesId, int RootFolderId, AcquisitionProtocol Protocol, string? ErrorKey, string? ErrorParamsJson,
        string? ErrorMessage, string? Title, DateTime? NextAttempt, string? MappedSource, decimal? Chapter, int? Volume)
    {
        public string Source => Protocol == AcquisitionProtocol.Torrent
            ? DownloadQueueService.TorrentSourceName
            : MappedSource ?? DownloadQueueService.UnknownSourceName;
    }

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var attempts = await AutomaticAttemptsAsync(ct);
        var rows = await RowsAsync(Unsettled(context.Queue, context.Db).Where(q =>
            q.Protocol == AcquisitionProtocol.Torrent || q.RetryCount >= attempts ||
            (q.ErrorKey != null && NeverAutomatic.Contains(q.ErrorKey))), ct);
        var findings = new List<NeedsYouFinding>();
        foreach (var group in rows.GroupBy(r => (r.ErrorKey, Source: SourceOf(r))))
        {
            findings.Add(await StuckAsync(context, group.Key.ErrorKey, group.Key.Source, group.ToList(), ct));
        }

        if (context.WithWaiting)
        {
            findings.AddRange(await WaitingAsync(context, attempts, ct));
        }

        return findings;
    }

    /// <summary>Torrents stay apart from every other source, since a bulk retry never takes them.</summary>
    private static string? SourceOf(Row row) =>
        row.Protocol != AcquisitionProtocol.Torrent && DownloadFixes.OneCauseForAllSources(row.ErrorKey) ? null : row.Source;

    private async Task<NeedsYouFinding> StuckAsync(
        NeedsYouContext context, string? reason, string? source, List<Row> rows, CancellationToken ct)
    {
        var newest = rows[0];
        var one = rows.Count == 1 ? newest : null;
        var series = rows.Select(r => r.SeriesId).Distinct().ToList();
        var fix = DownloadFixes.For(reason,
            reason == DownloadFailureReason.ChallengeNotSolved ? await FlareSolverrAsync(context, ct) : FlareSolverrState.Working);
        var facts = new Dictionary<string, object?>
        {
            ["cause"] = fix.Cause, ["reason"] = reason, ["source"] = source, ["series"] = series.Count,
            // Which messages in the bell say the same.
            ["seriesIds"] = series,
            ["releases"] = rows.All(r => r.Protocol != AcquisitionProtocol.Scraper),
        };
        if (reason is not null)
        {
            facts["params"] = HealthMonitor.HealthParams(newest.ErrorParamsJson);
        }

        if (one is not null)
        {
            facts["chapter"] = one.Chapter;
            facts["volume"] = one.Volume;
            facts["release"] = one.Title;
        }

        if (fix.OneSeries.Contains(DownloadStep.FolderSettings))
        {
            var folders = rows.Select(r => r.RootFolderId).Distinct().ToList();
            facts["folders"] = folders.Count;
            facts["path"] = folders.Count == 1 ? (await context.RootsAsync(ct)).GetValueOrDefault(folders[0])?.Path : null;
        }

        if (fix.OneSeries.Contains(DownloadStep.ClientSettings))
        {
            facts["client"] = (await DownloadClientSettingsStore.LoadAsync(settings, ct)).Kind.DisplayName();
        }

        return new NeedsYouFinding($"{Kind}:{reason ?? "message"}:{source ?? "any"}", rows.Count,
            DownloadFixes.Steps(fix, reason, source, series.Count == 1 ? series[0] : null, one?.Id))
        {
            Facts = facts,
            Detail = newest.ErrorMessage is { Length: > DetailLength } text ? text[..DetailLength] : newest.ErrorMessage,
            SeriesIds = series.Take(NeedsYouService.MaxExamples).ToList(),
        };
    }

    /// <summary>What Maki tries again without anyone, one finding per source with the next time it does.</summary>
    private async Task<IEnumerable<NeedsYouFinding>> WaitingAsync(NeedsYouContext context, int attempts, CancellationToken ct)
    {
        var failed = await RowsAsync(Unsettled(context.Queue, context.Db).Where(q =>
            q.Protocol != AcquisitionProtocol.Torrent && q.RetryCount < attempts &&
            (q.ErrorKey == null || !NeverAutomatic.Contains(q.ErrorKey))), ct);
        var limited = await RowsAsync(context.Queue.Where(q =>
            q.Status == QueueStatus.RateLimited && q.ErrorKey == DownloadFixes.RateLimitedKey && q.HealthOperationId == null), ct);
        return failed.Concat(limited).GroupBy(r => r.Source).Select(group =>
        {
            var reasons = group.Select(r => r.ErrorKey).Distinct().ToList();
            var series = group.Select(r => r.SeriesId).Distinct().ToList();
            return new NeedsYouFinding($"{Kind}:waiting:{group.Key}", group.Count())
            {
                Severity = NeedsYouSeverity.Waiting,
                // The next sweep takes one whose time has come or was never set.
                RetryAt = group.Min(r => r.NextAttempt ?? context.Now),
                Facts = new()
                {
                    ["cause"] = "waiting", ["source"] = group.Key, ["reason"] = reasons.Count == 1 ? reasons[0] : null,
                    ["series"] = series.Count, ["releases"] = group.All(r => r.Protocol != AcquisitionProtocol.Scraper),
                },
                SeriesIds = series.Take(NeedsYouService.MaxExamples).ToList(),
            };
        });
    }

    /// <summary>Newest first.</summary>
    private static Task<List<Row>> RowsAsync(IQueryable<DownloadQueueItem> queue, CancellationToken ct) => queue
        .OrderByDescending(q => q.Id)
        .Select(q => new Row(
            q.Id, q.SeriesId, q.Series!.RootFolderId, q.Protocol, q.ErrorKey, q.ErrorParamsJson, q.ErrorMessage, q.Title,
            q.NextAttempt, q.SourceMapping == null ? null : q.SourceMapping.SourceName,
            q.Chapter == null ? null : q.Chapter.Number, q.Chapter == null ? null : q.Chapter.Volume))
        .ToListAsync(ct);

    /// <summary>
    /// Failed rows not settled since by another row of the same chapter or by its file.
    /// <c>DownloadQueueService.RequeueFailuresAsync</c> reads the same facts.
    /// </summary>
    private static IQueryable<DownloadQueueItem> Unsettled(IQueryable<DownloadQueueItem> queue, MakiDbContext db) =>
        queue.Where(q =>
            q.Status == QueueStatus.Failed &&
            // A repair's download is that repair's business, see RepairFailedCollector.
            q.HealthOperationId == null &&
            (q.ChapterId == null || !db.DownloadQueue.Any(o =>
                o.ChapterId == q.ChapterId && (o.Id > q.Id || o.ActiveChapterId == q.ChapterId))) &&
            (q.Protocol != AcquisitionProtocol.Direct || !db.DownloadQueue.Any(o =>
                o.Id > q.Id && o.Protocol == AcquisitionProtocol.Direct && o.SeriesId == q.SeriesId &&
                o.SourceMappingId == q.SourceMappingId && o.SourceChapterId == q.SourceChapterId)) &&
            (q.UpgradeInfoJson != null || q.Chapter == null || !(
                (q.Chapter.ChapterFile != null && q.Chapter.ChapterFile.DateAdded >= q.QueuedAt) ||
                (q.Chapter.FileRemovedAt != null && q.Chapter.FileRemovedAt >= q.QueuedAt))));

    /// <summary>How many attempts the automatic retry makes, 0 when it is off.</summary>
    private async Task<int> AutomaticAttemptsAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.DownloadRetryEnabled, ct) == "false" ? 0
        : int.TryParse(await settings.GetAsync(SettingKeys.DownloadRetryMaxAttempts, ct), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var attempts) ? attempts
        : RetryFailedDownloadsJob.DefaultMaxAttempts;

    private async Task<FlareSolverrState> FlareSolverrAsync(NeedsYouContext context, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct)) ? FlareSolverrState.NotSetUp
        : await context.FailingAsync(HealthChecks.FlareSolverr, ct) ? FlareSolverrState.Down
        : FlareSolverrState.Working;
}

/// <summary>Finished downloads parked until someone says what happens to the files they would replace.</summary>
internal sealed class ImportWaitingCollector : INeedsYouCollector
{
    public string Kind => "import-waiting";
    public string Area => NeedsYouArea.Activity;
    public string? AlsoIn => NeedsYouArea.Import;
    public MakiPermission Permission => MakiPermission.ManageDownloadQueue;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var rows = await context.Queue.Where(q => q.Status == QueueStatus.AwaitingImport)
            .OrderBy(q => q.Id).Select(q => new { q.Id, q.SeriesId, q.Title, q.ErrorKey }).ToListAsync(ct);
        if (rows.Count == 0)
        {
            return [];
        }

        var one = rows.Count == 1 ? rows[0] : null;
        return
        [
            new NeedsYouFinding(Kind, rows.Count, one is null
                ? NeedsYouStep.Open(HeldDownloads.QueuePage)
                : new("queue.reviewImport", new() { ["queueItemId"] = one.Id }))
            {
                Facts = one is null ? [] : new() { ["release"] = one.Title, ["reason"] = one.ErrorKey },
                SeriesIds = rows.Select(r => r.SeriesId).Distinct().Take(NeedsYouService.MaxExamples).ToList(),
            },
        ];
    }
}

/// <summary>Downloads held by a pause with no end, while something waits for it.</summary>
internal sealed class DownloadsPausedCollector(DownloadPauseService pause) : INeedsYouCollector
{
    public string Kind => "downloads-paused";
    public string Area => NeedsYouArea.Activity;
    public MakiPermission Permission => MakiPermission.ManageDownloadQueue;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var state = await pause.ActiveAsync(ct);
        var everything = state.All is { Until: null };
        var sources = state.Sources.Where(p => p.Value.Until is null).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var series = state.PausedSeries.Where(p => p.Value.Until is null).Select(p => p.Key).ToHashSet();
        if (!everything && sources.Count == 0 && series.Count == 0)
        {
            return [];
        }

        var groups = await HeldDownloads.Waiting(context.Queue)
            .GroupBy(q => new { q.SeriesId, Source = q.SourceMapping == null ? null : q.SourceMapping.SourceName })
            .Select(g => new { g.Key.SeriesId, g.Key.Source, Count = g.Count() })
            .ToListAsync(ct);
        var findings = new List<NeedsYouFinding>();
        void Add(string id, string scope, string code, Dictionary<string, object?> args, Func<int, string?, bool> held)
        {
            var waiting = groups.Where(g => held(g.SeriesId, g.Source)).ToList();
            if (waiting.Count == 0)
            {
                return;
            }

            findings.Add(new NeedsYouFinding($"{Kind}:{id}", waiting.Sum(g => g.Count), new NeedsYouStep(code, args))
            {
                Facts = new(args) { ["scope"] = scope },
                SeriesIds = waiting.GroupBy(g => g.SeriesId).OrderByDescending(g => g.Sum(x => x.Count)).ThenBy(g => g.Key)
                    .Select(g => g.Key).Take(NeedsYouService.MaxExamples).ToList(),
            });
        }

        // While everything is paused a pause below it changes nothing, so there is one thing to lift.
        if (everything)
        {
            Add("all", "all", "queue.resume", [], (_, _) => true);
            return findings;
        }

        foreach (var source in sources)
        {
            Add($"source:{source}", "source", "queue.resume", new() { ["source"] = source }, (_, name) => name == source);
        }

        foreach (var id in series)
        {
            Add($"series:{id}", "series", "queue.resumeSeries", new() { ["seriesId"] = id }, (seriesId, _) => seriesId == id);
        }

        return findings;
    }
}

/// <summary>Root folders under their free space limit, with downloads waiting for room.</summary>
internal sealed class DiskFullCollector(DownloadDiskHold diskHold) : INeedsYouCollector
{
    public string Kind => "disk-full";
    public string Area => NeedsYouArea.Activity;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        return (await HeldDownloads.FullAsync(diskHold, context, ct))
            .Select(full => (Hold: full.Key, Held: full.Value))
            .Select(f => NeedsYouFinding.ToOpen(
                $"{Kind}:{f.Hold.RootFolderId}", f.Held.Count, HeldDownloads.RootFolderSettings) with
            {
                Severity = NeedsYouSeverity.Blocked,
                Facts = new()
                {
                    ["rootFolderId"] = f.Hold.RootFolderId, ["path"] = f.Hold.Path,
                    ["freeBytes"] = f.Hold.FreeBytes, ["minFreeBytes"] = f.Hold.MinFreeBytes,
                },
                SeriesIds = f.Held.SeriesIds,
            })
            .ToList();
    }
}

/// <summary>Torrents still on the queue that the download client reports as broken.</summary>
internal sealed class TorrentErrorCollector : INeedsYouCollector
{
    private static readonly QueueStatus[] Active =
        [QueueStatus.Queued, QueueStatus.Downloading, QueueStatus.Validating, QueueStatus.Importing];

    public string Kind => "torrent-error";
    public string Area => NeedsYouArea.Activity;
    public MakiPermission Permission => MakiPermission.ManageDownloadQueue;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        var rows = await context.Queue
            .Where(q => q.Protocol == AcquisitionProtocol.Torrent && Active.Contains(q.Status) &&
                        q.ErrorKey == CompletedDownloadJob.ClientErrorKey)
            .OrderByDescending(q => q.Id)
            .Select(q => new { q.SeriesId, q.ErrorMessage, q.Title }).ToListAsync(ct);
        var series = rows.Select(r => r.SeriesId).Distinct().ToList();
        return rows.Count == 0
            ? []
            :
            [
                NeedsYouFinding.ToOpen(Kind, rows.Count, HeldDownloads.QueuePage) with
                {
                    Detail = rows[0].ErrorMessage,
                    Facts = rows.Count == 1 ? new() { ["release"] = rows[0].Title, ["seriesIds"] = series } : new() { ["seriesIds"] = series },
                    SeriesIds = series.Take(NeedsYouService.MaxExamples).ToList(),
                },
            ];
    }
}

/// <summary>What the pause, disk and offline folder entries share: the rows they hold up, by root folder.</summary>
internal static class HeldDownloads
{
    /// <summary>The queue's own list, below what else stands on Activity.</summary>
    public const string QueuePage = "/activity#queue";

    public const string RootFolderSettings = "/settings?tab=library&s=root-folders";

    public sealed record Held(int Count, IReadOnlyList<int> SeriesIds);

    /// <summary>Rows Maki would download next. Torrents are the client's to run, whatever Maki holds.</summary>
    public static IQueryable<DownloadQueueItem> Waiting(IQueryable<DownloadQueueItem> queue) => queue.Where(q =>
        q.Protocol != AcquisitionProtocol.Torrent &&
        (q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited));

    public static async Task<Dictionary<int, Held>> CountByRootAsync(IQueryable<DownloadQueueItem> queue, CancellationToken ct) =>
        (await queue.GroupBy(q => new { q.Series!.RootFolderId, q.SeriesId })
            .Select(g => new { g.Key.RootFolderId, g.Key.SeriesId, Count = g.Count() }).ToListAsync(ct))
        .GroupBy(g => g.RootFolderId)
        .ToDictionary(g => g.Key, g => new Held(
            g.Sum(x => x.Count),
            g.OrderByDescending(x => x.Count).ThenBy(x => x.SeriesId).Select(x => x.SeriesId)
                .Take(NeedsYouService.MaxExamples).ToList()));

    /// <summary>The folders with downloads waiting for room, as the queue last measured them.</summary>
    public static async Task<IReadOnlyDictionary<DiskHold, Held>> FullAsync(
        DownloadDiskHold diskHold, NeedsYouContext context, CancellationToken ct)
    {
        if (diskHold.Current is not { Count: > 0 } current)
        {
            return new Dictionary<DiskHold, Held>();
        }

        var roots = await context.RootsAsync(ct);
        var waiting = await CountByRootAsync(Waiting(context.Queue), ct);
        // A limit lowered or a folder moved since the measurement no longer holds anything.
        return current
            .Where(h => waiting.ContainsKey(h.RootFolderId) && roots.TryGetValue(h.RootFolderId, out var root) &&
                        root.Path == h.Path && h.FreeBytes < root.EffectiveMinFreeBytes)
            .ToDictionary(h => h, h => waiting[h.RootFolderId]);
    }

    public static string? DriveOf(string path, IEnumerable<string> drives) =>
        DiskSpace.LongestMount(path, drives,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
