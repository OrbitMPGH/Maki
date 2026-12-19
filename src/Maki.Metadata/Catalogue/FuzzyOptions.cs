namespace Maki.Metadata.Catalogue;

public sealed record FuzzyOptions
{
    public static readonly FuzzyOptions Default = new();
    public bool Enabled { get; init; } = true;
    public int MinLengthForDistance1 { get; init; } = 3;
    public int MinLengthForDistance2 { get; init; } = 6;
    public int MaxExpansionsPerToken { get; init; } = 6;
    public int MaxTokens { get; init; } = 4;
    public int MaxTermDocFrequency { get; init; } = 20_000;
    public int RescueBelow { get; init; } = 5;
    public int MinCorrectionDominance { get; init; } = 4;

    public int BudgetFor(int tokenLength) =>
        tokenLength >= MinLengthForDistance2 ? 2
        : tokenLength >= MinLengthForDistance1 ? 1
        : 0;
}
