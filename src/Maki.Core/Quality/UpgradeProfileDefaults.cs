namespace Maki.Core.Quality;

public static class UpgradeProfileDefaults {
    public static IReadOnlyList<QualityTier> DefaultOrder { get; } =
        [QualityTier.Volume, QualityTier.Official, QualityTier.Scanlator, QualityTier.Aggregator, QualityTier.Unknown];
    public static void Normalise(UpgradeProfile profile) {
        var seen = new HashSet<QualityTier>();
        var tiers = new List<ProfileTier>(DefaultOrder.Count);
        foreach (var tier in profile.Tiers)
            if (Enum.IsDefined(tier.Tier) && seen.Add(tier.Tier))
                tiers.Add(tiers.Count == 0 && tier.Grouped ? tier with { Grouped = false } : tier);
        foreach (var tier in DefaultOrder)
            if (seen.Add(tier)) tiers.Add(new ProfileTier(tier, true));
        profile.Tiers = tiers;
    }
}
