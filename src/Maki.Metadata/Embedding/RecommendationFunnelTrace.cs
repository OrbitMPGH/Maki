namespace Maki.Metadata.Embedding;

/// <summary>
/// Per-stage candidate trace populated by <see cref="SemanticRecommender.GetSimilarPoolWithTraceAsync"/>
/// for offline loss-report analysis. Production paths pass null and incur zero allocations.
/// </summary>
public sealed class RecommendationFunnelTrace
{
    public HashSet<long> RetrievedIds { get; } = [];
    public HashSet<long> ScoredIds { get; } = [];
    public HashSet<long> PostCollapseIds { get; } = [];
    public HashSet<long> WindowIds { get; } = [];
    public List<long> PreFameTopIds { get; } = [];
    public List<long> PostFameTopIds { get; } = [];
    public List<long> PostLaneTopIds { get; } = [];
}
