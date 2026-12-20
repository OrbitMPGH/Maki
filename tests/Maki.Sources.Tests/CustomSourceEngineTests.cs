using Maki.Sources.Custom.Inference;
namespace Maki.Sources.Tests;
public class CustomSourceEngineTests {
    private static CustomSourceDefinition Definition(string engine, string baseUrl, string seriesUrl, string chapterUrl, string query = "x") => new() {
        Id = engine,
        Name = engine,
        BaseUrl = baseUrl,
        Engine = engine,
        Sample = new CustomSample { SeriesUrl = seriesUrl, ChapterUrl = chapterUrl, Query = query }
    };
    private static CustomSource Source(CustomSourceDefinition definition, FakeHtmlFetcher fetcher) => new(definition, fetcher, new FakeHttpClientFactory([]), new SpacingGate(TimeSpan.Zero));
    private static SourceChapter Chapter(CustomSource source, string seriesId, string chapterId) => new(source.Name, seriesId, chapterId, null, null, null, null, "en", null, null);
    private static readonly CustomSourceDefinition Arena = Definition(CustomEngines.MangaThemesia, "https://arenascan.com", "https://arenascan.com/manga/acidity-of-regret/", "https://arenascan.com/acidity-of-regret-chapter-69/", "acidity");
    private static FakeHtmlFetcher ArenaPages() => new(new() { ["?s="] = Fix("mangathemesia-search.html"), ["/manga/acidity-of-regret/"] = Fix("mangathemesia-series.html"), ["/acidity-of-regret-chapter-69/"] = Fix("mangathemesia-chapter.html") });
    [Fact] public async Task MangaThemesia_reads_search_series_chapters_and_the_ts_reader_pages() {
        Empty(CustomSourceValidator.Validate(Arena));
        var source = Source(Arena, ArenaPages());
        var results = await source.SearchAsync("acidity");
        var series = await source.GetSeriesAsync("acidity-of-regret");
        var chapters = await source.ListChaptersAsync("acidity-of-regret");
        var pages = await source.GetPagesAsync(Chapter(source, "acidity-of-regret", "acidity-of-regret-chapter-69"));
        Contains(results, r => r.SourceSeriesId == "acidity-of-regret" && r.Title == "Acidity of Regret");
        Equal("Acidity of Regret", series.Title);
        StartsWith("https://arenascan.com/wp-content/uploads/", series.CoverUrl);
        Equal(70, chapters.Count);
        Equal(70m, chapters[^1].Number);
        Equal("https://arenascan.com/acidity-of-regret-chapter-70/", chapters[^1].Url);
        Equal(new DateTime(2026, 10, 27), chapters[^1].ReleaseDate);
        Equal("Chapter 70", chapters[^1].NumberRaw);
        Equal(77, pages.Pages.Count);
        All(pages.Pages, p => StartsWith("https://cdn.arenascan.com/", p.Url));
    }
    private static readonly CustomSourceDefinition Kewn = Definition(CustomEngines.Keyoapp, "https://kewnscans.org", "https://kewnscans.org/series/bitter-side-cranberries/", "https://kewnscans.org/chapter/63e9f15b09e-63e9fd83480/", "Bitter Side Cranberries");
    private static FakeHtmlFetcher KewnPages() => new(new() { ["/series/bitter-side-cranberries/"] = Fix("keyoapp-series.html"), ["/series/"] = Fix("keyoapp-list.html"), ["/chapter/"] = Fix("keyoapp-chapter.html") });
    [Fact] public async Task Keyoapp_matches_the_series_list_and_leaves_upcoming_chapters_out() {
        Empty(CustomSourceValidator.Validate(Kewn));
        var source = Source(Kewn, KewnPages());
        var results = await source.SearchAsync("Bitter Side Cranberries");
        var series = await source.GetSeriesAsync("bitter-side-cranberries");
        var chapters = await source.ListChaptersAsync("bitter-side-cranberries");
        var pages = await source.GetPagesAsync(Chapter(source, "bitter-side-cranberries", "63e9f15b09e-63e9fd83480"));
        Equal("bitter-side-cranberries", results[0].SourceSeriesId);
        Equal("Bitter Side Cranberries", series.Title);
        Equal("Ongoing", series.Status);
        Equal("https://cdn.meowing.org/uploads/U1Dd3mDINy4", series.CoverUrl);
        Equal(Enumerable.Range(1, 14).Select(n => (decimal?)n), chapters.Select(c => c.Number));
        Equal("https://kewnscans.org/chapter/63e9f15b09e-63e9fd83480/", chapters[0].Url);
        Equal(new DateTime(2025, 9, 12), chapters[0].ReleaseDate);
        Equal(80, pages.Pages.Count);
        StartsWith("https://cdn.meowing.org/uploads/", pages.Pages[0].Url);
    }
    private static readonly CustomSourceDefinition Omega = Definition(CustomEngines.HeanCms, "https://omegascans.org", "https://omegascans.org/series/love-quest", "https://omegascans.org/series/love-quest/chapter-1", "Love Quest");
    private static FakeHtmlFetcher OmegaApi() => new(new() { ["api.omegascans.org/query"] = Fix("heancms-search.json"), ["api.omegascans.org/series/love-quest"] = Fix("heancms-series.json"), ["chapter/query?page=1&"] = Fix("heancms-chapters-1.json"),
        ["chapter/query?page=2&"] = Fix("heancms-chapters-2.json"),
        ["api.omegascans.org/chapter/love-quest/chapter-1"] = Fix("heancms-chapter.json")
    });
    [Fact] public async Task HeanCms_reads_everything_from_the_api_host() {
        Empty(CustomSourceValidator.Validate(Omega));
        var fetcher = OmegaApi();
        var source = Source(Omega, fetcher);
        var results = await source.SearchAsync("Love Quest");
        var series = await source.GetSeriesAsync("love-quest");
        var chapters = await source.ListChaptersAsync("love-quest");
        var pages = await source.GetPagesAsync(Chapter(source, "love-quest", "chapter-1"));
        Equal("love-quest", results[0].SourceSeriesId);
        Equal("Love Quest", series.Title);
        Equal("Ongoing", series.Status);
        Equal(40, chapters.Count);
        Contains(chapters, c => c.Number == 24.5m && c.SourceChapterId == "chapter-24-5");
        Equal("https://omegascans.org/series/love-quest/chapter-39", chapters[^1].Url);
        True(source.ReleaseDatesAreReliable);
        Equal(14, pages.Pages.Count);
        All(fetcher.Requested, url => StartsWith("https://api.omegascans.org/", url));
        Equal("love-quest", source.ResolveSeriesIdFromUrl(new Uri("https://omegascans.org/series/love-quest")));
    }
    [Theory] [InlineData("https://api.example.com")]
    [InlineData("http://192.168.1.10")]
    public void HeanCms_refuses_an_api_off_the_site_host(string apiUrl) {
        var problems = CustomSourceValidator.Validate(Omega with { EngineOptions = new CustomEngineOptions { ApiUrl = apiUrl } });
        Contains(problems, p => p.ToString().Contains("engineOptions.apiUrl"));
    }
    [Fact] public void An_api_url_only_belongs_to_heancms() {
        var problems = CustomSourceValidator.Validate(Arena with { EngineOptions = new CustomEngineOptions { ApiUrl = "https://api.arenascan.com" } });
        Contains(problems, p => p.ToString().Contains("engineOptions.apiUrl"));
    }
    [Theory] [InlineData("mangathemesia-series.html", "https://arenascan.com/manga/acidity-of-regret/", CustomEngines.MangaThemesia, "manga")]
    [InlineData("keyoapp-series.html", "https://kewnscans.org/series/bitter-side-cranberries/", CustomEngines.Keyoapp, "series")]
    public void Themes_are_recognised_from_the_series_page(string fixture, string url, string engine, string seriesPath) { var match = EngineDetector.Run(new CustomPage(Fix(fixture), new Uri(url))); Equal(engine, match?.Engine); Equal(seriesPath, match?.Options.SeriesPath); }
}
