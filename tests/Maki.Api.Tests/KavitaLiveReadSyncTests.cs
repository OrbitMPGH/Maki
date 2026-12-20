namespace Maki.Api.Tests;
public sealed class KavitaLiveReadSyncTests : IDisposable {
    private const int UserId = 1;
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private sealed class KavitaHandler(HttpStatusCode series) : HttpMessageHandler {
        public int SeriesCalls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("Plugin/authenticate")) {
                return Json("""{"token":"jwt"}""");
            }
            if (path.Contains("api/Series/") && !path.Contains("volumes")) {
                Interlocked.Increment(ref SeriesCalls);
                return series == OK ? Json("""{"id":10,"name":"Nobody","localizedName":null,"libraryId":1,"pages":10,"pagesRead":0}""") : FromResult(new HttpResponseMessage(series));
            }
            return FromResult(new HttpResponseMessage(NotFound));
        }
        private static Task<HttpResponseMessage> Json(string json) => FromResult(new HttpResponseMessage(OK) { Content = new StringContent(json, UTF8, "application/json"), });
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private (KavitaLiveReadSync Sync, KavitaReadImportService Import) Build(KavitaHandler handler) {
        var scopes = _db.ScopeFactory();
        var settings = new SettingsService(scopes);
        var kavita = new KavitaClient(new Factory(handler));
        var import = new KavitaReadImportService(scopes, settings, kavita, new ExternalReadSyncService(scopes), new VolumeBoundaryService(scopes), new KavitaUserResolver(scopes, settings), NullLogger<KavitaReadImportService>.Instance);
        var sync = new KavitaLiveReadSync(settings, null!, new KavitaUserResolver(scopes, settings), kavita, import, null!, NullLogger<KavitaLiveReadSync>.Instance) { Active = new KavitaLiveReadSync.Target("http://kavita.test", "key", UserId), Status = KavitaLiveStatus.Connected, };
        return (sync, import);
    }
    [Fact] public async Task A_failed_mark_is_retried_after_a_backoff_and_dropped_after_three_attempts() {
        _db.SeedUser();
        var handler = new KavitaHandler(InternalServerError);
        var (sync, _) = Build(handler);
        var now = DateTime.UtcNow;
        sync.Enqueue(10, now.AddMinutes(-1));
        await sync.FlushAsync(default, now);
        Equal(1, sync.PendingCount);
        Equal(1, handler.SeriesCalls);
        await sync.FlushAsync(default, now);
        Equal(1, handler.SeriesCalls);
        await sync.FlushAsync(default, now.AddSeconds(11));
        Equal(1, sync.PendingCount);
        Equal(2, handler.SeriesCalls);
        await sync.FlushAsync(default, now.AddSeconds(22));
        Equal(0, sync.PendingCount);
        Equal(3, handler.SeriesCalls);
    }
    [Fact] public async Task Events_survive_a_reconnect_window_and_flush_once_connected_again() {
        _db.SeedUser();
        var handler = new KavitaHandler(NotFound);
        var (sync, _) = Build(handler);
        var now = DateTime.UtcNow;
        sync.Status = KavitaLiveStatus.Connecting;
        sync.Enqueue(10, now.AddMinutes(-1));
        await sync.FlushAsync(default, now);
        Equal(1, sync.PendingCount);
        Equal(0, handler.SeriesCalls);
        sync.Status = KavitaLiveStatus.Connected;
        await sync.FlushAsync(default, now);
        Equal(0, sync.PendingCount);
        Equal(1, handler.SeriesCalls);
    }
    [Fact] public async Task A_kavita_series_with_no_local_match_is_not_looked_up_again_for_a_while() {
        _db.SeedUser();
        _db.SeedSeries("Something Else");
        var handler = new KavitaHandler(OK);
        var (_, import) = Build(handler);
        Null(await import.MarkSeriesAsync(UserId, "http://kavita.test", "key", 10, default));
        Null(await import.MarkSeriesAsync(UserId, "http://kavita.test", "key", 10, default));
        Equal(1, handler.SeriesCalls);
        True(import.IsKnownUnmatched(10));
    }
    [Fact]
    public async Task A_name_two_local_series_share_matches_neither() { _db.SeedUser(); _db.SeedSeries("Nobody"); _db.SeedSeries("NOBODY"); var (_, import) = Build(new KavitaHandler(OK)); Null(await import.MarkSeriesAsync(UserId, "http://kavita.test", "key", 10, default)); True(import.IsKnownUnmatched(10)); }
    [Fact] public async Task A_series_in_a_root_folder_the_kavita_user_cannot_see_is_not_matched() {
        _db.SeedUser();
        var restricted = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        _db.SeedSeries("Nobody");
        var (_, import) = Build(new KavitaHandler(OK));
        Null(await import.MarkSeriesAsync(restricted, "http://kavita.test", "key", 10, default));
    }
}
