namespace Maki.Data.Identity;

public class UserSeriesState : IUserOwned {
    public int Id { get; set; }
    public int UserId { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public DateTime? AddedToLibraryAtUtc { get; set; }
    public string? AddedFrom { get; set; }
    public double? Rating { get; set; }
    public double? ProvisionalRating { get; set; }
    public DateTime? ProvisionalRatedAt { get; set; }
    public string? RatingBreakdownJson { get; set; }
    public double? ProvisionalAtChapter { get; set; }
    public RatingCheckpoints PendingRatingCheckpoint { get; set; }
    public RatingCheckpoints RatingCheckpointsSeen { get; set; }
    public DateTime? LastRatingCheckpointAt { get; set; }
    public int RatingPromptDismissals { get; set; }
    public string? ReaderPrefsJson { get; set; }
    public int? ReadingProfileId { get; set; }
    public int? ReaderPageWidth { get; set; }
    public SeriesNotificationMode NotificationMode { get; set; }
    public DateTime? HiddenFromHomeAt { get; set; }
    public double? AnimeResumeDismissedAt { get; set; }
    public double? AnimeWatchPendingTo { get; set; }
    public DateTime? ArchiveHintDismissedAt { get; set; }
    public DateTime? RateHintDismissedAt { get; set; }
    public DateTime? CompleteHintDismissedAt { get; set; }
    public ReadingStatus Status { get; set; }
    public DateTime? StatusChangedAt { get; set; }
    public bool StatusAuto { get; set; }
    public DateTime UpdatedAt { get; set; }
}
