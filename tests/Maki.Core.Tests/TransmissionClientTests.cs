using System.Text.Json.Nodes;
namespace Maki.Core.Tests;
public class TransmissionClientTests {
    private static readonly TorrentClientSettings Settings =
        new(TorrentClientKind.Transmission, "http://tr.test:9091", "user", "pw", "maki");
    private sealed record Recorded(string Method, JsonObject Arguments, string? SessionId, string? Authorization);
    private sealed class RpcHandler(int rpcVersion, Func<string, JsonObject, JsonObject?>? respond = null) : HttpMessageHandler {
        public List<Recorded> Requests { get; } = [];
        public List<string> Paths { get; } = [];
        public int Conflicts { get; set; }
        public string IssuedSessionId { get; set; } = "abc123";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Paths.Add(request.RequestUri!.AbsolutePath);
            request.Headers.TryGetValues("X-Transmission-Session-Id", out var ids);
            var sessionId = ids?.FirstOrDefault();
            var root = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            var method = root["method"]!.GetValue<string>();
            Requests.Add(new Recorded(method, root["arguments"]!.AsObject(), sessionId, request.Headers.Authorization?.ToString()));
            if (sessionId != IssuedSessionId) {
                Conflicts++;
                var conflict = new HttpResponseMessage(Conflict) { Content = new StringContent("conflict") };
                conflict.Headers.Add("X-Transmission-Session-Id", IssuedSessionId);
                return conflict;
            }
            var args = method == "session-get" ? respond?.Invoke(method, root["arguments"]!.AsObject()) ?? new JsonObject { ["rpc-version"] = rpcVersion, ["version"] = "test" }
                : respond?.Invoke(method, root["arguments"]!.AsObject()) ?? new JsonObject();
            var body = new JsonObject { ["result"] = "success", ["arguments"] = args };
            return new HttpResponseMessage(OK) { Content = new StringContent(body.ToJsonString()) };
        }
    }
    private static JsonObject Added(string key, string hash, int id = 7) => new() { [key] = new JsonObject { ["id"] = id, ["name"] = "n", ["hashString"] = hash } };
    [Fact] public async Task A_409_is_repeated_with_the_session_id_and_the_id_is_reused() {
        var handler = new RpcHandler(17);
        var client = new TransmissionClient(handler);
        await client.PingAsync(Settings);
        Equal(1, handler.Conflicts);
        Equal([null, "abc123"], handler.Requests.Select(r => r.SessionId));
        All(handler.Requests, r => StartsWith("Basic ", r.Authorization));
        All(handler.Paths, p => Equal("/transmission/rpc", p));
        handler.Requests.Clear();
        await client.PingAsync(Settings);
        Equal(1, handler.Conflicts);
        Equal(["abc123"], handler.Requests.Select(r => r.SessionId));
    }
    [Fact] public async Task A_url_already_ending_in_rpc_is_used_as_given() {
        var handler = new RpcHandler(17);
        var client = new TransmissionClient(handler);
        await client.PingAsync(Settings with { Url = "http://tr.test:9091/custom/rpc/" });
        All(handler.Paths, p => Equal("/custom/rpc", p));
    }
    [Fact] public async Task Rpc_17_adds_with_labels_and_a_duplicate_returns_its_hash_lowercased() {
        var handler = new RpcHandler(17, (method, _) => method switch { "torrent-add" => Added("torrent-duplicate", "ABCDEF0123456789ABCDEF0123456789ABCDEF01"), "torrent-get" => new JsonObject { ["torrents"] = new JsonArray(new JsonObject { ["labels"] = new JsonArray("maki") }) }, _ => null, });
        var client = new TransmissionClient(handler);
        Equal("abcdef0123456789abcdef0123456789abcdef01", await client.AddAsync(Settings, "magnet:?xt=urn:btih:abc"));
        var add = handler.Requests.Single(r => r.Method == "torrent-add");
        Equal("magnet:?xt=urn:btih:abc", add.Arguments["filename"]!.GetValue<string>());
        Equal(["maki"], add.Arguments["labels"]!.AsArray().Select(l => l!.GetValue<string>()));
        DoesNotContain(handler.Requests, r => r.Method == "torrent-set");
    }
    [Fact] public async Task A_duplicate_without_our_label_gets_it_added_next_to_the_users_labels() {
        var handler = new RpcHandler(17, (method, _) => method switch { "torrent-add" => Added("torrent-duplicate", "aa"), "torrent-get" => new JsonObject { ["torrents"] = new JsonArray(new JsonObject { ["labels"] = new JsonArray("keep") }) }, _ => null, });
        var client = new TransmissionClient(handler);
        await client.AddFileAsync(Settings, [1, 2, 3], "aa");
        var add = handler.Requests.Single(r => r.Method == "torrent-add");
        Equal(Convert.ToBase64String([1, 2, 3]), add.Arguments["metainfo"]!.GetValue<string>());
        var set = handler.Requests.Single(r => r.Method == "torrent-set");
        Equal(["keep", "maki"], set.Arguments["labels"]!.AsArray().Select(l => l!.GetValue<string>()));
    }
    [Fact] public async Task Rpc_16_adds_without_labels_then_sets_them_on_the_returned_id() {
        var handler = new RpcHandler(16, (method, _) => method == "torrent-add" ? Added("torrent-added", "BB", id: 42) : null);
        var client = new TransmissionClient(handler);
        Equal("bb", await client.AddAsync(Settings, "magnet:?xt=urn:btih:bb"));
        var add = handler.Requests.Single(r => r.Method == "torrent-add");
        False(add.Arguments.ContainsKey("labels"));
        var set = handler.Requests.Single(r => r.Method == "torrent-set");
        Equal([42], set.Arguments["ids"]!.AsArray().Select(i => i!.GetValue<int>()));
        Equal(["maki"], set.Arguments["labels"]!.AsArray().Select(l => l!.GetValue<string>()));
        True(handler.Requests.ToList().IndexOf(set) > handler.Requests.ToList().IndexOf(add));
    }
    [Fact] public async Task Rpc_15_has_no_labels_so_nothing_is_labelled_and_listing_is_unfiltered() {
        var handler = new RpcHandler(15, (method, _) => method switch { "torrent-add" => Added("torrent-added", "DD", id: 3), "torrent-get" => new JsonObject { ["torrents"] = new JsonArray(new JsonObject { ["hashString"] = "DD", ["name"] = "n", ["percentDone"] = 0.5, ["downloadDir"] = "/d", }), }, _ => null, });
        var client = new TransmissionClient(handler);
        var hash = await client.AddAsync(Settings, "magnet:?xt=urn:btih:dd");
        var torrents = await client.ListAsync(Settings);
        Equal("dd", hash);
        False(handler.Requests.Single(r => r.Method == "torrent-add").Arguments.ContainsKey("labels"));
        DoesNotContain(handler.Requests, r => r.Method == "torrent-set");
        Equal("dd", Single(torrents).Hash);
    }
    [Fact] public async Task Rpc_18_still_receives_legacy_names_and_legacy_replies_parse() {
        var handler = new RpcHandler(18, (method, _) => method switch { "torrent-add" => Added("torrent-added", "CC"), "torrent-get" => new JsonObject { ["torrents"] = new JsonArray(new JsonObject { ["hashString"] = "DD", ["name"] = "Series v01", ["percentDone"] = 1.0, ["isFinished"] = true, ["status"] = 6, ["error"] = 0, ["errorString"] = "", ["downloadDir"] = "/downloads",
                    ["labels"] = new JsonArray("maki"),
                    ["addedDate"] = 1_700_000_000,
                }),
            },
            _ => null,
        });
        var client = new TransmissionClient(handler);
        var hash = await client.AddAsync(Settings, "magnet:?xt=urn:btih:cc");
        var list = await client.ListAsync(Settings);
        Equal("cc", hash);
        All(handler.Requests, r => DoesNotContain("_", r.Method));
        var add = handler.Requests.Single(r => r.Method == "torrent-add");
        Equal(["maki"], add.Arguments["labels"]!.AsArray().Select(l => l!.GetValue<string>()));
        var get = handler.Requests.Single(r => r.Method == "torrent-get");
        var fields = get.Arguments["fields"]!.AsArray().Select(f => f!.GetValue<string>()).ToList();
        Contains("hashString", fields);
        Contains("percentDone", fields);
        DoesNotContain("hash_string", fields);
        var torrent = Single(list);
        Equal("dd", torrent.Hash);
        Equal(1.0, torrent.Progress);
        True(torrent.IsComplete);
        Equal("/downloads/Series v01", torrent.ContentPath);
        Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), torrent.AddedAt);
    }
    [Fact] public async Task Listing_keeps_labelled_torrents_builds_content_paths_and_flags_errors() {
        static JsonObject T(string hash, string dir, string label, double done, int status, int error, string message) => new() {
            ["hashString"] = hash,
            ["name"] = "Name " + hash,
            ["percentDone"] = done,
            ["isFinished"] = false,
            ["status"] = status,
            ["error"] = error,
            ["errorString"] = message,
            ["downloadDir"] = dir,
            ["labels"] = new JsonArray(label),
            ["addedDate"] = 1_700_000_000,
        };
        var handler = new RpcHandler(16, (method, _) => method == "torrent-get" ? new JsonObject { ["torrents"] = new JsonArray(T("AA", "/data/dl/", "MAKI", 1.0, 6, 0, ""), T("BB", "D:\\torrents", "maki", 1.0, 6, 3, "No space left"), T("CC", "/data", "other", 1.0, 6, 0, ""), T("DD", "/data", "maki", 0.4, 4, 0, ""), T("EE", "/data", "maki", 1.0, 2, 0, ""),
                    T("FF", "/data", "maki", 1.0, 6, 2, "Tracker gave an error")),
            }
            : null);
        var client = new TransmissionClient(handler);
        var list = await client.ListAsync(Settings);
        Equal(["aa", "bb", "dd", "ee", "ff"], list.Select(t => t.Hash));
        var ok = list[0];
        True(ok.IsComplete);
        False(ok.IsErrored);
        Null(ok.Message);
        Equal("/data/dl/Name AA", ok.ContentPath);
        var errored = list[1];
        True(errored.IsErrored);
        False(errored.IsComplete);
        Equal("No space left", errored.Message);
        Equal("D:\\torrents\\Name BB", errored.ContentPath);
        False(list[2].IsComplete);
        False(list[3].IsComplete);
        var trackerError = list[4];
        True(trackerError.IsComplete);
        False(trackerError.IsErrored);
        Equal("Tracker gave an error", trackerError.Message);
    }
    [Fact] public async Task A_401_throws_login_failed() { var client = new TransmissionClient(new StatusHandler(Unauthorized, "")); var ex = await ThrowsAsync<TorrentClientException>(() => client.PingAsync(Settings)); Equal(TorrentClientFailure.LoginFailed, ex.Failure); }
    [Fact] public async Task A_non_json_body_is_unreachable() { var client = new TransmissionClient(new StatusHandler(OK, "<html>not transmission</html>")); var ex = await ThrowsAsync<TorrentClientException>(() => client.PingAsync(Settings)); Equal(TorrentClientFailure.Unreachable, ex.Failure); }
    [Fact] public async Task A_failed_result_on_add_is_rejected() { var handler = new FailingAddHandler(); var client = new TransmissionClient(handler); var ex = await ThrowsAsync<TorrentClientException>(() => client.AddAsync(Settings, "not a magnet")); Equal(TorrentClientFailure.Rejected, ex.Failure); }
    private static Func<string, JsonObject, JsonObject?> Holding(params JsonObject[] torrents) => (method, _) => method == "torrent-get" ? new JsonObject { ["torrents"] = new JsonArray(torrents) } : null;
    private static JsonObject Labelled(params string[] labels) => new() { ["hashString"] = "abc", ["labels"] = new JsonArray(labels.Select(l => (JsonNode)l).ToArray()) };
    [Theory] [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_a_labelled_torrent_sends_torrent_remove_with_the_data_flag(bool deleteData) {
        var handler = new RpcHandler(17, Holding(Labelled("maki")));
        Equal(TorrentRemoval.Removed, await new TransmissionClient(handler).RemoveAsync(Settings, "abc", deleteData));
        var remove = Single(handler.Requests, r => r.Method == "torrent-remove");
        Equal("abc", remove.Arguments["ids"]![0]!.GetValue<string>());
        Equal(deleteData, remove.Arguments["delete-local-data"]!.GetValue<bool>());
    }
    [Fact] public async Task A_torrent_transmission_does_not_have_is_absent_and_nothing_is_removed() {
        var handler = new RpcHandler(17, Holding());
        Equal(TorrentRemoval.Absent, await new TransmissionClient(handler).RemoveAsync(Settings, "abc", deleteData: true));
        DoesNotContain(handler.Requests, r => r.Method == "torrent-remove");
    }
    [Fact] public async Task A_torrent_without_makis_label_is_left_alone() {
        var handler = new RpcHandler(17, Holding(Labelled("keep-seeding")));
        Equal(TorrentRemoval.HeldOutsideLabel, await new TransmissionClient(handler).RemoveAsync(Settings, "abc", deleteData: true));
        DoesNotContain(handler.Requests, r => r.Method == "torrent-remove");
    }
    [Fact] public async Task A_daemon_without_labels_removes_any_torrent_with_the_hash() {
        var handler = new RpcHandler(15, Holding(new JsonObject { ["hashString"] = "ABC" }));
        Equal(TorrentRemoval.Removed, await new TransmissionClient(handler).RemoveAsync(Settings, "abc", deleteData: false));
        Single(handler.Requests, r => r.Method == "torrent-remove");
    }
    private sealed class StatusHandler(HttpStatusCode status, string body) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
    private sealed class FailingAddHandler : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var method = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["method"]!.GetValue<string>();
            var body = method == "session-get" ? """{"result":"success","arguments":{"rpc-version":17}}""" : """{"result":"invalid or corrupt torrent file","arguments":{}}""";
            return new HttpResponseMessage(OK) { Content = new StringContent(body) };
        }
    }
    [Fact] public async Task Listed_torrents_carry_connected_peers_ratio_and_seeding_time() {
        var handler = new RpcHandler(17, (method, _) => method switch { "torrent-get" => new JsonObject { ["torrents"] = new JsonArray(new JsonObject { ["hashString"] = "AAA", ["name"] = "a", ["percentDone"] = 1.0, ["isFinished"] = true, ["status"] = 6, ["labels"] = new JsonArray("maki"), ["peersConnected"] = 3, ["uploadRatio"] = 0.75, ["secondsSeeding"] = 600, }, new JsonObject {
                        ["hashString"] = "bbb", ["name"] = "b", ["percentDone"] = 1.0, ["status"] = 6,
                        ["labels"] = new JsonArray("maki"), ["peersConnected"] = 0, ["uploadRatio"] = -2, ["secondsSeeding"] = 0,
                    },
                    new JsonObject {
                        ["hashString"] = "ccc", ["name"] = "c", ["percentDone"] = 0.0, ["status"] = 4,
                        ["labels"] = new JsonArray("maki"), ["uploadRatio"] = -1,
                    }),
            },
            _ => null,
        });
        var torrents = await new TransmissionClient(handler).ListAsync(Settings);
        var a = torrents.Single(t => t.Hash == "aaa");
        Equal(3, a.Peers);
        Equal(0.75, a.Ratio);
        Equal(Mins(10), a.SeedingTime);
        Equal(double.PositiveInfinity, torrents.Single(t => t.Hash == "bbb").Ratio);
        var c = torrents.Single(t => t.Hash == "ccc");
        Null(c.Ratio);
        Null(c.Peers);
        Null(c.SeedingTime);
        False(c.IsHeld);
    }
    [Theory] [InlineData(true, 1.5, 1.5)]
    [InlineData(false, 1.5, null)]
    public async Task The_seed_ratio_limit_is_read_only_when_switched_on_and_there_is_no_time_limit(bool limited, double ratio, double? expected) {
        var handler = new RpcHandler(17, (method, args) => method == "session-get" && args["fields"]!.AsArray().Any(f => f!.GetValue<string>() == "seedRatioLimit") ? new JsonObject { ["seedRatioLimit"] = ratio, ["seedRatioLimited"] = limited } : null);
        Equal(new TorrentSeedLimits(expected, null), await new TransmissionClient(handler).GetSeedLimitsAsync(Settings));
    }
}
