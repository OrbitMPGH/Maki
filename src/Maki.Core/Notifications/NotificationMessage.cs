namespace Maki.Core.Notifications;

public enum NotificationEventType
{
    Test, ChapterDownloaded, DownloadFailed, NewChapterAvailable, ImportCompleted,
    HealthIssue, UpdateAvailable, SeriesAdded, SeriesRemoved, RequestSubmitted,
    RequestResolved, ManualMatchNeeded, SeriesStatusChanged, SeriesArchived,
}

public enum NotificationLevel { Info, Warning, Error }

public record NotificationMessage(
    NotificationEventType EventType,
    string Title,
    string Body,
    NotificationLevel Level = NotificationLevel.Info,
    string? SeriesTitle = null,
    int? SeriesId = null,
    string? ChapterNumber = null,
    string? Url = null,
    string SeriesLabel = "Series",
    string ChapterLabel = "Chapter",
    IReadOnlyCollection<int>? SeriesTagIds = null);
