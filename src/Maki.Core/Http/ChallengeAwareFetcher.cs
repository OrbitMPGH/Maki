using System.Collections.Concurrent;
using System.Net;
using Maki.Core.Configuration;
using Maki.Core.Http.Proxy;
using Microsoft.Extensions.Logging;

namespace Maki.Core.Http;

/// <summary>
/// A host answered with an anti-bot challenge and no FlareSolverr URL is configured to solve it.
/// The message is English for logs and stored source errors; callers that word it for a reader use
/// the type and <see cref="Host"/>.
/// </summary>
public sealed class ChallengeNotSolvedException(string host, string message) : InvalidOperationException(message)
{
    public string Host { get; } = host;
}

/// <summary>
/// HTML fetcher for anti-bot-protected sites. Tries a direct request with any
/// cached clearance cookies first; when a challenge is detected it solves it via
/// FlareSolverr, caches the cookies + user agent per host, and retries.
/// <para>
/// Clearance is bound to the egress IP, so sessions are kept per host and <see cref="ProxyRoute"/>:
/// a cookie FlareSolverr earned through a source's proxy is only ever sent through that proxy, and
/// changing the proxy starts a fresh solve. Sources fetch through <see cref="For"/>, which resolves
/// their route once per fetch and carries it to the direct request and to FlareSolverr alike.
/// </para>
/// </summary>
public class ChallengeAwareFetcher(
    IHttpClientFactory httpClientFactory,
    FlareSolverrClient flareSolverr,
    IAppSettings settings,
    ILogger<ChallengeAwareFetcher> logger,
    ISourceProxyResolver? proxies = null) : IHtmlFetcher
{
    public const string HttpClientName = "challenge-fetcher";

    private record HostSession(string CookieHeader, string UserAgent);

    private readonly ConcurrentDictionary<SessionKey, HostSession> _sessions = new();
    private readonly ConcurrentDictionary<SessionKey, SemaphoreSlim> _solveGates = new();
    private readonly ISourceProxyResolver _proxies = proxies ?? NoSourceProxies.Instance;

    private readonly record struct SessionKey(string Host, string Route)
    {
        public static SessionKey Of(string host, ProxyRoute? route) => new(host.ToLowerInvariant(), (route ?? ProxyRoute.Direct).Fingerprint);
    }

    /// <summary>A fetcher whose every fetch takes <paramref name="sourceName"/>'s route, resolved at the start of that fetch.</summary>
    public IHtmlFetcher For(string sourceName) => new SourceBoundHtmlFetcher(this, _proxies, sourceName);

    /// <summary>The route <paramref name="sourceName"/> takes right now, for callers that hold it across several calls (a browser context).</summary>
    public Task<ProxyRoute> RouteForAsync(string sourceName, CancellationToken ct = default) => _proxies.ResolveAsync(sourceName, ct);

    /// <summary>The named client direct requests go out on. A subclass with stricter rules swaps it.</summary>
    protected virtual string ClientName => HttpClientName;

    /// <summary>
    /// Runs before a URL is handed to FlareSolverr, which fetches from its own network where this
    /// process's connect-time guards cannot follow. Throw to refuse.
    /// </summary>
    protected virtual Task BeforeFlareSolverrAsync(Uri url, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Checks where FlareSolverr's browser ended up, which redirects may have moved; throws to refuse the page.</summary>
    protected virtual Task AfterFlareSolverrAsync(Uri requested, Uri? landed, CancellationToken ct) => Task.CompletedTask;

    public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) =>
        FetchAsync(new HtmlFetchRequest(url), ct);

    public async Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) =>
        (await FetchDetailedAsync(request, ct)).Html;

    /// <summary>As <see cref="FetchAsync"/>, also saying whether FlareSolverr had to fetch it.</summary>
    public async Task<HtmlFetchResult> FetchDetailedAsync(HtmlFetchRequest request, CancellationToken ct = default)
    {
        var url = request.Url;
        var host = new Uri(url).Host;
        var route = request.Route ?? ProxyRoute.Direct;
        var key = SessionKey.Of(host, route);

        _sessions.TryGetValue(key, out var session);
        if (await TryDirectAsync(request, route, session, ct) is { } direct)
        {
            return new HtmlFetchResult(direct, false);
        }

        if (session != null)
        {
            _sessions.TryRemove(KeyValuePair.Create(key, session));
        }

        var gate = _solveGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Another caller may have solved this host while this one queued; reuse its clearance
            // instead of starting a second solve.
            if (_sessions.TryGetValue(key, out var solved) && !ReferenceEquals(solved, session))
            {
                if (await TryDirectAsync(request, route, solved, ct) is { } retried)
                {
                    return new HtmlFetchResult(retried, false);
                }

                _sessions.TryRemove(KeyValuePair.Create(key, solved));
            }

            var flareUrl = await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
            if (string.IsNullOrWhiteSpace(flareUrl))
            {
                throw new ChallengeNotSolvedException(
                    host, $"{host} requires solving an anti-bot challenge; configure a FlareSolverr URL in Settings");
            }

            await BeforeFlareSolverrAsync(new Uri(url), ct);
            logger.LogInformation("Solving challenge for {Host} via FlareSolverr{Via}", host, ViaText(route));
            var solution = await flareSolverr.SolveAsync(flareUrl, url, request.FormBody, request.Cookies, route, ct);
            await AfterFlareSolverrAsync(new Uri(url), Uri.TryCreate(solution.Url, UriKind.Absolute, out var landed) ? landed : null, ct);
            // FlareSolverr says "ok" for whatever the origin served, so a ban or 404 page would
            // otherwise reach the parser as content.
            RefuseUnsolved(host, solution);
            if (solution.Status is not (403 or 503))
            {
                StoreSession(key, solution);
            }

            if (solution.Status >= 400)
            {
                throw new HttpRequestException(
                    $"{host} answered HTTP {solution.Status} through FlareSolverr", null, (HttpStatusCode)solution.Status);
            }

            return new HtmlFetchResult(solution.Html, true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Solved clearance cookies + user agent for a host, for handing to a real browser.</summary>
    public record BrowserSession(IReadOnlyDictionary<string, string> Cookies, string UserAgent);

    /// <summary>
    /// Ensures an anti-bot challenge is solved for the host and returns the clearance cookies + UA,
    /// so a headless browser (MangaFire's vrf signer needs one) can start already past Cloudflare
    /// instead of solving it again. Reuses a cached session when present. <paramref name="route"/>
    /// is the one the browser will use, so the clearance is earned from the same egress.
    /// </summary>
    public async Task<BrowserSession> GetBrowserSessionAsync(string url, ProxyRoute route, CancellationToken ct = default)
    {
        var host = new Uri(url).Host;
        var key = SessionKey.Of(host, route);
        if (_sessions.TryGetValue(key, out var cached))
        {
            return new BrowserSession(ParseCookieHeader(cached.CookieHeader), cached.UserAgent);
        }

        var gate = _solveGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetValue(key, out cached))
            {
                return new BrowserSession(ParseCookieHeader(cached.CookieHeader), cached.UserAgent);
            }

            var flareUrl = await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
            if (string.IsNullOrWhiteSpace(flareUrl))
            {
                throw new ChallengeNotSolvedException(
                    host, $"{host} requires a browser session; configure a FlareSolverr URL in Settings");
            }

            await BeforeFlareSolverrAsync(new Uri(url), ct);
            logger.LogInformation("Solving challenge for {Host} via FlareSolverr (browser session){Via}", host, ViaText(route));
            var solution = await flareSolverr.GetAsync(flareUrl, url, route, ct);
            RefuseUnsolved(host, solution);
            if (solution.Status is not (403 or 503))
            {
                StoreSession(key, solution);
            }

            return new BrowserSession(solution.Cookies, solution.UserAgent);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Drops a cached session so the next call re-solves (e.g. after a browser 403).</summary>
    public void InvalidateSession(string host, ProxyRoute route) => _sessions.TryRemove(SessionKey.Of(host, route), out _);

    private static string ViaText(ProxyRoute route) => route.IsDirect ? "" : $" through proxy {route.Fingerprint}";

    /// <summary>A solve that comes back with the challenge still on the page earned nothing worth keeping.</summary>
    private static void RefuseUnsolved(string host, FlareSolverrClient.FlareSolution solution)
    {
        // Narrower than LooksLikeChallenge: a short page of a series called "Just a Moment" is content.
        if (LooksLikeChallenge(solution.Html) &&
            (solution.Html.Contains("cf-chl", StringComparison.OrdinalIgnoreCase) ||
             solution.Html.Contains("cf_chl_", StringComparison.OrdinalIgnoreCase) ||
             solution.Html.Contains("<title>Just a moment...<", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ChallengeNotSolvedException(host, $"FlareSolverr could not get past the anti-bot check of {host}");
        }
    }

    /// <summary>
    /// Keeps the new clearance and drops the host's sessions for any other route: once a source has
    /// moved proxy the old cookie is useless, and nothing else would ever remove it.
    /// </summary>
    private void StoreSession(SessionKey key, FlareSolverrClient.FlareSolution solution)
    {
        if (solution.Cookies.Count > 0 && !string.IsNullOrEmpty(solution.UserAgent))
        {
            var cookieHeader = string.Join("; ", solution.Cookies.Select(c => $"{c.Key}={c.Value}"));
            _sessions[key] = new HostSession(cookieHeader, solution.UserAgent);
            foreach (var stale in _sessions.Keys.Where(k => k.Host == key.Host && k.Route != key.Route))
            {
                _sessions.TryRemove(stale, out _);
            }
        }
    }

    private static IReadOnlyDictionary<string, string> ParseCookieHeader(string header)
    {
        var cookies = new Dictionary<string, string>();
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                cookies[part[..eq]] = part[(eq + 1)..];
            }
        }

        return cookies;
    }

    /// <summary>
    /// Headers page downloads must send to reuse the solved session (Cookie + UA). The request that
    /// sends them must carry the same <paramref name="route"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> SessionHeadersFor(string host, string referer, ProxyRoute route)
    {
        var headers = new Dictionary<string, string> { ["Referer"] = referer };
        if (_sessions.TryGetValue(SessionKey.Of(host, route), out var session))
        {
            headers["Cookie"] = session.CookieHeader;
            headers["User-Agent"] = session.UserAgent;
        }

        return headers;
    }

    /// <summary>
    /// The body, or null when the response is a challenge worth handing to FlareSolverr. Any other
    /// failure (404, 500, DNS, TLS) is thrown: FlareSolverr cannot fix it, and treating it as a
    /// challenge would throw away a good clearance for every other caller on the host.
    /// </summary>
    private async Task<string?> TryDirectAsync(HtmlFetchRequest fetch, ProxyRoute route, HostSession? session, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(ClientName);
        using var request = new HttpRequestMessage(
            fetch.FormBody is null ? HttpMethod.Get : HttpMethod.Post, fetch.Url);
        route.ApplyTo(request);
        if (fetch.FormBody is not null)
        {
            request.Content = new StringContent(fetch.FormBody, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
        }

        var cookieHeader = MergeCookies(session?.CookieHeader, fetch.Cookies);
        if (cookieHeader is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        foreach (var (name, value) in fetch.Headers ?? new Dictionary<string, string>())
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (session != null)
        {
            ProxyRoute.SendOnlyOwnCookies(request);
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", session.UserAgent);
        }

        using var response = await client.SendAsync(request, ct);
        if ((int)response.StatusCode is 403 or 503 || IsMitigated(response))
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(ct);
        return LooksLikeChallenge(html) ? null : html;
    }

    private static bool IsMitigated(HttpResponseMessage response) =>
        response.Headers.TryGetValues("cf-mitigated", out var values)
        && values.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));

    /// <summary>Solved clearance cookies first, the request's own on top; the request wins a name clash.</summary>
    private static string? MergeCookies(string? sessionHeader, IReadOnlyDictionary<string, string>? extra)
    {
        if (extra is not { Count: > 0 })
        {
            return sessionHeader;
        }

        var merged = sessionHeader is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(ParseCookieHeader(sessionHeader));
        foreach (var (name, value) in extra)
        {
            merged[name] = value;
        }

        return string.Join("; ", merged.Select(c => $"{c.Key}={c.Value}"));
    }

    // No "challenge-platform": Cloudflare's JS detections inject /cdn-cgi/challenge-platform/ into
    // healthy pages too.
    public static bool LooksLikeChallenge(string html)
    {
        if (html.Length > 20_000)
        {
            return false; // real pages are big; challenge shells are tiny
        }

        return html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-challenge", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-chl", StringComparison.OrdinalIgnoreCase)
            || html.Contains("__cf_chl_", StringComparison.OrdinalIgnoreCase)
            || html.Contains("document.write(\"<scr\"+\"ipt>", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// <see cref="ChallengeAwareFetcher"/> bound to one source: each fetch resolves that source's
/// <see cref="ProxyRoute"/> once and carries it through the direct request, the FlareSolverr solve
/// and the retry that uses the clearance.
/// </summary>
internal sealed class SourceBoundHtmlFetcher(ChallengeAwareFetcher inner, ISourceProxyResolver proxies, string sourceName) : IHtmlFetcher
{
    public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) => FetchAsync(new HtmlFetchRequest(url), ct);

    public async Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) =>
        await inner.FetchAsync(request.Route is null ? request with { Route = await proxies.ResolveAsync(sourceName, ct) } : request, ct);

    public IHtmlFetcher For(string otherSource) => inner.For(otherSource);
}
