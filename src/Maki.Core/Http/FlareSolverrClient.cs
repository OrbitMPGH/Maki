namespace Maki.Core.Http;

public class FlareSolverrClient(IHttpClientFactory httpClientFactory) {
    public const string HttpClientName = "flaresolverr";

    const int MaxConcurrentSolves = 2;
    readonly SemaphoreSlim _solves = new(MaxConcurrentSolves, MaxConcurrentSolves);
    public record FlareSolution(int Status, string Html, string UserAgent, IReadOnlyDictionary<string, string> Cookies, string? Url = null);
    public Task<FlareSolution> GetAsync(string flareSolverrUrl, string targetUrl, CancellationToken ct = default) =>
        SolveAsync(flareSolverrUrl, targetUrl, postData: null, cookies: null, route: null, ct);
    public Task<FlareSolution> GetAsync(string flareSolverrUrl, string targetUrl, ProxyRoute? route, CancellationToken ct = default) =>
        SolveAsync(flareSolverrUrl, targetUrl, postData: null, cookies: null, route, ct);
    public Task<FlareSolution> SolveAsync(
        string flareSolverrUrl, string targetUrl, string? postData, IReadOnlyDictionary<string, string>? cookies,
        CancellationToken ct = default) =>
        SolveAsync(flareSolverrUrl, targetUrl, postData, cookies, route: null, ct);
    public async Task<FlareSolution> SolveAsync(
        string flareSolverrUrl, string targetUrl, string? postData, IReadOnlyDictionary<string, string>? cookies,
        ProxyRoute? route, CancellationToken ct = default) {
        var client = httpClientFactory.CreateClient(HttpClientName);
        var endpoint = flareSolverrUrl.TrimEnd('/') + "/v1";
        var payload = new Dictionary<string, object> { ["cmd"] = postData is null ? "request.get" : "request.post", ["url"] = targetUrl, ["maxTimeout"] = 60000 };
        if (postData is not null) payload["postData"] = postData;
        if (cookies is { Count: > 0 }) payload["cookies"] = cookies.Select(c => new { name = c.Key, value = c.Value }).ToArray();
        if (route?.Proxy is { } proxy) payload["proxy"] = new { url = proxy.GetLeftPart(UriPartial.Authority) };
        FlareResponse body;
        await _solves.WaitAsync(ct);
        try {
            using var response = await client.PostAsJsonAsync(endpoint, payload, ct);
            if (!response.IsSuccessStatusCode) {

                var failure = await ReadFailureAsync(response, ct);
                ThrowIfProxyFailure(route, failure);
                throw new HttpRequestException(
                    $"FlareSolverr failed: HTTP {(int)response.StatusCode}{(failure is null ? "" : $" ({failure})")}",
                    null, response.StatusCode);
            }
            body = await response.Content.ReadFromJsonAsync<FlareResponse>(ct)
                ?? throw new InvalidOperationException("FlareSolverr returned an empty response");
        } finally { _solves.Release(); }
        if (body.Status != "ok" || body.Solution is null) {
            ThrowIfProxyFailure(route, body.Message);
            throw new InvalidOperationException($"FlareSolverr failed: {body.Message ?? body.Status}");
        }
        return new FlareSolution(
            body.Solution.Status, body.Solution.Response ?? "", body.Solution.UserAgent ?? "",
            CookieMap(body.Solution.Cookies, new Uri(targetUrl).Host), body.Solution.Url);
    }

    static void ThrowIfProxyFailure(ProxyRoute? route, string? message) {
        if (route?.Proxy is not null && SourceProxyException.FromChromiumError(message) is { } failure)
            throw new SourceProxyException(null, failure, null, $"FlareSolverr could not go through the proxy {route.Fingerprint}: {message}");
    }

    static async Task<string?> ReadFailureAsync(HttpResponseMessage response, CancellationToken ct) {
        try {
            var envelope = await response.Content.ReadFromJsonAsync<FlareResponse>(ct);
            var message = envelope?.Message;
            return Blank(message) ? null : message.Length > 300 ? message[..300] : message;
        } catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or HttpRequestException) {
            return null;
        }
    }

    static Dictionary<string, string> CookieMap(List<FlareCookie> cookies, string host) {
        Dictionary<string, string> map = [];
        HashSet<string> hostScoped = [];
        foreach (var cookie in cookies) {
            var matches = DomainMatches(cookie.Domain, host);
            if (matches || !hostScoped.Contains(cookie.Name)) map[cookie.Name] = cookie.Value;
            if (matches) hostScoped.Add(cookie.Name);
        }
        return map;
    }

    static bool DomainMatches(string? domain, string host) {
        if (Empty(domain)) return true;
        var bare = domain.TrimStart('.');
        return host.Equals(bare, OrdinalIgnoreCase)
            || host.EndsWith("." + bare, OrdinalIgnoreCase);
    }

    public async Task<bool> PingAsync(string flareSolverrUrl, CancellationToken ct = default) {
        try {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(flareSolverrUrl.TrimEnd('/') + "/", HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode;
        } catch { return false; }
    }

    class FlareResponse {
        [JsonPropertyName("status")]
        public string? Status { get; set; }
        [JsonPropertyName("message")]
        public string? Message { get; set; }
        [JsonPropertyName("solution")]
        public FlareSolutionDto? Solution { get; set; }
    }

    class FlareSolutionDto {
        [JsonPropertyName("status")]
        public int Status { get; set; }
        [JsonPropertyName("response")]
        public string? Response { get; set; }
        [JsonPropertyName("userAgent")]
        public string? UserAgent { get; set; }
        [JsonPropertyName("url")]
        public string? Url { get; set; }
        [JsonPropertyName("cookies")]
        public List<FlareCookie> Cookies { get; set; } = [];
    }

    class FlareCookie {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";
        [JsonPropertyName("value")]
        public string Value { get; set; } = "";
        [JsonPropertyName("domain")]
        public string? Domain { get; set; }
    }
}
