using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Inbox;
using Maki.Core.Notifications;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Maki.Api.Hubs;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System.Security.Claims;

namespace Maki.Api.Controllers;

/// <summary>
/// Sign-in, sign-out, first-run setup, and "who am I".
/// <para>
/// Every failure answers with one generic message. Distinguishing "no such user" from "wrong
/// password" from "account disabled" turns the login form into an account enumerator, and on an
/// instance reachable from the internet that is the first thing an attacker asks it.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/auth")]
public class AuthController(
    ILocalizer localizer,
    MakiDbContext db,
    UserManager<MakiUser> userManager,
    SignInManager<MakiUser> signInManager,
    IPasswordHasher<MakiUser> passwordHasher,
    IAntiforgery antiforgery,
    ICurrentUser currentUser,
    AuthEventLogger auditLog,
    OidcRuntimeOptions oidc,
    OidcSignInService oidcSignIn,
    TimeProvider clock,
    ILogger<AuthController> logger,
    InboxService inbox,
    IHubContext<EventsHub>? hub = null,
    IAppSettings? settings = null) : ControllerBase
{
    /// <summary>
    /// A real password hash to verify against when the username does not exist, so a miss costs the
    /// same PBKDF2 work as a hit. Without it, "unknown user" returns in microseconds while a wrong
    /// password takes the full 210,000 iterations — a difference an attacker can measure over the
    /// network and use to enumerate valid usernames.
    /// </summary>
    private static string? _dummyHash;

    /// <summary>
    /// 401 with a localized message, in the <c>{ code, error }</c> shape <see cref="Localization.ApiResults"/>
    /// gives every other status code. There is no <c>ApiResults.Unauthorized</c> helper to call because
    /// nothing else in the API answers 401 with a message body — this controller is the only caller.
    /// </summary>
    private IActionResult AuthUnauthorized(string key) =>
        Unauthorized(new { code = key, error = localizer.Get(key) });

    [HttpGet("me")]
    public async Task<IActionResult> Me(
        [FromHeader(Name = "X-Maki-TimeZone")] string? timeZone,
        [FromServices] IUserSettingsStore userSettings,
        [FromServices] IAppSettings appSettings,
        CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == currentUser.UserId, ct);
        if (user is null)
        {
            return AuthUnauthorized("error.auth.unauthorized");
        }

        try
        {
            await UserTimeZone.SeedAsync(userSettings, user.Id, timeZone, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Seeding the time zone for user {UserId} failed", user.Id);
        }

        var oidcLogin = await OidcLoginAsync(user);
        return Ok(UserDtoMapper.ToMe(
            user, await RootFolderIdsAsync(user, ct), oidcLogin is not null, oidcLogin?.ProviderDisplayName,
            await SingleUserMode.IsOnAsync(db, appSettings, ct),
            await UserNameVisibility.LoginNamesVisibleAsync(appSettings, ct)));
    }

    private const string UnknownName = "?";

    [HttpPost("login")]
    [AllowAnonymous]
    [LoginRateLimit]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequest request, [FromServices] AuthRuntimeOptions authOptions, CancellationToken ct)
    {
        // Before any account lookup, so it says nothing about which usernames exist.
        if (authOptions.SessionCookieWouldBeDropped(Request.Headers.Origin))
        {
            return this.Fail(localizer, "error.auth.httpsRequired");
        }

        var username = request.Username?.Trim();
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(request.Password))
        {
            return AuthUnauthorized("error.auth.signInFailed");
        }

        var user = await userManager.FindByNameAsync(username);

        // PendingSetup is refused here rather than being allowed to fail on a null password hash:
        // the placeholder account the migration creates must be claimable only through /auth/setup.
        if (user is null || user.Disabled || user.PendingSetup)
        {
            BurnPasswordTime(request.Password);
            // An unknown name is whatever was typed into the box, possibly a password, so nothing of
            // it is kept, not even its length.
            await auditLog.LogAsync(AuthEventType.LoginFailed, user is null ? UnknownName : username,
                user?.Id, HttpContext,
                detail: user is null ? "no such user" : user.Disabled ? "account disabled" : "account unclaimed", ct: ct);
            return AuthUnauthorized("error.auth.signInFailed");
        }

        // Local password login switched off for everyone but admins. Checked before the password is
        // verified, but after the same PBKDF2 time has been spent, so it stays indistinguishable from
        // every other failure — and so a refused account never accumulates lockout counts against a
        // password it was never allowed to use anyway.
        //
        // Admins are exempt unconditionally. An identity provider that is down, or whose client
        // secret has rotated, must not be able to lock the instance's owner out of their own library;
        // MAKI_ALLOW_LOCAL_LOGIN restores it for everyone else in the same situation.
        if (oidc.OidcOnly && !user.Permissions.Grants(MakiPermission.Admin))
        {
            BurnPasswordTime(request.Password);
            await auditLog.LogAsync(AuthEventType.LoginFailed, username, user.Id, HttpContext,
                detail: "password login disabled by auth.oidconly", ct: ct);
            return AuthUnauthorized("error.auth.signInFailed");
        }

        // Identity answers a locked-out account, or one with no password hash, without hashing
        // anything. Spending the same PBKDF2 time here keeps both indistinguishable from an unknown name.
        var lockedOut = await userManager.IsLockedOutAsync(user);
        if (lockedOut || !await userManager.HasPasswordAsync(user))
        {
            BurnPasswordTime(request.Password);
            if (lockedOut)
            {
                await auditLog.LogAsync(AuthEventType.LockedOut, username, user.Id, HttpContext, ct: ct);
            }
            else
            {
                await auditLog.LogAsync(AuthEventType.LoginFailed, username, user.Id, HttpContext,
                    detail: "no local password", ct: ct);
            }

            return AuthUnauthorized("error.auth.signInFailed");
        }

        var result = await signInManager.PasswordSignInAsync(
            user, request.Password, isPersistent: true, lockoutOnFailure: true);

        if (result.RequiresTwoFactor)
        {
            // PasswordSignInAsync has issued the short-lived two-factor cookie; the code goes to
            // POST auth/2fa. No session cookie exists yet.
            return Ok(new { requiresTwoFactor = true });
        }

        if (result.IsLockedOut)
        {
            await auditLog.LogAsync(AuthEventType.LockedOut, username, user.Id, HttpContext, ct: ct);
            // Still the generic message: confirming a lockout confirms the username exists.
            return AuthUnauthorized("error.auth.signInFailed");
        }

        if (!result.Succeeded)
        {
            await auditLog.LogAsync(AuthEventType.LoginFailed, username, user.Id, HttpContext,
                detail: "wrong password", ct: ct);
            return AuthUnauthorized("error.auth.signInFailed");
        }

        return Ok(await CompleteSignInAsync(user, ct));
    }

    /// <summary>
    /// Takes either a six-digit authenticator code or one of the recovery codes issued when two-factor
    /// was turned on. Anything that is not six digits is tried as a recovery code.
    /// </summary>
    [HttpPost("2fa")]
    [AllowAnonymous]
    [LoginRateLimit]
    public async Task<IActionResult> TwoFactor([FromBody] TwoFactorRequest request, CancellationToken ct)
    {
        var code = request.Code?.Replace(" ", string.Empty).Replace("-", string.Empty);
        if (string.IsNullOrEmpty(code))
        {
            return AuthUnauthorized("error.auth.invalidCode");
        }

        // Reads the two-factor cookie PasswordSignInAsync set; null means that step never happened
        // or the cookie expired, so there is nothing to complete.
        var user = await signInManager.GetTwoFactorAuthenticationUserAsync();
        if (user is null || user.Disabled || user.PendingSetup)
        {
            return AuthUnauthorized("error.auth.invalidCode");
        }

        var isAuthenticatorCode = code.Length == 6 && code.All(char.IsAsciiDigit);
        // Identity neither checks lockout nor counts a miss on the recovery-code path, so both happen
        // here, and a redeemed code is re-issued as the same persistent session the authenticator gives.
        var replayed = false;
        Microsoft.AspNetCore.Identity.SignInResult result;
        if (isAuthenticatorCode)
        {
            // Identity's own verify decides first; the step is only worked out for a code it accepts,
            // and only to refuse one that was already used.
            replayed = !await userManager.IsLockedOutAsync(user)
                && await userManager.VerifyTwoFactorTokenAsync(
                    user, userManager.Options.Tokens.AuthenticatorTokenProvider, code)
                && await TotpReplayGuard.IsReplayAsync(userManager, user, code);
            if (replayed)
            {
                await userManager.AccessFailedAsync(user);
                result = Microsoft.AspNetCore.Identity.SignInResult.Failed;
            }
            else
            {
                result = await signInManager.TwoFactorAuthenticatorSignInAsync(
                    code, isPersistent: true, rememberClient: request.RememberMachine);
            }
        }
        else
        {
            result = await userManager.IsLockedOutAsync(user)
                ? Microsoft.AspNetCore.Identity.SignInResult.LockedOut
                : await signInManager.TwoFactorRecoveryCodeSignInAsync(RecoveryCodeForm(code));
        }

        if (!isAuthenticatorCode && !result.Succeeded && !result.IsLockedOut)
        {
            await userManager.AccessFailedAsync(user);
        }

        if (!result.Succeeded)
        {
            await auditLog.LogAsync(AuthEventType.LoginFailed, user.UserName ?? string.Empty, user.Id,
                HttpContext, detail: result.IsLockedOut ? "locked out at 2fa"
                    : replayed ? "reused 2fa code"
                    : isAuthenticatorCode ? "wrong 2fa code" : "wrong recovery code", ct: ct);
            return AuthUnauthorized(replayed ? "error.account.totpReplayed" : "error.auth.invalidCode");
        }

        if (isAuthenticatorCode)
        {
            await TotpReplayGuard.RecordAsync(userManager, user, code);
        }

        if (!isAuthenticatorCode)
        {
            await signInManager.SignInWithClaimsAsync(user, isPersistent: true, [new Claim("amr", "mfa")]);

            // Worth its own row: each code works once, and a use the owner does not recognise is
            // the sign that their saved codes leaked.
            await auditLog.LogAsync(AuthEventType.UserUpdated, user.UserName ?? string.Empty, user.Id,
                HttpContext, detail: "two-factor recovery code redeemed", ct: ct);
        }

        return Ok(await CompleteSignInAsync(user, ct));
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var name = currentUser.UserName;
        var id = currentUser.UserId;
        await signInManager.SignOutAsync();
        // The hub keeps a connection in the groups it joined when it opened, so without this the
        // socket a tab holds would keep receiving this account's events after the next sign-in.
        if (hub is not null)
        {
            await EventsHub.DisconnectUserAsync(hub, id);
        }

        await auditLog.LogAsync(AuthEventType.LoggedOut, name, id, HttpContext, ct: ct);
        return NoContent();
    }

    /// <summary>
    /// Claims the placeholder account the multi-user migration created, which is both how a fresh
    /// install gets its first admin and how an upgraded single-user install gets a login without
    /// losing anything: the placeholder is user 1, and every per-user row already points at it.
    /// <para>
    /// Open without authentication by necessity — there is no account to authenticate as yet. What
    /// keeps that from being a backdoor is that it only ever touches a row with
    /// <see cref="MakiUser.PendingSetup"/> set, and there is exactly one of those, only ever created
    /// by the migration. Once claimed, this endpoint can do nothing at all.
    /// </para>
    /// </summary>
    [HttpPost("setup")]
    [AllowAnonymous]
    [LoginRateLimit]
    public async Task<IActionResult> Setup(
        [FromBody] SetupRequest request, [FromServices] AuthRuntimeOptions authOptions, CancellationToken ct)
    {
        if (authOptions.SessionCookieWouldBeDropped(Request.Headers.Origin))
        {
            return this.Fail(localizer, "error.auth.httpsRequired");
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.PendingSetup, ct);
        if (user is null)
        {
            return this.Conflict(localizer, "error.auth.setupAlreadyCompleted");
        }

        var username = request.Username?.Trim();
        if (string.IsNullOrEmpty(username))
        {
            return this.Fail(localizer, "error.auth.usernameRequired");
        }

        if (string.IsNullOrEmpty(request.Password))
        {
            return this.Fail(localizer, "error.auth.passwordRequired");
        }

        // SetUserNameAsync also refreshes NormalizedUserName, which the unique index and every lookup
        // depend on. A rejected password leaves the rename in place, which is harmless: the account
        // stays PendingSetup and the retry renames it again.
        if (!string.Equals(user.UserName, username, StringComparison.Ordinal))
        {
            var rename = await userManager.SetUserNameAsync(user, username);
            if (!rename.Succeeded)
            {
                return BadRequest(new { error = Describe(rename) });
            }
        }

        var added = await userManager.AddPasswordAsync(user, request.Password);
        if (!added.Succeeded)
        {
            return BadRequest(new { error = Describe(added) });
        }

        user.PendingSetup = false;
        user.DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim();
        // Belt and braces: the migration already set these, but setup is what makes the account
        // real and an admin that cannot administer would be unrecoverable.
        user.Permissions |= MakiPermission.Admin;
        user.AllRootFolders = true;
        if (!ContentRating.IsValid(user.MaxContentRating))
        {
            user.MaxContentRating = ContentRating.Default;
        }

        var updated = await userManager.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return BadRequest(new { error = Describe(updated) });
        }

        // An unset flag reads as "done" once a root folder exists, which the guide's own library step
        // creates, so a fresh install pins the guide open until the admin finishes or skips it. An
        // install upgrading into accounts already has a library and is left alone.
        if (settings is not null && await settings.GetAsync(SettingKeys.SetupCompleted, ct) is null &&
            !await db.RootFolders.AnyAsync(ct))
        {
            await settings.SetAsync(SettingKeys.SetupCompleted, "false", ct);
        }

        await signInManager.SignInAsync(user, isPersistent: true);
        await auditLog.LogAsync(AuthEventType.SetupCompleted, username, user.Id, HttpContext, ct: ct);
        logger.LogInformation("First-run setup completed for {UserName}", username);

        return Ok(await CompleteSignInAsync(user, ct, alreadySignedIn: true));
    }

    /// <summary>
    /// Starts a single sign-on. A plain redirect rather than a fetch: the browser has to leave the
    /// origin entirely, and the SPA links to this URL instead of calling it.
    /// </summary>
    [HttpGet("oidc/challenge")]
    [AllowAnonymous]
    [LoginRateLimit]
    public async Task<IActionResult> OidcChallenge([FromQuery] string? returnUrl)
    {
        if (!oidc.Enabled)
        {
            // 404 rather than 400: an instance with no provider configured should not confirm that
            // this endpoint is one of the things it has.
            return NotFound();
        }

        var target = LocalOrRoot(returnUrl);
        var properties = new AuthenticationProperties
        {
            // Where the handler sends the browser once the code has been exchanged and the result
            // deposited in the external cookie. Deliberately not OidcRuntimeOptions.CallbackPath:
            // that path is intercepted by the OIDC middleware itself on every request that matches
            // it, before routing ever sees it, so a second hop to the same path would re-enter the
            // handler with no code/state and fail with "message.State is null or empty" instead of
            // ever reaching OidcCallback below.
            RedirectUri = $"/api/v1/auth/oidc/complete?returnUrl={Uri.EscapeDataString(target)}"
        };

        // Not `return Challenge(...)`: ChallengeResult.ExecuteResultAsync runs the handler outside
        // this method's stack, so a synchronous provider error (e.g. PAR rejects the client
        // credentials) would surface as an unhandled 500 instead of a page the user can read.
        // Calling ChallengeAsync here directly lets us catch it and answer like every other SSO
        // failure.
        try
        {
            await HttpContext.ChallengeAsync(AuthSchemes.Oidc, properties);
        }
        catch (OpenIdConnectProtocolException ex)
        {
            logger.LogError(ex, "OIDC challenge failed");
            return SsoFailure("error.auth.ssoChallengeRejected");
        }
        catch (Exception ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            // Building the redirect reads the provider's discovery document: a provider that is down, or whose
            // name or certificate does not check out, throws an InvalidOperationException.
            logger.LogError(ex, "The identity provider could not be reached for a sign-in");
            return SsoFailure("error.auth.ssoProviderUnreachable");
        }

        return new EmptyResult();
    }

    /// <summary>
    /// Finishes a single sign-on: reads the provider's result out of the short-lived external cookie,
    /// resolves it to a Maki account, and issues the real session.
    /// <para>
    /// Anonymous by necessity — the caller has no Maki session yet, which is the point. What
    /// authenticates them is the external cookie, which only the OpenID Connect handler can write and
    /// only after it has validated a signed token against the provider's published keys.
    /// </para>
    /// </summary>
    [HttpGet("oidc/complete")]
    [AllowAnonymous]
    [LoginRateLimit]
    public async Task<IActionResult> OidcCallback([FromQuery] string? returnUrl, CancellationToken ct)
    {
        if (!oidc.Enabled)
        {
            return NotFound();
        }

        var external = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);

        // Read once, then dropped whatever happens next. It is a single-use handover, and leaving it
        // set would let a failed sign-in be retried by reloading the URL.
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

        if (!external.Succeeded || external.Principal is null)
        {
            return SsoFailure("error.auth.ssoIncomplete");
        }

        var claims = external.Principal.Claims.ToList();

        // Read directly rather than through SignInManager.GetExternalLoginInfoAsync, which looks for
        // ClaimTypes.NameIdentifier. MapInboundClaims is off so that claims keep the names the
        // provider actually sent — "groups" and "email", not the SOAP-era schema URIs — because the
        // permission and admin claims are configured by name, and a renamed claim would silently
        // match nothing. The cost is resolving the subject here.
        var subject = external.Principal.FindFirstValue("sub")
            ?? external.Principal.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(subject))
        {
            logger.LogWarning("Single sign-on returned no subject claim");
            return SsoFailure("error.auth.ssoNoSubject");
        }

        var resolved = await oidcSignIn.SignInAsync(AuthSchemes.Oidc, subject, claims, ct);
        if (resolved.User is null)
        {
            await auditLog.LogAsync(AuthEventType.LoginFailed,
                OidcClaimMapper.UserName(oidc, claims, subject), null, HttpContext,
                detail: $"single sign-on refused: {resolved.ErrorKey ?? resolved.RawError}", ct: ct);
            if (resolved.RawError is not null)
            {
                logger.LogWarning("Single sign-on refused: {Error}", resolved.RawError);
            }

            return SsoFailure(resolved.ErrorKey);
        }

        var user = resolved.User;
        await signInManager.SignInAsync(user, isPersistent: true);

        if (resolved.Provisioned || resolved.Linked)
        {
            await auditLog.LogAsync(
                resolved.Provisioned ? AuthEventType.OidcProvisioned : AuthEventType.OidcLinked,
                user.UserName ?? string.Empty, user.Id, HttpContext,
                detail: $"subject {subject}", ct: ct);
        }

        if (resolved.Linked && !resolved.Provisioned)
        {
            await NotifyLinkedAsync(user.Id, OidcClaimMapper.UserName(oidc, claims, subject), ct);
        }

        user.LastLoginAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        await auditLog.LogAsync(AuthEventType.LoginSucceeded, user.UserName ?? string.Empty, user.Id,
            HttpContext, detail: "single sign-on", ct: ct);

        // No antiforgery token is issued here: this is a redirect, and the SPA load that follows it is
        // a GET, which AntiforgeryTokenMiddleware reissues on unconditionally.
        return Redirect(LocalOrRoot(returnUrl));
    }

    /// <summary>
    /// Starts linking single sign-on to the account already signed in with a password — the
    /// self-service counterpart to <see cref="MatchByEmailAsync"/>'s automatic link, for an operator
    /// whose provider does not send a verified email or whose Maki account uses a different one.
    /// <para>
    /// No explicit CSRF defence beyond what the OIDC handler already does: an attacker who sends a
    /// signed-in victim this link cannot supply their own authorization code through it, because the
    /// callback is only accepted alongside the correlation cookie this exact challenge set — the
    /// state/PKCE round trip that already defends the ordinary sign-in flow defends this one too.
    /// </para>
    /// </summary>
    [HttpGet("oidc/link")]
    [LoginRateLimit]
    [CookieSessionOnly]
    public async Task<IActionResult> OidcLink()
    {
        if (!oidc.Enabled)
        {
            return NotFound();
        }

        if (!OidcLinkIntent.IsValidFor(HttpContext, currentUser.UserId))
        {
            return LinkFailure("error.auth.ssoLinkNeedsPassword");
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = "/api/v1/auth/oidc/link-complete",
            Items = { [OidcLinkIntent.PropertyKey] = currentUser.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        };

        // Not `return Challenge(...)`: see OidcChallenge above for why a deferred ChallengeResult
        // would turn a synchronous provider error into an unhandled 500 instead of a page the user
        // (already signed in, on the settings page) can read.
        try
        {
            await HttpContext.ChallengeAsync(AuthSchemes.Oidc, properties);
        }
        catch (OpenIdConnectProtocolException ex)
        {
            logger.LogError(ex, "OIDC link challenge failed");
            return LinkFailure("error.auth.ssoChallengeRejected");
        }
        catch (Exception ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(ex, "The identity provider could not be reached to link an account");
            return LinkFailure("error.auth.ssoProviderUnreachable");
        }

        return new EmptyResult();
    }

    /// <summary>
    /// Confirms the password before a link starts, since the link itself is a browser navigation
    /// that cannot carry one. See <see cref="OidcLinkIntent"/>. An account that already has a single
    /// sign-on login is refused: SSO-provisioned accounts have no password to confirm, and a second
    /// login on any account would let a stolen session attach the thief's own provider account.
    /// </summary>
    [HttpPost("oidc/link")]
    [LoginRateLimit]
    [CookieSessionOnly]
    public async Task<IActionResult> OidcLinkConfirm([FromBody] ConfirmPasswordRequest request)
    {
        if (!oidc.Enabled)
        {
            return NotFound();
        }

        var user = await userManager.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        if (await OidcLoginAsync(user) is not null)
        {
            return this.Conflict(localizer, "error.auth.ssoAlreadyLinked");
        }

        if (await AccountCredentials.ConfirmPasswordAsync(userManager, signInManager, user, request.Password) is { } refused)
        {
            return this.Fail(localizer, refused);
        }

        OidcLinkIntent.Issue(HttpContext, user.Id);
        return NoContent();
    }

    /// <summary>
    /// Finishes linking. Requires the caller to still be signed in with their own session — the
    /// Maki.Session cookie rides along on this top-level GET the same way it does on any other
    /// same-site navigation — so the account gaining the login is whoever asked, not whoever the
    /// external cookie says signed in.
    /// </summary>
    [HttpGet("oidc/link-complete")]
    [LoginRateLimit]
    [CookieSessionOnly]
    public async Task<IActionResult> OidcLinkComplete(CancellationToken ct)
    {
        if (!oidc.Enabled)
        {
            return NotFound();
        }

        var external = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        OidcLinkIntent.Clear(HttpContext);

        if (!external.Succeeded || external.Principal is null)
        {
            return LinkFailure("error.auth.ssoIncomplete");
        }

        var subject = external.Principal.FindFirstValue("sub")
            ?? external.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(subject))
        {
            return LinkFailure("error.auth.ssoNoSubject");
        }

        var user = await userManager.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        // Only a challenge started by OidcLink, for this account, carries the marker. An ordinary
        // sign-in challenge steered here by hand does not, and would otherwise link without the
        // password step.
        if (external.Properties?.Items.TryGetValue(OidcLinkIntent.PropertyKey, out var linkUserId) != true ||
            linkUserId != user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            return LinkFailure("error.auth.ssoLinkNeedsPassword");
        }

        var providerKey = OidcClaimMapper.ScopedProviderKey(oidc, subject);
        var existing = await userManager.FindByLoginAsync(AuthSchemes.Oidc, providerKey);
        if (existing is not null && existing.Id != user.Id)
        {
            // Refused rather than re-linked: moving it here would silently strip the login from
            // whoever it belonged to before.
            return LinkFailure("error.auth.ssoAlreadyLinkedOther");
        }

        if (existing is null && await OidcLoginAsync(user) is not null)
        {
            return LinkFailure("error.auth.ssoAlreadyLinked");
        }

        if (existing is null)
        {
            var displayName = OidcClaimMapper.UserName(oidc, external.Principal.Claims.ToList(), subject);
            var result = await userManager.AddLoginAsync(
                user, new UserLoginInfo(AuthSchemes.Oidc, providerKey, displayName));
            if (!result.Succeeded)
            {
                logger.LogWarning("Could not link single sign-on to {UserName}: {Errors}",
                    user.UserName, string.Join("; ", result.Errors.Select(e => e.Description)));
                return LinkFailure("error.auth.ssoLinkFailed");
            }

            await auditLog.LogAsync(AuthEventType.OidcLinked, user.UserName ?? string.Empty, user.Id,
                HttpContext, detail: $"subject {subject}", ct: ct);
            await NotifyLinkedAsync(user.Id, displayName, ct);
        }

        return Redirect("/settings?oidcLinked=1");
    }

    /// <summary>
    /// Tells the account's owner a login was attached to it. A link made from a stolen session is
    /// otherwise invisible to them, and it outlives a password change.
    /// </summary>
    private Task NotifyLinkedAsync(int userId, string account, CancellationToken ct) =>
        inbox.RaiseAsync(
            InboxEventType.AccountSecurity,
            new InboxMessage("inbox.account.ssoLinked", InboxMessage.Args(new { account }),
                NotificationLevel.Warning, Url: "/settings"),
            InboxAudience.User(userId),
            ct);

    /// <summary>
    /// Identity issues recovery codes as <c>XXXXX-XXXXX</c> in upper case and redeems only that exact
    /// string, so a code typed without the dash or in lower case is put back into that form.
    /// </summary>
    private static string RecoveryCodeForm(string code)
    {
        var upper = code.ToUpperInvariant();
        return upper.Length == 10 ? $"{upper[..5]}-{upper[5..]}" : upper;
    }

    /// <summary>
    /// Back to the login page with the reason in the query string. A redirect rather than a JSON
    /// error because the browser got here by a top-level navigation from the provider — there is no
    /// fetch waiting for a response body. Only a short <see cref="SsoErrorCodes"/> code travels, never
    /// a sentence: the login page words it in its own language, and a crafted link cannot put text
    /// of its own on the page.
    /// </summary>
    private IActionResult SsoFailure(string? key) =>
        Redirect("/login?ssoError=" + SsoErrorCodes.FromKey(key));

    /// <summary>Same idea as <see cref="SsoFailure(string)"/>, back to the settings page instead.</summary>
    private IActionResult LinkFailure(string key) =>
        Redirect("/settings?oidcLinkError=" + SsoErrorCodes.FromKey(key));

    /// <summary>
    /// Refuses anything that is not a path on this instance. Without it the return URL is an open
    /// redirect: an attacker sends a victim through a genuine Maki sign-in and lands them, freshly
    /// authenticated and trusting, on a page of the attacker's choosing.
    /// </summary>
    private string LocalOrRoot(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : "/";

    private async Task<MeDto> CompleteSignInAsync(MakiUser user, CancellationToken ct, bool alreadySignedIn = false)
    {
        user.LastLoginAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);

        // Hand back an antiforgery token bound to the identity the caller now has.
        //
        // A token is bound to the principal it was issued to, and the one the browser is holding was
        // issued while it was anonymous — so without this the very first mutation after signing in
        // fails with "invalid antiforgery token" until some GET happens to reissue. SignInAsync does
        // not update HttpContext.User within the request that calls it, so the principal is set here
        // first; otherwise the new token would be bound to the anonymous identity all over again.
        HttpContext.User = await signInManager.CreateUserPrincipalAsync(user);
        AntiforgeryTokenMiddleware.IssueToken(HttpContext, antiforgery);

        if (!alreadySignedIn)
        {
            await auditLog.LogAsync(AuthEventType.LoginSucceeded, user.UserName ?? string.Empty,
                user.Id, HttpContext, ct: ct);
        }

        var oidcLogin = await OidcLoginAsync(user);
        return UserDtoMapper.ToMe(
            user, await RootFolderIdsAsync(user, ct), oidcLogin is not null, oidcLogin?.ProviderDisplayName,
            await SingleUserMode.IsOnAsync(db, HttpContext.RequestServices?.GetService<IAppSettings>(), ct),
            await UserNameVisibility.LoginNamesVisibleAsync(HttpContext.RequestServices?.GetService<IAppSettings>(), ct));
    }

    private async Task<IReadOnlyList<int>> RootFolderIdsAsync(MakiUser user, CancellationToken ct) =>
        user.AllRootFolders
            ? await db.RootFolders.Select(r => r.Id).ToListAsync(ct)
            : await db.UserRootFolders.Where(g => g.UserId == user.Id).Select(g => g.RootFolderId).ToListAsync(ct);

    /// <summary>
    /// The account's single sign-on login, if any — its ProviderDisplayName is the provider's own
    /// username claim (see OidcClaimMapper.UserName), stored there at link time so the settings page
    /// can show who this account signs in as without asking the provider again.
    /// </summary>
    private async Task<UserLoginInfo?> OidcLoginAsync(MakiUser user) =>
        (await userManager.GetLoginsAsync(user)).FirstOrDefault(l => l.LoginProvider == AuthSchemes.Oidc);

    /// <summary>
    /// Spends the same PBKDF2 time a real verification would, so a failed lookup is not measurably
    /// faster than a failed password. The hash is built once per process with the *injected* hasher,
    /// so it carries the configured iteration count rather than the framework default.
    /// </summary>
    private void BurnPasswordTime(string password)
    {
        _dummyHash ??= passwordHasher.HashPassword(new MakiUser(), Guid.NewGuid().ToString());
        passwordHasher.VerifyHashedPassword(new MakiUser(), _dummyHash, password);
    }

    private static string Describe(IdentityResult result) =>
        string.Join("; ", result.Errors.Select(e => e.Description));
}
