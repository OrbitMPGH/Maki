namespace Maki.Core.Entities;

public enum NotificationType { Discord = 0, Webhook = 1, Telegram = 2, Notifiarr = 3, Ntfy = 4, Gotify = 5, Pushover = 6, Apprise = 7, SlackWebhook = 8 }
public class Notification {
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public NotificationType Type { get; set; }
    public string ConfigJson { get; set; } = "{}";
    public bool Enabled { get; set; } = true;
    // Per-event toggles.
    public bool OnChapterDownloaded { get; set; }
    public bool OnDownloadFailed { get; set; }
    public bool OnNewChapterAvailable { get; set; }
    public bool OnImportCompleted { get; set; }
    public bool OnHealthIssue { get; set; }
    public bool OnUpdateAvailable { get; set; }
    public bool OnSeriesAdded { get; set; }
    public bool OnSeriesRemoved { get; set; }
    public bool OnRequestSubmitted { get; set; }
    public bool OnRequestResolved { get; set; }
    public bool OnManualMatchNeeded { get; set; }
    public bool OnSeriesStatusChanged { get; set; }
    public bool OnSeriesArchived { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public int ConsecutiveFailures { get; set; }
    public ICollection<NotificationTag> Tags { get; set; } = [];
}
