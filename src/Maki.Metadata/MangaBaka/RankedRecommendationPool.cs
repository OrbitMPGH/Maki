namespace Maki.Metadata.MangaBaka;

public sealed record RankedRecommendationPick(
    long SeriesId,
    double FallbackRating,
    IReadOnlyList<string> MatchedGenres,
    IReadOnlyList<string> CandidateTags,
    bool AuthorMatch,
    bool CoRecommended,
    bool CoRead,
    bool TasteMatch,
    int? FranchiseId = null,
    int LaneFloor = 0,
    IReadOnlyList<long>? FeelSeedIds = null,
    IReadOnlyList<long>? CoReadSeedIds = null,
    long? BalancedFeelSeedId = null,
    long? BalancedCoReadSeedId = null)
{
    public long? PrimaryFeelSeedId => FeelSeedIds is { Count: > 0 } ? FeelSeedIds[0] : null;
    public long? PrimaryCoReadSeedId => CoReadSeedIds is { Count: > 0 } ? CoReadSeedIds[0] : null;
}

public sealed record RankedRecommendationPool(
    IReadOnlyList<RankedRecommendationPick> Picks,
    IReadOnlyDictionary<long, ReasonSeed> Seeds)
{
    public static readonly RankedRecommendationPool Empty = new([], new Dictionary<long, ReasonSeed>());
}
