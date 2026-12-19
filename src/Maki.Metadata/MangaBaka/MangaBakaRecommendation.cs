using Maki.Core.Entities;

namespace Maki.Metadata.MangaBaka;

public record MangaBakaRecommendation(
    string ProviderId,
    string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoverUrl,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Year,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
    SeriesStatus Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Rating,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalChapters,
    IReadOnlyList<string> MatchedGenres,
    IReadOnlyList<string> MatchedTags,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AuthorMatch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RelationKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RelatedToTitle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BecauseOfTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ThumbUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ThumbUrlHiDpi = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CoRecommended = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CoRead = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TasteMatch = false,
    [property: JsonIgnore] int? FranchiseId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoReadWithTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RelatedToId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BecauseOfId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoReadWithId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RelatedToThumbUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BecauseOfThumbUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoReadWithThumbUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ThumbHash = null,
    [property: JsonIgnore] IReadOnlyList<ReasonSeed>? FeelSeeds = null,
    [property: JsonIgnore] IReadOnlyList<ReasonSeed>? CoReadSeeds = null)
{
    private const string ImgProxyX1 = "https://cdn.mangabaka.dev/imgproxy/plain/x250@1/";
    private const string ImgProxyX2 = "https://cdn.mangabaka.dev/imgproxy/plain/x250@2/";

    [JsonIgnore]
    public int LaneFloor { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Climb { get; init; }

    public MangaBakaRecommendation SlimForWire(bool keepDescription = false)
    {
        var dropHiDpi = ThumbUrl is not null && ThumbUrlHiDpi is not null &&
            ThumbUrl.StartsWith(ImgProxyX1, StringComparison.Ordinal) &&
            ThumbUrlHiDpi.StartsWith(ImgProxyX2, StringComparison.Ordinal) &&
            ThumbUrl.AsSpan(ImgProxyX1.Length).SequenceEqual(ThumbUrlHiDpi.AsSpan(ImgProxyX2.Length));
        var dropCover = ThumbUrl is not null && CoverUrl is not null;
        var dropDesc = !keepDescription && Description is not null;
        if (!dropHiDpi && !dropCover && !dropDesc) return this;
        return this with
        {
            CoverUrl = dropCover ? null : CoverUrl,
            Description = dropDesc ? null : Description,
            ThumbUrlHiDpi = dropHiDpi ? null : ThumbUrlHiDpi,
        };
    }
}

public record ReasonSeed(string? Id, string Title, string? ThumbUrl);
public record MangaBakaAnimeCoverage(string? AnimeStart, string? AnimeEnd, int? TotalChapters);
