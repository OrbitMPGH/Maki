using Maki.Core.Sources;
using Maki.Sources.VoyceMe;

namespace Maki.Sources.Tests;

public class VoyceMeSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static VoyceMeSource SourceFor(string body) =>
        new(new FakeHttpClientFactory(new() { ["fixture.test"] = body }), new FixedClock(Now));

    private static SourceChapter ChapterOf(string id) =>
        new("voyceme", "god-game", id, "Episode 1", 1m, null, null, "en", null);

    [Fact]
    public async Task Search_maps_slugs_static_covers_and_authors()
    {
        var results = await SourceFor(FakeHttpClientFactory.Fixture("voyceme-search.json")).SearchAsync("god game");

        var first = results[0];
        Assert.Equal("god-game", first.SourceSeriesId);
        Assert.Equal("God Game", first.Title);
        Assert.Equal("https://www.voyce.me/series/god-game", first.Url);
        Assert.StartsWith("https://dlkfxmdtxtzpb.cloudfront.net/series_cover/", first.CoverUrl);
        Assert.NotNull(first.Author);
        Assert.DoesNotContain("<p>", first.Description);
        Assert.DoesNotContain("&#x3C;", first.Description);
    }

    [Fact]
    public async Task GetSeries_reads_the_status()
    {
        var detail = await SourceFor(FakeHttpClientFactory.Fixture("voyceme-detail.json")).GetSeriesAsync("god-game");

        Assert.Equal("God Game", detail.Title);
        Assert.Equal("ongoing", detail.Status);
    }

    [Fact]
    public async Task GetSeries_of_an_unknown_slug_is_not_found()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            SourceFor("""{"data":{"voyce_series":[]}}""").GetSeriesAsync("nope"));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task ListChapters_numbers_episodes_from_titles_and_marks_active_locks()
    {
        var chapters = await SourceFor(FakeHttpClientFactory.Fixture("voyceme-chapters.json")).ListChaptersAsync("god-game");

        Assert.DoesNotContain(chapters, c => c.SourceChapterId is "32122" or "31963");
        Assert.Equal("1552", chapters.Single(c => c.Number == 1m).SourceChapterId);
        Assert.Equal(2m, chapters.Single(c => c.SourceChapterId == "30113").Number);
        Assert.Equal("https://www.voyce.me/series/god-game/32165", chapters.Single(c => c.Number == 125m).Url);
        Assert.True(chapters.Single(c => c.Number == 124m).Locked);
        Assert.Null(chapters.Single(c => c.Number == 124m).UnlockAt);
        Assert.False(chapters.Single(c => c.Number == 113m).Locked);
        Assert.Contains(chapters, c => c.Number is null && c.Title == "Extra: Bonus Episode!");
        Assert.All(chapters, c => Assert.Equal("en", c.Language));
        Assert.Equal(new DateTime(2021, 4, 15, 17, 33, 17, DateTimeKind.Utc), chapters.Single(c => c.Number == 1m).ReleaseDate);
    }

    [Fact]
    public async Task ListChapters_of_a_series_without_chapters_is_empty_but_a_graphql_error_throws()
    {
        Assert.Empty(await SourceFor("""{"data":{"voyce_series":[{"slug":"x","chapters":[]}]}}""").ListChaptersAsync("x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SourceFor("""{"errors":[{"message":"field not found"}]}""").ListChaptersAsync("x"));
    }

    [Fact]
    public async Task GetPages_prefixes_the_static_host()
    {
        var pages = await SourceFor(FakeHttpClientFactory.Fixture("voyceme-pages.json")).GetPagesAsync(ChapterOf("32165"));

        Assert.Equal(3, pages.Pages.Count);
        Assert.StartsWith("https://dlkfxmdtxtzpb.cloudfront.net/chapter_panels/", pages.Pages[0].Url);
        Assert.Equal("https://www.voyce.me/", pages.Pages[0].Headers!["Referer"]);
    }

    [Fact]
    public async Task GetPages_of_a_locked_chapter_throws_with_the_lock_end()
    {
        var source = SourceFor("""
            {"data":{"voyce_chapters":[{"id":5,"publish":1,"is_deleted":false,"publish_date":"2026-01-01T00:00:00+00:00","locks":[
              {"is_active":false,"start_date":null,"end_date":null},
              {"is_active":true,"start_date":"2026-11-01T00:00:00+00:00","end_date":"2026-12-08T00:00:00+00:00"}]}],
             "voyce_chapter_images":[{"image":"chapter_panels/a.jpeg"}]}}
            """);

        var ex = await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("5")));

        Assert.Equal(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero), ex.UnlockAt);
    }

    [Fact]
    public async Task ListChapters_carries_a_lock_end_as_the_unlock_time()
    {
        var source = SourceFor("""
            {"data":{"voyce_series":[{"slug":"x","chapters":[
              {"id":1,"title":"Episode 1","publish":1,"is_deleted":false,"publish_date":"2026-01-01T00:00:00+00:00",
               "locks":[{"is_active":true,"start_date":"2026-11-01T00:00:00+00:00","end_date":"2026-12-08T00:00:00+00:00"}]}]}]}}
            """);

        var chapter = Assert.Single(await source.ListChaptersAsync("x"));

        Assert.True(chapter.Locked);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero), chapter.UnlockAt);
    }

    [Fact]
    public async Task ListChapters_keeps_parts_seasons_and_repeated_numbers_apart()
    {
        var source = SourceFor("""
            {"data":{"voyce_series":[{"slug":"x","chapters":[
              {"id":1,"title":"Episode 1","publish":1,"publish_date":"2026-01-01T00:00:00+00:00","locks":[]},
              {"id":2,"title":"Episode 2 (1)","publish":1,"publish_date":"2026-01-02T00:00:00+00:00","locks":[]},
              {"id":3,"title":"Episode 2 (2)","publish":1,"publish_date":"2026-01-03T00:00:00+00:00","locks":[]},
              {"id":4,"title":"Episode 3","publish":1,"publish_date":"2026-01-04T00:00:00+00:00","locks":[]},
              {"id":5,"title":"Bonus Episode 3","publish":1,"publish_date":"2026-01-05T00:00:00+00:00","locks":[]},
              {"id":6,"title":"Epilogue","publish":1,"publish_date":"2026-01-06T00:00:00+00:00","locks":[]},
              {"id":7,"title":"S2 Episode 1","publish":1,"publish_date":"2026-02-01T00:00:00+00:00","locks":[]},
              {"id":8,"title":"Epilogue","publish":1,"publish_date":"2026-03-01T00:00:00+00:00","locks":[]}]}]}}
            """);

        var chapters = await source.ListChaptersAsync("x");

        Assert.Equal(8, chapters.Count);
        Assert.Equal(2.1m, chapters.Single(c => c.SourceChapterId == "2").Number);
        Assert.Equal(2.2m, chapters.Single(c => c.SourceChapterId == "3").Number);
        Assert.Equal(3m, chapters.Single(c => c.SourceChapterId == "4").Number);
        Assert.Null(chapters.Single(c => c.SourceChapterId == "5").Number);
        var seasonTwo = chapters.Single(c => c.SourceChapterId == "7");
        Assert.Equal((1m, 2), (seasonTwo.Number!.Value, seasonTwo.Volume!.Value));
        Assert.Equal(["Epilogue", "Epilogue (2)"], chapters.Where(c => c.SourceChapterId is "6" or "8").OrderBy(c => c.SourceChapterId).Select(c => c.Title));
    }

    [Fact]
    public async Task GetPages_of_an_unknown_chapter_is_not_found()
    {
        var source = SourceFor("""{"data":{"voyce_chapters":[],"voyce_chapter_images":[{"image":"chapter_panels/a.jpeg"}]}}""");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.GetPagesAsync(ChapterOf("5")));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task GetPages_without_lock_data_refuses_to_hand_out_images()
    {
        var source = SourceFor("""
            {"data":{"voyce_chapters":[{"id":5,"publish":1,"is_deleted":false,"publish_date":"2026-01-01T00:00:00+00:00"}],
             "voyce_chapter_images":[{"image":"chapter_panels/a.jpeg"}]}}
            """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(ChapterOf("5")));
    }

    [Theory]
    [InlineData("""{"id":5,"publish":0,"is_deleted":false,"publish_date":"2026-01-01T00:00:00+00:00","locks":[]}""")]
    [InlineData("""{"id":5,"publish":1,"is_deleted":true,"publish_date":"2026-01-01T00:00:00+00:00","locks":[]}""")]
    public async Task GetPages_of_an_unpublished_or_deleted_chapter_is_not_found(string row)
    {
        var source = SourceFor($$$"""{"data":{"voyce_chapters":[{{{row}}}],"voyce_chapter_images":[{"image":"chapter_panels/a.jpeg"}]}}""");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.GetPagesAsync(ChapterOf("5")));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task GetPages_of_a_scheduled_chapter_waits_for_its_release()
    {
        var source = SourceFor("""
            {"data":{"voyce_chapters":[{"id":5,"publish":1,"is_deleted":false,"publish_date":"2026-12-05T00:00:00+00:00","locks":[]}],
             "voyce_chapter_images":[{"image":"chapter_panels/a.jpeg"}]}}
            """);

        var ex = await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("5")));

        Assert.Equal(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero), ex.UnlockAt);
    }

    [Fact]
    public async Task Only_http_and_https_paths_are_taken_as_urls()
    {
        var source = SourceFor("""
            {"data":{"voyce_series":[
              {"slug":"a","title":"A","thumbnail":"httpcovers/a.jpeg"},
              {"slug":"b","title":"B","thumbnail":"https://cdn.example/b.jpeg"}]}}
            """);

        var results = await source.SearchAsync("x");

        Assert.Equal("https://dlkfxmdtxtzpb.cloudfront.net/httpcovers/a.jpeg", results[0].CoverUrl);
        Assert.Equal("https://cdn.example/b.jpeg", results[1].CoverUrl);
    }

    [Fact]
    public void Resolves_series_urls()
    {
        var source = SourceFor("{}");

        Assert.Equal("god-game", source.ResolveSeriesIdFromUrl(new Uri("https://www.voyce.me/series/god-game/32165")));
        Assert.Null(source.ResolveSeriesIdFromUrl(new Uri("https://example.com/series/god-game")));
    }
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
