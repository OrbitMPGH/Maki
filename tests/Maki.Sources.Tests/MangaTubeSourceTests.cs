using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Maki.Core.Http;
using Maki.Core.Sources;
using Maki.Sources.Common;
using Maki.Sources.MangaTube;

namespace Maki.Sources.Tests;

public class MangaTubeSourceTests
{
    private static MangaTubeSource SourceFor(Dictionary<string, string> responses) =>
        new(new FakeHttpClientFactory(responses));

    [Fact]
    public async Task Search_maps_hits_to_series_results()
    {
        var source = SourceFor(new()
        {
            ["quick-search"] = FakeHttpClientFactory.Fixture("mangatube-search.json")
        });

        var results = await source.SearchAsync("one piece");

        Assert.Equal(9, results.Count);
        Assert.Contains(results, r => r.SourceSeriesId == "one_piece" && r.Title == "One Piece");
        var onePiece = results.Single(r => r.SourceSeriesId == "one_piece");
        Assert.Equal("https://manga-tube.me/series/one_piece", onePiece.Url);
        Assert.NotNull(onePiece.CoverUrl);
    }

    [Fact]
    public async Task GetSeries_reads_title_status_and_cover()
    {
        var source = SourceFor(new()
        {
            ["api/manga/one_piece"] = FakeHttpClientFactory.Fixture("mangatube-series.json")
        });

        var detail = await source.GetSeriesAsync("one_piece");

        Assert.Equal(["Eiichiro Oda", "Oda Eiichiro"], detail.Authors!);
        Assert.Equal("One Piece", detail.Title);
        Assert.Equal("https://manga-tube.me/series/one_piece", detail.Url);
        // status: 0 on this (ongoing) title maps to null, not "Ongoing" - only 1/2 are known.
        Assert.Null(detail.Status);
        Assert.NotNull(detail.CoverUrl);
        Assert.NotNull(detail.Description);
    }

    [Fact]
    public async Task ListChapters_parses_numbers_language_and_dates_and_normalizes_ascending()
    {
        var source = SourceFor(new()
        {
            ["one_piece/chapters"] = FakeHttpClientFactory.Fixture("mangatube-chapters.json")
        });

        var chapters = await source.ListChaptersAsync("one_piece");

        Assert.Equal(5, chapters.Count);
        Assert.Equal([1189m, 1190m, 1191m, 1192m, 1193m], chapters.Select(c => c.Number));
        Assert.All(chapters, c => Assert.Equal("de", c.Language));
        Assert.All(chapters, c => Assert.Equal("mangatube", c.SourceName));
        Assert.All(chapters, c => Assert.NotNull(c.Title));

        var first = chapters.Single(c => c.Number == 1193m);
        Assert.Equal("19830", first.SourceChapterId);
        Assert.Equal("Ich arbeite noch daran", first.Title);
        Assert.Equal("https://manga-tube.me/series/one_piece/read/19830", first.Url);
        // publishedAt "2026-09-13 12:53:06" has no timezone; treated as Europe/Berlin (CEST,
        // UTC+2 in September) and converted to UTC.
        Assert.Equal(new DateTime(2026, 9, 13, 10, 53, 6, DateTimeKind.Utc), first.ReleaseDate);
    }

    [Fact]
    public async Task ListChapters_drops_hidden_and_unpublished_rows_and_handles_subnumbers()
    {
        const string body = """
        {
            "success": true,
            "data": {
                "chapters": [
                    { "id": 1, "number": 5, "subNumber": 0, "volume": 0, "name": "Visible", "hidden": false, "published": true, "publishedAt": "2026-01-01 00:00:00" },
                    { "id": 2, "number": 6, "subNumber": 0, "volume": 0, "name": "Hidden", "hidden": true, "published": true, "publishedAt": "2026-01-01 00:00:00" },
                    { "id": 3, "number": 7, "subNumber": 0, "volume": 0, "name": "Unpublished", "hidden": false, "published": false, "publishedAt": "2026-01-01 00:00:00" },
                    { "id": 4, "number": 5, "subNumber": 1, "volume": 2, "name": "", "hidden": false, "published": true, "publishedAt": "2026-01-01 00:00:00" }
                ]
            }
        }
        """;

        var source = SourceFor(new() { ["edge_series/chapters"] = body });

        var chapters = await source.ListChaptersAsync("edge_series");

        Assert.Equal(2, chapters.Count);
        Assert.DoesNotContain(chapters, c => c.SourceChapterId is "2" or "3");

        var subChapter = chapters.Single(c => c.SourceChapterId == "4");
        Assert.Equal(5.1m, subChapter.Number);
        Assert.Equal(2, subChapter.Volume);
        // A blank name still needs a non-null Title: ChapterIdentity dedupes null-number
        // chapters by Title, and this one does have a number, but an empty name must not
        // leak through as an empty-string title either.
        Assert.Null(subChapter.Title);
    }

    [Fact]
    public async Task ListChapters_treats_a_licence_check_401_as_zero_chapters()
    {
        // FakeHttpClientFactory only ever answers 200, so the 401 status itself (not just the
        // fixture's error body) needs its own handler to prove ListChaptersAsync reacts to it.
        var handler = new StatusCodeHandler(HttpStatusCode.Unauthorized,
            FakeHttpClientFactory.Fixture("mangatube-chapters-licensed.json"));
        var licensedSource = new MangaTubeSource(new SingleHandlerFactory(handler));

        var chapters = await licensedSource.ListChaptersAsync("solo_leveling");

        Assert.Empty(chapters);
    }

    [Fact]
    public async Task ListChapters_surfaces_a_429_as_a_rate_limit()
    {
        var handler = new StatusCodeHandler(HttpStatusCode.TooManyRequests, """{"success":false,"error":["too-many-requests"]}""");
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.ListChaptersAsync("one_piece"));
        Assert.True(RateLimitDetector.IsRateLimit(ex, out _));
    }

    [Fact]
    public async Task ListChapters_throws_when_data_chapters_is_missing()
    {
        var source = SourceFor(new() { ["one_piece/chapters"] = """{"success":true,"data":{}}""" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ListChaptersAsync("one_piece"));
    }

    [Fact]
    public async Task GetSeries_and_Search_throw_on_a_rate_limit_status()
    {
        var handler = new StatusCodeHandler(HttpStatusCode.ServiceUnavailable, """{"success":false}""", TimeSpan.FromSeconds(42));
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));

        var seriesEx = await Assert.ThrowsAsync<RateLimitException>(() => source.GetSeriesAsync("one_piece"));
        await Assert.ThrowsAsync<RateLimitException>(() => source.SearchAsync("one piece"));
        Assert.Equal(TimeSpan.FromSeconds(42), seriesEx.RetryAfter);
    }

    [Fact]
    public async Task GetPages_throws_a_rate_limit_rather_than_ChapterLocked_on_429()
    {
        var handler = new StatusCodeHandler(HttpStatusCode.TooManyRequests, """{"success":false}""");
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => source.GetPagesAsync(
            new SourceChapter("mangatube", "one_piece", "19830", "1193", 1193m, null, "Ch. 1193", "de", null)));
        Assert.True(RateLimitDetector.IsRateLimit(ex, out _));
    }

    [Fact]
    public async Task GetPages_orders_by_page_number_and_sets_referer()
    {
        var source = SourceFor(new()
        {
            ["one_piece/chapter/19830"] = FakeHttpClientFactory.Fixture("mangatube-pages.json")
        });

        var pages = await source.GetPagesAsync(new SourceChapter(
            "mangatube", "one_piece", "19830", "1193", 1193m, null, "Ich arbeite noch daran", "de", null));

        Assert.Equal(16, pages.Pages.Count);
        Assert.Equal(
            "https://a.mtcdn.org/m/4-one_piece/7cc60240-7d4f-4ad4-a808-ecabd3805b0f/processed/001_Q6NCQI.png",
            pages.Pages[0].Url);
        Assert.Equal(
            "https://a.mtcdn.org/m/4-one_piece/7cc60240-7d4f-4ad4-a808-ecabd3805b0f/processed/016_vaBf7B.png",
            pages.Pages[^1].Url);
        Assert.All(pages.Pages, p => Assert.Equal("https://manga-tube.me/", p.Headers!["Referer"]));
    }

    [Fact]
    public async Task GetPages_throws_ChapterLocked_when_the_chapter_is_licence_restricted()
    {
        var handler = new StatusCodeHandler(HttpStatusCode.Unauthorized, """{"success":false,"error":["licence-check"]}""");
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(
            new SourceChapter("mangatube", "solo_leveling", "1", "1", 1m, null, "Ch. 1", "de", null)));
    }

    [Fact]
    public async Task GetPages_throws_ChapterLocked_instead_of_returning_an_empty_list()
    {
        const string body = """{"success":true,"data":{"chapter":{"pages":[]}}}""";
        var source = SourceFor(new() { ["chapter/1"] = body });

        await Assert.ThrowsAsync<ChapterLockedException>(() => source.GetPagesAsync(
            new SourceChapter("mangatube", "some_series", "1", "1", 1m, null, "Ch. 1", "de", null)));
    }

    [Theory]
    [InlineData("https://manga-tube.me/series/one_piece", "one_piece")]
    [InlineData("https://manga-tube.me/series/one_piece/", "one_piece")]
    [InlineData("https://manga-tube.me/series/one_piece/read/19830/1", null)]
    [InlineData("https://manga-tube.me/api/manga/one_piece", null)]
    [InlineData("https://example.com/series/one_piece", null)]
    public void ResolveSeriesIdFromUrl_accepts_only_bare_series_pages(string url, string? expected)
    {
        ISource source = SourceFor([]);
        Assert.Equal(expected, source.ResolveSeriesIdFromUrl(new Uri(url)));
    }

    // ── Challenge solver ──────────────────────────────────────────────

    [Fact]
    public async Task Session_solves_the_proof_of_work_once_and_reuses_the_pass()
    {
        var handler = new ChallengeHandler(
            challengeHtml: FakeHttpClientFactory.Fixture("mangatube-challenge.html"),
            realResponsesByPathSubstring: new()
            {
                ["one_piece/chapters"] = FakeHttpClientFactory.Fixture("mangatube-chapters.json"),
                ["api/manga/one_piece"] = FakeHttpClientFactory.Fixture("mangatube-series.json"),
            });
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));

        var detail = await source.GetSeriesAsync("one_piece");
        var chapters = await source.ListChaptersAsync("one_piece");

        Assert.Equal("One Piece", detail.Title);
        Assert.Equal(5, chapters.Count);

        // Solved exactly once even though two different endpoints were called afterwards.
        Assert.Equal(1, handler.ShellFetches);
        Assert.Equal(1, handler.SolveAttempts);
        Assert.True(source.ChallengeState.Solved);

        // The first nonce whose hash starts with the 16 zero bits mangatube-challenge.html asks for.
        Assert.Equal("65889", handler.LastSolutionSubmitted);
    }

    [Fact]
    public async Task Session_re_solves_when_the_server_rejects_an_unexpired_pass()
    {
        var handler = new ChallengeHandler(
            challengeHtml: FakeHttpClientFactory.Fixture("mangatube-challenge.html"),
            realResponsesByPathSubstring: new()
            {
                ["api/manga/one_piece"] = FakeHttpClientFactory.Fixture("mangatube-series.json"),
            });
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));

        await source.GetSeriesAsync("one_piece");
        handler.RevokeCurrentPass();
        var detail = await source.GetSeriesAsync("one_piece");

        Assert.Equal("One Piece", detail.Title);
        Assert.Equal(2, handler.SolveAttempts);
    }

    [Fact]
    public async Task A_challenge_that_asks_for_too_much_work_is_refused()
    {
        var handler = new ChallengeHandler(
            FakeHttpClientFactory.Fixture("mangatube-challenge.html").Replace("\"d\":16", "\"d\":32"), []);
        var source = new MangaTubeSource(new SingleHandlerFactory(handler));

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetSeriesAsync("one_piece"));

        Assert.Equal(0, handler.SolveAttempts);
    }

    [Fact]
    public async Task Proof_of_work_stops_when_it_is_cancelled()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ProofOfWork.SolveAsync("a text no short search answers:", ProofOfWork.MaxBits, cancel.Token));
    }

    [Fact]
    public void ParseChallenge_reads_the_shell_page_markers()
    {
        var challenge = MangaTubeSession.ParseChallenge(FakeHttpClientFactory.Fixture("mangatube-challenge.html"));

        Assert.StartsWith("1798431048506.", challenge.Token);
        Assert.Equal(16, challenge.ZeroBits);
    }

    /// <summary>Answers every request with a fixed status/body, for a series that is fully
    /// licence-blocked (both the chapters call and the page call 401 the same way).</summary>
    private sealed class StatusCodeHandler(HttpStatusCode status, string body, TimeSpan? retryAfter = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            response.Headers.RetryAfter = retryAfter is { } wait ? new RetryConditionHeaderValue(wait) : null;
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// Models the real site's handshake: any request without the solved cookie gets the
    /// challenge shell, "GET /" serves the shell explicitly, "POST /" grades the solve and
    /// sets a fresh pass cookie, and only a request carrying the latest, unrevoked cookie
    /// reaches the real fixture keyed by a path substring.
    /// </summary>
    private sealed class ChallengeHandler(
        string challengeHtml, Dictionary<string, string> realResponsesByPathSubstring) : HttpMessageHandler
    {
        private string? _passCookie;

        public int ShellFetches { get; private set; }
        public int SolveAttempts { get; private set; }
        public string? LastSolutionSubmitted { get; private set; }

        /// <summary>The server drops the current pass even though its stated expiry is years away.</summary>
        public void RevokeCurrentPass() => _passCookie = null;

        private HttpResponseMessage Challenge()
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(challengeHtml) };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return response;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Post && path == "/")
            {
                SolveAttempts++;
                LastSolutionSubmitted = request.Headers.GetValues("x-challange-nonce").Single();
                _passCookie = $"__mtbpass=4102444800000:solved-{SolveAttempts}";
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"responseCode":0}""", Encoding.UTF8, "application/json")
                };
                response.Headers.TryAddWithoutValidation("Set-Cookie", $"{_passCookie}; HttpOnly; path=/");
                return Task.FromResult(response);
            }

            if (request.Method == HttpMethod.Get && path == "/")
            {
                ShellFetches++;
                return Task.FromResult(Challenge());
            }

            var hasPass = _passCookie is not null &&
                          request.Headers.TryGetValues("Cookie", out var cookies) &&
                          cookies.Any(c => c.Contains(_passCookie, StringComparison.Ordinal));
            if (!hasPass)
            {
                return Task.FromResult(Challenge());
            }

            foreach (var (substring, body) in realResponsesByPathSubstring)
            {
                if (path.Contains(substring, StringComparison.OrdinalIgnoreCase) ||
                    request.RequestUri!.ToString().Contains(substring, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($"No fixture for {path}")
            });
        }
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://manga-tube.me/") };
    }

    // A chapter stamped in the spring hour Berlin's clocks skip threw on conversion and failed the whole
    // listing, on every sync (bug hunt L10-02).
    [Fact]
    public void A_release_time_in_the_skipped_spring_hour_is_read_as_the_hour_after()
    {
        Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc),
            MangaTubeSource.ParseReleaseDate("2026-03-29 02:30:00"));
    }
}
