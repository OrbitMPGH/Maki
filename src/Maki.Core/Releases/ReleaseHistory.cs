namespace Maki.Core.Releases;

public readonly record struct ChapterSighting(int ChapterId, DateTime? ReleaseDate, bool Reliable, DateTime? FirstSeenAt);

public static class ReleaseHistory {
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromDays(1);
    public static List<DateTime> ReleaseTimes(IEnumerable<ChapterSighting> sightings, DateTime now) {
        var limit = now + FutureTolerance;
        var earliest = new Dictionary<int, DateTime>();
        foreach (var s in sightings)
            foreach (var candidate in new[] { s.Reliable ? s.ReleaseDate : null, s.FirstSeenAt })
                if (candidate is { } at && at <= limit && (!earliest.TryGetValue(s.ChapterId, out var known) || at < known))
                    earliest[s.ChapterId] = at;
        return [.. earliest.Values.Order()];
    }

    public static DateTime? LastNewChapter(IReadOnlyCollection<ChapterSighting> sightings, DateTime now) {
        var trusted = ReleaseTimes(sightings, now);
        if (trusted.Count > 0) return Min(trusted[^1], now);
        var fallback = sightings.Where(s => s.ReleaseDate is { } at && at <= now + FutureTolerance).Select(s => s.ReleaseDate!.Value)
            .DefaultIfEmpty()
            .Max();
        return fallback == default ? null : Min(fallback, now);
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
