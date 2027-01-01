namespace Maki.Core.Inbox;

/// <summary>
/// What an in-app notification is about. Deliberately a separate enum from
/// <c>NotificationEventType</c>, which belongs to the outbound Discord/webhook pipeline: that one is
/// instance-wide and its subscribers are chat channels, so pushing achievements and level-ups through
/// it would bury the download reports it exists for.
/// <para>
/// Values persist in <c>UserNotifications.Type</c> and double as the keys of a user's per-event
/// preference spec. Append only — never renumber and never reuse a retired value, same discipline as
/// <c>MakiPermission</c> and <c>UserAchievement.Key</c>, or somebody's stored preferences start
/// pointing at a different event.
/// </para>
/// </summary>
public enum InboxEventType
{
    /// <summary>Never raised. A row that reads as this came from a build that knew a value this one
    /// does not, and is rendered as a plain message rather than mapped to the wrong icon.</summary>
    Unknown = 0,

    NewChapterAvailable = 1,

    /// <summary>No longer raised: the batch summary (<see cref="ChapterDownloaded"/>) covers Smart's
    /// top-ups. Kept so older rows still render.</summary>
    SmartDownloadQueued = 2,

    ChapterDownloaded = 3,
    DownloadFailed = 4,
    AchievementUnlocked = 5,
    LevelUp = 6,
    RequestSubmitted = 7,
    RequestApproved = 8,
    RequestRejected = 9,
    RequestEdited = 10,
    HealthIssue = 11,
    UpdateAvailable = 12,
    ImportFinished = 13,
    BackupFinished = 14,
    SourceMatchFinished = 15,
    ImportListFinished = 16,

    /// <summary>A creator or studio the user follows has a new series in the catalogue.</summary>
    FollowedCreatorRelease = 17,

    ChapterUpgraded = 18,

    /// <summary>An upgrade's overwrite failed and left the library file changed, and the original could not be
    /// put back from the trash, where it is kept (<see cref="InboxEventTypes.UpgradeRestoreFailedKey"/>).</summary>
    UpgradeRestoreFailed = 19,
    TorrentProposalPending = 20,
    VolumeUpgraded = 21,

    /// <summary>Something changed how the account signs in, such as a single sign-on login being linked.</summary>
    AccountSecurity = 22,

    /// <summary>A series' publication status changed, for example from ongoing to completed.</summary>
    SeriesStatusChanged = 23,

    /// <summary>A repository's update of a custom source was applied without asking.</summary>
    CustomSourceUpdated = 24,

    /// <summary>Someone replied in a shared note thread the user wrote in.</summary>
    NoteReply = 25,

    /// <summary>A refresh found downloaded chapters that no enabled source lists any more.</summary>
    ChapterDelisted = 26,

    /// <summary>MangaBaka lists a new sequel, prequel, spin-off, side story or main story of a library series.</summary>
    NewRelatedWork = 27,

    /// <summary>An Intel GPU turned up that the finished upscaling setup did not use. Once per GPU.</summary>
    UpscalingGpuFound = 28,

    /// <summary>The reader's Discover Weekly picks for a new week are ready. Off unless turned on.</summary>
    DiscoverWeekly = 29,

    /// <summary>The reader's Rewind of the month, or of the year, that just ended can be played.</summary>
    RewindReady = 30,
}

/// <summary>
/// Which events only ever go to admins. Used twice: the resolver refuses to widen them, and the
/// settings UI hides their toggles from users who could never receive them anyway.
/// </summary>
public static class InboxEventTypes
{
    /// <summary>The message key <see cref="InboxEventType.UpgradeRestoreFailed"/> rows are raised with.</summary>
    public const string UpgradeRestoreFailedKey = "inbox.upgrade.restoreFailed";

    /// <summary>One chapter arrived; the row carries its id.</summary>
    public const string ChapterDownloadedKey = "inbox.chapter.downloaded";

    /// <summary>A run of one series' chapters arrived. The row names the series only.</summary>
    public const string ChaptersDownloadedKey = "inbox.chapters.downloaded";

    /// <summary>A finished Rewind. Its row names the most read series, or none.</summary>
    public const string RewindKey = "inbox.rewind";

    public static readonly InboxEventType[] All = Enum.GetValues<InboxEventType>()
        .Where(t => t != InboxEventType.Unknown)
        .ToArray();

    public static bool IsAdminOnly(InboxEventType type) => type is
        InboxEventType.HealthIssue or
        InboxEventType.UpdateAvailable or
        InboxEventType.ImportFinished or
        InboxEventType.BackupFinished or
        InboxEventType.RequestSubmitted or
        InboxEventType.UpgradeRestoreFailed or
        InboxEventType.CustomSourceUpdated or
        InboxEventType.UpscalingGpuFound;

    /// <summary>
    /// Events that report the instance failing rather than the series being interesting. A reader's
    /// per-series notification mode may silence these for <em>them</em>, but never for an admin:
    /// muting a series is a reading preference, and somebody has to be told the downloads are
    /// broken. See <c>InboxService.FilterBySeriesModeAsync</c>, the only consumer.
    /// <para>
    /// Not the same question as <see cref="IsAdminOnly"/>, which is about who may ever see a type at
    /// all. A failed download is a reader's business too — it is their chapter that did not arrive.
    /// </para>
    /// </summary>
    public static bool IsOperational(InboxEventType type) =>
        type is InboxEventType.DownloadFailed or InboxEventType.UpgradeRestoreFailed or InboxEventType.HealthIssue;

    /// <summary>
    /// Events that are off unless the user turns them on. A finished source match already redraws
    /// the series' Sources card live, so an inbox row for it is a second copy of something the user
    /// is looking at. A backup is plumbing: one lands on every upgrade with a migration, and in the
    /// bell they crowd out the chapters the bell is for. Settings > System lists every backup.
    /// Discover Weekly is something the reader goes to on their own schedule; a weekly nudge is opt-in.
    /// <para>
    /// Only reaches a user with no stored value for the type; anyone who saved their preferences
    /// before a type joined this list keeps the value they saved.
    /// </para>
    /// </summary>
    public static bool DefaultsOff(InboxEventType type) =>
        type is InboxEventType.SourceMatchFinished or InboxEventType.BackupFinished
            or InboxEventType.DiscoverWeekly;

    /// <summary>
    /// Events a stored preference can never switch off. An alert that a password, second factor or
    /// key changed is only useful if it still arrives for the person whose session was hijacked, who
    /// may be the one who opted out of everything else.
    /// </summary>
    public static bool IsMandatory(InboxEventType type) => type is InboxEventType.AccountSecurity;

    /// <summary>The camelCase name a preference spec and the API use for a type.</summary>
    public static string Key(InboxEventType type)
    {
        var name = type.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}
