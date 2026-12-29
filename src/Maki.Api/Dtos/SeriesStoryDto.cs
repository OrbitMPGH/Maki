using System.Text.Json.Serialization;
using Maki.Metadata.MangaBaka;

namespace Maki.Api.Dtos;

/// <summary>The works MangaBaka links to a series, in reading order, the series itself among them.</summary>
/// <param name="Whole">
/// True with a prequel, a sequel or a main story, so there is an order to read in; false when all there
/// is are side stories and spin-offs.
/// </param>
/// <param name="Items">Empty when nothing is linked, or nothing the caller may be shown.</param>
public record SeriesStoryDto(bool Whole, IReadOnlyList<SeriesStoryItemDto> Items)
{
    public static readonly SeriesStoryDto Empty = new(false, []);
}

/// <param name="Order">The place in the row, from 1 without gaps.</param>
/// <param name="Relation">"Prequel", "Sequel", "Main story", "Side story" or "Spin-off", seen from this series.</param>
/// <param name="Here">The series the story was asked for; its relation is its own part in the story.</param>
/// <param name="Owned">In the library, in a folder the caller has. Then the series fields are set, else <see cref="Item"/>.</param>
public record SeriesStoryItemDto(int Order, string Relation, bool Here, bool Owned)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SeriesId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverUrl { get; init; }

    /// <summary>Chapters read out of <see cref="Readable"/>, as on the Library's cards. Null when none was ever read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Read { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Readable { get; init; }

    /// <summary>What Discover's cards and window need of a work that is not in the library.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MangaBakaRecommendation? Item { get; init; }
}
