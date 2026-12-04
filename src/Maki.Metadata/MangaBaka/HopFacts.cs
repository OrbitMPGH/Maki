namespace Maki.Metadata.MangaBaka;

/// <summary>One series as the rabbit hole compares it with the stop it was reached from.</summary>
public sealed record HopFacts(
    string Title,
    string? NativeTitle,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> Artists,
    IReadOnlyList<HopTag> Tags,
    string? ContentRating = null);

/// <summary>
/// One entry of a series' <c>tags_v2</c>. <see cref="Class"/> is <see cref="Embedding.TagMath.ClassOf"/>,
/// <see cref="Category"/> the first segment of the tag's <c>name_path</c>, and <see cref="IsSpoiler"/>
/// is this series' own flag.
/// </summary>
public sealed record HopTag(string Name, byte Class, bool IsSpoiler, string? Category, int SeriesCount);
