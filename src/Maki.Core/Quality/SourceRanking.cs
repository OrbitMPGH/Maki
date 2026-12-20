namespace Maki.Core.Quality;

public static class SourceRanking {
    public sealed record Entry(int MappingId, int Priority, QualityScore Score, bool Measured = true);
    public static IReadOnlyList<Entry> Order(UpgradeProfile profile, IEnumerable<Entry> entries) =>
    [
        .. entries.OrderByDescending(e => QualityScorer.Allows(profile, e.Score.Tier)).ThenByDescending(e => e.Measured)
            .ThenByDescending(e => QualityScorer.Rank(profile, e.Score.Tier))
            .ThenByDescending(e => e.Score.Score)
            .ThenBy(e => e.Priority)
            .ThenBy(e => e.MappingId)
    ];
}
