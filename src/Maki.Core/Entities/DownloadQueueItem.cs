namespace Maki.Core.Entities;

public enum DownloadOrigin {
    Unknown = 0,
    Manual = 1,
    SmartDownload = 2,
    MonitorRefresh = 3,
    RequestApproval = 4,
    HealthRepair = 5,
    Upgrade = 6,
    // No "Retry" member: retrying reuses the original row rather than enqueueing a new one, so a
    // retried automatic download keeps its origin and still reports when it finally succeeds.
}

public enum QueuePriority { High = -1, Normal = 0, Low = 1 }
public static class QueuePriorities {
    public static QueuePriority For(DownloadOrigin origin, bool bulk) => origin switch {
        DownloadOrigin.MonitorRefresh or DownloadOrigin.SmartDownload => QueuePriority.High,
        DownloadOrigin.Manual => bulk ? QueuePriority.Low : QueuePriority.High,
        DownloadOrigin.Upgrade => QueuePriority.Low,
        _ => QueuePriority.Normal,
    };
}

public class DownloadQueueItem {
    public int Id { get; set; }
    public int? HealthOperationId { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public int? ChapterId { get; set; }
    public Chapter? Chapter { get; set; }
    public int? ActiveChapterId { get; private set; }
    public int? SourceMappingId { get; set; }
    public SourceMapping? SourceMapping { get; set; }
    public int? PreferredMappingId { get; set; }
    public string? SourceChapterId { get; set; }
    public AcquisitionProtocol Protocol { get; set; } = AcquisitionProtocol.Scraper;
    public string? ReleaseInfoJson { get; set; }
    public string? Title { get; set; }
    public QueueStatus Status { get; set; } = QueueStatus.Queued;
    public int PagesTotal { get; set; }
    public int PagesDone { get; set; }
    public int RetryCount { get; set; }
    public string? ErrorKey { get; set; }
    public string? ErrorParamsJson { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime QueuedAt { get; set; }
    public DateTime? NextAttempt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int SortOrder { get; set; }
    public DownloadOrigin Origin { get; set; }
    public QueuePriority Priority { get; set; }
    public DateTime? StartedAt { get; set; }
    public int? QueuedByUserId { get; set; }
    public bool IsAutomatic => Origin is
        DownloadOrigin.SmartDownload or DownloadOrigin.MonitorRefresh or DownloadOrigin.RequestApproval or
        DownloadOrigin.Upgrade;
    public string? UpgradeInfoJson { get; set; }
    public DateTime? ClientRemovalPendingAt { get; set; }
    public string? ClientRemovalMode { get; set; }
    public bool ClientRemovalDeleteData { get; set; }
    public string? ClientRemovalClient { get; set; }
    public DateTime? ClientRemovedAt { get; set; }
    public DateTime? LastProgressAt { get; set; }
    public DateTime? LastPeerSeenAt { get; set; }
    public void SetError(string key, object? args = null, string? detail = null) {
        ErrorKey = key;
        ErrorParamsJson = args is null ? null : JsonSerializer.Serialize(args);
        ErrorMessage = detail;
    }

    public void SetRawError(string? message) {
        ErrorKey = null;
        ErrorParamsJson = null;
        ErrorMessage = message;
    }

    public void ClearError() {
        ErrorKey = null;
        ErrorParamsJson = null;
        ErrorMessage = null;
    }
}
