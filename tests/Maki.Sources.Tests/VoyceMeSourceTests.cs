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
            {"data":{"voyce_chapters":[{"id":5,"locks":[
              {"is_active":false,"start_date":null,"end_date":null},
              {"is_active":true,"start_date":"2026-11-01T00:00:00+00:00","end_date":"2026-12-08T00:00:00+00:00"}]}],
             "voyce_chapter_images":[{"image":"chapter_panels/a.jpeg"}]}}
            """);

        var ex = await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("5")));

        Assert.Equal(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero), ex.UnlockAt);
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
