using Maki.Core.Configuration;

namespace Maki.Core.Scrobbling;

internal static class TrackerJson
{
    public static int? GetInt(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetInt32()
            : null;

    public static long? GetLong(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) &&
        p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v)
            ? v
            : null;

    public static double? GetDouble(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetDouble()
            : null;

    public static int? GetFloor(JsonElement e, string name) =>
        GetDouble(e, name) is { } v and >= 0 ? (int)Math.Min(Math.Floor(v), int.MaxValue) : null;

    public static string? GetString(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    public static JsonElement GetObject(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object
            ? p
            : default;

    public static bool TryArray(JsonElement e, string name, out JsonElement arr)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out arr) && arr.ValueKind == JsonValueKind.Array)
            return true;
        arr = default;
        return false;
    }

    public static JsonElement? FirstElement(JsonElement root, string name) =>
        TryArray(root, name, out var arr) && arr.GetArrayLength() > 0 ? arr[0] : null;

    public static int? PositiveOrNull(int? value) => value is > 0 ? value : null;

    public static long? ToLong(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var p) ? null : p.ValueKind switch
        {
            JsonValueKind.Number when p.TryGetInt64(out var n) => n,
            JsonValueKind.String when long.TryParse(p.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };

    public static double? ToDouble(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var p) ? null : p.ValueKind switch
        {
            JsonValueKind.Number => p.GetDouble(),
            JsonValueKind.String when double.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) => v,
            _ => null,
        };

    public static int? ToInt(JsonElement e, string name) =>
        ToDouble(e, name) is { } v ? (int)v : null;

    public static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}

public abstract class TrackerHttpBase(
    IHttpClientFactory httpClientFactory,
    IScrobbleTokenStore tokens,
    ILogger logger) : IScrobbleTracker
{
    public const string HttpClientName = "scrobble";

    protected static readonly TimeSpan BlockCooldown = TimeSpan.FromMinutes(30);
    protected static readonly TimeSpan MaxInlineWait = TimeSpan.FromSeconds(10);

    private static readonly string[] ChallengeMarkers =
    [
        "Just a moment",
        "Attention Required",
        "Checking your browser",
        "Enable JavaScript and cookies to continue",
    ];

    private DateTime _blockedUntil = DateTime.MinValue;

    public abstract string Name { get; }
    public abstract string Label { get; }
    public abstract bool UsesOAuth { get; }
    public virtual double ScoreStep => 1;
    protected virtual string ErrorLabel => Label;

    internal TimeProvider Time { get; init; } = TimeProvider.System;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    protected DateTime Now => Time.GetUtcNow().UtcDateTime;

    protected IHttpClientFactory HttpClientFactory => httpClientFactory;
    protected IScrobbleTokenStore Tokens => tokens;
    protected ILogger Logger => logger;

    public virtual DateTimeOffset? BackOffUntil =>
        _blockedUntil > Now ? new DateTimeOffset(_blockedUntil, TimeSpan.Zero) : null;

    protected bool IsBlocked => Now < _blockedUntil;

    protected HttpClient CreateClient() => httpClientFactory.CreateClient(HttpClientName);

    public abstract Task<bool> ConfiguredAsync(CancellationToken ct = default);
    public abstract Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default);

    public virtual async Task<string?> UsernameAsync(int userId, CancellationToken ct = default) =>
        (await tokens.GetAsync(userId, Name, ct))?.Username;

    public abstract Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default);

    public virtual Task<RemoteEntry> GetEntryWithScoreAsync(int userId, string remoteId, CancellationToken ct = default) =>
        GetEntryAsync(userId, remoteId, ct);

    public abstract Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false);

    public abstract Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default);

    public abstract Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
        int userId, string title, CancellationToken ct = default);

    public virtual Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} cannot list entries");

    public abstract string EntryUrl(string remoteId);

    protected static async Task<string> TrimmedSettingAsync(IAppSettings settings, string key, CancellationToken ct) =>
        (await settings.GetAsync(key, ct))?.Trim() ?? "";

    protected void ThrowIfBlocked()
    {
        var until = _blockedUntil;
        if (Now < until)
            throw new TrackerBackOffException($"{Label} is backed off after an upstream block", new DateTimeOffset(until, TimeSpan.Zero));
    }

    protected TrackerException Block(string reason, TimeSpan? minimum = null)
    {
        var cooldown = minimum is { } m && m > BlockCooldown ? m : BlockCooldown;
        var until = Now + cooldown;
        if (until > _blockedUntil) _blockedUntil = until;
        logger.LogWarning("{Reason}; skipping {Tracker} until {Until:u}", reason, Label, _blockedUntil);
        return new TrackerBackOffException($"{reason}; backing off", new DateTimeOffset(_blockedUntil, TimeSpan.Zero));
    }

    protected static TimeSpan? RetryAfterOf(HttpResponseMessage response, bool positiveOnly = true)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan? wait = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return positiveOnly && wait is <= TimeSpan.Zero ? null : wait;
    }

    protected static bool IsCloudflareChallenge(HttpResponseMessage response, string body)
    {
        if ((int)response.StatusCode is not (403 or 503)) return false;
        if (response.Headers.TryGetValues("cf-mitigated", out var mitigated) &&
            mitigated.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
            return true;
        return response.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) is true &&
               ChallengeMarkers.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    protected async Task<JsonDocument> PostOAuthFormAsync(
        string url, Dictionary<string, string> form, string what, bool checkCloudflare, CancellationToken ct)
    {
        if (checkCloudflare) ThrowIfBlocked();
        HttpResponseMessage response;
        try
        {
            response = await CreateClient().PostAsync(url, new FormUrlEncodedContent(form), ct);
        }
        catch (HttpRequestException e)
        {
            throw new TrackerException($"{ErrorLabel} {what} request failed: {e.Message}", e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TrackerException($"{ErrorLabel} {what} timed out", e);
        }

        using var _ = response;
        var body = await response.Content.ReadAsStringAsync(ct);
        if (checkCloudflare && IsCloudflareChallenge(response, body))
            throw Block($"{ErrorLabel} {what} was Cloudflare-challenged");
        if (!response.IsSuccessStatusCode)
            throw new TrackerException($"{ErrorLabel} {what} failed ({(int)response.StatusCode}): {TrackerJson.Truncate(body)}");
        return JsonDocument.Parse(body);
    }

    protected async Task StoreOAuthTokenAsync(
        int userId, JsonDocument body, double defaultExpiresIn, CancellationToken ct)
    {
        var existing = await tokens.GetAsync(userId, Name, ct);
        var root = body.RootElement;
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetDouble() : defaultExpiresIn;
        await tokens.SaveAsync(new ScrobbleToken
        {
            UserId = userId,
            Service = Name,
            AccessToken = root.GetProperty("access_token").GetString()
                          ?? throw new TrackerException($"{ErrorLabel} returned no access token"),
            RefreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
            ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
            Username = existing?.Username,
        }, ct);
    }
}
