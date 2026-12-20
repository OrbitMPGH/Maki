namespace Maki.Core.Quality;

public static class ProposalAutoApproval {
    public const long DefaultMaxBytes = 12L * 1024 * 1024 * 1024;
    public const long MinMaxBytes = 100L * 1024 * 1024;
    public const long MaxMaxBytes = 200L * 1024 * 1024 * 1024;
    public static readonly IReadOnlyList<string> AllowedReasons =
    [SpanVerdictReasons.WholeSeriesPack, SpanVerdictReasons.AddsMissingChapters, SpanVerdictReasons.OverBudget];
    public static long ClampMaxBytes(long value) => Math.Clamp(value, MinMaxBytes, MaxMaxBytes);
    public static bool Allows(IReadOnlyCollection<string> reasons, long sizeBytes, bool isDigital, long maxBytes) =>
        isDigital && sizeBytes > 0 && sizeBytes <= maxBytes && reasons.Count > 0 && reasons.All(AllowedReasons.Contains);
}
