using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Core.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class ScrobbleControllerMatchTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private ScrobbleController Controller(int userId) => Controller(userId, NewService());

    private ScrobbleController Controller(int userId, ScrobbleService service, bool authenticated = true)
    {
        var tokens = new ScrobbleTokenStore(_db.ScopeFactory());
        var db = _db.NewContext(userId);
        var currentUser = new TestCurrentUser(
            userId, permissions: MakiPermission.UseTrackers, authenticated: authenticated);
        return new ScrobbleController(
            new TestLocalizer(), service, animeSources: null!, tokens, settings: null!,
            new UserSettingsService(db, currentUser), db, currentUser, schedulerFactory: null!,
            NullLogger<ScrobbleController>.Instance);
    }

    private ScrobbleService NewService(IHttpClientFactory? httpFactory = null)
    {
        var http = httpFactory ?? new NoHttpClientFactory();
        var appSettings = new FakeAppSettings();
        var tokens = new ScrobbleTokenStore(_db.ScopeFactory());
        var userSettings = new UserSettingsStoreService(_db.ScopeFactory());
        var options = new ScrobbleTrackerOptions();
        return new ScrobbleService(
            _db.ScopeFactory(), settings: null!, userSettings, kavitaUser: null!, kavita: null!,
            volumeBoundaries: null!,
            anilist: new AniListTracker(http, appSettings, tokens, options, NullLogger<AniListTracker>.Instance),
            mal: new MalTracker(http, appSettings, tokens, options, NullLogger<MalTracker>.Instance),
            mangaBaka: new MangaBakaTracker(
                http, userSettings, tokens, options, NullLogger<MangaBakaTracker>.Instance),
            kitsu: new KitsuTracker(
                http, appSettings, userSettings, tokens, options, NullLogger<KitsuTracker>.Instance),
            mangaUpdates: new MangaUpdatesTracker(
                http, userSettings, tokens, options, NullLogger<MangaUpdatesTracker>.Instance),
            logger: NullLogger<ScrobbleService>.Instance);
    }

    /// <summary>An expired sign-in is one that stopped working; none at all was never set up.</summary>
    [Fact]
    public async Task ASignInCountsAsSavedOnlyForTheReaderWhoHasOne()
    {
        var service = NewService();
        var anilist = service.Trackers.Single(t => t.Name == "anilist");
        await new ScrobbleTokenStore(_db.ScopeFactory()).SaveAsync(new ScrobbleToken
        {
            UserId = 1, Service = "anilist", AccessToken = "expired", ExpiresAt = DateTime.UtcNow.AddDays(-1),
        });

        Assert.True(await Controller(1, service).SavedDetailsAsync(anilist, default));
        Assert.False(await Controller(2, service).SavedDetailsAsync(anilist, default));

        var kitsu = service.Trackers.Single(t => t.Name == "kitsu");
        _db.SetUserConfig(1, (SettingKeys.ScrobbleKitsuEmail, "reader@example.test"), (SettingKeys.ScrobbleKitsuPassword, "x"));
        Assert.True(await Controller(1, service).SavedDetailsAsync(kitsu, default));
        Assert.False(await Controller(2, service).SavedDetailsAsync(kitsu, default));
    }

    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    private sealed class FailingHttpClientFactory(string message) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FailingHandler(message));

        private sealed class FailingHandler(string message) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                throw new HttpRequestException(message);
        }
    }

    private string? MappedRemoteId(int userId, string service)
    {
        using var db = _db.NewContext(userId);
        return db.ScrobbleMappings.AsNoTracking()
            .Where(m => m.UserId == userId && m.Service == service)
            .Select(m => m.RemoteId)
            .SingleOrDefault();
    }

    private string? UserSetting(int userId, string key)
    {
        using var db = _db.NewContext(userId);
        return db.UserSettings.AsNoTracking().Where(s => s.UserId == userId && s.Key == key)
            .Select(s => s.Value).SingleOrDefault();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_oauth_callback_from_another_account_never_exchanges_the_code(bool signedIn)
    {
        var starter = _db.SeedUser("starter", MakiPermission.UseTrackers);
        var other = _db.SeedUser("other", MakiPermission.UseTrackers);
        var service = NewService();
        var session = service.StartOAuthSession(starter, "anilist", "http://maki/api/v1/scrobble/oauth/anilist");

        // The http factory throws if asked for a client, so reaching the exchange would fail the test.
        var result = await Controller(signedIn ? other : 0, service, authenticated: signedIn)
            .OAuthCallback("anilist", "code", session.State, default);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/scrobble?error=userMismatch", redirect.Url);
    }

    [Fact]
    public async Task An_oauth_callback_without_a_code_redirects_with_the_cancelled_code()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var result = await Controller(userId).OAuthCallback("anilist", code: null, state: "state", default);

        Assert.Equal("/scrobble?error=cancelled", Assert.IsType<RedirectResult>(result).Url);
    }

    [Fact]
    public async Task An_oauth_callback_with_an_unknown_state_redirects_with_the_state_code()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var result = await Controller(userId).OAuthCallback("anilist", "code", "not-a-session", default);

        Assert.Equal("/scrobble?error=stateMismatch", Assert.IsType<RedirectResult>(result).Url);
    }

    [Fact]
    public async Task A_failed_code_exchange_redirects_with_a_code_and_never_the_tracker_message()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        var service = NewService(new FailingHttpClientFactory("Your account is locked, visit evil.example"));
        var session = service.StartOAuthSession(userId, "anilist", "http://maki/api/v1/scrobble/oauth/anilist");

        var result = await Controller(userId, service).OAuthCallback("anilist", "code", session.State, default);

        Assert.Equal("/scrobble?error=exchangeFailed", Assert.IsType<RedirectResult>(result).Url);
    }

    [Fact]
    public async Task Turning_so_far_sync_on_skips_a_tracker_with_rating_sync_off()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        await new UserSettingsStoreService(_db.ScopeFactory())
            .SetAsync(userId, SettingKeys.ScrobbleRatingsKey("anilist"), "false");

        await Controller(userId).SetSoFarSync(new(["anilist", "mangabaka"], Enabled: true), default);

        // Left unset, so AniList still gets the question once its rating sync is back on.
        Assert.Null(UserSetting(userId, SettingKeys.ScrobbleSoFarKey("anilist")));
        Assert.Equal("true", UserSetting(userId, SettingKeys.ScrobbleSoFarKey("mangabaka")));
    }

    [Fact]
    public async Task Turning_so_far_sync_off_is_stored_whatever_rating_sync_says()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);
        await new UserSettingsStoreService(_db.ScopeFactory())
            .SetAsync(userId, SettingKeys.ScrobbleRatingsKey("anilist"), "false");

        await Controller(userId).SetSoFarSync(new(["anilist"], Enabled: false), default);

        Assert.Equal("false", UserSetting(userId, SettingKeys.ScrobbleSoFarKey("anilist")));
    }

    [Theory]
    [InlineData("pb8uwds", "pb8uwds")]
    [InlineData("PB8UWDS", "pb8uwds")]
    [InlineData("https://www.mangaupdates.com/series/pb8uwds/one-piece", "pb8uwds")]
    [InlineData("6028577", "6028577")]
    public async Task A_mangaupdates_slug_or_url_is_saved_lowercase(string input, string expected)
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var result = await Controller(userId).Match(new(7, "mangaupdates", input), default);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(expected, MappedRemoteId(userId, "mangaupdates"));
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("602857")]
    [InlineData("https://www.mangaupdates.com/series.html?id=12345")]
    [InlineData("not a slug!")]
    [InlineData("")]
    public async Task A_legacy_numeric_id_or_junk_is_refused_for_mangaupdates(string input)
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        var result = await Controller(userId).Match(new(7, "mangaupdates", input), default);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("error.scrobble.invalidMangaUpdatesId", bad.Value!.ToString());
        Assert.Null(MappedRemoteId(userId, "mangaupdates"));
    }

    [Fact]
    public async Task Other_services_keep_the_digits_rule()
    {
        var userId = _db.SeedUser("reader", MakiPermission.UseTrackers);

        Assert.IsType<OkObjectResult>(await Controller(userId).Match(new(7, "anilist", "30013"), default));
        Assert.Equal("30013", MappedRemoteId(userId, "anilist"));

        var bad = Assert.IsType<BadRequestObjectResult>(
            await Controller(userId).Match(new(8, "anilist", "pb8uwds"), default));
        Assert.Contains("error.scrobble.invalidRemoteId", bad.Value!.ToString());
    }
}
