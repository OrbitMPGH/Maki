using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Progress;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

// Recomputes one user's UserMetrics from StatsEvents; always filters explicitly by userId with global filters off.
public class UserMetricsService(MakiDbContext db, IUserSettingsStore userSettings, IMemoryCache cache, TimeProvider clock)
{
    public const int HeatmapDays = 371;
    private const int GraceDaysPerWeek = 1;
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(90);

    private static string CacheKey(int userId) => $"metrics:{userId}:{StatsEventService.VisibilityVersion}";
    public void Invalidate(int userId) => cache.Remove(CacheKey(userId));

    public async Task<UserMetrics> GetAsync(int userId, CancellationToken ct = default)
    {
        var key = CacheKey(userId);
        if (cache.TryGetValue<UserMetrics>(key, out var cached) && cached is not null) return cached;

        var (metrics, hasZone) = await ComputeAsync(userId, ct);
        // Never cache a zone-less snapshot; the browser seeds the timezone separately.
        if (hasZone) cache.Set(key, metrics, CacheFor);
        return metrics;
    }

    public Task<TimeZoneInfo> TimeZoneForAsync(int userId, CancellationToken ct = default) =>
        UserTimeZone.ResolveAsync(userSettings, userId, ct);

    private async Task<(UserMetrics Metrics, bool HasZone)> ComputeAsync(int userId, CancellationToken ct)
    {
        var stored = await UserTimeZone.TryResolveAsync(userSettings, userId, ct);
        var tz = stored ?? TimeZoneInfo.Utc;

        var totals = await db.VisibleStatsEvents().IgnoreQueryFilters()
            .Where(e => e.UserId == userId).GroupBy(e => e.Type)
            .Select(g => new { Type = g.Key, Sum = g.Sum(x => (long)x.Value), Count = (long)g.Count() })
            .ToListAsync(ct);

        long Sum(StatsEventType type) => totals.FirstOrDefault(t => t.Type == type)?.Sum ?? 0;
        long Count(StatsEventType type) => totals.FirstOrDefault(t => t.Type == type)?.Count ?? 0;

        var events = await db.VisibleStatsEvents().IgnoreQueryFilters()
            .Where(e => e.UserId == userId &&
                        (e.Type == StatsEventType.ChaptersRead || e.Type == StatsEventType.VolumesRead || e.Type == StatsEventType.ReadingTime))
            .OrderBy(e => e.Timestamp)
            .Select(e => new ReadEvent(e.Type, e.Timestamp, e.Value, e.SeriesId))
            .ToListAsync(ct);

        var days = BucketDays(events, tz);
        var (current, longest) = Streaks(days.Select(d => d.Date).ToList(), Today(tz));
        var seriesRead = events.Where(e => e.SeriesId != null).Select(e => e.SeriesId!.Value).ToHashSet();
        var (genres, types) = await BreadthAsync(seriesRead, ct);

        var metrics = new UserMetrics
        {
            ChaptersRead = Sum(StatsEventType.ChaptersRead),
            VolumesRead = Sum(StatsEventType.VolumesRead),
            ReadingSeconds = Sum(StatsEventType.ReadingTime),
            SeriesFinished = Count(StatsEventType.SeriesFinished),
            DaysRead = days.Count,
            CurrentStreak = current,
            LongestStreak = longest,
            Days = [.. days.OrderByDescending(d => d.Date).Take(HeatmapDays)],
            DistinctGenres = genres,
            TypesRead = types,
            BestDaySeconds = days.Count == 0 ? 0 : days.Max(d => d.Seconds),
            BestWeekendSeconds = BestWeekend(days),
            LongestSeriesFinished = await LongestFinishedAsync(userId, ct),
            SeriesFullyRead = await FullyReadAsync(userId, ct),
            ReadAfterMidnight = stored is not null && events.Any(e => HourIn(e.Timestamp, tz, 1, 4)),
            ReadAtDawn = stored is not null && events.Any(e => HourIn(e.Timestamp, tz, 5, 7)),
            ResumedAbandonedSeries = ResumedAfterGap(events),
            ReadOnNewYearsDay = stored is not null && days.Any(d => d.Date is { Month: 1, Day: 1 }),
            LibrarySeries = await db.Series.IgnoreQueryFilters().LongCountAsync(ct),
            ChaptersDownloaded = await db.VisibleStatsEvents().IgnoreQueryFilters()
                .Where(e => e.UserId == null && e.Type == StatsEventType.ChapterDownloaded)
                .SumAsync(e => (long)e.Value, ct),
        };
        return (metrics, stored is not null);
    }

    private record ReadEvent(StatsEventType Type, DateTime Timestamp, int Value, int? SeriesId);

    public async Task<long> GoalProgressAsync(
        int userId, GoalPeriod period, GoalMetric metric, CancellationToken ct = default,
        UserMetrics? snapshot = null, TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? await TimeZoneForAsync(userId, ct);
        var from = PeriodStart(Today(tz), period);
        if (metric == GoalMetric.SeriesFinished)
        {
            var fromUtc = StatsInsightsService.ToUtc(from.ToDateTime(TimeOnly.MinValue), tz);
            return await db.VisibleStatsEvents().IgnoreQueryFilters()
                .Where(e => e.UserId == userId && e.Type == StatsEventType.SeriesFinished && e.Timestamp >= fromUtc)
                .LongCountAsync(ct);
        }

        snapshot ??= await GetAsync(userId, ct);
        var days = snapshot.Days.Where(d => d.Date >= from);
        return metric == GoalMetric.Chapters ? days.Sum(d => (long)d.Chapters) : days.Sum(d => (long)d.Seconds) / 60;
    }

    internal static DateOnly PeriodStart(DateOnly today, GoalPeriod period) => period switch
    {
        GoalPeriod.Day => today,
        GoalPeriod.Week => today.AddDays(-(((int)today.DayOfWeek + 6) % 7)),
        GoalPeriod.Month => new DateOnly(today.Year, today.Month, 1),
        GoalPeriod.Year => new DateOnly(today.Year, 1, 1),
        _ => today,
    };

    private DateOnly Today(TimeZoneInfo tz) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, tz));

    private static DateOnly LocalDate(DateTime utc, TimeZoneInfo tz) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz));

    private static bool HourIn(DateTime utc, TimeZoneInfo tz, int fromInclusive, int toExclusive)
    {
        var hour = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz).Hour;
        return hour >= fromInclusive && hour < toExclusive;
    }

    private static List<ReadingDay> BucketDays(List<ReadEvent> events, TimeZoneInfo tz)
    {
        var byDate = new Dictionary<DateOnly, (int Chapters, int Seconds)>();
        foreach (var e in events.Where(e => e.Value > 0))
        {
            var date = LocalDate(e.Timestamp, tz);
            byDate.TryGetValue(date, out var bucket);
            if (e.Type == StatsEventType.ReadingTime) bucket.Seconds += e.Value;
            else bucket.Chapters += e.Value;
            byDate[date] = bucket;
        }
        return [.. byDate.Select(kv => new ReadingDay(kv.Key, kv.Value.Chapters, kv.Value.Seconds)).OrderBy(d => d.Date)];
    }

    internal static (long Current, long Longest) Streaks(IReadOnlyList<DateOnly> dates, DateOnly today)
    {
        if (dates.Count == 0) return (0, 0);
        var ordered = dates.Distinct().OrderBy(d => d).ToList();
        long longest = 0, run = 0;
        List<DateOnly> graceUsed = [];

        for (var i = 0; i < ordered.Count; i++)
        {
            if (i == 0) run = 1;
            else
            {
                var gap = ordered[i].DayNumber - ordered[i - 1].DayNumber;
                if (gap == 1) run++;
                else if (gap == 2 && CanUseGrace(graceUsed, ordered[i])) { graceUsed.Add(ordered[i - 1].AddDays(1)); run += 2; }
                else { run = 1; graceUsed.Clear(); }
            }
            longest = Math.Max(longest, run);
        }

        var since = today.DayNumber - ordered[^1].DayNumber;
        var current = since <= 1 || (since == 2 && CanUseGrace(graceUsed, today)) ? run : 0;
        return (current, longest);
    }

    private static bool CanUseGrace(List<DateOnly> used, DateOnly at) =>
        used.Count(d => at.DayNumber - d.DayNumber < 7) < GraceDaysPerWeek;

    private static long BestWeekend(List<ReadingDay> days)
    {
        var seconds = days.ToDictionary(d => d.Date, d => (long)d.Seconds);
        long best = 0;
        foreach (var day in days.Where(d => d.Date.DayOfWeek == DayOfWeek.Saturday))
        {
            seconds.TryGetValue(day.Date.AddDays(1), out var sunday);
            best = Math.Max(best, day.Seconds + sunday);
        }
        return best;
    }

    private static bool ResumedAfterGap(List<ReadEvent> events)
    {
        var last = new Dictionary<int, DateTime>();
        foreach (var e in events)
        {
            if (e.SeriesId is not int id) continue;
            if (last.TryGetValue(id, out var previous) && e.Timestamp - previous >= AbandonedAfter) return true;
            last[id] = e.Timestamp;
        }
        return false;
    }

    private async Task<(long Genres, IReadOnlySet<string> Types)> BreadthAsync(HashSet<int> seriesIds, CancellationToken ct)
    {
        if (seriesIds.Count == 0) return (0, new HashSet<string>());
        var rows = await db.Series.IgnoreQueryFilters()
            .Where(s => seriesIds.Contains(s.Id)).Select(s => new { s.Genres, s.Type }).ToListAsync(ct);

        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            foreach (var genre in row.Genres.Where(g => !string.IsNullOrWhiteSpace(g))) genres.Add(genre.Trim());
            if (!string.IsNullOrWhiteSpace(row.Type)) types.Add(row.Type.Trim().ToLowerInvariant());
        }
        return (genres.Count, types);
    }

    private async Task<long> LongestFinishedAsync(int userId, CancellationToken ct)
    {
        var finished = await db.VisibleStatsEvents().IgnoreQueryFilters()
            .Where(e => e.UserId == userId && e.Type == StatsEventType.SeriesFinished && e.SeriesId != null)
            .Select(e => e.SeriesId!.Value).Distinct().ToListAsync(ct);
        if (finished.Count == 0) return 0;

        return await db.Chapters.IgnoreQueryFilters()
            .Where(c => finished.Contains(c.SeriesId)).GroupBy(c => c.SeriesId)
            .Select(g => (long)g.Count()).OrderByDescending(n => n).FirstOrDefaultAsync(ct);
    }

    private async Task<long> FullyReadAsync(int userId, CancellationToken ct)
    {
        var read = await ReadCounts.ReadFor(db, userId)
            .GroupBy(p => p.SeriesId).Select(g => new { SeriesId = g.Key, Count = g.Count() }).ToListAsync(ct);
        if (read.Count == 0) return 0;

        var candidates = read.Select(r => r.SeriesId).ToList();
        var downloaded = await db.Chapters.IgnoreQueryFilters()
            .Where(c => candidates.Contains(c.SeriesId) && (c.ChapterFileId != null || c.FileRemovedAt != null))
            .GroupBy(c => c.SeriesId).Select(g => new { SeriesId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Count, ct);
        var incognito = await db.Series.IgnoreQueryFilters()
            .Where(s => candidates.Contains(s.Id) && s.Incognito == IncognitoMode.Full)
            .Select(s => s.Id).ToListAsync(ct);

        return read.Count(r => !incognito.Contains(r.SeriesId) && downloaded.TryGetValue(r.SeriesId, out var total) && total > 0 && r.Count >= total);
    }
}
