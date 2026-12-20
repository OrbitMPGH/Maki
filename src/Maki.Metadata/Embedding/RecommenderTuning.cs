namespace Maki.Metadata.Embedding;

public enum SeedSelection { Farthest, Weight, Medoid, WeightedFarthest }
public enum QueryAttribution { RawCosine, Standardized, StandardizedLabelOnly }
public enum AttributionScale { Absolute, PoolRelative }
public enum AvoidBlend { Semantic, Tag, Product, Gate }
public enum AvoidNeutralize { None, Relative, PopResidual, Standardized }
public sealed record RecommenderTuning {
    public static readonly RecommenderTuning Default = new();
    public double CosineFloor { get; init; } = 0.30;
    public bool CrowdBypassesCosineFloor { get; init; } = true;
    public bool GenreChannelIsRawSum { get; init; }
    public int MaxSeedQueries { get; init; } = 48;
    public SeedSelection SeedSelection { get; init; } = SeedSelection.Medoid;
    public QueryAttribution QueryAttribution { get; init; } = QueryAttribution.Standardized;
    public double AttributionMargin { get; init; } = 0.5;
    public double MinReasonShare { get; init; } = 0.25;
    public double CommonWeight { get; init; } = 4.0;
    public double CommonPower { get; init; } = 1.0;
    public double ShelfCalibration { get; init; } = 0;
    public bool ShelfCalibrationJoint { get; init; }
    public double FameCapRatio { get; init; } = 1.0;
    public double FameCapPseudoSeeds { get; init; } = 10;
    public double Lanes { get; init; } = 0.5;
    public double LanesMinShare { get; init; } = 0.05;
    public int LanesMaxSides { get; init; } = 3;
    public int LanesFrom { get; init; } = 10;
    public int LanesPage { get; init; } = 40;
    public bool LanesFame { get; init; } = true;
    public bool LanesHeldOnly { get; init; }
    public bool LanesCluster { get; init; }
    public bool LanesHybrid { get; init; } = true;
    public double LanesClusterMerge { get; init; } = 0.78;
    public AttributionScale AttributionScale { get; init; } = AttributionScale.PoolRelative;
    public double TagProfileSharpening { get; init; } = 1.0;
    public double TagCandidateNormPower { get; init; } = 0.75;
    public double TagStoryCategoryBoost { get; init; } = 2.0;
    public int MaxPerFranchise { get; init; }
    public bool ExcludeSeedFranchise { get; init; }
    public bool CreditsIncludeArtists { get; init; }
    public double TagFormatCategoryBoost { get; init; } = 1.0;
    public double TagAncestorDecay { get; init; }
    public bool TagAncestorIncludesSelf { get; init; }
    public double TagConsensusPower { get; init; } = 1.0;
    public int MaxAvoidQueries { get; init; } = 32;
    public double AvoidFloor { get; init; } = 0.45;
    public double FeelAvoidFloor { get; init; } = 0.70;
    public int AvoidTagMinSupport { get; init; } = 2;
    public double AvoidTagMargin { get; init; } = 1.0;
    public double AvoidTagFloor { get; init; } = 0.25;
    public AvoidBlend AvoidBlend { get; init; } = AvoidBlend.Product;
    public AvoidNeutralize AvoidNeutralize { get; init; } = AvoidNeutralize.Relative;
    public double AvoidRelativeMargin { get; init; } = 1.0;
    public int AvoidPopBuckets { get; init; } = 10;
    public int AvoidPopMinBucket { get; init; } = 10;
    public double AvoidZFloor { get; init; } = 1.0;
    public double AvoidZSpan { get; init; } = 2.0;
    public bool UseFeelVectors { get; init; } = true;
    public double FeelMinSeedShare { get; init; } = 0.6;

    /// <summary>
    /// Normalizes EASE, co-read, and vote graph channel scores against the maximum positive score
    /// among eligible candidates (indexed, not excluded, and matching the active filter plan) rather
    /// than all touched nodes. Prevents excluded or filtered-out titles from compressing eligible
    /// channel scores. Eval knob: <c>normeligible</c>.
    /// </summary>
    public bool NormalizeEligibleChannels { get; init; }
}
