namespace Maki.Metadata.Embedding;

public sealed class RecommendationFunnelTrace {
    public HashSet<long> RetrievedIds { get; } = [];
    public HashSet<long> ScoredIds { get; } = [];
    public HashSet<long> PostCollapseIds { get; } = [];
    public HashSet<long> WindowIds { get; } = [];
    public List<long> PreFameTopIds { get; } = [];
    public List<long> PostFameTopIds { get; } = [];
    public List<long> PostLaneTopIds { get; } = [];
}
