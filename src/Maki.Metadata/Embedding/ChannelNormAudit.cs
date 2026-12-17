namespace Maki.Metadata.Embedding;

/// <summary>
/// Per-channel normalization audit collected during offline evaluation
/// (<see cref="SemanticRecommender.GetSimilarPoolWithTraceAsync"/>). Measures how often a channel's
/// global divide-by-max denominator belongs to an excluded, filtered, or unindexed item, how much
/// that compresses eligible scores, and how the channel's injected candidate set would change if
/// normalized over eligible candidates instead. Production paths pass null with zero overhead.
/// </summary>
public sealed class ChannelNormAudit
{
    public ChannelStats Graph { get; } = new("graph");
    public ChannelStats CoRead { get; } = new("coread");
    public ChannelStats Ease { get; } = new("ease");

    public sealed class ChannelStats(string name)
    {
        public string Name { get; } = name;
        public int ActiveRequests { get; set; }
        public int EligiblePositiveRequests { get; set; }
        public int MaxIneligibleRequests { get; set; }
        public int MaxExcludedRequests { get; set; }
        public int MaxFilteredRequests { get; set; }
        public int MaxUnindexedRequests { get; set; }
        public int InjectedChangedRequests { get; set; }
        public long BaselineInjectedTotal { get; set; }
        public long EligibleNormInjectedTotal { get; set; }
        public long InjectedAddedTotal { get; set; }
        public long InjectedRemovedTotal { get; set; }
        public List<double> IneligibleMaxRatios { get; } = [];
    }
}
