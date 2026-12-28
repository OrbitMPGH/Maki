using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Jobs;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Services;

/// <summary>What finished lately and when the next chapters may come, for Activity beside and instead of the queue.</summary>
public sealed class QueueIdleReader(MakiDbContext db, SourceAvailability sources, ISchedulerFactory schedulers, TimeProvider time)
{
    /// <summary>Settled rows looked at for <see cref="FinishedAsync"/>; a big series can finish a hundred chapters in a row.</summary>
    private const int FinishedRows = 400;

    private const int MaxRanges = 3;

    /// <summary>The latest finished run of each series, newest first.</summary>
    public async Task<IReadOnlyList<QueueFinishedDto>> FinishedAsync(int count, CancellationToken ct)
    {
        var slim = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status == QueueStatus.Completed)
            .OrderByDescending(q => q.CompletedAt ?? q.QueuedAt)
            .ThenByDescending(q => q.Id)
            .Take(FinishedRows)
            .Select(q => new QueueHistoryRuns.Row(
                q.Id, q.SeriesId, q.Status, q.CompletedAt ?? q.QueuedAt,
                q.ChapterId == null
                    ? QueueHistoryRuns.Kind.Alone
                    : q.UpgradeInfoJson != null ? QueueHistoryRuns.Kind.Upgrade : QueueHistoryRuns.Kind.Download))
            .ToListAsync(ct);
        var seriesOf = slim.ToDictionary(r => r.Id, r => r.SeriesId);
        var runs = QueueHistoryRuns.Group(slim).DistinctBy(run => seriesOf[run[0]]).Take(count).ToList();
        if (runs.Count == 0)
        {
            return [];
        }

        var ids = runs.SelectMany(r => r).ToList();
        var rows = (await QueueController.Rows(db.DownloadQueue.Where(q => ids.Contains(q.Id))).ToListAsync(ct))
            .Where(r => r.Series is not null)
            .ToDictionary(r => r.Item.Id);
        var next = await new ContinueReadingService(db).NextForAsync(runs.Select(r => seriesOf[r[0]]).ToList(), ct);

        return runs.Where(run => rows.ContainsKey(run[0])).Select(run =>
        {
            var newest = rows[run[0]];
            var chapters = run.Select(rows.GetValueOrDefault).Select(r => r?.Chapter).OfType<Chapter>().DistinctBy(c => c.Id).ToList();
            var ranges = QueueSeriesList.Ranges(chapters.Select(c => c.IsOneShot ? null : c.Number));
            var series = newest.Series!;
            return new QueueFinishedDto(
                series.Id, series.Title, SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh),
                ranges.Take(MaxRanges).ToList(), Math.Max(0, ranges.Count - MaxRanges),
                chapters.Count,
                chapters is [var only] && ranges.Count == 0 ? only.Title : null,
                chapters.Count == 0 ? newest.Item.Title : null,
                newest.Item.CompletedAt ?? newest.Item.QueuedAt,
                next.GetValueOrDefault(series.Id)?.ChapterId);
        }).ToList();
    }

    public async Task<QueueIdleDto> IdleAsync(CancellationToken ct)
    {
        var checks = await RefreshMonitoredSeriesJob.Refreshable(db, await sources.DisabledAsync(ct))
            .Select(s => new { s.LastCheckAt, s.NextCheckAt })
            .ToListAsync(ct);
        var missing = await db.Chapters.Active()
            .CountAsync(c => c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null, ct);
        var due = checks.Count == 0 ? (DateTime?)null : checks.Min(c => c.NextCheckAt ?? DateTime.MinValue);
        return new QueueIdleDto(
            checks.Max(c => c.LastCheckAt),
            due is { } at && await NextRunAsync(ct) is { } run ? RefreshMonitoredSeriesJob.FirstRunFor(at, run) : null,
            missing);
    }

    /// <summary>When the check for new chapters runs next, or null while it is not scheduled.</summary>
    private async Task<DateTime?> NextRunAsync(CancellationToken ct)
    {
        var scheduler = await schedulers.GetScheduler(ct);
        var trigger = await scheduler.GetTrigger(new TriggerKey(RefreshMonitoredSeriesJob.TriggerName), ct);
        if (trigger is null || await scheduler.GetTriggerState(trigger.Key, ct) == TriggerState.Paused)
        {
            return null;
        }

        var now = time.GetUtcNow().UtcDateTime;
        return trigger.GetNextFireTimeUtc()?.UtcDateTime is { } next ? next > now ? next : now : null;
    }
}
