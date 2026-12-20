namespace Maki.Api.Tests;
public sealed class OpdsSettingsPasswordTests : IDisposable {
    private const string Password = "correct horse battery staple";
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private SettingsController Controller(int userId, MakiDbContext db, DateTimeOffset? sessionSignedInAt = null) => new(localizer: Loc, userLocales: LocaleRes, settings: null!, naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!,
        mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
        embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
        recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
        readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
        modelSwitcher: null!, db: db, updateCheck: null!, currentUser: new TestCurrentUser(userId),
        userSettings: new UserSettingsService(db, new TestCurrentUser(userId)),
        kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!, scopeFactory: null!,
        logger: NullLogger<SettingsController>.Instance) {
        ControllerContext = new ControllerContext {
            HttpContext = sessionSignedInAt is { } at ? TestSessions.SignedInAt(at) : new DefaultHttpContext(),
        },
    };
    private int SeedReader() => _db.SeedUser("reader", MakiPermission.UseOpds, configure: u => u.PasswordHash = IdentityTestKit.Hash(u, Password));
    private int LiveOpdsKeys(int userId) { return _db.Query(db => db.UserApiKeys.Count(k => k.UserId == userId && k.Scope == UserApiKeyScope.Opds && k.RevokedAt == null));}
    private static string CodeOf(IActionResult result) { var body = BadReq(result).Value!; return (string)body.GetType().GetProperty("code")!.GetValue(body)!; }
    [Fact] public async Task Enabling_without_the_password_mints_nothing_and_saves_nothing() {
        var userId = SeedReader();
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        Equal("error.account.incorrectPassword", CodeOf(await Controller(userId, db).SetOpds(new SettingsController.OpdsSettings(true, true), users, new TestSignInManager(users), new OidcRuntimeOptions(), default)));
        Equal(0, LiveOpdsKeys(userId));
        using var check = _db.NewContext();
        DoesNotContain(check.UserSettings, s => s.UserId == userId && s.Key == SettingKeys.OpdsEnabled);
    }
    [Fact] public async Task Enabling_with_the_password_mints_the_first_token() {
        var userId = SeedReader();
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        var result = await Controller(userId, db).SetOpds(new SettingsController.OpdsSettings(true, true, Password), users, new TestSignInManager(users), new OidcRuntimeOptions(), default);
        var body = IsType<SettingsController.OpdsSettingsResponse>(IsType<OkObjectResult>(result).Value);
        NotNull(body.FeedUrl);
        Equal(1, LiveOpdsKeys(userId));
    }
    [Fact] public async Task Toggling_progress_on_an_existing_token_needs_no_password() {
        var userId = SeedReader();
        _db.SeedApiKey(userId, UserApiKeyScope.Opds);
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        IsType<OkObjectResult>(await Controller(userId, db).SetOpds(new SettingsController.OpdsSettings(true, false), users, new TestSignInManager(users), new OidcRuntimeOptions(), default));
    }
    [Fact] public async Task A_passwordless_account_needs_a_recent_sign_in_to_mint_a_token() {
        var stale = _db.SeedUser("stale", MakiPermission.UseOpds);
        var fresh = _db.SeedUser("fresh", MakiPermission.UseOpds);
        foreach (var (userId, signedInAt, expected) in new[] { (stale, DateTimeOffset.UtcNow.AddHours(-2), false), (fresh, DateTimeOffset.UtcNow.AddMinutes(-2), true), }) {
            using var db = _db.NewContext(userId);
            var users = IdentityTestKit.UserManager(db);
            var result = await Controller(userId, db, signedInAt).SetOpds(new SettingsController.OpdsSettings(true, true), users, new TestSignInManager(users), new OidcRuntimeOptions(), default);
            if (expected) { IsType<OkObjectResult>(result); Equal(1, LiveOpdsKeys(userId)); }
            else { Equal(StatusCodes.Status403Forbidden, IsType<ObjectResult>(result).StatusCode); Equal(0, LiveOpdsKeys(userId)); }
        }
    }
    [Fact] public async Task Rotating_needs_the_password() {
        var userId = SeedReader();
        _db.SeedApiKey(userId, UserApiKeyScope.Opds);
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        var controller = Controller(userId, db);
        Equal("error.account.incorrectPassword", CodeOf(await controller.RotateOpdsToken(new ConfirmPasswordRequest("wrong password"), users, new TestSignInManager(users), new OidcRuntimeOptions(), default)));
        IsType<OkObjectResult>(await controller.RotateOpdsToken(new ConfirmPasswordRequest(Password), users, new TestSignInManager(users), new OidcRuntimeOptions(), default));
        Equal(1, LiveOpdsKeys(userId));
    }
}
