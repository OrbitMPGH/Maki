namespace Maki.Metadata.MangaBaka;

public sealed record HopFacts(
    string Title,
    string? NativeTitle,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> Artists,
    IReadOnlyList<HopTag> Tags,
    string? ContentRating = null);

public sealed record HopTag(string Name, byte Class, bool IsSpoiler, string? Category, int SeriesCount);
