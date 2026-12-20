namespace Maki.Metadata.Ease;

public sealed record EaseTuning {
    public static readonly EaseTuning Default = new();
    public double Weight { get; init; } = 1;
    public int MinSeeds { get; init; } = 2;
    public bool KeepNegative { get; init; } = true;
    public int MaxInjected { get; init; } = 50;
    public double MinInjectedScore { get; init; } = 0.6;
}
