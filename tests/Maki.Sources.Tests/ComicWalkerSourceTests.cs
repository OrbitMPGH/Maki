using Maki.Core.Parsing;
using Maki.Sources.ComicWalker;
namespace Maki.Sources.Tests;
public class ComicWalkerSourceTests {
    private static ComicWalkerSource SourceFor(Dictionary<string, string> responses) => new(new FakeHttpClientFactory(responses));
    private static ComicWalkerSource WithSearch() => SourceFor(new() { ["search/keywords"] = Fix("comicwalker-search.json") });
    private static ComicWalkerSource WithWork() => SourceFor(new() { ["details/work"] = Fix("comicwalker-work.json") });
    [Fact] public async Task Search_maps_code_title_and_cover() {
        var results = await WithSearch().SearchAsync("リゼロ");
        Equal(6, results.Count);
        var first = results[0];
        Equal("KC_002386_S", first.SourceSeriesId);
        Equal("Ｒｅ：ゼロから始める異世界生活 第四章 聖域と強欲の魔女", first.Title);
        Equal("https://comic-walker.com/detail/KC_002386_S", first.Url);
        Equal("https://cdn.comic-walker.com/integration/bibliodb/cover-image/prd/image/bw/coverImage_3688754.jpg", first.CoverUrl);
    }
    [Fact] public async Task Search_pages_by_offset_until_pagination_total_is_reached() {
        var source = SourceFor(new() { ["offset=0"] = Fix("comicwalker-search-page1.json"), ["offset=30"] = Fix("comicwalker-search-page2.json") });
        var results = await source.SearchAsync("リゼロ");
        Equal(35, results.Count);
        Equal("KC_000000_S", results[0].SourceSeriesId);
        Equal("KC_000029_S", results[29].SourceSeriesId);
        Equal("KC_000034_S", results[34].SourceSeriesId);
    }
    [Fact] public async Task Search_stops_when_the_server_ignores_offset_and_repeats_the_first_page() {
        var factory = Http(new() { ["api/search/keywords"] = Fix("comicwalker-search-page1.json") });
        var source = new ComicWalkerSource(factory);
        var results = await source.SearchAsync("リゼロ");
        Equal(30, results.Count);
        Equal(2, factory.Requests.Count);
    }
    [Fact] public async Task GetSeries_maps_title_status_and_cover() {
        var detail = await WithWork().GetSeriesAsync("KC_002386_S");
        Equal("KC_002386_S", detail.SourceSeriesId);
        Equal("Ｒｅ：ゼロから始める異世界生活 第四章 聖域と強欲の魔女", detail.Title);
        Equal("https://comic-walker.com/detail/KC_002386_S", detail.Url);
        Equal("Ongoing", detail.Status);
        NotNull(detail.CoverUrl);
        NotNull(detail.Description);
    }
    [Fact] public async Task ListChapters_drops_pr_and_inactive_episodes() {
        var chapters = await WithWork().ListChaptersAsync("KC_002386_S");
        Equal(5, chapters.Count);
        All(chapters, c => Equal("ja", c.Language));
        DoesNotContain(chapters, c => c.Title!.Contains("投票"));
        DoesNotContain(chapters, c => c.NumberRaw!.Contains("第69話"));
    }
    [Fact] public async Task ListChapters_appends_subtitle_when_present() { var chapters = await WithWork().ListChaptersAsync("KC_002386_S"); var first = Single(chapters, c => c.Number == 1m); Equal("第1話　帰り着いた場所で - 外伝", first.Title); Equal("https://comic-walker.com/detail/KC_002386_S/episodes/KC_0023860000100011_E", first.Url); }
    [Fact] public async Task ListChapters_is_normalized() { var chapters = await WithWork().ListChaptersAsync("KC_002386_S"); var numbers = chapters.Select(c => c.Number).ToList(); Equal(numbers.Distinct().Count(), numbers.Count); }
    [Fact] public async Task ListChapters_throws_when_latestEpisodes_is_missing() {
        var source = SourceFor(new() { ["details/work"] = "{\"work\":{\"code\":\"KC_002386_S\",\"title\":\"t\",\"language\":\"ja\"}}" });
        var ex = await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("KC_002386_S"));
        Contains("details/work", ex.Message);
    }
    [Fact] public async Task ListChapters_throws_when_result_is_not_an_array() {
        var source = SourceFor(new() { ["details/work"] = "{\"work\":{\"code\":\"KC_002386_S\",\"title\":\"t\",\"language\":\"ja\"},\"latestEpisodes\":{\"result\":{}}}" });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("KC_002386_S"));
    }
    [Fact] public async Task ListChapters_throws_when_an_eligible_episode_is_missing_id_or_code() {
        var source = SourceFor(new() {
            ["details/work"] = """
                {"work":{"code":"KC_002386_S","title":"t","language":"ja"},
                 "latestEpisodes":{"result":[
                    {"type":"normal","isActive":true,"code":"C1","title":"第1話"}
                 ]}}
                """
        });
        await ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("KC_002386_S"));
    }
    [Fact] public async Task ListChapters_falls_back_to_episodeNo_when_title_is_missing() {
        var source = SourceFor(new() {
            ["details/work"] = """
                {"work":{"code":"KC_002386_S","title":"t","language":"ja"},
                 "latestEpisodes":{"result":[
                    {"id":"e1","code":"C1","title":"","type":"normal","isActive":true,
                     "internal":{"episodeNo":42}}
                 ]}}
                """
        });
        var chapters = await source.ListChaptersAsync("KC_002386_S");
        var chapter = Single(chapters);
        Equal("42", chapter.Title);
    }
    [Fact] public async Task ListChapters_falls_back_to_code_when_title_and_episodeNo_are_missing() {
        var source = SourceFor(new() {
            ["details/work"] = """
                {"work":{"code":"KC_002386_S","title":"t","language":"ja"},
                 "latestEpisodes":{"result":[
                    {"id":"e1","code":"C1","title":"","type":"normal","isActive":true}
                 ]}}
                """
        });
        var chapters = await source.ListChaptersAsync("KC_002386_S");
        var chapter = Single(chapters);
        Equal("C1", chapter.Title);
    }
    [Fact] public async Task ListChapters_returns_empty_for_a_genuinely_empty_result() {
        var source = SourceFor(new() { ["details/work"] = "{\"work\":{\"code\":\"KC_002386_S\",\"title\":\"t\",\"language\":\"ja\"},\"latestEpisodes\":{\"total\":0,\"result\":[]}}" });
        Empty(await source.ListChaptersAsync("KC_002386_S"));
    }
    [Theory] [InlineData("第73話②　あなたのその勇気", 73.2)]
    [InlineData("第70話 後編　空白の生", 70.3)]
    [InlineData("第70話 前編　空白の生", 70.1)]
    [InlineData("第69話➁　ド派手な初陣", 69.2)]
    [InlineData("第60話 後編②　エリオール大森林の永久凍土", 60.32)]
    [InlineData("第48話前編①　ガーフィールの結界", 48.11)]
    [InlineData("第8話　試験結果", 8)]
    public void ChapterNumber_parses_plan_samples(string title, decimal expected) { Equal(expected, ChapterNumberParser.Parse(title).NumberWithPart); }
    [Fact] public void ChapterNumber_falls_back_to_ChapterNumberParser() { Equal(12m, ChapterNumberParser.Parse("Chapter 12").NumberWithPart); }
    [Theory] [InlineData("第٣話")]
    public void ChapterNumber_does_not_throw_on_non_ascii_digits(string title) { Null(ChapterNumberParser.Parse(title).NumberWithPart); }
    [Fact] public void ChapterNumber_folds_fullwidth_digits() { Equal(12m, ChapterNumberParser.Parse("第１２話").NumberWithPart); }
    [Fact] public void ChapterNumber_returns_null_for_unparseable_text() { Null(ChapterNumberParser.Parse("特別読み切り").NumberWithPart); }
    [Fact] public async Task GetPages_sorts_by_page_and_carries_XorKeyHex_with_null_headers() {
        var source = SourceFor(new() { ["contents/viewer"] = Fix("comicwalker-viewer.json") });
        var pages = await source.GetPagesAsync(new SourceChapter("comicwalker", "KC_002386_S", "018d6d6c-d9ac-77f4-b984-b753dcb562cd", "第1話", 1m, null, null, "ja", null));
        Equal(5, pages.Pages.Count);
        Null(pages.Pages[0].Headers);
        Equal("f6424e5dccf22015", pages.Pages[0].XorKeyHex);
        Contains("/1_", pages.Pages[0].Url);
        Contains("/2_", pages.Pages[1].Url);
        Contains("/3_", pages.Pages[2].Url);
        Contains("/4_", pages.Pages[3].Url);
        Contains("/5_", pages.Pages[4].Url);
    }
    [Fact] public async Task GetPages_throws_ChapterLocked_for_empty_manuscripts() {
        var source = SourceFor(new() { ["contents/viewer"] = Fix("comicwalker-viewer-locked.json") });
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("comicwalker", "KC_002386_S", "018d6d6d-1243-7a74-9693-91c7aaf90359", "第8話", 8m, null, null, "ja", null)));
    }
    [Fact] public async Task GetPages_rejects_non_xor_drmMode() {
        var source = SourceFor(new() { ["contents/viewer"] = "{\"manuscripts\":[{\"drmMode\":\"aes\",\"drmHash\":\"abc\",\"drmImageUrl\":\"https://cdn.comic-walker.com/x.webp\",\"page\":1}]}" });
        await ThrowsAsync<NotSupportedException>(() => source.GetPagesAsync(new SourceChapter("comicwalker", "KC_002386_S", "some-id", "第1話", 1m, null, null, "ja", null)));
    }
    [Fact] public async Task GetPages_throws_on_a_manuscript_missing_drmImageUrl_or_drmHash() {
        var source = SourceFor(new() { ["contents/viewer"] = "{\"manuscripts\":[{\"drmMode\":\"xor\",\"page\":1}]}" });
        var ex = await ThrowsAsync<InvalidOperationException>(() => source.GetPagesAsync(new SourceChapter("comicwalker", "KC_002386_S", "some-id", "第1話", 1m, null, null, "ja", null)));
        Contains("contents/viewer", ex.Message);
    }
    [Fact] public async Task Unexpected_search_shape_throws_InvalidOperationException_with_url_and_body() {
        var source = SourceFor(new() { ["search/keywords"] = "{\"oops\":true}" });
        var ex = await ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("リゼロ"));
        Contains("search/keywords", ex.Message);
        Contains("oops", ex.Message);
    }
}
