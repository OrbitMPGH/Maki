using Maki.Core.Inbox; using Maki.Core.Notifications;
namespace Maki.Api.Tests;
public class DownloadBatchNotifierTests : IDisposable {
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly RecordingNotifications _notifications = new();
    private readonly RecordingInbox _inbox = new();
    private readonly StoppedClock _clock = new(T0);
    private readonly QueueLiveness _queue = new();
    private readonly DownloadBatchNotifier _batches;
    public DownloadBatchNotifierTests() => _batches = new DownloadBatchNotifier(_notifications, _inbox, new TestLocalizer(), new TestUserLocaleResolver(), _clock, NullLogger<DownloadBatchNotifier>.Instance, _queue);
    private sealed class QueueLiveness : IDownloadQueueLiveness {
        public HashSet<int> Active { get; } = [];
        public Task<IReadOnlySet<int>> StillActiveAsync(IReadOnlyCollection<int> queueItemIds, CancellationToken ct = default) => Task.FromResult<IReadOnlySet<int>>(queueItemIds.Where(Active.Contains).ToHashSet());
    }
    public void Dispose() => _batches.Dispose();
    private List<(NotificationEventType Type, NotificationMessage Message)> Sent => _notifications.Sent;
    [Fact] public async Task Upgrades_and_downloads_of_one_series_are_summarized_apart() {
        await _batches.QueuedAsync(1, "Berserk", [1, 2], DownloadOrigin.Upgrade); await _batches.QueuedAsync(1, "Berserk", [3, 4], DownloadOrigin.SmartDownload); var queuedPings = Sent.Count;
        Assert.True(await _batches.CompletedAsync(1, 3)); Assert.True(await _batches.CompletedAsync(1, 4)); Assert.Equal(queuedPings + 1, Sent.Count); Assert.Contains("notify.downloads.complete.title", Sent[^1].Message.Title);
        Assert.True(await _batches.CompletedAsync(1, 1)); Assert.True(await _batches.CompletedAsync(1, 2)); Assert.Equal(queuedPings + 1, Sent.Count); Assert.Contains(_inbox.RaisedForSeries, r => r.Message.Key == "inbox.upgrade.batch");
    }
    [Fact] public async Task A_batch_announces_once_at_the_start_and_once_when_every_chapter_is_done() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11, 12]); Assert.Single(Sent); Assert.Equal("en:notify.downloads.queued.title", Sent[0].Message.Title); Assert.Contains("notify.downloads.queued.body", Sent[0].Message.Body);
        Assert.Contains("count=3", Sent[0].Message.Body); Assert.True(await _batches.CompletedAsync(1, 10)); Assert.True(await _batches.CompletedAsync(1, 11)); Assert.Single(Sent); Assert.True(await _batches.CompletedAsync(1, 12));
        Assert.Equal(2, Sent.Count); Assert.Equal("en:notify.downloads.complete.title", Sent[1].Message.Title); Assert.Equal(NotificationEventType.ChapterDownloaded, Sent[1].Type); Assert.Contains("count=3", Sent[1].Message.Body);
        Assert.Contains("queued=3", Sent[1].Message.Body);
    }
    [Fact] public async Task Failures_are_counted_into_the_summary_instead_of_pinging_per_chapter() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11]); Sent.Clear(); Assert.True(await _batches.FailedAsync(1, 10, "error.download.noPages")); Assert.Empty(Sent); Assert.True(await _batches.CompletedAsync(1, 11));
        var summary = Assert.Single(Sent); Assert.Equal(NotificationEventType.DownloadFailed, summary.Type); Assert.Equal(NotificationLevel.Warning, summary.Message.Level); Assert.Contains("completed=1", summary.Message.Body);
        Assert.Contains("failed=1", summary.Message.Body); Assert.Contains("queued=2", summary.Message.Body); Assert.Contains("error.download.noPages", summary.Message.Body);
    }
    [Fact] public async Task A_batch_where_everything_failed_is_an_error_not_a_warning() { await _batches.QueuedAsync(1, "Berserk", [10, 11]); await _batches.FailedAsync(1, 10, "error.download.unexpected"); await _batches.FailedAsync(1, 11, "error.download.unexpected"); Assert.Equal(NotificationLevel.Error, Sent[^1].Message.Level); }
    [Fact] public async Task A_manual_run_reaches_the_connections_but_never_the_inbox() { await _batches.QueuedAsync(1, "Berserk", [10, 11], DownloadOrigin.Manual); await _batches.CompletedAsync(1, 10); await _batches.CompletedAsync(1, 11); Assert.Equal(2, Sent.Count); Assert.Empty(_inbox.RaisedForSeries); }
    [Fact] public async Task An_untagged_run_is_treated_as_manual() { await _batches.QueuedAsync(1, "Berserk", [10, 11]); await _batches.CompletedAsync(1, 10); await _batches.CompletedAsync(1, 11); Assert.Empty(_inbox.RaisedForSeries); }
    [Fact] public async Task Smart_download_announces_only_the_completion() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11], DownloadOrigin.SmartDownload); Assert.Empty(_inbox.RaisedForSeries); Assert.Empty(Sent); await _batches.CompletedAsync(1, 10); await _batches.CompletedAsync(1, 11);
        var summary = Assert.Single(_inbox.RaisedForSeries); Assert.Equal(InboxEventType.ChapterDownloaded, summary.Type); Assert.Equal("inbox.chapters.downloaded", summary.Message.Key); Assert.Equal(2, summary.Message.Params?["count"]);
        Assert.Equal("en:notify.downloads.complete.title", Assert.Single(Sent).Message.Title);
    }
    [Fact] public async Task A_monitor_refresh_summarizes_without_a_second_queued_ping() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11], DownloadOrigin.MonitorRefresh, announce: false); Assert.Empty(_inbox.RaisedForSeries); await _batches.CompletedAsync(1, 10); await _batches.CompletedAsync(1, 11);
        var summary = Assert.Single(_inbox.RaisedForSeries); Assert.Equal(InboxEventType.ChapterDownloaded, summary.Type);
    }
    [Fact] public async Task An_automatic_run_that_lost_chapters_raises_a_failure_in_the_inbox() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11], DownloadOrigin.RequestApproval); _inbox.RaisedForSeries.Clear(); await _batches.FailedAsync(1, 10, "error.download.noPages"); await _batches.CompletedAsync(1, 11);
        var raised = Assert.Single(_inbox.RaisedForSeries); Assert.Equal(InboxEventType.DownloadFailed, raised.Type); Assert.Equal(NotificationLevel.Warning, raised.Message.Level);
        Assert.Equal("inbox.downloads.finishedWithErrors", raised.Message.Key); Assert.Equal("error.download.noPages", raised.Message.Params?["error"]);
    }
    [Fact] public async Task A_single_chapter_opens_no_batch_so_it_still_notifies_per_chapter() { await _batches.QueuedAsync(1, "Berserk", [10]); Assert.Empty(Sent); Assert.False(await _batches.CompletedAsync(1, 10)); }
    [Fact] public async Task Items_outside_any_batch_are_not_claimed() { await _batches.QueuedAsync(1, "Berserk", [10, 11]); Assert.False(await _batches.CompletedAsync(1, 99)); Assert.False(await _batches.CompletedAsync(2, 10)); }
    [Fact] public async Task Chapters_added_mid_batch_join_it_without_a_second_queued_ping() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11]); await _batches.QueuedAsync(1, "Berserk", [12]); Sent.Clear(); await _batches.CompletedAsync(1, 10); await _batches.CompletedAsync(1, 11); Assert.Empty(Sent);
        await _batches.CompletedAsync(1, 12); Assert.Contains("count=3", Assert.Single(Sent).Message.Body);
    }
    [Fact] public async Task A_caller_that_already_announced_the_count_still_gets_the_summary() { await _batches.QueuedAsync(1, "Berserk", [10, 11], announce: false); Assert.Empty(Sent); await _batches.CompletedAsync(1, 10); await _batches.CompletedAsync(1, 11); Assert.Equal("en:notify.downloads.complete.title", Assert.Single(Sent).Message.Title); }
    [Fact] public async Task A_cancelled_item_is_dropped_so_it_cannot_hold_the_batch_open() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11]); Sent.Clear(); await _batches.CompletedAsync(1, 10); await _batches.DiscardAsync(1, 11); var summary = Assert.Single(Sent);
        Assert.Equal(NotificationEventType.ChapterDownloaded, summary.Type); Assert.Contains("count=1", summary.Message.Body); Assert.Contains("queued=2", summary.Message.Body);
    }
    [Fact] public async Task A_batch_that_stops_reporting_is_closed_by_the_sweep() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11]); await _batches.CompletedAsync(1, 10); Sent.Clear(); _clock.Now = T0.AddMinutes(59); await _batches.SweepStaleAsync(); Assert.Empty(Sent); _clock.Now = T0.AddHours(2);
        await _batches.SweepStaleAsync(); Assert.Contains("unfinished=1", Assert.Single(Sent).Message.Body); Assert.False(await _batches.CompletedAsync(1, 11));
    }
    [Fact] public async Task A_batch_still_waiting_in_the_queue_survives_the_sweep() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11, 12]); Sent.Clear(); _queue.Active.UnionWith([10, 11, 12]); _clock.Now = T0.AddHours(3); await _batches.SweepStaleAsync(); Assert.Empty(Sent); _clock.Now = T0.AddHours(6);
        Assert.True(await _batches.CompletedAsync(1, 10)); Assert.True(await _batches.CompletedAsync(1, 11)); Assert.True(await _batches.CompletedAsync(1, 12)); Assert.Contains("count=3", Assert.Single(Sent).Message.Body);
    }
    [Fact] public async Task A_waiting_batch_is_not_rotated_by_a_later_join_either() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11]); Sent.Clear(); _queue.Active.UnionWith([10, 11]); _clock.Now = T0.AddMinutes(90); await _batches.SweepStaleAsync(); _clock.Now = T0.AddHours(2);
        await _batches.QueuedAsync(1, "Berserk", [12]); Assert.Empty(Sent); Assert.True(await _batches.CompletedAsync(1, 12));
    }
    [Fact] public async Task Joining_a_batch_whose_items_went_quiet_closes_it_instead_of_keeping_it_alive() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11]); _clock.Now = T0.AddMinutes(50); await _batches.QueuedAsync(1, "Berserk", [12, 13]); _clock.Now = T0.AddMinutes(100); await _batches.SweepStaleAsync(); Sent.Clear();
        await _batches.QueuedAsync(1, "Berserk", [14, 15]); Assert.Contains(Sent, s => s.Message.Body.Contains("unfinished=4")); Assert.False(await _batches.CompletedAsync(1, 10)); Assert.True(await _batches.CompletedAsync(1, 14));
    }
    [Fact] public async Task A_batch_kept_alive_by_joins_is_not_rotated_while_its_items_wait() {
        await _batches.QueuedAsync(1, "Berserk", [10, 11]); Sent.Clear(); _queue.Active.UnionWith([10, 11]); _clock.Now = T0.AddMinutes(50); await _batches.QueuedAsync(1, "Berserk", [12, 13]); _queue.Active.UnionWith([12, 13]);
        _clock.Now = T0.AddMinutes(100); await _batches.SweepStaleAsync(); await _batches.QueuedAsync(1, "Berserk", [14, 15]); Assert.Empty(Sent); Assert.True(await _batches.CompletedAsync(1, 10));
        Assert.True(await _batches.CompletedAsync(1, 14));
    }
}
