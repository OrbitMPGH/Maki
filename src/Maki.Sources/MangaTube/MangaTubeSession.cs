using Maki.Core;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Sources.Common;

namespace Maki.Sources.MangaTube;

/// <summary>The parsed body of a Manga-Tube response, kept as a string so both the challenge
/// detector and the JSON caller can read it without consuming the content stream twice.</summary>
internal readonly record struct MangaTubeResponse(
    HttpStatusCode Status, string? ContentType, string Body, TimeSpan? RetryAfter = null)
{
    public JsonElement AsJson()
    {
        return JsonRead.Parse(Body);
    }

    /// <summary>
    /// Throws for anything but a 2xx. A 503 is a rate limit here: the client leaves it to this class,
    /// because the challenge page comes with one too.
    /// </summary>
    public void EnsureSuccess(string path)
    {
        if (Status == HttpStatusCode.ServiceUnavailable)
        {
            throw new RateLimitException($"Rate limited by manga-tube.me (HTTP 503) for {path}", RetryAfter);
        }

        if ((int)Status is < 200 or > 299)
        {
            throw new HttpRequestException(
                $"Manga-Tube returned {(int)Status} ({Status}) for {path}.", null, Status);
        }
    }
}

internal readonly record struct MangaTubeChallenge(string Token, int ZeroBits);

/// <summary>
/// Every request to manga-tube.me, API included, first answers with a home-grown proof-of-work
/// challenge (503 text/html, "Verifying the connection. Please wait...") unless it carries a
/// valid <c>__mtbpass</c> cookie. This holds that cookie behind a lock and re-solves once when a
/// request comes back challenged, rather than relying on the DI-owned HttpClient's own state:
/// IHttpClientFactory rotates primary handlers every couple of minutes, which would silently drop
/// a CookieContainer-held pass and force a re-solve on an unpredictable cadence.
/// <para>
/// Each <see cref="SendAsync"/> resolves the source's proxy route once and sends every request of
/// that call (the challenge fetch, the solve and the retry) on it, and a pass is kept only for the
/// route that earned it, since the site may bind it to the address it was solved from.
/// </para>
/// </summary>
internal sealed partial class MangaTubeSession(
    IHttpClientFactory httpClientFactory, string httpClientName, string sourceName, ISourceProxyResolver? proxies = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Written under _gate, but read by every request without taking it.
    private volatile Pass? _pass;

    /// <summary>Epoch-ms expiry read off the current pass, for the live-harness report.</summary>
    public DateTimeOffset? PassExpiresAt { get; private set; }

    /// <summary>Whether this session has solved the challenge at least once, for the live-harness report.</summary>
    public bool ChallengeSolved { get; private set; }

    private HttpClient Client => httpClientFactory.CreateClient(httpClientName);

    public async Task<MangaTubeResponse> SendAsync(
        HttpMethod method, string path, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var route = proxies is null ? ProxyRoute.Direct : await proxies.ResolveAsync(sourceName, ct);
        var sentCookie = CookieFor(route);
        var response = await SendOnceAsync(method, path, headers, sentCookie, route, ct);
        if (!IsChallenge(response))
        {
            return response;
        }

        await SolveChallengeAsync(sentCookie, route, ct);
        response = await SendOnceAsync(method, path, headers, CookieFor(route), route, ct);
        if (IsChallenge(response))
        {
            throw new InvalidOperationException($"Manga-Tube challenge solve failed twice in a row for {path}.");
        }

        return response;
    }

    private string? CookieFor(ProxyRoute route) => _pass is { } pass && pass.Route.Equals(route) ? pass.Cookie : null;

    private async Task<MangaTubeResponse> SendOnceAsync(
        HttpMethod method, string path, IReadOnlyDictionary<string, string>? headers, string? cookie, ProxyRoute route, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        route.ApplyTo(request);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        using var response = await Client.SendAsync(request, ct);
        return await ReadAsync(response, ct);
    }

    private static async Task<MangaTubeResponse> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        var retryAfter = response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return new MangaTubeResponse(response.StatusCode, response.Content.Headers.ContentType?.MediaType, body, retryAfter);
    }

    // Matches both marker spellings the site (and the Keiyoushi interceptor it was reverse
    // engineered from) has shipped: "window.__challange = {...}" and "_challange = {...}".
    // The latter is a substring of the former, so one pattern covers both.
    private static bool IsChallenge(MangaTubeResponse response) =>
        response.Body.Contains("_challange", StringComparison.Ordinal);

    /// <param name="rejectedCookie">The cookie the challenged request carried, null if it had none.
    /// The server can revoke a pass before its stated expiry, so only a different cookie counts as fresh.</param>
    private async Task SolveChallengeAsync(string? rejectedCookie, ProxyRoute route, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have solved it on this route while this one waited for the gate.
            var current = CookieFor(route);
            if (current is not null && !string.Equals(current, rejectedCookie, StringComparison.Ordinal))
            {
                return;
            }

            var shell = await SendOnceAsync(HttpMethod.Get, "/", null, null, route, ct);
            if (!IsChallenge(shell))
            {
                shell.EnsureSuccess("/");
            }

            var challenge = ParseChallenge(shell.Body);
            var nonce = await ProofOfWork.SolveAsync($"{challenge.Token}:", challenge.ZeroBits, ct);

            using var solveRequest = new HttpRequestMessage(HttpMethod.Post, "/");
            route.ApplyTo(solveRequest);
            var content = new StringContent(string.Empty);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
            solveRequest.Content = content;
            solveRequest.Headers.TryAddWithoutValidation("x-challange-token", challenge.Token);
            solveRequest.Headers.TryAddWithoutValidation("x-challange-nonce", nonce.ToString(CultureInfo.InvariantCulture));

            using var solveResponse = await Client.SendAsync(solveRequest, ct);
            var mtbpass = solveResponse.Headers.TryGetValues("Set-Cookie", out var setCookieValues)
                ? setCookieValues.FirstOrDefault(v => v.Contains("__mtbpass=", StringComparison.Ordinal))
                : null;
            if (mtbpass is null)
            {
                var refusal = await ReadAsync(solveResponse, ct);
                if (!IsChallenge(refusal))
                {
                    refusal.EnsureSuccess("/");
                }

                throw new InvalidOperationException("Manga-Tube challenge solve did not return a __mtbpass cookie.");
            }

            var cookie = mtbpass.Split(';')[0].Trim();
            _pass = new Pass(cookie, route);
            PassExpiresAt = ParseExpiry(cookie);
            ChallengeSolved = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record Pass(string Cookie, ProxyRoute Route);

    /// <summary><c>__mtbpass={expiryEpochMs}:{hash}</c>, and only the prefix is ours to read.</summary>
    private static DateTimeOffset? ParseExpiry(string cookie)
    {
        var eq = cookie.IndexOf('=');
        var value = eq >= 0 ? cookie[(eq + 1)..] : cookie;
        var colon = value.IndexOf(':');
        var expiryPart = colon >= 0 ? value[..colon] : value;
        return long.TryParse(expiryPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epochMs)
            ? UnixTime.FromMilliseconds(epochMs)
            : null;
    }

    internal static MangaTubeChallenge ParseChallenge(string html)
    {
        var match = ChallengeObjectPattern().Match(html);
        if (!match.Success)
        {
            throw new InvalidOperationException("Manga-Tube challenge marker not found in response.");
        }

        var root = JsonRead.Parse(match.Groups[1].Value);
        return new MangaTubeChallenge(
            root.StringOrNull("tk") ?? throw new InvalidOperationException("Manga-Tube challenge is missing tk."),
            root.Int32OrNull("d") ?? throw new InvalidOperationException("Manga-Tube challenge is missing d."));
    }

    [GeneratedRegex(@"_challange\s*=\s*(\{[^;]*\})")]
    private static partial Regex ChallengeObjectPattern();
}
