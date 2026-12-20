namespace Maki.Api.Dtos;

public record SeriesRequestDto(
    int Id, string Kind, string Status, int UserId, string RequestedBy, string? MetadataProviderId, int? SeriesId, string Title,
    string? CoverUrl, int? Year, decimal? ChapterStart, decimal? ChapterEnd, string? Note, DateTime Created, DateTime? ResolvedAt,
    string? ResolvedBy, string? ResolutionNote, int? QueuedCount, DateTime? EditedAt, string? EditedBy,
    decimal? OriginalChapterStart, decimal? OriginalChapterEnd) {
    public static SeriesRequestDto FromEntity(SeriesRequest r, string requestedBy, string? resolvedBy, string? editedBy) =>
        new(r.Id,
            r.Kind.ToString(),
            r.Status.ToString(),
            r.UserId,
            requestedBy,
            r.MetadataProviderId,
            r.SeriesId,
            r.Title,
            r.CoverUrl,
            r.Year,
            r.ChapterStart,
            r.ChapterEnd,
            r.Note,
            r.Created,
            r.ResolvedAt,
            resolvedBy,
            r.ResolutionNote,
            r.QueuedCount,
            r.EditedAt,
            editedBy,
            // Only meaningful once edited — null is a legitimate bound, so the flag is EditedAt.
            r.EditedAt is null ? null : r.OriginalChapterStart,
            r.EditedAt is null ? null : r.OriginalChapterEnd);
}

public record CreateSeriesRequestBody(
    string Kind, string? MetadataProviderId = null, int? SeriesId = null, decimal? ChapterStart = null,
    decimal? ChapterEnd = null, string? Note = null);

public record ApproveSeriesRequestBody(int? RootFolderId = null, string? MonitorNewItems = null, string? Note = null);
public record RejectSeriesRequestBody(string? Note = null);
public record EditSeriesRequestBody(decimal? ChapterStart = null, decimal? ChapterEnd = null);
