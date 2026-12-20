namespace Maki.Core.Inbox;

public enum InboxEventType {
    Unknown = 0, NewChapterAvailable = 1, SmartDownloadQueued = 2, ChapterDownloaded = 3, DownloadFailed = 4,
    AchievementUnlocked = 5, LevelUp = 6, RequestSubmitted = 7, RequestApproved = 8, RequestRejected = 9, RequestEdited = 10,
    HealthIssue = 11, UpdateAvailable = 12, ImportFinished = 13, BackupFinished = 14, SourceMatchFinished = 15,
    ImportListFinished = 16, FollowedCreatorRelease = 17, ChapterUpgraded = 18, UpgradeRestoreFailed = 19,
    TorrentProposalPending = 20, VolumeUpgraded = 21, AccountSecurity = 22, SeriesStatusChanged = 23, CustomSourceUpdated = 24,
    NoteReply = 25, ChapterDelisted = 26, NewRelatedWork = 27, UpscalingGpuFound = 28, DiscoverWeekly = 29}
public static class InboxEventTypes {
    public const string UpgradeRestoreFailedKey = "inbox.upgrade.restoreFailed";
    public static readonly InboxEventType[] All = Enum.GetValues<InboxEventType>().Where(t => t != InboxEventType.Unknown).ToArray();
    public static bool IsAdminOnly(InboxEventType type) => type is
        InboxEventType.HealthIssue or
        InboxEventType.UpdateAvailable or
        InboxEventType.ImportFinished or
        InboxEventType.BackupFinished or
        InboxEventType.RequestSubmitted or
        InboxEventType.UpgradeRestoreFailed or
        InboxEventType.CustomSourceUpdated or
        InboxEventType.UpscalingGpuFound;
    public static bool IsOperational(InboxEventType type) =>
        type is InboxEventType.DownloadFailed or InboxEventType.UpgradeRestoreFailed;
    public static bool DefaultsOff(InboxEventType type) =>
        type is InboxEventType.SourceMatchFinished or InboxEventType.BackupFinished
            or InboxEventType.DiscoverWeekly;
    public static bool IsMandatory(InboxEventType type) => type is InboxEventType.AccountSecurity;
    public static string Key(InboxEventType type) {
        var name = type.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}
