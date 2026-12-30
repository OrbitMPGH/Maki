using Maki.Core.Entities;

namespace Maki.Metadata.MangaBaka;

/// <summary>What a list says about a series that may not be in the library.</summary>
/// <param name="Description">As the catalogue stores it, Markdown included.</param>
public sealed record CatalogueFacts(
    string? Type,
    string? Description,
    SeriesStatus Status,
    int? TotalChapters,
    string? ContentRating);
