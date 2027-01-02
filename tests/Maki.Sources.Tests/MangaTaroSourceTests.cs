using System.Net;
using Maki.Core.Sources;
using Maki.Sources.MangaTaro;

namespace Maki.Sources.Tests;

public class MangaTaroSourceTests
{
    private static MangaTaroSource SourceFor(Dictionary<string, string> responses) =>
        new(new FakeHttpClientFactory(responses));

    [Fact]
    public async Task Search_keys_results_by_post_id_and_skips_novels()
    {
        var source = SourceFor(new() { ["auth/search"] = FakeHttpClientFactory.Fixture("mangataro-search.json") });

        var results = await source.SearchAsync("solo leveling");

        Assert.Equal(["9066", "5076", "647771"], results.Select(r => r.SourceSeriesId));
        Assert.Equal("Solo Leveling", results[0].Title);
        Assert.Equal("https://mangataro.org/manga/solo-leveling", results[0].Url);
        Assert.Equal("https://mangataro.org/content/media/222295l.webp", results[0].CoverUrl);
        Assert.StartsWith("Chugong", results[0].Author);
    }

    [Fact]
    public async Task GetSeries_reads_the_wordpress_post()
    {
        var source = SourceFor(new() { ["wp-json/wp/v2/manga/5076"] = FakeHttpClientFactory.Fixture("mangataro-detail.json") });

        var detail = await source.GetSeriesAsync("5076");

        Assert.Equal("Solo Leveling: Ragnarok", detail.Title);
        Assert.Equal("https://mangataro.org/manga/solo-leveling-ragnarok", detail.Url);
        Assert.Equal("https://mangataro.org/content/media/solo-leveling-ragnarok.jpg", detail.CoverUrl);
        Assert.DoesNotContain("<p>", detail.Description);
    }

    [Fact]
    public async Task ListChapters_reads_groups_languages_and_ids()
    {
        var factory = new FakeHttpClientFactory(new() { ["auth/manga-chapters"] = FakeHttpClientFactory.Fixture("mangataro-chapters.json") });
        var source = new MangaTaroSource(factory);

        var chapters = await source.ListChaptersAsync("5076");

        Assert.Equal([62m, 63m, 66m, 199m, 200m], chapters.Select(c => c.Number!.Value));
        var last = chapters[^1];
        Assert.Equal("665893", last.SourceChapterId);
        Assert.Equal("Asura Scans", last.Group);
        Assert.Equal("Side Story 21 { THE END }", last.Title);
        Assert.Equal("en", last.Language);
        Assert.Equal("https://mangataro.org/read/solo-leveling-ragnarok/ch200-665893", last.Url);
        Assert.NotNull(last.ReleaseDate);
        Assert.Null(chapters[0].Group);
        Assert.Null(chapters[2].Title);
        Assert.Contains("manga_id=5076", factory.Requests.Single());
    }

    [Fact]
    public async Task ListChapters_without_a_chapter_array_throws()
    {
        var source = SourceFor(new() { ["auth/manga-chapters"] = """{"success":false}""" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("5076"));
    }

    [Fact]
    public void Chapter_list_token_is_the_hourly_md5_signature()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        var path = MangaTaroSource.ChapterListPath("5076", 0, now);

        Assert.Contains("_ts=1796083200", path);
        Assert.Contains("_t=578a59e2824e4300", path);
        Assert.Contains("order=DESC", path);
    }

    [Fact]
    public async Task GetPages_returns_the_image_list_with_a_referer()
    {
        var source = SourceFor(new() { ["chapter-content?chapter_id=665893"] = FakeHttpClientFactory.Fixture("mangataro-pages.json") });
        var chapter = new SourceChapter("mangataro", "5076", "665893", "200", 200m, null, null, "en", null);

        var pages = await source.GetPagesAsync(chapter);

        Assert.Equal(3, pages.Pages.Count);
        Assert.StartsWith("https://mangataro.yachts/storage/chapters/", pages.Pages[0].Url);
        Assert.All(pages.Pages, p => Assert.Equal("https://mangataro.org/", p.Headers!["Referer"]));
    }

    [Fact]
    public async Task GetPages_drops_group_avatars()
    {
        var source = SourceFor(new()
        {
            ["chapter-content"] = """{"success":true,"images":["https://x/1.webp","https://mangataro.org/group-avatars/g.webp"]}"""
        });

        var pages = await source.GetPagesAsync(new SourceChapter("mangataro", "1", "2", "1", 1m, null, null, "en", null));

        Assert.Equal(["https://x/1.webp"], pages.Pages.Select(p => p.Url));
    }

    [Fact]
    public async Task GetPages_without_an_image_list_throws()
    {
        var source = SourceFor(new() { ["chapter-content"] = """{"success":false}""" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.GetPagesAsync(new SourceChapter("mangataro", "1", "2", "1", 1m, null, null, "en", null)));
    }

    [Fact]
    public async Task Resolves_a_series_url_through_the_page_body()
    {
        var source = SourceFor(new() { ["manga/solo-leveling-ragnarok"] = """<html><body class="x" data-manga-id="5076"></body></html>""" });

        Assert.Equal("5076", await source.ResolveSeriesIdFromUrlAsync(new Uri("https://mangataro.org/manga/solo-leveling-ragnarok")));
        Assert.Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://example.com/manga/x")));
    }

    [Fact]
    public async Task Resolving_ignores_other_paths_and_a_dead_page()
    {
        var source = SourceFor(new());

        Assert.Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://mangataro.org/wp-json/wp/v2/manga/5076")));
        Assert.Null(await source.ResolveSeriesIdFromUrlAsync(new Uri("https://mangataro.org/manga/gone")));
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private const string OneChapter =
        """{"success":true,"has_more":false,"chapters":[{"id":"7","chapter":"1","language":"en","date":"1 day ago"}]}""";

    [Fact]
    public async Task A_refused_token_is_signed_again_on_the_servers_clock()
    {
        var serverNow = Now.AddHours(2);
        var factory = new ScriptedHttpClientFactory((_, i) => i == 0
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Headers = { Date = serverNow } }
            : Json(OneChapter));
        var source = new MangaTaroSource(factory, new FixedClock(Now));

        var chapters = await source.ListChaptersAsync("5076");

        Assert.Single(chapters);
        Assert.Equal(2, factory.Requests.Count);
        Assert.Contains($"_ts={Now.ToUnixTimeSeconds()}", factory.Requests[0]);
        Assert.Contains($"_ts={serverNow.ToUnixTimeSeconds()}", factory.Requests[1]);
    }

    [Fact]
    public async Task A_second_refusal_throws()
    {
        var factory = new ScriptedHttpClientFactory((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Forbidden) { Headers = { Date = Now.AddHours(2) } });
        var source = new MangaTaroSource(factory, new FixedClock(Now));

        await Assert.ThrowsAsync<HttpRequestException>(() => source.ListChaptersAsync("5076"));
        Assert.Equal(2, factory.Requests.Count);
    }

    [Fact]
    public async Task ListChapters_follows_has_more_to_the_next_offset()
    {
        var factory = new ScriptedHttpClientFactory((request, _) => request.RequestUri!.Query.Contains("offset=0&")
            ? Json("""{"success":true,"has_more":true,"chapters":[{"id":"1","chapter":"1","language":"en"}]}""")
            : Json("""{"success":true,"has_more":false,"chapters":[{"id":"2","chapter":"2","language":"en"}]}"""));
        var source = new MangaTaroSource(factory, new FixedClock(Now));

        var chapters = await source.ListChaptersAsync("5076");

        Assert.Equal([1m, 2m], chapters.Select(c => c.Number!.Value));
        Assert.Contains("offset=500&", factory.Requests[1]);
    }

    [Fact]
    public async Task ListChapters_without_has_more_throws_instead_of_reading_as_complete()
    {
        var source = SourceFor(new() { ["auth/manga-chapters"] = """{"success":true,"chapters":[{"id":"1","chapter":"1","language":"en"}]}""" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("5076"));
    }

    [Fact]
    public async Task ListChapters_that_still_has_more_at_the_page_cap_throws()
    {
        var source = SourceFor(new()
        {
            ["auth/manga-chapters"] = """{"success":true,"has_more":true,"chapters":[{"id":"1","chapter":"1","language":"en"}]}"""
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("5076"));
    }

    [Fact]
    public async Task ListChapters_leaves_out_a_row_without_a_language_and_throws_when_none_has_one()
    {
        var mixed = SourceFor(new()
        {
            ["auth/manga-chapters"] = """
                {"success":true,"has_more":false,"chapters":[
                  {"id":"1","chapter":"1","language":"en"},
                  {"id":"2","chapter":"2"}]}
                """
        });
        var none = SourceFor(new()
        {
            ["auth/manga-chapters"] = """{"success":true,"has_more":false,"chapters":[{"id":"2","chapter":"2"}]}"""
        });

        Assert.Equal(["1"], (await mixed.ListChaptersAsync("5076")).Select(c => c.SourceChapterId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => none.ListChaptersAsync("5076"));
    }

    [Fact]
    public async Task A_non_numeric_id_is_refused_before_any_request()
    {
        var factory = new FakeHttpClientFactory([]);
        var source = new MangaTaroSource(factory);

        await Assert.ThrowsAsync<ArgumentException>(() => source.ListChaptersAsync("5076&x=1"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            source.GetPagesAsync(new SourceChapter("mangataro", "1", "../x", "1", 1m, null, null, "en", null)));
        Assert.Empty(factory.Requests);
    }

    [Fact]
    public async Task ListChapters_leaves_out_deleted_chapters_and_other_types()
    {
        var source = SourceFor(new()
        {
            ["auth/manga-chapters"] = """
                {"success":true,"has_more":false,"chapters":[
                  {"id":"1","chapter":"1","language":"en","chapter_type":"media","url":"https://mangataro.org/read/x/ch1-1"},
                  {"id":"2","chapter":"2","language":"en","chapter_type":"media","url":false},
                  {"id":"3","chapter":"3","language":"en","chapter_type":"text","url":"https://mangataro.org/read/x/ch3-3"}]}
                """
        });

        Assert.Equal(["1"], (await source.ListChaptersAsync("5076")).Select(c => c.SourceChapterId));
    }

    [Fact]
    public async Task Search_asks_for_fifty_results()
    {
        string? body = null;
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            using var reader = new StreamReader(request.Content!.ReadAsStream());
            body = reader.ReadToEnd();
            return Json("""{"results":[]}""");
        });

        await new MangaTaroSource(factory).SearchAsync("love");

        Assert.Contains("\"limit\":50", body);
    }
}
