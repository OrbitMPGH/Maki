using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Security.Claims;
namespace Maki.Api.Tests;
public class AuthorizationTests {
    [Fact] public void AdminSatisfiesEveryPermission() {
        foreach (var permission in Enum.GetValues<MakiPermission>()) {
            True(MakiPermission.Admin.Grants(permission), $"Admin should grant {permission}");
        }
    }
    [Fact] public void NoneGrantsNothingButNone() { False(MakiPermission.None.Grants(MakiPermission.AddSeries)); False(MakiPermission.None.Grants(MakiPermission.Admin)); }
    [Fact] public void APermissionDoesNotImplyAnyOther() { var held = MakiPermission.UseOpds; True(held.Grants(MakiPermission.UseOpds)); False(held.Grants(MakiPermission.AddSeries)); False(held.Grants(MakiPermission.Admin)); False(held.Grants(MakiPermission.UseOpds | MakiPermission.Admin)); }
    [Fact] public void AllNonAdminIsEveryPermissionExceptAdmin() { False(MakiPermissions.AllNonAdmin.HasFlag(MakiPermission.Admin)); True(MakiPermissions.AllNonAdmin.Grants(MakiPermission.ImportLibrary)); False((MakiPermissions.AllNonAdmin & MakiPermission.Admin) != 0); }
    [Fact] public void ANewUsersDefaultsCannotWriteToTheSharedLibrary() {
        var defaults = MakiPermissions.DefaultForNewUser;
        False(defaults.Grants(MakiPermission.Admin));
        False(defaults.Grants(MakiPermission.AddSeries));
        False(defaults.Grants(MakiPermission.DeleteSeries));
        False(defaults.Grants(MakiPermission.DownloadChapters));
        False(defaults.Grants(MakiPermission.ManageTags));
    }
    [Fact] public void PermissionBitPositionsAreStable() {
        Equal(1, (int)MakiPermission.Admin);
        Equal(2, (int)MakiPermission.AddSeries);
        Equal(4, (int)MakiPermission.DeleteSeries);
        Equal(8, (int)MakiPermission.DownloadChapters);
        Equal(16, (int)MakiPermission.ManageDownloadQueue);
        Equal(32, (int)MakiPermission.ManageSources);
        Equal(64, (int)MakiPermission.EditMetadata);
        Equal(128, (int)MakiPermission.ManageTags);
        Equal(256, (int)MakiPermission.ChangeContentRating);
        Equal(512, (int)MakiPermission.UseTrackers);
        Equal(1024, (int)MakiPermission.UseOpds);
        Equal(2048, (int)MakiPermission.ImportLibrary);
    }
    [Fact] public void EveryPermissionHasAPolicy() {
        var options = new AuthorizationOptions();
        options.AddMakiPolicies();
        foreach (var permission in Enum.GetValues<MakiPermission>()) { if (permission == MakiPermission.None) continue; NotNull(options.GetPolicy(permission.ToString())); }
    }
    [Fact] public void TheFallbackPolicyRequiresAuthentication() { var options = new AuthorizationOptions(); options.AddMakiPolicies(); NotNull(options.FallbackPolicy); Contains(options.FallbackPolicy!.Requirements, r => r is DenyAnonymousAuthorizationRequirement); }
    private sealed class FakeCurrentUser(bool authenticated, MakiPermission permissions) : ICurrentUser {
        public bool IsAuthenticated { get; } = authenticated;
        public int UserId => 1;
        public string UserName => "test";
        public MakiPermission Permissions { get; } = permissions;
        public bool AllRootFolders => true;
        public IReadOnlySet<int> RootFolderIds => new HashSet<int>();
        public string MaxContentRating => "safe";
    }
    private static async Task<bool> Authorizes(ICurrentUser user, MakiPermission required) { var requirement = new PermissionRequirement(required); var context = new AuthorizationHandlerContext([requirement], new ClaimsPrincipal(), null); await new PermissionAuthorizationHandler(user).HandleAsync(context); return context.HasSucceeded; }
    [Fact] public async Task TheHandlerAllowsAHeldPermission() { True(await Authorizes(new FakeCurrentUser(true, MakiPermission.AddSeries), MakiPermission.AddSeries)); }
    [Fact] public async Task TheHandlerAllowsAnAdminAnything() { True(await Authorizes(new FakeCurrentUser(true, MakiPermission.Admin), MakiPermission.DeleteSeries)); }
    [Fact] public async Task TheHandlerRefusesAMissingPermission() { False(await Authorizes(new FakeCurrentUser(true, MakiPermission.UseOpds), MakiPermission.DeleteSeries)); }
    [Fact] public async Task TheHandlerRefusesAnUnauthenticatedCaller() { False(await Authorizes(new FakeCurrentUser(false, MakiPermission.Admin), MakiPermission.AddSeries)); }
    [Fact] public void GeneratedKeysAre256BitsOfHex() { var key = ApiKeyCrypto.Generate(); Equal(64, key.Length); True(key.All(Uri.IsHexDigit)); NotEqual(key, ApiKeyCrypto.Generate()); }
    [Fact] public void HashingIsStableAndDoesNotRevealTheKey() { var key = ApiKeyCrypto.Generate(); var hash = ApiKeyCrypto.Hash(key); Equal(hash, ApiKeyCrypto.Hash(key)); Equal(64, hash.Length); DoesNotContain(key, hash, OrdinalIgnoreCase); NotEqual(hash, ApiKeyCrypto.Hash(ApiKeyCrypto.Generate())); }
    [Fact] public void HashingIsCaseSensitive() { var key = ApiKeyCrypto.Generate(); NotEqual(ApiKeyCrypto.Hash(key), ApiKeyCrypto.Hash(key.ToUpperInvariant())); }
    [Fact] public void ThePrefixIsShortEnoughToBeUseless() { var key = ApiKeyCrypto.Generate(); var prefix = ApiKeyCrypto.Prefix(key); Equal(ApiKeyCrypto.PrefixLength, prefix.Length); StartsWith(prefix, key, Ordinal); }
    [Fact] public void AdminExpandsToEveryPermissionNameForTheClient() { var names = UserDtoMapper.Names(MakiPermission.Admin); Contains(nameof(MakiPermission.Admin), names); Contains(nameof(MakiPermission.DeleteSeries), names); Equal(Enum.GetValues<MakiPermission>().Length - 1, names.Count); }
    [Fact] public void NoneExpandsToNothing() { Empty(UserDtoMapper.Names(MakiPermission.None)); }
    [Fact] public async Task TheOnlyAdminIsTheLastAdmin() { using var db = new TestDb(); var adminId = db.SeedUser("admin", MakiPermission.Admin); db.SeedUser("reader", MakiPermission.UseOpds); True(await new AdminGuard(db.NewContext()).IsLastAdminAsync(adminId, default)); }
    [Fact] public async Task ASecondAdminMakesTheFirstDemotable() { using var db = new TestDb(); var firstId = db.SeedUser("admin", MakiPermission.Admin); db.SeedUser("admin2", MakiPermission.Admin); False(await new AdminGuard(db.NewContext()).IsLastAdminAsync(firstId, default)); }
    [Fact] public async Task ADisabledAdminIsNotAWayBackIn() { using var db = new TestDb(); var adminId = db.SeedUser("admin", MakiPermission.Admin); db.SeedUser("spare", MakiPermission.Admin, configure: u => u.Disabled = true); True(await new AdminGuard(db.NewContext()).IsLastAdminAsync(adminId, default)); }
    [Fact] public async Task AnUnclaimedAdminIsNotAWayBackIn() { using var db = new TestDb(); var adminId = db.SeedUser("admin", MakiPermission.Admin); db.SeedUser("placeholder", MakiPermission.Admin, configure: u => u.PendingSetup = true); True(await new AdminGuard(db.NewContext()).IsLastAdminAsync(adminId, default)); }
    private static async Task<IActionResult?> RunAntiforgeryFilter(string method, string? authenticationType, bool tokenValid = false, bool header = true) {
        var services = new ServiceCollection();
        services.AddAntiforgery();
        services.AddLogging();
        services.AddDataProtection();
        var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = provider };
        http.Request.Method = method;
        if (header) { http.Request.Headers[AntiforgeryCookieFilter.HeaderName] = "token"; }
        http.User = authenticationType is null ? new ClaimsPrincipal(new ClaimsIdentity()) : new ClaimsPrincipal(new ClaimsIdentity([], authenticationType));
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor(), new ModelStateDictionary()), []);
        var antiforgery = tokenValid ? new AlwaysValidAntiforgery() : provider.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
        await new AntiforgeryCookieFilter(Loc, antiforgery).OnAuthorizationAsync(context);
        return context.Result;
    }
    private sealed class AlwaysValidAntiforgery : Microsoft.AspNetCore.Antiforgery.IAntiforgery {
        public Microsoft.AspNetCore.Antiforgery.AntiforgeryTokenSet GetAndStoreTokens(HttpContext c) => new("r", "c", "f", "h");
        public Microsoft.AspNetCore.Antiforgery.AntiforgeryTokenSet GetTokens(HttpContext c) => new("r", "c", "f", "h");
        public Task<bool> IsRequestValidAsync(HttpContext c) => FromResult(true);
        public void SetCookieTokenAndHeader(HttpContext c) { }
        public Task ValidateRequestAsync(HttpContext c) => CompletedTask;
    }
    [Theory] [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    public async Task SafeMethodsNeedNoAntiforgeryToken(string method) { Null(await RunAntiforgeryFilter(method, IdentityConstants.ApplicationScheme)); }
    [Theory] [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task CookieAuthenticatedMutationsAreRejectedWithoutAToken(string method) { var result = await RunAntiforgeryFilter(method, IdentityConstants.ApplicationScheme); var bad = BadReq(result); Equal(StatusCodes.Status400BadRequest, bad.StatusCode); }
    [Fact] public async Task CookieAuthenticatedMutationsPassWithAValidToken() { Null(await RunAntiforgeryFilter("POST", IdentityConstants.ApplicationScheme, tokenValid: true)); }
    [Fact] public async Task ATokenThatDidNotArriveInTheHeaderIsRefused() { var result = await RunAntiforgeryFilter("POST", IdentityConstants.ApplicationScheme, tokenValid: true, header: false); BadReq(result); }
    [Fact] public async Task ApiKeyAuthenticatedMutationsNeedNoAntiforgeryToken() { Null(await RunAntiforgeryFilter("POST", AuthSchemes.ApiKey, header: false)); }
    [Fact] public async Task AnonymousMutationsNeedNoAntiforgeryToken() { Null(await RunAntiforgeryFilter("POST", authenticationType: null, header: false)); }
    [Fact] public async Task SecuritySettingsFallBackToSafeDefaults() {
        using var db = new TestDb();
        db.SetConfig();
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        False(options.RequireHttps);
        Empty(options.TrustedProxies);
        Equal(AuthRuntimeOptions.DefaultLockoutMaxAttempts, options.LockoutMaxAttempts);
        Equal(Mins(AuthRuntimeOptions.DefaultLockoutMinutes), options.LockoutDuration);
        Equal(Days(AuthRuntimeOptions.DefaultSessionDays), options.SessionLifetime);
    }
    [Theory] [InlineData("10.0.0.1")]
    [InlineData("172.18.0.0/16")]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.0/32")]
    [InlineData("fd00::/8")]
    [InlineData("::/128")]
    public void TrustedProxyEntriesThatApplyAreAccepted(string entry) { True(AuthRuntimeOptions.TryParseTrustedProxy(entry, out var proxy, out var network)); True(proxy is not null || network is not null); }
    [Theory] [InlineData("10.0.0.0/abc")]
    [InlineData("172.16.0.0/-1")]
    [InlineData("172.16.0.0/+8")]
    [InlineData("10.0.0.0/33")]
    [InlineData("fd00::/129")]
    [InlineData("not-an-address")]
    [InlineData("not-an-address/8")]
    [InlineData("172.16/12")]
    [InlineData("10")]
    public void TrustedProxyEntriesThatWouldNotApplyAreRefused(string entry) { False(AuthRuntimeOptions.TryParseTrustedProxy(entry, out _, out _)); }
    [Fact] public void TrustedProxyNetworkClearsHostBits() { True(AuthRuntimeOptions.TryParseTrustedProxy("172.18.5.9/16", out _, out var network)); Equal(System.Net.IPNetwork.Parse("172.18.0.0/16"), network); }
    [Fact] public async Task SecuritySettingsAreReadBack() {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthRequireHttps, "true"), (SettingKeys.AuthTrustedProxies, "10.0.0.1, 172.18.0.0/16"), (SettingKeys.AuthLockoutMaxAttempts, "3"), (SettingKeys.AuthLockoutMinutes, "60"), (SettingKeys.AuthSessionDays, "7"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        True(options.RequireHttps);
        Equal(["10.0.0.1", "172.18.0.0/16"], options.TrustedProxies);
        Equal(3, options.LockoutMaxAttempts);
        Equal(Mins(60), options.LockoutDuration);
        Equal(Days(7), options.SessionLifetime);
    }
    [Fact] public async Task ZeroLockoutAttemptsNeverLocksAnAccountThatAlreadyHadLockoutOn() {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "0"));
        var auth = new AuthRuntimeOptions();
        await auth.LoadAsync(db.NewContext());
        var identity = new IdentityOptions();
        AuthServiceCollectionExtensions.ApplyLockout(identity, auth);
        var userId = db.SeedUser("veteran", configure: u => u.LockoutEnabled = true);
        using var context = db.NewContext();
        var users = new UserManager<MakiUser>(new UserStore<MakiUser, IdentityRole<int>, MakiDbContext, int>(context), Options.Create(identity), IdentityTestKit.FastHasher, [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<MakiUser>>.Instance);
        var user = (await users.FindByIdAsync(userId.ToString()))!;
        for (var i = 0; i < 10; i++) { await users.AccessFailedAsync(user); }
        False(await users.IsLockedOutAsync(user));
    }
    [Fact] public async Task AnAccountCreatedWhileLockoutWasOffStillLocksOnceItIsBackOn() {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "0"));
        var off = new AuthRuntimeOptions();
        await off.LoadAsync(db.NewContext());
        var identity = new IdentityOptions();
        AuthServiceCollectionExtensions.ApplyLockout(identity, off);
        True(identity.Lockout.AllowedForNewUsers);
    }
    [Fact] public async Task StartupReEnablesLockoutOnAccountsAnOlderBuildCreatedWithItOff() {
        using var db = new TestDb();
        var userId = db.SeedUser("created-while-off", configure: u => u.LockoutEnabled = false);
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "3"));
        await new AuthRuntimeOptions().LoadAsync(db.NewContext());
        using var check = db.NewContext();
        True(check.Users.Single(u => u.Id == userId).LockoutEnabled);
    }
    [Fact] public async Task TheSecurityCardReadsStoredValuesThroughTheStartupClamp() {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "99999999"), (SettingKeys.AuthLockoutMinutes, "0"), (SettingKeys.AuthSessionDays, "99999999"));
        var controller = new SettingsController(localizer: Loc, userLocales: LocaleRes, settings: new SettingsService(db.ScopeFactory()), naming: null!, flareSolverr: null!, indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!,
            mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db.NewContext(), updateCheck: null!, currentUser: new TestCurrentUser(1),
            userSettings: null!, kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!,
            scopeFactory: null!, logger: NullLogger<SettingsController>.Instance);
        var result = await controller.GetSecurity(default);
        var body = IsType<SettingsController.SecuritySettings>(IsType<OkObjectResult>(result).Value);
        Equal(AuthRuntimeOptions.MaxLockoutMaxAttempts, body.LockoutMaxAttempts);
        Equal(AuthRuntimeOptions.DefaultLockoutMinutes, body.LockoutMinutes);
        Equal(AuthRuntimeOptions.MaxSessionDays, body.SessionDays);
    }
    [Fact] public async Task OversizedSecuritySettingsAreClampedSoStartupSurvives() {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "99999999"), (SettingKeys.AuthLockoutMinutes, "99999999"), (SettingKeys.AuthSessionDays, "99999999"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        Equal(AuthRuntimeOptions.MaxLockoutMaxAttempts, options.LockoutMaxAttempts);
        Equal(Mins(AuthRuntimeOptions.MaxLockoutMinutes), options.LockoutDuration);
        Equal(Days(AuthRuntimeOptions.MaxSessionDays), options.SessionLifetime);
    }
    [Fact] public async Task NonsenseSecuritySettingsFallBackRatherThanThrow() {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthLockoutMinutes, "not-a-number"), (SettingKeys.AuthSessionDays, "-5"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        Equal(Mins(AuthRuntimeOptions.DefaultLockoutMinutes), options.LockoutDuration);
        Equal(Days(AuthRuntimeOptions.DefaultSessionDays), options.SessionLifetime);
    }
    [Theory] [InlineData("http://192.168.1.129:8990", true)]
    [InlineData("https://maki.example.com", false)]
    [InlineData("http://localhost:5173", false)]
    [InlineData("http://[::1]:8990", false)]
    [InlineData("http://maki.localhost", false)]
    [InlineData(null, false)]
    [InlineData("null", false)]
    public void OnlyAPlainHttpNonLoopbackOriginDropsTheSecureCookie(string? origin, bool insecure) => Equal(insecure, AuthRuntimeOptions.IsInsecureOrigin(origin));
    [Theory] [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task HandBuiltCookiesAreSecureWhenHttpsIsRequiredEvenOverPlainHttp(bool requireHttps, bool requestIsHttps, bool expected) {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthRequireHttps, requireHttps ? "true" : "false"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        var services = new ServiceCollection().AddSingleton(options).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.IsHttps = requestIsHttps;
        Equal(expected, AuthRuntimeOptions.UseSecureCookie(context));
    }
    [Fact] public async Task LoginOverPlainHttpIsRefusedWhenHttpsIsRequired() {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthRequireHttps, "true"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        var controller = new AuthController(Loc, db.NewContext(), null!, null!, null!, null!, null!, null!, null!, null!, TimeProvider.System, NullLogger<AuthController>.Instance, null!) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        controller.Request.Headers.Origin = "http://192.168.1.129:8990";
        var result = await controller.Login(new LoginRequest("admin", "pw"), options, default);
        var bad = BadReq(result);
        Contains("error.auth.httpsRequired", JsonSerializer.Serialize(bad.Value));
    }
}
