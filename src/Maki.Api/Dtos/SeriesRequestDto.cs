using Maki.Core.Entities;

namespace Maki.Api.Dtos;

/// <summary>
/// A request as the Requests page renders it. For an admin <see cref="UserId"/>, <see cref="RequestedBy"/>,
/// <see cref="Note"/> and <see cref="Created"/> are those of the first person; for anybody else always
/// their own, whoever asked first.
/// </summary>
/// <param name="ReturnsAt">When a request kept for later comes back. Null for any other.</param>
/// <param name="Type">From the local catalogue, like the four after it. Null without the catalogue, or when the series is not in it.</param>
/// <param name="Synopsis">Plain text, at most 400 characters. Also null for a member whose content rating limit is below the series.</param>
/// <param name="PublicationStatus">A <see cref="SeriesStatus"/>.</param>
/// <param name="Have">Chapters in the range on disk. Null, like the three after it, without a series the caller can open.</param>
/// <param name="Wanted">Chapters in the range on disk or still to come, queued ones included, so the request is done when <see cref="Have"/> reaches it.</param>
/// <param name="Waiting">Of the missing ones, those in the download queue.</param>
/// <param name="FirstChapterId">The first chapter in the range that can be read. Null while there is none.</param>
/// <param name="People">Everybody on the request, in the order they asked. Holds only the caller for anybody but an admin.</param>
/// <param name="Others">How many people besides the caller are on it.</param>
/// <param name="Mine">The caller is one of its people.</param>
public record SeriesRequestDto(
    int Id,
    string Kind,
    string Status,
    int UserId,
    string RequestedBy,
    string? MetadataProviderId,
    int? SeriesId,
    string Title,
    string? CoverUrl,
    int? Year,
    decimal? ChapterStart,
    decimal? ChapterEnd,
    string? Note,
    DateTime Created,
    DateTime? ResolvedAt,
    string? ResolvedBy,
    string? ResolutionNote,
    int? QueuedCount,
    DateTime? EditedAt,
    string? EditedBy,
    decimal? OriginalChapterStart,
    decimal? OriginalChapterEnd,
    DateTime? ReturnsAt,
    string? Type,
    string? Synopsis,
    string? PublicationStatus,
    int? ChapterCount,
    string? ContentRating,
    int? Have,
    int? Wanted,
    int? Waiting,
    int? FirstChapterId,
    IReadOnlyList<RequestPersonDto> People,
    int Others,
    bool Mine)
{
    /// <summary>The number of <see cref="FirstChapterId"/>. Null for a one-shot. Only on the list.</summary>
    public decimal? FirstChapterNumber { get; init; }

    /// <summary>
    /// Of the chapters still missing, those released after the request was answered. Nobody asked for
    /// them, so an ongoing series is not unfinished again with every new chapter. Only on the list.
    /// </summary>
    public int Newer { get; init; }

    /// <summary>
    /// The series is in a folder the caller can't open. <see cref="SeriesId"/> and <see cref="QueuedCount"/>
    /// are then null, as if there were none.
    /// </summary>
    public bool Hidden { get; init; }
}

/// <summary>
/// That somebody else asked for a series, and since when. Who and why stay with the admins, and how many
/// with those who are on it.
/// </summary>
public record AskedForDto(string ProviderId, DateTime Asked);

/// <summary>One person who asked, for admins and for that person.</summary>
public record RequestPersonDto(int Id, string Name, string? Note, DateTime Created);

/// <summary>
/// What the client asks for. The title/cover/year snapshot is deliberately *not* taken from here —
/// the server resolves it from the metadata provider or the series row, so an admin approving a
/// request is looking at what was actually asked for rather than at text a client supplied.
/// </summary>
/// <param name="Kind">"NewSeries" or "Chapters".</param>
public record CreateSeriesRequestBody(
    string Kind,
    string? MetadataProviderId = null,
    int? SeriesId = null,
    decimal? ChapterStart = null,
    decimal? ChapterEnd = null,
    string? Note = null);

/// <summary>
/// <c>RootFolderId</c> is required for a <see cref="SeriesRequestKind.NewSeries"/> approval — where
/// a series lives is an admin's call, not the requester's, since a requester may not even be able to
/// see every root folder.
/// </summary>
/// <param name="Seen">
/// The range the admin was looking at. The approval is refused when it has changed since. Null skips the check.
/// </param>
public record ApproveSeriesRequestBody(
    int? RootFolderId = null,
    string? MonitorNewItems = null,
    string? Note = null,
    SeenRange? Seen = null);

public record SeenRange(decimal? ChapterStart = null, decimal? ChapterEnd = null);

public record RejectSeriesRequestBody(string? Note = null);

/// <summary>What a no says for each ready-made reason, before the admin changes it.</summary>
public record RequestReasonsDto(string OnlyRaws, string NoRoom, string NotForUs, string HaveIt);

/// <summary>
/// An admin narrowing (or widening) what a pending request asks for — "1 to latest" trimmed to the
/// first ten. Both bounds are sent every time, so clearing one back to "unbounded" is expressible;
/// a partial update could not say "remove the upper bound" without a tri-state.
/// </summary>
public record EditSeriesRequestBody(decimal? ChapterStart = null, decimal? ChapterEnd = null);
