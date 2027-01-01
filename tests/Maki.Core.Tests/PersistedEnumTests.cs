using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Security;

namespace Maki.Core.Tests;

public class PersistedEnumTests
{
    // Stored as integers (inbox rows, notification connections, per-series modes,
    // AspNetUsers.Permissions). Renumbering or reusing a value silently rewrites every stored row.
    // Append new members; never change an existing value.
    public static TheoryData<Type, string> Pinned => new()
    {
        { typeof(InboxEventType), "Unknown=0, NewChapterAvailable=1, SmartDownloadQueued=2, ChapterDownloaded=3, DownloadFailed=4, AchievementUnlocked=5, LevelUp=6, RequestSubmitted=7, RequestApproved=8, RequestRejected=9, RequestEdited=10, HealthIssue=11, UpdateAvailable=12, ImportFinished=13, BackupFinished=14, SourceMatchFinished=15, ImportListFinished=16, FollowedCreatorRelease=17, ChapterUpgraded=18, UpgradeRestoreFailed=19, TorrentProposalPending=20, VolumeUpgraded=21, AccountSecurity=22, SeriesStatusChanged=23, CustomSourceUpdated=24, NoteReply=25, ChapterDelisted=26, NewRelatedWork=27, UpscalingGpuFound=28, DiscoverWeekly=29, RewindReady=30" },
        { typeof(NotificationType), "Discord=0, Webhook=1, Telegram=2, Notifiarr=3, Ntfy=4, Gotify=5, Pushover=6, Apprise=7, SlackWebhook=8" },
        { typeof(SeriesNotificationMode), "Default=0, All=1, Reading=2, Muted=3" },
        { typeof(WeeklyIssueOutcome), "Published=1, InsufficientSignals=2, NoMatches=3" },
        { typeof(WeeklyPickSource), "FocusOutside=1, ShelfBelow=2, Wildcard=3, FocusInside=4" },
        { typeof(SourceSearchOutcome), "NoMatch=0, NearMiss=1, Failed=2" },
        { typeof(MakiPermission), "None=0, Admin=1, AddSeries=2, DeleteSeries=4, DownloadChapters=8, ManageDownloadQueue=16, ManageSources=32, EditMetadata=64, ManageTags=128, ChangeContentRating=256, UseTrackers=512, UseOpds=1024, ImportLibrary=2048, ArchiveSeries=4096" },
    };

    [Theory]
    [MemberData(nameof(Pinned))]
    public void Stored_enum_values_never_change(Type type, string pinned)
    {
        var actual = Enum.GetValues(type).Cast<object>()
            .Select(v => $"{Enum.GetName(type, v)}={Convert.ToInt64(v)}");

        Assert.Equal(pinned.Split(", "), actual);
    }
}
