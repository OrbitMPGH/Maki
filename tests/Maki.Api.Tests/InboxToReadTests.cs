using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Security;
using Maki.Data.Identity;

namespace Maki.Api.Tests;

/// <summary>The bell's New to read: a series once, with what of its news is still unread and on disk.</summary>
public sealed class InboxToReadTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly int _alice;
    private readonly int _bob;
    private readonly int _series;

    public InboxToReadTests()
    {
        _alice = _db.SeedUser("alice", MakiPermission.None);
        _bob = _db.SeedUser("bob", MakiPermission.None);
        _series = _db.SeedSeries("Berserk", configure: s => s.CoverPath = "cover.jpg");
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task One_chapter_is_named_and_opened()
    {
        Chapter(1);
        var arrived = Chapter(2);
        var message = One(_alice, arrived);

        var page = await GetAsync(_alice);

        Assert.Equal(1, page.Total);
        var entry = Assert.Single(page.Items);
        Assert.Equal(
            (_series, "Berserk", arrived, "Ch.2", 1), (entry.SeriesId, entry.Title, entry.ChapterId, entry.Label, entry.Count));
        Assert.Equal([message], entry.MessageIds);
        Assert.StartsWith($"/api/v1/mediacover/{_series}/cover.jpg", entry.CoverUrl);
    }

    [Fact]
    public async Task Several_chapters_of_a_series_are_one_entry_without_the_read_and_the_deleted()
    {
        var read = Chapter(1);
        var second = Chapter(2);
        var third = Chapter(3);
        var gone = Chapter(4, onDisk: false);
        One(_alice, read);
        var message = One(_alice, second);
        One(_alice, third);
        One(_alice, gone);
        Read(_alice, read);

        var entry = Assert.Single((await GetAsync(_alice)).Items);

        Assert.Equal((second, 2), (entry.ChapterId, entry.Count));
        Assert.Equal([message], entry.MessageIds);
    }

    [Fact]
    public async Task A_batch_counts_no_more_than_is_left_to_read()
    {
        foreach (var number in Enumerable.Range(1, 4))
        {
            var chapter = Chapter(number);
            if (number == 1)
            {
                Read(_alice, chapter);
            }
        }

        var message = Batch(_alice, 4);
        Batch(_bob, 2);

        var alice = Assert.Single((await GetAsync(_alice)).Items);
        Assert.Equal((3, "Ch.2"), (alice.Count, alice.Label));
        Assert.Equal([message], alice.MessageIds);
        Assert.Equal(2, Assert.Single((await GetAsync(_bob)).Items).Count);
    }

    /// <summary>A repeat folds into the unread row, which then names only the newest chapter.</summary>
    [Fact]
    public async Task A_stacked_row_counts_its_repeats()
    {
        var first = Chapter(1);
        Chapter(2);
        One(_alice, Chapter(3), repeats: 3);

        var entry = Assert.Single((await GetAsync(_alice)).Items);

        Assert.Equal((3, first), (entry.Count, entry.ChapterId));
    }

    [Fact]
    public async Task Nothing_is_left_when_all_of_it_is_read_deleted_or_already_seen()
    {
        var read = Chapter(1);
        Read(_alice, read);
        One(_alice, read);
        One(_alice, Chapter(2, onDisk: false));
        Batch(_alice, 2);
        var other = _db.SeedSeries("Seen");
        One(_alice, Chapter(1, other), other, seen: true);

        var page = await GetAsync(_alice);

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task Newest_series_first_and_the_total_counts_the_rest()
    {
        var titles = new[] { "A", "B", "C" };
        foreach (var title in titles)
        {
            var series = _db.SeedSeries(title);
            One(_alice, Chapter(1, series), series);
        }

        var page = await GetAsync(_alice, take: 2);

        Assert.Equal(["C", "B"], page.Items.Select(i => i.Title));
        Assert.Equal(3, page.Total);
    }

    [Fact]
    public async Task A_member_sees_only_their_own_news_in_folders_they_may_open()
    {
        var chapter = Chapter(1);
        One(_alice, chapter);
        Assert.Empty((await GetAsync(_bob)).Items);

        One(_bob, chapter);
        Batch(_bob, 1);
        Assert.Empty((await GetAsync(_bob, allRootFolders: false)).Items);

        using (var db = _db.NewContext())
        {
            db.UserRootFolders.Add(new UserRootFolder
            {
                UserId = _bob, RootFolderId = db.Series.Where(s => s.Id == _series).Select(s => s.RootFolderId).Single(),
            });
            db.SaveChanges();
        }

        Assert.Single((await GetAsync(_bob, allRootFolders: false)).Items);
    }

    private async Task<InboxToReadPageDto> GetAsync(int userId, bool allRootFolders = true, int take = 5)
    {
        var db = _db.NewContext(userId, allRootFolders);
        var user = new TestCurrentUser(userId, "reader", MakiPermission.None);
        return (await new InboxToReadController(db, new UserSettingsService(db, user)).Get(take)).Value!;
    }

    private int Chapter(decimal number, int? seriesId = null, bool onDisk = true)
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

    private void Read(int userId, int chapterId)
    {
        using var db = _db.NewContext();
        db.ChapterProgress.Add(new ChapterProgress
        {
            UserId = userId, SeriesId = _series, ChapterId = chapterId, PageCount = 20, Completed = true,
        });
        db.SaveChanges();
    }

    private int One(int userId, int chapterId, int? seriesId = null, int repeats = 1, bool seen = false) =>
        Row(userId, InboxEventTypes.ChapterDownloadedKey, """{"chapter":"1"}""", seriesId, chapterId, repeats, seen);

    private int Batch(int userId, int count) =>
        Row(userId, InboxEventTypes.ChaptersDownloadedKey, $$"""{"count":{{count}}}""", null, null, 1, false);

    private int Row(
        int userId, string key, string paramsJson, int? seriesId, int? chapterId, int repeats, bool seen)
    {
        using var db = _db.NewContext();
        var row = new UserNotification
        {
            UserId = userId,
            Type = InboxEventType.ChapterDownloaded,
            Level = NotificationLevel.Info,
            MessageKey = key,
            ParamsJson = paramsJson,
            SeriesId = seriesId ?? _series,
            ChapterId = chapterId,
            CreatedAt = DateTime.UtcNow,
            ReadAt = seen ? DateTime.UtcNow : null,
            RepeatCount = repeats,
        };
        db.UserNotifications.Add(row);
        db.SaveChanges();
        return row.Id;
    }
}
