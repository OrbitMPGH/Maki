using Maki.Sources.Tapas;
namespace Maki.Sources.Tests;
public class TapasSourceTests {
    private static TapasSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    private static SourceChapter ChapterOf(string id) => new("tapas", "202473", id, "Episode 1", 1m, null, null, "en", null);
    [Fact] public async Task Search_reads_series_ids_titles_and_creators() {
        var source = SourceFor(new() { ["search?q="] = Fix("tapas-search.html") });
        var results = await source.SearchAsync("solo leveling");
        Equal(3, results.Count);
        var first = results[0];
        Equal("202473", first.SourceSeriesId);
        Equal("Solo Leveling", first.Title);
        Equal("https://tapas.io/series/202473/info", first.Url);
        StartsWith("https://us-a.tapas.io/", first.CoverUrl);
        StartsWith("h-goon", first.Author);
        StartsWith("Mysterious portals", first.Description);
    }
    [Fact] public async Task GetSeries_reads_the_info_page() {
        var source = SourceFor(new() { ["series/202473/info"] = Fix("tapas-info.html") });
        var detail = await source.GetSeriesAsync("202473");
        Equal("Solo Leveling", detail.Title);
        Equal("Completed", detail.Status);
        StartsWith("https://us-a.tapas.io/sa/", detail.CoverUrl);
        Contains("Sung Jinwoo", detail.Description);
    }
    [Fact] public async Task ListChapters_walks_pages_numbers_from_titles_and_marks_paid_episodes_locked() {
        var factory = Http(new() { ["page=1&"] = Fix("tapas-episodes-1.json"), ["page=2&"] = Fix("tapas-episodes-2.json") });
        var source = new TapasSource(factory);
        var chapters = await source.ListChaptersAsync("202473");
        Equal(2, factory.Requests.Count);
        DoesNotContain(chapters, c => c.SourceChapterId == "9999001");
        Equal([0m, 1m, 2m, 3m, 4m, 5m, 20m, 21m], chapters.Select(c => c.Number!.Value));
        var prologue = chapters[0];
        Equal("2095753", prologue.SourceChapterId);
        Equal("Episode 0", prologue.Title);
        Equal("https://tapas.io/episode/2095753", prologue.Url);
        Equal(Utc(2021, 4, 5, 17, 59, 46), prologue.ReleaseDate);
        False(prologue.Locked);
        True(chapters.Single(c => c.Number == 4m).Locked);
        All(chapters, c => Equal("en", c.Language));
    }
    [Fact] public async Task ListChapters_leaves_a_repeated_title_number_unnumbered() {
        var source = SourceFor(new() {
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
        Equal("2", chapters.Single(c => c.Number == 2m).SourceChapterId);
        Contains(chapters, c => c.Number is null && c.SourceChapterId == "3");
    }
    [Fact] public async Task ListChapters_falls_back_to_the_sequence_when_titles_carry_no_number() {
        var source = SourceFor(new() {
            ["episodes"] = """
                {"data":{"pagination":{"has_next":false},"episodes":[
                  {"id":11,"title":"The Beginning","scene":1,"free":true},
                  {"id":12,"title":"A Storm","scene":2,"free":false,"unlocked":true},
                  {"id":13,"title":"Episode 3","scene":3,"free":false}]}}
                """
        });
        var chapters = await source.ListChaptersAsync("1");
        Equal([1m, 2m, 3m], chapters.Select(c => c.Number!.Value));
        Equal([false, false, true], chapters.Select(c => c.Locked));
    }
    [Fact] public async Task ListChapters_without_an_episode_array_throws() {
        var source = SourceFor(new() { ["episodes"] = """{"code":500,"data":{}}""" });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1"));
    }
    [Fact] public async Task GetPages_reads_the_signed_lazy_image_urls() {
        var source = SourceFor(new() { ["episode/2099900"] = Fix("tapas-episode.html") });
        var pages = await source.GetPagesAsync(ChapterOf("2099900"));
        Equal(3, pages.Pages.Count);
        All(pages.Pages, p => Contains("?__token__=exp=", p.Url));
        All(pages.Pages, p => DoesNotContain("&amp;", p.Url));
        Equal("https://tapas.io/", pages.Pages[0].Headers!["Referer"]);
    }
    [Fact] public async Task GetPages_of_a_paywalled_episode_throws_locked() {
        var source = SourceFor(new() { ["episode/2099909"] = Fix("tapas-episode-locked.html") });
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("2099909")));
    }
    [Fact] public async Task GetPages_of_an_unknown_layout_throws() {
        var source = SourceFor(new() { ["episode/1"] = "<html><body><p>Something else</p></body></html>" });
        await ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(ChapterOf("1")));
    }
    private static string Episodes(IEnumerable<(int Id, string Title)> episodes, bool hasNext = false) => "{\"data\":{\"pagination\":{\"has_next\":" + (hasNext ? "true" : "false") + "},\"episodes\":[" + string.Join(",", episodes.Select(e => $"{{\"id\":{e.Id},\"title\":\"{e.Title}\",\"scene\":{e.Id},\"free\":true}}")) + "]}}";
    [Fact] public async Task New_untitled_episodes_never_renumber_the_ones_already_listed() {
        var first = Enumerable.Range(1, 20).Select(i => (i, i <= 16 ? $"Episode {i}" : $"Interlude {(char)('A' + i)}")).ToList();
        var later = first.Concat(Enumerable.Range(21, 10).Select(i => (i, $"A Quiet Day {(char)('A' + i % 26)}"))).ToList();
        var before = await SourceFor(new() { ["episodes"] = Episodes(first) }).ListChaptersAsync("1");
        var after = await SourceFor(new() { ["episodes"] = Episodes(later) }).ListChaptersAsync("1");
        foreach (var chapter in before) { var same = after.Single(c => c.SourceChapterId == chapter.SourceChapterId); Equal((chapter.Number, chapter.Title), (same.Number, same.Title)); }
        Equal(5m, before.Single(c => c.SourceChapterId == "5").Number);
        Equal(30, after.Count);
    }
    [Fact] public async Task A_season_that_restarts_its_numbers_without_saying_so_lists_the_repeats_unnumbered() {
        var episodes = Enumerable.Range(1, 12).Select(i => (i, $"Episode {(i - 1) % 6 + 1}")).ToList();
        var chapters = await SourceFor(new() { ["episodes"] = Episodes(episodes) }).ListChaptersAsync("1");
        Equal(Enumerable.Range(1, 6).Select(i => (decimal?)i).Concat(Enumerable.Repeat((decimal?)null, 6)), chapters.OrderBy(c => int.Parse(c.SourceChapterId)).Select(c => c.Number));
    }
    [Theory] [InlineData("Episode 1", "Episode 2")]
    [InlineData("The Beginning", "A Storm")]
    public async Task A_young_series_keeps_every_number_as_it_grows(string first, string second) {
        var all = new List<(int, string)> { (1, "Prologue"), (2, first), (3, second), (4, "Notice"), (5, "Interlude") }
            .Concat(Enumerable.Range(6, 30).Select(i => (i, i % 3 == 0 ? $"Side Story {i}" : $"Day {(char)('A' + i % 26)}"))).ToList();
        IReadOnlyList<SourceChapter>? earlier = null;
        for (var count = 1; count <= all.Count; count++) {
            var listed = await SourceFor(new() { ["episodes"] = Episodes(all.Take(count)) }).ListChaptersAsync("1");
            foreach (var chapter in earlier ?? []) { var same = listed.Single(c => c.SourceChapterId == chapter.SourceChapterId); Equal((chapter.Number, chapter.Volume, chapter.Title), (same.Number, same.Volume, same.Title)); }
            earlier = listed;
        }
        Null(earlier!.Single(c => c.SourceChapterId == "1").Number);
        Equal(1m, earlier!.Single(c => c.SourceChapterId == "2").Number);
        Equal(2m, earlier!.Single(c => c.SourceChapterId == "3").Number);
    }
    [Fact] public async Task An_episode_without_a_title_is_listed_untitled() {
        var source = SourceFor(new() {
            ["episodes"] = """
                {"data":{"pagination":{"has_next":false},"episodes":[
                  {"id":1,"title":"","scene":1,"free":true},
                  {"id":2,"scene":2,"free":true}]}}
                """
        });
        var chapters = await source.ListChaptersAsync("1");
        Equal([1m, 2m], chapters.Select(c => c.Number!.Value));
        All(chapters, c => Null(c.Title));
    }
    [Fact] public async Task Episodes_with_the_same_unnumbered_title_stay_apart() {
        var episodes = Enumerable.Range(1, 10).Select(i => (i, i is 4 or 8 ? "Special" : $"Episode {i}")).ToList();
        var chapters = await SourceFor(new() { ["episodes"] = Episodes(episodes) }).ListChaptersAsync("1");
        Equal(10, chapters.Count);
        Equal(["Special", "Special (2)"], chapters.Where(c => c.Number is null).Select(c => c.Title).Order());
    }
    [Fact] public async Task ListChapters_without_pagination_throws_instead_of_reading_as_complete() {
        var source = SourceFor(new() { ["episodes"] = """{"data":{"episodes":[{"id":1,"title":"Episode 1","scene":1,"free":true}]}}""" });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1"));
    }
    [Fact] public async Task ListChapters_that_still_has_pages_at_the_cap_throws() {
        var source = SourceFor(new() { ["episodes"] = Episodes([(1, "Episode 1")], hasNext: true) });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("1"));
    }
    [Fact] public async Task GetPages_of_a_paywall_with_preview_panels_throws_locked() {
        var source = SourceFor(new() {
            ["episode/2099909"] = """
                <html><body><div class="viewer viewer--filtered">
                  <div class="js-viewer-filter"><div class="viewer__filter">Unlock episode</div></div>
                  <article class="viewer__body js-episode-article main__body">
                    <img class="content__img js-lazy" data-src="https://us-a.tapas.io/pc/aa/preview.jpg?__token__=exp=1">
                  </article>
                </div></body></html>
                """
        });
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(ChapterOf("2099909")));
    }
    [Fact] public async Task A_non_numeric_id_is_refused_before_any_request() {
        var factory = new FakeHttpClientFactory([]);
        var source = new TapasSource(factory);
        await ThrowsAsync<ArgumentException>(() => source.ListChaptersAsync("1/../../x"));
        await ThrowsAsync<ArgumentException>(() => source.GetSeriesAsync("abc"));
        await ThrowsAsync<ArgumentException>(() => source.GetPagesAsync(ChapterOf("1?x=2")));
        Empty(factory.Requests);
    }
    [Fact] public async Task Resolving_a_dead_slug_url_answers_null() { var source = SourceFor(new()); Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/series/gone/info"))); Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/episode/123"))); }
    [Fact] public async Task Resolves_numeric_and_slug_series_urls() {
        var source = SourceFor(new() { ["series/solo-leveling-comic/info"] = Fix("tapas-info.html") });
        Equal("202473", await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/series/202473/info")));
        Equal("202473", await source.ResolveSeriesIdFromUrlAsync(new Uri("https://tapas.io/series/solo-leveling-comic/info")));
        Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://example.com/series/1")));
    }
}
