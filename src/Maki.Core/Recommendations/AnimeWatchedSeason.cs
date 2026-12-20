namespace Maki.Core.Recommendations;

public record AnimeWatchedSeason(
    long AnimeId, long? MalAnimeId, string Title, IReadOnlyList<string> Services, int? Score, AnimeWatchStatus Status,
    string? Format, DateOnly? StartDate, DateOnly? EndDate, int? Episodes, int? Progress, long? MangaBakaId);
