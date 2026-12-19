namespace Maki.Core.Mihon;

public sealed record MihonBackup(IReadOnlyList<MihonManga> Manga, int SkippedNonLibrary, int CategoryCount);

public sealed record MihonManga(
    int Index,
    string Title,
    string? Author,
    IReadOnlyList<string> Categories,
    int? AniListId,
    int? MalId,
    int? KitsuId,
    string? MangaBakaId,
    IReadOnlyList<decimal> ReadNumbers,
    decimal? TrackerLastRead,
    int ChapterCount,
    int ReadCount);
