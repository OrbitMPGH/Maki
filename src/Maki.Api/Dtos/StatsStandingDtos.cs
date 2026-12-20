namespace Maki.Api.Dtos;

public record StatsStandingDto(
    ReadingBehaviour Behaviour, BacklogDto Backlog, IReadOnlyList<MidwaySeriesDto> Midway,
    IReadOnlyList<CreatorReturnDto> Creators, RatingGapDto? Ratings, long SeriesFullyRead);

public record BacklogDto(int UnreadChapters, int SeriesWithUnread, double? HoursAtPace, IReadOnlyList<BacklogSeriesDto> Top);
public record BacklogSeriesDto(int SeriesId, string Title, string? CoverUrl, int Read, int Unread);
public record MidwaySeriesDto(int SeriesId, string Title, string? CoverUrl, int Read, int Held, int? EtaSeconds, DateTime LastReadAt);
public record CreatorReturnDto(string Name, bool Story, bool Art, int SeriesRead, int ChaptersRead);
public record RatedSeriesDto(int SeriesId, string Title, string? CoverUrl, double Yours, double Community);
public record RatingGapDto(double MeanGap, int Rated, IReadOnlyList<RatedSeriesDto> Series);
