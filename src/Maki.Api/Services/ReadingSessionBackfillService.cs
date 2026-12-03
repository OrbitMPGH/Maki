using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// One-time seed of <see cref="ReadingSession"/> rows from the <see cref="StatsEventType.ReadingTime"/>
/// events that predate the table. Each event covers <c>(Timestamp - Value, Timestamp]</c> and is
/// stitched with the same gap rule as live reports (<see cref="ReadingSessionService.Stitch"/>).
/// Chapter completions are not reconstructed, so backfilled sittings carry zero. Each sitting
/// belongs to one series, like a live one, so Full incognito hides it the same way.
/// Sittings stitched before they carried a series are then given one from the reading events
/// inside them (<see cref="AttributeLegacyAsync"/>).
/// Runs at startup before Kestrel and Quartz, gated by AppConfig markers, so it can never
/// overlap live stitching.
/// </summary>
public class ReadingSessionBackfillService(MakiDbContext db, ILogger<ReadingSessionBackfillService> logger)
{
    public const string MarkerKey = "stats.sessionsBackfillDone";
    public const string AttributionMarkerKey = "stats.sessionsSeriesAttributed";

    /// <summary>A flush lands with the report that ends a sitting, so allow it to trail the end a little.</summary>
    private static readonly TimeSpan EventSlack = TimeSpan.FromMinutes(1);

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        if (!await db.AppConfig.AnyAsync(c => c.Key == MarkerKey, ct))
        {
            await SeedAsync(ct);
        }

        if (!await db.AppConfig.AnyAsync(c => c.Key == AttributionMarkerKey, ct))
        {
            await AttributeLegacyAsync(ct);
        }
    }

    private async Task SeedAsync(CancellationToken ct)
    {

        var userIds = await db.StatsEvents.IgnoreQueryFilters()
            .Where(e => e.Type == StatsEventType.ReadingTime && e.UserId != null)
            // A row for a user that no longer exists would fail the session's foreign key.
            .Where(e => db.Users.Any(u => u.Id == e.UserId))
            .Select(e => e.UserId!.Value)
            .Distinct()
            .ToListAsync(ct);

        var seeded = 0;
        foreach (var userId in userIds)
        {
            if (await db.ReadingSessions.IgnoreQueryFilters().AnyAsync(s => s.UserId == userId, ct))
            {
                continue;
            }

            var events = await db.StatsEvents.IgnoreQueryFilters().AsNoTracking()
                .Where(e => e.Type == StatsEventType.ReadingTime && e.UserId == userId && e.Value > 0)
                .OrderBy(e => e.Timestamp)
                .Select(e => new { e.Timestamp, e.Value, e.SeriesId, e.SeriesKey, e.HiddenAfterRemoval })
                .ToListAsync(ct);

            var sessions = new List<ReadingSession>();
            var latest = new Dictionary<(int?, string?, bool), ReadingSession>();
            foreach (var e in events)
            {
                var series = (e.SeriesId, e.SeriesId == null ? e.SeriesKey : null, e.HiddenAfterRemoval);
                var previous = latest.GetValueOrDefault(series);
                var landed = ReadingSessionService.Stitch(previous, userId, e.Value, false, e.Timestamp);
                if (landed is not null && !ReferenceEquals(landed, previous))
                {
                    landed.SeriesId = e.SeriesId;
                    landed.SeriesKey = e.SeriesKey;
                    landed.HiddenAfterRemoval = e.HiddenAfterRemoval;
                    sessions.Add(landed);
                    latest[series] = landed;
                }
            }

            db.ReadingSessions.AddRange(sessions);
            await db.SaveChangesAsync(ct);
            seeded += sessions.Count;
        }

        db.AppConfig.Add(new AppConfigEntry
        {
            Key = MarkerKey,
            Value = DateTime.UtcNow.ToString("O")
        });
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Reading session backfill complete: {Sessions} session(s) seeded for {Users} user(s)",
            seeded, userIds.Count);
    }

    /// <summary>
    /// Sittings recorded before v0.39 have no series and joined across series, so Full incognito
    /// could not hide them. Each takes the series of the reading events written during it: one
    /// series keeps the row, several split it by their share of the reading time, with chapters
    /// going where chapters were finished. A sitting with no event in it (under five minutes, closed
    /// without a final report) cannot be attributed and stays as it was: v0.38 recorded no sitting
    /// for a series that was Full incognito at the time, so it leaks nothing that was hidden then.
    /// </summary>
    private async Task AttributeLegacyAsync(CancellationToken ct)
    {
        var legacy = await db.ReadingSessions.IgnoreQueryFilters()
            .Where(s => s.SeriesId == null && s.SeriesKey == null && !s.HiddenAfterRemoval)
            .OrderBy(s => s.UserId).ThenBy(s => s.StartedAt)
            .ToListAsync(ct);

        var attributed = 0;
        foreach (var user in legacy.GroupBy(s => s.UserId))
        {
            var from = user.Min(s => s.StartedAt);
            var to = user.Max(s => s.EndedAt) + EventSlack;
            var events = await db.StatsEvents.IgnoreQueryFilters().AsNoTracking()
                .Where(e => e.UserId == user.Key && (e.SeriesId != null || e.SeriesKey != null) &&
                            (e.Type == StatsEventType.ReadingTime || e.Type == StatsEventType.ChaptersRead) &&
                            e.Timestamp >= from && e.Timestamp <= to)
                .OrderBy(e => e.Timestamp)
                .Select(e => new LegacyEvent(e.Timestamp, e.Type, e.Value, e.SeriesId, e.SeriesKey, e.HiddenAfterRemoval))
                .ToListAsync(ct);

            foreach (var session in user)
            {
                var inside = events
                    .Where(e => e.Timestamp >= session.StartedAt && e.Timestamp <= session.EndedAt + EventSlack)
                    .ToList();
                if (inside.Count == 0)
                {
                    continue;
                }

                attributed++;
                Split(session, inside);
            }
        }

        db.AppConfig.Add(new AppConfigEntry { Key = AttributionMarkerKey, Value = DateTime.UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Reading session attribution complete: {Attributed} of {Legacy} older session(s) given a series",
            attributed, legacy.Count);
    }

    private sealed record LegacyEvent(
        DateTime Timestamp, StatsEventType Type, int Value, int? SeriesId, string? SeriesKey, bool Hidden)
    {
        public (int?, string?, bool) Series => (SeriesId, SeriesId == null ? SeriesKey : null, Hidden);

        public int Seconds => Type == StatsEventType.ReadingTime ? Math.Max(0, Value) : 0;
    }

    private void Split(ReadingSession session, List<LegacyEvent> inside)
    {
        var groups = inside.GroupBy(e => e.Series).ToList();
        var time = groups.Select(g => g.Sum(e => e.Seconds)).ToList();
        var finished = groups
            .Select(g => g.Where(e => e.Type == StatsEventType.ChaptersRead).Sum(e => Math.Max(0, e.Value)))
            .ToList();
        var seconds = Shares(session.ActiveSeconds, time.Sum() > 0 ? time : finished);
        var chapters = Shares(session.ChaptersCompleted, finished.Sum() > 0 ? finished : time);
        var (from, to) = (session.StartedAt, session.EndedAt);

        for (var i = 0; i < groups.Count; i++)
        {
            var first = groups[i].First();
            var row = i == 0 ? session : new ReadingSession { UserId = session.UserId };
            if (groups.Count > 1)
            {
                var start = groups[i].Min(e => e.Timestamp.AddSeconds(-e.Seconds));
                var end = groups[i].Max(e => e.Timestamp);
                row.StartedAt = start < from ? from : start;
                row.EndedAt = end > to ? to : end < row.StartedAt ? row.StartedAt : end;
                row.ActiveSeconds = seconds[i];
                row.ChaptersCompleted = chapters[i];
            }

            row.SeriesId = first.SeriesId;
            row.SeriesKey = first.SeriesKey;
            row.HiddenAfterRemoval = first.Hidden;
            if (i > 0)
            {
                db.ReadingSessions.Add(row);
            }
        }
    }

    /// <summary>
    /// <paramref name="total"/> split by <paramref name="weights"/>, largest remainders first, so the
    /// parts add up. No weight at all puts everything on the first part, the earliest series read.
    /// </summary>
    internal static int[] Shares(int total, IReadOnlyList<int> weights)
    {
        var parts = new int[weights.Count];
        var sum = weights.Sum(w => (long)w);
        if (sum == 0)
        {
            parts[0] = total;
            return parts;
        }

        var exact = weights.Select(w => (double)total * w / sum).ToList();
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = (int)Math.Floor(exact[i]);
        }

        foreach (var i in Enumerable.Range(0, parts.Length).OrderByDescending(i => exact[i] - parts[i]).ThenBy(i => i)
                     .Take(total - parts.Sum()))
        {
            parts[i]++;
        }

        return parts;
    }
}
