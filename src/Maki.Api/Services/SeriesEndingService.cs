using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>From the first page to the last of one reading of a series.</summary>
public sealed record SeriesReadSpan(DateTime StartedAt, DateTime FinishedAt);

/// <summary>The reading going on now: the chapters on disk, and those finished since it began.</summary>
public sealed record SeriesRereadDto(DateTime StartedAt, int Read, int Total);

/// <summary>
/// A series the caller has finished, or is reading again. Each figure is null unless Maki saw the whole of
/// it: chapters read elsewhere, in incognito or marked by hand carry no time and no true date.
/// </summary>
/// <param name="State"><see cref="Finished"/> or <see cref="Again"/>.</param>
/// <param name="Last">The latest reading that reached the end. Null while reading again.</param>
/// <param name="Seconds">Time spent reading in <paramref name="Last"/>.</param>
/// <param name="Sittings">The sittings <paramref name="Seconds"/> is made of.</param>
/// <param name="First">The first reading, once a later one has begun.</param>
public sealed record SeriesEndingDto(
    string State,
    SeriesReadSpan? Last,
    int? Seconds,
    int? Sittings,
    SeriesReadSpan? First,
    SeriesRereadDto? Reread)
{
    public const string Finished = "finished";
    public const string Again = "again";
}

/// <summary>
/// What the series page says once a series is over for its reader. Whether it is over is
/// <see cref="SeriesCompletion.EndedAsync"/>; this adds when it was read and how long that took.
/// </summary>
public class SeriesEndingService(MakiDbContext db)
{
    public async Task<SeriesEndingDto?> ForAsync(
        int userId, Series series, Func<Task<bool>> expectsMore, bool unmonitorSpecials, CancellationToken ct)
    {
        // With its last chapters marked by hand, deleted or archived there is nothing left to read again, so
        // the page says how the series stands. An undo or a restored file brings the reading back.
        if (await RereadPass.StartAsync(db, series.Id, ct) is { } start &&
            await new ContinueReadingService(db).NextForAsync(series.Id, ct, followPass: true) is { } next)
        {
            return await AgainAsync(userId, series, start, next, ct);
        }

        if (!await SeriesCompletion.EndedAsync(db, userId, series, expectsMore, unmonitorSpecials, ct))
        {
            return null;
        }

        var rows = await RowsAsync(userId, series, ct);
        if (!Seen(rows))
        {
            return new SeriesEndingDto(SeriesEndingDto.Finished, null, null, null, null, null);
        }

        var (finishes, time) = await EventsAsync(userId, series.Id, ct);
        var completed = rows.Select(r => r.CompletedAt!.Value).ToList();
        var opened = rows.Min(r => r.StartedAt);
        var end = finishes.Count > 0 ? finishes[^1] : completed.Max();
        var before = finishes.Count > 1 ? finishes[^2] : (DateTime?)null;

        // Finishing a chapter again moves its date and not its start, so a second reading shows as every
        // finish being later than every start, whether or not the first one left an event.
        var again = before is not null && completed.Min() > before ||
                    rows.Count > 1 && completed.Min() > rows.Max(r => r.StartedAt);
        var from = again ? SittingStart(time, completed.Min(), before) : opened;
        var last = new SeriesReadSpan(from, end);
        var first = finishes.Count > 1 ? new SeriesReadSpan(opened, finishes[0]) : null;
        if (rows.Any(r => !r.BulkMarked && r.ReadSeconds <= 0))
        {
            return new SeriesEndingDto(SeriesEndingDto.Finished, last, null, null, first, null);
        }

        var within = time.Where(e => e.At > from && e.At <= end + ReadingSessionService.Gap).ToList();
        var seconds = again || completed.Max() > end ? within.Sum(e => e.Seconds) : rows.Sum(r => r.ReadSeconds);
        var sittings = Sittings(within);
        return new SeriesEndingDto(
            SeriesEndingDto.Finished, last, seconds > 0 ? seconds : null, sittings > 0 ? sittings : null, first, null);
    }

    private async Task<SeriesEndingDto> AgainAsync(
        int userId, Series series, DateTime start, NextChapter next, CancellationToken ct)
    {
        var chapters = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == series.Id && (c.ChapterFileId != null || c.FileRemovedAt != null))
            .Select(c => new
            {
                c.Id, c.Number, c.Volume,
                Read = db.ChapterProgress.Any(p =>
                    p.UserId == userId && p.ChapterId == c.Id && p.Completed && p.CompletedAt > start),
            })
            .ToListAsync(ct);

        // A chapter on disk in two languages is one to read, so both figures count it once.
        int Count(Func<int, bool, bool> of) => chapters.Where(c => of(c.Id, c.Read))
            .Select(c => ContinueReadingService.SlotOf(c.Number, c.Volume, next.ByVolume) is { } slot ? (slot.Number, slot.Volume, 0) : (0m, null, c.Id))
            .Distinct().Count();
        var read = Count((_, read) => read);
        var left = Count((id, _) => next.UnreadChapterIds.Contains(id));

        var rows = await RowsAsync(userId, series, ct);
        var (finishes, _) = await EventsAsync(userId, series.Id, ct);
        var first = finishes.Count > 0 && finishes[0] <= start && Seen(rows)
            ? new SeriesReadSpan(rows.Min(r => r.StartedAt), finishes[0])
            : null;
        return new SeriesEndingDto(
            SeriesEndingDto.Again, null, null, null, first, new SeriesRereadDto(start, read, read + left));
    }

    private sealed record Row(
        DateTime StartedAt, DateTime? CompletedAt, bool Watched, bool External, bool BulkMarked, int PageCount, int ReadSeconds);

    /// <summary>The finished chapters the reader had on disk. None for a series read in full incognito.</summary>
    private Task<List<Row>> RowsAsync(int userId, Series series, CancellationToken ct) =>
        series.Incognito == IncognitoMode.Full
            ? Task.FromResult(new List<Row>())
            : db.ChapterProgress.AsNoTracking()
                .Where(p => p.UserId == userId && p.SeriesId == series.Id && p.Completed &&
                            db.Chapters.Any(c => c.Id == p.ChapterId && (c.ChapterFileId != null || c.FileRemovedAt != null)))
                .Select(p => new Row(p.StartedAt, p.CompletedAt, p.Watched, p.External, p.BulkMarked, p.PageCount, p.ReadSeconds))
                .ToListAsync(ct);

    /// <summary>
    /// Whether every one of them was read in Maki. A chapter ticked off in bulk counts when it shares its
    /// moment with one that was read: they are the same pages.
    /// </summary>
    private static bool Seen(List<Row> rows)
    {
        var read = rows.Where(r => !r.BulkMarked).Select(r => r.CompletedAt).ToHashSet();
        return rows.Count > 0 && rows.All(r => !r.Watched && !r.External && r.PageCount > 0 && r.CompletedAt is not null &&
                                               (!r.BulkMarked || read.Contains(r.CompletedAt)));
    }

    private async Task<(List<DateTime> Finishes, List<(DateTime At, int Seconds)> Time)> EventsAsync(
        int userId, int seriesId, CancellationToken ct)
    {
        var events = await db.VisibleStatsEvents().AsNoTracking()
            .Where(e => e.UserId == userId && e.SeriesId == seriesId &&
                        (e.Type == StatsEventType.SeriesFinished || (e.Type == StatsEventType.ReadingTime && e.Value > 0)))
            .OrderBy(e => e.Timestamp)
            .Select(e => new { e.Type, e.Timestamp, e.Value })
            .ToListAsync(ct);
        return (
            [.. events.Where(e => e.Type == StatsEventType.SeriesFinished).Select(e => e.Timestamp)],
            [.. events.Where(e => e.Type == StatsEventType.ReadingTime).Select(e => (e.Timestamp, e.Value))]);
    }

    /// <summary>When the sitting that finished a chapter at <paramref name="at"/> began, no earlier than <paramref name="after"/>.</summary>
    private static DateTime SittingStart(List<(DateTime At, int Seconds)> time, DateTime at, DateTime? after)
    {
        var start = at;
        foreach (var (stamp, seconds) in time.Where(e => e.At <= at && (after is null || e.At > after)).Reverse())
        {
            if (stamp + ReadingSessionService.Gap < start)
            {
                break;
            }

            var began = stamp.AddSeconds(-seconds);
            start = began < start ? began : start;
        }

        return start < after ? after.Value : start;
    }

    private static int Sittings(List<(DateTime At, int Seconds)> time)
    {
        var count = 0;
        DateTime? end = null;
        foreach (var (at, seconds) in time)
        {
            if (end is null || at.AddSeconds(-seconds) > end + ReadingSessionService.Gap)
            {
                count++;
            }

            end = end > at ? end : at;
        }

        return count;
    }
}
