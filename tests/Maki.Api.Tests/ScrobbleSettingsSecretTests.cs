using Maki.Core.Scrobbling;
namespace Maki.Api.Tests;
public sealed class ScrobbleSettingsSecretTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private SettingsController Controller(int userId, bool admin = false) {
        var db = _db.NewContext(userId);
        var current = new TestCurrentUser(userId, permissions: admin ? MakiPermission.Admin : MakiPermission.UseTrackers);
        return new SettingsController(localizer: Loc, userLocales: LocaleRes, settings: new SettingsService(_db.ScopeFactory()), naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!, mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db, updateCheck: null!, currentUser: current,
            userSettings: new UserSettingsService(db, current),
            kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
            logger: NullLogger<SettingsController>.Instance,
            scrobbleTokens: new ScrobbleTokenStore(_db.ScopeFactory()),
            mangaUpdates: new MangaUpdatesTracker(new NoHttpClientFactory(), new UserSettingsStoreService(_db.ScopeFactory()), new ScrobbleTokenStore(_db.ScopeFactory()), new ScrobbleTrackerOptions(), NullLogger<MangaUpdatesTracker>.Instance));
    }
    private sealed class NoHttpClientFactory : IHttpClientFactory { public HttpClient CreateClient(string name) => throw new NotSupportedException(); }
    private static SettingsController.ScrobbleSettings Body(IActionResult result) => IsType<SettingsController.ScrobbleSettings>(IsType<OkObjectResult>(result).Value);
    private static SettingsController.ScrobbleSettings Request(string? password, string? token = null, params string[] clear) => new(null, null, null, null, token, null, null, "me@example.com", password, 30, false, null, ClearSecrets: clear);
    private static SettingsController.ScrobbleSettings MuRequest(string? username, string? password, params string[] clear) => new(null, null, null, null, null, null, null, null, null, 30, false, null, MangaUpdatesUsername: username, MangaUpdatesPassword: password, ClearSecrets: clear);
    private async Task SeedMuTokenAsync(int userId, string service = "mangaupdates") {
        await new ScrobbleTokenStore(_db.ScopeFactory()).SaveAsync(new ScrobbleToken { UserId = userId, Service = service, AccessToken = "session", Username = "someone", ExpiresAt = DateTime.UtcNow.AddDays(30), });
    }
    private async Task<bool> HasTokenAsync(int userId, string service = "mangaupdates") => await new ScrobbleTokenStore(_db.ScopeFactory()).GetAsync(userId, service) is not null;
    private static SettingsController.ScrobbleSettings AppRequest(string? aniListSecret, string? malSecret, params string[] clear) => new("client", aniListSecret, "mal-client", malSecret, null, null, null, null, null, 30, false, null, ClearSecrets: clear);
    [Fact] public async Task The_anilist_and_mal_client_secrets_are_never_returned_only_whether_one_is_set() {
        var userId = _db.SeedUser("admin", MakiPermission.Admin);
        var saved = Body(await Controller(userId, admin: true).SetScrobble(AppRequest("s3cret", null), default));
        var read = Body(await Controller(userId, admin: true).GetScrobble(default));
        Null(saved.AniListClientSecret);
        Null(read.AniListClientSecret);
        True(read.AniListClientSecretSet);
        False(read.MalClientSecretSet);
        Equal("client", read.AniListClientId);
    }
    [Fact] public async Task A_save_without_a_client_secret_keeps_the_stored_one_and_only_clear_secrets_removes_it() {
        var userId = _db.SeedUser("admin", MakiPermission.Admin);
        await Controller(userId, admin: true).SetScrobble(AppRequest("s3cret", "m4l"), default);
        await Controller(userId, admin: true).SetScrobble(AppRequest(null, null), default);
        await Controller(userId, admin: true).SetScrobble(AppRequest("", ""), default);
        var kept = Body(await Controller(userId, admin: true).GetScrobble(default));
        True(kept.AniListClientSecretSet);
        True(kept.MalClientSecretSet);
        await Controller(userId, admin: true).SetScrobble(AppRequest(null, null, "aniListClientSecret"), default);
        var cleared = Body(await Controller(userId, admin: true).GetScrobble(default));
        False(cleared.AniListClientSecretSet);
        True(cleared.MalClientSecretSet);
    }
    [Fact] public async Task A_non_admin_is_not_told_whether_client_secrets_are_set() {
        var adminId = _db.SeedUser("admin", MakiPermission.Admin);
        await Controller(adminId, admin: true).SetScrobble(AppRequest("s3cret", "m4l"), default);
        var readerId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var read = Body(await Controller(readerId).GetScrobble(default));
        False(read.AniListClientSecretSet);
        False(read.MalClientSecretSet);
    }
    [Fact] public async Task The_kitsu_password_is_never_returned_only_whether_one_is_set() {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var saved = Body(await Controller(userId).SetScrobble(Request("hunter2"), default));
        var read = Body(await Controller(userId).GetScrobble(default));
        Null(saved.KitsuPassword);
        Null(read.KitsuPassword);
        True(read.KitsuPasswordSet);
    }
    [Fact] public async Task A_save_with_a_null_or_empty_password_keeps_the_stored_one_and_only_clear_secrets_removes_it() {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        await Controller(userId).SetScrobble(Request("hunter2"), default);
        await Controller(userId).SetScrobble(Request(null), default);
        await Controller(userId).SetScrobble(Request(""), default);
        True(Body(await Controller(userId).GetScrobble(default)).KitsuPasswordSet);
        await Controller(userId).SetScrobble(Request(null, clear: "kitsuPassword"), default);
        False(Body(await Controller(userId).GetScrobble(default)).KitsuPasswordSet);
    }
    [Fact] public async Task A_save_without_a_kitsu_email_keeps_the_email_and_the_token() {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        await Controller(userId).SetScrobble(Request("hunter2"), default);
        await SeedMuTokenAsync(userId, "kitsu");
        var saved = Body(await Controller(userId).SetScrobble(new(null, null, null, null, null, null, null, null, null, 30, false, null), default));
        Equal("me@example.com", saved.KitsuEmail);
        True(await HasTokenAsync(userId, "kitsu"));
    }
    [Fact] public async Task The_mangaupdates_password_is_never_returned_and_follows_the_secret_rules() {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var saved = Body(await Controller(userId).SetScrobble(MuRequest("muuser", "hunter2"), default));
        Equal("muuser", saved.MangaUpdatesUsername);
        Null(saved.MangaUpdatesPassword);
        True(saved.MangaUpdatesPasswordSet);
        var untouched = Body(await Controller(userId).SetScrobble(MuRequest(null, null), default));
        Equal("muuser", untouched.MangaUpdatesUsername);
        True(untouched.MangaUpdatesPasswordSet);
        var kept = Body(await Controller(userId).SetScrobble(MuRequest("muuser", ""), default));
        True(kept.MangaUpdatesPasswordSet);
        var cleared = Body(await Controller(userId).SetScrobble(MuRequest("", null, "mangaUpdatesPassword"), default));
        Null(cleared.MangaUpdatesUsername);
        Null(cleared.MangaUpdatesPassword);
        False(cleared.MangaUpdatesPasswordSet);
    }
    [Fact] public async Task Changing_the_mangaupdates_credentials_drops_the_stored_session_token() {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var other = _db.SeedUser("other", MakiPermission.UseTrackers);
        await Controller(userId).SetScrobble(MuRequest("muuser", "hunter2"), default);
        await SeedMuTokenAsync(userId);
        await SeedMuTokenAsync(other);
        await SeedMuTokenAsync(userId, "kitsu");
        await Controller(userId).SetScrobble(MuRequest("muuser", "hunter2"), default);
        await Controller(userId).SetScrobble(MuRequest(null, null), default);
        True(await HasTokenAsync(userId));
        await Controller(userId).SetScrobble(MuRequest(null, "new-password"), default);
        False(await HasTokenAsync(userId));
        True(await HasTokenAsync(other));
        True(await HasTokenAsync(userId, "kitsu"));
        await SeedMuTokenAsync(userId);
        await Controller(userId).SetScrobble(MuRequest("renamed", null), default);
        False(await HasTokenAsync(userId));
        await SeedMuTokenAsync(userId);
        await Controller(userId).SetScrobble(MuRequest("", null), default);
        False(await HasTokenAsync(userId));
    }
    [Fact] public async Task Changing_the_kitsu_credentials_drops_the_stored_token() {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        static SettingsController.ScrobbleSettings KitsuRequest(string? email, string? password) => new(null, null, null, null, null, null, null, email, password, 30, false, null);
        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", "hunter2"), default);
        await SeedMuTokenAsync(userId, "kitsu");
        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", null), default);
        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", "hunter2"), default);
        True(await HasTokenAsync(userId, "kitsu"));
        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", "new-password"), default);
        False(await HasTokenAsync(userId, "kitsu"));
        await SeedMuTokenAsync(userId, "kitsu");
        await Controller(userId).SetScrobble(KitsuRequest("other@example.com", null), default);
        False(await HasTokenAsync(userId, "kitsu"));
    }
    [Fact] public async Task The_mangabaka_token_is_never_returned_and_follows_the_same_secret_rules() {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var saved = Body(await Controller(userId).SetScrobble(Request(null, "mb-secret"), default));
        Null(saved.MangaBakaToken);
        True(saved.MangaBakaTokenSet);
        await Controller(userId).SetScrobble(Request(null, null), default);
        await Controller(userId).SetScrobble(Request(null, ""), default);
        True(Body(await Controller(userId).GetScrobble(default)).MangaBakaTokenSet);
        await Controller(userId).SetScrobble(Request(null, null, "mangaBakaToken"), default);
        var read = Body(await Controller(userId).GetScrobble(default));
        False(read.MangaBakaTokenSet);
        Null(read.MangaBakaToken);
    }
}
