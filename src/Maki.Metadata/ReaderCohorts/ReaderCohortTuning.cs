namespace Maki.Metadata.ReaderCohorts;

public record ReaderCohortTuning {
    public static ReaderCohortTuning Default { get; } = new();
    public int TopCohorts { get; init; } = 5;
    public int MinRaters { get; init; } = 20;
    public double MinDivergence { get; init; } = 4.0;
    public double PopularityDamping { get; init; } = 0.5;
    public int MaxCandidates { get; init; } = 600;
}
