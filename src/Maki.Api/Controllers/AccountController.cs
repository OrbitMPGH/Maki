using System.Text;
using System.Text.Encodings.Web;
using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Maki.Api.Hubs;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

/// <summary>
/// What a user manages about their own account: password, two-factor, API keys, and signing every
/// other session out. Nothing here needs a permission — it is all self-service — but everything is
/// scoped to <see cref="ICurrentUser.UserId"/> and never accepts a user id from the request.
/// <para>
/// Session cookie only: an API key that could manage its own account could mint a successor or
/// enrol its own authenticator before anyone noticed it leaked.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/account")]
[CookieSessionOnly]
public class AccountController(
    ILocalizer localizer,
    MakiDbContext db,
    UserManager<MakiUser> userManager,
    SignInManager<MakiUser> signInManager,
    ICurrentUser currentUser,
    AuthEventLogger auditLog,
    OidcRuntimeOptions oidc,
    TimeProvider clock,
    IUserSnapshotCache snapshots,
    IHubContext<EventsHub>? hub = null,
    AccountSecurityAlerts? alerts = null) : ControllerBase
{
    private const int RecoveryCodeCount = 8;

    private Task AlertAsync(
        int userId, string key, CancellationToken ct, string? name = null, IReadOnlyList<PushDevice>? devices = null) =>
        alerts?.RaiseAsync(userId, key, name, ct, devices) ?? Task.CompletedTask;

    private async Task<MakiUser?> LoadAsync() =>
        await userManager.FindByIdAsync(currentUser.UserId.ToString());

    /// <summary>
    /// Whether this user can sign in with a password at all. A second factor only protects a login
    /// path that exists: a user with no password hash (SSO-provisioned, never set one) or one refused
    /// password login by <c>auth.oidconly</c> (non-admins) has no such path, so setup is pointless —
    /// not because SSO is assumed to cover it, but because there is nothing here for 2FA to guard.
    /// A user who still has a working password path (oidconly off, or an admin, who is exempt from
    /// it) keeps full access to 2FA regardless of any linked SSO login.
    /// </summary>
    private Task<bool> PasswordLoginAvailableAsync(MakiUser user) =>
        AccountCredentials.PasswordLoginAvailableAsync(userManager, oidc, user);

    /// <summary>
    /// Whether this account has a linked, enabled single sign-on login. Feeds only the
    /// <c>ssoDelegated</c> flag shown to the client; <see cref="PasswordLoginAvailableAsync"/> is
    /// what actually gates enrolment, since a linked account with a working password login keeps
    /// full access to 2FA.
    /// </summary>
    private async Task<bool> IsOidcLinkedAsync(MakiUser user) =>
        oidc.Enabled && (await userManager.GetLoginsAsync(user)).Any(l => l.LoginProvider == AuthSchemes.Oidc);

    /// <summary>Null when the password checks out or the account has none; otherwise the refusal.</summary>
    private async Task<IActionResult?> ConfirmPasswordAsync(MakiUser user, string? password, bool requirePassword = false) =>
        await AccountCredentials.ConfirmPasswordAsync(userManager, signInManager, user, password, requirePassword) is { } key
            ? this.Fail(localizer, key)
            : null;

    /// <summary>
    /// A stamp rotation kills the other devices' cookies at the next stamp check, but a socket that
    /// is already open authenticated only at its handshake and would keep receiving this user's
    /// events, and a push subscription would keep receiving pushes. This device's client reconnects
    /// with its refreshed cookie and re-posts its own subscription. Returns the devices it forgot.
    /// </summary>
    private async Task<IReadOnlyList<PushDevice>> DropLiveConnectionsAsync(int userId)
    {
        var devices = await WebPushSender.DropSubscriptionsAsync(
            db, userId, HttpContext?.RequestAborted ?? CancellationToken.None);
        if (hub is not null)
        {
            await EventsHub.DisconnectUserAsync(hub, userId);
        }

        return devices;
    }

    /// <summary>
    /// Null when the authenticator code is one Identity accepts and that has not been used before, and
    /// then remembers it; otherwise the key to refuse with.
    /// </summary>
    private async Task<string?> RefusedCodeAsync(MakiUser user, string code)
    {
        if (!await userManager.VerifyTwoFactorTokenAsync(
                user, userManager.Options.Tokens.AuthenticatorTokenProvider, code))
        {
            return "error.account.invalidCode";
        }

        if (await TotpReplayGuard.IsReplayAsync(userManager, user, code))
        {
            return "error.account.totpReplayed";
        }

        await TotpReplayGuard.RecordAsync(userManager, user, code);
        return null;
    }

    [HttpPost("password")]
    [LoginRateLimit]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.CurrentPassword) || string.IsNullOrEmpty(request.NewPassword))
        {
            return this.Fail(localizer, "error.account.passwordsRequired");
        }

        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        // Checked through the sign-in manager first so a wrong current password counts toward
        // lockout, the same as a failed login. The reply matches what ChangePasswordAsync gives.
        var check = await signInManager.CheckPasswordSignInAsync(user, request.CurrentPassword, lockoutOnFailure: true);
        if (check.IsLockedOut)
        {
            return this.Fail(localizer, "error.account.lockedOut");
        }

        if (!check.Succeeded)
        {
            return BadRequest(new { error = Describe(IdentityResult.Failed(userManager.ErrorDescriber.PasswordMismatch())) });
        }

        // The current password was just verified above, so this goes through a reset token instead of
        // ChangePasswordAsync, which would hash-verify it a second time.
        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        var result = await userManager.ResetPasswordAsync(user, token, request.NewPassword);
        if (!result.Succeeded)
        {
            return BadRequest(new { error = Describe(result) });
        }

        // Setting the password rotates the security stamp, which invalidates every issued cookie,
        // including the one making this request. Re-issuing it here keeps the user signed in on this
        // device while every other session dies, which is the behaviour a password change should have.
        await signInManager.RefreshSessionAsync(user, HttpContext);
        var devices = await DropLiveConnectionsAsync(user.Id);
        await auditLog.LogAsync(AuthEventType.PasswordChanged, user.UserName ?? string.Empty, user.Id, HttpContext, ct: ct);
        await AlertAsync(user.Id, AccountSecurityAlerts.PasswordChanged, ct, devices: devices);
        return NoContent();
    }

    [HttpGet("2fa")]
    public async Task<IActionResult> TwoFactorStatus()
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        var available = await PasswordLoginAvailableAsync(user);
        return Ok(new
        {
            enabled = user.TwoFactorEnabled,
            // Separate from available: actions that confirm the password demand it whenever one is
            // stored, even when auth.oidconly stops it signing in.
            hasPassword = await userManager.HasPasswordAsync(user),
            hasAuthenticator = await userManager.GetAuthenticatorKeyAsync(user) is { Length: > 0 },
            recoveryCodesLeft = await userManager.CountRecoveryCodesAsync(user),
            available,
            // Only when enrolment is actually refused and SSO is why: a linked account that still
            // has a working password login is not delegated, so the setup button stays.
            ssoDelegated = !available && await IsOidcLinkedAsync(user)
        });
    }

    /// <summary>
    /// Issues (or reissues) the shared secret and the <c>otpauth://</c> URI the authenticator app
    /// scans. Enabling is a separate call that requires a working code — otherwise a user could lock
    /// themselves out of their own account by enrolling a secret they never successfully scanned.
    /// </summary>
    [HttpPost("2fa/setup")]
    public async Task<IActionResult> SetupTwoFactor()
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        if (user.TwoFactorEnabled)
        {
            return this.Conflict(localizer, "error.account.twoFactorAlreadyEnabled");
        }

        if (!await PasswordLoginAvailableAsync(user))
        {
            return this.Conflict(localizer, await IsOidcLinkedAsync(user)
                ? "error.account.twoFactorDelegatedToSso"
                : "error.account.noPasswordLogin");
        }

        // Always a fresh secret: reusing one across abandoned enrolment attempts means an old QR
        // screenshot still works.
        await userManager.ResetAuthenticatorKeyAsync(user);
        await TotpReplayGuard.ClearAsync(userManager, user);
        // Every stamp-rotating call here re-issues this device's cookie, as ChangePassword does.
        // Otherwise the next stamp validation, a minute away, signs the user out mid-enrolment.
        await signInManager.RefreshSessionAsync(user, HttpContext);
        await DropLiveConnectionsAsync(user.Id);
        var key = await userManager.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key))
        {
            // No ApiResults helper answers 500 with a message body — nothing else in the API does
            // that today — so the { code, error } shape is built by hand here, the same as
            // ApiResults.Body would for any other status.
            const string failureKey = "error.account.authenticatorKeyFailed";
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { code = failureKey, error = localizer.Get(failureKey) });
        }

        var label = UrlEncoder.Default.Encode(user.UserName ?? "user");
        var uri = $"otpauth://totp/Maki:{label}?secret={key}&issuer=Maki&digits=6";

        return Ok(new TwoFactorSetupDto(FormatKey(key), uri));
    }

    /// <summary>
    /// Requires the account password as well as a code: a hijacked session enrolling an
    /// authenticator of its own would lock the owner out of password sign-in.
    /// </summary>
    [HttpPost("2fa/enable")]
    [LoginRateLimit]
    public async Task<IActionResult> EnableTwoFactor([FromBody] EnableTwoFactorRequest request, CancellationToken ct)
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        if (!await PasswordLoginAvailableAsync(user))
        {
            return this.Conflict(localizer, await IsOidcLinkedAsync(user)
                ? "error.account.twoFactorDelegatedToSso"
                : "error.account.noPasswordLogin");
        }

        var code = request.Code?.Replace(" ", string.Empty).Replace("-", string.Empty);
        if (string.IsNullOrEmpty(code))
        {
            return this.Fail(localizer, "error.account.codeRequired");
        }

        if (await ConfirmPasswordAsync(user, request.Password) is { } refused)
        {
            return refused;
        }

        if (await RefusedCodeAsync(user, code) is { } refusal)
        {
            return this.Fail(localizer, refusal);
        }

        await userManager.SetTwoFactorEnabledAsync(user, true);
        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
        await signInManager.RefreshSessionAsync(user, HttpContext);
        var devices = await DropLiveConnectionsAsync(user.Id);
        await auditLog.LogAsync(AuthEventType.TwoFactorEnabled, user.UserName ?? string.Empty, user.Id, HttpContext, ct: ct);
        await AlertAsync(user.Id, AccountSecurityAlerts.TwoFactorEnabled, ct, devices: devices);

        // Shown once. Identity stores them hashed, so there is no second chance to read them.
        return Ok(new { recoveryCodes = codes ?? [] });
    }

    /// <summary>
    /// Replaces the recovery codes with a fresh set, for someone down to their last few. Asks for the
    /// password and a current authenticator code, the same proof enabling takes, since a hijacked
    /// session minting codes of its own would hold a way past the second factor.
    /// </summary>
    [HttpPost("2fa/recovery-codes")]
    [LoginRateLimit]
    public async Task<IActionResult> RegenerateRecoveryCodes(
        [FromBody] EnableTwoFactorRequest request, CancellationToken ct)
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        if (!user.TwoFactorEnabled)
        {
            return this.Conflict(localizer, "error.account.twoFactorNotEnabled");
        }

        var code = request.Code?.Replace(" ", string.Empty).Replace("-", string.Empty);
        if (string.IsNullOrEmpty(code))
        {
            return this.Fail(localizer, "error.account.codeRequired");
        }

        if (await ConfirmPasswordAsync(user, request.Password, requirePassword: true) is { } refused)
        {
            return refused;
        }

        if (await RefusedCodeAsync(user, code) is { } refusal)
        {
            return this.Fail(localizer, refusal);
        }

        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
        await auditLog.LogAsync(AuthEventType.UserUpdated, user.UserName ?? string.Empty, user.Id,
            HttpContext, detail: "two-factor recovery codes regenerated", ct: ct);

        return Ok(new { recoveryCodes = codes ?? [] });
    }

    /// <summary>
    /// Requires the account password. Turning off a second factor is exactly the action a hijacked
    /// session would want, so it must not be reachable with the session cookie alone.
    /// </summary>
    [HttpPost("2fa/disable")]
    [LoginRateLimit]
    public async Task<IActionResult> DisableTwoFactor([FromBody] DisableTwoFactorRequest request, CancellationToken ct)
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        if (await ConfirmPasswordAsync(user, request.Password, requirePassword: true) is { } refused)
        {
            return refused;
        }

        await userManager.SetTwoFactorEnabledAsync(user, false);
        // Clear the secret too, so re-enabling forces a fresh enrolment rather than silently
        // reactivating whatever app still has the old one.
        await userManager.ResetAuthenticatorKeyAsync(user);
        await TotpReplayGuard.ClearAsync(userManager, user);
        await signInManager.RefreshSessionAsync(user, HttpContext);
        var devices = await DropLiveConnectionsAsync(user.Id);
        await auditLog.LogAsync(AuthEventType.TwoFactorDisabled, user.UserName ?? string.Empty, user.Id, HttpContext, ct: ct);
        await AlertAsync(user.Id, AccountSecurityAlerts.TwoFactorDisabled, ct, devices: devices);
        return NoContent();
    }

    [HttpGet("apikeys")]
    public async Task<IActionResult> ListApiKeys(CancellationToken ct)
    {
        var keys = await db.UserApiKeys
            .AsNoTracking()
            .Where(k => k.UserId == currentUser.UserId)
            .OrderByDescending(k => k.Id)
            .Select(k => new ApiKeyDto(k.Id, k.Name, k.Prefix, k.Scope, k.CreatedAt, k.LastUsedAt, k.RevokedAt))
            .ToListAsync(ct);

        return Ok(keys);
    }

    /// <summary>
    /// What minting an API key or OPDS token will ask this account for, so the forms can show a
    /// password field or say a fresh sign-in is needed before anyone presses Create.
    /// </summary>
    [HttpGet("mint-proof")]
    public async Task<IActionResult> GetMintProof()
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        return Ok(new MintProofDto(
            await AccountCredentials.MintProofForAsync(userManager, oidc, user),
            (int)AccountCredentials.RecentSignInLeft(AccountCredentials.SessionSignedInAt(HttpContext), clock).TotalSeconds,
            await IsOidcLinkedAsync(user)));
    }

    /// <summary>
    /// Requires the account password when it can sign in with one, or a sign-in within the last ten
    /// minutes when it cannot: a key outlives the session that minted it, through a password change
    /// and "sign out everywhere" alike.
    /// </summary>
    [HttpPost("apikeys")]
    [LoginRateLimit]
    public async Task<IActionResult> CreateApiKey([FromBody] CreateApiKeyRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return this.Fail(localizer, "error.account.nameRequired");
        }

        // The OPDS token has one home, the OPDS settings card (settings/opds), which mints, reveals and
        // rotates it. A second way to create one here left keys the card didn't know about.
        if (request.Scope == UserApiKeyScope.Opds)
        {
            return this.Fail(localizer, "error.account.opdsKeyOnOpdsCard");
        }

        // JsonStringEnumConverter deserializes an undefined numeric value (e.g. "7") into the enum
        // without complaint, and Full is the only scope this endpoint hands out.
        if (request.Scope != UserApiKeyScope.Full)
        {
            return this.Fail(localizer, "error.account.invalidScope");
        }

        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        if (await AccountCredentials.ConfirmForMintAsync(
                userManager, signInManager, oidc, user, request.Password, AccountCredentials.SessionSignedInAt(HttpContext), clock)
            is { } refusal)
        {
            return refusal == AccountCredentials.RecentSignInRequiredKey
                ? this.Forbidden(localizer, refusal)
                : this.Fail(localizer, refusal);
        }

        var secret = ApiKeyCrypto.Generate();
        var key = new UserApiKey
        {
            UserId = currentUser.UserId,
            Name = name,
            KeyHash = ApiKeyCrypto.Hash(secret),
            Prefix = ApiKeyCrypto.Prefix(secret),
            Scope = request.Scope,
            CreatedAt = clock.GetUtcNow().UtcDateTime
        };

        db.UserApiKeys.Add(key);
        await db.SaveChangesAsync(ct);
        await auditLog.LogAsync(AuthEventType.ApiKeyCreated, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"{request.Scope} key \"{name}\"", ct: ct);
        await AlertAsync(currentUser.UserId, AccountSecurityAlerts.ApiKeyCreated, ct, name);

        return Ok(new CreatedApiKeyDto(
            new ApiKeyDto(key.Id, key.Name, key.Prefix, key.Scope, key.CreatedAt, null, null),
            secret));
    }

    [HttpDelete("apikeys/{id:int}")]
    public async Task<IActionResult> RevokeApiKey(int id, CancellationToken ct)
    {
        var key = await db.UserApiKeys
            .FirstOrDefaultAsync(k => k.Id == id && k.UserId == currentUser.UserId, ct);
        if (key is null)
        {
            return NotFound();
        }

        if (key.RevokedAt is null)
        {
            // Revoked, not deleted: the row stays visible in the UI and keeps the audit trail
            // meaningful. A revoked key authenticates nothing.
            key.RevokedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            Services.OpdsAccessService.EvictUser(currentUser.UserId);
            await auditLog.LogAsync(AuthEventType.ApiKeyRevoked, currentUser.UserName, currentUser.UserId,
                HttpContext, detail: $"{key.Scope} key \"{key.Name}\"", ct: ct);
        }

        return NoContent();
    }

    /// <summary>
    /// Removes the account's single sign-on login. Refused when it is the only way in, since the
    /// account would then have no login at all.
    /// </summary>
    [HttpDelete("oidc")]
    public async Task<IActionResult> UnlinkOidc(CancellationToken ct)
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        var logins = (await userManager.GetLoginsAsync(user)).Where(l => l.LoginProvider == AuthSchemes.Oidc).ToList();
        if (logins.Count == 0)
        {
            return NotFound();
        }

        if (!await PasswordLoginAvailableAsync(user))
        {
            return this.Conflict(localizer, "error.account.onlySignInMethod");
        }

        foreach (var login in logins)
        {
            var removed = await userManager.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
            if (!removed.Succeeded)
            {
                return BadRequest(new { error = Describe(removed) });
            }
        }

        // RemoveLoginAsync rotates the security stamp.
        await signInManager.RefreshSessionAsync(user, HttpContext);
        await DropLiveConnectionsAsync(user.Id);
        await auditLog.LogAsync(AuthEventType.UserUpdated, user.UserName ?? string.Empty, user.Id,
            HttpContext, detail: "single sign-on login removed", ct: ct);
        return NoContent();
    }

    /// <summary>
    /// Signs out every session including this one's siblings, by rotating the security stamp that
    /// every issued cookie is validated against. Takes effect within the stamp validator's interval.
    /// </summary>
    [HttpPost("sessions/revoke-all")]
    public async Task<IActionResult> RevokeSessions(CancellationToken ct)
    {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();

        await userManager.UpdateSecurityStampAsync(user);
        // Keep the caller signed in on this device, otherwise "sign out everywhere" also signs you
        // out here, which reads as a bug rather than a feature.
        await signInManager.RefreshSessionAsync(user, HttpContext);
        await DropLiveConnectionsAsync(user.Id);
        await auditLog.LogAsync(AuthEventType.SessionsRevoked, user.UserName ?? string.Empty, user.Id, HttpContext, ct: ct);
        return NoContent();
    }

    /// <summary>
    /// The user's own content rating ceiling. Requires
    /// <see cref="MakiPermission.ChangeContentRating"/> — an admin can always set it for them, which
    /// is what makes a locked-down account for a child possible.
    /// </summary>
    [HttpPut("contentrating")]
    public async Task<IActionResult> SetContentRating([FromBody] string? rating, CancellationToken ct)
    {
        if (!currentUser.Has(MakiPermission.ChangeContentRating))
        {
            return Forbid();
        }

        if (!ContentRating.IsValid(rating))
        {
            return this.Fail(localizer, "error.account.invalidContentRating",
                new { ratings = string.Join(", ", ContentRating.All) });
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == currentUser.UserId, ct);
        if (user is null) return Unauthorized();

        user.MaxContentRating = rating!;
        await db.SaveChangesAsync(ct);
        snapshots.Evict(user.Id);
        return NoContent();
    }

    /// <summary>Groups the base32 secret so it can be typed by hand when a QR code cannot be scanned.</summary>
    private static string FormatKey(string key)
    {
        var result = new StringBuilder();
        for (var i = 0; i < key.Length; i += 4)
        {
            if (i > 0) result.Append(' ');
            result.Append(key.AsSpan(i, Math.Min(4, key.Length - i)));
        }
        return result.ToString().ToLowerInvariant();
    }

    private static string Describe(IdentityResult result) =>
        string.Join("; ", result.Errors.Select(e => e.Description));
}
