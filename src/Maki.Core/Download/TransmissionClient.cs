namespace Maki.Core.Download;

public class TransmissionClient : TorrentClientBase {
    const string SessionHeader = "X-Transmission-Session-Id";
    const int LabelsVersion = 16, LabelsOnAddVersion = 17;
    class Session {
        public volatile string? SessionId;
        public volatile int RpcVersion;
        public volatile bool Detected;
        public SemaphoreSlim DetectLock { get; } = new(1, 1);
    }

    static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;
    readonly ConcurrentDictionary<(string Url, string Username), Session> _sessions = new();

    public TransmissionClient() : base(cookies: false) { }
    internal TransmissionClient(HttpMessageHandler handler) : base(handler) { }

    public override TorrentClientKind Kind => TorrentClientKind.Transmission;
    public override bool UsesUsername => true;
    public override string DefaultUrl => "http://localhost:9091";
    public override Task PingAsync(TorrentClientSettings settings, CancellationToken ct = default) =>
        DetectAsync(settings, SessionFor(settings), true, ct);

    public override async Task<string?> AddAsync(TorrentClientSettings settings, string magnetOrUrl, CancellationToken ct = default) =>
        await AddCoreAsync(settings, await EnsureAsync(settings, ct), new() { ["filename"] = magnetOrUrl }, ct);

    public override async Task AddFileAsync(TorrentClientSettings settings, byte[] torrent, string infoHash, CancellationToken ct = default) =>
        await AddCoreAsync(settings, await EnsureAsync(settings, ct), new() { ["metainfo"] = Convert.ToBase64String(torrent) }, ct);

    public override async Task<IReadOnlyList<ClientTorrent>> ListAsync(TorrentClientSettings settings, CancellationToken ct = default) {
        var session = await EnsureAsync(settings, ct);
        var args = new Dictionary<string, object?> {
            ["fields"] = new[] {
                "hashString", "name", "percentDone", "isFinished", "status", "error", "errorString", "downloadDir", "labels",
                "addedDate", "peersConnected", "uploadRatio", "secondsSeeding"
            }
        };
        var res = await CallAsync(settings, session, "torrent-get", args, TorrentClientFailure.Unreachable, ct);
        List<ClientTorrent> list = [];
        foreach (var t in res.ArrItems("torrents")) {
            if (UsesLabels(settings, session) && !HasLabel(t, settings.Label)) continue;
            var hash = t.Str("hashString") ?? "";
            if (hash.Length == 0) continue;
            var percent = t.Dbl("percentDone") ?? 0;
            var error = t.Int("error") ?? 0;
            var status = t.Int("status") ?? 0;
            var complete = (t.Bool("isFinished") || percent >= 1.0) && error != 3 && status is not (1 or 2);
            var name = t.Str("name") ?? "";
            var added = t.Long("addedDate") ?? 0;
            var msg = t.Str("errorString") ?? "";
            list.Add(new ClientTorrent(
                hash.ToLowerInvariant(), name, percent, complete, JoinPath(t.Str("downloadDir") ?? "", name),
                added > 0 ? DateTimeOffset.FromUnixTimeSeconds(added) : DateTimeOffset.MinValue, error == 3,
                error != 0 && msg.Length > 0 ? msg : null, status is 0 or 1 or 2 or 3,
                t.Int("peersConnected"), Ratio(t),
                t.Long("secondsSeeding") is { } s ? Secs(Max(0, s)) : null));
        }
        return list;
    }

    public override async Task<TorrentRemoval> RemoveAsync(TorrentClientSettings settings, string hash, bool deleteData, CancellationToken ct = default) {
        var session = await EnsureAsync(settings, ct);
        var res = await CallAsync(settings, session, "torrent-get",
            new() { ["ids"] = new[] { hash }, ["fields"] = new[] { "hashString", "labels" } }, TorrentClientFailure.Unreachable, ct);
        var torrent = res.ArrItems("torrents").FirstOrDefault(t => EqI(t.Str("hashString"), hash));
        if (torrent.ValueKind != JsonValueKind.Object) return TorrentRemoval.Absent;
        if (UsesLabels(settings, session) && !HasLabel(torrent, settings.Label)) return TorrentRemoval.HeldOutsideLabel;
        await CallAsync(settings, session, "torrent-remove",
            new() { ["ids"] = new[] { hash }, ["delete-local-data"] = deleteData }, TorrentClientFailure.Rejected, ct);
        return TorrentRemoval.Removed;
    }

    public override async Task<TorrentSeedLimits> GetSeedLimitsAsync(TorrentClientSettings settings, CancellationToken ct = default) {
        var session = await EnsureAsync(settings, ct);
        var res = await CallAsync(settings, session, "session-get",
            new() { ["fields"] = new[] { "seedRatioLimit", "seedRatioLimited" } }, TorrentClientFailure.Unreachable, ct);
        var ratio = res.Dbl("seedRatioLimit") ?? 0;
        return new TorrentSeedLimits(res.Bool("seedRatioLimited") && ratio >= 0 ? Round(ratio, 3) : null, null);
    }

    static double? Ratio(JsonElement t) => t.Dbl("uploadRatio") switch {
        null or < 0 and not -2 => null,
        -2 => double.PositiveInfinity,
        { } r => r
    };

    async Task<string?> AddCoreAsync(TorrentClientSettings settings, Session session, Dictionary<string, object?> args, CancellationToken ct) {
        var labelOnAdd = UsesLabels(settings, session) && session.RpcVersion >= LabelsOnAddVersion;
        if (labelOnAdd) args["labels"] = new[] { settings.Label };
        var res = await CallAsync(settings, session, "torrent-add", args, TorrentClientFailure.Rejected, ct);
        var entry = res.Obj("torrent-added");
        var duplicate = entry.ValueKind != JsonValueKind.Object;
        if (duplicate) {
            entry = res.Obj("torrent-duplicate");
            if (entry.ValueKind != JsonValueKind.Object) return null;
        }
        var hash = entry.Str("hashString") ?? "";
        if (UsesLabels(settings, session) && entry.Int("id") is { } id) {
            if (duplicate) await EnsureLabelledAsync(settings, session, id, ct);
            else if (!labelOnAdd) await SetLabelsAsync(settings, session, id, [settings.Label], ct);
        }
        return hash.Length == 0 ? null : hash.ToLowerInvariant();
    }

    async Task EnsureLabelledAsync(TorrentClientSettings settings, Session session, int torrentId, CancellationToken ct) {
        var res = await CallAsync(settings, session, "torrent-get",
            new() { ["ids"] = new[] { torrentId }, ["fields"] = new[] { "labels" } }, TorrentClientFailure.Unreachable, ct);
        List<string> labels = [];
        foreach (var t in res.ArrItems("torrents")) {
            if (HasLabel(t, settings.Label)) return;
            labels.AddRange(t.ArrItems("labels").Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()!));
        }
        labels.Add(settings.Label);
        await SetLabelsAsync(settings, session, torrentId, labels.ToArray(), ct);
    }

    Task SetLabelsAsync(TorrentClientSettings settings, Session session, int torrentId, string[] labels, CancellationToken ct) =>
        CallAsync(settings, session, "torrent-set", new() { ["ids"] = new[] { torrentId }, ["labels"] = labels }, TorrentClientFailure.Rejected, ct);

    static bool UsesLabels(TorrentClientSettings s, Session session) => s.Label.Length > 0 && session.RpcVersion >= LabelsVersion;
    Session SessionFor(TorrentClientSettings s) => _sessions.GetOrAdd((s.Url.Trim().TrimEnd('/'), s.Username), _ => new());

    async Task<Session> EnsureAsync(TorrentClientSettings settings, CancellationToken ct) {
        var session = SessionFor(settings);
        if (!session.Detected)
            try { await DetectAsync(settings, session, false, ct); }
            catch (TorrentClientException ex) when (ex.Failure == TorrentClientFailure.Unreachable) { }
        return session;
    }

    async Task DetectAsync(TorrentClientSettings settings, Session session, bool force, CancellationToken ct) {
        await session.DetectLock.WaitAsync(ct);
        try {
            if (!force && session.Detected) return;
            var res = await CallAsync(settings, session, "session-get",
                new() { ["fields"] = new[] { "rpc-version", "rpc-version-semver", "version", "rpc_version", "rpc_version_semver" } },
                TorrentClientFailure.Unreachable, ct);
            session.RpcVersion = Max(res.Int("rpc-version") ?? 0, res.Int("rpc_version") ?? 0);
            session.Detected = true;
        } finally { session.DetectLock.Release(); }
    }

    async Task<JsonElement> CallAsync(
        TorrentClientSettings settings, Session session, string method, Dictionary<string, object?> arguments,
        TorrentClientFailure resultFailure, CancellationToken ct) {
        if (!Uri.TryCreate(Endpoint(settings.Url), UriKind.Absolute, out var endpoint))
            throw Fail(TorrentClientFailure.Unreachable, "Transmission URL is not valid");
        var body = JsonSerializer.Serialize(new { method, arguments });
        for (var attempt = 0; ; attempt++) {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (session.SessionId is { } id) req.Headers.TryAddWithoutValidation(SessionHeader, id);
            if (settings.Username.Length > 0)
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.Username}:{settings.Password}")));
            HttpResponseMessage res;
            try { res = await Client.SendAsync(req, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) {
                throw Fail(TorrentClientFailure.Unreachable, "Transmission did not answer: " + ex.Message, ex);
            }
            using (res) {
                if (res.StatusCode == HttpStatusCode.Conflict) {
                    if (attempt == 0 && res.Headers.TryGetValues(SessionHeader, out var values)) {
                        session.SessionId = values.FirstOrDefault();
                        continue;
                    }
                    throw Fail(TorrentClientFailure.Unreachable, "Transmission refused the session id");
                }
                if (res.StatusCode == HttpStatusCode.Unauthorized)
                    throw Fail(TorrentClientFailure.LoginFailed, "Transmission login failed (check username/password)");
                if (!res.IsSuccessStatusCode)
                    throw Fail(TorrentClientFailure.Unreachable, "Transmission answered with status " + (int)res.StatusCode);
                return ParseEnvelope(await res.Content.ReadAsStringAsync(ct), resultFailure);
            }
        }
    }

    static JsonElement ParseEnvelope(string text, TorrentClientFailure resultFailure) {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException ex) { throw Fail(TorrentClientFailure.Unreachable, "Transmission answered with something other than JSON", ex); }
        using (doc) {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Fail(TorrentClientFailure.Unreachable, "Transmission answered with an unexpected body");
            if (root.Prop("result") is { } result) {
                if (result.ValueKind == JsonValueKind.String) {
                    var msg = result.GetString();
                    if (!Eq(msg, "success")) throw Fail(resultFailure, "Transmission reported: " + msg);
                    var args = root.Obj("arguments");
                    return args.ValueKind == JsonValueKind.Object ? args.Clone() : EmptyObject;
                }
                if (result.ValueKind == JsonValueKind.Object) return result.Clone();
            }
            if (root.Prop("error") is { } error) {
                var msg = error.Str("message") ?? error.ToString();
                throw Fail(resultFailure, "Transmission reported: " + msg);
            }
            throw Fail(TorrentClientFailure.Unreachable, "Transmission answered with an unexpected body");
        }
    }

    static string Endpoint(string url) {
        var trimmed = url.Trim().TrimEnd('/');
        return trimmed.EndsWith("/rpc", OrdinalIgnoreCase) ? trimmed : trimmed + "/transmission/rpc";
    }

    static bool HasLabel(JsonElement torrent, string label) =>
        torrent.ArrItems("labels").Any(l => l.ValueKind == JsonValueKind.String && EqI(l.GetString(), label));
}
