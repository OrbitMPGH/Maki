namespace Maki.Core.Tests;
public class QBittorrentClientTests {
    private sealed class LoginHandler(HttpStatusCode status, string? body) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { var response = new HttpResponseMessage(status); if (body is not null) response.Content = new StringContent(body); return FromResult(response); }
    }
    private sealed class RecordingHandler : HttpMessageHandler {
        public List<string> Paths { get; } = [];
        public List<string> Bodies { get; } = [];
        public int Forbidden { get; set; }
        public string Torrents { get; set; } = "[]";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            if (request.RequestUri.AbsolutePath.EndsWith("/auth/login")) { return new HttpResponseMessage(NoContent); }
            var status = Forbidden-- > 0 ? HttpStatusCode.Forbidden : OK;
            return new HttpResponseMessage(status) { Content = new StringContent(Torrents) };
        }
    }
    private static TorrentClientSettings Settings(string username = "admin") => new(TorrentClientKind.QBittorrent, "http://qbt.test:8080", username, "secret", "maki");
    [Fact] public async Task A_changed_username_on_the_same_url_logs_in_again() { var handler = new RecordingHandler(); var client = new QBittorrentClient(handler); await client.ListAsync(Settings()); await client.ListAsync(Settings()); await client.ListAsync(Settings("other")); Equal(2, handler.Paths.Count(p => p.EndsWith("/auth/login"))); }
    [Fact] public async Task An_expired_session_logs_in_once_and_repeats_the_request() {
        var handler = new RecordingHandler { Forbidden = 1 };
        var client = new QBittorrentClient(handler);
        await client.ListAsync(Settings());
        Equal(["/api/v2/auth/login", "/api/v2/torrents/info", "/api/v2/auth/login", "/api/v2/torrents/info"], handler.Paths);
    }
    private static string OneTorrent(string category) => $$"""[{"hash":"abc","name":"n","state":"stalledUP","progress":1.0,"content_path":"/dl/n","added_on":1700000000,"category":"{{category}}"}]""";
    [Theory] [InlineData(true, "deleteFiles=true")]
    [InlineData(false, "deleteFiles=false")]
    public async Task Removing_a_torrent_in_makis_category_deletes_it_with_the_data_flag(bool deleteData, string flag) {
        var handler = new RecordingHandler { Torrents = OneTorrent("maki") };
        Equal(TorrentRemoval.Removed, await new QBittorrentClient(handler).RemoveAsync(Settings(), "abc", deleteData));
        var delete = handler.Paths.IndexOf("/api/v2/torrents/delete");
        True(delete >= 0);
        Equal("hashes=abc&" + flag, handler.Bodies[delete]);
    }
    [Fact] public async Task A_torrent_qbittorrent_does_not_have_is_absent_and_nothing_is_deleted() { var handler = new RecordingHandler(); var removal = await new QBittorrentClient(handler).RemoveAsync(Settings(), "abc", deleteData: true); Equal(TorrentRemoval.Absent, removal); DoesNotContain("/api/v2/torrents/delete", handler.Paths); }
    [Fact] public async Task A_torrent_the_user_moved_to_another_category_is_left_alone() {
        var handler = new RecordingHandler { Torrents = OneTorrent("keep-seeding") };
        Equal(TorrentRemoval.HeldOutsideLabel, await new QBittorrentClient(handler).RemoveAsync(Settings(), "abc", deleteData: true));
        DoesNotContain("/api/v2/torrents/delete", handler.Paths);
    }
    [Fact] public async Task Listed_torrents_are_normalised_and_only_a_healthy_finished_one_is_complete() {
        var handler = new RecordingHandler {
            Torrents = """
                [
                  {"hash":"ABCDEF","name":"done","state":"stalledUP","progress":1.0,"content_path":"/dl/done","save_path":"/dl","added_on":1700000000},
                  {"hash":"b","name":"missing","state":"missingFiles","progress":1.0,"content_path":"/dl/missing","save_path":"/dl","added_on":1700000000},
                  {"hash":"c","name":"checking","state":"checkingUP","progress":1.0,"content_path":"/dl/checking","save_path":"/dl","added_on":1700000000},
                  {"hash":"d","name":"half","state":"downloading","progress":0.5,"content_path":"/dl/half","save_path":"/dl","added_on":1700000000},
                  {"hash":"e","name":"moving","state":"moving","progress":1.0,"content_path":"/incomplete/moving","save_path":"/dl","added_on":1700000000}
                ]
                """
        };
        var torrents = await new QBittorrentClient(handler).ListAsync(Settings());
        Equal(["abcdef", "b", "c", "d", "e"], torrents.Select(t => t.Hash));
        Equal([true, false, false, false, false], torrents.Select(t => t.IsComplete));
        Equal([false, true, false, false, false], torrents.Select(t => t.IsErrored));
        Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), torrents[0].AddedAt);
        Equal("/dl/done", torrents[0].ContentPath);
    }
    [Fact] public async Task A_url_add_reports_no_hash() { Null(await new QBittorrentClient(new RecordingHandler()).AddAsync(Settings(), "http://indexer.test/1.torrent")); }
    private sealed class DuplicateHandler(string existing, bool legacy = false) : HttpMessageHandler {
        public string? LookedUp { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/torrents/info")) { LookedUp = request.RequestUri.Query; }
            var response = path.EndsWith("/auth/login") ? new HttpResponseMessage(NoContent) : path.EndsWith("/torrents/add") && legacy ? new HttpResponseMessage(OK) { Content = new StringContent("Fails.") }
                : path.EndsWith("/torrents/add") ? new HttpResponseMessage(Conflict) : new HttpResponseMessage(OK) { Content = new StringContent(existing) };
            return FromResult(response);
        }
    }
    private static string Existing(string category) => $$"""[{"hash":"abc","name":"x","state":"stalledUP","progress":1.0,"content_path":"/dl/x","added_on":1700000000,"category":"{{category}}"}]""";
    [Fact] public async Task A_duplicate_upload_in_makis_category_counts_as_added() { await new QBittorrentClient(new DuplicateHandler(Existing("maki"))).AddFileAsync(Settings(), [1, 2, 3], "abc"); }
    [Fact] public async Task A_duplicate_upload_in_another_category_fails_the_grab() { var ex = await ThrowsAsync<TorrentClientException>(() => new QBittorrentClient(new DuplicateHandler(Existing("manga"))).AddFileAsync(Settings(), [1, 2, 3], "abc")); Equal(TorrentClientFailure.HeldOutsideLabel, ex.Failure); }
    [Fact] public async Task A_refused_upload_the_client_does_not_have_is_rejected() { var ex = await ThrowsAsync<TorrentClientException>(() => new QBittorrentClient(new DuplicateHandler("[]")).AddFileAsync(Settings(), [1, 2, 3], "abc")); Equal(TorrentClientFailure.Rejected, ex.Failure); }
    private const string Base32Magnet = "magnet:?xt=urn:btih:AERUKZ4JVPG66AJDIVTYTK6N54ASGRLH&dn=x";
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task A_duplicate_magnet_in_makis_category_counts_as_added(bool legacy) { var handler = new DuplicateHandler(Existing("maki"), legacy); Null(await new QBittorrentClient(handler).AddAsync(Settings(), Base32Magnet)); Equal("?hashes=0123456789abcdef0123456789abcdef01234567", handler.LookedUp); }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task A_duplicate_magnet_in_another_category_fails_the_grab(bool legacy) { var ex = await ThrowsAsync<TorrentClientException>(() => new QBittorrentClient(new DuplicateHandler(Existing("manga"), legacy)).AddAsync(Settings(), Base32Magnet)); Equal(TorrentClientFailure.HeldOutsideLabel, ex.Failure); }
    [Fact] public async Task A_refused_magnet_the_client_does_not_have_is_rejected() { var ex = await ThrowsAsync<TorrentClientException>(() => new QBittorrentClient(new DuplicateHandler("[]")).AddAsync(Settings(), Base32Magnet)); Equal(TorrentClientFailure.Rejected, ex.Failure); }
    [Fact] public async Task A_refused_url_has_no_hash_to_look_up_and_is_rejected() {
        var handler = new DuplicateHandler(Existing("maki"), legacy: true);
        var ex = await ThrowsAsync<TorrentClientException>(() => new QBittorrentClient(handler).AddAsync(Settings(), "http://indexer.test/1.torrent"));
        Equal(TorrentClientFailure.Rejected, ex.Failure);
        Null(handler.LookedUp);
    }
    [Fact] public async Task An_unreachable_client_fails_as_unreachable() { var ex = await ThrowsAsync<TorrentClientException>(() => new QBittorrentClient(new LoginHandler(InternalServerError, null)).PingAsync(Settings())); Equal(TorrentClientFailure.Unreachable, ex.Failure); }
    private static Task PingAsync(HttpStatusCode status, string? body) => new QBittorrentClient(new LoginHandler(status, body)).PingAsync(Settings());
    [Fact] public async Task A_qbittorrent_4_ok_body_succeeds() { await PingAsync(OK, "Ok."); }
    [Theory] [InlineData(OK, "Fails.")]
    [InlineData(OK, "")]
    [InlineData(Unauthorized, null)]
    [InlineData(HttpStatusCode.Forbidden, "Your IP address has been banned")]
    public async Task A_rejected_login_fails(HttpStatusCode status, string? body) { var ex = await ThrowsAsync<TorrentClientException>(() => PingAsync(status, body)); Equal(TorrentClientFailure.LoginFailed, ex.Failure); }
    [Fact] public async Task Listed_torrents_carry_connected_peers_ratio_and_seeding_time() {
        var handler = new RecordingHandler {
            Torrents = """
                [{"hash":"AAA","name":"seeding","state":"stalledUP","progress":1.0,"content_path":"/dl/a","added_on":1700000000,
                  "category":"maki","ratio":1.25,"seeding_time":5400,"num_seeds":0,"num_leechs":2},
                 {"hash":"bbb","name":"magnet","state":"metaDL","progress":0,"content_path":"/dl/b","added_on":1700000000,
                  "category":"maki","ratio":0,"seeding_time":0,"num_seeds":0,"num_leechs":0},
                 {"hash":"ccc","name":"old","state":"downloading","progress":0.5,"content_path":"/dl/c","added_on":1700000000,
                  "category":"maki"}]
                """,
        };
        var torrents = await new QBittorrentClient(handler).ListAsync(Settings());
        var seeding = torrents.Single(t => t.Hash == "aaa");
        Equal(2, seeding.Peers);
        Equal(1.25, seeding.Ratio);
        Equal(Mins(90), seeding.SeedingTime);
        var magnet = torrents.Single(t => t.Hash == "bbb");
        False(magnet.IsHeld);
        Equal(0, magnet.Peers);
        var old = torrents.Single(t => t.Hash == "ccc");
        Null(old.Peers);
        Null(old.Ratio);
        Null(old.SeedingTime);
    }
    [Theory] [InlineData("""{"max_ratio_enabled":true,"max_ratio":2,"max_seeding_time_enabled":true,"max_seeding_time":1440}""", 2.0, 1440)]
    [InlineData("""{"max_ratio_enabled":false,"max_ratio":2,"max_seeding_time_enabled":true,"max_seeding_time":60}""", null, 60)]
    [InlineData("""{"max_ratio_enabled":true,"max_ratio":-1,"max_seeding_time_enabled":false,"max_seeding_time":-1}""", null, null)]
    public async Task Seed_limits_come_from_the_switched_on_preferences(string preferences, double? ratio, int? minutes) {
        var handler = new RecordingHandler { Torrents = preferences };
        Equal(new TorrentSeedLimits(ratio, minutes), await new QBittorrentClient(handler).GetSeedLimitsAsync(Settings()));
        Contains("/api/v2/app/preferences", handler.Paths);
    }
}
