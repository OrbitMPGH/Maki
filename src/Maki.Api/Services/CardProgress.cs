namespace Maki.Api.Services;

public static class CardProgress {
    public const string Auto = "auto";
    public const string Downloads = "downloads";
    public const string Reading = "reading";
    public const int ReaderDays = 3;
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);
    public static string Normalize(string? value) => value is Downloads or Reading ? value : Auto;
    public static async Task<string> ResolveAutoAsync(MakiDbContext db, int userId, TimeZoneInfo zone, DateTime nowUtc, CancellationToken ct) {
        var since = nowUtc - Window;
        var stamps = await db.VisibleStatsEvents().AsNoTracking()
            .Where(e => e.UserId == userId && e.Type == StatsEventType.ReadingTime && e.Timestamp >= since)
            .Select(e => e.Timestamp)
            .ToListAsync(ct);
        var days = stamps.Select(t => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc), zone).Date)
            .Distinct()
            .Count();
        return days >= ReaderDays ? Reading : Downloads;
    }
}
