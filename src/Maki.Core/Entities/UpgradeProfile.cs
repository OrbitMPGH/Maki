namespace Maki.Core.Entities;

public class UpgradeProfile {
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public List<ProfileTier> Tiers { get; set; } = [];
    public QualityTier Cutoff { get; set; } = QualityTier.Aggregator;
    public bool UpgradesEnabled { get; set; }
    public int MinScoreDelta { get; set; } = 1;
    public int? MaxTierScoreDrop { get; set; }
    public int UpgradeUntilScore { get; set; }
    public List<FormatScore> FormatScores { get; set; } = [];
    public int ResolutionWeight { get; set; }
    public int CompressionWeight { get; set; }
    public int PageTolerancePercent { get; set; } = 10;
    public bool AllowReplacingUnknown { get; set; } = true;
    public int Version { get; set; } = 1;
}

public record ProfileTier(QualityTier Tier, bool Allowed, bool Grouped = false);
public record FormatScore(int FormatId, int Score);
