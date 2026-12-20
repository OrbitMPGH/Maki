using Microsoft.AspNetCore.Antiforgery;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/auth")]
public class AuthController(
    ILocalizer localizer, MakiDbContext db, UserManager<MakiUser> userManager, SignInManager<MakiUser> signInManager,
    IPasswordHasher<MakiUser> passwordHasher, IAntiforgery antiforgery, ICurrentUser currentUser, AuthEventLogger auditLog,
    OidcRuntimeOptions oidc, OidcSignInService oidcSignIn, TimeProvider clock, ILogger<AuthController> logger, InboxService inbox,
    IHubContext<EventsHub>? hub = null, IAppSettings? settings = null) : MakiControllerBase(localizer) {
    static string? _dummyHash;
    IActionResult AuthUnauthorized(string key) => Unauthorized(new { code = key, error = Localizer.Get(key) });
    [HttpGet("me")]
    public async Task<IActionResult> Me(
        [FromHeader(Name = "X-Maki-TimeZone")] string? timeZone, [FromServices] IUserSettingsStore userSettings,
        [FromServices] IAppSettings appSettings, CancellationToken ct) {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == currentUser.UserId, ct);
        if (user is null) return AuthUnauthorized("error.auth.unauthorized");
        try { await Maki.Api.Services.UserTimeZone.SeedAsync(userSettings, user.Id, timeZone, ct); } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "Seeding the time zone for user {UserId} failed", user.Id);
        }
        var oidcLogin = await OidcLoginAsync(user);
        return Ok(
        UserDtoMapper.ToMe(
            user, await RootFolderIdsAsync(user, ct), oidcLogin is not null, oidcLogin?.ProviderDisplayName,
            await Maki.Api.Auth.SingleUserMode.IsOnAsync(db, appSettings, ct), await UserNameVisibility.LoginNamesVisibleAsync(appSettings, ct)));
    }

    const string UnknownName = "?";
    [HttpPost("login"), AllowAnonymous, LoginRateLimit]
    public async Task<IActionResult> Login(LoginRequest request, [FromServices] AuthRuntimeOptions authOptions, CancellationToken ct) {

        if (authOptions.SessionCookieWouldBeDropped(Request.Headers.Origin))
            return Fail("error.auth.httpsRequired");
        var username = request.Username?.Trim();
        if (Empty(username) || Empty(request.Password))
            return AuthUnauthorized("error.auth.signInFailed");
        var user = await userManager.FindByNameAsync(username);

        if (user is null || user.Disabled || user.PendingSetup) {
            BurnPasswordTime(request.Password);

            await auditLog.LogAsync(AuthEventType.LoginFailed, user is null ? UnknownName : username,
                user?.Id, HttpContext,
                detail: user is null ? "no such user" : user.Disabled ? "account disabled" : "account unclaimed", ct: ct);
            return AuthUnauthorized("error.auth.signInFailed");
        }

        if (oidc.OidcOnly && !user.Permissions.Grants(MakiPermission.Admin)) {
            BurnPasswordTime(request.Password);
            await auditLog.LogAsync(AuthEventType.LoginFailed, username, user.Id, HttpContext,
                detail: "password login disabled by auth.oidconly", ct: ct);
            return AuthUnauthorized("error.auth.signInFailed");
        }

        var lockedOut = await userManager.IsLockedOutAsync(user);
        if (lockedOut || !await userManager.HasPasswordAsync(user)) {
            BurnPasswordTime(request.Password);
            if (lockedOut) await auditLog.LogAsync(AuthEventType.LockedOut, username, user.Id, HttpContext, ct: ct);
            else
                await auditLog.LogAsync(AuthEventType.LoginFailed, username, user.Id, HttpContext, detail: "no local password", ct: ct);
            return AuthUnauthorized("error.auth.signInFailed");
        }
        var result = await signInManager.PasswordSignInAsync(user, request.Password, isPersistent: true, lockoutOnFailure: true);
        if (result.RequiresTwoFactor) {

            return Ok(new { requiresTwoFactor = true });
        }
        if (result.IsLockedOut) {
            await auditLog.LogAsync(AuthEventType.LockedOut, username, user.Id, HttpContext, ct: ct);

            return AuthUnauthorized("error.auth.signInFailed");
        }
        if (!result.Succeeded) {
            await auditLog.LogAsync(AuthEventType.LoginFailed, username, user.Id, HttpContext, detail: "wrong password", ct: ct);
            return AuthUnauthorized("error.auth.signInFailed");
        }
        return Ok(await CompleteSignInAsync(user, ct));
    }

    [HttpPost("2fa"), AllowAnonymous, LoginRateLimit]
    public async Task<IActionResult> TwoFactor(TwoFactorRequest request, CancellationToken ct) {
        var code = request.Code?.Replace(" ", "").Replace("-", "");
        if (Empty(code)) return AuthUnauthorized("error.auth.invalidCode");

        var user = await signInManager.GetTwoFactorAuthenticationUserAsync();
        if (user is null || user.Disabled || user.PendingSetup) return AuthUnauthorized("error.auth.invalidCode");
        var isAuthenticatorCode = code.Length == 6 && code.All(char.IsAsciiDigit);

        var replayed = false;
        Microsoft.AspNetCore.Identity.SignInResult result;
        if (isAuthenticatorCode) {

            replayed = !await userManager.IsLockedOutAsync(user)
                && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code)
                && await TotpReplayGuard.IsReplayAsync(userManager, user, code);
            if (replayed) {
                await userManager.AccessFailedAsync(user);
                result = Microsoft.AspNetCore.Identity.SignInResult.Failed;
            } else
                result = await signInManager.TwoFactorAuthenticatorSignInAsync(code, isPersistent: true, rememberClient: request.RememberMachine);
        } else
            result = await userManager.IsLockedOutAsync(user)
                ? Microsoft.AspNetCore.Identity.SignInResult.LockedOut
                : await signInManager.TwoFactorRecoveryCodeSignInAsync(RecoveryCodeForm(code));
        if (!isAuthenticatorCode && !result.Succeeded && !result.IsLockedOut) await userManager.AccessFailedAsync(user);
        if (!result.Succeeded) {
            await auditLog.LogAsync(AuthEventType.LoginFailed, user.UserName ?? "", user.Id,
                HttpContext, detail: result.IsLockedOut ? "locked out at 2fa"
                    : replayed ? "reused 2fa code" : isAuthenticatorCode ? "wrong 2fa code" : "wrong recovery code", ct: ct);
            return AuthUnauthorized(replayed ? "error.account.totpReplayed" : "error.auth.invalidCode");
        }
        if (isAuthenticatorCode) await TotpReplayGuard.RecordAsync(userManager, user, code);
        if (!isAuthenticatorCode) {
            await signInManager.SignInWithClaimsAsync(user, isPersistent: true, [new Claim("amr", "mfa")]);

            await auditLog.LogAsync(AuthEventType.UserUpdated, user.UserName ?? "", user.Id,
                HttpContext, detail: "two-factor recovery code redeemed", ct: ct);
        }
        return Ok(await CompleteSignInAsync(user, ct));
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct) {
        var name = currentUser.UserName;
        var id = currentUser.UserId;
        await signInManager.SignOutAsync();

        if (hub is not null) await EventsHub.DisconnectUserAsync(hub, id);
        await auditLog.LogAsync(AuthEventType.LoggedOut, name, id, HttpContext, ct: ct);
        return NoContent();
    }

    [HttpPost("setup"), AllowAnonymous, LoginRateLimit]
    public async Task<IActionResult> Setup(SetupRequest request, [FromServices] AuthRuntimeOptions authOptions, CancellationToken ct) {
        if (authOptions.SessionCookieWouldBeDropped(Request.Headers.Origin))
            return Fail("error.auth.httpsRequired");
        var user = await db.Users.FirstOrDefaultAsync(u => u.PendingSetup, ct);
        if (user is null) return ConflictMsg("error.auth.setupAlreadyCompleted");
        var username = request.Username?.Trim();
        if (Empty(username)) return Fail("error.auth.usernameRequired");
        if (Empty(request.Password)) return Fail("error.auth.passwordRequired");

        if (!Eq(user.UserName, username)) {
            var rename = await userManager.SetUserNameAsync(user, username);
            if (!rename.Succeeded) return BadRequest(new { error = Describe(rename) });
        }
        var added = await userManager.AddPasswordAsync(user, request.Password);
        if (!added.Succeeded) return BadRequest(new { error = Describe(added) });
        user.PendingSetup = false;
        user.DisplayName = Blank(request.DisplayName) ? null : request.DisplayName.Trim();

        user.Permissions |= MakiPermission.Admin;
        user.AllRootFolders = true;
        if (!ContentRating.IsValid(user.MaxContentRating)) user.MaxContentRating = ContentRating.Default;
        var updated = await userManager.UpdateAsync(user);
        if (!updated.Succeeded) return BadRequest(new { error = Describe(updated) });

        if (settings is not null && await settings.GetAsync(SetupCompleted, ct) is null &&
            !await db.RootFolders.AnyAsync(ct))
            await settings.SetAsync(SetupCompleted, "false", ct);
        await signInManager.SignInAsync(user, isPersistent: true);
        await auditLog.LogAsync(AuthEventType.SetupCompleted, username, user.Id, HttpContext, ct: ct);
        logger.LogInformation("First-run setup completed for {UserName}", username);
        return Ok(await CompleteSignInAsync(user, ct, alreadySignedIn: true));
    }

    [HttpGet("oidc/challenge"), AllowAnonymous, LoginRateLimit]
    public async Task<IActionResult> OidcChallenge(string? returnUrl) {
        if (!oidc.Enabled) {

            return NotFound();
        }
        var target = LocalOrRoot(returnUrl);
        var properties = new AuthenticationProperties {

            RedirectUri = $"/api/v1/auth/oidc/complete?returnUrl={Uri.EscapeDataString(target)}"
        };

        try { await HttpContext.ChallengeAsync(AuthSchemes.Oidc, properties); } catch (OpenIdConnectProtocolException ex) {
            logger.LogError(ex, "OIDC challenge failed");
            return SsoFailure("error.auth.ssoChallengeRejected");
        }
        return new EmptyResult();
    }

    [HttpGet("oidc/complete"), AllowAnonymous, LoginRateLimit]
    public async Task<IActionResult> OidcCallback(string? returnUrl, CancellationToken ct) {
        if (!oidc.Enabled) return NotFound();
        var external = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);

        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        if (!external.Succeeded || external.Principal is null) return SsoFailure("error.auth.ssoIncomplete");
        var claims = external.Principal.Claims.ToList();

        var subject = external.Principal.FindFirstValue("sub") ?? external.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Empty(subject)) {
            logger.LogWarning("Single sign-on returned no subject claim");
            return SsoFailure("error.auth.ssoNoSubject");
        }
        var resolved = await oidcSignIn.SignInAsync(AuthSchemes.Oidc, subject, claims, ct);
        if (resolved.User is null) {
            await auditLog.LogAsync(AuthEventType.LoginFailed,
                OidcClaimMapper.UserName(oidc, claims, subject), null, HttpContext,
                detail: $"single sign-on refused: {resolved.ErrorKey ?? resolved.RawError}", ct: ct);
            if (resolved.RawError is not null) logger.LogWarning("Single sign-on refused: {Error}", resolved.RawError);
            return SsoFailure(resolved.ErrorKey);
        }
        var user = resolved.User;
        await signInManager.SignInAsync(user, isPersistent: true);
        if (resolved.Provisioned || resolved.Linked)
            await auditLog.LogAsync(
                resolved.Provisioned ? AuthEventType.OidcProvisioned : AuthEventType.OidcLinked, user.UserName ?? "",
                user.Id, HttpContext, detail: $"subject {subject}", ct: ct);
        if (resolved.Linked && !resolved.Provisioned)
            await NotifyLinkedAsync(user.Id, OidcClaimMapper.UserName(oidc, claims, subject), ct);
        user.LastLoginAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        await auditLog.LogAsync(AuthEventType.LoginSucceeded, user.UserName ?? "", user.Id, HttpContext, detail: "single sign-on", ct: ct);

        return Redirect(LocalOrRoot(returnUrl));
    }

    [HttpGet("oidc/link"), LoginRateLimit, CookieSessionOnly]
    public async Task<IActionResult> OidcLink() {
        if (!oidc.Enabled) return NotFound();
        if (!OidcLinkIntent.IsValidFor(HttpContext, currentUser.UserId)) return LinkFailure("error.auth.ssoLinkNeedsPassword");
        var properties = new AuthenticationProperties {
            RedirectUri = "/api/v1/auth/oidc/link-complete",
            Items = { [OidcLinkIntent.PropertyKey] = currentUser.UserId.ToString(Inv) }};

        try { await HttpContext.ChallengeAsync(AuthSchemes.Oidc, properties); } catch (OpenIdConnectProtocolException ex) {
            logger.LogError(ex, "OIDC link challenge failed");
            return LinkFailure("error.auth.ssoChallengeRejected");
        }
        return new EmptyResult();
    }

    [HttpPost("oidc/link"), LoginRateLimit, CookieSessionOnly]
    public async Task<IActionResult> OidcLinkConfirm(ConfirmPasswordRequest request) {
        if (!oidc.Enabled) return NotFound();
        var user = await userManager.GetUserAsync(User);
        if (user is null) return Unauthorized();
        if (await OidcLoginAsync(user) is not null) return ConflictMsg("error.auth.ssoAlreadyLinked");
        if (await AccountCredentials.ConfirmPasswordAsync(userManager, signInManager, user, request.Password) is { } refused)
            return Fail(refused);
        OidcLinkIntent.Issue(HttpContext, user.Id);
        return NoContent();
    }

    [HttpGet("oidc/link-complete"), LoginRateLimit, CookieSessionOnly]
    public async Task<IActionResult> OidcLinkComplete(CancellationToken ct) {
        if (!oidc.Enabled) return NotFound();
        var external = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        OidcLinkIntent.Clear(HttpContext);
        if (!external.Succeeded || external.Principal is null) return LinkFailure("error.auth.ssoIncomplete");
        var subject = external.Principal.FindFirstValue("sub") ?? external.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Empty(subject)) return LinkFailure("error.auth.ssoNoSubject");
        var user = await userManager.GetUserAsync(User);
        if (user is null) return Unauthorized();

        if (external.Properties?.Items.TryGetValue(OidcLinkIntent.PropertyKey, out var linkUserId) != true ||
            linkUserId != user.Id.ToString(Inv))
            return LinkFailure("error.auth.ssoLinkNeedsPassword");
        var providerKey = OidcClaimMapper.ScopedProviderKey(oidc, subject);
        var existing = await userManager.FindByLoginAsync(AuthSchemes.Oidc, providerKey);
        if (existing is not null && existing.Id != user.Id) {

            return LinkFailure("error.auth.ssoAlreadyLinkedOther");
        }
        if (existing is null && await OidcLoginAsync(user) is not null) return LinkFailure("error.auth.ssoAlreadyLinked");
        if (existing is null) {
            var displayName = OidcClaimMapper.UserName(oidc, external.Principal.Claims.ToList(), subject);
            var result = await userManager.AddLoginAsync(user, new UserLoginInfo(AuthSchemes.Oidc, providerKey, displayName));
            if (!result.Succeeded) {
                logger.LogWarning("Could not link single sign-on to {UserName}: {Errors}",
                    user.UserName, string.Join("; ", result.Errors.Select(e => e.Description)));
                return LinkFailure("error.auth.ssoLinkFailed");
            }
            await auditLog.LogAsync(AuthEventType.OidcLinked, user.UserName ?? "", user.Id,
                HttpContext, detail: $"subject {subject}", ct: ct);
            await NotifyLinkedAsync(user.Id, displayName, ct);
        }
        return Redirect("/settings?oidcLinked=1");
    }

    Task NotifyLinkedAsync(int userId, string account, CancellationToken ct) =>
        inbox.RaiseAsync(
        InboxEventType.AccountSecurity,
        new InboxMessage("inbox.account.ssoLinked", InboxMessage.Args(new { account }), NotificationLevel.Warning, Url: "/settings"),
        InboxAudience.User(userId), ct);
    static string RecoveryCodeForm(string code) {
        var upper = code.ToUpperInvariant();
        return upper.Length == 10 ? $"{upper[..5]}-{upper[5..]}" : upper;
    }

    IActionResult SsoFailure(string? key) => Redirect("/login?ssoError=" + SsoErrorCodes.FromKey(key));
    IActionResult LinkFailure(string key) => Redirect("/settings?oidcLinkError=" + SsoErrorCodes.FromKey(key));
    string LocalOrRoot(string? returnUrl) =>
        !Empty(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : "/";
    async Task<MeDto> CompleteSignInAsync(MakiUser user, CancellationToken ct, bool alreadySignedIn = false) {
        user.LastLoginAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);

        HttpContext.User = await signInManager.CreateUserPrincipalAsync(user);
        AntiforgeryTokenMiddleware.IssueToken(HttpContext, antiforgery);
        if (!alreadySignedIn)
            await auditLog.LogAsync(AuthEventType.LoginSucceeded, user.UserName ?? "", user.Id, HttpContext, ct: ct);
        var oidcLogin = await OidcLoginAsync(user);
        return UserDtoMapper.ToMe(
            user, await RootFolderIdsAsync(user, ct), oidcLogin is not null, oidcLogin?.ProviderDisplayName,
            await Maki.Api.Auth.SingleUserMode.IsOnAsync(db, HttpContext.RequestServices?.GetService<IAppSettings>(), ct),
            await UserNameVisibility.LoginNamesVisibleAsync(HttpContext.RequestServices?.GetService<IAppSettings>(), ct));
    }

    async Task<IReadOnlyList<int>> RootFolderIdsAsync(MakiUser user, CancellationToken ct) =>
        user.AllRootFolders
            ? await db.RootFolders.Select(r => r.Id).ToListAsync(ct)
            : await db.UserRootFolders.Where(g => g.UserId == user.Id).Select(g => g.RootFolderId).ToListAsync(ct);
    async Task<UserLoginInfo?> OidcLoginAsync(MakiUser user) =>
        (await userManager.GetLoginsAsync(user)).FirstOrDefault(l => l.LoginProvider == AuthSchemes.Oidc);
    void BurnPasswordTime(string password) {
        _dummyHash ??= passwordHasher.HashPassword(new MakiUser(), Guid.NewGuid().ToString());
        passwordHasher.VerifyHashedPassword(new MakiUser(), _dummyHash, password);
    }

    static string Describe(IdentityResult result) => string.Join("; ", result.Errors.Select(e => e.Description));
}
