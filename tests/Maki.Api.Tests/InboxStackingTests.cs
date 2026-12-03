using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class InboxStackingTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new();
    private readonly StoppedClock _clock = new(T0);
    private readonly InboxService _inbox;
    private readonly int _reader;
    private readonly int _series;

    public InboxStackingTests()
    {
        var scopeFactory = _db.ScopeFactory();
        _inbox = new InboxService(
            scopeFactory,
            new InboxAudienceResolver(scopeFactory),
            new EventBroadcaster(new NoopHubContext(), scopeFactory),
            new RecordingPushSender(scopeFactory),
            _clock,
            NullLogger<InboxService>.Instance);
        _reader = _db.SeedUser("reader", MakiPermission.None);
        _series = _db.SeedSeries();
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Repeats_for_one_series_fold_into_one_unread_row_with_the_counts_added()
    {
        await Queued(_series, 3);
        _clock.Now = T0.AddMinutes(20);
        await Queued(_series, 2);
        _clock.Now = T0.AddMinutes(40);
        await Queued(_series, 4);

        var row = Assert.Single(Rows());
        Assert.Equal(3, row.RepeatCount);
        Assert.Equal(9, Count(row));
        Assert.Equal(T0.AddMinutes(40).UtcDateTime, row.CreatedAt);
        Assert.Null(row.ReadAt);
        Assert.Contains("9", row.Body);
    }

    [Fact]
    public async Task A_stacked_row_moves_above_rows_raised_since()
    {
        var other = _db.SeedSeries();

        await Queued(_series, 3);
        await Queued(other, 1);
        await Queued(_series, 2);

        var newest = Rows().OrderByDescending(r => r.Id).First();
        Assert.Equal(_series, newest.SeriesId);
        Assert.Equal(2, newest.RepeatCount);
        Assert.Equal(2, Rows().Count);
    }

    [Fact]
    public async Task The_unread_count_goes_up_once_for_a_stack()
    {
        await Queued(_series, 3);
        await Queued(_series, 3);
        await Queued(_series, 3);

        Assert.Equal(1, Rows().Count(r => r.ReadAt == null));
    }

    [Fact]
    public async Task Another_series_starts_its_own_row()
    {
        var other = _db.SeedSeries();

        await Queued(_series, 3);
        await Queued(other, 3);

        Assert.Equal(2, Rows().Count);
        Assert.All(Rows(), r => Assert.Equal(1, r.RepeatCount));
    }

    [Fact]
    public async Task Another_type_for_the_same_series_starts_its_own_row()
    {
        await Queued(_series, 3);
        await Raise(InboxEventType.ChapterDownloaded, "inbox.chapters.downloaded", _series, new { count = 3 });

        Assert.Equal(2, Rows().Count);
    }

    [Fact]
    public async Task Another_message_key_of_the_same_type_starts_its_own_row()
    {
        await Raise(InboxEventType.DownloadFailed, "inbox.download.failed", _series, new { chapter = "12" });
        await Raise(InboxEventType.DownloadFailed, "inbox.downloads.finishedWithErrors", _series,
            new { completed = 1, failed = 2, cancelled = 0, unfinished = 0, queued = 3, hasError = "no", error = (string?)null });

        Assert.Equal(2, Rows().Count);
    }

    [Fact]
    public async Task A_row_that_was_read_is_left_alone()
    {
        await Queued(_series, 3);
        MarkAllRead();

        await Queued(_series, 2);

        var rows = Rows().OrderBy(r => r.Id).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(3, Count(rows[0]));
        Assert.Equal(2, Count(rows[1]));
    }

    [Fact]
    public async Task A_repeat_after_the_window_starts_a_new_row()
    {
        await Queued(_series, 3);
        _clock.Now = T0 + InboxStacking.Window + TimeSpan.FromMinutes(1);

        await Queued(_series, 2);

        Assert.Equal(2, Rows().Count);
    }

    [Fact]
    public async Task Each_merge_restarts_the_window()
    {
        await Queued(_series, 1);
        _clock.Now = T0.AddHours(10);
        await Queued(_series, 1);
        _clock.Now = T0.AddHours(20);
        await Queued(_series, 1);

        var row = Assert.Single(Rows());
        Assert.Equal(3, row.RepeatCount);
    }

    [Fact]
    public async Task Notifications_without_a_series_never_stack()
    {
        var admin = _db.SeedUser("admin", MakiPermission.Admin);

        await _inbox.RaiseAsync(InboxEventType.UpdateAvailable,
            new InboxMessage("inbox.update.available", InboxMessage.Args(new { latest = "2.0", current = "1.0" })),
            InboxAudience.Admins);
        await _inbox.RaiseAsync(InboxEventType.UpdateAvailable,
            new InboxMessage("inbox.update.available", InboxMessage.Args(new { latest = "2.1", current = "1.0" })),
            InboxAudience.Admins);

        Assert.Equal(2, Rows().Count(r => r.UserId == admin));
    }

    [Fact]
    public async Task A_stack_that_held_a_failure_keeps_the_louder_level()
    {
        await Raise(InboxEventType.DownloadFailed, "inbox.download.failed", _series, new { chapter = "12" },
            NotificationLevel.Error);
        await Raise(InboxEventType.DownloadFailed, "inbox.download.failed", _series, new { chapter = "13" },
            NotificationLevel.Warning);

        var row = Assert.Single(Rows());
        Assert.Equal(NotificationLevel.Error, row.Level);
        Assert.Contains("13", row.ParamsJson);
    }

    [Fact]
    public void Merged_params_sum_counts_and_keep_the_first_error()
    {
        var older = JsonSerializer.Serialize(new { completed = 2, failed = 1, chapter = "12", hasError = "yes", error = "error.download.network" });
        var newer = JsonSerializer.Serialize(new { completed = 3, failed = 0, chapter = "13", hasError = "no", error = (string?)null });

        using var merged = JsonDocument.Parse(InboxStacking.MergeParams(older, newer)!);
        var root = merged.RootElement;

        Assert.Equal(5, root.GetProperty("completed").GetInt32());
        Assert.Equal(1, root.GetProperty("failed").GetInt32());
        Assert.Equal("13", root.GetProperty("chapter").GetString());
        Assert.Equal("yes", root.GetProperty("hasError").GetString());
        Assert.Equal("error.download.network", root.GetProperty("error").GetString());
    }

    [Fact]
    public void A_later_error_does_not_replace_the_first_one()
    {
        var older = JsonSerializer.Serialize(new { failed = 1, hasError = "yes", error = "error.download.timeout" });
        var newer = JsonSerializer.Serialize(new { failed = 1, hasError = "yes", error = "error.download.needsPurchase" });

        using var merged = JsonDocument.Parse(InboxStacking.MergeParams(older, newer)!);

        Assert.Equal("error.download.timeout", merged.RootElement.GetProperty("error").GetString());
        Assert.Equal(2, merged.RootElement.GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task Repeats_raised_at_once_still_land_in_one_row()
    {
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Queued(_series, 2)));

        var row = Assert.Single(Rows());
        Assert.Equal(6, row.RepeatCount);
        Assert.Equal(12, Count(row));
    }

    [Fact]
    public async Task Only_recipients_with_an_unread_row_stack()
    {
        var admin = _db.SeedUser("admin", MakiPermission.Admin);
        var other = _db.SeedUser("other", MakiPermission.Admin);
        await QueuedFor(InboxAudience.Admins, 3);
        using (var db = _db.NewContext())
        {
            db.UserNotifications.IgnoreQueryFilters().Where(n => n.UserId == other)
                .ExecuteUpdate(s => s.SetProperty(n => n.ReadAt, T0.UtcDateTime));
        }

        await QueuedFor(InboxAudience.Admins, 2);

        var adminRow = Assert.Single(Rows(), r => r.UserId == admin);
        Assert.Equal(2, adminRow.RepeatCount);
        Assert.Equal(5, Count(adminRow));
        Assert.Equal([3, 2], Rows().Where(r => r.UserId == other).OrderBy(r => r.Id).Select(Count));
    }

    [Theory]
    [InlineData(InboxEventType.UpgradeRestoreFailed, "inbox.upgrade.restoreFailed")]
    [InlineData(InboxEventType.TorrentProposalPending, "inbox.upgrade.torrentProposal")]
    [InlineData(InboxEventType.VolumeUpgraded, "inbox.upgrade.volume")]
    [InlineData(InboxEventType.SeriesStatusChanged, "inbox.series.statusChanged")]
    [InlineData(InboxEventType.DownloadFailed, "inbox.import.awaiting")]
    public async Task Notifications_about_one_item_each_never_stack(InboxEventType type, string key)
    {
        _db.SeedUser("admin", MakiPermission.Admin);
        foreach (var chapter in new[] { "12", "13" })
        {
            await _inbox.RaiseAsync(type,
                new InboxMessage(key, InboxMessage.Args(new { chapter }), SeriesId: _series), InboxAudience.Admins);
        }

        Assert.Equal(2, Rows().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opening_or_dismissing_a_row_a_repeat_just_replaced_acts_on_the_replacement(bool dismiss)
    {
        await Queued(_series, 3);
        var seen = Assert.Single(Rows()).Id;
        _clock.Now = T0.AddMinutes(5);
        await Queued(_series, 2);
        _clock.Now = T0.AddMinutes(6);
        await Queued(_series, 1);
        Assert.NotEqual(seen, Assert.Single(Rows()).Id);

        var db = _db.NewContext(_reader);
        var user = new TestCurrentUser(_reader, "reader", MakiPermission.None);
        var controller = new Maki.Api.Controllers.InboxController(
            db, new UserSettingsService(db, user), user, new InboxRenderer(new TestLocalizer()),
            new TestRequestLocale(), _clock, new TestLocalizer(), _inbox);

        var result = dismiss ? await controller.Dismiss(seen, default) : await controller.MarkRead(seen, default);

        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(result);
        if (dismiss)
        {
            Assert.Empty(Rows());
        }
        else
        {
            Assert.NotNull(Assert.Single(Rows()).ReadAt);
        }

        var stranger = _db.SeedUser("stranger", MakiPermission.None);
        var theirs = _db.NewContext(stranger);
        var them = new TestCurrentUser(stranger, "stranger", MakiPermission.None);
        await Queued(_series, 1);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(await new Maki.Api.Controllers.InboxController(
            theirs, new UserSettingsService(theirs, them), them, new InboxRenderer(new TestLocalizer()),
            new TestRequestLocale(), _clock, new TestLocalizer(), _inbox).Dismiss(seen, default));
    }

    private Task QueuedFor(InboxAudience audience, int count) =>
        _inbox.RaiseAsync(InboxEventType.SmartDownloadQueued,
            new InboxMessage("inbox.smartDownload.queued", InboxMessage.Args(new { count }), SeriesId: _series),
            audience);

    private Task Queued(int seriesId, int count) =>
        Raise(InboxEventType.SmartDownloadQueued, "inbox.smartDownload.queued", seriesId, new { count });

    private Task Raise(InboxEventType type, string key, int seriesId, object args,
        NotificationLevel level = NotificationLevel.Info) =>
        _inbox.RaiseAsync(type,
            new InboxMessage(key, InboxMessage.Args(args), level, SeriesId: seriesId, Url: $"/series/{seriesId}"),
            InboxAudience.User(_reader));

    private List<UserNotification> Rows()
    {
        using var db = _db.NewContext();
        return db.UserNotifications.IgnoreQueryFilters().AsNoTracking().ToList();
    }

    private void MarkAllRead()
    {
        using var db = _db.NewContext();
        db.UserNotifications.IgnoreQueryFilters().ExecuteUpdate(s => s.SetProperty(n => n.ReadAt, T0.UtcDateTime));
    }

    private static int Count(UserNotification row)
    {
        using var doc = JsonDocument.Parse(row.ParamsJson!);
        return doc.RootElement.GetProperty("count").GetInt32();
    }
}
