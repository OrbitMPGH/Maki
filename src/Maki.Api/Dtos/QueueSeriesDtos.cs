namespace Maki.Api.Dtos;

/// <summary>The active queue as Activity shows it: what runs now, then one entry per series.</summary>
/// <param name="Running">Rows being downloaded, checked or imported, the one that started first at the front.</param>
/// <param name="Series">
/// Every other active row folded by series. Series that also have a row in <paramref name="Running"/> come first,
/// then the rest in the order the workers reach them, then those with nothing left but failed and parked rows.
/// </param>
/// <param name="Total">Series in all; <paramref name="Series"/> stops at <see cref="Services.QueueSeriesList.MaxSeries"/>.</param>
/// <param name="Waiting">Chapters that wait, and the releases Maki cannot count chapters of.</param>
/// <param name="QueueSeconds">Time left for everything that is not held, or null when it cannot be told.</param>
public record QueueSeriesPageDto(
    IReadOnlyList<QueueItemDto> Running, IReadOnlyList<QueueSeriesDto> Series, int Total, int Waiting, double? QueueSeconds);

/// <param name="Ranges">
/// The numbered chapters, neighbours folded together, only the first few. Of the rows that wait, or of the
/// failed and parked ones when nothing waits; so are the counts, titles and sources.
/// </param>
/// <param name="MoreRanges">How many ranges were left out.</param>
/// <param name="Chapters">Chapters, those a volume was taken in place of included.</param>
/// <param name="ChapterTitle">The title of a chapter without a number, when it is the only one.</param>
/// <param name="Releases">Whole releases that name no chapters.</param>
/// <param name="ReleaseTitle">The release's title, when it is all there is.</param>
/// <param name="Volumes">
/// The volumes it downloads in place of chapters, neighbours folded together. Empty when a chapter
/// or another release waits beside them, and for a file whose name gives no volume number.
/// </param>
/// <param name="InPlaceOf">How many chapters those volumes stand for, or 0 without any.</param>
/// <param name="Seconds">Time left until the last chapter is done, or null when it cannot be told or a hold keeps it waiting.</param>
/// <param name="Hold"><c>all</c>, <c>series</c>, <c>disk</c> or <c>source</c> when a pause or a full disk holds every waiting row.</param>
/// <param name="Paused">The series is paused on its own, which Resume lifts.</param>
/// <param name="Wait">Why nothing of the series can start yet, when that is not a hold.</param>
/// <param name="Next">Asked for with Download next, and first in line right now.</param>
/// <param name="Movable">Has a waiting row Maki starts itself. A torrent's turn is up to the download client.</param>
/// <param name="Removable">Chapter rows a remove of the series takes, failed ones included.</param>
/// <param name="Failed">Failed rows, which are not among the counts above unless nothing waits.</param>
/// <param name="Review">Rows parked for an import decision.</param>
public record QueueSeriesDto(
    int SeriesId,
    string Title,
    string? CoverUrl,
    IReadOnlyList<QueueRangeDto> Ranges,
    int MoreRanges,
    int Chapters,
    string? ChapterTitle,
    int Releases,
    string? ReleaseTitle,
    IReadOnlyList<QueueRangeDto> Volumes,
    int InPlaceOf,
    IReadOnlyList<QueueSeriesSourceDto> Sources,
    double? Seconds,
    string? Hold,
    bool Paused,
    QueueSeriesWaitDto? Wait,
    bool Next,
    bool Running,
    bool Movable,
    int Waiting,
    int Removable,
    int Failed,
    int Review);

/// <summary>Chapters <paramref name="From"/> to <paramref name="To"/>, the same number twice for a single one.</summary>
public record QueueRangeDto(decimal From, decimal To);

public record QueueSeriesSourceDto(string Name, int Count);

/// <param name="Kind">
/// <c>resolving</c> while a source is being looked for, <c>rateLimited</c>, <c>earlyAccess</c>, or <c>client</c> for a
/// torrent the download client has not started.
/// </param>
/// <param name="Until">When the first of them can start, for a rate limit and early access.</param>
public record QueueSeriesWaitDto(string Kind, string Source, DateTime? Until);

/// <param name="Moved">How many rows moved up.</param>
/// <param name="Undo">Hand this back to put them where they were.</param>
/// <param name="Resumed">The series was paused and is not any more.</param>
public record QueueNextDto(int Moved, Guid Undo, bool Resumed);

public record QueueNextUndoneDto(int Restored, bool Paused);

public record QueueMoveDto(bool Up);

/// <param name="Removed">How many chapters were taken off the queue.</param>
/// <param name="Undo">Hand this back to queue them again, or null when nothing was removed.</param>
public record QueueSeriesRemovedDto(int Removed, Guid? Undo);

/// <param name="Skipped">Chapters that were queued again, arrived or went away since.</param>
public record QueueSeriesRestoredDto(int Restored, int Skipped);

/// <summary>One series' latest finished downloads.</summary>
/// <param name="Chapters">Chapters in the run; 0 for a release.</param>
/// <param name="ReleaseTitle">The release's title when it was one.</param>
/// <param name="ReadChapterId">The series' first unread chapter for whoever asks, or null when all are read.</param>
public record QueueFinishedDto(
    int SeriesId,
    string Title,
    string? CoverUrl,
    IReadOnlyList<QueueRangeDto> Ranges,
    int MoreRanges,
    int Chapters,
    string? ChapterTitle,
    string? ReleaseTitle,
    DateTime FinishedAt,
    int? ReadChapterId);

/// <summary>What an empty queue has to say.</summary>
/// <param name="LastCheckAt">When a series was last checked for new chapters.</param>
/// <param name="NextCheckAt">When the next one is due, or null when none is.</param>
/// <param name="Missing">Wanted chapters without a file.</param>
public record QueueIdleDto(DateTime? LastCheckAt, DateTime? NextCheckAt, int Missing);
