namespace Maki.Api.Dtos;

/// <summary>One local day somebody read on. A day they finished no chapter on still counts for its time.</summary>
/// <param name="Chapters">Chapters and whole volumes, as the year grid counts them.</param>
/// <param name="Volumes">
/// Of those, the whole volumes. The bars of the activity timeline leave them out, so a bar is
/// <paramref name="Chapters"/> less this.
/// </param>
/// <param name="Pages">As in <see cref="ActivityTotalsDto.PagesRead"/>, for the one day.</param>
/// <param name="Series">Most chapters first, then most time. At most eight.</param>
/// <param name="SeriesCount">How many series there were in all.</param>
public record ReadingDayDto(
    DateOnly Date,
    int Chapters,
    int Volumes,
    int Seconds,
    int Pages,
    IReadOnlyList<ReadingDaySeriesDto> Series,
    int SeriesCount);

/// <param name="SeriesId">Null once the series has left the library, or when the caller cannot see it.</param>
/// <param name="CoverUrl">Null in the same cases, and while a series has no cover.</param>
public record ReadingDaySeriesDto(int? SeriesId, string Title, string? CoverUrl, int Chapters, int Seconds);

/// <summary>One day with everything on it. All zero and empty when nothing was read.</summary>
/// <param name="Hours">Seconds per local hour, 24 of them. A sitting counts in the hour of its middle.</param>
/// <param name="Notes">What the caller wrote that day, oldest first. Empty when they look at another reader.</param>
public record ReadingDayDetailDto(
    DateOnly Date,
    int Chapters,
    int Volumes,
    int Seconds,
    int Pages,
    IReadOnlyList<int> Hours,
    IReadOnlyList<ReadingDaySeriesDto> Series,
    IReadOnlyList<ReadingDayNoteDto> Notes);

/// <param name="Page">Counted from zero. Null for a note on the whole chapter.</param>
public record ReadingDayNoteDto(
    int Id,
    int SeriesId,
    string SeriesTitle,
    int ChapterId,
    decimal? ChapterNumber,
    int? Volume,
    string? ChapterTitle,
    int? Page,
    string Text,
    DateTime Created);
