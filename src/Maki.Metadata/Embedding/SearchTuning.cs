using Maki.Metadata.Catalogue;

namespace Maki.Metadata.Embedding;

public sealed record SearchTuning
{
    public static readonly SearchTuning Default = new();
    public double RrfK { get; init; } = 60;
    public double TagRrfK { get; init; } = 60;
    public double TagChannelWeight { get; init; } = 0.35;
    public double TagFloorAbsolute { get; init; } = 0;
    public double TagFloorRelative { get; init; } = 0.80;
    public double TagFloorMedianGap { get; init; } = 0.05;
    public int MaxQueryTags { get; init; } = 8;
    public double PopularityWeight { get; init; } = 0.025;
    public int PopularityFloorRank { get; init; } = 200_000;
    public int PoolMultiplier { get; init; } = 8;
    public int PoolMin { get; init; } = 200;
    public int PoolMax { get; init; } = 2000;
    public double CreditChannelWeight { get; init; } = 0.35;
    public double CreditChannelRrfK { get; init; } = 60;
    public int CreditChannelMaxWorks { get; init; } = 400;
    public int CreditChannelMinRunChars { get; init; } = 4;
    public int CreditChannelMinRunTokens { get; init; } = 2;
    public CatalogueOptions Catalogue { get; init; } = CatalogueOptions.Default;
}
