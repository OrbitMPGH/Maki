namespace Maki.Core.Http;

public sealed class ChallengeNotSolvedException(string host, string message) : InvalidOperationException(message) {
    public string Host { get; } = host;
}

public class ChallengeAwareFetcher(
    IHttpClientFactory httpClientFactory, FlareSolverrClient flareSolverr, IAppSettings settings,
    ILogger<ChallengeAwareFetcher> logger, ISourceProxyResolver? proxies = null) : IHtmlFetcher {
    public const string HttpClientName = "challenge-fetcher";
    private record HostSession(string CookieHeader, string UserAgent);
    private readonly ConcurrentDictionary<SessionKey, HostSession> _sessions = new();
    private readonly ConcurrentDictionary<SessionKey, SemaphoreSlim> _solveGates = new();
    private readonly ISourceProxyResolver _proxies = proxies ?? NoSourceProxies.Instance;
    private readonly record struct SessionKey(string Host, string Route) {
        public static SessionKey Of(string host, ProxyRoute? route) => new(host.ToLowerInvariant(), (route ?? ProxyRoute.Direct).Fingerprint);
    }

    public IHtmlFetcher For(string sourceName) => new SourceBoundHtmlFetcher(this, _proxies, sourceName);
    public Task<ProxyRoute> RouteForAsync(string sourceName, CancellationToken ct = default) => _proxies.ResolveAsync(sourceName, ct);
    protected virtual string ClientName => HttpClientName;
    protected virtual Task BeforeFlareSolverrAsync(Uri url, CancellationToken ct) => Task.CompletedTask;
    protected virtual Task AfterFlareSolverrAsync(Uri requested, Uri? landed, CancellationToken ct) => Task.CompletedTask;
    public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) => FetchAsync(new HtmlFetchRequest(url), ct);
    public async Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) =>
        (await FetchDetailedAsync(request, ct)).Html;
    public async Task<HtmlFetchResult> FetchDetailedAsync(HtmlFetchRequest request, CancellationToken ct = default) {
        var url = request.Url;
        var host = new Uri(url).Host;
        var route = request.Route ?? ProxyRoute.Direct;
        var key = SessionKey.Of(host, route);
        _sessions.TryGetValue(key, out var session);
        if (await TryDirectAsync(request, route, session, ct) is { } direct) return new HtmlFetchResult(direct, false);
        if (session != null) _sessions.TryRemove(KeyValuePair.Create(key, session));
        var gate = _solveGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try {
            // Another caller may have solved this host while this one queued; reuse its clearance
            // instead of starting a second solve.
            if (_sessions.TryGetValue(key, out var solved) && !ReferenceEquals(solved, session)) {
                if (await TryDirectAsync(request, route, solved, ct) is { } retried) return new HtmlFetchResult(retried, false);
                _sessions.TryRemove(KeyValuePair.Create(key, solved));
            }
            var flareUrl = await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
            if (string.IsNullOrWhiteSpace(flareUrl))
                throw new ChallengeNotSolvedException(host, $"{host} requires solving an anti-bot challenge; configure a FlareSolverr URL in Settings");
            await BeforeFlareSolverrAsync(new Uri(url), ct);
            logger.LogInformation("Solving challenge for {Host} via FlareSolverr{Via}", host, ViaText(route));
            var solution = await flareSolverr.SolveAsync(flareUrl, url, request.FormBody, request.Cookies, route, ct);
            await AfterFlareSolverrAsync(new Uri(url), Uri.TryCreate(solution.Url, UriKind.Absolute, out var landed) ? landed : null, ct);
            StoreSession(key, solution);
            // FlareSolverr says "ok" for whatever the origin served, so a ban or 404 page would
            // otherwise reach the parser as content.
            if (solution.Status >= 400)
                throw new HttpRequestException($"{host} answered HTTP {solution.Status} through FlareSolverr", null, (HttpStatusCode)solution.Status);
            return new HtmlFetchResult(solution.Html, true);
        } finally { gate.Release(); }
    }

    public record BrowserSession(IReadOnlyDictionary<string, string> Cookies, string UserAgent);
    public async Task<BrowserSession> GetBrowserSessionAsync(string url, ProxyRoute route, CancellationToken ct = default) {
        var host = new Uri(url).Host;
        var key = SessionKey.Of(host, route);
        if (_sessions.TryGetValue(key, out var cached))
            return new BrowserSession(ParseCookieHeader(cached.CookieHeader), cached.UserAgent);
        var gate = _solveGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try {
            if (_sessions.TryGetValue(key, out cached))
                return new BrowserSession(ParseCookieHeader(cached.CookieHeader), cached.UserAgent);
            var flareUrl = await settings.GetAsync(SettingKeys.FlareSolverrUrl, ct);
            if (string.IsNullOrWhiteSpace(flareUrl))
                throw new ChallengeNotSolvedException(host, $"{host} requires a browser session; configure a FlareSolverr URL in Settings");
            await BeforeFlareSolverrAsync(new Uri(url), ct);
            logger.LogInformation("Solving challenge for {Host} via FlareSolverr (browser session){Via}", host, ViaText(route));
            var solution = await flareSolverr.GetAsync(flareUrl, url, route, ct);
            StoreSession(key, solution);
            return new BrowserSession(solution.Cookies, solution.UserAgent);
        } finally { gate.Release(); }
    }

    public void InvalidateSession(string host, ProxyRoute route) => _sessions.TryRemove(SessionKey.Of(host, route), out _);
    private static string ViaText(ProxyRoute route) => route.IsDirect ? "" : $" through proxy {route.Fingerprint}";
    private void StoreSession(SessionKey key, FlareSolverrClient.FlareSolution solution) {
        if (solution.Cookies.Count > 0 && !string.IsNullOrEmpty(solution.UserAgent)) {
            var cookieHeader = string.Join("; ", solution.Cookies.Select(c => $"{c.Key}={c.Value}"));
            _sessions[key] = new HostSession(cookieHeader, solution.UserAgent);
            foreach (var stale in _sessions.Keys.Where(k => k.Host == key.Host && k.Route != key.Route))
                _sessions.TryRemove(stale, out _);
        }
    }

    private static IReadOnlyDictionary<string, string> ParseCookieHeader(string header) {
        var cookies = new Dictionary<string, string>();
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            var eq = part.IndexOf('=');
            if (eq > 0) cookies[part[..eq]] = part[(eq + 1)..];
        }
        return cookies;
    }

    public IReadOnlyDictionary<string, string> SessionHeadersFor(string host, string referer, ProxyRoute route) {
        var headers = new Dictionary<string, string> { ["Referer"] = referer };
        if (_sessions.TryGetValue(SessionKey.Of(host, route), out var session)) {
            headers["Cookie"] = session.CookieHeader;
            headers["User-Agent"] = session.UserAgent;
        }
        return headers;
    }

    private async Task<string?> TryDirectAsync(HtmlFetchRequest fetch, ProxyRoute route, HostSession? session, CancellationToken ct) {
        var client = httpClientFactory.CreateClient(ClientName);
        using var request = new HttpRequestMessage(fetch.FormBody is null ? HttpMethod.Get : HttpMethod.Post, fetch.Url);
        route.ApplyTo(request);
        if (fetch.FormBody is not null)
            request.Content = new StringContent(fetch.FormBody, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
        var cookieHeader = MergeCookies(session?.CookieHeader, fetch.Cookies);
        if (cookieHeader is not null) request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        foreach (var (name, value) in fetch.Headers ?? new Dictionary<string, string>()) {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
        if (session != null) {
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", session.UserAgent);
        }
        using var response = await client.SendAsync(request, ct);
        if ((int)response.StatusCode is 403 or 503 || IsMitigated(response)) return null;
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(ct);
        return LooksLikeChallenge(html) ? null : html;
    }

    private static bool IsMitigated(HttpResponseMessage response) =>
        response.Headers.TryGetValues("cf-mitigated", out var values)
        && values.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));
    private static string? MergeCookies(string? sessionHeader, IReadOnlyDictionary<string, string>? extra) {
        if (extra is not { Count: > 0 }) return sessionHeader;
        var merged = sessionHeader is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(ParseCookieHeader(sessionHeader));
        foreach (var (name, value) in extra)
            merged[name] = value;
        return string.Join("; ", merged.Select(c => $"{c.Key}={c.Value}"));
    }

    // No "challenge-platform": Cloudflare's JS detections inject /cdn-cgi/challenge-platform/ into
    // healthy pages too.
    public static bool LooksLikeChallenge(string html) {
        if (html.Length > 20_000) return false; // real pages are big; challenge shells are tiny
        return html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-challenge", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-chl", StringComparison.OrdinalIgnoreCase)
            || html.Contains("__cf_chl_", StringComparison.OrdinalIgnoreCase)
            || html.Contains("document.write(\"<scr\"+\"ipt>", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class SourceBoundHtmlFetcher(ChallengeAwareFetcher inner, ISourceProxyResolver proxies, string sourceName) : IHtmlFetcher {
    public Task<string> GetHtmlAsync(string url, CancellationToken ct = default) => FetchAsync(new HtmlFetchRequest(url), ct);
    public async Task<string> FetchAsync(HtmlFetchRequest request, CancellationToken ct = default) =>
        await inner.FetchAsync(request.Route is null ? request with { Route = await proxies.ResolveAsync(sourceName, ct) } : request, ct);
    public IHtmlFetcher For(string otherSource) => inner.For(otherSource);
}
