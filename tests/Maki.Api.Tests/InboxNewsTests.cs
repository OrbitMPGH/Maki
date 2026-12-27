using System.Data.Common;
using Maki.Api.Controllers;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Security;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>What a notification says to read: the series, the news about it and the chapter Read opens.</summary>
public class InboxNewsTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new();
    private readonly int _alice;
    private readonly int _bob;
    private readonly int _series;

    public InboxNewsTests()
    {
        _alice = _db.SeedUser("alice", MakiPermission.Admin);
        _bob = _db.SeedUser("bob", MakiPermission.None);
        _series = _db.SeedSeries("Berserk", originalTitle: "ベルセルク", configure: s => s.CoverPath = "cover.jpg");
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_downloaded_chapter_can_be_read_from_its_row()
    {
        var chapter = Chapter(13);
        Downloaded(_alice, chapter);

        var item = Assert.Single(await ListAsync(_alice));

        Assert.Equal("Berserk", item.SeriesTitle);
        Assert.Equal("en:inbox.chapter.downloaded.news(chapter=13, series=Berserk)", item.News);
        Assert.Equal(chapter, item.ReadChapterId);
        Assert.Null(item.Kind);
    }

    [Fact]
    public async Task A_chapter_read_since_has_nothing_to_open()
    {
        var chapter = Chapter(13);
        Downloaded(_alice, chapter);
        Downloaded(_bob, chapter);
        Read(_alice, chapter);

        Assert.Null(Assert.Single(await ListAsync(_alice)).ReadChapterId);
        Assert.Equal(chapter, Assert.Single(await ListAsync(_bob)).ReadChapterId);
    }

    [Fact]
    public async Task A_chapter_without_its_file_has_nothing_to_open()
    {
        Downloaded(_alice, Chapter(13, onDisk: false));

        var item = Assert.Single(await ListAsync(_alice));

        Assert.Equal("Berserk", item.SeriesTitle);
        Assert.Null(item.ReadChapterId);
    }

    [Fact]
    public async Task A_batch_opens_the_first_unread_chapter()
    {
        Read(_alice, Chapter(1));
        var second = Chapter(2);
        Chapter(3);
        Row(_alice, InboxEventType.ChapterDownloaded, "inbox.chapters.downloaded", """{"count":3}""");

        Assert.Equal(second, Assert.Single(await ListAsync(_alice)).ReadChapterId);
    }

    [Fact]
    public async Task A_batch_of_chapters_all_read_has_nothing_to_open()
    {
        Read(_alice, Chapter(1));
        Row(_alice, InboxEventType.ChapterDownloaded, "inbox.chapters.downloaded", """{"count":1}""");

        Assert.Null(Assert.Single(await ListAsync(_alice)).ReadChapterId);
    }

    [Theory]
    [InlineData("inbox.chapters.available")]
    [InlineData("inbox.chapters.queued")]
    [InlineData("inbox.chapters.held")]
    public async Task Chapters_that_are_not_here_yet_have_nothing_to_open(string key)
    {
        Chapter(1);
        Row(_alice, InboxEventType.NewChapterAvailable, key, """{"count":2}""");

        Assert.Null(Assert.Single(await ListAsync(_alice)).ReadChapterId);
    }

    [Fact]
    public async Task A_series_the_reader_cannot_see_gives_neither_title_nor_chapter()
    {
        Downloaded(_bob, Chapter(13));
        Row(_bob, InboxEventType.ChapterDownloaded, "inbox.chapters.downloaded", """{"count":1}""");
        Row(_bob, InboxEventType.SeriesStatusChanged, "inbox.series.statusChanged", """{"from":"ongoing","to":"hiatus"}""");

        var items = await ListAsync(_bob, allRootFolders: false);

        Assert.Equal(3, items.Count);
        Assert.All(items, i =>
        {
            Assert.Null(i.SeriesTitle);
            Assert.Null(i.CoverUrl);
            Assert.Null(i.News);
            Assert.Null(i.ReadChapterId);
            Assert.Null(i.Kind);
            Assert.Null(i.From);
        });
    }

    [Fact]
    public async Task A_row_from_before_the_keys_has_no_news()
    {
        Row(_alice, InboxEventType.ChapterDownloaded, null, null);

        var item = Assert.Single(await ListAsync(_alice));

        Assert.Equal("Berserk", item.SeriesTitle);
        Assert.Null(item.News);
        Assert.Null(item.Kind);
    }

    [Fact]
    public async Task News_and_title_follow_the_readers_languages()
    {
        _db.SetUserConfig(_alice, (SettingKeys.UiTitleLanguage, "native"));
        Downloaded(_alice, Chapter(13));

        var item = Assert.Single(await ListAsync(_alice, locale: "de"));

        Assert.Equal("ベルセルク", item.SeriesTitle);
        Assert.Equal("de:inbox.chapter.downloaded.news(chapter=13, series=ベルセルク)", item.News);
    }

    [Fact]
    public async Task A_status_change_says_from_what_to_what_and_folds()
    {
        Row(_alice, InboxEventType.SeriesStatusChanged, "inbox.series.statusChanged", """{"from":"ongoing","to":"hiatus"}""");

        var item = Assert.Single(await ListAsync(_alice));

        Assert.Equal(InboxFolding.Status, item.Kind);
        Assert.Equal("ongoing", item.From);
        Assert.Equal("hiatus", item.To);
    }

    [Theory]
    [InlineData("inbox.sourceMatch.matched", InboxFolding.Sources)]
    [InlineData("inbox.sourceMatch.discovered", InboxFolding.Sources)]
    [InlineData("inbox.upgrade.chapter", InboxFolding.Upgrade)]
    [InlineData("inbox.upgrade.batch", InboxFolding.Upgrade)]
    [InlineData("inbox.sourceMatch.none", null)]
    [InlineData("inbox.sourceMatch.failed", null)]
    [InlineData("inbox.upgrade.torrentProposal", null)]
    [InlineData("inbox.chapter.downloaded", null)]
    [InlineData("inbox.download.failed", null)]
    [InlineData("inbox.noteReply", null)]
    [InlineData(null, null)]
    public void Only_small_news_folds(string? key, string? kind) => Assert.Equal(kind, InboxFolding.KindOf(key));

    [Fact]
    public async Task The_number_of_queries_does_not_grow_with_the_rows()
    {
        Downloaded(_alice, Chapter(1));
        Row(_alice, InboxEventType.ChapterDownloaded, "inbox.chapters.downloaded", """{"count":1}""");
        var few = await QueriesAsync();

        for (var i = 2; i <= 10; i++)
        {
            Downloaded(_alice, Chapter(i));
            var other = _db.SeedSeries($"Series {i}");
            Chapter(1, seriesId: other);
            Row(_alice, InboxEventType.ChapterDownloaded, "inbox.chapters.downloaded", """{"count":1}""", seriesId: other);
        }

        Assert.Equal(few, await QueriesAsync());
        // The rows, their series, the title language, the unread count, and three for what to read.
        Assert.Equal(7, few);
    }

    [Fact]
    public async Task A_live_message_names_the_series_and_the_chapter_for_each_recipient()
    {
        _db.SetUserConfig(_bob, (SettingKeys.UiTitleLanguage, "native"));
        var chapter = Chapter(13);
        Read(_alice, chapter);
        Started(_bob, chapter);

        var sent = await RaiseAsync(
            new InboxMessage(InboxEventTypes.ChapterDownloadedKey, InboxMessage.Args(new { chapter = "13" }), SeriesId: _series, ChapterId: chapter),
            InboxAudience.SeriesTrackers(_series, RootFolder()));

        Assert.Equal(2, sent.Count);
        var alice = sent.Single(p => p.SeriesTitle == "Berserk");
        var bob = sent.Single(p => p.SeriesTitle == "ベルセルク");
        Assert.Null(alice.ReadChapterId);
        Assert.Equal(chapter, bob.ReadChapterId);
        Assert.Equal("en:inbox.chapter.downloaded.news(chapter=13, series=ベルセルク)", bob.News);
        Assert.All(sent, p => Assert.StartsWith($"/api/v1/mediacover/{_series}/cover.jpg", p.CoverUrl));
    }

    [Fact]
    public async Task A_live_batch_opens_each_recipients_own_next_chapter()
    {
        var first = Chapter(1);
        var second = Chapter(2);
        Read(_alice, first);
        Started(_bob, first);

        var sent = await RaiseAsync(
            new InboxMessage(InboxEventTypes.ChaptersDownloadedKey, InboxMessage.Args(new { count = 2 }), SeriesId: _series),
            InboxAudience.SeriesTrackers(_series, RootFolder()));

        Assert.Equal([first, second], sent.Select(p => p.ReadChapterId!.Value).Order());
    }

    /// <summary>Nobody checked whether these people see the series' folder, and asking is a query each.</summary>
    [Fact]
    public async Task A_live_message_to_a_named_user_leaves_the_series_out()
    {
        var sent = await RaiseAsync(
            new InboxMessage("inbox.noteReply", InboxMessage.Args(new { userName = "", hasName = "no", chapter = "13" }), SeriesId: _series),
            InboxAudience.User(_bob));

        var push = Assert.Single(sent);
        Assert.Null(push.SeriesTitle);
        Assert.Null(push.CoverUrl);
        Assert.Null(push.News);
        Assert.Null(push.ReadChapterId);
    }

    private async Task<List<InboxNotificationPush>> RaiseAsync(InboxMessage message, InboxAudience audience)
    {
        var scopeFactory = _db.ScopeFactory();
        var hub = new NoopHubContext();
        await new InboxService(
                scopeFactory, new InboxAudienceResolver(scopeFactory), new EventBroadcaster(hub, scopeFactory),
                new RecordingPushSender(scopeFactory), new StoppedClock(T0), NullLogger<InboxService>.Instance)
            .RaiseOrThrowAsync(
                message.Key == "inbox.noteReply" ? InboxEventType.NoteReply : InboxEventType.ChapterDownloaded, message, audience);
        return hub.Sent.OfType<InboxNotificationPush>().ToList();
    }

    private int RootFolder()
    {
        using var db = _db.NewContext();
        return db.Series.Where(s => s.Id == _series).Select(s => s.RootFolderId).Single();
    }

    private async Task<IReadOnlyList<InboxItemDto>> ListAsync(
        int userId, bool allRootFolders = true, string locale = "en", MakiDbContext? context = null)
    {
        var db = context ?? _db.NewContext(userId, allRootFolders);
        var user = new TestCurrentUser(userId, "reader", MakiPermission.None);
        var controller = new InboxController(
            db, new UserSettingsService(db, user), user, new InboxRenderer(new TestLocalizer()),
            new FixedLocale(locale), new StoppedClock(T0), new TestLocalizer());
        return ((InboxPageDto)Assert.IsType<OkObjectResult>(await controller.List()).Value!).Items;
    }

    private async Task<int> QueriesAsync()
    {
        var counter = new CommandCounter();
        var scope = new DataScope();
        scope.SetUser(_alice, allRootFolders: true);
        await using var db = new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(counter).Options, scope);
        await ListAsync(_alice, context: db);
        return counter.Count;
    }

    private int Chapter(decimal number, bool onDisk = true, int? seriesId = null)
    {
        using var db = _db.NewContext();
        var chapter = new Chapter { SeriesId = seriesId ?? _series, Number = number, Language = "en" };
        if (onDisk)
        {
            chapter.ChapterFile = new ChapterFile { SeriesId = chapter.SeriesId, RelativePath = $"{number}.cbz" };
        }

        db.Chapters.Add(chapter);
        db.SaveChanges();
        return chapter.Id;
    }

    private void Read(int userId, int chapterId) => Progress(userId, chapterId, completed: true);

    private void Started(int userId, int chapterId) => Progress(userId, chapterId, completed: false);

    private void Progress(int userId, int chapterId, bool completed)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId, SeriesId = _series, ChapterId = chapterId, PageCount = 20, Completed = completed,
        });
        db.SaveChanges();
    }

    private void Downloaded(int userId, int chapterId) =>
        Row(userId, InboxEventType.ChapterDownloaded, "inbox.chapter.downloaded", """{"chapter":"13"}""", chapterId);

    private void Row(
        int userId, InboxEventType type, string? key, string? paramsJson, int? chapterId = null, int? seriesId = null)
    {
        using var db = _db.NewContext();
        db.UserNotifications.Add(new UserNotification
        {
            UserId = userId,
            Type = type,
            Level = NotificationLevel.Info,
            MessageKey = key,
            ParamsJson = paramsJson,
            Title = "Title",
            Body = "Body",
            SeriesId = seriesId ?? _series,
            ChapterId = chapterId,
            CreatedAt = T0.UtcDateTime,
        });
        db.SaveChanges();
    }

    private sealed class FixedLocale(string locale) : IRequestLocale
    {
        public string Locale { get; } = locale;
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
