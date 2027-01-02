using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Maki.Core.Http.Proxy;
using Maki.Sources.Common;

namespace Maki.Sources.BaoziManhua;

/// <summary>
/// cn.baozimh.com answers a request without a clearance cookie with a 403 and a page that computes a
/// proof of work ("gatekeeper"). This solves it, keeps the cookies it earned (an hour) for the host and
/// proxy route they were earned on, and sends the request again once. The cookies are held here and not
/// in the client's handler, which IHttpClientFactory replaces every few minutes.
/// </summary>
internal sealed partial class BaoziGatekeeper(
    IHttpClientFactory httpClientFactory, string httpClientName, string sourceName, string referer, ISourceProxyResolver? proxies = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Pass> _passes = new(StringComparer.OrdinalIgnoreCase);

    private HttpClient Client => httpClientFactory.CreateClient(httpClientName);

    /// <summary>The page, and the address it came from after redirects.</summary>
    public async Task<(string Html, Uri Url)> GetAsync(string url, CancellationToken ct)
    {
        var route = proxies is null ? ProxyRoute.Direct : await proxies.ResolveAsync(sourceName, ct);
        var page = await SendAsync(url, route, ct);
        if (page.Challenged)
        {
            await SolveAsync(page.Url, page.Cookies, route, ct);
            page = await SendAsync(url, route, ct);
            if (page.Challenged)
            {
                throw new InvalidOperationException($"Baozi Manhua still asks for its browser check after it was solved, for {url}");
            }
        }

        return page.Status is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices
            ? (page.Body, page.Url)
            : throw new HttpRequestException($"Baozi Manhua answered {(int)page.Status} for {url}", null, page.Status);
    }

    private string? CookiesFor(string host, ProxyRoute route) =>
        _passes.TryGetValue(host, out var pass) && pass.Route.Equals(route) ? pass.Cookies : null;

    private async Task<Answer> SendAsync(string url, ProxyRoute route, CancellationToken ct)
    {
        var client = Client;
        var uri = new Uri(client.BaseAddress!, url);
        var cookies = CookiesFor(uri.Host, route);
        using var request = Request(HttpMethod.Get, uri, cookies, route);
        request.Headers.Referrer = new Uri(referer);
        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        // A page asks with the challenge itself, anything else with JSON that points at it.
        var challenged = response.StatusCode == HttpStatusCode.Forbidden &&
                         (response.Headers.Contains("x-gatekeeper-challenge") ||
                          body.Contains("\"challenge_required\"", StringComparison.Ordinal));
        return new Answer(response.StatusCode, body, response.RequestMessage?.RequestUri ?? uri, cookies, challenged);
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri uri, string? cookies, ProxyRoute route)
    {
        var request = new HttpRequestMessage(method, uri);
        route.ApplyTo(request);
        ProxyRoute.SendOnlyOwnCookies(request);
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
        if (cookies is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        return request;
    }

    /// <param name="rejected">The cookies the challenged request carried, so only others count as fresh.</param>
    private async Task SolveAsync(Uri challenged, string? rejected, ProxyRoute route, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Another request may have solved it while this one waited.
            if (CookiesFor(challenged.Host, route) is { } current && current != rejected)
            {
                return;
            }

            var client = Client;
            var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
            using var start = Request(HttpMethod.Get, new Uri(challenged, "/__gatekeeper_challenge/start?return=%2F"), null, route);
            using var started = await client.SendAsync(start, ct);
            started.EnsureSuccessStatusCode();
            Collect(started, cookies);
            var page = await started.Content.ReadAsStringAsync(ct);

            var id = Field(ChallengeId().Match(page));
            var bits = int.Parse(Field(DifficultyBits().Match(page)), CultureInfo.InvariantCulture);
            var verifyUrl = new Uri(challenged, Field(VerifyUrl().Match(page)));
            if (verifyUrl.Host != challenged.Host)
            {
                throw new InvalidOperationException("Baozi Manhua's browser check points at another site");
            }

            var nonce = await ProofOfWork.SolveAsync($"gatekeeper-pow-v1:{id}:", bits, ct);

            using var verify = Request(HttpMethod.Post, verifyUrl, Header(cookies), route);
            verify.Headers.TryAddWithoutValidation("Origin", challenged.GetLeftPart(UriPartial.Authority));
            verify.Content = JsonContent.Create(new Dictionary<string, string>
            {
                ["challenge_id"] = id,
                ["ticket"] = Field(Ticket().Match(page)),
                ["nonce"] = nonce.ToString(CultureInfo.InvariantCulture)
            });
            using var verified = await client.SendAsync(verify, ct);
            if (!verified.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Baozi Manhua refused the answer to its browser check ({(int)verified.StatusCode})");
            }

            Collect(verified, cookies);
            _passes[challenged.Host] = new Pass(Header(cookies), route);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Field(Match match) =>
        match.Success ? match.Groups[1].Value : throw new InvalidOperationException("Baozi Manhua changed its browser check");

    private static void Collect(HttpResponseMessage response, Dictionary<string, string> cookies)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var set))
        {
            return;
        }

        foreach (var cookie in set)
        {
            var pair = cookie.Split(';')[0];
            if (pair.IndexOf('=') is var eq and > 0)
            {
                cookies[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
            }
        }
    }

    private static string Header(Dictionary<string, string> cookies) =>
        string.Join("; ", cookies.Select(c => $"{c.Key}={c.Value}"));

    private sealed record Pass(string Cookies, ProxyRoute Route);

    private sealed record Answer(HttpStatusCode Status, string Body, Uri Url, string? Cookies, bool Challenged);

    [GeneratedRegex(@"challengeId:""(\w+)""")]
    private static partial Regex ChallengeId();

    [GeneratedRegex(@"ticket:""([^""]+)""")]
    private static partial Regex Ticket();

    [GeneratedRegex(@"verifyUrl:""([^""]+)""")]
    private static partial Regex VerifyUrl();

    [GeneratedRegex(@"difficultyBits:(\d{1,3})")]
    private static partial Regex DifficultyBits();
}
