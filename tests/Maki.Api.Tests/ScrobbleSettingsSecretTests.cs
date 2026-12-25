using Microsoft.EntityFrameworkCore;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class ScrobbleSettingsSecretTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private SettingsController Controller(int userId, bool admin = false, KavitaClient? kavita = null)
    {
        var db = _db.NewContext(userId);
        var current = new TestCurrentUser(
            userId, permissions: admin ? MakiPermission.Admin : MakiPermission.UseTrackers);
        return new SettingsController(
            localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(),
            settings: new SettingsService(_db.ScopeFactory()), naming: null!, flareSolverr: null!, indexers: null!,
            torrentClients: null!, kavita: kavita!, sourceRegistry: null!, sourceAvailability: null!,
            mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db, updateCheck: null!, currentUser: current,
            userSettings: new UserSettingsService(db, current),
            kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: _db.ScopeFactory(),
            logger: NullLogger<SettingsController>.Instance,
            scrobbleTokens: new ScrobbleTokenStore(_db.ScopeFactory()),
            mangaUpdates: new MangaUpdatesTracker(
                new NoHttpClientFactory(), new UserSettingsStoreService(_db.ScopeFactory()),
                new ScrobbleTokenStore(_db.ScopeFactory()), new ScrobbleTrackerOptions(),
                NullLogger<MangaUpdatesTracker>.Instance));
    }

    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    private static SettingsController.ScrobbleSettings Body(IActionResult result) =>
        Assert.IsType<SettingsController.ScrobbleSettings>(Assert.IsType<OkObjectResult>(result).Value);

    private static SettingsController.ScrobbleSettings Request(string? password, string? token = null, params string[] clear) =>
        new(null, null, null, null, token, null, null, "me@example.com", password, 30, false, null, ClearSecrets: clear);

    private static SettingsController.ScrobbleSettings MuRequest(string? username, string? password, params string[] clear) =>
        new(null, null, null, null, null, null, null, null, null, 30, false, null,
            MangaUpdatesUsername: username, MangaUpdatesPassword: password, ClearSecrets: clear);

    private async Task SeedMuTokenAsync(int userId, string service = "mangaupdates")
    {
        await new ScrobbleTokenStore(_db.ScopeFactory()).SaveAsync(new ScrobbleToken
        {
            UserId = userId, Service = service, AccessToken = "session", Username = "someone",
            ExpiresAt = DateTime.UtcNow.AddDays(30),
        });
    }

    private async Task<bool> HasTokenAsync(int userId, string service = "mangaupdates") =>
        await new ScrobbleTokenStore(_db.ScopeFactory()).GetAsync(userId, service) is not null;

    private static SettingsController.ScrobbleSettings AppRequest(
        string? aniListSecret, string? malSecret, params string[] clear) =>
        new("client", aniListSecret, "mal-client", malSecret, null, null, null, null, null, 30, false, null,
            ClearSecrets: clear);

    [Fact]
    public async Task Another_account_forgets_what_was_sent_to_the_one_before_and_a_new_password_does_not()
    {
        async Task<string[]> LeftAfterAsync(SettingsController.ScrobbleSettings request)
        {
            using (var seed = _db.NewContext())
            {
                seed.TrackerPushes.ExecuteDelete();
                seed.TrackerPushes.AddRange(new[] { "kitsu", "mangabaka", "mangaupdates" }.Select(s =>
                    new TrackerPush { UserId = 1, Service = s, RemoteId = "1", Chapter = 5 }));
                seed.SaveChanges();
            }

            await Controller(1).SetScrobble(request, CancellationToken.None);
            using var db = _db.NewContext();
            return [.. db.TrackerPushes.Select(p => p.Service).Order()];
        }

        await Controller(1).SetScrobble(Request("old", token: "first"), CancellationToken.None);
        await Controller(1).SetScrobble(MuRequest("reader", "old"), CancellationToken.None);

        Assert.Equal(["kitsu", "mangabaka", "mangaupdates"], await LeftAfterAsync(Request("new", token: "second")));
        Assert.Equal(["kitsu", "mangabaka", "mangaupdates"], await LeftAfterAsync(MuRequest("reader", "new")));
        Assert.Equal(["mangabaka", "mangaupdates"], await LeftAfterAsync(Request("new") with { KitsuEmail = "other@example.com" }));
        Assert.Equal(["kitsu", "mangabaka"], await LeftAfterAsync(MuRequest("other", "new")));
        Assert.Equal(["kitsu", "mangaupdates"], await LeftAfterAsync(MuRequest(null, null, "mangaBakaToken")));
    }

    private async Task<(int Rows, bool On)> MangaListAsync(int userId, string service)
    {
        using var db = _db.NewContext(userId);
        return (db.MangaListSignals.Count(x => x.Service == service),
            await UserSettingsStore.GetAsync(db, userId, SettingKeys.RecommendationsMangaListsSourceKey(service)) == "true");
    }

    private async Task StoreMangaListAsync(int userId, string service)
    {
        using var db = _db.NewContext(userId);
        db.MangaListSignals.Add(new MangaListSignal { UserId = userId, Service = service, RemoteId = "1", MangaBakaId = 7 });
        await UserSettingsStore.SetAsync(db, userId, SettingKeys.RecommendationsMangaListsSourceKey(service), "true");
        await db.SaveChangesAsync();
    }

    /// <summary>New details may open another account, and clearing them is how these three trackers are unlinked.</summary>
    [Theory]
    [InlineData("mangabaka")]
    [InlineData("kitsu")]
    [InlineData("mangaupdates")]
    public async Task Changed_details_forget_the_stored_manga_list_and_cleared_ones_switch_it_off(string service)
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        SettingsController.ScrobbleSettings Details(string? secret, params string[] clear) => service switch
        {
            "mangabaka" => Request(null, secret, clear),
            "kitsu" => Request(secret, null, clear),
            _ => MuRequest("me", secret, clear),
        };
        await Controller(userId).SetScrobble(Details("one"), default);
        await StoreMangaListAsync(userId, service);

        await Controller(userId).SetScrobble(Details("one"), default);
        await Controller(userId).SetScrobble(Details(null), default);
        Assert.Equal((1, true), await MangaListAsync(userId, service));

        await Controller(userId).SetScrobble(Details("two"), default);
        Assert.Equal((0, true), await MangaListAsync(userId, service));

        var secretName = service switch { "mangabaka" => "mangaBakaToken", "kitsu" => "kitsuPassword", _ => "mangaUpdatesPassword" };
        await Controller(userId).SetScrobble(Details(null, secretName), default);
        Assert.Equal((0, false), await MangaListAsync(userId, service));
    }

    [Fact]
    public async Task The_anilist_and_mal_client_secrets_are_never_returned_only_whether_one_is_set()
    {
        var userId = _db.SeedUser("admin", MakiPermission.Admin);

        var saved = Body(await Controller(userId, admin: true).SetScrobble(AppRequest("s3cret", null), default));
        var read = Body(await Controller(userId, admin: true).GetScrobble(default));

        Assert.Null(saved.AniListClientSecret);
        Assert.Null(read.AniListClientSecret);
        Assert.True(read.AniListClientSecretSet);
        Assert.False(read.MalClientSecretSet);
        Assert.Equal("client", read.AniListClientId);
    }

    [Fact]
    public async Task A_save_without_a_client_secret_keeps_the_stored_one_and_only_clear_secrets_removes_it()
    {
        var userId = _db.SeedUser("admin", MakiPermission.Admin);
        await Controller(userId, admin: true).SetScrobble(AppRequest("s3cret", "m4l"), default);

        await Controller(userId, admin: true).SetScrobble(AppRequest(null, null), default);
        await Controller(userId, admin: true).SetScrobble(AppRequest("", ""), default);
        var kept = Body(await Controller(userId, admin: true).GetScrobble(default));
        Assert.True(kept.AniListClientSecretSet);
        Assert.True(kept.MalClientSecretSet);

        await Controller(userId, admin: true).SetScrobble(AppRequest(null, null, "aniListClientSecret"), default);
        var cleared = Body(await Controller(userId, admin: true).GetScrobble(default));
        Assert.False(cleared.AniListClientSecretSet);
        Assert.True(cleared.MalClientSecretSet);
    }

    [Fact]
    public async Task A_non_admin_is_not_told_whether_client_secrets_are_set()
    {
        var adminId = _db.SeedUser("admin", MakiPermission.Admin);
        await Controller(adminId, admin: true).SetScrobble(AppRequest("s3cret", "m4l"), default);
        var readerId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var read = Body(await Controller(readerId).GetScrobble(default));

        Assert.False(read.AniListClientSecretSet);
        Assert.False(read.MalClientSecretSet);
    }

    [Fact]
    public async Task The_kitsu_password_is_never_returned_only_whether_one_is_set()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var saved = Body(await Controller(userId).SetScrobble(Request("hunter2"), default));
        var read = Body(await Controller(userId).GetScrobble(default));

        Assert.Null(saved.KitsuPassword);
        Assert.Null(read.KitsuPassword);
        Assert.True(read.KitsuPasswordSet);
    }

    // A password field typed in and erased again sends "", which used to wipe the stored password and
    // disconnect the tracker (bug hunt L29-04).
    [Fact]
    public async Task A_save_with_a_null_or_empty_password_keeps_the_stored_one_and_only_clear_secrets_removes_it()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        await Controller(userId).SetScrobble(Request("hunter2"), default);

        await Controller(userId).SetScrobble(Request(null), default);
        await Controller(userId).SetScrobble(Request(""), default);
        Assert.True(Body(await Controller(userId).GetScrobble(default)).KitsuPasswordSet);

        await Controller(userId).SetScrobble(Request(null, clear: "kitsuPassword"), default);
        Assert.False(Body(await Controller(userId).GetScrobble(default)).KitsuPasswordSet);
    }

    // A body without kitsuEmail used to delete the stored email and the Kitsu token (bug hunt L04-06).
    [Fact]
    public async Task A_save_without_a_kitsu_email_keeps_the_email_and_the_token()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        await Controller(userId).SetScrobble(Request("hunter2"), default);
        await SeedMuTokenAsync(userId, "kitsu");

        var saved = Body(await Controller(userId).SetScrobble(
            new(null, null, null, null, null, null, null, null, null, 30, false, null), default));

        Assert.Equal("me@example.com", saved.KitsuEmail);
        Assert.True(await HasTokenAsync(userId, "kitsu"));
    }

    [Fact]
    public async Task The_mangaupdates_password_is_never_returned_and_follows_the_secret_rules()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var saved = Body(await Controller(userId).SetScrobble(MuRequest("muuser", "hunter2"), default));
        Assert.Equal("muuser", saved.MangaUpdatesUsername);
        Assert.Null(saved.MangaUpdatesPassword);
        Assert.True(saved.MangaUpdatesPasswordSet);

        var untouched = Body(await Controller(userId).SetScrobble(MuRequest(null, null), default));
        Assert.Equal("muuser", untouched.MangaUpdatesUsername);
        Assert.True(untouched.MangaUpdatesPasswordSet);

        var kept = Body(await Controller(userId).SetScrobble(MuRequest("muuser", ""), default));
        Assert.True(kept.MangaUpdatesPasswordSet);

        var cleared = Body(await Controller(userId).SetScrobble(MuRequest("", null, "mangaUpdatesPassword"), default));
        Assert.Null(cleared.MangaUpdatesUsername);
        Assert.Null(cleared.MangaUpdatesPassword);
        Assert.False(cleared.MangaUpdatesPasswordSet);
    }

    [Fact]
    public async Task Changing_the_mangaupdates_credentials_drops_the_stored_session_token()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var other = _db.SeedUser("other", MakiPermission.UseTrackers);
        await Controller(userId).SetScrobble(MuRequest("muuser", "hunter2"), default);

        await SeedMuTokenAsync(userId);
        await SeedMuTokenAsync(other);
        await SeedMuTokenAsync(userId, "kitsu");

        // Same values again and a save that sends nothing: the session is still good.
        await Controller(userId).SetScrobble(MuRequest("muuser", "hunter2"), default);
        await Controller(userId).SetScrobble(MuRequest(null, null), default);
        Assert.True(await HasTokenAsync(userId));

        await Controller(userId).SetScrobble(MuRequest(null, "new-password"), default);
        Assert.False(await HasTokenAsync(userId));
        Assert.True(await HasTokenAsync(other));
        Assert.True(await HasTokenAsync(userId, "kitsu"));

        await SeedMuTokenAsync(userId);
        await Controller(userId).SetScrobble(MuRequest("renamed", null), default);
        Assert.False(await HasTokenAsync(userId));

        await SeedMuTokenAsync(userId);
        await Controller(userId).SetScrobble(MuRequest("", null), default);
        Assert.False(await HasTokenAsync(userId));
    }

    [Fact]
    public async Task Changing_the_kitsu_credentials_drops_the_stored_token()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        static SettingsController.ScrobbleSettings KitsuRequest(string? email, string? password) =>
            new(null, null, null, null, null, null, null, email, password, 30, false, null);
        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", "hunter2"), default);
        await SeedMuTokenAsync(userId, "kitsu");

        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", null), default);
        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", "hunter2"), default);
        Assert.True(await HasTokenAsync(userId, "kitsu"));

        await Controller(userId).SetScrobble(KitsuRequest("me@example.com", "new-password"), default);
        Assert.False(await HasTokenAsync(userId, "kitsu"));

        await SeedMuTokenAsync(userId, "kitsu");
        await Controller(userId).SetScrobble(KitsuRequest("other@example.com", null), default);
        Assert.False(await HasTokenAsync(userId, "kitsu"));
    }

    [Fact]
    public async Task The_mangabaka_token_is_never_returned_and_follows_the_same_secret_rules()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var saved = Body(await Controller(userId).SetScrobble(Request(null, "mb-secret"), default));
        Assert.Null(saved.MangaBakaToken);
        Assert.True(saved.MangaBakaTokenSet);

        await Controller(userId).SetScrobble(Request(null, null), default);
        await Controller(userId).SetScrobble(Request(null, ""), default);
        Assert.True(Body(await Controller(userId).GetScrobble(default)).MangaBakaTokenSet);

        await Controller(userId).SetScrobble(Request(null, null, "mangaBakaToken"), default);
        var read = Body(await Controller(userId).GetScrobble(default));
        Assert.False(read.MangaBakaTokenSet);
        Assert.Null(read.MangaBakaToken);
    }

    private sealed class FakeKavita : HttpMessageHandler, IHttpClientFactory
    {
        /// <summary>The library list as JSON, or null while Kavita is away.</summary>
        public string? Libraries { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Libraries is null)
            {
                throw new HttpRequestException("no route");
            }

            var body = request.RequestUri!.AbsolutePath.EndsWith("/libraries", StringComparison.Ordinal)
                ? Libraries
                : """{"token":"jwt"}""";
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task The_library_filter_keeps_the_last_names_while_kavita_is_away()
    {
        var userId = _db.SeedUser("admin", MakiPermission.Admin);
        var readerId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var settings = new SettingsService(_db.ScopeFactory());
        await settings.SetAsync(SettingKeys.KavitaUrl, "http://kavita.test");
        await settings.SetAsync(SettingKeys.KavitaApiKey, "key");
        await settings.SetAsync(SettingKeys.ScrobbleLibraryIds, "2");
        var kavita = new FakeKavita { Libraries = """[{"id":2,"name":"Manga"},{"id":5,"name":"Comics"}]""" };
        SettingsController Admin() => Controller(userId, admin: true, kavita: new KavitaClient(kavita));

        Assert.IsType<OkObjectResult>(await Admin().GetKavitaLibraries(default));
        kavita.Libraries = null;
        Assert.Equal(502, Assert.IsType<ObjectResult>(await Admin().GetKavitaLibraries(default)).StatusCode);

        Assert.Equal("Manga", Body(await Admin().GetScrobble(default)).LibraryNames!["2"]);
        Assert.Null(Body(await Controller(readerId).GetScrobble(default)).LibraryNames);

        // Gone from Kavita: the picked one keeps its name, the other is forgotten. A rename is followed.
        kavita.Libraries = """[{"id":7,"name":"Novels"}]""";
        await Admin().GetKavitaLibraries(default);
        var names = Body(await Admin().GetScrobble(default)).LibraryNames!;
        Assert.Equal(["2", "7"], names.Keys.Order());
        kavita.Libraries = """[{"id":2,"name":"Manga (new)"}]""";
        await Admin().GetKavitaLibraries(default);
        Assert.Equal("Manga (new)", Body(await Admin().GetScrobble(default)).LibraryNames!["2"]);
    }
}
