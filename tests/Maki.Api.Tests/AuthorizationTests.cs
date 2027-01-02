using Maki.Api.Auth;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Security.Claims;

namespace Maki.Api.Tests;

/// <summary>
/// The authorization decisions themselves — the permission model, the CSRF filter, the last-admin
/// guard and the credential hashing. These are the rules a mistake in would silently widen access, so
/// each is exercised directly rather than through a controller.
/// </summary>
public class AuthorizationTests
{
    // ---- the permission model ----

    [Fact]
    public void AdminSatisfiesEveryPermission()
    {
        // The reason nothing may test permissions with a bare HasFlag: an admin holds only the Admin
        // bit, so a direct flag check against AddSeries would refuse the one account that certainly
        // may add series.
        foreach (var permission in Enum.GetValues<MakiPermission>())
        {
            Assert.True(MakiPermission.Admin.Grants(permission), $"Admin should grant {permission}");
        }
    }

    [Fact]
    public void NoneGrantsNothingButNone()
    {
        Assert.False(MakiPermission.None.Grants(MakiPermission.AddSeries));
        Assert.False(MakiPermission.None.Grants(MakiPermission.Admin));
    }

    [Fact]
    public void APermissionDoesNotImplyAnyOther()
    {
        var held = MakiPermission.UseOpds;

        Assert.True(held.Grants(MakiPermission.UseOpds));
        Assert.False(held.Grants(MakiPermission.AddSeries));
        Assert.False(held.Grants(MakiPermission.Admin));
        // Especially not the reverse implication: holding a permission must never confer admin.
        Assert.False(held.Grants(MakiPermission.UseOpds | MakiPermission.Admin));
    }

    [Fact]
    public void AllNonAdminIsEveryPermissionExceptAdmin()
    {
        Assert.False(MakiPermissions.AllNonAdmin.HasFlag(MakiPermission.Admin));
        Assert.True(MakiPermissions.AllNonAdmin.Grants(MakiPermission.ImportLibrary));
        // Grants() would answer true for Admin if the Admin bit had leaked in, so test the bit itself.
        Assert.False((MakiPermissions.AllNonAdmin & MakiPermission.Admin) != 0);
    }

    [Fact]
    public void ANewUsersDefaultsCannotWriteToTheSharedLibrary()
    {
        var defaults = MakiPermissions.DefaultForNewUser;

        Assert.False(defaults.Grants(MakiPermission.Admin));
        Assert.False(defaults.Grants(MakiPermission.AddSeries));
        Assert.False(defaults.Grants(MakiPermission.DeleteSeries));
        Assert.False(defaults.Grants(MakiPermission.DownloadChapters));
        Assert.False(defaults.Grants(MakiPermission.ManageTags));
    }

    [Fact]
    public void PermissionBitPositionsAreStable()
    {
        // These values are persisted in AspNetUsers.Permissions. Renumbering a member silently
        // re-grants a different permission to every existing account.
        Assert.Equal(1, (int)MakiPermission.Admin);
        Assert.Equal(2, (int)MakiPermission.AddSeries);
        Assert.Equal(4, (int)MakiPermission.DeleteSeries);
        Assert.Equal(8, (int)MakiPermission.DownloadChapters);
        Assert.Equal(16, (int)MakiPermission.ManageDownloadQueue);
        Assert.Equal(32, (int)MakiPermission.ManageSources);
        Assert.Equal(64, (int)MakiPermission.EditMetadata);
        Assert.Equal(128, (int)MakiPermission.ManageTags);
        Assert.Equal(256, (int)MakiPermission.ChangeContentRating);
        Assert.Equal(512, (int)MakiPermission.UseTrackers);
        Assert.Equal(1024, (int)MakiPermission.UseOpds);
        Assert.Equal(2048, (int)MakiPermission.ImportLibrary);
    }

    // ---- policies ----

    [Fact]
    public void EveryPermissionHasAPolicy()
    {
        var options = new AuthorizationOptions();
        options.AddMakiPolicies();

        foreach (var permission in Enum.GetValues<MakiPermission>())
        {
            if (permission == MakiPermission.None) continue;
            Assert.NotNull(options.GetPolicy(permission.ToString()));
        }
    }

    [Fact]
    public void TheFallbackPolicyRequiresAuthentication()
    {
        var options = new AuthorizationOptions();
        options.AddMakiPolicies();

        // This is what makes a newly added controller protected by default rather than wide open.
        Assert.NotNull(options.FallbackPolicy);
        Assert.Contains(
            options.FallbackPolicy!.Requirements,
            r => r is DenyAnonymousAuthorizationRequirement);
    }

    // ---- the permission handler ----

    private sealed class FakeCurrentUser(bool authenticated, MakiPermission permissions) : ICurrentUser
    {
        public bool IsAuthenticated { get; } = authenticated;
        public int UserId => 1;
        public string UserName => "test";
        public MakiPermission Permissions { get; } = permissions;
        public bool AllRootFolders => true;
        public IReadOnlySet<int> RootFolderIds => new HashSet<int>();
        public string MaxContentRating => "safe";
    }

    private static async Task<bool> Authorizes(ICurrentUser user, MakiPermission required)
    {
        var requirement = new PermissionRequirement(required);
        var context = new AuthorizationHandlerContext([requirement], new ClaimsPrincipal(), null);
        await new PermissionAuthorizationHandler(user).HandleAsync(context);
        return context.HasSucceeded;
    }

    [Fact]
    public async Task TheHandlerAllowsAHeldPermission()
    {
        Assert.True(await Authorizes(
            new FakeCurrentUser(true, MakiPermission.AddSeries), MakiPermission.AddSeries));
    }

    [Theory]
    [InlineData(MakiPermission.AddSeries, true)]
    [InlineData(MakiPermission.ImportLibrary, true)]
    [InlineData(MakiPermission.EditMetadata, true)]
    [InlineData(MakiPermission.Admin, true)]
    [InlineData(MakiPermission.UseOpds | MakiPermission.DeleteSeries, false)]
    public async Task AnyWorkThatStartsWithARootFolderMayListThem(MakiPermission held, bool allowed)
    {
        var options = new AuthorizationOptions();
        options.AddMakiPolicies();
        var context = new AuthorizationHandlerContext(
            options.GetPolicy(Policies.PickRootFolder)!.Requirements, new ClaimsPrincipal(), null);

        await new PermissionAuthorizationHandler(new FakeCurrentUser(true, held)).HandleAsync(context);

        Assert.Equal(allowed, context.HasSucceeded);
        Assert.Equal(allowed, held.MayPickRootFolder());
    }

    [Fact]
    public async Task TheHandlerAllowsAnAdminAnything()
    {
        Assert.True(await Authorizes(
            new FakeCurrentUser(true, MakiPermission.Admin), MakiPermission.DeleteSeries));
    }

    [Fact]
    public async Task TheHandlerRefusesAMissingPermission()
    {
        Assert.False(await Authorizes(
            new FakeCurrentUser(true, MakiPermission.UseOpds), MakiPermission.DeleteSeries));
    }

    [Fact]
    public async Task TheHandlerRefusesAnUnauthenticatedCaller()
    {
        // Belt and braces behind the fallback policy: even a principal carrying every permission is
        // refused if the request was never authenticated.
        Assert.False(await Authorizes(
            new FakeCurrentUser(false, MakiPermission.Admin), MakiPermission.AddSeries));
    }

    // ---- API key hashing ----

    [Fact]
    public void GeneratedKeysAre256BitsOfHex()
    {
        var key = ApiKeyCrypto.Generate();

        Assert.Equal(64, key.Length);
        Assert.True(key.All(Uri.IsHexDigit));
        Assert.NotEqual(key, ApiKeyCrypto.Generate());
    }

    [Fact]
    public void HashingIsStableAndDoesNotRevealTheKey()
    {
        var key = ApiKeyCrypto.Generate();
        var hash = ApiKeyCrypto.Hash(key);

        // Stable, because it is the lookup index.
        Assert.Equal(hash, ApiKeyCrypto.Hash(key));
        Assert.Equal(64, hash.Length);
        Assert.DoesNotContain(key, hash, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(hash, ApiKeyCrypto.Hash(ApiKeyCrypto.Generate()));
    }

    [Fact]
    public void HashingIsCaseSensitive()
    {
        var key = ApiKeyCrypto.Generate();
        Assert.NotEqual(ApiKeyCrypto.Hash(key), ApiKeyCrypto.Hash(key.ToUpperInvariant()));
    }

    [Fact]
    public void ThePrefixIsShortEnoughToBeUseless()
    {
        var key = ApiKeyCrypto.Generate();
        var prefix = ApiKeyCrypto.Prefix(key);

        Assert.Equal(ApiKeyCrypto.PrefixLength, prefix.Length);
        Assert.StartsWith(prefix, key, StringComparison.Ordinal);
    }

    // ---- permission names sent to the client ----

    [Fact]
    public void AdminExpandsToEveryPermissionNameForTheClient()
    {
        var names = UserDtoMapper.Names(MakiPermission.Admin);

        // Expanded server-side so the client never has to reimplement "Admin implies everything";
        // getting that wrong in the UI greys out controls for the one account that may use them.
        Assert.Contains(nameof(MakiPermission.Admin), names);
        Assert.Contains(nameof(MakiPermission.DeleteSeries), names);
        Assert.Equal(Enum.GetValues<MakiPermission>().Length - 1, names.Count);
    }

    [Fact]
    public void NoneExpandsToNothing()
    {
        Assert.Empty(UserDtoMapper.Names(MakiPermission.None));
    }

    // ---- the last-admin guard ----

    [Fact]
    public async Task TheOnlyAdminIsTheLastAdmin()
    {
        using var db = new TestDb();
        var adminId = db.SeedUser("admin", MakiPermission.Admin);
        db.SeedUser("reader", MakiPermission.UseOpds);

        Assert.True(await new AdminGuard(db.NewContext()).IsLastAdminAsync(adminId, default));
    }

    [Fact]
    public async Task ASecondAdminMakesTheFirstDemotable()
    {
        using var db = new TestDb();
        var firstId = db.SeedUser("admin", MakiPermission.Admin);
        db.SeedUser("admin2", MakiPermission.Admin);

        Assert.False(await new AdminGuard(db.NewContext()).IsLastAdminAsync(firstId, default));
    }

    [Fact]
    public async Task ADisabledAdminIsNotAWayBackIn()
    {
        using var db = new TestDb();
        var adminId = db.SeedUser("admin", MakiPermission.Admin);
        db.SeedUser("spare", MakiPermission.Admin, configure: u => u.Disabled = true);

        // Counting an account that cannot sign in would let the real admin demote themselves and lock
        // the instance out of its own settings permanently.
        Assert.True(await new AdminGuard(db.NewContext()).IsLastAdminAsync(adminId, default));
    }

    [Fact]
    public async Task AnUnclaimedAdminIsNotAWayBackIn()
    {
        using var db = new TestDb();
        var adminId = db.SeedUser("admin", MakiPermission.Admin);
        db.SeedUser("placeholder", MakiPermission.Admin, configure: u => u.PendingSetup = true);

        Assert.True(await new AdminGuard(db.NewContext()).IsLastAdminAsync(adminId, default));
    }

    // ---- CSRF ----

    private static async Task<IActionResult?> RunAntiforgeryFilter(
        string method, string? authenticationType, bool tokenValid = false, bool header = true)
    {
        var services = new ServiceCollection();
        services.AddAntiforgery();
        services.AddLogging();
        services.AddDataProtection();
        var provider = services.BuildServiceProvider();

        var http = new DefaultHttpContext { RequestServices = provider };
        http.Request.Method = method;
        if (header)
        {
            http.Request.Headers[AntiforgeryCookieFilter.HeaderName] = "token";
        }
        http.User = authenticationType is null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity([], authenticationType));

        var context = new AuthorizationFilterContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor(), new ModelStateDictionary()),
            []);

        var antiforgery = tokenValid
            ? new AlwaysValidAntiforgery()
            : provider.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();

        await new AntiforgeryCookieFilter(new TestLocalizer(), antiforgery).OnAuthorizationAsync(context);
        return context.Result;
    }

    /// <summary>Stands in for a request that carried a valid token, without minting a real one.</summary>
    private sealed class AlwaysValidAntiforgery : Microsoft.AspNetCore.Antiforgery.IAntiforgery
    {
        public Microsoft.AspNetCore.Antiforgery.AntiforgeryTokenSet GetAndStoreTokens(HttpContext c) =>
            new("r", "c", "f", "h");
        public Microsoft.AspNetCore.Antiforgery.AntiforgeryTokenSet GetTokens(HttpContext c) =>
            new("r", "c", "f", "h");
        public Task<bool> IsRequestValidAsync(HttpContext c) => Task.FromResult(true);
        public void SetCookieTokenAndHeader(HttpContext c) { }
        public Task ValidateRequestAsync(HttpContext c) => Task.CompletedTask;
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    public async Task SafeMethodsNeedNoAntiforgeryToken(string method)
    {
        Assert.Null(await RunAntiforgeryFilter(method, IdentityConstants.ApplicationScheme));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task CookieAuthenticatedMutationsAreRejectedWithoutAToken(string method)
    {
        var result = await RunAntiforgeryFilter(method, IdentityConstants.ApplicationScheme);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task CookieAuthenticatedMutationsPassWithAValidToken()
    {
        Assert.Null(await RunAntiforgeryFilter("POST", IdentityConstants.ApplicationScheme, tokenValid: true));
    }

    [Fact]
    public async Task ATokenThatDidNotArriveInTheHeaderIsRefused()
    {
        // A sibling app on the same host is same-site: it can read XSRF-TOKEN and post it back in a
        // plain HTML form field, which needs no CORS preflight. Only the header proves the SPA sent it.
        var result = await RunAntiforgeryFilter(
            "POST", IdentityConstants.ApplicationScheme, tokenValid: true, header: false);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task ApiKeyAuthenticatedMutationsNeedNoAntiforgeryToken()
    {
        // A header credential is never sent ambiently by a browser, so there is nothing to forge —
        // and demanding a token here would break every script and third-party client for no gain.
        Assert.Null(await RunAntiforgeryFilter("POST", AuthSchemes.ApiKey, header: false));
    }

    [Fact]
    public async Task AnonymousMutationsNeedNoAntiforgeryToken()
    {
        // The OAuth callback and first-run setup are anonymous; they hold no ambient credential to
        // ride on, so CSRF does not apply and the filter must not block them.
        Assert.Null(await RunAntiforgeryFilter("POST", authenticationType: null, header: false));
    }

    // ---- auth.* settings ----

    [Fact]
    public async Task SecuritySettingsFallBackToSafeDefaults()
    {
        using var db = new TestDb();
        db.SetConfig();

        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());

        // HTTPS enforcement defaults off: the common deployment is plain HTTP on a LAN, where a
        // Secure cookie is set and then never sent back, breaking sign-in with nothing in any log.
        Assert.False(options.RequireHttps);
        // Forwarded headers off by default, so a forged X-Forwarded-For cannot dodge rate limiting.
        Assert.Empty(options.TrustedProxies);
        Assert.Equal(AuthRuntimeOptions.DefaultLockoutMaxAttempts, options.LockoutMaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(AuthRuntimeOptions.DefaultLockoutMinutes), options.LockoutDuration);
        Assert.Equal(TimeSpan.FromDays(AuthRuntimeOptions.DefaultSessionDays), options.SessionLifetime);
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("172.18.0.0/16")]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.0/32")]
    [InlineData("fd00::/8")]
    [InlineData("::/128")]
    public void TrustedProxyEntriesThatApplyAreAccepted(string entry)
    {
        Assert.True(AuthRuntimeOptions.TryParseTrustedProxy(entry, out var proxy, out var network));
        Assert.True(proxy is not null || network is not null);
    }

    // Each of these used to save (only the address half was checked) and then be dropped at startup,
    // which left the forwarded-headers middleware with no known proxy and trusting every client.
    [Theory]
    [InlineData("10.0.0.0/abc")]
    [InlineData("172.16.0.0/-1")]
    [InlineData("172.16.0.0/+8")]
    [InlineData("10.0.0.0/33")]
    [InlineData("fd00::/129")]
    [InlineData("not-an-address")]
    [InlineData("not-an-address/8")]
    [InlineData("172.16/12")]
    [InlineData("10")]
    public void TrustedProxyEntriesThatWouldNotApplyAreRefused(string entry)
    {
        Assert.False(AuthRuntimeOptions.TryParseTrustedProxy(entry, out _, out _));
    }

    [Fact]
    public void TrustedProxyNetworkClearsHostBits()
    {
        Assert.True(AuthRuntimeOptions.TryParseTrustedProxy("172.18.5.9/16", out _, out var network));
        Assert.Equal(System.Net.IPNetwork.Parse("172.18.0.0/16"), network);
    }

    [Fact]
    public async Task SecuritySettingsAreReadBack()
    {
        using var db = new TestDb();
        db.SetConfig(
            (SettingKeys.AuthRequireHttps, "true"),
            (SettingKeys.AuthTrustedProxies, "10.0.0.1, 172.18.0.0/16"),
            (SettingKeys.AuthLockoutMaxAttempts, "3"),
            (SettingKeys.AuthLockoutMinutes, "60"),
            (SettingKeys.AuthSessionDays, "7"));

        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());

        Assert.True(options.RequireHttps);
        Assert.Equal(["10.0.0.1", "172.18.0.0/16"], options.TrustedProxies);
        Assert.Equal(3, options.LockoutMaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(60), options.LockoutDuration);
        Assert.Equal(TimeSpan.FromDays(7), options.SessionLifetime);
    }

    [Fact]
    public async Task ZeroLockoutAttemptsNeverLocksAnAccountThatAlreadyHadLockoutOn()
    {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "0"));
        var auth = new AuthRuntimeOptions();
        await auth.LoadAsync(db.NewContext());

        var identity = new IdentityOptions();
        AuthServiceCollectionExtensions.ApplyLockout(identity, auth);

        // Every account created while lockout was on keeps LockoutEnabled = true; switching the
        // setting to zero must still mean no lockout for them, not "locked on the first failure".
        var userId = db.SeedUser("veteran", configure: u => u.LockoutEnabled = true);
        using var context = db.NewContext();
        var users = new UserManager<MakiUser>(
            new UserStore<MakiUser, IdentityRole<int>, Maki.Data.MakiDbContext, int>(context),
            Options.Create(identity), IdentityTestKit.FastHasher, [], [],
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
            NullLogger<UserManager<MakiUser>>.Instance);
        var user = (await users.FindByIdAsync(userId.ToString()))!;

        for (var i = 0; i < 10; i++)
        {
            await users.AccessFailedAsync(user);
        }

        Assert.False(await users.IsLockedOutAsync(user));
    }

    [Fact]
    public async Task AnAccountCreatedWhileLockoutWasOffStillLocksOnceItIsBackOn()
    {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "0"));
        var off = new AuthRuntimeOptions();
        await off.LoadAsync(db.NewContext());
        var identity = new IdentityOptions();
        AuthServiceCollectionExtensions.ApplyLockout(identity, off);

        // The threshold alone says "off"; the per-account flag must not, or it outlives the setting.
        Assert.True(identity.Lockout.AllowedForNewUsers);
    }

    [Fact]
    public async Task StartupReEnablesLockoutOnAccountsAnOlderBuildCreatedWithItOff()
    {
        using var db = new TestDb();
        var userId = db.SeedUser("created-while-off", configure: u => u.LockoutEnabled = false);
        db.SetConfig((SettingKeys.AuthLockoutMaxAttempts, "3"));

        await new AuthRuntimeOptions().LoadAsync(db.NewContext());

        using var check = db.NewContext();
        Assert.True(check.Users.Single(u => u.Id == userId).LockoutEnabled);
    }

    [Fact]
    public async Task TheSecurityCardReadsStoredValuesThroughTheStartupClamp()
    {
        using var db = new TestDb();
        db.SetConfig(
            (SettingKeys.AuthLockoutMaxAttempts, "99999999"),
            (SettingKeys.AuthLockoutMinutes, "0"),
            (SettingKeys.AuthSessionDays, "99999999"));
        var controller = new Maki.Api.Controllers.SettingsController(
            localizer: new TestLocalizer(), userLocales: new TestUserLocaleResolver(),
            settings: new Maki.Api.Services.SettingsService(db.ScopeFactory()), naming: null!, flareSolverr: null!,
            indexers: null!, torrentClients: null!, kavita: null!, sourceRegistry: null!, sourceAvailability: null!,
            mangaBakaDump: null!, embeddingModel: null!, embeddingStore: null!, embeddingStatus: null!,
            embeddingIndexer: null!, prebuiltIndex: null!, recoGraph: null!,
            recoGraphCache: null!, coReadInstaller: null!, coReadCache: null!, easeInstaller: null!, easeCache: null!, readerCohortInstaller: null!,
            readerCohortCache: null!, tasteVectorInstaller: null!, vectorIndexCache: null!,
            modelSwitcher: null!, db: db.NewContext(), updateCheck: null!, currentUser: new TestCurrentUser(1),
            userSettings: null!, kavitaUser: null!, kavitaLive: null!, schedulerFactory: null!,
            scopeFactory: null!, logger: NullLogger<Maki.Api.Controllers.SettingsController>.Instance);

        var result = await controller.GetSecurity(default);

        // Out of range on disk, so the card used to show values its own save would then refuse.
        var body = Assert.IsType<Maki.Api.Controllers.SettingsController.SecuritySettings>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(AuthRuntimeOptions.MaxLockoutMaxAttempts, body.LockoutMaxAttempts);
        Assert.Equal(AuthRuntimeOptions.DefaultLockoutMinutes, body.LockoutMinutes);
        Assert.Equal(AuthRuntimeOptions.MaxSessionDays, body.SessionDays);
    }

    [Fact]
    public async Task OversizedSecuritySettingsAreClampedSoStartupSurvives()
    {
        using var db = new TestDb();
        db.SetConfig(
            (SettingKeys.AuthLockoutMaxAttempts, "99999999"),
            (SettingKeys.AuthLockoutMinutes, "99999999"),
            (SettingKeys.AuthSessionDays, "99999999"));

        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());

        Assert.Equal(AuthRuntimeOptions.MaxLockoutMaxAttempts, options.LockoutMaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(AuthRuntimeOptions.MaxLockoutMinutes), options.LockoutDuration);
        Assert.Equal(TimeSpan.FromDays(AuthRuntimeOptions.MaxSessionDays), options.SessionLifetime);
    }

    [Fact]
    public async Task NonsenseSecuritySettingsFallBackRatherThanThrow()
    {
        using var db = new TestDb();
        db.SetConfig(
            (SettingKeys.AuthLockoutMinutes, "not-a-number"),
            (SettingKeys.AuthSessionDays, "-5"));

        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());

        // Startup reads these; throwing here would make the app unbootable over a typo in a setting.
        Assert.Equal(TimeSpan.FromMinutes(AuthRuntimeOptions.DefaultLockoutMinutes), options.LockoutDuration);
        Assert.Equal(TimeSpan.FromDays(AuthRuntimeOptions.DefaultSessionDays), options.SessionLifetime);
    }

    [Theory]
    [InlineData("http://192.168.1.129:8990", true)]
    [InlineData("https://maki.example.com", false)]
    [InlineData("http://localhost:5173", false)]
    [InlineData("http://[::1]:8990", false)]
    [InlineData("http://maki.localhost", false)]
    [InlineData(null, false)]
    [InlineData("null", false)]
    public void OnlyAPlainHttpNonLoopbackOriginDropsTheSecureCookie(string? origin, bool insecure) =>
        Assert.Equal(insecure, AuthRuntimeOptions.IsInsecureOrigin(origin));

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task HandBuiltCookiesAreSecureWhenHttpsIsRequiredEvenOverPlainHttp(
        bool requireHttps, bool requestIsHttps, bool expected)
    {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthRequireHttps, requireHttps ? "true" : "false"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());
        var services = new ServiceCollection().AddSingleton(options).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.IsHttps = requestIsHttps;

        Assert.Equal(expected, AuthRuntimeOptions.UseSecureCookie(context));
    }

    [Fact]
    public async Task LoginOverPlainHttpIsRefusedWhenHttpsIsRequired()
    {
        using var db = new TestDb();
        db.SetConfig((SettingKeys.AuthRequireHttps, "true"));
        var options = new AuthRuntimeOptions();
        await options.LoadAsync(db.NewContext());

        var controller = new AuthController(
            new TestLocalizer(), db.NewContext(), null!, null!, null!, null!, null!,
            null!, null!, null!, TimeProvider.System, NullLogger<AuthController>.Instance, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        controller.Request.Headers.Origin = "http://192.168.1.129:8990";

        var result = await controller.Login(new LoginRequest("admin", "pw"), options, CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("error.auth.httpsRequired", System.Text.Json.JsonSerializer.Serialize(bad.Value));
    }
}
