using System.Text.Json.Serialization;
using Maki.Core.Entities;

namespace Maki.Metadata.MangaBaka;

/// <summary>
/// A recommendation candidate from the local MangaBaka dump. Relation fields are set
/// for direct relations of library series (sequel/spin-off/...); the matched lists
/// are set for genre/tag similarity hits. <see cref="BecauseOfTitle"/> is the specific
/// seed whose "feel" most drove a semantic pick (null for genre-only hits). ProviderId is
/// the MangaBaka id and can be fed straight into the existing add-series flow.
/// </summary>
/// <param name="CoverUrl">
/// The full-size cover. Only for surfaces that actually show one that big (the Discover detail
/// card) and for the add-series flow, which downloads it into MediaCover — a poster card must use
/// <see cref="ThumbUrl"/> instead, see there for why.
/// </param>
/// <param name="ThumbUrl">
/// A 167x250 cover from MangaBaka's image proxy (`cover_x250_x1` in the dump), with
/// <see cref="ThumbUrlHiDpi"/> its 334x500 higher-quality twin. Poster cards render into
/// ~150-260 CSS px, and the raw cover behind <see cref="CoverUrl"/> averages ~460x690: a Discover
/// page mounts 240 of them, which is ~590 MB of decoded RGBA against a browser image cache an
/// order of magnitude smaller, so the covers are evicted and re-decoded as you scroll and the page
/// visibly fails to keep up. At x250 the same page is ~44 MB and stays cached. Null only when the
/// dump has no cover at all, in which case the card falls back to <see cref="CoverUrl"/>.
/// </param>
/// <param name="ThumbHash">
/// The dump's ThumbHash of the cover (`cover_raw_thumbhash`, base64, ~28 bytes), which the card
/// decodes into a blurred placeholder while the image loads.
/// </param>
/// <param name="CoRecommended">
/// Readers recommended this one for something in the seed library — the co-recommendation graph
/// vouched for it (<see cref="RecoGraph.RecoGraphScorer"/>), from submitted "if you liked X, try Y"
/// pairs on AniList and MyAnimeList.
/// </param>
/// <param name="TasteMatch">
/// This one sits near the seed library in the BEHAVIOURAL space learned from real reading lists
/// (<c>Maki.Metadata.Taste</c>), rather than near it in what either series says about itself.
/// <para>
/// A third kind of "why", and deliberately not folded into <see cref="CoRead"/> even though both
/// come from the same reading lists. Co-read is a lookup: it fires only for pairs somebody was
/// actually observed to finish together, and is empty for two thirds of the catalogue. This fires
/// wherever both titles have a position at all, which is what lets it explain a pick no pair table
/// has ever seen. Same file, different claim.
/// </para>
/// </param>
/// <param name="CoRead">
/// Readers of the seed library actually finished this one too — the co-read graph vouched for it
/// (<see cref="CoRead.CoReadScorer"/>), from co-occurrence across AniList reading lists.
/// <para>
/// Separate from <see cref="CoRecommended"/> and not merged with it: one is what readers said, the
/// other is what they did, and they disagree far more often than not. Both flags are the only "why"
/// fields not derived from what the series says about itself, which is what lets a pick that reads
/// as unrelated on paper be explained rather than look like a bug — and which of the two vouched
/// for it is a materially different explanation.
/// </para>
/// </param>
/// <param name="CoReadWithTitle">
/// The reader's own title that did the most to earn <see cref="CoRead"/>, so the card can say
/// "Readers who finished X also finished this" instead of an anonymous crowd. Null whenever
/// <see cref="CoRead"/> is false, and when the seed has no row in the dump.
/// </param>
/// <param name="RelatedToId">
/// MangaBaka ids of the seeds <see cref="RelatedToTitle"/>, <see cref="BecauseOfTitle"/> and
/// <see cref="CoReadWithTitle"/> name, set exactly when the title is, so a card can show the seed's
/// own cover from the library next to a title too long to fit.
/// </param>
/// <param name="RelatedToThumbUrl">
/// The dump's x250 cover of the same seeds, for a seed the reader picked from the catalogue rather
/// than owns, which has no library cover to show.
/// </param>
/// <param name="FranchiseId">
/// Which same-work component this pick belongs to (<see cref="FranchiseGraph"/>), or null when it
/// is in no franchise, which is most of the catalogue. Never treat a null as a component: two picks
/// that are both "in no franchise" are unrelated, not siblings.
/// <para>
/// Set by <c>RecommendationService</c> from the vector index rather than by the scorers, because it
/// is a presentation concern: the ranking deliberately does not suppress franchise members (see
/// <c>RecommenderTuning.MaxPerFranchise</c> for the measurement), and what the surfaces need is to
/// stop one franchise filling the visible part of a rail.
/// </para>
/// </param>
/// <param name="FeelSeeds">
/// Every seed that could honestly be named after "Feels like" for this pick, best first, so the
/// first entry is what <see cref="BecauseOfTitle"/> was set from. Server-side only: a rail rewrites
/// <see cref="BecauseOfTitle"/> from it so one seed is not named on every card
/// (<c>RecommendationReasons</c>), and the client only ever reads the chosen one.
/// </param>
/// <param name="CoReadSeeds">The same for <see cref="CoReadWithTitle"/>.</param>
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

    /// <summary>
    /// Set on a pick the side-taste top-up inserted (<c>ShelfLanes</c>): how many leading slots a later
    /// re-order must not move it into, so the top-up never reaches the top of the page.
    /// </summary>
    [JsonIgnore]
    public int LaneFloor { get; init; }

    /// <summary>
    /// Set on the Trending feed only: how many places up the global popularity ranking the series
    /// moved over the last month. The feed orders on the week's ratio, so this is the figure shown,
    /// not the one ranked on.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Climb { get; init; }

    /// <summary>One of <see cref="SeriesTypes"/>. Set by the title search and by a pasted link, which the search window's rows show it for.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; init; }

    /// <summary>
    /// Strips fields a rail/grid card never renders: descriptions (except on hero/lead cards),
    /// redundant <see cref="CoverUrl"/> when <see cref="ThumbUrl"/> is present, and
    /// <see cref="ThumbUrlHiDpi"/> when the client can derive it straight from <see cref="ThumbUrl"/>.
    /// </summary>
    public MangaBakaRecommendation SlimForWire(bool keepDescription = false)
    {
        var dropHiDpi = ThumbUrl is not null && ThumbUrlHiDpi is not null &&
            ThumbUrl.StartsWith(ImgProxyX1, StringComparison.Ordinal) &&
            ThumbUrlHiDpi.StartsWith(ImgProxyX2, StringComparison.Ordinal) &&
            ThumbUrl.AsSpan(ImgProxyX1.Length).SequenceEqual(ThumbUrlHiDpi.AsSpan(ImgProxyX2.Length));
        var dropCover = ThumbUrl is not null && CoverUrl is not null;
        var dropDesc = !keepDescription && Description is not null;
        if (!dropHiDpi && !dropCover && !dropDesc)
        {
            return this;
        }

        return this with
        {
            CoverUrl = dropCover ? null : CoverUrl,
            Description = dropDesc ? null : Description,
            ThumbUrlHiDpi = dropHiDpi ? null : ThumbUrlHiDpi,
        };
    }
}

/// <summary>One of the reader's series a pick's reason can name.</summary>
public record ReasonSeed(string? Id, string Title, string? ThumbUrl);

/// <summary>A dump row's anime range, as <c>AnimeCoverage.Parse</c> reads it, plus its chapter count.</summary>
public record MangaBakaAnimeCoverage(string? AnimeStart, string? AnimeEnd, int? TotalChapters);
