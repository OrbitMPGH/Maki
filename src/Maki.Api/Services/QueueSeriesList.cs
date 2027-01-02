using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The active queue folded by series, in the order the workers claim it (<see cref="DownloadQueueService.ClaimNextAsync"/>):
/// a series stands by the first of its rows a worker could take now, or by the first that waits when none can be.
/// Reads through the caller's <see cref="MakiDbContext"/>, so a series they may not see is not in it.
/// </summary>
public sealed class QueueSeriesList(
    DownloadQueueService queue,
    DownloadPauseService pauses,
    DownloadQueueEta eta,
    QueueSeriesOrder order,
    TimeProvider time,
    DownloadDiskHold? diskHold = null)
{
    /// <summary>Series in one answer, unless all are asked for: a queue this long is searched, not read.</summary>
    public const int MaxSeries = 500;

    private const int MaxRanges = 4;

    /// <param name="LeadId">The row the series stands in the list by.</param>
    public sealed record Placed(int SeriesId, int LeadId, bool Running, bool Movable);

    private sealed record Row(
        int Id, int SeriesId, int RootFolderId, int? ChapterId, decimal? Number, string? ChapterTitle, string? ReleaseTitle,
        string Source, QueueStatus Status, AcquisitionProtocol Protocol, QueuePriority Priority, int SortOrder,
        DateTime QueuedAt, DateTime? NextAttempt, string? VolumeJson);

    private sealed record Group(int SeriesId, List<Row> Waiting, List<Row> Stopped, Row Lead, bool Running, bool Movable);

    /// <param name="everything">Past <see cref="MaxSeries"/> too, for the search.</param>
    public async Task<QueueSeriesPageDto> BuildAsync(MakiDbContext db, CancellationToken ct, bool everything = false)
    {
        var state = await StateAsync(ct);
        var running = await QueueController.Rows(db.DownloadQueue
                .Where(q => q.Status == QueueStatus.FetchingPages || q.Status == QueueStatus.Downloading ||
                            q.Status == QueueStatus.Validating || q.Status == QueueStatus.Packaging ||
                            q.Status == QueueStatus.Importing)
                .OrderBy(q => q.StartedAt == null)
                .ThenBy(q => q.StartedAt)
                .ThenBy(q => q.Id))
            .ToListAsync(ct);
        var all = await GroupsAsync(db, state, running.Select(r => r.Item.SeriesId).ToHashSet(), ct);
        var groups = everything ? all : all.Take(MaxSeries).ToList();

        var ids = groups.Select(g => g.SeriesId).ToList();
        var titles = await db.Series.AsNoTracking()
            .Where(s => EF.Parameter(ids).Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, ct);
        var covered = await CoveredNumbersAsync(db, all.SelectMany(g => g.Waiting.Concat(g.Stopped)), ct);
        var estimate = await eta.EstimateAsync(db, ct);
        var seconds = estimate.Series.ToDictionary(s => s.SeriesId, s => s.Seconds);
        var next = await order.NextSeriesAsync(ct);

        var series = groups.Where(g => titles.ContainsKey(g.SeriesId)).Select(g =>
        {
            var shown = g.Waiting.Count > 0 ? g.Waiting : g.Stopped;
            var chapters = ChaptersOf(shown, covered);
            var releases = shown.Where(r => r.ChapterId is null && Volume(r).Count == 0).ToList();
            var ranges = Ranges(chapters.Values);
            var volumes = VolumesOf(shown);
            var hold = Hold(g.Waiting, state);
            var s = titles[g.SeriesId];
            return new QueueSeriesDto(
                s.Id, s.Title, SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh),
                ranges.Take(MaxRanges).ToList(), Math.Max(0, ranges.Count - MaxRanges),
                chapters.Count,
                chapters.Count == 1 ? shown.Find(r => r.ChapterId is not null && r.Number is null)?.ChapterTitle : null,
                releases.Count,
                chapters.Count == 0 && releases.Count == 1 ? releases[0].ReleaseTitle : null,
                volumes,
                volumes.Count > 0 ? chapters.Count : 0,
                shown.GroupBy(r => r.Source)
                    .Select(x => new QueueSeriesSourceDto(x.Key, x.Count()))
                    .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal)
                    .ToList(),
                // What runs may still finish, but what waits has no end to name.
                g.Waiting.Count > 0 && hold is null ? seconds.GetValueOrDefault(g.SeriesId) : null,
                hold,
                state.Pause.PausedSeries.ContainsKey(g.SeriesId),
                Wait(g.Waiting, state),
                next == g.SeriesId,
                g.Running,
                g.Movable,
                g.Waiting.Count,
                g.Waiting.Concat(g.Stopped).Count(r => r.Protocol == AcquisitionProtocol.Scraper),
                g.Stopped.Count(r => r.Status == QueueStatus.Failed),
                g.Stopped.Count(r => r.Status == QueueStatus.AwaitingImport));
        }).ToList();

        var waiting = all.Sum(g => ChaptersOf(g.Waiting, covered).Count + g.Waiting.Count(r => r.ChapterId is null && Volume(r).Count == 0));
        return new QueueSeriesPageDto(
            running.Where(r => r.Series is not null)
                .Select(r => QueueItemDto.FromEntity(r.Item, r.Chapter, r.Series!, r.SourceName))
                .ToList(),
            series, all.Count, waiting, estimate.QueueSeconds);
    }

    /// <summary>
    /// The next series above or below this one in the caller's list that it can trade places with: both have rows
    /// Maki starts itself, and both are on the same side of what is downloading. One that waits for the download
    /// client is passed over.
    /// </summary>
    public async Task<(Placed Moved, Placed Neighbour)?> NeighbourAsync(MakiDbContext db, int seriesId, bool up, CancellationToken ct)
    {
        var running = await db.DownloadQueue
            .Where(q => q.Status == QueueStatus.FetchingPages || q.Status == QueueStatus.Downloading ||
                        q.Status == QueueStatus.Validating || q.Status == QueueStatus.Packaging ||
                        q.Status == QueueStatus.Importing)
            .Select(q => q.SeriesId)
            .Distinct()
            .ToListAsync(ct);
        var placed = (await GroupsAsync(db, await StateAsync(ct), [.. running], ct))
            .Select(g => new Placed(g.SeriesId, g.Lead.Id, g.Running, g.Movable))
            .ToList();
        var at = placed.FindIndex(p => p.SeriesId == seriesId);
        var step = up ? -1 : 1;
        var other = at + step;
        while (at >= 0 && other >= 0 && other < placed.Count && !placed[other].Movable)
        {
            other += step;
        }

        return at >= 0 && other >= 0 && other < placed.Count && placed[at].Movable && placed[at].Running == placed[other].Running
            ? (placed[at], placed[other])
            : null;
    }

    private sealed record State(
        DownloadPauseState Pause, IReadOnlySet<int> HeldRoots, Func<string, DateTime?> CooldownUntil, DateTime Now);

    private async Task<State> StateAsync(CancellationToken ct) => new(
        await pauses.ActiveAsync(ct), (diskHold?.HeldRootIds ?? []).ToHashSet(), queue.CooldownUntil, time.GetUtcNow().UtcDateTime);

    private static async Task<List<Group>> GroupsAsync(MakiDbContext db, State state, HashSet<int> running, CancellationToken ct)
    {
        var rows = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.Status == QueueStatus.Queued || q.Status == QueueStatus.Resolving ||
                        q.Status == QueueStatus.RateLimited || q.Status == QueueStatus.Waiting ||
                        q.Status == QueueStatus.Failed || q.Status == QueueStatus.AwaitingImport)
            .Select(q => new Row(
                q.Id, q.SeriesId, q.Series!.RootFolderId, q.ChapterId,
                q.Chapter == null || q.Chapter.IsOneShot ? null : q.Chapter.Number,
                q.Chapter != null && (q.Chapter.Number == null || q.Chapter.IsOneShot) ? q.Chapter.Title : null,
                q.Title,
                q.SourceMapping != null
                    ? q.SourceMapping.SourceName
                    : q.Protocol == AcquisitionProtocol.Torrent
                        ? DownloadQueueService.TorrentSourceName
                        : DownloadQueueService.UnknownSourceName,
                q.Status, q.Protocol, q.Priority, q.SortOrder, q.QueuedAt, q.NextAttempt,
                q.Protocol == AcquisitionProtocol.Direct ? q.ReleaseInfoJson : null))
            .ToListAsync(ct);

        return rows
            .OrderBy(r => r.Priority).ThenBy(r => r.SortOrder).ThenBy(r => r.QueuedAt).ThenBy(r => r.Id)
            .Select((row, place) => (row, place))
            .GroupBy(r => r.row.SeriesId)
            .Select(g =>
            {
                var waiting = g.Where(r => QueueStages.Waiting.Contains(r.row.Status)).ToList();
                var movable = waiting.Where(r => r.row.Protocol != AcquisitionProtocol.Torrent).ToList();
                var lead = movable.Where(r => Claimable(r.row, state)).Concat(movable).Concat(waiting).Concat(g).First();
                return (
                    Group: new Group(
                        g.Key, waiting.Select(r => r.row).ToList(),
                        g.Where(r => !QueueStages.Waiting.Contains(r.row.Status)).Select(r => r.row).ToList(),
                        lead.row, waiting.Count > 0 && running.Contains(g.Key), movable.Count > 0),
                    lead.place);
            })
            .OrderBy(g => g.Group.Running ? 0 : g.Group.Waiting.Count > 0 ? 1 : 2)
            // An import only the user can settle before what failed.
            .ThenBy(g => g.Group.Waiting.Count == 0 && g.Group.Stopped.All(r => r.Status == QueueStatus.Failed))
            .ThenBy(g => g.place)
            .Select(g => g.Group)
            .ToList();
    }

    /// <summary>Whether a worker may take the row now, a pause on every download left out of it.</summary>
    private static bool Claimable(Row row, State state) =>
        row.Status != QueueStatus.Resolving && row.Protocol != AcquisitionProtocol.Torrent &&
        HoldOf(row, state with { Pause = state.Pause with { All = null } }) is null && WaitOf(row, state) is null;

    private static string? HoldOf(Row row, State state) =>
        row.Protocol == AcquisitionProtocol.Torrent ? null
        : state.Pause.All is not null ? "all"
        : state.Pause.PausedSeries.ContainsKey(row.SeriesId) ? "series"
        : state.HeldRoots.Contains(row.RootFolderId) ? "disk"
        : state.Pause.Sources.ContainsKey(row.Source) ? "source"
        : null;

    /// <summary>The hold on every waiting row, named by the first; null when one of them is free.</summary>
    private static string? Hold(List<Row> waiting, State state)
    {
        var holds = waiting.Select(r => HoldOf(r, state)).ToList();
        return holds.Contains(null) ? null : holds.FirstOrDefault();
    }

    private static QueueSeriesWaitDto? WaitOf(Row row, State state)
    {
        if (row.Protocol == AcquisitionProtocol.Torrent)
        {
            return new QueueSeriesWaitDto("client", row.Source, null);
        }

        if (row.Status == QueueStatus.Resolving)
        {
            return new QueueSeriesWaitDto("resolving", row.Source, null);
        }

        var later = row.NextAttempt is { } at && at > state.Now ? row.NextAttempt : null;
        if (row.Status == QueueStatus.Waiting && later is not null)
        {
            return new QueueSeriesWaitDto("earlyAccess", row.Source, later);
        }

        var cooling = state.CooldownUntil(row.Source);
        return later is null && cooling is null
            ? null
            : new QueueSeriesWaitDto("rateLimited", row.Source, later > cooling || cooling is null ? later : cooling);
    }

    /// <summary>Why nothing of it can start, said by the row that can first; null when one can, or a hold says it.</summary>
    private static QueueSeriesWaitDto? Wait(List<Row> waiting, State state)
    {
        if (waiting.Count == 0 || Hold(waiting, state) is not null)
        {
            return null;
        }

        var waits = waiting.Where(r => HoldOf(r, state) is null).Select(r => WaitOf(r, state)).ToList();
        return waits.Contains(null)
            ? null
            : waits.OfType<QueueSeriesWaitDto>().OrderBy(w => w.Kind == "resolving" ? 0 : w.Until is not null ? 1 : 2).ThenBy(w => w.Until).First();
    }

    private static IReadOnlyList<int> Volume(Row row) => DirectReleaseService.RequestedIn(row.VolumeJson);

    /// <summary>The volume numbers of rows that all stand for chapters, or nothing when one of them says otherwise.</summary>
    private static List<QueueRangeDto> VolumesOf(List<Row> rows)
    {
        var volumes = new List<QueueRangeDto>();
        foreach (var row in rows)
        {
            if (row.ChapterId is not null || Volume(row).Count == 0 ||
                TorrentUpgradeService.ParseRelease(row.VolumeJson)?.Span.Volumes is not { } span)
            {
                return [];
            }

            volumes.Add(new QueueRangeDto(span.Start, span.End));
        }

        var folded = new List<QueueRangeDto>();
        foreach (var volume in volumes.OrderBy(v => v.From))
        {
            if (folded.Count > 0 && volume.From <= Math.Floor(folded[^1].To) + 1)
            {
                folded[^1] = folded[^1] with { To = Math.Max(folded[^1].To, volume.To) };
            }
            else
            {
                folded.Add(volume);
            }
        }

        return folded;
    }

    private static async Task<Dictionary<int, decimal?>> CoveredNumbersAsync(MakiDbContext db, IEnumerable<Row> rows, CancellationToken ct)
    {
        var numbers = new Dictionary<int, decimal?>();
        foreach (var chunk in rows.Where(r => r.VolumeJson is not null).SelectMany(Volume).Distinct().Chunk(500))
        {
            foreach (var chapter in await db.Chapters.AsNoTracking()
                         .Where(c => chunk.Contains(c.Id))
                         .Select(c => new { c.Id, Number = c.IsOneShot ? null : c.Number })
                         .ToListAsync(ct))
            {
                numbers[chapter.Id] = chapter.Number;
            }
        }

        return numbers;
    }

    /// <summary>The chapters the rows stand for, with their numbers.</summary>
    private static Dictionary<int, decimal?> ChaptersOf(List<Row> rows, Dictionary<int, decimal?> covered)
    {
        var chapters = new Dictionary<int, decimal?>();
        foreach (var row in rows)
        {
            if (row.ChapterId is { } id)
            {
                chapters[id] = row.Number;
                continue;
            }

            foreach (var chapter in Volume(row).Where(covered.ContainsKey))
            {
                chapters[chapter] = covered[chapter];
            }
        }

        return chapters;
    }

    /// <summary>
    /// Folds chapter numbers into ranges. The next whole number continues one, and so do a decimal after the
    /// last and the first part of a chapter released in parts: 1, 2, 2.5, 3 and 1.1, 1.2, 2.1 are one range each, while
    /// 4, 6 and 7.5 are three.
    /// </summary>
    public static List<QueueRangeDto> Ranges(IEnumerable<decimal?> numbers)
    {
        var ranges = new List<QueueRangeDto>();
        foreach (var number in numbers.OfType<decimal>().Distinct().Order())
        {
            var last = ranges.Count > 0 ? Math.Floor(ranges[^1].To) : (decimal?)null;
            if (number == last + 1 || number == last + 1.1m || Math.Floor(number) == last)
            {
                ranges[^1] = ranges[^1] with { To = number };
            }
            else
            {
                ranges.Add(new QueueRangeDto(number, number));
            }
        }

        return ranges;
    }
}
