using System.Net;
using Maki.Core.Http;
using Maki.Sources.Common;
using Microsoft.Extensions.Time.Testing;

namespace Maki.Sources.Tests;

public class PerHostRateLimitingHandlerTests
{
    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    // One request an hour, so a second request to the same host stays queued for the whole test.
    private readonly HostRateLimiters _limiters = new(() => RateLimitingHandler.TokenBucket(1, TimeSpan.FromHours(1)));

    private HttpClient Client() =>
        new(new PerHostRateLimitingHandler(_limiters) { InnerHandler = new OkHandler() });

    private long QueuedOn(string host) => _limiters.For(host).GetStatistics()!.CurrentQueuedCount;

    [Fact]
    public async Task A_spent_budget_on_one_host_does_not_delay_another_host()
    {
        using var client = Client();
        await client.GetAsync("https://a.example/one");

        var queuedOnA = client.GetAsync("https://a.example/two");
        using var onB = await client.GetAsync("https://b.example/one").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.OK, onB.StatusCode);
        Assert.False(queuedOnA.IsCompleted);
        Assert.Equal(1, QueuedOn("a.example"));
    }

    [Fact]
    public async Task Requests_to_the_same_host_share_one_budget()
    {
        using var client = Client();
        await client.GetAsync("https://a.example/one");

        var second = client.GetAsync("https://A.example/two");

        Assert.Equal(1, QueuedOn("a.example"));
        Assert.False(second.IsCompleted);
    }

    private sealed class Hangs : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Task Entered => _entered.Task;

        public int Calls => _calls;

        public bool Hang { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (Hang)
            {
                _entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }
    }

    // The chain the challenge-fetcher client is registered with.
    private static HttpClient FetcherClient(HostRateLimiters limiters, FakeTimeProvider time, HttpMessageHandler transport) =>
        new(new RequestTimeoutHandler(TimeSpan.FromMinutes(10), time)
        {
            InnerHandler = new PerHostRateLimitingHandler(limiters)
            {
                InnerHandler = new RateLimitDetectingHandler(treat503AsRateLimit: false)
                {
                    InnerHandler = new RequestTimeoutHandler(TimeSpan.FromSeconds(30), time, bufferBody: true) { InnerHandler = transport },
                },
            },
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    private static async Task QueuedOnAsync(HostRateLimiters limiters, string host)
    {
        while (limiters.For(host).GetStatistics()!.CurrentQueuedCount == 0)
        {
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_request_queued_longer_than_its_budget_still_succeeds()
    {
        var time = new FakeTimeProvider();
        using var limiters = new HostRateLimiters(() => new LazyTokenBucket(1, TimeSpan.FromMinutes(5), 1, time));
        using var client = FetcherClient(limiters, time, new Hangs());
        using var first = await client.GetAsync("https://a.example/one");

        var queued = client.GetAsync("https://a.example/two");
        await QueuedOnAsync(limiters, "a.example").WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromMinutes(5));

        using var answered = await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
    }

    [Fact]
    public async Task A_request_that_hangs_after_its_permit_times_out()
    {
        var time = new FakeTimeProvider();
        using var limiters = new HostRateLimiters(() => new LazyTokenBucket(1, TimeSpan.FromMinutes(5), 1, time));
        var transport = new Hangs { Hang = true };
        using var client = FetcherClient(limiters, time, transport);

        var request = client.GetAsync("https://a.example/one");
        await transport.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(30));

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => request);
        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task A_request_cancelled_while_queued_never_reaches_the_site()
    {
        var time = new FakeTimeProvider();
        using var limiters = new HostRateLimiters(() => new LazyTokenBucket(1, TimeSpan.FromMinutes(5), 1, time));
        var transport = new Hangs();
        using var client = FetcherClient(limiters, time, transport);
        using var first = await client.GetAsync("https://a.example/one");
        using var cts = new CancellationTokenSource();

        var queued = client.GetAsync("https://a.example/two", cts.Token);
        await QueuedOnAsync(limiters, "a.example").WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Null(ex.InnerException as TimeoutException);
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public async Task A_challenge_503_still_reaches_the_caller()
    {
        var time = new FakeTimeProvider();
        using var limiters = new HostRateLimiters(() => new LazyTokenBucket(1, TimeSpan.FromMinutes(5), 1, time));
        using var client = FetcherClient(limiters, time, new Challenge());

        using var response = await client.GetAsync("https://a.example/one").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("challenge", await response.Content.ReadAsStringAsync());
    }

    private sealed class Challenge : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("challenge") });
    }
}
