using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Maki.Api.Http;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Sources.Madokami;
using Maki.Sources.MangaTube;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

/// <summary>What a source's HTTP client does around it, with the site replaced by a handler.</summary>
public class SourceClientRegistrationTests
{
    private sealed class Site(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Unavailable(string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(body) };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3600));
        return response;
    }

    private static MangaTubeSource MangaTubeBehind(Site site)
    {
        var services = new ServiceCollection();
        services.AddBrowserClient(MangaTubeSource.HttpClientName, "https://manga-tube.me/")
            .ConfigurePrimaryHttpMessageHandler(() => site)
            .RateLimited(RateLimitingHandler.TokenBucket(100, TimeSpan.FromSeconds(1)), TimeSpan.FromSeconds(30), treat503AsRateLimit: false);
        return new MangaTubeSource(services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>());
    }

    [Fact]
    public async Task MangaTubes_challenge_is_solved_though_it_comes_as_a_503()
    {
        var source = MangaTubeBehind(new Site(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var nonce = request.Headers.GetValues("x-challange-nonce").Single();
                Assert.Equal(0, SHA256.HashData(Encoding.UTF8.GetBytes($"token:{nonce}"))[0]);
                var solved = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"responseCode":0}""") };
                solved.Headers.Add("Set-Cookie", "__mtbpass=1:a; path=/");
                return solved;
            }

            return request.Headers.Contains("Cookie")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"slug":"one_piece","title":"One Piece"}]}""") }
                : Unavailable("""<script>window.__challange = {"tk":"token","d":8};</script>""");
        }));

        Assert.Equal("one_piece", Assert.Single(await source.SearchAsync("one piece")).SourceSeriesId);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_MangaTube_answer_that_is_no_challenge_is_still_a_rate_limit(HttpStatusCode status)
    {
        var source = MangaTubeBehind(new Site(_ =>
        {
            var response = Unavailable("busy");
            response.StatusCode = status;
            return response;
        }));

        var limit = await Assert.ThrowsAsync<RateLimitException>(() => source.SearchAsync("one piece"));

        Assert.Equal(TimeSpan.FromHours(1), limit.RetryAfter);
    }

    [Fact]
    public async Task Madokamis_clients_share_three_open_requests_and_archives_leave_one_for_pages()
    {
        var site = new Site(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("body") });
        var services = new ServiceCollection();
        services.AddSingleton<ISourceProxyResolver>(NoSourceProxies.Instance);
        services.AddMadokamiClients();
        foreach (var name in new[] { MadokamiSource.HttpClientName, MadokamiSource.ArchiveHttpClientName, MadokamiSource.ReaderHttpClientName })
        {
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => site);
        }

        await using var provider = services.BuildServiceProvider();
        var clients = provider.GetRequiredService<IHttpClientFactory>();
        Task<HttpResponseMessage> Open(string name) =>
            clients.CreateClient(name).GetAsync("Manga", HttpCompletionOption.ResponseHeadersRead);

        var archive = await Open(MadokamiSource.ArchiveHttpClientName);
        using var otherArchive = await Open(MadokamiSource.ArchiveHttpClientName);
        var thirdArchive = Open(MadokamiSource.ArchiveHttpClientName);
        // Not read to the end, so it stays open beside the two archives.
        var page = await Open(MadokamiSource.HttpClientName).WaitAsync(TimeSpan.FromSeconds(30));
        var image = Open(MadokamiSource.ReaderHttpClientName);
        // Longer than the rate limit makes a request wait.
        await Task.Delay(TimeSpan.FromSeconds(2.5));

        Assert.Equal(3, site.Asked);
        Assert.False(thirdArchive.IsCompleted);
        Assert.False(image.IsCompleted);

        page.Dispose();
        (await image.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
        archive.Dispose();
        (await thirdArchive.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
    }
}
