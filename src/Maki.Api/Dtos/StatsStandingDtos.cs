using Maki.Api.Services;

namespace Maki.Api.Dtos;

/// <summary>Where a reader stands overall. Window-independent, so fetched once per reader.</summary>
/// <param name="FinishNext">
/// The started series with chapters left on disk, the shortest way to the end first, at most 24. Not the
/// archived ones and not those on hold or dropped.
/// </param>
/// <param name="LastRead">The series read last, dropped ones aside. Null when nothing was ever read.</param>
/// <param name="MedianSittingSeconds">A typical sitting over all time; null under three timed ones.</param>
public record StatsStandingDto(
    ReadingBehaviour Behaviour,
    BacklogDto Backlog,
    IReadOnlyList<SeriesLeftDto> FinishNext,
    SeriesLeftDto? LastRead,
    int? MedianSittingSeconds,
    IReadOnlyList<CreatorReturnDto> Creators,
    RatingGapDto? Ratings,
    long SeriesFullyRead);

/// <summary>Downloaded chapters the reader owns and has not read (watched counts as read).</summary>
/// <param name="UnreadChapters">Across the whole visible, non-incognito library, started or not.</param>
/// <param name="SeriesWithUnread">Across the whole visible, non-incognito library, started or not.</param>
/// <param name="HoursAtPace"><paramref name="UnreadChapters"/> at the reader's median pace; null when there is no pace yet.</param>
public record BacklogDto(int UnreadChapters, int SeriesWithUnread, double? HoursAtPace);

/// <param name="Left">Unread chapters on disk (<see cref="UnreadOnDisk"/>).</param>
/// <param name="EtaSeconds">Time to read them at the reader's median pace; null without one.</param>
/// <param name="Finishes">The series is complete and all of it is on disk or read, so the last of them is its end.</param>
/// <param name="LastReadAt">UTC. Only set on <see cref="StatsStandingDto.LastRead"/>.</param>
public record SeriesLeftDto(
    int SeriesId, string Title, string? CoverUrl, int Read, int Left, int? EtaSeconds, bool Finishes = false,
    DateTime? LastReadAt = null);

/// <param name="Story">Credited as writer on at least one of the series.</param>
/// <param name="Art">Credited as artist on at least one of the series.</param>
public record CreatorReturnDto(string Name, bool Story, bool Art, int SeriesRead, int ChaptersRead);

/// <param name="Yours">The reader's rating, 1 to 10.</param>
/// <param name="Community">MangaBaka's rating scaled to 0 to 10.</param>
public record RatedSeriesDto(int SeriesId, string Title, string? CoverUrl, double Yours, double Community);

/// <param name="MeanGap">Mean of yours minus community; positive means the reader rates higher.</param>
/// <param name="Rated">Series with both ratings.</param>
/// <param name="Series">The twelve with the widest gap either way.</param>
public record RatingGapDto(double MeanGap, int Rated, IReadOnlyList<RatedSeriesDto> Series);
