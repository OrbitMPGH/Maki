using System.Net;
using Maki.Sources.Madokami;

namespace Maki.Sources.Tests;

public class OpenRequestLimitHandlerTests
{
    /// <summary>Answers with a body that ends only when the test says so.</summary>
    private sealed class Site : HttpMessageHandler
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);
        public Exception? Fails { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _asked);
            return Fails is { } failure
                ? Task.FromException<HttpResponseMessage>(failure)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("archive") });
        }
    }

    private readonly Site _site = new();
    private readonly SemaphoreSlim _slots = new(1);

    private HttpClient Client() => new(new OpenRequestLimitHandler(_slots) { InnerHandler = _site });

    private static Task<HttpResponseMessage> Open(HttpClient client, CancellationToken ct = default) =>
        client.GetAsync("https://manga.madokami.al/a.cbz", HttpCompletionOption.ResponseHeadersRead, ct);

    [Fact]
    public async Task A_streamed_response_keeps_its_slot_until_it_is_disposed_and_gives_it_back_once()
    {
        var response = await Open(Client());
        // A second client on the same slots, as Madokami's archives and pages are.
        var waiting = Open(Client());

        Assert.Equal(1, _site.Asked);
        Assert.False(waiting.IsCompleted);

        response.Dispose();
        response.Dispose();
        using var second = await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, _slots.CurrentCount);
        Assert.Equal(2, _site.Asked);
    }

    [Fact]
    public async Task A_body_read_to_the_end_gives_the_slot_back_before_it_is_disposed()
    {
        using var response = await Open(Client());
        Assert.Equal(7, response.Content.Headers.ContentLength);

        Assert.Equal("archive", await response.Content.ReadAsStringAsync());

        Assert.Equal(1, _slots.CurrentCount);
        response.Dispose();
        Assert.Equal(1, _slots.CurrentCount);
    }

    [Fact]
    public async Task A_failed_request_gives_its_slot_back()
    {
        _site.Fails = new HttpRequestException("gone");

        await Assert.ThrowsAsync<HttpRequestException>(() => Open(Client()));

        Assert.Equal(1, _slots.CurrentCount);
    }

    [Fact]
    public async Task A_request_cancelled_while_it_waits_takes_no_slot()
    {
        using var cancel = new CancellationTokenSource();
        var response = await Open(Client());
        var waiting = Open(Client(), cancel.Token);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        response.Dispose();

        Assert.Equal(1, _slots.CurrentCount);
        Assert.Equal(1, _site.Asked);
    }
}
