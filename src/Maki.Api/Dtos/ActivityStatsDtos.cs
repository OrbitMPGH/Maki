namespace Maki.Api.Dtos;

public record ActivityTotalsDto(
    int ChaptersRead, int VolumesRead, int ChaptersDownloaded, int SeriesAdded, int SeriesRemoved, int SeriesFinished,
    int SeriesDropped, int ReadingSeconds, int DaysActive, int PagesRead, int SeriesStarted);

public record ActivityTimelinePointDto(string Bucket, int ChaptersRead, int ChaptersDownloaded, int SeriesAdded, int ReadingSeconds);
public record ActivitySeriesStatDto(int? SeriesId, string Title, int Count, string? CoverUrl);
public record ActivitySeriesTimeDto(int? SeriesId, string Title, int Seconds, string? CoverUrl);
public record ActivityWeightedNameDto(string Name, int Weight);
public record ActivitySeriesEventDto(int? SeriesId, string Title, DateTime At, string? CoverUrl, string? ProviderId);
public record ActivityDroppedSeriesDto(int? SeriesId, string Title, DateTime LastProgressAt, double MaxChapter, string? CoverUrl, DateTime DroppedAt);

public record ActivityStatsDto(
    DateOnly From, DateOnly To, bool ReadTrackingAvailable, ActivityTotalsDto Totals,
    IReadOnlyList<ActivityTimelinePointDto> Timeline, IReadOnlyList<ActivitySeriesStatDto> TopRead,
    IReadOnlyList<ActivitySeriesStatDto> LeastRead, IReadOnlyList<ActivityWeightedNameDto> TopGenres,
    IReadOnlyList<ActivityWeightedNameDto> TopTags, IReadOnlyList<ActivitySeriesEventDto> Finished,
    IReadOnlyList<ActivitySeriesEventDto> Added, IReadOnlyList<ActivitySeriesEventDto> Removed,
    IReadOnlyList<ActivityDroppedSeriesDto> Dropped, IReadOnlyList<ActivitySeriesTimeDto> TopByTime);
