using Maki.Sources.Toonily;
namespace Maki.Sources.Tests;
public class ToonilySourceTests {
    [Theory] [InlineData("Secret Class", "secret-class")]
    [InlineData("  Solo   Leveling  ", "solo-leveling")]
    [InlineData("Re:Zero", "re-zero")]
    public void SearchSlug_collapses_punctuation_to_hyphens(string title, string expected) => Equal(expected, ToonilySource.SearchSlug(title));
    [Fact] public async Task Search_parses_the_admin_ajax_response() {
        var fetcher = Html(new() { ["admin-ajax"] = Fix("toonily-search.html") });
        var source = new ToonilySource(fetcher);
        var results = await source.SearchAsync("secret class");
        True(results.Count >= 10);
        var first = results[0];
        Equal("secret-class-38c3e37a", first.SourceSeriesId);
        Equal("Secret Class", first.Title);
        Equal("https://toonily.com/serie/secret-class-38c3e37a/", first.Url);
        StartsWith("https://", first.CoverUrl);
        All(results, r => DoesNotContain("https://", r.SourceSeriesId));
        var sent = Single(fetcher.Requests);
        Equal("https://toonily.com/wp-admin/admin-ajax.php", sent.Url);
        NotNull(sent.FormBody);
        Contains("action=madara_load_more", sent.FormBody);
        Contains("vars%5Bs%5D=secret", sent.FormBody, OrdinalIgnoreCase);
        Equal("1", sent.Cookies!["toonily-mature"]);
    }
    [Fact] public async Task Search_falls_back_to_the_get_search_when_the_post_times_out() {
        var fetcher = new TimingOutPostFetcher(Html(new() { ["/search/"] = Fix("toonily-search-get.html") }));
        var source = new ToonilySource(fetcher);
        var results = await source.SearchAsync("secret class");
        Contains(results, r => r.SourceSeriesId == "secret-class-38c3e37a");
    }
    [Fact] public async Task Search_does_not_fall_back_when_the_caller_cancels() {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var inner = Html(new() { ["/search/"] = Fix("toonily-search-get.html") });
        var source = new ToonilySource(new TimingOutPostFetcher(inner));
        await ThrowsAnyAsync<OperationCanceledException>(() => source.SearchAsync("secret class", cts.Token));
        Empty(inner.Requests);
    }
    [Fact] public async Task Search_falls_back_to_the_get_search_when_the_post_fails() {
        var fetcher = Html(new() { ["/search/"] = Fix("toonily-search-get.html") });
        var source = new ToonilySource(fetcher);
        var results = await source.SearchAsync("secret class");
        NotEmpty(results);
        Contains(results, r => r.SourceSeriesId == "secret-class-38c3e37a");
        Equal(2, fetcher.Requests.Count);
        var fallback = fetcher.Requests[1];
        Equal("https://toonily.com/search/secret-class", fallback.Url);
        Equal("1", fallback.Cookies!["toonily-mature"]);
    }
    [Fact] public async Task GetSeries_parses_detail() {
        var source = new ToonilySource(Html(new() { ["/serie/"] = Fix("toonily-series.html") }));
        var detail = await source.GetSeriesAsync("secret-class-38c3e37a");
        Equal("secret-class-38c3e37a", detail.SourceSeriesId);
        Equal("Secret Class", detail.Title);
        Equal("Ongoing", detail.Status);
        StartsWith("https://static.tnlycdn.com", detail.CoverUrl);
        Contains("Dae Ho", detail.Description);
        DoesNotContain("commonly searched", detail.Description);
    }
    [Fact] public async Task ListChapters_parses_numbers_and_language_and_orders_ascending() {
        var source = new ToonilySource(Html(new() { ["/serie/"] = Fix("toonily-series.html") }));
        var chapters = await source.ListChaptersAsync("secret-class-38c3e37a");
        True(chapters.Count >= 240);
        All(chapters, c => Equal("en", c.Language));
        Equal(1m, chapters[0].Number);
        Equal(242m, chapters[^1].Number);
        Contains(chapters, c => c.Number == 129.5m);
        var last = chapters[^1];
        Equal("chapter-242", last.SourceChapterId);
        Equal("https://toonily.com/serie/secret-class-38c3e37a/chapter-242/", last.Url);
        Equal(new DateTime(2024, 12, 9), last.ReleaseDate);
    }
    [Fact] public async Task GetPages_returns_urls_with_referer_and_drops_the_promo_image() {
        var source = new ToonilySource(Html(new() { ["/chapter-242"] = Fix("toonily-chapter.html") }));
        var pages = await source.GetPagesAsync(new SourceChapter("toonily", "secret-class-38c3e37a", "chapter-242", "Chapter 242", 242, null, null, "en", null));
        Equal(35, pages.Pages.Count);
        All(pages.Pages, p => { StartsWith("https://", p.Url); DoesNotContain("/wp-content/", p.Url); Equal("https://toonily.com/", p.Headers!["Referer"]); });
    }
    [Fact] public async Task GetPages_accepts_a_legacy_mapping_that_stored_the_series_url() {
        var fetcher = Html(new() { ["/chapter-242"] = Fix("toonily-chapter.html") });
        var source = new ToonilySource(fetcher);
        await source.GetPagesAsync(new SourceChapter("toonily", "https://toonily.com/serie/secret-class-38c3e37a/", "chapter-242", "Chapter 242", 242, null, null, "en", null));
        Equal("https://toonily.com/serie/secret-class-38c3e37a/chapter-242/", Single(fetcher.Requested));
    }
    [Fact] public async Task GetPages_throws_locked_when_every_image_is_filtered_out() {
        const string html = """
            <html><body>
            <div class="reading-content">
              <div class="page-break no-gaps">
                <img id="image-999" src="https://toonily.com/wp-content/assets/999.png" alt="Toonily Discord Server">
              </div>
            </div>
            </body></html>
            """;
        var source = new ToonilySource(Html(new() { ["/chapter-1"] = html }));
        await ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(new SourceChapter("toonily", "secret-class-38c3e37a", "chapter-1", "Chapter 1", 1, null, null, "en", null)));
    }
    [Fact] public async Task ListChapters_keeps_unnumbered_entries_apart_by_title() {
        const string html = """
            <html><body>
            <ul class="main version-chap no-volumn">
              <li class="wp-manga-chapter">
                <a href="https://toonily.com/serie/secret-class-38c3e37a/one-shot-extra">One-Shot Extra</a>
              </li>
              <li class="wp-manga-chapter">
                <a href="https://toonily.com/serie/secret-class-38c3e37a/special-omake">Special Omake</a>
              </li>
            </ul>
            </body></html>
            """;
        var source = new ToonilySource(Html(new() { ["/serie/"] = html }));
        var chapters = await source.ListChaptersAsync("secret-class-38c3e37a");
        Equal(["One-Shot Extra", "Special Omake"], chapters.Select(c => c.Title));
    }
    private sealed class TimingOutPostFetcher(IHtmlFetcher inner) : IHtmlFetcher {
        public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) => FetchAsync(new HtmlFetchRequest(url), ct);
        public Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) => request.FormBody is not null ? throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException()) : inner.FetchAsync(request, ct);
    }
    [Theory] [InlineData("OnGoing", "Ongoing")]
    [InlineData("Completed", "Completed")]
    [InlineData("Ended", "Completed")]
    [InlineData("Suspended", null)]
    [InlineData("Incomplete", null)]
    public void MapStatus_matches_whole_labels_only(string raw, string? expected) { Equal(expected, ToonilySource.MapStatus(raw)); }
}
