namespace Maki.Metadata.Embedding;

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
