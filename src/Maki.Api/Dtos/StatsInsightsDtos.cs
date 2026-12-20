namespace Maki.Api.Dtos;

public record StatsInsightsDto(DateOnly From, DateOnly To, string TimeZone, RhythmDto Rhythm, SittingsDto? Sittings, TasteMixDto Taste, int BookmarksAdded);

public record RhythmDto(
    IReadOnlyList<int> SecondsByWeekdayHour, int TotalSeconds, int? PrimeStartHour, double? PrimeShare, int? BusiestWeekday,
    double? WeekendShare);

public record SittingsDto(int Count, int MedianSeconds, int LongestSeconds, DateTime LongestStartedAt, double PerWeek, int ChaptersPerSittingMedian);
public record GenreLeanDto(string Name, double ReadShare, double LibraryShare);
public record EraBucketDto(int? Decade, int Chapters);

public record TasteMixDto(
    IReadOnlyList<GenreLeanDto> Lean, IReadOnlyList<NamedCountDto> Types, IReadOnlyList<NamedCountDto> Demographics,
    IReadOnlyList<EraBucketDto> Eras);
