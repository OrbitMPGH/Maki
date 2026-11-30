using System.Collections.Concurrent;
using System.Net;
using Maki.Core.Download;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Core.Tests;

public class GhostChapterTests
{
    private static PageFailure[] Same(int count, int status = 403, long size = 5051) =>
        [.. Enumerable.Repeat(new PageFailure(status, size), count)];

    [Fact]
    public void Identical_4xx_pages_with_nothing_downloaded_are_a_ghost() =>
        Assert.True(GhostChapter.Matches(0, 10, Same(5), soleSource: false));

    [Fact]
    public void Uniform_5xx_is_a_host_problem_not_a_ghost() =>
        Assert.False(GhostChapter.Matches(0, 10, Same(5, status: 502), soleSource: false));

    [Fact]
    public void Mixed_statuses_are_not_a_ghost() =>
        Assert.False(GhostChapter.Matches(0, 10, [.. Same(4), new PageFailure(401, 5051)], soleSource: false));

    [Fact]
    public void Different_body_sizes_are_not_a_ghost() =>
        Assert.False(GhostChapter.Matches(0, 10, [.. Same(4), new PageFailure(403, 5052)], soleSource: false));

    [Fact]
    public void An_unknown_body_size_is_not_a_ghost() =>
        Assert.False(GhostChapter.Matches(0, 10, Same(5).Select(f => f with { BodySize = null }).ToList(), soleSource: false));

    [Fact]
    public void A_single_page_that_arrived_rules_it_out() =>
        Assert.False(GhostChapter.Matches(1, 10, Same(5), soleSource: false));

    [Fact]
    public void Fewer_failures_than_half_the_chapter_are_not_enough()
    {
        Assert.False(GhostChapter.Matches(0, 20, Same(9), soleSource: false));
        Assert.True(GhostChapter.Matches(0, 20, Same(10), soleSource: false));
    }

    [Fact]
    public void A_small_chapter_still_needs_three_failures()
    {
        Assert.Equal(3, GhostChapter.FailuresNeeded(5));
        Assert.False(GhostChapter.Matches(0, 5, Same(2), soleSource: false));
        Assert.True(GhostChapter.Matches(0, 5, Same(3), soleSource: false));
    }

    [Fact]
    public void Too_few_pages_are_left_alone_unless_no_other_source_lists_the_chapter()
    {
        Assert.False(GhostChapter.Matches(0, 4, Same(4), soleSource: false));
        Assert.False(GhostChapter.Matches(0, 3, Same(3), soleSource: false));
        Assert.True(GhostChapter.Matches(0, 3, Same(3), soleSource: true));
        Assert.False(GhostChapter.Matches(0, 2, Same(2), soleSource: true));
    }
}

public sealed class PageDownloaderGhostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maki-ghost-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<int> _requested = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private sealed class Handler(Func<int, HttpResponseMessage> respond, ConcurrentQueue<int> requested) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var page = int.Parse(Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath));
            requested.Enqueue(page);
            return Task.FromResult(respond(page));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Error(int status, int size) =>
        new((HttpStatusCode)status) { Content = new ByteArrayContent(new byte[size]) };

    private static HttpResponseMessage Page() => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };

    private Task<List<string>> Download(int pageCount, Func<int, HttpResponseMessage> respond, GhostChapterCheck? check)
    {
        var downloader = new PageDownloader(new Factory(new Handler(respond, _requested)), new FakeCooldown(),
            TimeProvider.System, NullLogger<PageDownloader>.Instance);
        var pages = new ChapterPages([.. Enumerable.Range(0, pageCount).Select(i => new PageRequest($"https://cdn.example.test/c/{i}.jpg"))]);
        return downloader.DownloadAsync(pages, "fake", _dir, ghostCheck: check);
    }

    private static readonly GhostChapterCheck Listed = new(SoleSource: false);

    [Fact]
    public async Task Every_page_answering_the_same_403_is_a_ghost_and_costs_at_most_half_the_chapter_plus_one_wave()
    {
        var ex = await Assert.ThrowsAsync<GhostChapterException>(() => Download(20, _ => Error(403, 5051), Listed));

        Assert.Equal(new PageFailure(403, 5051), ex.Signature);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.InRange(_requested.Count, GhostChapter.FailuresNeeded(20), GhostChapter.FailuresNeeded(20) + 4);
    }

    [Fact]
    public async Task Without_a_check_the_same_chapter_fails_as_before()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, _ => Error(403, 5051), null));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.InRange(_requested.Count, 1, 4);
    }

    [Fact]
    public async Task Uniform_5xx_is_not_probed_or_called_a_ghost()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, _ => Error(500, 5051), Listed));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.InRange(_requested.Count, 1, 4);
    }

    [Fact]
    public async Task A_404_is_left_to_its_own_failover()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, _ => Error(404, 100), Listed));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.InRange(_requested.Count, 1, 4);
    }

    [Fact]
    public async Task Mixed_statuses_stop_the_probe_at_the_first_page_that_differs()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, i => Error(i == 19 ? 401 : 403, 5051), Listed));

        Assert.InRange(_requested.Count, 1, 5);
    }

    [Fact]
    public async Task Different_body_sizes_are_not_a_ghost()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, i => Error(403, i < 4 ? 5051 : 6000), Listed));

        Assert.InRange(_requested.Count, 1, 5);
    }

    [Fact]
    public async Task A_page_that_arrives_ends_the_probe_and_is_kept_for_the_retry()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, i => i == 19 ? Page() : Error(403, 5051), Listed));

        Assert.InRange(_requested.Count, 1, 5);
        Assert.True(File.Exists(Path.Combine(_dir, "019.jpg")));
    }

    [Fact]
    public async Task Too_few_pages_are_not_probed()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Download(4, _ => Error(403, 5051), Listed));
    }

    [Fact]
    public async Task Three_pages_are_enough_when_no_other_source_lists_the_chapter()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Download(3, _ => Error(403, 5051), Listed));
        await Assert.ThrowsAsync<GhostChapterException>(() => Download(3, _ => Error(403, 5051), new GhostChapterCheck(SoleSource: true)));
    }
}
