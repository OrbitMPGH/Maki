namespace Maki.Core.Download;

public partial class DelugeClient : TorrentClientBase {
    const int NotAuthenticated = 1, LabelCheckAttempts = 3;
    const string LabelPlugin = "Label";
    static readonly string[] ListKeys =
    [
        "hash", "name", "progress", "state", "is_finished", "download_location", "move_completed", "move_completed_path",
        "time_added", "message", "num_seeds", "num_peers", "ratio", "seeding_time"
    ];
    readonly SemaphoreSlim _loginLock = new(1, 1), _labelLock = new(1, 1);
    readonly ConcurrentDictionary<string, bool> _labelsAvailable = new();
    internal TimeSpan LabelCheckRetryDelay { get; init; } = Secs(1);
    (string BaseUrl, string Password)? _session;
    int _nextId;

    public DelugeClient() : base(cookies: true) { }
    internal DelugeClient(HttpMessageHandler handler) : base(handler) { }

    public override TorrentClientKind Kind => TorrentClientKind.Deluge;
    public override bool UsesUsername => false;
    public override string DefaultUrl => "http://localhost:8112";
    public override Task PingAsync(TorrentClientSettings settings, CancellationToken ct = default) =>
        EnsureSessionAsync(settings, true, ct);

    public override async Task<string?> AddAsync(TorrentClientSettings settings, string magnetOrUrl, CancellationToken ct = default) {
        var method = magnetOrUrl.StartsWith("magnet:", OrdinalIgnoreCase) ? "core.add_torrent_magnet" : "core.add_torrent_url";
        string? hash;
        try {
            var res = await CallAsync(settings, method, ct, magnetOrUrl, new Dictionary<string, object>());
            hash = res.ValueKind == JsonValueKind.String ? res.GetString() : null;
        } catch (DelugeRpcException ex) when (AlreadyPresent(ex, out var present)) { hash = present; }
        catch (DelugeRpcException ex) { throw Fail(TorrentClientFailure.Rejected, "Deluge rejected the torrent: " + ex.Message, ex); }
        hash = Blank(hash) ? null : hash.Trim().ToLowerInvariant();
        if (hash is not null) await LabelAsync(settings, hash, ct);
        return hash;
    }

    public override async Task AddFileAsync(TorrentClientSettings settings, byte[] torrent, string infoHash, CancellationToken ct = default) {
        try {
            await CallAsync(settings, "core.add_torrent_file", ct, infoHash + ".torrent", Convert.ToBase64String(torrent), new Dictionary<string, object>());
        } catch (DelugeRpcException ex) when (AlreadyPresent(ex, out _)) { }
        catch (DelugeRpcException ex) { throw Fail(TorrentClientFailure.Rejected, "Deluge rejected the torrent: " + ex.Message, ex); }
        await LabelAsync(settings, infoHash.ToLowerInvariant(), ct);
    }

    public override async Task<IReadOnlyList<ClientTorrent>> ListAsync(TorrentClientSettings settings, CancellationToken ct = default) {
        Dictionary<string, object> filter = [];
        if (await LabelsAvailableAsync(settings, ct) is { } label) filter["label"] = label;
        JsonElement res;
        try {
            res = await CallAsync(settings, "web.update_ui", ct, ListKeys, filter);
            if (res.Obj("torrents").ValueKind != JsonValueKind.Object) {
                await EnsureConnectedAsync(settings, ct);
                res = await CallAsync(settings, "web.update_ui", ct, ListKeys, filter);
            }
        } catch (DelugeRpcException ex) {
            throw Fail(TorrentClientFailure.Unreachable, "Deluge could not list torrents: " + ex.Message, ex);
        }
        var torrents = res.Obj("torrents");
        if (torrents.ValueKind != JsonValueKind.Object)
            throw Fail(TorrentClientFailure.Unreachable, "Deluge web UI is not connected to a daemon");
        return torrents.EnumerateObject().Select(e => ToClientTorrent(e.Name, e.Value)).ToList();
    }

    public override async Task<TorrentRemoval> RemoveAsync(TorrentClientSettings settings, string hash, bool deleteData, CancellationToken ct = default) {
        hash = hash.ToLowerInvariant();
        await EnsureConnectedAsync(settings, ct);
        var label = await LabelsAvailableAsync(settings, ct);
        try {
            var status = await CallAsync(settings, "core.get_torrent_status", ct, hash, new[] { "hash", "label" });
            if (status.ValueKind != JsonValueKind.Object || !status.EnumerateObject().Any()) return TorrentRemoval.Absent;
            if (label is not null && !Eq(status.Str("label"), label)) return TorrentRemoval.HeldOutsideLabel;
        } catch (DelugeRpcException ex) {
            throw Fail(TorrentClientFailure.Unreachable, "Deluge could not look the torrent up: " + ex.Message, ex);
        }
        try {
            await CallAsync(settings, "core.remove_torrent", ct, hash, deleteData);
            return TorrentRemoval.Removed;
        } catch (DelugeRpcException ex) {
            if (await GoneAsync(settings, hash, ct)) return TorrentRemoval.Absent;
            throw Fail(TorrentClientFailure.Rejected, "Deluge would not remove the torrent: " + ex.Message, ex);
        }
    }

    async Task<bool> GoneAsync(TorrentClientSettings settings, string hash, CancellationToken ct) {
        try {
            var status = await CallAsync(settings, "core.get_torrent_status", ct, hash, new[] { "hash" });
            return status.ValueKind != JsonValueKind.Object || !status.EnumerateObject().Any();
        } catch (DelugeRpcException) { return false; }
    }

    static ClientTorrent ToClientTorrent(string key, JsonElement t) {
        var state = t.Str("state") ?? "";
        var progress = t.Dbl("progress") ?? 0;
        var finished = t.Bool("is_finished");
        var errored = EqI(state, "Error");
        var settling = errored || EqI(state, "Checking") || EqI(state, "Allocating") || EqI(state, "Moving");
        var msg = t.Str("message");
        var seeds = t.Dbl("num_seeds");
        var peers = t.Dbl("num_peers");
        var ratio = t.Dbl("ratio");
        var seeding = t.Dbl("seeding_time");
        var name = t.Str("name") ?? "";
        var moved = t.Str("move_completed_path");
        var folder = finished && t.Bool("move_completed") && !Empty(moved) ? moved : t.Str("download_location") ?? "";
        return new ClientTorrent(
            (t.Str("hash") ?? key).ToLowerInvariant(), name, progress / 100.0, (finished || progress >= 100) && !settling,
            JoinPath(folder, name), DateTimeOffset.FromUnixTimeMilliseconds((long)((t.Dbl("time_added") ?? 0) * 1000)),
            errored, Blank(msg) ? null : msg,
            (settling && !errored) || EqI(state, "Queued") || EqI(state, "Paused"),
            seeds is not null || peers is not null ? (int)((seeds ?? 0) + (peers ?? 0)) : null,
            ratio is >= 0 ? ratio : null,
            seeding is { } s ? Secs(Max(0, s)) : null);
    }

    public override async Task<TorrentSeedLimits> GetSeedLimitsAsync(TorrentClientSettings settings, CancellationToken ct = default) {
        await EnsureConnectedAsync(settings, ct);
        JsonElement config;
        try {
            config = await CallAsync(settings, "core.get_config_values", ct, (object)new[] { "stop_seed_at_ratio", "stop_seed_ratio" });
        } catch (DelugeRpcException ex) {
            throw Fail(TorrentClientFailure.Unreachable, "Deluge could not read its settings: " + ex.Message, ex);
        }
        return config.ValueKind == JsonValueKind.Object && config.Bool("stop_seed_at_ratio") && config.Dbl("stop_seed_ratio") is { } r
            ? new TorrentSeedLimits(r >= 0 ? Round(r, 3) : null, null)
            : TorrentSeedLimits.None;
    }

    [GeneratedRegex(@"already in session[^0-9a-fA-F]*([0-9a-fA-F]{40})?", IgnoreCase)]
    private static partial Regex AlreadyInSession();
    static bool AlreadyPresent(DelugeRpcException ex, out string? hash) {
        var m = AlreadyInSession().Match(ex.Message);
        hash = m.Success && m.Groups[1].Success ? m.Groups[1].Value : null;
        return m.Success;
    }

    public static bool IsValidLabel(string label) => NormalizeLabel(label) is not null;
    static string? NormalizeLabel(string label) {
        var id = label.Trim().ToLowerInvariant();
        return id.Length > 0 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' or '.') ? id : null;
    }

    static string KeyOf(TorrentClientSettings s) => s.Url.TrimEnd('/');

    async Task<string?> LabelsAvailableAsync(TorrentClientSettings settings, CancellationToken ct) {
        if (NormalizeLabel(settings.Label) is not { } label) return null;
        var key = KeyOf(settings);
        if (_labelsAvailable.TryGetValue(key, out var known)) return known ? label : null;
        for (var attempt = 1; ; attempt++)
            try {
                var plugins = await CallAsync(settings, "core.get_enabled_plugins", ct);
                var enabled = plugins.ValueKind == JsonValueKind.Array
                    && plugins.EnumerateArray().Any(p => p.ValueKind == JsonValueKind.String && EqI(p.GetString(), LabelPlugin));
                if (!enabled)
                    try { await CallAsync(settings, "core.enable_plugin", ct, LabelPlugin); }
                    catch (DelugeRpcException) { _labelsAvailable[key] = false; return null; }
                await CallAsync(settings, "label.get_labels", ct);
                break;
            } catch (DelugeRpcException) when (attempt < LabelCheckAttempts) {
                await EnsureConnectedAsync(settings, ct);
                await Task.Delay(LabelCheckRetryDelay, ct);
            } catch (DelugeRpcException) { return null; }
        _labelsAvailable[key] = true;
        return label;
    }

    async Task LabelAsync(TorrentClientSettings settings, string hash, CancellationToken ct) {
        if (await LabelsAvailableAsync(settings, ct) is not { } label) return;
        try {
            await EnsureLabelExistsAsync(settings, label, ct);
            await CallAsync(settings, "label.set_torrent", ct, hash, label);
        } catch (DelugeRpcException ex) {
            _labelsAvailable.TryRemove(KeyOf(settings), out _);
            throw Fail(TorrentClientFailure.Rejected, "Deluge added the torrent but would not label it: " + ex.Message, ex);
        }
    }

    async Task EnsureLabelExistsAsync(TorrentClientSettings settings, string label, CancellationToken ct) {
        await _labelLock.WaitAsync(ct);
        try {
            if (await HasLabelAsync(settings, label, ct)) return;
            try { await CallAsync(settings, "label.add", ct, label); }
            catch (DelugeRpcException) { if (!await HasLabelAsync(settings, label, ct)) throw; }
        } finally { _labelLock.Release(); }
    }

    async Task<bool> HasLabelAsync(TorrentClientSettings settings, string label, CancellationToken ct) {
        var labels = await CallAsync(settings, "label.get_labels", ct);
        return labels.ValueKind == JsonValueKind.Array
            && labels.EnumerateArray().Any(l => l.ValueKind == JsonValueKind.String && l.GetString() == label);
    }

    async Task<JsonElement> CallAsync(TorrentClientSettings settings, string method, CancellationToken ct, params object?[] args) {
        await EnsureSessionAsync(settings, false, ct);
        try { return await SendAsync(settings, method, args, ct); }
        catch (DelugeRpcException ex) when (ex.Code == NotAuthenticated) {
            await EnsureSessionAsync(settings, true, ct);
            try { return await SendAsync(settings, method, args, ct); }
            catch (DelugeRpcException again) when (again.Code == NotAuthenticated) {
                throw Fail(TorrentClientFailure.LoginFailed, "Deluge kept answering not authenticated", again);
            }
        }
    }

    async Task EnsureSessionAsync(TorrentClientSettings settings, bool force, CancellationToken ct) {
        var session = (KeyOf(settings), settings.Password);
        if (!force && _session == session) return;
        await _loginLock.WaitAsync(ct);
        try {
            if (!force && _session == session) return;
            _session = null;
            try {
                if ((await SendAsync(settings, "auth.login", [settings.Password], ct)).ValueKind != JsonValueKind.True)
                    throw Fail(TorrentClientFailure.LoginFailed, "Deluge login failed (check the password)");
                await ConnectIfNeededAsync(settings, ct);
            } catch (DelugeRpcException ex) when (ex.Code == NotAuthenticated) {
                throw Fail(TorrentClientFailure.LoginFailed, "Deluge login failed: " + ex.Message, ex);
            } catch (DelugeRpcException ex) {
                throw Fail(TorrentClientFailure.Unreachable, "Deluge answered with an error: " + ex.Message, ex);
            }
            _session = session;
        } finally { _loginLock.Release(); }
    }

    async Task EnsureConnectedAsync(TorrentClientSettings settings, CancellationToken ct) {
        await EnsureSessionAsync(settings, false, ct);
        try { await ConnectIfNeededAsync(settings, ct); }
        catch (DelugeRpcException ex) { throw Fail(TorrentClientFailure.Unreachable, "Deluge could not connect to a daemon: " + ex.Message, ex); }
    }

    async Task ConnectIfNeededAsync(TorrentClientSettings settings, CancellationToken ct) {
        if ((await SendAsync(settings, "web.connected", [], ct)).ValueKind == JsonValueKind.True) return;
        var hostId = PickHost(await SendAsync(settings, "web.get_hosts", [], ct))
            ?? throw Fail(TorrentClientFailure.Unreachable, "Deluge web UI has no daemon to connect to");
        await SendAsync(settings, "web.connect", [hostId], ct);
    }

    static string? PickHost(JsonElement hosts) {
        if (hosts.ValueKind != JsonValueKind.Array) return null;
        string? first = null;
        foreach (var row in hosts.EnumerateArray()) {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() == 0 || row[0].ValueKind != JsonValueKind.String) continue;
            var id = row[0].GetString()!;
            first ??= id;
            if (row.GetArrayLength() > 1 && row[1].ValueKind == JsonValueKind.String && row[1].GetString() is "127.0.0.1" or "localhost")
                return id;
        }
        return first;
    }

    async Task<JsonElement> SendAsync(TorrentClientSettings settings, string method, object?[] args, CancellationToken ct) {
        var body = JsonSerializer.Serialize(new { method, @params = args, id = Interlocked.Increment(ref _nextId) });
        using var req = new HttpRequestMessage(HttpMethod.Post, KeyOf(settings) + "/json") {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        try {
            using var res = await Client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                throw Fail(TorrentClientFailure.Unreachable, "Deluge web UI answered HTTP " + (int)res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Fail(TorrentClientFailure.Unreachable, "Deluge web UI did not answer with JSON-RPC");
            var err = root.Obj("error");
            if (err.ValueKind == JsonValueKind.Object)
                throw new DelugeRpcException(err.Int("code") ?? 0, err.Str("message") ?? "unknown error");
            return root.Prop("result") is { } r ? r.Clone() : default;
        } catch (Exception ex) when (IsNetworkFailure(ex, ct)) {
            throw Fail(TorrentClientFailure.Unreachable, "Deluge web UI is unreachable: " + ex.Message, ex);
        }
    }

    class DelugeRpcException(int code, string message) : Exception(message) {
        public int Code { get; } = code;
    }
}
