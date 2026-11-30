using Maki.Core.Sources;
using Maki.Sources.Tapas;

namespace Maki.Sources.Tests;

public class TapasSourceTests
{
    private static TapasSource SourceFor(Dictionary<string, string> responses) =>
        new(new FakeHttpClientFactory(responses));

    private static SourceChapter ChapterOf(string id) =>
        new("tapas", "202473", id, "Episode 1", 1m, null, null, "en", null);

    [Fact]
    public async Task Search_reads_series_ids_titles_and_creators()
    {
        var source = SourceFor(new() { ["search?q="] = FakeHttpClientFactory.Fixture("tapas-search.html") });

        var results = await source.SearchAsync("solo leveling");

        Assert.Equal(3, results.Count);
        var first = results[0];
        Assert.Equal("202473", first.SourceSeriesId);
        Assert.Equal("Solo Leveling", first.Title);
        Assert.Equal("https://tapas.io/series/202473/info", first.Url);
        Assert.StartsWith("https://us-a.tapas.io/", first.CoverUrl);
        Assert.StartsWith("h-goon", first.Author);
        Assert.StartsWith("Mysterious portals", first.Description);
    }

    [Fact]
    public async Task GetSeries_reads_the_info_page()
    {
        var source = SourceFor(new() { ["series/202473/info"] = FakeHttpClientFactory.Fixture("tapas-info.html") });

        var detail = await source.GetSeriesAsync("202473");

        Assert.Equal("Solo Leveling", detail.Title);
        Assert.Equal("Completed", detail.Status);
        Assert.StartsWith("https://us-a.tapas.io/sa/", detail.CoverUrl);
        Assert.Contains("Sung Jinwoo", detail.Description);
    }

    [Fact]
    public async Task ListChapters_walks_pages_numbers_from_titles_and_marks_paid_episodes_locked()
    {
        var factory = new FakeHttpClientFactory(new()
        {
            ["page=1&"] = FakeHttpClientFactory.Fixture("tapas-episodes-1.json"),
            ["page=2&"] = FakeHttpClientFactory.Fixture("tapas-episodes-2.json")
        });
        var source = new TapasSource(factory);

        var chapters = await source.ListChaptersAsync("202473");

        Assert.Equal(2, factory.Requests.Count);
        Assert.DoesNotContain(chapters, c => c.SourceChapterId == "9999001");
        Assert.Equal([0m, 1m, 2m, 3m, 4m, 5m, 20m, 21m], chapters.Select(c => c.Number!.Value));
        var prologue = chapters[0];
        Assert.Equal("2095753", prologue.SourceChapterId);
        Assert.Equal("Episode 0", prologue.Title);
        Assert.Equal("https://tapas.io/episode/2095753", prologue.Url);
        Assert.Equal(new DateTime(2021, 4, 5, 17, 59, 46, DateTimeKind.Utc), prologue.ReleaseDate);
        Assert.False(prologue.Locked);
        Assert.True(chapters.Single(c => c.Number == 4m).Locked);
        Assert.All(chapters, c => Assert.Equal("en", c.Language));
    }

    [Fact]
    public async Task ListChapters_leaves_a_repeated_title_number_unnumbered()
    {
        var source = SourceFor(new()
        {
            ["episodes"] = """
                {"data":{"pagination":{"has_next":false},"episodes":[
                  {"id":1,"title":"Episode 1","scene":1,"free":true},
                  {"id":2,"title":"Episode 2","scene":2,"free":true},
                  {"id":3,"title":"Special Episode 2","scene":3,"free":true},
                  {"id":4,"title":"Episode 3","scene":4,"free":true},
                  {"id":5,"title":"Episode 4","scene":5,"free":true}]}}
                """
        });

        var chapters = await source.ListChaptersAsync("1");

        Assert.Equal("2", chapters.Single(c => c.Number == 2m).SourceChapterId);
        Assert.Contains(chapters, c => c.Number is null && c.SourceChapterId == "3");
    }

    [Fact]
    public async Task ListChapters_falls_back_to_the_sequence_when_titles_carry_no_number()
    {
        var source = SourceFor(new()
        {
            ["episodes"] = """
                {"data":{"pagination":{"has_next":false},"episodes":[
                  {"id":11,"title":"The Beginning","scene":1,"free":true},
                  {"id":12,"title":"A Storm","scene":2,"free":false,"unlocked":true},
                  {"id":13,"title":"Episode 3","scene":3,"free":false}]}}
                """
        });

        var chapters = await source.ListChaptersAsync("1");

        Assert.Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        Assert.Equal([false, false, true], chapters.Select(c => c.Locked));
    }

    [Fact]
    public async Task ListChapters_without_an_episode_array_throws()
    {
        var source = SourceFor(new() { ["episodes"] = """{"code":500,"data":{}}""" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1"));
    }

    [Fact]
    public async Task GetPages_reads_the_signed_lazy_image_urls()
    {
        var source = SourceFor(new() { ["episode/2099900"] = FakeHttpClientFactory.Fixture("tapas-episode.html") });

        var pages = await source.GetPagesAsync(ChapterOf("2099900"));

        Assert.Equal(3, pages.Pages.Count);
        Assert.All(pages.Pages, p => Assert.Contains("?__token__=exp=", p.Url));
        Assert.All(pages.Pages, p => Assert.DoesNotContain("&amp;", p.Url));
        Assert.Equal("https://tapas.io/", pages.Pages[0].Headers!["Referer"]);
    }

    [Fact]
    public async Task GetPages_of_a_paywalled_episode_throws_locked()
    {
        var source = SourceFor(new() { ["episode/2099909"] = FakeHttpClientFactory.Fixture("tapas-episode-locked.html") });

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("2099909")));
    }

    [Fact]
    public async Task GetPages_of_an_unknown_layout_throws()
    {
        var source = SourceFor(new() { ["episode/1"] = "<html><body><p>Something else</p></body></html>" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(ChapterOf("1")));
    }

    [Fact]
    public async Task Resolves_numeric_and_slug_series_urls()
    {
        var source = SourceFor(new() { ["series/solo-leveling-comic/info"] = FakeHttpClientFactory.Fixture("tapas-info.html") });

        Assert.Equal("202473", await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/series/202473/info")));
        Assert.Equal("202473", await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/series/solo-leveling-comic/info")));
        Assert.Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://example.com/series/1")));
    }
}
