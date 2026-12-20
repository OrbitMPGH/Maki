namespace Maki.Core.Entities;

public enum SeriesRequestKind { NewSeries = 0, Chapters = 1 }
public enum SeriesRequestStatus { Pending = 0, Approved = 1, Rejected = 2, Processing = 3 }
public class SeriesRequest : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public SeriesRequestKind Kind { get; set; }
    public SeriesRequestStatus Status { get; set; }
    public string? MetadataProviderId { get; set; }
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public DateTime? ApprovalClaimedAtUtc { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? CoverUrl { get; set; }
    public int? Year { get; set; }
    public decimal? ChapterStart { get; set; }
    public decimal? ChapterEnd { get; set; }
    public string? Note { get; set; }
    public const int NoteMaxLength = 1000;
    public DateTime Created { get; set; }
    public DateTime? EditedAt { get; set; }
    public int? EditedByUserId { get; set; }
    public decimal? OriginalChapterStart { get; set; }
    public decimal? OriginalChapterEnd { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public int? ResolvedByUserId { get; set; }
    public string? ResolutionNote { get; set; }
    public int? QueuedCount { get; set; }
}
