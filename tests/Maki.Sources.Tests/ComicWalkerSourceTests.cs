using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.ComicWalker;

namespace Maki.Sources.Tests;

public class ComicWalkerSourceTests
{
    private static ComicWalkerSource SourceFor(Dictionary<string, string> responses) =>
        new(new FakeHttpClientFactory(responses));

    private static ComicWalkerSource WithSearch() =>
        SourceFor(new() { ["search/keywords"] = FakeHttpClientFactory.Fixture("comicwalker-search.json") });

    private static ComicWalkerSource WithWork() =>
        SourceFor(new() { ["details/work"] = FakeHttpClientFactory.Fixture("comicwalker-work.json") });

    [Fact]
    public async Task Search_maps_code_title_and_cover()
    {
        var results = await WithSearch().SearchAsync("リゼロ");

        Assert.Equal(6, results.Count);
        var first = results[0];
        Assert.Equal("KC_002386_S", first.SourceSeriesId);
        Assert.Equal("Ｒｅ：ゼロから始める異世界生活 第四章 聖域と強欲の魔女", first.Title);
        Assert.Equal("https://comic-walker.com/detail/KC_002386_S", first.Url);
        Assert.Equal(
            "https://cdn.comic-walker.com/integration/bibliodb/cover-image/prd/image/bw/coverImage_3688754.jpg",
            first.CoverUrl);
    }

    [Fact]
    public async Task Search_pages_by_offset_until_pagination_total_is_reached()
    {
        var source = SourceFor(new()
        {
            ["offset=0"] = FakeHttpClientFactory.Fixture("comicwalker-search-page1.json"),
            ["offset=30"] = FakeHttpClientFactory.Fixture("comicwalker-search-page2.json")
        });

        var results = await source.SearchAsync("リゼロ");

        Assert.Equal(35, results.Count);
        Assert.Equal("KC_000000_S", results[0].SourceSeriesId);
        Assert.Equal("KC_000029_S", results[29].SourceSeriesId);
        Assert.Equal("KC_000034_S", results[34].SourceSeriesId);
    }

    [Fact]
    public async Task Search_stops_when_the_server_ignores_offset_and_repeats_the_first_page()
    {
        // Every request, whatever offset it carries, answers the same 30-item page: a server bug,
        // not a 30-result catalogue. Without deduplication + a no-new-results break this would loop
        // until MaxPages, appending the same 30 codes over and over.
        var factory = new FakeHttpClientFactory(new()
        {
            ["api/search/keywords"] = FakeHttpClientFactory.Fixture("comicwalker-search-page1.json")
        });
        var source = new ComicWalkerSource(factory);

        var results = await source.SearchAsync("リゼロ");

        Assert.Equal(30, results.Count);
        Assert.Equal(2, factory.Requests.Count);
    }

    [Fact]
    public async Task GetSeries_maps_title_status_and_cover()
    {
        var detail = await WithWork().GetSeriesAsync("KC_002386_S");

        Assert.Equal("KC_002386_S", detail.SourceSeriesId);
        Assert.Equal("Ｒｅ：ゼロから始める異世界生活 第四章 聖域と強欲の魔女", detail.Title);
        Assert.Equal("https://comic-walker.com/detail/KC_002386_S", detail.Url);
        Assert.Equal("Ongoing", detail.Status);
        Assert.NotNull(detail.CoverUrl);
        Assert.NotNull(detail.Description);
    }

    [Fact]
    public async Task ListChapters_drops_pr_and_inactive_episodes()
    {
        var chapters = await WithWork().ListChaptersAsync("KC_002386_S");

        // The fixture holds 18 episodes; only the 5 active "normal" ones survive.
        Assert.Equal(5, chapters.Count);
        Assert.All(chapters, c => Assert.Equal("ja", c.Language));
        Assert.DoesNotContain(chapters, c => c.Title!.Contains("投票"));

        // 第69話 is inactive in the fixture and must not appear.
        Assert.DoesNotContain(chapters, c => c.NumberRaw!.Contains("第69話"));
    }

    [Fact]
    public async Task ListChapters_appends_subtitle_when_present()
    {
        var chapters = await WithWork().ListChaptersAsync("KC_002386_S");

        var first = Assert.Single(chapters, c => c.Number == 1m);
        Assert.Equal("第1話　帰り着いた場所で - 外伝", first.Title);
        Assert.Equal("https://comic-walker.com/detail/KC_002386_S/episodes/KC_0023860000100011_E", first.Url);
    }

    [Fact]
    public async Task ListChapters_gives_a_sections_number_to_its_oldest_episode()
    {
        static string Episode(string id, string title, bool active = true) =>
            $"{{\"id\":\"{id}\",\"code\":\"{id}\",\"title\":\"{title}\",\"type\":\"normal\",\"isActive\":{(active ? "true" : "false")}}}";
        var episodes = string.Join(",",
            Episode("h", "第5話"),
            Episode("g", "第五章　空"),
            Episode("f", "第四章　海"),
            Episode("e", "第四章　山", active: false),
            Episode("d", "第三章　川"),
            Episode("c", "第三章　森"),
            Episode("b", "第二十八章　ミリア⑩"),
            Episode("a", "第二十八章　ミリア①"));
        var source = SourceFor(new()
        {
            ["details/work"] =
                $"{{\"work\":{{\"code\":\"KC_001278_S\",\"title\":\"t\",\"language\":\"ja\"}},\"latestEpisodes\":{{\"result\":[{episodes}]}}}}"
        });

        var chapters = await source.ListChaptersAsync("KC_001278_S");

        Assert.Equal(
            [("a", 28.1m), ("b", 28.91m), ("c", 3m), ("d", null), ("f", null), ("g", null), ("h", 5m)],
            chapters.Select(c => (c.SourceChapterId, c.Number)).OrderBy(c => c.SourceChapterId, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ListChapters_is_normalized()
    {
        var chapters = await WithWork().ListChaptersAsync("KC_002386_S");

        var numbers = chapters.Select(c => c.Number).ToList();
        Assert.Equal(numbers.Distinct().Count(), numbers.Count);
    }

    [Fact]
    public async Task ListChapters_throws_when_latestEpisodes_is_missing()
    {
        // A missing latestEpisodes must not read as "zero chapters": ChapterSyncService would
        // take an empty list as a successful sync and clear the mapping's chapter snapshot.
        var source = SourceFor(new()
        {
            ["details/work"] = "{\"work\":{\"code\":\"KC_002386_S\",\"title\":\"t\",\"language\":\"ja\"}}"
        });

        var ex = await Assert.ThrowsAsync<SourceErrorException>(() => source.ListChaptersAsync("KC_002386_S"));
        Assert.Contains("details/work", ex.Message);
    }

    [Fact]
    public async Task ListChapters_throws_when_result_is_not_an_array()
    {
        var source = SourceFor(new()
        {
            ["details/work"] =
                "{\"work\":{\"code\":\"KC_002386_S\",\"title\":\"t\",\"language\":\"ja\"},\"latestEpisodes\":{\"result\":{}}}"
        });

        await Assert.ThrowsAsync<SourceErrorException>(() => source.ListChaptersAsync("KC_002386_S"));
    }

    [Fact]
    public async Task ListChapters_throws_when_an_eligible_episode_is_missing_id_or_code()
    {
        // The episode passed the type == "normal" && isActive gate, so it's eligible and should
        // be downloadable; silently skipping it here (rather than throwing) would just shrink the
        // chapter list without any error.
        var source = SourceFor(new()
        {
            ["details/work"] = """
                {"work":{"code":"KC_002386_S","title":"t","language":"ja"},
                 "latestEpisodes":{"result":[
                    {"type":"normal","isActive":true,"code":"C1","title":"第1話"}
                 ]}}
                """
        });

        await Assert.ThrowsAsync<SourceErrorException>(() => source.ListChaptersAsync("KC_002386_S"));
    }

    [Fact]
    public async Task ListChapters_falls_back_to_episodeNo_when_title_is_missing()
    {
        // A missing title is not a broken response like a missing id/code - the episode is still
        // downloadable, so it must not stop the whole series sync.
        var source = SourceFor(new()
        {
            ["details/work"] = """
                {"work":{"code":"KC_002386_S","title":"t","language":"ja"},
                 "latestEpisodes":{"result":[
                    {"id":"e1","code":"C1","title":"","type":"normal","isActive":true,
                     "internal":{"episodeNo":42}}
                 ]}}
                """
        });

        var chapters = await source.ListChaptersAsync("KC_002386_S");

        var chapter = Assert.Single(chapters);
        Assert.Equal("42", chapter.Title);
    }

    [Fact]
    public async Task ListChapters_falls_back_to_code_when_title_and_episodeNo_are_missing()
    {
        var source = SourceFor(new()
        {
            ["details/work"] = """
                {"work":{"code":"KC_002386_S","title":"t","language":"ja"},
                 "latestEpisodes":{"result":[
                    {"id":"e1","code":"C1","title":"","type":"normal","isActive":true}
                 ]}}
                """
        });

        var chapters = await source.ListChaptersAsync("KC_002386_S");

        var chapter = Assert.Single(chapters);
        Assert.Equal("C1", chapter.Title);
    }

    [Fact]
    public async Task ListChapters_returns_empty_for_a_genuinely_empty_result()
    {
        var source = SourceFor(new()
        {
            ["details/work"] =
                "{\"work\":{\"code\":\"KC_002386_S\",\"title\":\"t\",\"language\":\"ja\"},\"latestEpisodes\":{\"total\":0,\"result\":[]}}"
        });

        var chapters = await source.ListChaptersAsync("KC_002386_S");

        Assert.Empty(chapters);
    }

    [Theory]
    [InlineData("第73話②　あなたのその勇気", 73.2)]
    [InlineData("第70話 後編　空白の生", 70.3)]
    [InlineData("第70話 前編　空白の生", 70.1)]
    [InlineData("第69話➁　ド派手な初陣", 69.2)]
    [InlineData("第60話 後編②　エリオール大森林の永久凍土", 60.32)]
    [InlineData("第48話前編①　ガーフィールの結界", 48.11)]
    [InlineData("第8話　試験結果", 8)]
    public void ChapterNumber_parses_plan_samples(string title, decimal expected)
    {
        Assert.Equal(expected, ChapterNumberParser.Parse(title).NumberWithPart);
    }

    [Fact]
    public void ChapterNumber_falls_back_to_ChapterNumberParser()
    {
        Assert.Equal(12m, ChapterNumberParser.Parse("Chapter 12").NumberWithPart);
    }

    [Theory]
    [InlineData("第٣話")]
    public void ChapterNumber_does_not_throw_on_non_ascii_digits(string title)
    {
        Assert.Null(ChapterNumberParser.Parse(title).NumberWithPart);
    }

    [Fact]
    public void ChapterNumber_folds_fullwidth_digits()
    {
        Assert.Equal(12m, ChapterNumberParser.Parse("第１２話").NumberWithPart);
    }

    [Fact]
    public void ChapterNumber_returns_null_for_unparseable_text()
    {
        Assert.Null(ChapterNumberParser.Parse("特別読み切り").NumberWithPart);
    }

    [Fact]
    public async Task GetPages_sorts_by_page_and_carries_XorKeyHex_with_null_headers()
    {
        var source = SourceFor(new()
        {
            ["contents/viewer"] = FakeHttpClientFactory.Fixture("comicwalker-viewer.json")
        });

        var pages = await source.GetPagesAsync(new SourceChapter(
            "comicwalker", "KC_002386_S", "018d6d6c-d9ac-77f4-b984-b753dcb562cd", "第1話", 1m, null, null, "ja", null));

        Assert.Equal(5, pages.Pages.Count);
        Assert.Null(pages.Pages[0].Headers);
        Assert.Equal("f6424e5dccf22015", pages.Pages[0].XorKeyHex);
        Assert.Contains("/1_", pages.Pages[0].Url);
        Assert.Contains("/2_", pages.Pages[1].Url);
        Assert.Contains("/3_", pages.Pages[2].Url);
        Assert.Contains("/4_", pages.Pages[3].Url);
        Assert.Contains("/5_", pages.Pages[4].Url);
    }

    [Fact]
    public async Task GetPages_throws_ChapterLocked_for_empty_manuscripts()
    {
        var source = SourceFor(new()
        {
            ["contents/viewer"] = FakeHttpClientFactory.Fixture("comicwalker-viewer-locked.json")
        });

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter(
            "comicwalker", "KC_002386_S", "018d6d6d-1243-7a74-9693-91c7aaf90359", "第8話", 8m, null, null, "ja", null)));
    }

    [Fact]
    public async Task GetPages_rejects_non_xor_drmMode()
    {
        var source = SourceFor(new()
        {
            ["contents/viewer"] = "{\"manuscripts\":[{\"drmMode\":\"aes\",\"drmHash\":\"abc\",\"drmImageUrl\":\"https://cdn.comic-walker.com/x.webp\",\"page\":1}]}"
        });

        await Assert.ThrowsAsync<NotSupportedException>(() => source.GetPagesAsync(new SourceChapter(
            "comicwalker", "KC_002386_S", "some-id", "第1話", 1m, null, null, "ja", null)));
    }

    [Fact]
    public async Task GetPages_throws_on_a_manuscript_missing_drmImageUrl_or_drmHash()
    {
        // A viewer response shape change here must not silently drop a page.
        var source = SourceFor(new()
        {
            ["contents/viewer"] = "{\"manuscripts\":[{\"drmMode\":\"xor\",\"page\":1}]}"
        });

        var ex = await Assert.ThrowsAsync<SourceErrorException>(() => source.GetPagesAsync(new SourceChapter(
            "comicwalker", "KC_002386_S", "some-id", "第1話", 1m, null, null, "ja", null)));
        Assert.Contains("contents/viewer", ex.Message);
    }

    [Fact]
    public async Task Unexpected_search_shape_throws_with_url_and_body()
    {
        var source = SourceFor(new() { ["search/keywords"] = "{\"oops\":true}" });

        var ex = await Assert.ThrowsAsync<SourceErrorException>(() => source.SearchAsync("リゼロ"));
        Assert.Contains("search/keywords", ex.Message);
        Assert.Contains("oops", ex.Message);
    }
}
