using Maki.Core.Entities;
using Maki.Core.Recommendations;

namespace Maki.Metadata.MangaBaka;

public record MangaBakaTag(string Name, string Weight, string? Description, bool IsSpoiler);
public record MangaBakaSourceRating(string Source, double Rating);
public record ReaderCohortHint(double Score, double Baseline, int Readers);

public record MangaBakaDetail(
    string ProviderId,
    string Title,
    string? NativeTitle,
    string? RomanizedTitle,
    IReadOnlyList<LocalizedTitle> AltTitles,
    string? Description,
    string? CoverUrl,
    int? Year,
    string? Type,
    SeriesStatus Status,
    string? ContentRating,
    double? Rating,
    IReadOnlyList<MangaBakaSourceRating> SourceRatings,
    int? TotalChapters,
    int? FinalVolume,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> Artists,
    IReadOnlyList<string> Publishers,
    IReadOnlyList<string> Genres,
    IReadOnlyList<MangaBakaTag> Tags,
    IReadOnlyList<MetadataLink> Links,
    int? MalId,
    int? AniListId,
    int? KitsuId,
    bool HasAnime,
    string? AnimeStart,
    string? AnimeEnd,
    ReaderCohortHint? ReaderHint = null,
    CatalogueAnimeResumeDto? AnimeResume = null,
    ScoreStanding? ScoreStanding = null);

public sealed record MangaBakaProfileRow(
    long Id,
    string? Title,
    IReadOnlyList<string> Genres,
    IReadOnlyList<MangaBakaTag> Tags,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> Artists,
    string? Type,
    int? Year);
