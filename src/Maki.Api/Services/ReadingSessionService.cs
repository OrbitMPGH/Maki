namespace Maki.Api.Services;

public class ReadingSessionService(MakiDbContext db) {
    internal static readonly TimeSpan Gap = TimeSpan.FromMinutes(GapMinutes);
    internal const int GapMinutes = 10;
    public async Task RecordAsync(int userId, Series series, int seconds, bool completedChapter, DateTime nowUtc, CancellationToken ct) {
        if (await StageAsync(userId, series, seconds, completedChapter, nowUtc, ct)) await db.SaveChangesAsync(ct);
    }

    public async Task<bool> StageAsync(int userId, Series series, int seconds, bool completedChapter, DateTime nowUtc, CancellationToken ct) {
        if (seconds <= 0 && !completedChapter) return false;
        // Explicit user and no filters: the ambient scope is not always the reader's own. A report
        // dated by the client can be older than the latest sitting, so the candidate is the latest
        // one that started early enough to neighbour it; for a live report that is simply the latest.
        var latestStart = nowUtc + Gap;
        var latest = await db.ReadingSessions.IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.SeriesId == series.Id && s.StartedAt <= latestStart)
            .OrderByDescending(s => s.EndedAt)
            .FirstOrDefaultAsync(ct);
        var landed = Stitch(latest, userId, seconds, completedChapter, nowUtc);
        if (landed is null) return false;
        if (!ReferenceEquals(landed, latest)) {
            landed.SeriesId = series.Id;
            landed.SeriesKey = SeriesIdentity.For(series);
            db.ReadingSessions.Add(landed);
        }
        return true;
    }

    internal static IEnumerable<ReadingSession> Combine(IEnumerable<ReadingSession> ordered) {
        ReadingSession? current = null;
        foreach (var row in ordered) {
            if (current is null || row.StartedAt > current.EndedAt + Gap) {
                if (current is not null) yield return current;
                current = row;
                continue;
            }
            if (row.EndedAt > current.EndedAt) current.EndedAt = row.EndedAt;
            current.ActiveSeconds += row.ActiveSeconds;
            current.ChaptersCompleted += row.ChaptersCompleted;
        }
        if (current is not null) yield return current;
    }

    internal static ReadingSession? Stitch(ReadingSession? latest, int userId, int seconds, bool completedChapter, DateTime nowUtc) {
        seconds = Math.Max(0, seconds);
        var start = nowUtc.AddSeconds(-seconds);
        if (latest is not null && latest.EndedAt >= start - Gap && nowUtc >= latest.StartedAt - Gap) {
            if (nowUtc > latest.EndedAt) latest.EndedAt = nowUtc;
            // Overlapping reports (two tabs, backfill chunks) must widen the span too, or active
            // time could outgrow it.
            if (start < latest.StartedAt) latest.StartedAt = start;
            latest.ActiveSeconds += seconds;
            if (completedChapter) latest.ChaptersCompleted++;
            return latest;
        }
        if (seconds == 0) return null;
        return new ReadingSession {
            UserId = userId, StartedAt = start, EndedAt = nowUtc, ActiveSeconds = seconds,
            ChaptersCompleted = completedChapter ? 1 : 0};
    }
}
