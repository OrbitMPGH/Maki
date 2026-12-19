namespace Maki.Metadata.CoRead;

public sealed record CoReadTuning
{
    public static readonly CoReadTuning Default = new();
    public double Weight { get; init; } = 0.15;
    public double MinStrength { get; init; } = 0;
    public int MaxInjected { get; init; } = 50;
    public double MinInjectedScore { get; init; } = 0.60;
}
