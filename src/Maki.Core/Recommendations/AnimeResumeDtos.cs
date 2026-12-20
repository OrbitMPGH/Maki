namespace Maki.Core.Recommendations;

public static class AnimeResumeBasisNames {
    public const string AllSeasons = "allSeasons";
    public const string SeasonCount = "seasonCount";
    public static string Of(AnimeResumeBasis basis) => basis == AnimeResumeBasis.AllSeasons ? AllSeasons : SeasonCount;
}

public record CatalogueAnimeResumeDto(
    string AnimeTitle, IReadOnlyList<string> Services, double? Score, string Basis, decimal CoveredTo, decimal ResumeAt,
    string? CoveredLabel, string? NextLabel, decimal? NextFrom, decimal? NextTo, int? InLibrarySeriesId);

public record SeriesAnimeResumeDto(
    string AnimeTitle, IReadOnlyList<string> Services, double? Score, string Basis, decimal CoveredTo, decimal ResumeAt,
    string? CoveredLabel, string? NextLabel, decimal? NextFrom, decimal? NextTo, decimal? ReadTo, int? ResumeChapterId,
    string? ResumeChapterLabel, bool ResumeDownloaded, int UnmarkedCount);
