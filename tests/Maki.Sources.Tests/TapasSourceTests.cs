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
        Assert.False(first.UserGenerated);
    }

    [Fact]
    public async Task Search_marks_community_comics_as_user_made()
    {
        const string html = """
            <ul class="content-list-wrap"><li class="search-item-wrap"><div class="title-section">
            <p class="title force mbx"><a class="link" data-series-id="209105" data-series-type="COMMUNITY"
            href="/series/Fools_In_Love"><strong>Fools</strong> <strong>In</strong> <strong>Love</strong></a></p>
            <p class="sub-title force mbm"><span>by</span> <a class="link" href="/graygrey">GRAYGREY</a></p>
            </div></li></ul>
            """;
        var source = SourceFor(new() { ["search?q="] = html });

        var result = Assert.Single(await source.SearchAsync("Fools in Love"));

        Assert.Equal("Fools In Love", result.Title);
        Assert.Equal("GRAYGREY", result.Author);
        Assert.True(result.UserGenerated);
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

    private static string Episodes(IEnumerable<(int Id, string Title)> episodes, bool hasNext = false) =>
        "{\"data\":{\"pagination\":{\"has_next\":" + (hasNext ? "true" : "false") + "},\"episodes\":[" +
        string.Join(",", episodes.Select(e => $"{{\"id\":{e.Id},\"title\":\"{e.Title}\",\"scene\":{e.Id},\"free\":true}}")) +
        "]}}";

    [Fact]
    public async Task New_untitled_episodes_never_renumber_the_ones_already_listed()
    {
        // 16 of the first 20 titles carry a number: titles win. Ten more untitled episodes would drop the
        // whole list below the share, but the decision only reads the oldest 20.
        var first = Enumerable.Range(1, 20)
            .Select(i => (i, i <= 16 ? $"Episode {i}" : $"Interlude {(char)('A' + i)}"))
            .ToList();
        var later = first.Concat(Enumerable.Range(21, 10).Select(i => (i, $"A Quiet Day {(char)('A' + i % 26)}"))).ToList();

        var before = await SourceFor(new() { ["episodes"] = Episodes(first) }).ListChaptersAsync("1");
        var after = await SourceFor(new() { ["episodes"] = Episodes(later) }).ListChaptersAsync("1");

        foreach (var chapter in before)
        {
            var same = after.Single(c => c.SourceChapterId == chapter.SourceChapterId);
            Assert.Equal((chapter.Number, chapter.Title), (same.Number, same.Title));
        }

        Assert.Equal(5m, before.Single(c => c.SourceChapterId == "5").Number);
        Assert.Equal(30, after.Count);
    }

    [Fact]
    public async Task A_season_that_restarts_its_numbers_without_saying_so_lists_the_repeats_unnumbered()
    {
        var episodes = Enumerable.Range(1, 12).Select(i => (i, $"Episode {(i - 1) % 6 + 1}")).ToList();

        var chapters = await SourceFor(new() { ["episodes"] = Episodes(episodes) }).ListChaptersAsync("1");

        Assert.Equal(Enumerable.Range(1, 6).Select(i => (decimal?)i).Concat(Enumerable.Repeat((decimal?)null, 6)),
            chapters.OrderBy(c => int.Parse(c.SourceChapterId)).Select(c => c.Number));
    }

    [Theory]
    [InlineData("Episode 1", "Episode 2")]
    [InlineData("The Beginning", "A Storm")]
    public async Task A_young_series_keeps_every_number_as_it_grows(string first, string second)
    {
        var all = new List<(int, string)> { (1, "Prologue"), (2, first), (3, second), (4, "Notice"), (5, "Interlude") }
            .Concat(Enumerable.Range(6, 30).Select(i => (i, i % 3 == 0 ? $"Side Story {i}" : $"Day {(char)('A' + i % 26)}")))
            .ToList();
        IReadOnlyList<SourceChapter>? earlier = null;
        for (var count = 1; count <= all.Count; count++)
        {
            var listed = await SourceFor(new() { ["episodes"] = Episodes(all.Take(count)) }).ListChaptersAsync("1");
            foreach (var chapter in earlier ?? [])
            {
                var same = listed.Single(c => c.SourceChapterId == chapter.SourceChapterId);
                Assert.Equal((chapter.Number, chapter.Volume, chapter.Title), (same.Number, same.Volume, same.Title));
            }

            earlier = listed;
        }

        Assert.Equal(0m, earlier!.Single(c => c.SourceChapterId == "1").Number);
        Assert.Equal(1m, earlier!.Single(c => c.SourceChapterId == "2").Number);
        Assert.Equal(2m, earlier!.Single(c => c.SourceChapterId == "3").Number);
    }

    [Fact]
    public async Task Dotted_titles_give_the_numbers_and_everything_else_is_an_extra()
    {
        // From The Beginning After the End, where scene 17 is a wallpaper post and scene 18 is chapter 17.
        string[] titles =
        [
            "1. The End of the Tunnel", "2. My Life Now", "Extra (BTS + free wallpapers!)", "3. My Life Now (2)", "Season 2 Teaser",
            "4. Ups and Downs", "9/23: Live Q&A", "TBATE Vol. 2 Available Now!", "Side Story - Jasmine: Wind-Borne Ep. 1",
            "4. Ups and Downs", "Episode 5", "6.5. In Between", "7."
        ];
        var chapters = await SourceFor(new() { ["episodes"] = Episodes([.. titles.Select((t, i) => (i + 1, t))]) })
            .ListChaptersAsync("1");

        // Episodes 5 and 7, the teaser and the Q&A, are notices and not listed.
        decimal?[] expected = [1, 2, null, 3, 4, null, null, null, 5, 6.5m, 7];
        Assert.Equal(expected, chapters.OrderBy(c => int.Parse(c.SourceChapterId)).Select(c => c.Number));
        Assert.All(chapters, c => Assert.Null(c.Volume));
        Assert.DoesNotContain(chapters, c => c.SourceChapterId is "5" or "7");
    }

    [Fact]
    public void A_dotted_run_that_starts_over_counts_on_as_a_new_season()
    {
        var first = Enumerable.Range(1, 12).Select(i => $"{i}. X").ToList();

        Assert.Equal([12m, null, 13m, 14m], TapasSource.DottedNumbers([.. first, "Season 2 Teaser", "1. Y", "2. Y"])!.Skip(11));
        Assert.Equal([1m, 2m, 3m, 4m], TapasSource.DottedNumbers(["1. X", "2. X", "[S2] 1. Y", "S2 Episode 2"])!);
        // Too early for a season, so a repeat.
        Assert.Equal([1m, 2m, null, 3m], TapasSource.DottedNumbers(["1. X", "2. X", "1. X", "3. X"])!);
    }

    /// <summary>Only a season starts the count over: after "0. Hiatus" or a numbered notice every later episode would get another number.</summary>
    [Fact]
    public void A_notice_in_the_middle_of_a_dotted_run_does_not_start_a_season()
    {
        var first = Enumerable.Range(1, 10).Select(i => $"{i}. X").ToList();

        Assert.Equal([10m, null, 11m], TapasSource.DottedNumbers([.. first, "0. Hiatus", "11. K"])!.Skip(9));
        Assert.Equal([10m, null, 11m], TapasSource.DottedNumbers([.. first, "1. Hiatus Notice", "11. K"])!.Skip(9));
        Assert.Equal([10m, null, 11m, 12m], TapasSource.DottedNumbers([.. first, "0. Prologue", "1. Y", "2. Y"])!.Skip(9));
        Assert.Equal([10m, 11m, 12m], TapasSource.DottedNumbers([.. first, "1. Prologue", "2. Y"])!.Skip(9));
    }

    [Fact]
    public void A_dotted_prologue_does_not_take_the_first_episodes_number()
    {
        Assert.Equal([null, 1m, 2m], TapasSource.DottedNumbers(["1. Prologue", "1. A", "2. B"])!);
        Assert.Equal([1m, 2m, 3m], TapasSource.DottedNumbers(["1. Prologue", "2. A", "3. B"])!);
    }

    [Theory]
    [InlineData("1... and Nothing", "2... and Something")]
    [InlineData("2024.12.25 Something", "The Storm")]
    [InlineData("10.000 Years Ago", "The Storm")]
    [InlineData("The Beginning", "2. A Storm")]
    public async Task Titles_that_do_not_start_a_dotted_run_still_use_the_sequence(string first, string second)
    {
        var chapters = await SourceFor(new() { ["episodes"] = Episodes([(1, first), (2, second)]) }).ListChaptersAsync("1");

        Assert.Equal([1m, 2m], chapters.Select(c => c.Number!.Value));
    }

    [Fact]
    public async Task An_episode_without_a_title_is_listed_untitled()
    {
        var source = SourceFor(new()
        {
            ["episodes"] = """
                {"data":{"pagination":{"has_next":false},"episodes":[
                  {"id":1,"title":"","scene":1,"free":true},
                  {"id":2,"scene":2,"free":true}]}}
                """
        });

        var chapters = await source.ListChaptersAsync("1");

        Assert.Equal([1m, 2m], chapters.Select(c => c.Number!.Value));
        Assert.All(chapters, c => Assert.Null(c.Title));
    }

    [Fact]
    public async Task Episodes_with_the_same_unnumbered_title_stay_apart()
    {
        var episodes = Enumerable.Range(1, 10)
            .Select(i => (i, i is 4 or 8 ? "Special" : $"Episode {i}"))
            .ToList();

        var chapters = await SourceFor(new() { ["episodes"] = Episodes(episodes) }).ListChaptersAsync("1");

        Assert.Equal(10, chapters.Count);
        Assert.Equal(["Special", "Special (2)"], chapters.Where(c => c.Number is null).Select(c => c.Title).Order());
    }

    private static string Paid(params (string Title, bool Free)[] episodes) =>
        "{\"data\":{\"pagination\":{\"has_next\":false},\"episodes\":[" +
        string.Join(",", episodes.Select((e, i) =>
            $"{{\"id\":{i + 1},\"title\":\"{e.Title}\",\"scene\":{i + 1},\"free\":{(e.Free ? "true" : "false")}}}")) +
        "]}}";

    [Fact]
    public async Task A_licensed_series_leaves_out_its_notices_and_opens_with_the_prologue()
    {
        // From SSS-Class Revival Hunter and other licensed series, December 2026.
        var source = SourceFor(new()
        {
            ["episodes"] = Paid(
                ("Prologue", true), ("1. A Loser's Envy", true), ("2. The Real Flame Emperor", false),
                ("Crossover Contest with I Married the Male Lead's Dad", true), ("Special Announcement: End of Season 1", true),
                ("Seven seas collaboration", true), ("3. Talent", false), ("SE 1. Day One", true), ("The Contest", false),
                ("Side Story: The Announcement", true), ("Final Chapter", true), ("Halloween Special", true))
        });

        var listing = await source.ListWithNoticesAsync("1");

        Assert.Equal(["4", "5", "6"], listing.Notices!.Select(n => n.SourceChapterId));
        Assert.Equal(["1", "2", "3", "7", "8", "9", "10", "11", "12"],
            listing.Chapters.Select(c => c.SourceChapterId).OrderBy(int.Parse));
        Assert.Equal("Prologue", listing.Chapters.Single(c => c.Number == 0m).Title);
        Assert.Equal(3m, listing.Chapters.Single(c => c.SourceChapterId == "7").Number);
    }

    [Fact]
    public async Task A_community_comic_leaves_out_only_what_its_title_calls_a_notice()
    {
        var source = SourceFor(new()
        {
            ["episodes"] = Episodes([(1, "Episode 1"), (2, "Hiatus notice"), (3, "Snow Splash"), (4, "Episode 2"), (5, "Capitulo Final")])
        });

        Assert.Equal(["1", "3", "4", "5"], (await source.ListChaptersAsync("1")).Select(c => c.SourceChapterId).Order());
    }

    /// <summary>An episode numbered by its place keeps that number, so the ones after it keep theirs.</summary>
    [Fact]
    public async Task A_notice_in_a_series_without_numbers_stays_listed()
    {
        var source = SourceFor(new() { ["episodes"] = Episodes([(1, "The Beginning"), (2, "Hiatus notice"), (3, "A Storm")]) });

        Assert.Equal([1m, 2m, 3m], (await source.ListChaptersAsync("1")).Select(c => c.Number!.Value));
    }

    [Fact]
    public async Task A_prologue_beside_an_episode_zero_stays_unnumbered()
    {
        var source = SourceFor(new() { ["episodes"] = Episodes([(1, "Prologue"), (2, "Episode 0"), (3, "Episode 1")]) });

        var chapters = await source.ListChaptersAsync("1");

        Assert.Equal("2", chapters.Single(c => c.Number == 0m).SourceChapterId);
        Assert.Null(chapters.Single(c => c.SourceChapterId == "1").Number);
    }

    [Fact]
    public async Task ListChapters_without_pagination_throws_instead_of_reading_as_complete()
    {
        var source = SourceFor(new() { ["episodes"] = """{"data":{"episodes":[{"id":1,"title":"Episode 1","scene":1,"free":true}]}}""" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1"));
    }

    [Fact]
    public async Task ListChapters_that_still_has_pages_at_the_cap_throws()
    {
        var source = SourceFor(new() { ["episodes"] = Episodes([(1, "Episode 1")], hasNext: true) });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1"));
    }

    [Fact]
    public async Task GetPages_of_a_paywall_with_preview_panels_throws_locked()
    {
        var source = SourceFor(new()
        {
            ["episode/2099909"] = """
                <html><body><div class="viewer viewer--filtered">
                  <div class="js-viewer-filter"><div class="viewer__filter">Unlock episode</div></div>
                  <article class="viewer__body js-episode-article main__body">
                    <img class="content__img js-lazy" data-src="https://us-a.tapas.io/pc/aa/preview.jpg?__token__=exp=1">
                  </article>
                </div></body></html>
                """
        });

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("2099909")));
    }

    [Fact]
    public async Task A_non_numeric_id_is_refused_before_any_request()
    {
        var factory = new FakeHttpClientFactory([]);
        var source = new TapasSource(factory);

        await Assert.ThrowsAsync<ArgumentException>(() => source.ListChaptersAsync("1/../../x"));
        await Assert.ThrowsAsync<ArgumentException>(() => source.GetSeriesAsync("abc"));
        await Assert.ThrowsAsync<ArgumentException>(() => source.GetPagesAsync(ChapterOf("1?x=2")));
        Assert.Empty(factory.Requests);
    }

    [Fact]
    public async Task Resolving_a_dead_slug_url_answers_null()
    {
        var source = SourceFor(new());

        Assert.Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/series/gone/info")));
        Assert.Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/episode/123")));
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
