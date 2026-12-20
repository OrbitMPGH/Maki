namespace Maki.Core.Recommendations;

public sealed record TasteTuning(
    double DepthWeight = 0.40, double RatioWeight = 0.40, double EngageWeight = 0.20, double DepthSaturationChapters = 30,
    double EngageSaturationMinutes = 240, double RecencyHalfLifeDays = 240, double RecencyFloor = 0.5, double MinWeight = 0.4,
    double MaxWeight = 1.8, double NeutralSignal = 0.35, double RatingBlendAlpha = 1.0, double WeightQuantum = 0.01) {
    public static readonly TasteTuning Default = new();
    public static readonly TasteTuning Uniform = new(DepthWeight: 0, RatioWeight: 0, EngageWeight: 0);
    public bool IsUniform => DepthWeight <= 0 && RatioWeight <= 0 && EngageWeight <= 0;
    public double UnreadSeedScale { get; init; } = 1.0;
    public double OffShelfSeedScale { get; init; } = 1.0;
}
