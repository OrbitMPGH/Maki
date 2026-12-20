using Maki.Core.Http.Proxy;
using Maki.Sources.Tests.Suwayomi;
namespace Maki.Sources.Tests;
public class CustomSourceTests {
    private const string SeriesId = "thus-the-seasons-learn-of-blue";
    private static CustomSourceDefinition SilentQuill() => CustomSourceDefinition.Parse(Fix("silentquill-definition.json"));
    private static FakeHtmlFetcher Fetcher() => new(new() { ["/search/?q="] = Fix("silentquill-search.html"), ["/series/thus-the-seasons-learn-of-blue/"] = Fix("silentquill-series.html"), ["/thus-the-seasons-learn-of-blue-chapter-2/"] = Fix("silentquill-chapter.html") });
    private static CustomSource Source(CustomSourceDefinition? definition = null, FakeHtmlFetcher? fetcher = null) => new(definition ?? SilentQuill(), fetcher ?? Fetcher(), new FakeHttpClientFactory([]), new SpacingGate(TimeSpan.Zero));
    [Fact] public void SilentQuill_definition_validates() { Empty(CustomSourceValidator.Validate(SilentQuill())); }
    [Fact] public async Task Search_finds_the_sample_series() {
        var fetcher = Fetcher();
        var results = await Source(fetcher: fetcher).SearchAsync("Thus, the Seasons Learn of Blue");
        var hit = Single(results, r => r.SourceSeriesId == SeriesId);
        Equal("Thus, the Seasons Learn of Blue", hit.Title);
        Equal("https://silentquill.net/series/thus-the-seasons-learn-of-blue/", hit.Url);
        StartsWith("https://silentquill.net/img/", hit.CoverUrl);
        Contains("q=Thus%2C%20the%20Seasons", fetcher.Requested[0]);
        Equal("https://silentquill.net/", fetcher.Requests[0].Headers!["Referer"]);
    }
    [Fact] public async Task GetSeries_reads_title_cover_and_description() {
        var series = await Source().GetSeriesAsync(SeriesId);
        Equal("Thus, the Seasons Learn of Blue", series.Title);
        StartsWith("https://silentquill.net/img/og/thus-the-seasons-learn-of-blue.jpg", series.CoverUrl);
        StartsWith("Natsuki Sano is a high school boy", series.Description);
    }
    [Fact] public async Task ListChapters_reads_both_chapters_with_root_relative_ids() {
        var chapters = await Source().ListChaptersAsync(SeriesId);
        Equal([1m, 2m], chapters.Select(c => c.Number));
        Equal(["kakushite-kisetsu-wa-ao-wo-shiru-chapter-1", "thus-the-seasons-learn-of-blue-chapter-2"], chapters.Select(c => c.SourceChapterId));
        Equal("https://silentquill.net/thus-the-seasons-learn-of-blue-chapter-2/", chapters[1].Url);
        All(chapters, c => Equal("en", c.Language));
        All(chapters, c => Equal("custom-silentquill", c.SourceName));
        All(chapters, c => NotNull(c.ReleaseDate));
    }
    [Fact] public async Task Chapter_url_template_rebuilds_every_listed_link() { var entries = await Source().ListEntriesAsync(SeriesId); Equal(2, entries.Count); All(entries, e => Equal(e.ItemHref, e.Chapter.Url)); }
    private sealed class BindingRecorder() : FakeHtmlFetcher(new() { ["/thus-the-seasons-learn-of-blue-chapter-2/"] = Fix("silentquill-chapter.html"), }) {
        public List<string> Bound { get; } = [];
        public override IHtmlFetcher For(string sourceName) { Bound.Add(sourceName); return this; }
    }
    private sealed class ChangingProxies : ISourceProxyResolver {
        private int _calls;
        public Task<ProxyRoute> ResolveAsync(string sourceName, CancellationToken ct = default) => FromResult(ProxyRoute.Via(new Uri($"http://192.0.2.{Interlocked.Increment(ref _calls)}:3128")));
    }
    [Fact] public void The_fetcher_is_bound_to_the_definitions_source_name() { var recorder = new BindingRecorder(); _ = Source(fetcher: recorder); Equal(["custom-silentquill"], recorder.Bound); }
    [Fact] public async Task A_chapter_page_and_its_images_share_one_route() {
        var fetcher = new BindingRecorder();
        var routes = new List<ProxyRoute>();
        var source = new CustomSource(SilentQuill(), fetcher, new FakeHttpClientFactory([]), new SpacingGate(TimeSpan.Zero), (_, _, route) => { routes.Add(route); return new Dictionary<string, string>(); }, new ChangingProxies());
        var chapter = new SourceChapter("custom-silentquill", SeriesId, "thus-the-seasons-learn-of-blue-chapter-2", "Ch. 2", 2, null, null, "en", null);
        await source.GetPagesAsync(chapter);
        var pageRoute = Single(fetcher.Requests).Route;
        NotNull(pageRoute);
        NotEmpty(routes);
        All(routes, route => Equal(pageRoute, route));
    }
    [Fact] public async Task GetPages_reads_every_page_out_of_the_script_payload_in_order() {
        var chapter = new SourceChapter("custom-silentquill", SeriesId, "thus-the-seasons-learn-of-blue-chapter-2", "Ch. 2", 2, null, null, "en", null);
        var pages = (await Source().GetPagesAsync(chapter)).Pages;
        Equal(40, pages.Count);
        Equal("https://silentquill.net/img/p/99763-eY7SByNctzaU8baW", pages[0].Url);
        Equal("https://silentquill.net/img/p/99764-EFe0lR4IricAdRK9", pages[1].Url);
        All(pages, p => NotNull(p.Fetch));
        Equal("https://silentquill.net/", pages[0].Headers!["Referer"]);
        Contains("Mozilla/5.0", pages[0].Headers!["User-Agent"]);
    }
    [Theory] [InlineData("https://silentquill.net/series/thus-the-seasons-learn-of-blue/", SeriesId)]
    [InlineData("https://www.silentquill.net/series/thus-the-seasons-learn-of-blue", SeriesId)]
    [InlineData("https://silentquill.net/thus-the-seasons-learn-of-blue-chapter-2/", null)]
    [InlineData("https://example.com/series/thus-the-seasons-learn-of-blue/", null)]
    public void ResolveSeriesIdFromUrl_inverts_the_series_template(string url, string? expected) { Equal(expected, Source().ResolveSeriesIdFromUrl(new Uri(url))); }
    [Fact] public async Task A_chapter_id_that_points_at_another_host_is_never_fetched() {
        var fetcher = Fetcher();
        var chapter = new SourceChapter("custom-silentquill", SeriesId, "/evil.example/x", null, null, null, null, "en", null);
        await ThrowsAsync<SourceErrorException>(() => Source(fetcher: fetcher).GetPagesAsync(chapter));
        Empty(fetcher.Requested);
    }
    [Fact] public async Task A_page_that_matches_no_chapters_throws_rather_than_reading_as_empty() {
        var fetcher = Html(new() { ["/series/"] = "<html><body><h1>Maintenance</h1></body></html>" });
        var ex = await ThrowsAsync<SourceErrorException>(() => Source(fetcher: fetcher).ListChaptersAsync(SeriesId));
        Contains("div.columns-1 a[href]", ex.Message);
    }
    [Fact] public void A_draft_shares_the_saved_gate_without_changing_its_interval() { var throttle = new CustomSourceThrottle(); var saved = throttle.For("custom-x", 5000); var draft = throttle.Shared("custom-x", 1000); Same(saved, draft); Equal(Ms(5000), saved.Interval); }
    [Theory] [InlineData("silentquill.net", "www.silentquill.net", true)]
    [InlineData("omegascans.org", "api.omegascans.org", true)]
    [InlineData("silentquill.net", "evil.example", false)]
    [InlineData("silentquill.net", "silentquill.net.evil.example", false)]
    public void Redirects_stay_on_the_site_or_its_subdomains(string from, string to, bool allowed) => Equal(allowed, SameSiteRedirectHandler.SameSite(from, to));
    [Fact] public async Task A_pattern_that_starts_optional_finds_every_page() {
        var definition = SilentQuill() with { Pages = new CustomPages { List = new ListExtractor { Regex = @"\\?/img\\?/p\\?/[A-Za-z0-9_-]+" } } };
        var pages = await Source(definition).GetPagesAsync(new SourceChapter("custom-silentquill", SeriesId, "thus-the-seasons-learn-of-blue-chapter-2", null, 2m, null, null, "en", null, null));
        Equal(40, pages.Pages.Count);
    }
    [Fact] public async Task Json_extractors_read_an_embedded_blob() {
        const string html = """
            <html><body><script id="__NEXT_DATA__" type="application/json">
            {"props":{"chapters":[{"slug":"ch-1","no":"1"},{"slug":"ch-2","no":"2.5"}]}}
            </script></body></html>
            """;
        var definition = SilentQuill() with {
            Chapters = new CustomChapters {
                Item = new ListExtractor { Json = new JsonExtractor { Css = "script#__NEXT_DATA__", Path = "props.chapters[*]" } },
                Id = new FieldExtractor { Json = "slug" },
                Number = new FieldExtractor { Json = "no" },
                Url = "/{chapterId}/"
            }
        };
        Empty(CustomSourceValidator.Validate(definition));
        var chapters = await Source(definition, Html(new() { ["/series/"] = html })).ListChaptersAsync(SeriesId);
        Equal([1m, 2.5m], chapters.Select(c => c.Number));
        Equal(["ch-1", "ch-2"], chapters.Select(c => c.SourceChapterId));
    }
    [Fact] public async Task A_search_less_source_answers_empty_without_a_request() {
        var fetcher = Fetcher();
        var source = Source(SilentQuill() with { Search = null }, fetcher);
        False(source.HasSearch);
        Empty(await source.SearchAsync("anything"));
        Empty(fetcher.Requested);
    }
    [Theory] [InlineData("http://192.168.1.10")]
    [InlineData("https://localhost")]
    [InlineData("https://nas.local")]
    [InlineData("https://example.com/manga")]
    [InlineData("ftp://example.com")]
    [InlineData("https://user:pw@example.com")]
    public void Base_urls_that_are_not_a_public_origin_are_refused(string baseUrl) {
        var problems = CustomSourceValidator.Validate(SilentQuill() with { BaseUrl = baseUrl });
        Contains(problems, p => p.Key == "error.customSource.baseUrlInvalid");
    }
    [Fact] public void Validator_names_each_broken_part() {
        var definition = SilentQuill() with {
            Id = "Bad Id",
            Headers = new() { ["Cookie"] = "a=b" },
            Series = new CustomSeries { Url = "/series/" },
            Chapters = SilentQuill().Chapters with { Item = new ListExtractor { Css = "div[", Regex = "x" } },
            Pages = new CustomPages { List = new ListExtractor { Regex = "(" } }
        };
        var keys = CustomSourceValidator.Validate(definition).Select(p => p.Key).ToList();
        Contains("error.customSource.idInvalid", keys);
        Contains("error.customSource.headerRefused", keys);
        Contains("error.customSource.templatePlaceholder", keys);
        Contains("error.customSource.listExtractorShape", keys);
        Contains("error.customSource.regexInvalid", keys);
    }
    [Fact] public void A_template_on_another_host_is_refused() {
        var definition = SilentQuill() with { Series = new CustomSeries { Url = "https://evil.example/series/{seriesId}/" } };
        Contains(CustomSourceValidator.Validate(definition), p => p.Key == "error.customSource.templateHost");
    }
    [Fact] public void Unknown_fields_fail_to_parse() {
        Throws<JsonException>(() => CustomSourceDefinition.Parse("""{ "schema": 1, "id": "x", "serach": {} }"""));
    }
    [Fact] public async Task Provider_registers_an_unreadable_definition_as_not_working() {
        var settings = new InMemorySettings();
        var good = SilentQuill().ToJson();
        await settings.SetAsync(SettingKeys.CustomSources, $$"""[{{good}}, { "schema": 9, "id": "future", "name": "Future site" }]""");
        var store = new CustomSourceStore(settings);
        var provider = new CustomSourceProvider(store, new CustomSourceFactory(new CustomSourceFetcher(new FakeHttpClientFactory([]), new FlareSolverrClient(new FakeHttpClientFactory([])), settings, NullLogger<ChallengeAwareFetcher>.Instance), new FakeHttpClientFactory([]), new CustomSourceThrottle()), NullLogger<CustomSourceProvider>.Instance);
        await provider.ReloadAsync();
        Equal(["custom-silentquill", "custom-future"], provider.Current.Select(s => s.Name));
        var invalid = IsType<InvalidCustomSource>(provider.Current[1]);
        Equal("Future site", invalid.DisplayName);
        await ThrowsAsync<SourceErrorException>(() => invalid.ListChaptersAsync("x"));
    }
    [Fact] public async Task Store_keeps_entries_it_cannot_read_when_another_is_saved() {
        var settings = new InMemorySettings();
        await settings.SetAsync(SettingKeys.CustomSources, """[{ "schema": 9, "id": "future", "extra": true }]""");
        var store = new CustomSourceStore(settings);
        await store.UpdateAsync(entries => { entries.Add(CustomSourceStore.ToJson(SilentQuill())); return (true, 0); });
        var stored = await store.ReadAsync();
        Equal(["future", "silentquill"], stored.Select(s => s.Id));
        True(stored[0].Raw.ContainsKey("extra"));
    }
    [Theory] [InlineData("1 month", 30)]
    [InlineData("2 days ago", 2)]
    [InlineData("a week ago", 7)]
    public void Relative_dates_read_with_or_without_ago(string text, int days) { var now = Utc(2026, 10, 27); Equal(now.AddDays(-days), RelativeDate.Parse(text, now)); }
    [Fact] public async Task Spacing_gate_holds_requests_apart() {
        var gate = new SpacingGate(Ms(120));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await gate.WaitAsync(default);
        await gate.WaitAsync(default);
        await gate.WaitAsync(default);
        True(watch.ElapsedMilliseconds >= 220, $"took {watch.ElapsedMilliseconds} ms");
    }
}
