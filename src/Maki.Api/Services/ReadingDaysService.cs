using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// What was read on each day, series by series. Counts the reads the year grid counts
/// (<see cref="UserMetricsService"/>), in the zone and with the visibility of
/// <see cref="ActivityStatsService"/>, so a day's sums are those of its square and its bar.
/// </summary>
public class ReadingDaysService(MakiDbContext db, IUserSettingsStore userSettings, ICurrentUser currentUser)
{
    internal const int SeriesPerDay = 8;

    private sealed record Read(
        StatsEventType Type, int? SeriesId, string? SeriesKey, int? KavitaSeriesId, string Title, int Value, DateTime Timestamp)
    {
        // The key first: it is what a series keeps when it is deleted and added again.
        public string Group => SeriesKey
            ?? (SeriesId is int id ? $"s{id}" : KavitaSeriesId is int kavita ? $"k{kavita}" : Title);
    }

    private sealed record Day(
        DateOnly Date, List<Read> Reads, int Volumes, int Seconds, int Pages, List<ReadingDaySeriesDto> Series)
    {
        public int Chapters => Series.Sum(s => s.Chapters);
    }

    /// <summary>Every day of the range with reading on it, oldest first.</summary>
    /// <param name="userId">Whose days. Callers must have resolved it through <see cref="UserViewResolver"/>.</param>
    /// <param name="utcOffsetMinutes">JS getTimezoneOffset() semantics, used only when the reader has no stored time zone.</param>
    public async Task<IReadOnlyList<ReadingDayDto>> DaysAsync(
        int userId, DateOnly from, DateOnly to, int utcOffsetMinutes, CancellationToken ct)
    {
        var zone = await ZoneAsync(userId, utcOffsetMinutes, ct);
        return [.. (await LoadAsync(userId, from, to, zone, ct)).Select(d => new ReadingDayDto(
            d.Date, d.Chapters, d.Volumes, d.Seconds, d.Pages, [.. d.Series.Take(SeriesPerDay)], d.Series.Count))];
    }

    /// <inheritdoc cref="DaysAsync"/>
    public async Task<ReadingDayDetailDto> DayAsync(int userId, DateOnly date, int utcOffsetMinutes, CancellationToken ct)
    {
        var zone = await ZoneAsync(userId, utcOffsetMinutes, ct);
        var day = (await LoadAsync(userId, date, date, zone, ct)).SingleOrDefault() ?? new Day(date, [], 0, 0, 0, []);

        var hours = new int[24];
        foreach (var e in day.Reads.Where(e => e.Type == StatsEventType.ReadingTime))
        {
            // A sitting over midnight belongs to the day it ended on, so its middle can lie before it.
            var middle = Local(e.Timestamp.AddSeconds(-e.Value / 2.0), zone);
            hours[DateOnly.FromDateTime(middle) < date ? 0 : middle.Hour] += e.Value;
        }

        return new ReadingDayDetailDto(
            date, day.Chapters, day.Volumes, day.Seconds, day.Pages, hours, day.Series, await NotesAsync(userId, date, zone, ct));
    }

    private async Task<TimeZoneInfo> ZoneAsync(int userId, int utcOffsetMinutes, CancellationToken ct) =>
        await UserTimeZone.TryResolveAsync(userSettings, userId, ct) ?? StatsInsightsService.FixedOffset(utcOffsetMinutes);

    private static DateTime Local(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

    private static (DateTime Start, DateTime End) Window(DateOnly from, DateOnly to, TimeZoneInfo zone) =>
        (StatsInsightsService.ToUtc(from.ToDateTime(TimeOnly.MinValue), zone),
            StatsInsightsService.ToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone));

    private async Task<List<Day>> LoadAsync(
        int userId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var (utcStart, utcEnd) = Window(from, to, zone);

        // Filters off and the reader written out: an admin may be looking at somebody else.
        var reads = await db.VisibleStatsEvents().AsNoTracking().IgnoreQueryFilters()
            .Where(e => e.UserId == userId && e.Value > 0 && e.Timestamp >= utcStart && e.Timestamp < utcEnd &&
                        (e.Type == StatsEventType.ChaptersRead ||
                         e.Type == StatsEventType.VolumesRead ||
                         e.Type == StatsEventType.ReadingTime))
            .Select(e => new Read(
                e.Type, e.SeriesId, e.SeriesKey, e.KavitaSeriesId, e.SeriesTitle, e.Value, e.Timestamp))
            .ToListAsync(ct);
        if (reads.Count == 0)
        {
            return [];
        }

        // Filters on: a series in a folder the caller cannot see keeps its title and loses the rest.
        var seriesIds = reads.Select(e => e.SeriesId).OfType<int>().Distinct().ToList();
        var covers = await db.Series.AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, s => SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh), ct);
        var pages = await PagesAsync(userId, utcStart, utcEnd, zone, ct);

        ReadingDaySeriesDto Series(IEnumerable<Read> group)
        {
            var ordered = group.OrderBy(e => e.Timestamp).ToList();
            var named = ordered.LastOrDefault(e => e.SeriesId is int id && covers.ContainsKey(id)) ?? ordered[^1];
            var seriesId = named.SeriesId is int open && covers.ContainsKey(open) ? named.SeriesId : null;
            return new ReadingDaySeriesDto(
                seriesId,
                named.Title,
                seriesId is int id ? covers[id] : null,
                ordered.Where(e => e.Type != StatsEventType.ReadingTime).Sum(e => e.Value),
                ordered.Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value));
        }

        return [.. reads
            .GroupBy(e => DateOnly.FromDateTime(Local(e.Timestamp, zone)))
            .OrderBy(g => g.Key)
            .Select(g => new Day(
                g.Key,
                [.. g],
                g.Where(e => e.Type == StatsEventType.VolumesRead).Sum(e => e.Value),
                g.Where(e => e.Type == StatsEventType.ReadingTime).Sum(e => e.Value),
                pages.GetValueOrDefault(g.Key),
                [.. g.GroupBy(e => e.Group)
                    .Select(Series)
                    .OrderByDescending(s => s.Chapters).ThenByDescending(s => s.Seconds)
                    .ThenBy(s => s.Title, StringComparer.Ordinal)]))];
    }

    /// <summary>Pages per local day, on the rule of <see cref="ActivityStatsService"/>'s total.</summary>
    private async Task<Dictionary<DateOnly, int>> PagesAsync(
        int userId, DateTime utcStart, DateTime utcEnd, TimeZoneInfo zone, CancellationToken ct)
    {
        var rows = await db.ChapterProgress.AsNoTracking().IgnoreQueryFilters()
            .Where(p => p.UserId == userId && !p.Watched && p.PageCount > 0 &&
                        p.UnreadAt == null && p.ReadSeconds > 0 && p.UpdatedAt >= utcStart && p.UpdatedAt < utcEnd)
            .Select(p => new { p.SeriesId, p.Completed, p.PageCount, p.PageIndex, p.UpdatedAt })
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(p => p.SeriesId).Distinct().ToList();
        var visible = (await db.Series.AsNoTracking()
                .Where(s => ids.Contains(s.Id) && s.Incognito != IncognitoMode.Full)
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();
        return rows
            .Where(p => visible.Contains(p.SeriesId))
            .GroupBy(p => DateOnly.FromDateTime(Local(p.UpdatedAt, zone)))
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Completed ? p.PageCount : Math.Min(p.PageIndex + 1, p.PageCount)));
    }

    /// <summary>The caller's own notes, and only on their own day: nobody reads another reader's notes here.</summary>
    private async Task<IReadOnlyList<ReadingDayNoteDto>> NotesAsync(
        int userId, DateOnly date, TimeZoneInfo zone, CancellationToken ct)
    {
        if (userId != currentUser.UserId)
        {
            return [];
        }

        var (utcStart, utcEnd) = Window(date, date, zone);
        return await (
                from n in db.ChapterNotes.AsNoTracking()
                join s in db.Series on n.SeriesId equals s.Id
                join c in db.Chapters on n.ChapterId equals c.Id
                where n.AuthorId == userId && n.DeletedAt == null && s.Incognito != IncognitoMode.Full &&
                      n.CreatedAt >= utcStart && n.CreatedAt < utcEnd
                orderby n.CreatedAt, n.Id
                select new ReadingDayNoteDto(
                    n.Id, s.Id, s.Title, c.Id, c.Number, c.Volume, c.Title, n.PageIndex, n.Body, n.CreatedAt))
            .ToListAsync(ct);
    }
}
