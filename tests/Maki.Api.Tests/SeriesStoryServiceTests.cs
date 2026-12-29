using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data.Identity;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Tests;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class SeriesStoryServiceTests : IDisposable
{
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    private readonly DumpDbBuilder _dump = new();
    private readonly int _reader;

    public SeriesStoryServiceTests()
    {
        _reader = _db.SeedUser();
        // 1 to 2 to 3 to 4, and a side story of 2.
        _dump.AddSeries(1, "First", year: 2001, sequels: "[2]", totalChapters: "40")
            .AddSeries(2, "Second", year: 2005, sequels: "[3]")
            .AddSeries(3, "Third", year: 2010, sequels: "[4]", genresJson: """["Horror"]""")
            .AddSeries(4, "Fourth", year: 2015)
            .AddSeries(5, "Beside", year: 2006)
            .Set(2, ("relationships_prequel", "[1]"), ("relationships_side_story", "[5]"));
    }

    public void Dispose()
    {
        _db.Dispose();
        _dump.Dispose();
    }

    private int Seed(string title, int mangaBakaId) => _db.SeedSeries(title, configure: s => s.MangaBakaId = mangaBakaId);

    private async Task<SeriesStoryDto?> Story(int seriesId, int? asUser = null, bool allRootFolders = true)
    {
        var userId = asUser ?? _reader;
        using var db = _db.NewContext(userId, allRootFolders);
        var options = new MangaBakaDumpOptions(_dump.Path, Path.GetTempPath());
        var store = new MangaBakaLocalStore(options, NullLogger<MangaBakaLocalStore>.Instance);
        var user = new TestCurrentUser(userId, allRootFolders: allRootFolders);
        var settings = new UserSettingsService(db, user);
        var hidden = new HiddenContentService(
            settings,
            new VectorIndexCache(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base), options, NullLogger<VectorIndexCache>.Instance),
            new CatalogueIndexCache(options, NullLogger<CatalogueIndexCache>.Instance),
            store);
        var result = await new SeriesStoryController(new SeriesStoryService(db, store, hidden, user, settings))
            .Get(seriesId, CancellationToken.None);
        return (result as OkObjectResult)?.Value as SeriesStoryDto;
    }

    private static IEnumerable<string?> Titles(SeriesStoryDto? story) => story!.Items.Select(i => i.Title ?? i.Item!.Title);

    private void Feedback(long id, RecommendationSuppression suppression, RecommendationExposure exposure = RecommendationExposure.None)
    {
        using var db = _db.NewContext();
        db.RecommendationFeedback.Add(new RecommendationFeedback
        {
            UserId = _reader, ProviderId = id, Suppression = suppression, Exposure = exposure, UpdatedAtUtc = DateTime.UtcNow
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task The_story_stands_in_reading_order_with_the_series_in_its_place()
    {
        var story = await Story(Seed("Second", 2));

        Assert.True(story!.Whole);
        Assert.Equal(["First", "Second", "Third", "Fourth", "Beside"], Titles(story));
        Assert.Equal([1, 2, 3, 4, 5], story.Items.Select(i => i.Order));
        Assert.Equal([false, true, false, false, false], story.Items.Select(i => i.Here));
        Assert.Equal(["Prequel", "Sequel", "Sequel", "Sequel", "Side story"], story.Items.Select(i => i.Relation));
        Assert.Equal(40, story.Items[0].Item!.TotalChapters);
    }

    [Fact]
    public async Task An_owned_work_opens_its_own_page_and_carries_the_readers_progress()
    {
        var here = Seed("Second", 2);
        var third = Seed("My third", 3);
        using (var db = _db.NewContext())
        {
            foreach (var number in Enumerable.Range(1, 3))
            {
                var file = new ChapterFile
                {
                    SeriesId = third, RelativePath = $"My third/{number}.cbz", SourceName = "x", DateAdded = DateTime.UtcNow
                };
                db.ChapterFiles.Add(file);
                db.SaveChanges();
                var chapter = new Chapter { SeriesId = third, Number = number, Language = "en", Wanted = true, ChapterFileId = file.Id };
                db.Chapters.Add(chapter);
                db.SaveChanges();
                if (number == 1)
                {
                    db.ChapterProgress.Add(new ChapterProgress
                    {
                        UserId = _reader, SeriesId = third, ChapterId = chapter.Id, Completed = true, UpdatedAt = DateTime.UtcNow
                    });
                }
            }

            db.SaveChanges();
        }

        var item = (await Story(here))!.Items.Single(i => i.SeriesId == third);

        Assert.True(item.Owned);
        Assert.Null(item.Item);
        Assert.Equal(("My third", 1, 3), (item.Title, item.Read, item.Readable));
    }

    [Fact]
    public async Task Only_side_stories_are_no_whole_story()
    {
        _dump.AddSeries(20, "Alone").AddSeries(21, "Extra").Set(20, ("relationships_side_story", "[21]"));

        var story = await Story(Seed("Alone", 20));

        Assert.False(story!.Whole);
        Assert.Equal(["Alone", "Extra"], Titles(story));
    }

    [Fact]
    public async Task What_the_reader_turned_away_leaves_no_gap_owned_or_not()
    {
        var here = Seed("Second", 2);
        Seed("Fourth", 4);
        Feedback(3, RecommendationSuppression.Hidden);
        Feedback(4, RecommendationSuppression.Hidden);

        var story = await Story(here);

        Assert.Equal(["First", "Second", "Beside"], Titles(story));
        Assert.Equal([1, 2, 3], story!.Items.Select(i => i.Order));
    }

    [Fact]
    public async Task A_work_read_elsewhere_is_not_offered_but_an_owned_one_stays()
    {
        var here = Seed("Second", 2);
        Seed("Fourth", 4);
        Feedback(3, RecommendationSuppression.None, RecommendationExposure.Manga);
        Feedback(4, RecommendationSuppression.None, RecommendationExposure.Manga);

        Assert.Equal(["First", "Second", "Fourth", "Beside"], Titles(await Story(here)));
    }

    [Fact]
    public async Task The_never_show_list_holds_for_owned_series_too()
    {
        var here = Seed("Second", 2);
        Seed("Third", 3);
        _db.SetUserConfig(_reader, (SettingKeys.DiscoverHidden, """{"terms":[{"kind":"genre","name":"Horror"}]}"""));

        Assert.DoesNotContain("Third", Titles(await Story(here)));
    }

    [Fact]
    public async Task A_series_in_a_folder_the_member_may_not_open_is_neither_theirs_nor_offered()
    {
        var here = Seed("Second", 2);
        Seed("Third", 3);
        var member = _db.SeedUser("member", MakiPermission.None, allRootFolders: false);
        using (var db = _db.NewContext())
        {
            var folder = db.Series.Where(s => s.Id == here).Select(s => s.RootFolderId).Single();
            db.UserRootFolders.Add(new UserRootFolder { UserId = member, RootFolderId = folder });
            db.SaveChanges();
        }

        Assert.Equal(["First", "Second", "Fourth", "Beside"], Titles(await Story(here, member, allRootFolders: false)));
    }

    [Fact]
    public async Task A_member_who_may_not_see_the_series_finds_nothing()
    {
        var here = Seed("Second", 2);
        var member = _db.SeedUser("member", MakiPermission.None, allRootFolders: false);

        Assert.Null(await Story(here, member, allRootFolders: false));
    }

    [Fact]
    public async Task A_series_without_links_or_without_an_id_has_no_story()
    {
        _dump.AddSeries(30, "Single");

        Assert.Empty((await Story(Seed("Single", 30)))!.Items);
        Assert.Empty((await Story(_db.SeedSeries("Unlinked")))!.Items);
    }
}
