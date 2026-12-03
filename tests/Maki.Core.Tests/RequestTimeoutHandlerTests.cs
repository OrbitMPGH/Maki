using System.Net;
using System.Threading.RateLimiting;
using Maki.Core.Http;
using Microsoft.Extensions.Time.Testing;

namespace Maki.Core.Tests;

public class RequestTimeoutHandlerTests
{
    private readonly FakeTimeProvider _time = new();

    private sealed class Ok : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class Hangs : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StalledBody : HttpContent
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reading => _reading.Task;

        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken ct)
        {
            _reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class Answers(HttpStatusCode status, HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    private sealed class Counts : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }

    // The chain a rate-limited source client is registered with: no client timeout, a queue cap
    // outside the limiter, and the request's own budget inside it.
    private HttpClient SourceClient(RateLimiter limiter, HttpMessageHandler transport) =>
        new(new RequestTimeoutHandler(TimeSpan.FromMinutes(10), _time)
        {
            InnerHandler = new RateLimitingHandler(limiter)
            {
                InnerHandler = new RequestTimeoutHandler(TimeSpan.FromSeconds(30), _time, bufferBody: true) { InnerHandler = transport },
            },
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    private static async Task QueuedOnAsync(RateLimiter limiter)
    {
        while (limiter.GetStatistics()!.CurrentQueuedCount == 0)
        {
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_request_that_hangs_times_out_like_the_client_would()
    {
        var hangs = new Hangs();
        using var client = new HttpClient(new RequestTimeoutHandler(TimeSpan.FromSeconds(30), _time) { InnerHandler = hangs })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        var request = client.GetAsync("http://lan.test/a");
        await hangs.Entered;
        _time.Advance(TimeSpan.FromSeconds(30));

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => request);
        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task The_caller_cancelling_stays_a_plain_cancellation()
    {
        var hangs = new Hangs();
        using var client = new HttpClient(new RequestTimeoutHandler(TimeSpan.FromMinutes(1), _time) { InnerHandler = hangs });
        using var cts = new CancellationTokenSource();

        var request = client.GetAsync("http://lan.test/a", cts.Token);
        await hangs.Entered;
        await cts.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Null(ex.InnerException as TimeoutException);
    }

    [Fact]
    public async Task Time_spent_queued_for_a_permit_does_not_count_against_the_request()
    {
        var limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 10 });
        using var held = await limiter.AcquireAsync(1);
        var chain = new RateLimitingHandler(limiter)
        {
            InnerHandler = new RequestTimeoutHandler(TimeSpan.FromSeconds(30), _time) { InnerHandler = new Ok() },
        };
        using var client = new HttpClient(chain) { Timeout = Timeout.InfiniteTimeSpan };

        var queued = client.GetAsync("http://lan.test/a");
        _time.Advance(TimeSpan.FromMinutes(5));
        held.Dispose();

        using var answered = await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
    }

    [Fact]
    public async Task An_inner_timeout_passes_through_an_outer_one_untouched()
    {
        var hangs = new Hangs();
        var inner = new RequestTimeoutHandler(TimeSpan.FromSeconds(30), _time) { InnerHandler = hangs };
        using var client = new HttpClient(new RequestTimeoutHandler(TimeSpan.FromMinutes(10), _time) { InnerHandler = inner })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        var request = client.GetAsync("http://lan.test/a");
        await hangs.Entered;
        _time.Advance(TimeSpan.FromSeconds(30));

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => request);

        Assert.DoesNotContain("600", ex.Message);
    }

    [Fact]
    public async Task A_body_that_stalls_after_the_headers_times_out_and_is_disposed()
    {
        var body = new StalledBody();
        using var client = new HttpClient(new RequestTimeoutHandler(TimeSpan.FromSeconds(30), _time, bufferBody: true)
        {
            InnerHandler = new Answers(HttpStatusCode.OK, body),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        var request = client.GetAsync("http://lan.test/a");
        await body.Reading.WaitAsync(TimeSpan.FromSeconds(5));
        _time.Advance(TimeSpan.FromSeconds(30));

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => request);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task A_redirect_is_not_buffered()
    {
        var body = new StalledBody();
        using var client = new HttpClient(new RequestTimeoutHandler(TimeSpan.FromSeconds(30), _time, bufferBody: true)
        {
            InnerHandler = new Answers(HttpStatusCode.Found, body),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        using var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "http://lan.test/a"), HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.False(body.Reading.IsCompleted);
    }

    [Fact]
    public async Task A_source_request_queued_longer_than_its_budget_still_succeeds()
    {
        using var limiter = new LazyTokenBucket(1, TimeSpan.FromMinutes(5), 1, _time);
        using var client = SourceClient(limiter, new Counts());
        using var first = await client.GetAsync("http://lan.test/a");

        var queued = client.GetAsync("http://lan.test/b");
        await QueuedOnAsync(limiter).WaitAsync(TimeSpan.FromSeconds(5));
        _time.Advance(TimeSpan.FromMinutes(5));

        using var answered = await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ok", await answered.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_source_request_that_hangs_after_its_permit_times_out()
    {
        using var limiter = new LazyTokenBucket(1, TimeSpan.FromMinutes(5), 1, _time);
        var hangs = new Hangs();
        using var client = SourceClient(limiter, hangs);

        var request = client.GetAsync("http://lan.test/a");
        await hangs.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        _time.Advance(TimeSpan.FromSeconds(30));

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => request);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Contains("30 seconds", ex.Message);
    }

    [Fact]
    public async Task A_source_request_cancelled_while_queued_never_reaches_the_site()
    {
        using var limiter = new LazyTokenBucket(1, TimeSpan.FromMinutes(5), 1, _time);
        var transport = new Counts();
        using var client = SourceClient(limiter, transport);
        using var first = await client.GetAsync("http://lan.test/a");
        using var cts = new CancellationTokenSource();

        var queued = client.GetAsync("http://lan.test/b", cts.Token);
        await QueuedOnAsync(limiter).WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Null(ex.InnerException as TimeoutException);
        Assert.Equal(1, transport.Calls);
    }
}
