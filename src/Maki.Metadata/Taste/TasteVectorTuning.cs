namespace Maki.Metadata.Taste;

public sealed record TasteVectorTuning
{
    public static readonly TasteVectorTuning Default = new();
    public double Weight { get; init; } = 2.5;
    public int MaxSeedQueries { get; init; }
    public bool UserSolve { get; init; }
    public double UserSolveLambda { get; init; } = 6;
    public double UserSolveAlpha { get; init; } = 12;
    public double MinInjectedScore { get; init; } = 0.70;
    public int MaxInjected { get; init; } = 100;
    public double MissingShare { get; init; }
    public int ClusterCount { get; init; }
    public double ClusterTemp { get; init; } = 0.15;
    public int MinClusterSeeds { get; init; } = 3;
    public double MinClusterShare { get; init; } = 0.08;
    public double ClusterMergeCosine { get; init; } = 0.85;
    public bool ClusterUserSolve { get; init; }
}
