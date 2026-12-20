namespace Maki.Core.Download;

public class QBittorrentClient : TorrentClientBase {
    record QbtTorrent(
        [property: JsonPropertyName("hash")] string Hash, [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("state")] string State, [property: JsonPropertyName("progress")] double Progress,
        [property: JsonPropertyName("content_path")] string ContentPath, [property: JsonPropertyName("added_on")] long AddedOn,
        [property: JsonPropertyName("category")] string? Category = null,
        [property: JsonPropertyName("ratio")] double? Ratio = null,
        [property: JsonPropertyName("seeding_time")] long? SeedingTime = null,
        [property: JsonPropertyName("num_seeds")] int? Seeds = null,
        [property: JsonPropertyName("num_leechs")] int? Leechers = null);
    record QbtPreferences(
        [property: JsonPropertyName("max_ratio_enabled")] bool MaxRatioEnabled = false,
        [property: JsonPropertyName("max_ratio")] double MaxRatio = -1,
        [property: JsonPropertyName("max_seeding_time_enabled")] bool MaxSeedingTimeEnabled = false,
        [property: JsonPropertyName("max_seeding_time")] int MaxSeedingTime = -1);

    readonly SemaphoreSlim _loginLock = new(1, 1);
    (string BaseUrl, string Username)? _authenticatedFor;

    public QBittorrentClient() : base(cookies: true) { }
    internal QBittorrentClient(HttpMessageHandler handler) : base(handler) { }

    public override TorrentClientKind Kind => TorrentClientKind.QBittorrent;
    public override bool UsesUsername => true;
    public override string DefaultUrl => "http://localhost:8080";

    public override Task PingAsync(TorrentClientSettings settings, CancellationToken ct = default) =>
        GuardAsync(async () => { await EnsureLoginAsync(settings, true, ct); return 0; }, ct);

    public override Task<string?> AddAsync(TorrentClientSettings settings, string magnetOrUrl, CancellationToken ct = default) =>
        AddCoreAsync(settings,
            () => new FormUrlEncodedContent(new Dictionary<string, string> { ["urls"] = magnetOrUrl, ["category"] = settings.Label }),
            magnetOrUrl.StartsWith("magnet:", OrdinalIgnoreCase) ? TorrentInfoHash.FromMagnet(magnetOrUrl) : null, ct);

    public override Task AddFileAsync(TorrentClientSettings settings, byte[] torrent, string infoHash, CancellationToken ct = default) =>
        AddCoreAsync(settings, () => {
            var file = new ByteArrayContent(torrent);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");
            return new MultipartFormDataContent { { file, "torrents", infoHash + ".torrent" }, { new StringContent(settings.Label), "category" } };
        }, infoHash, ct);

    Task<string?> AddCoreAsync(TorrentClientSettings settings, Func<HttpContent> content, string? infoHash, CancellationToken ct) =>
        GuardAsync<string?>(async () => {
            await EnsureLoginAsync(settings, false, ct);
            using var res = await SendAuthenticatedAsync(settings, HttpMethod.Post, "torrents/add", content, ct);
            var body = res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync(ct) : "";
            if (res.StatusCode == HttpStatusCode.Conflict || body.Contains("Fails", OrdinalIgnoreCase)) {
                var existing = infoHash is null ? null : await FindTorrentAsync(settings, infoHash, ct);
                if (existing is null) throw Fail(TorrentClientFailure.Rejected, "qBittorrent rejected the torrent");
                if (!Eq(existing.Category ?? "", settings.Label))
                    throw Fail(TorrentClientFailure.HeldOutsideLabel, $"qBittorrent already has this torrent in category '{existing.Category}'");
                return null;
            }
            res.EnsureSuccessStatusCode();
            return null;
        }, ct);

    public override Task<TorrentRemoval> RemoveAsync(TorrentClientSettings settings, string hash, bool deleteData, CancellationToken ct = default) =>
        GuardAsync(async () => {
            await EnsureLoginAsync(settings, false, ct);
            var existing = await FindTorrentAsync(settings, hash, ct);
            if (existing is null) return TorrentRemoval.Absent;
            if (!Eq(existing.Category ?? "", settings.Label)) return TorrentRemoval.HeldOutsideLabel;
            var fields = new Dictionary<string, string> { ["hashes"] = hash, ["deleteFiles"] = deleteData ? "true" : "false" };
            using var res = await SendAuthenticatedAsync(settings, HttpMethod.Post, "torrents/delete", () => new FormUrlEncodedContent(fields), ct);
            res.EnsureSuccessStatusCode();
            return TorrentRemoval.Removed;
        }, ct);

    public override Task<TorrentSeedLimits> GetSeedLimitsAsync(TorrentClientSettings settings, CancellationToken ct = default) =>
        GuardAsync(async () => {
            await EnsureLoginAsync(settings, false, ct);
            using var res = await SendAuthenticatedAsync(settings, HttpMethod.Get, "app/preferences", null, ct);
            res.EnsureSuccessStatusCode();
            var prefs = await res.Content.ReadFromJsonAsync<QbtPreferences>(ct);
            return prefs is null
                ? TorrentSeedLimits.None
                : new TorrentSeedLimits(
                    prefs.MaxRatioEnabled && prefs.MaxRatio >= 0 ? Round(prefs.MaxRatio, 3) : null,
                    prefs.MaxSeedingTimeEnabled && prefs.MaxSeedingTime >= 0 ? prefs.MaxSeedingTime : null);
        }, ct);

    async Task<QbtTorrent?> FindTorrentAsync(TorrentClientSettings settings, string infoHash, CancellationToken ct) {
        using var res = await SendAuthenticatedAsync(settings, HttpMethod.Get, $"torrents/info?hashes={infoHash}", null, ct);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<List<QbtTorrent>>(ct))?.FirstOrDefault();
    }

    public override Task<IReadOnlyList<ClientTorrent>> ListAsync(TorrentClientSettings settings, CancellationToken ct = default) =>
        GuardAsync<IReadOnlyList<ClientTorrent>>(async () => {
            await EnsureLoginAsync(settings, false, ct);
            using var res = await SendAuthenticatedAsync(settings, HttpMethod.Get, $"torrents/info?category={Uri.EscapeDataString(settings.Label)}", null, ct);
            res.EnsureSuccessStatusCode();
            return ((await res.Content.ReadFromJsonAsync<List<QbtTorrent>>(ct)) ?? []).Select(ToClientTorrent).ToList();
        }, ct);

    static ClientTorrent ToClientTorrent(QbtTorrent t) {
        var errored = t.State is "error" or "missingFiles";
        var checking = t.State.StartsWith("checking", Ordinal);
        var moving = t.State == "moving";
        return new ClientTorrent(
            t.Hash.ToLowerInvariant(), t.Name, t.Progress, t.Progress >= 1.0 && !errored && !checking && !moving, t.ContentPath,
            DateTimeOffset.FromUnixTimeSeconds(t.AddedOn), errored, null,
            checking || moving || t.State is "queuedDL" or "pausedDL" or "stoppedDL" or "allocating",
            t.Seeds is null && t.Leechers is null ? null : (t.Seeds ?? 0) + (t.Leechers ?? 0),
            t.Ratio is { } ratio && ratio >= 0 ? ratio : null,
            t.SeedingTime is { } seconds && seconds >= 0 ? Secs(seconds) : null);
    }

    static async Task<T> GuardAsync<T>(Func<Task<T>> action, CancellationToken ct) {
        try { return await action(); }
        catch (Exception ex) when (IsNetworkFailure(ex, ct)) {
            throw Fail(TorrentClientFailure.Unreachable, "qBittorrent is not answering: " + ex.Message, ex);
        }
    }

    async Task<HttpResponseMessage> SendAuthenticatedAsync(TorrentClientSettings settings, HttpMethod method, string path, Func<HttpContent>? content, CancellationToken ct) {
        var res = await SendAsync(settings.Url, method, path, content, ct);
        if (res.StatusCode != HttpStatusCode.Forbidden) return res;
        res.Dispose();
        await EnsureLoginAsync(settings, true, ct);
        return await SendAsync(settings.Url, method, path, content, ct);
    }

    async Task EnsureLoginAsync(TorrentClientSettings settings, bool force, CancellationToken ct) {
        var session = (settings.Url, settings.Username);
        if (!force && _authenticatedFor == session) return;
        await _loginLock.WaitAsync(ct);
        try {
            if (!force && _authenticatedFor == session) return;
            using var res = await SendAsync(settings.Url, HttpMethod.Post, "auth/login",
                () => new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = settings.Username, ["password"] = settings.Password }), ct);
            if (res.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                res.EnsureSuccessStatusCode();
            var ok = res.StatusCode == HttpStatusCode.NoContent
                || (res.IsSuccessStatusCode && EqI((await res.Content.ReadAsStringAsync(ct)).Trim(), "Ok."));
            if (!ok)
                throw Fail(TorrentClientFailure.LoginFailed, "qBittorrent login failed (check username/password). Status code: " + res.StatusCode);
            _authenticatedFor = session;
        } finally { _loginLock.Release(); }
    }

    async Task<HttpResponseMessage> SendAsync(string baseUrl, HttpMethod method, string path, Func<HttpContent>? content, CancellationToken ct) {
        var root = new Uri(baseUrl.TrimEnd('/') + "/");
        using var req = new HttpRequestMessage(method, new Uri(root, $"api/v2/{path}")) { Content = content?.Invoke() };
        req.Headers.Referrer = root;
        req.Headers.TryAddWithoutValidation("Origin", root.GetLeftPart(UriPartial.Authority));
        return await Client.SendAsync(req, ct);
    }
}
