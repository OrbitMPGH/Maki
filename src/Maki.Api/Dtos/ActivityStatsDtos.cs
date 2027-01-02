namespace Maki.Api.Dtos;

public record ActivityTotalsDto(
    int ChaptersRead,
    int VolumesRead,
    int ChaptersDownloaded,
    int SeriesAdded,
    int SeriesRemoved,
    int SeriesFinished,
    int SeriesDropped,
    /// <summary>
    /// Active seconds in the built-in reader. Kavita reports what was read, never for how long,
    /// so this counts reading done here and nothing else — it is legitimately zero for somebody
    /// whose whole history came in over the Kavita pass.
    /// </summary>
    int ReadingSeconds,
    /// <summary>
    /// Local dates in the window on which anything was read: a finished chapter or volume, or reading
    /// time logged by the built-in reader. Read events count too, so a Kavita-only user still gets a
    /// number. Matches the days Home's streak and week grid count.
    /// </summary>
    int DaysActive,
    /// <summary>
    /// Pages turned in the built-in reader: a finished chapter counts all its pages, one in progress
    /// counts up to its current page. Kavita imports carry no page count and add nothing.
    /// </summary>
    int PagesRead,
    /// <summary>Series whose first genuine read (not an import, not a watched mark) fell in the window.</summary>
    int SeriesStarted);

/// <summary>One point of the activity timeline. Bucket is "yyyy-MM" or "yyyy-MM-dd" (local time).</summary>
public record ActivityTimelinePointDto(
    string Bucket,
    int ChaptersRead,
    int ChaptersDownloaded,
    int SeriesAdded,
    /// <summary>Zero for a Kavita-only history, same caveat as <see cref="ActivityTotalsDto.ReadingSeconds"/>.</summary>
    int ReadingSeconds);

/// <param name="Seconds">Time read in the same window, 0 when none was recorded.</param>
public record ActivitySeriesStatDto(int? SeriesId, string Title, int Count, string? CoverUrl, int Seconds = 0);

/// <summary>
/// Time spent on one series. Kept apart from <see cref="ActivitySeriesStatDto"/> rather than
/// bolted onto it: the two rank differently (a long webtoon binge beats a slim volume on
/// chapters and loses on minutes) and only one of them can be built from Kavita's numbers.
/// </summary>
/// <param name="Count">Chapters and volumes finished in the same window.</param>
public record ActivitySeriesTimeDto(int? SeriesId, string Title, int Seconds, string? CoverUrl, int Count = 0);

public record ActivityWeightedNameDto(string Name, int Weight);

/// <summary>
/// CoverUrl is null for a series that has since been removed unless its removal snapshot preserved
/// the provider cover. ProviderId is populated for removed series that can open in Discover.
/// </summary>
public record ActivitySeriesEventDto(
    int? SeriesId, string Title, DateTime At, string? CoverUrl, string? ProviderId);

/// <summary>A series the reader set to Dropped in the window. <c>LastProgressAt</c> is the last read.</summary>
public record ActivityDroppedSeriesDto(
    int? SeriesId, string Title, DateTime LastProgressAt, double MaxChapter, string? CoverUrl, DateTime DroppedAt);

public record ActivityStatsDto(
    DateOnly From,
    DateOnly To,
    bool ReadTrackingAvailable,
    ActivityTotalsDto Totals,
    IReadOnlyList<ActivityTimelinePointDto> Timeline,
    IReadOnlyList<ActivitySeriesStatDto> TopRead,
    IReadOnlyList<ActivitySeriesStatDto> LeastRead,
    IReadOnlyList<ActivityWeightedNameDto> TopGenres,
    IReadOnlyList<ActivityWeightedNameDto> TopTags,
    IReadOnlyList<ActivitySeriesEventDto> Finished,
    IReadOnlyList<ActivitySeriesEventDto> Added,
    IReadOnlyList<ActivitySeriesEventDto> Removed,
    IReadOnlyList<ActivityDroppedSeriesDto> Dropped,
    IReadOnlyList<ActivitySeriesTimeDto> TopByTime);
