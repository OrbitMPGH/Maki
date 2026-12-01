using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Maki.Core.Download;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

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

    [Theory]
    [InlineData(404)]
    [InlineData(408)]
    [InlineData(429)]
    public void A_status_with_its_own_meaning_is_not_a_ghost(int status)
    {
        Assert.False(GhostChapter.IsEligibleStatus(status));
        Assert.False(GhostChapter.Matches(0, 10, Same(5, status), soleSource: false));
    }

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
    public void Half_the_chapter_is_needed_up_to_the_cap()
    {
        Assert.False(GhostChapter.Matches(0, 12, Same(5), soleSource: false));
        Assert.True(GhostChapter.Matches(0, 12, Same(6), soleSource: false));
        Assert.Equal(GhostChapter.MaxFailures, GhostChapter.FailuresNeeded(20));
        Assert.Equal(GhostChapter.MaxFailures, GhostChapter.FailuresNeeded(200));
        Assert.True(GhostChapter.Matches(0, 200, Same(GhostChapter.MaxFailures), soleSource: false));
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

    [Fact]
    public void The_detail_is_a_bare_token() =>
        Assert.Equal("HTTP 403, 5051 B, 8/20",
            new GhostChapterException(new PageFailure(403, 5051), 8, 20, new HttpRequestException()).Message);
}

public class GhostProbeBudgetTests
{
    [Fact]
    public void A_source_that_spent_its_budget_is_refused_until_the_window_passes()
    {
        var time = new FakeTimeProvider();
        var budget = new GhostProbeBudget(time, requestsPerWindow: 3, window: TimeSpan.FromMinutes(10));

        Assert.True(budget.TryTake("mangafire"));
        Assert.True(budget.TryTake("MangaFire"));
        Assert.True(budget.TryTake("mangafire"));
        Assert.False(budget.TryTake("mangafire"));
        Assert.True(budget.TryTake("mangadex"));

        time.Advance(TimeSpan.FromMinutes(9));
        Assert.False(budget.TryTake("mangafire"));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(budget.TryTake("mangafire"));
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

    private sealed class Handler(Func<int, CancellationToken, HttpResponseMessage> respond, ConcurrentQueue<int> requested)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var page = int.Parse(Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath));
            requested.Enqueue(page);
            return Task.FromResult(respond(page, ct));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>A body that never arrives; once the read is cancelled it fails the way an aborted socket does.</summary>
    private sealed class StalledBody(bool ioErrorOnCancel) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException) when (ioErrorOnCancel)
            {
                throw new IOException("The connection was aborted");
            }

            return 0;
        }
    }

    private static HttpResponseMessage Error(int status, int size) =>
        new((HttpStatusCode)status) { Content = new ByteArrayContent(new byte[size]) };

    private static HttpResponseMessage Stalled(int status, bool ioErrorOnCancel = false) =>
        new((HttpStatusCode)status) { Content = new StreamContent(new StalledBody(ioErrorOnCancel)) };

    private static HttpResponseMessage Page() => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };

    private static readonly GhostChapterCheck Listed = new(SoleSource: false);

    private Task<List<string>> Download(int pageCount, Func<int, HttpResponseMessage> respond, GhostChapterCheck? check,
        GhostProbeBudget? budget = null, string source = "fake") =>
        Download(pageCount, (i, _) => respond(i), check, budget, source);

    private Task<List<string>> Download(int pageCount, Func<int, CancellationToken, HttpResponseMessage> respond,
        GhostChapterCheck? check, GhostProbeBudget? budget = null, string source = "fake")
    {
        var downloader = new PageDownloader(new Factory(new Handler(respond, _requested)), new FakeCooldown(),
            TimeProvider.System, NullLogger<PageDownloader>.Instance, probeBudget: budget);
        var pages = new ChapterPages([.. Enumerable.Range(0, pageCount).Select(i => new PageRequest($"https://cdn.example.test/c/{i}.jpg"))]);
        return downloader.DownloadAsync(pages, source, _dir, ghostCheck: check);
    }

    private void Cache(int page)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, $"{page:000}.jpg"), [1, 2, 3]);
    }

    [Fact]
    public async Task Every_page_answering_the_same_403_is_a_ghost_within_the_probe_cap()
    {
        var ex = await Assert.ThrowsAsync<GhostChapterException>(() => Download(20, _ => Error(403, 5051), Listed));

        Assert.Equal(new PageFailure(403, 5051), ex.Signature);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.InRange(_requested.Count, GhostChapter.MaxFailures, GhostChapter.MaxFailures + 4);
    }

    [Fact]
    public async Task A_long_chapter_costs_no_more_than_a_short_one()
    {
        await Assert.ThrowsAsync<GhostChapterException>(() => Download(120, _ => Error(403, 5051), Listed));

        Assert.InRange(_requested.Count, GhostChapter.MaxFailures, GhostChapter.MaxFailures + 4);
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
    public async Task Uniform_408_is_a_timeout_not_a_ghost()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, _ => Error(408, 5051), Listed));

        Assert.Equal(HttpStatusCode.RequestTimeout, ex.StatusCode);
        Assert.InRange(_requested.Count, 1, 4);
    }

    [Fact]
    public async Task A_404_is_left_to_its_own_failover_without_waiting_on_its_body()
    {
        var clock = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, _ => Stalled(404), Listed));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.InRange(_requested.Count, 1, 4);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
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
    public async Task A_page_saved_by_an_earlier_attempt_rules_it_out()
    {
        Cache(5);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(6, _ => Error(403, 5051), Listed));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.True(File.Exists(Path.Combine(_dir, "005.jpg")));
    }

    [Fact]
    public async Task A_saved_page_outside_both_the_first_pass_and_the_probe_still_rules_it_out()
    {
        Cache(8);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, _ => Error(403, 5051), Listed));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.DoesNotContain(8, _requested);
    }

    [Fact]
    public async Task A_client_timeout_during_the_probe_ends_it_and_the_first_error_stands()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, i =>
            i == 19 ? throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout") : Error(403, 5051),
            Listed));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task A_sibling_read_cut_short_by_the_first_failure_does_not_break_the_signature()
    {
        // Pages 1 to 3 start with page 0 and are still reading when it fails and the pass is cancelled.
        await Assert.ThrowsAsync<GhostChapterException>(() => Download(20, (i, _) =>
            i is >= 1 and <= 3 ? Stalled(403, ioErrorOnCancel: true) : Error(403, 5051), Listed));
    }

    [Fact]
    public async Task A_source_that_spent_its_probe_budget_fails_the_old_way_until_the_window_passes()
    {
        var time = new FakeTimeProvider();
        var budget = new GhostProbeBudget(time, requestsPerWindow: GhostChapter.MaxFailures);
        while (budget.TryTake("fake"))
        {
        }

        await Assert.ThrowsAsync<HttpRequestException>(() => Download(20, _ => Error(403, 5051), Listed, budget));
        Assert.InRange(_requested.Count, 1, 4);

        await Assert.ThrowsAsync<GhostChapterException>(() => Download(20, _ => Error(403, 5051), Listed, budget, source: "other"));

        time.Advance(GhostProbeBudget.Window);
        await Assert.ThrowsAsync<GhostChapterException>(() => Download(20, _ => Error(403, 5051), Listed, budget));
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
