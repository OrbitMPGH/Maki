using System.Security.Claims;
using Maki.Api.Auth;
using Maki.Api.Controllers;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The account-protecting paths around passwords, second factors and single sign-on links: who may
/// add a login, how a recovery code is read and counted, and what an admin may undo for another user.
/// </summary>
public sealed class AuthHardeningTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private readonly TestDb _db = new();
    private readonly StoppedClock _clock = new(new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero));

    public void Dispose() => _db.Dispose();

    private static string CodeOf(IActionResult result)
    {
        var body = result switch
        {
            ObjectResult o => o.Value!,
            _ => throw new Xunit.Sdk.XunitException($"Expected a body, got {result.GetType().Name}")
        };
        return (string)body.GetType().GetProperty("code")!.GetValue(body)!;
    }

    private int SeedWithPassword(string name, MakiPermission permissions = MakiPermission.None) =>
        _db.SeedUser(name, permissions, configure: u => u.PasswordHash = IdentityTestKit.Hash(u, Password));

    private void LinkOidc(int userId, string subject)
    {
        using var db = _db.NewContext();
        db.UserLogins.Add(new IdentityUserLogin<int>
        {
            LoginProvider = AuthSchemes.Oidc,
            ProviderKey = $"https://auth.example.com|{subject}",
            ProviderDisplayName = subject,
            UserId = userId
        });
        db.SaveChanges();
    }

    private int OidcLoginCount(int userId)
    {
        using var db = _db.NewContext();
        return db.UserLogins.Count(l => l.UserId == userId && l.LoginProvider == AuthSchemes.Oidc);
    }

    private async Task<OidcRuntimeOptions> OidcAsync(MakiDbContext db)
    {
        _db.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com"),
            (SettingKeys.AuthOidcClientId, "maki"));
        var oidc = new OidcRuntimeOptions();
        await oidc.LoadAsync(db);
        return oidc;
    }

    private AuthController Auth(
        MakiDbContext db, UserManager<MakiUser> users, SignInManager<MakiUser> signIn, OidcRuntimeOptions oidc,
        int userId, IAuthenticationService? authentication = null, IPasswordHasher<MakiUser>? hasher = null,
        IAppSettings? settings = null)
    {
        var services = new ServiceCollection();
        services.AddDataProtection();
        if (authentication is not null)
        {
            services.AddSingleton(authentication);
        }

        return new AuthController(
            new TestLocalizer(), db, users, signIn, hasher ?? IdentityTestKit.FastHasher, new NoopAntiforgery(),
            new TestCurrentUser(userId), new AuthEventLogger(db, _clock), oidc, null!, _clock,
            NullLogger<AuthController>.Instance, Inbox(), settings: settings)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = services.BuildServiceProvider(),
                    User = IdentityTestKit.Principal(userId)
                }
            }
        };
    }

    private Maki.Api.Services.InboxService Inbox()
    {
        var scopes = _db.ScopeFactory();
        return new Maki.Api.Services.InboxService(scopes, new Maki.Api.Services.InboxAudienceResolver(scopes),
            new Maki.Api.Hubs.EventBroadcaster(new NoopHubContext(), scopes), new RecordingPushSender(scopes), _clock,
            NullLogger<Maki.Api.Services.InboxService>.Instance);
    }

    // ---- single sign-on linking ----

    [Fact]
    public async Task A_passwordless_sso_account_cannot_start_a_second_link()
    {
        var userId = _db.SeedUser("ada", MakiPermission.None);
        LinkOidc(userId, "sub-1");
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        var controller = Auth(db, users, new TestSignInManager(users), await OidcAsync(db), userId);

        var result = await controller.OidcLinkConfirm(new ConfirmPasswordRequest(null));

        // Nothing to confirm used to mean straight through: a stolen session could then attach the
        // thief's own provider account as a second way in.
        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("error.auth.ssoAlreadyLinked", CodeOf(result));
        Assert.DoesNotContain(OidcLinkIntent.CookieName, controller.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task Link_complete_refuses_a_second_oidc_login()
    {
        var userId = SeedWithPassword("ada");
        LinkOidc(userId, "sub-1");
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        var controller = Auth(db, users, new TestSignInManager(users), await OidcAsync(db), userId,
            new ExternalTicket("sub-2", userId));

        var result = await controller.OidcLinkComplete(default);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/settings?oidcLinkError=alreadyLinked", redirect.Url);
        Assert.Equal(1, OidcLoginCount(userId));
    }

    [Fact]
    public async Task Link_complete_still_links_an_account_with_no_oidc_login()
    {
        var userId = SeedWithPassword("ada");
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        var controller = Auth(db, users, new TestSignInManager(users), await OidcAsync(db), userId,
            new ExternalTicket("sub-2", userId));

        var result = await controller.OidcLinkComplete(default);

        Assert.Equal("/settings?oidcLinked=1", Assert.IsType<RedirectResult>(result).Url);
        Assert.Equal(1, OidcLoginCount(userId));
    }

    // ---- password sign-in ----

    private sealed class CountingHasher : IPasswordHasher<MakiUser>
    {
        private readonly IPasswordHasher<MakiUser> _inner = IdentityTestKit.FastHasher;
        public int Verifies { get; private set; }

        public string HashPassword(MakiUser user, string password) => _inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(MakiUser user, string hashedPassword, string providedPassword)
        {
            Verifies++;
            return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    [Theory]
    [InlineData(false, "false")]
    [InlineData(true, null)]
    public async Task First_run_setup_keeps_the_guide_open_only_on_a_fresh_install(bool hasLibrary, string? expected)
    {
        if (hasLibrary)
        {
            _db.SeedSeries("Existing");
        }

        var userId = _db.SeedUser("placeholder", MakiPermission.Admin, configure: u => u.PendingSetup = true);
        using var db = _db.NewContext();
        var users = IdentityTestKit.UserManager(db);
        var settings = new FakeAppSettings();
        var controller = Auth(db, users, new TestSignInManager(users), new OidcRuntimeOptions(), userId,
            settings: settings);

        var result = await controller.Setup(new SetupRequest("admin", "Long-enough-Passw0rd!", null),
            new AuthRuntimeOptions(), default);

        Assert.IsType<OkObjectResult>(result);
        // The guide's library step adds a root folder, which an unset flag reads as finished.
        Assert.Equal(expected, await settings.GetAsync(SettingKeys.SetupCompleted));
    }

    private async Task<(IActionResult Result, MakiDbContext Db, CountingHasher Hasher)> LoginAsync(
        string username, string password)
    {
        var db = _db.NewContext();
        var users = IdentityTestKit.UserManager(db);
        var hasher = new CountingHasher();
        var controller = Auth(db, users, new TestSignInManager(users), new OidcRuntimeOptions(), 0, hasher: hasher);
        var result = await controller.Login(new LoginRequest(username, password), new AuthRuntimeOptions(), default);
        return (result, db, hasher);
    }

    [Fact]
    public async Task A_failed_login_for_an_unknown_name_does_not_store_what_was_typed()
    {
        var (result, db, hasher) = await LoginAsync("hunter2-my-real-password", "x");
        using var _ = db;

        Assert.IsType<UnauthorizedObjectResult>(result);
        var row = Assert.Single(db.AuthEvents);
        Assert.Equal("?", row.UserName);
        Assert.Equal(1, hasher.Verifies);
        Assert.Equal("no such user", row.Detail);
    }

    [Fact]
    public async Task A_locked_out_account_answers_the_generic_401_and_audits_the_lockout()
    {
        SeedWithPassword("ada");
        using (var seed = _db.NewContext())
        {
            seed.Users.Single(u => u.UserName == "ada").LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
            seed.SaveChanges();
        }

        var (result, db, hasher) = await LoginAsync("ada", Password);
        using var _ = db;

        Assert.Equal("error.auth.signInFailed", CodeOf(result));
        Assert.Contains(db.AuthEvents, e => e.Type == AuthEventType.LockedOut);
        Assert.Equal(1, hasher.Verifies);
    }

    [Fact]
    public async Task A_passwordless_account_answers_the_generic_401()
    {
        _db.SeedUser("sso", MakiPermission.None);

        var (result, db, hasher) = await LoginAsync("sso", Password);
        using var _ = db;

        Assert.Equal("error.auth.signInFailed", CodeOf(result));
        Assert.Contains(db.AuthEvents, e => e.Type == AuthEventType.LoginFailed && e.UserName == "sso");
        Assert.Equal(1, hasher.Verifies);
    }

    // ---- recovery codes at sign-in ----

    private async Task<(AuthController Controller, TestSignInManager SignIn, MakiDbContext Db, IReadOnlyList<string> Codes)>
        TwoFactorAsync(int userId, bool lockedOut = false)
    {
        var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        var user = (await users.FindByIdAsync(userId.ToString()))!;
        await users.SetTwoFactorEnabledAsync(user, true);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.ToList();
        if (lockedOut)
        {
            await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1));
        }

        var signIn = new TestSignInManager(users, user);
        return (Auth(db, users, signIn, new OidcRuntimeOptions(), userId), signIn, db, codes);
    }

    [Fact]
    public async Task A_recovery_code_typed_in_lower_case_without_the_dash_is_redeemed()
    {
        var userId = SeedWithPassword("ada");
        var (controller, signIn, db, codes) = await TwoFactorAsync(userId);
        using var _ = db;
        var typed = codes[0].Replace("-", " ").ToLowerInvariant();

        var result = await controller.TwoFactor(new TwoFactorRequest(typed, false), default);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal([codes[0]], signIn.RedeemedRecoveryCodes);
    }

    private async Task<(AuthController Controller, MakiDbContext Db, UserManager<MakiUser> Users, MakiUser User, string Code)>
        RealAuthenticatorAsync(int userId)
    {
        var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        users.RegisterTokenProvider(
            TokenOptions.DefaultAuthenticatorProvider, new AuthenticatorTokenProvider<MakiUser>());
        var user = (await users.FindByIdAsync(userId.ToString()))!;
        await users.ResetAuthenticatorKeyAsync(user);
        await users.SetTwoFactorEnabledAsync(user, true);
        var key = TotpReplayGuard.Base32Decode((await users.GetAuthenticatorKeyAsync(user))!)!;
        var code = TotpReplayGuard.CodeFor(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        var signIn = new TestSignInManager(users, user);
        return (Auth(db, users, signIn, new OidcRuntimeOptions(), userId), db, users, user, code);
    }

    [Fact]
    public async Task An_authenticator_code_works_once_and_is_refused_when_replayed()
    {
        var userId = SeedWithPassword("ada");
        var (controller, db, _, _, code) = await RealAuthenticatorAsync(userId);
        using var _ = db;

        var first = await controller.TwoFactor(new TwoFactorRequest(code, false), default);
        var replay = await controller.TwoFactor(new TwoFactorRequest(code, false), default);

        Assert.IsType<OkObjectResult>(first);
        Assert.Equal("error.account.totpReplayed", CodeOf(replay));
        Assert.Contains(db.AuthEvents, e => e.Detail == "reused 2fa code");
    }

    private static Task<string?> LastTotpStepAsync(UserManager<MakiUser> users, MakiUser user) =>
        users.GetAuthenticationTokenAsync(user, "Maki", "TotpLastStep");

    [Fact]
    public async Task Resetting_the_authenticator_key_forgets_the_last_used_step()
    {
        var adminId = _db.SeedUser("admin");
        var userId = SeedWithPassword("ada");
        var (controller, db, users, user, code) = await RealAuthenticatorAsync(userId);
        using var _ = db;
        await controller.TwoFactor(new TwoFactorRequest(code, false), default);
        Assert.NotNull(await LastTotpStepAsync(users, user));

        // Turning it off, and then starting a fresh enrolment.
        await Account(db, userId, users).DisableTwoFactor(new DisableTwoFactorRequest(Password), default);
        Assert.Null(await LastTotpStepAsync(users, user));
        await users.SetAuthenticationTokenAsync(user, "Maki", "TotpLastStep", "5");
        Assert.IsType<OkObjectResult>(await Account(db, userId, users).SetupTwoFactor());
        Assert.Null(await LastTotpStepAsync(users, user));

        // And the admin reset.
        await users.SetAuthenticationTokenAsync(user, "Maki", "TotpLastStep", "5");
        using var adminDb = _db.NewContext();
        await Users(adminDb, adminId).ResetTwoFactor(userId, default);
        using var check = _db.NewContext();
        var checkUsers = IdentityTestKit.UserManager(check);
        Assert.Null(await LastTotpStepAsync(checkUsers, (await checkUsers.FindByIdAsync(userId.ToString()))!));
    }

    [Fact]
    public async Task A_code_used_to_regenerate_recovery_codes_cannot_be_used_again()
    {
        var userId = SeedWithPassword("ada");
        var (_, db, users, user, code) = await RealAuthenticatorAsync(userId);
        using var _ = db;
        await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 2);
        var account = Account(db, userId, users);

        var first = await account.RegenerateRecoveryCodes(new EnableTwoFactorRequest(code, Password), default);
        var replay = await account.RegenerateRecoveryCodes(new EnableTwoFactorRequest(code, Password), default);

        Assert.IsType<OkObjectResult>(first);
        Assert.Equal("error.account.totpReplayed", CodeOf(replay));
    }

    [Fact]
    public async Task A_wrong_recovery_code_counts_toward_lockout()
    {
        var userId = SeedWithPassword("ada");
        var (controller, _, db, _) = await TwoFactorAsync(userId);
        using var __ = db;

        var result = await controller.TwoFactor(new TwoFactorRequest("WRONG-CODE1", false), default);

        Assert.IsType<UnauthorizedObjectResult>(result);
        using var check = _db.NewContext();
        Assert.Equal(1, check.Users.Single(u => u.Id == userId).AccessFailedCount);
    }

    [Fact]
    public async Task A_locked_out_account_cannot_redeem_even_a_valid_recovery_code()
    {
        var userId = SeedWithPassword("ada");
        var (controller, signIn, db, codes) = await TwoFactorAsync(userId, lockedOut: true);
        using var _ = db;

        var result = await controller.TwoFactor(new TwoFactorRequest(codes[0], false), default);

        Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Empty(signIn.RedeemedRecoveryCodes);
        using var check = _db.NewContext();
        var users = IdentityTestKit.UserManager(check);
        Assert.Equal(2, await users.CountRecoveryCodesAsync((await users.FindByIdAsync(userId.ToString()))!));
    }

    // ---- account password confirmation ----

    [Fact]
    public async Task Turning_off_two_factor_on_a_locked_out_account_says_locked_out()
    {
        var userId = _db.SeedUser("ada", MakiPermission.None, configure: u =>
        {
            u.PasswordHash = IdentityTestKit.Hash(u, Password);
            u.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
        });
        using var db = _db.NewContext(userId);
        var users = IdentityTestKit.UserManager(db);
        var controller = new AccountController(
            new TestLocalizer(), db, users, new TestSignInManager(users), new TestCurrentUser(userId),
            new AuthEventLogger(db, _clock), new OidcRuntimeOptions(), _clock,
            new UserSnapshotCache(new MemoryCache(new MemoryCacheOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.DisableTwoFactor(new DisableTwoFactorRequest(Password), default);

        // The same answer every other password prompt gives, rather than "incorrect" for a right one.
        Assert.Equal("error.account.lockedOut", CodeOf(result));
    }

    private AccountController Account(
        MakiDbContext db, int userId, UserManager<MakiUser>? existing = null, OidcRuntimeOptions? oidc = null,
        int? sessionSignedInMinutesAgo = null)
    {
        var users = existing ?? IdentityTestKit.UserManager(db);
        var http = sessionSignedInMinutesAgo is { } minutes
            ? TestSessions.SignedInAt(_clock.GetUtcNow().AddMinutes(-minutes))
            : new DefaultHttpContext();

        return new AccountController(
            new TestLocalizer(), db, users, new TestSignInManager(users), new TestCurrentUser(userId),
            new AuthEventLogger(db, _clock), oidc ?? new OidcRuntimeOptions(), _clock,
            new UserSnapshotCache(new MemoryCache(new MemoryCacheOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }


    [Fact]
    public async Task Changing_the_password_needs_the_current_one_and_rotates_the_stamp()
    {
        var userId = SeedWithPassword("ada");
        var stamp = StampOf(userId);
        using var db = _db.NewContext(userId);

        var wrong = await Account(db, userId).ChangePassword(
            new ChangePasswordRequest("not the password", "New-Password-123"), default);
        Assert.IsType<BadRequestObjectResult>(wrong);
        Assert.Equal(stamp, StampOf(userId));

        var changed = await Account(db, userId).ChangePassword(
            new ChangePasswordRequest(Password, "New-Password-123"), default);
        Assert.IsType<NoContentResult>(changed);
        Assert.NotEqual(stamp, StampOf(userId));

        using var check = _db.NewContext();
        var users = IdentityTestKit.UserManager(check);
        var user = (await users.FindByIdAsync(userId.ToString()))!;
        Assert.True(await users.CheckPasswordAsync(user, "New-Password-123"));
        Assert.False(await users.CheckPasswordAsync(user, Password));
    }

    [Fact]
    public async Task Regenerating_recovery_codes_needs_two_factor_the_password_and_a_code()
    {
        var userId = SeedWithPassword("ada");
        using var db = _db.NewContext(userId);

        var off = await Account(db, userId).RegenerateRecoveryCodes(new EnableTwoFactorRequest("123456", Password), default);
        Assert.Equal("error.account.twoFactorNotEnabled", CodeOf(off));

        var users = IdentityTestKit.UserManager(db);
        var user = (await users.FindByIdAsync(userId.ToString()))!;
        await users.SetTwoFactorEnabledAsync(user, true);
        var oldCodes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.ToList();

        var wrongPassword = await Account(db, userId).RegenerateRecoveryCodes(
            new EnableTwoFactorRequest(IdentityTestKit.ValidAuthenticatorCode, "wrong password"), default);
        Assert.NotEqual(typeof(OkObjectResult), wrongPassword.GetType());

        var wrongCode = await Account(db, userId).RegenerateRecoveryCodes(
            new EnableTwoFactorRequest("000000", Password), default);
        Assert.Equal("error.account.invalidCode", CodeOf(wrongCode));
        Assert.Equal(2, await users.CountRecoveryCodesAsync(user));

        var ok = Assert.IsType<OkObjectResult>(await Account(db, userId).RegenerateRecoveryCodes(
            new EnableTwoFactorRequest(IdentityTestKit.ValidAuthenticatorCode, Password), default));
        var fresh = (IEnumerable<string>)ok.Value!.GetType().GetProperty("recoveryCodes")!.GetValue(ok.Value)!;
        Assert.Equal(8, fresh.Count());
        Assert.Empty(fresh.Intersect(oldCodes));
        Assert.Equal(8, await users.CountRecoveryCodesAsync(user));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(30, false)]
    [InlineData(null, false)]
    public async Task A_passwordless_account_mints_an_api_key_only_after_a_recent_sign_in(
        int? sessionSignedInMinutesAgo, bool allowed)
    {
        var userId = _db.SeedUser("sso", MakiPermission.None);
        using var db = _db.NewContext(userId);

        var result = await Account(db, userId, sessionSignedInMinutesAgo: sessionSignedInMinutesAgo).CreateApiKey(
            new CreateApiKeyRequest("script", UserApiKeyScope.Full, null), default);

        if (allowed)
        {
            Assert.IsType<OkObjectResult>(result);
        }
        else
        {
            Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result).StatusCode);
            Assert.Equal("error.account.recentSignInRequired", CodeOf(result));
            Assert.Empty(db.UserApiKeys);
        }
    }

    // The window read the account's last sign-in, written by a sign-in on any device, so a stolen session could
    // mint a durable key as soon as its owner signed in anywhere (bug hunt L04-01).
    [Fact]
    public async Task A_recent_sign_in_on_another_device_does_not_let_an_old_session_mint()
    {
        var userId = _db.SeedUser("sso", MakiPermission.None, configure: u => u.LastLoginAt = _clock.GetUtcNow().UtcDateTime);
        using var db = _db.NewContext(userId);

        var result = await Account(db, userId, sessionSignedInMinutesAgo: 60 * 24).CreateApiKey(
            new CreateApiKeyRequest("script", UserApiKeyScope.Full, null), default);

        Assert.Equal("error.account.recentSignInRequired", CodeOf(result));
        Assert.Empty(db.UserApiKeys);
    }

    private async Task<OidcRuntimeOptions> OidcOnlyAsync(MakiDbContext db)
    {
        _db.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com"),
            (SettingKeys.AuthOidcClientId, "maki"),
            (SettingKeys.AuthOidcOnly, "true"));
        var oidc = new OidcRuntimeOptions();
        await oidc.LoadAsync(db);
        return oidc;
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(30, false)]
    public async Task Under_oidc_only_a_stored_password_is_not_asked_for_and_a_recent_sign_in_is(
        int sessionSignedInMinutesAgo, bool allowed)
    {
        var userId = _db.SeedUser("linked", MakiPermission.None, configure: u =>
            u.PasswordHash = IdentityTestKit.Hash(u, Password));
        LinkOidc(userId, "linked-sub");
        using var db = _db.NewContext(userId);
        var oidc = await OidcOnlyAsync(db);

        var result = await Account(db, userId, oidc: oidc, sessionSignedInMinutesAgo: sessionSignedInMinutesAgo).CreateApiKey(
            new CreateApiKeyRequest("script", UserApiKeyScope.Full, null), default);

        if (allowed)
        {
            Assert.IsType<OkObjectResult>(result);
        }
        else
        {
            Assert.Equal("error.account.recentSignInRequired", CodeOf(result));
        }
    }

    [Fact]
    public async Task Under_oidc_only_an_admin_still_confirms_the_password()
    {
        var userId = _db.SeedUser("admin", MakiPermission.Admin, configure: u =>
        {
            u.PasswordHash = IdentityTestKit.Hash(u, Password);
            u.LastLoginAt = _clock.GetUtcNow().UtcDateTime;
        });
        using var db = _db.NewContext(userId);
        var oidc = await OidcOnlyAsync(db);

        var bare = await Account(db, userId, oidc: oidc).CreateApiKey(
            new CreateApiKeyRequest("script", UserApiKeyScope.Full, null), default);
        Assert.Equal("error.account.incorrectPassword", CodeOf(bare));

        var confirmed = await Account(db, userId, oidc: oidc).CreateApiKey(
            new CreateApiKeyRequest("script", UserApiKeyScope.Full, Password), default);
        Assert.IsType<OkObjectResult>(confirmed);
    }

    [Fact]
    public async Task Mint_proof_reports_the_password_or_the_sign_in_time_left()
    {
        var withPassword = SeedWithPassword("ada");
        var sso = _db.SeedUser("sso", MakiPermission.None);
        LinkOidc(sso, "sso-sub");
        using var db = _db.NewContext();
        var oidc = await OidcAsync(db);
        using var adaDb = _db.NewContext(withPassword);
        using var ssoDb = _db.NewContext(sso);

        var password = Assert.IsType<MintProofDto>(Assert.IsType<OkObjectResult>(
            await Account(adaDb, withPassword, oidc: oidc).GetMintProof()).Value);
        Assert.Equal(MintProof.Password, password.Proof);
        Assert.False(password.CanSignInAgain);

        var recent = Assert.IsType<MintProofDto>(Assert.IsType<OkObjectResult>(
            await Account(ssoDb, sso, oidc: oidc, sessionSignedInMinutesAgo: 4).GetMintProof()).Value);
        Assert.Equal(MintProof.RecentSignIn, recent.Proof);
        Assert.Equal(6 * 60, recent.RecentSignInSecondsLeft);
        Assert.True(recent.CanSignInAgain);
    }

    [Fact]
    public async Task A_rejected_new_password_leaves_the_old_one_working()
    {
        var userId = SeedWithPassword("ada");
        using var db = _db.NewContext(userId);

        var result = await Account(db, userId).ChangePassword(new ChangePasswordRequest(Password, "short"), default);

        Assert.IsType<BadRequestObjectResult>(result);
        using var check = _db.NewContext();
        var users = IdentityTestKit.UserManager(check);
        Assert.True(await users.CheckPasswordAsync((await users.FindByIdAsync(userId.ToString()))!, Password));
    }

    // ---- admin user management ----

    private UsersController Users(MakiDbContext db, int adminId, OidcRuntimeOptions? oidc = null)
    {
        var userManager = IdentityTestKit.UserManager(db);
        return new(new TestLocalizer(), db, userManager, new AdminGuard(db),
            new TestCurrentUser(adminId, "admin"), new AuthEventLogger(db, _clock), _clock,
            NullLogger<UsersController>.Instance, oidc ?? new OidcRuntimeOptions(), new NoopHubContext(),
            new UserSnapshotCache(new MemoryCache(new MemoryCacheOptions())), new TestSignInManager(userManager),
            new KavitaUserResolver(_db.ScopeFactory(), new SettingsService(_db.ScopeFactory())))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private string StampOf(int userId)
    {
        using var db = _db.NewContext();
        return db.Users.Single(u => u.Id == userId).SecurityStamp!;
    }

    [Fact]
    public async Task Undefined_permission_bits_are_dropped_on_create_and_update()
    {
        var adminId = _db.SeedUser("admin");
        using var db = _db.NewContext();
        var users = Users(db, adminId);
        var stray = (MakiPermission)(1 << 20);

        var created = Assert.IsType<OkObjectResult>(await users.Create(new SaveUserRequest(
            "reader", "Correct-Horse-9-Battery", null, MakiPermission.UseOpds | stray, null, null, null, null), default));
        var readerId = ((UserSummaryDto)created.Value!).Id;
        Assert.Equal(MakiPermission.UseOpds, PermissionsOf(readerId));

        await users.Update(readerId, new SaveUserRequest(
            null, null, null, MakiPermission.UseTrackers | stray, null, null, null, null), default);
        Assert.Equal(MakiPermission.UseTrackers, PermissionsOf(readerId));
    }

    private MakiPermission PermissionsOf(int userId)
    {
        using var db = _db.NewContext();
        return db.Users.Single(u => u.Id == userId).Permissions;
    }

    [Fact]
    public async Task An_all_folders_account_still_lists_its_kept_grants_so_unticking_restores_them()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = _db.SeedUser("reader", MakiPermission.None, allRootFolders: true);
        using (var seed = _db.NewContext())
        {
            var kept = new RootFolder { Path = "/kept" };
            seed.RootFolders.AddRange(kept, new RootFolder { Path = "/other" });
            seed.SaveChanges();
            seed.UserRootFolders.Add(new UserRootFolder { UserId = readerId, RootFolderId = kept.Id });
            seed.SaveChanges();
        }

        using var db = _db.NewContext();
        var ok = Assert.IsType<OkObjectResult>(await Users(db, adminId).List(default));

        var reader = ((IEnumerable<UserSummaryDto>)ok.Value!).Single(u => u.Id == readerId);
        Assert.Single(reader.RootFolderIds);
    }

    [Fact]
    public async Task Editing_a_name_or_rating_keeps_the_users_sessions()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = SeedWithPassword("reader", MakiPermission.AddSeries);
        var stamp = StampOf(readerId);
        using var db = _db.NewContext();

        var result = await Users(db, adminId).Update(readerId, new SaveUserRequest(
            "reader", null, "Reader", MakiPermission.AddSeries | MakiPermission.UseOpds, "safe", false, null, false),
            default);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(stamp, StampOf(readerId));
    }

    [Fact]
    public async Task Taking_a_permission_away_or_disabling_ends_the_users_sessions()
    {
        var adminId = _db.SeedUser("admin");
        var shrunkId = SeedWithPassword("shrunk", MakiPermission.AddSeries | MakiPermission.UseOpds);
        var disabledId = SeedWithPassword("disabled", MakiPermission.AddSeries);
        var shrunkStamp = StampOf(shrunkId);
        var disabledStamp = StampOf(disabledId);
        using var db = _db.NewContext();
        var users = Users(db, adminId);

        await users.Update(shrunkId, new SaveUserRequest(
            "shrunk", null, null, MakiPermission.AddSeries, null, null, null, null), default);
        await users.Update(disabledId, new SaveUserRequest(
            "disabled", null, null, null, null, null, null, true), default);

        Assert.NotEqual(shrunkStamp, StampOf(shrunkId));
        Assert.NotEqual(disabledStamp, StampOf(disabledId));
    }

    [Fact]
    public async Task Renaming_a_user_keeps_their_sessions_whether_it_is_another_user_or_the_admin_themselves()
    {
        var adminId = _db.SeedUser("admin", MakiPermission.Admin);
        var readerId = SeedWithPassword("reader");
        var adminStamp = StampOf(adminId);
        var readerStamp = StampOf(readerId);
        using var db = _db.NewContext();
        var users = Users(db, adminId);

        var other = await users.Update(readerId, new SaveUserRequest(
            "reader2", null, null, null, null, null, null, null), default);
        var self = await users.Update(adminId, new SaveUserRequest(
            "admin2", null, null, null, null, null, null, null), default);

        Assert.IsType<OkObjectResult>(other);
        Assert.IsType<OkObjectResult>(self);
        using var check = _db.NewContext();
        Assert.Equal("reader2", check.Users.Single(u => u.Id == readerId).UserName);
        Assert.Equal("admin2", check.Users.Single(u => u.Id == adminId).UserName);
        Assert.Equal(readerStamp, StampOf(readerId));
        Assert.Equal(adminStamp, StampOf(adminId));
    }

    [Fact]
    public async Task Promoting_to_admin_or_granting_a_folder_keeps_the_users_sessions()
    {
        var adminId = _db.SeedUser("admin", MakiPermission.Admin);
        var promotedId = SeedWithPassword("promoted", MakiPermission.AddSeries);
        var grantedId = SeedWithPassword("granted");
        int folderId;
        using (var seed = _db.NewContext())
        {
            var folder = new Maki.Core.Entities.RootFolder { Path = Path.GetTempPath() };
            seed.RootFolders.Add(folder);
            seed.SaveChanges();
            folderId = folder.Id;
        }

        var promotedStamp = StampOf(promotedId);
        var grantedStamp = StampOf(grantedId);
        using var db = _db.NewContext();
        var users = Users(db, adminId);

        await users.Update(promotedId, new SaveUserRequest(
            "promoted", null, null, MakiPermission.Admin, null, null, null, null), default);
        await users.Update(grantedId, new SaveUserRequest(
            "granted", null, null, null, null, false, [folderId], null), default);

        using var check = _db.NewContext();
        Assert.True(check.Users.Single(u => u.Id == promotedId).Permissions.Grants(MakiPermission.Admin));
        Assert.Contains(check.UserRootFolders, g => g.UserId == grantedId && g.RootFolderId == folderId);
        Assert.Equal(promotedStamp, StampOf(promotedId));
        Assert.Equal(grantedStamp, StampOf(grantedId));
    }

    [Fact]
    public async Task A_save_that_sends_the_current_disabled_state_keeps_the_users_sessions()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = SeedWithPassword("reader");
        var stamp = StampOf(readerId);
        using var db = _db.NewContext();

        await Users(db, adminId).Update(readerId, new SaveUserRequest(
            "reader", null, null, null, null, null, null, false), default);

        Assert.Equal(stamp, StampOf(readerId));
    }

    [Fact]
    public async Task A_rejected_password_reset_leaves_the_earlier_edits_unapplied()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = SeedWithPassword("reader");
        using var db = _db.NewContext();

        var result = await Users(db, adminId).Update(readerId, new SaveUserRequest(
            "renamed", "short", null, MakiPermission.AddSeries, null, null, null, null), default);

        // The rename used to commit the permission edit with it before the password was refused.
        Assert.IsType<BadRequestObjectResult>(result);
        using var check = _db.NewContext();
        var reader = check.Users.Single(u => u.Id == readerId);
        Assert.Equal("reader", reader.UserName);
        Assert.Equal(MakiPermission.None, reader.Permissions);
    }

    [Fact]
    public async Task An_invalid_rating_is_refused_before_anything_is_written()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = SeedWithPassword("reader");
        using var db = _db.NewContext();

        var result = await Users(db, adminId).Update(readerId, new SaveUserRequest(
            "renamed", null, null, MakiPermission.AddSeries, "nonsense", null, null, null), default);

        Assert.Equal("error.users.invalidContentRating", CodeOf(result));
        using var check = _db.NewContext();
        Assert.Equal("reader", check.Users.Single(u => u.Id == readerId).UserName);
    }

    [Fact]
    public async Task An_admin_cannot_reset_their_own_two_factor_here()
    {
        var adminId = _db.SeedUser("admin");
        using var db = _db.NewContext();

        var result = await Users(db, adminId).ResetTwoFactor(adminId, default);

        Assert.Equal("error.users.cannotResetOwnTwoFactor", CodeOf(result));
    }

    [Fact]
    public async Task Resetting_another_users_two_factor_turns_it_off_and_replaces_the_secret()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = SeedWithPassword("reader");
        string? keyBefore;
        using (var seed = _db.NewContext())
        {
            var users = IdentityTestKit.UserManager(seed);
            var reader = (await users.FindByIdAsync(readerId.ToString()))!;
            await users.ResetAuthenticatorKeyAsync(reader);
            await users.SetTwoFactorEnabledAsync(reader, true);
            keyBefore = await users.GetAuthenticatorKeyAsync(reader);
        }

        using var db = _db.NewContext();
        var result = await Users(db, adminId).ResetTwoFactor(readerId, default);

        Assert.IsType<NoContentResult>(result);
        using var check = _db.NewContext();
        var checkUsers = IdentityTestKit.UserManager(check);
        var after = (await checkUsers.FindByIdAsync(readerId.ToString()))!;
        Assert.False(after.TwoFactorEnabled);
        Assert.NotEqual(keyBefore, await checkUsers.GetAuthenticatorKeyAsync(after));
        Assert.Contains(check.AuthEvents, e => e.Type == AuthEventType.TwoFactorDisabled);
    }

    [Fact]
    public async Task Unlinking_sso_is_refused_when_it_is_the_accounts_only_way_in()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = _db.SeedUser("reader", MakiPermission.None);
        LinkOidc(readerId, "sub-1");
        using var db = _db.NewContext();

        var result = await Users(db, adminId).UnlinkOidc(readerId, default);

        Assert.Equal("error.users.onlySignInMethod", CodeOf(result));
        Assert.Equal(1, OidcLoginCount(readerId));
    }

    [Fact]
    public async Task Unlinking_sso_removes_it_from_an_account_that_still_has_a_password()
    {
        var adminId = _db.SeedUser("admin");
        var readerId = SeedWithPassword("reader");
        LinkOidc(readerId, "sub-1");
        using var db = _db.NewContext();

        var result = await Users(db, adminId).UnlinkOidc(readerId, default);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(0, OidcLoginCount(readerId));
    }

    // ---- fixture plumbing ----

    /// <summary>The ticket the OIDC handler leaves in the external cookie after a link challenge.</summary>
    private sealed class ExternalTicket(string subject, int linkUserId) : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            var properties = new AuthenticationProperties();
            properties.Items[OidcLinkIntent.PropertyKey] = linkUserId.ToString();
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "oidc"));
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(principal, properties, IdentityConstants.ExternalScheme)));
        }

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();

        public Task SignInAsync(
            HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) =>
            throw new NotSupportedException();
    }

    private sealed class NoopAntiforgery : IAntiforgery
    {
        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => new(null, null, "f", null);
        public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => new(null, null, "f", null);
        public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);
        public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;
        public void SetCookieTokenAndHeader(HttpContext httpContext) { }
    }

    [Fact]
    public void Settings_SetOpds_carries_LoginRateLimit()
    {
        var attr = typeof(SettingsController).GetMethod(nameof(SettingsController.SetOpds))!
            .GetCustomAttributes(typeof(LoginRateLimitAttribute), inherit: false);

        Assert.Single(attr);
    }
}
