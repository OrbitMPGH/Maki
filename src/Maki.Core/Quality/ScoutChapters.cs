namespace Maki.Core.Quality;

public static class ScoutChapters {
    public sealed record Candidate(int ChapterId, decimal? Number, int MappingCount);
    public static IReadOnlyList<int> Pick(IReadOnlyCollection<Candidate> candidates, int count, Random random) {
        if (count <= 0 || candidates.Count == 0) return [];
        var best = candidates.Max(c => c.MappingCount);
        var pool = candidates.Where(c => c.MappingCount == best).ToList();
        if (pool.Count < count)
            pool = [.. candidates.OrderByDescending(c => c.MappingCount).ThenBy(c => c.Number ?? decimal.MaxValue).Take(count)];
        pool = [.. pool.OrderBy(c => c.Number ?? decimal.MaxValue).ThenBy(c => c.ChapterId)];
        var buckets = Math.Min(count, pool.Count);
        var picks = new List<int>(buckets);
        for (var i = 0; i < buckets; i++)
            picks.Add(pool[random.Next(pool.Count * i / buckets, pool.Count * (i + 1) / buckets)].ChapterId);
        return picks;
    }
}
