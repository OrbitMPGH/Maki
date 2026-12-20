namespace Maki.Metadata.RecoGraph;

public sealed record RecoGraphTuning {
    public static readonly RecoGraphTuning Default = new();
    public double Weight { get; init; } = 0.6;
    public const double SingleSeedWeight = 1.2;
    public double DegreePenalty { get; init; } = 0.25;
    public double DegreeSmoothing { get; init; } = 20;
    public int MinVotes { get; init; } = 2;
    public int MaxInjected { get; init; } = 100;
    public double MinInjectedScore { get; init; } = 0.55;
}
