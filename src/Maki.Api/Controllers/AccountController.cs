using System.Text.Encodings.Web;

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/account"), CookieSessionOnly]
public class AccountController(
    ILocalizer localizer, MakiDbContext db, UserManager<MakiUser> userManager, SignInManager<MakiUser> signInManager,
    ICurrentUser currentUser, AuthEventLogger auditLog, OidcRuntimeOptions oidc, TimeProvider clock, IUserSnapshotCache snapshots,
    IHubContext<EventsHub>? hub = null, AccountSecurityAlerts? alerts = null) : ControllerBase {
    private const int RecoveryCodeCount = 8;
    private Task AlertAsync(int userId, string key, CancellationToken ct, string? name = null, IReadOnlyList<PushDevice>? devices = null) =>
        alerts?.RaiseAsync(userId, key, name, ct, devices) ?? Task.CompletedTask;
    private async Task<MakiUser?> LoadAsync() => await userManager.FindByIdAsync(currentUser.UserId.ToString());
    private Task<bool> PasswordLoginAvailableAsync(MakiUser user) =>
        AccountCredentials.PasswordLoginAvailableAsync(userManager, oidc, user);
    private async Task<bool> IsOidcLinkedAsync(MakiUser user) =>
        oidc.Enabled && (await userManager.GetLoginsAsync(user)).Any(l => l.LoginProvider == AuthSchemes.Oidc);
    private async Task<IActionResult?> ConfirmPasswordAsync(MakiUser user, string? password, bool requirePassword = false) =>
        await AccountCredentials.ConfirmPasswordAsync(userManager, signInManager, user, password, requirePassword) is { } key
            ? this.Fail(localizer, key)
            : null;
    private async Task<IReadOnlyList<PushDevice>> DropLiveConnectionsAsync(int userId) {
        var devices = await WebPushSender.DropSubscriptionsAsync(db, userId, HttpContext?.RequestAborted ?? CancellationToken.None);
        if (hub is not null) await EventsHub.DisconnectUserAsync(hub, userId);
        return devices;
    }

    private async Task<string?> RefusedCodeAsync(MakiUser user, string code) {
        if (!await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code))
            return "error.account.invalidCode";
        if (await TotpReplayGuard.IsReplayAsync(userManager, user, code)) return "error.account.totpReplayed";
        await TotpReplayGuard.RecordAsync(userManager, user, code);
        return null;
    }

    [HttpPost("password"), LoginRateLimit]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct) {
        if (string.IsNullOrEmpty(request.CurrentPassword) || string.IsNullOrEmpty(request.NewPassword))
            return this.Fail(localizer, "error.account.passwordsRequired");
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        // Checked through the sign-in manager first so a wrong current password counts toward
        // lockout, the same as a failed login. The reply matches what ChangePasswordAsync gives.
        var check = await signInManager.CheckPasswordSignInAsync(user, request.CurrentPassword, lockoutOnFailure: true);
        if (check.IsLockedOut) return this.Fail(localizer, "error.account.lockedOut");
        if (!check.Succeeded)
            return BadRequest(new { error = Describe(IdentityResult.Failed(userManager.ErrorDescriber.PasswordMismatch())) });
        // The current password was just verified above, so this goes through a reset token instead of
        // ChangePasswordAsync, which would hash-verify it a second time.
        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        var result = await userManager.ResetPasswordAsync(user, token, request.NewPassword);
        if (!result.Succeeded) return BadRequest(new { error = Describe(result) });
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
    public async Task<IActionResult> TwoFactorStatus() {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        var available = await PasswordLoginAvailableAsync(user);
        return Ok(new {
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

    [HttpPost("2fa/setup")]
    public async Task<IActionResult> SetupTwoFactor() {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        if (user.TwoFactorEnabled) return this.Conflict(localizer, "error.account.twoFactorAlreadyEnabled");
        if (!await PasswordLoginAvailableAsync(user))
            return this.Conflict(localizer, await IsOidcLinkedAsync(user) ? "error.account.twoFactorDelegatedToSso" : "error.account.noPasswordLogin");
        // Always a fresh secret: reusing one across abandoned enrolment attempts means an old QR
        // screenshot still works.
        await userManager.ResetAuthenticatorKeyAsync(user);
        await TotpReplayGuard.ClearAsync(userManager, user);
        // Every stamp-rotating call here re-issues this device's cookie, as ChangePassword does.
        // Otherwise the next stamp validation, a minute away, signs the user out mid-enrolment.
        await signInManager.RefreshSessionAsync(user, HttpContext);
        await DropLiveConnectionsAsync(user.Id);
        var key = await userManager.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key)) {
            // No ApiResults helper answers 500 with a message body — nothing else in the API does
            // that today — so the { code, error } shape is built by hand here, the same as
            // ApiResults.Body would for any other status.
            const string failureKey = "error.account.authenticatorKeyFailed";
            return StatusCode(StatusCodes.Status500InternalServerError, new { code = failureKey, error = localizer.Get(failureKey) });
        }
        var label = UrlEncoder.Default.Encode(user.UserName ?? "user");
        var uri = $"otpauth://totp/Maki:{label}?secret={key}&issuer=Maki&digits=6";
        return Ok(new TwoFactorSetupDto(FormatKey(key), uri));
    }

    [HttpPost("2fa/enable"), LoginRateLimit]
    public async Task<IActionResult> EnableTwoFactor([FromBody] EnableTwoFactorRequest request, CancellationToken ct) {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        if (!await PasswordLoginAvailableAsync(user))
            return this.Conflict(localizer, await IsOidcLinkedAsync(user) ? "error.account.twoFactorDelegatedToSso" : "error.account.noPasswordLogin");
        var code = request.Code?.Replace(" ", string.Empty).Replace("-", string.Empty);
        if (string.IsNullOrEmpty(code)) return this.Fail(localizer, "error.account.codeRequired");
        if (await ConfirmPasswordAsync(user, request.Password) is { } refused) return refused;
        if (await RefusedCodeAsync(user, code) is { } refusal) return this.Fail(localizer, refusal);
        await userManager.SetTwoFactorEnabledAsync(user, true);
        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
        await signInManager.RefreshSessionAsync(user, HttpContext);
        var devices = await DropLiveConnectionsAsync(user.Id);
        await auditLog.LogAsync(AuthEventType.TwoFactorEnabled, user.UserName ?? string.Empty, user.Id, HttpContext, ct: ct);
        await AlertAsync(user.Id, AccountSecurityAlerts.TwoFactorEnabled, ct, devices: devices);
        // Shown once. Identity stores them hashed, so there is no second chance to read them.
        return Ok(new { recoveryCodes = codes ?? [] });
    }

    [HttpPost("2fa/recovery-codes"), LoginRateLimit]
    public async Task<IActionResult> RegenerateRecoveryCodes([FromBody] EnableTwoFactorRequest request, CancellationToken ct) {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        if (!user.TwoFactorEnabled) return this.Conflict(localizer, "error.account.twoFactorNotEnabled");
        var code = request.Code?.Replace(" ", string.Empty).Replace("-", string.Empty);
        if (string.IsNullOrEmpty(code)) return this.Fail(localizer, "error.account.codeRequired");
        if (await ConfirmPasswordAsync(user, request.Password, requirePassword: true) is { } refused) return refused;
        if (await RefusedCodeAsync(user, code) is { } refusal) return this.Fail(localizer, refusal);
        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
        await auditLog.LogAsync(AuthEventType.UserUpdated, user.UserName ?? string.Empty, user.Id,
            HttpContext, detail: "two-factor recovery codes regenerated", ct: ct);
        return Ok(new { recoveryCodes = codes ?? [] });
    }

    [HttpPost("2fa/disable"), LoginRateLimit]
    public async Task<IActionResult> DisableTwoFactor([FromBody] DisableTwoFactorRequest request, CancellationToken ct) {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        if (await ConfirmPasswordAsync(user, request.Password, requirePassword: true) is { } refused) return refused;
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
    public async Task<IActionResult> ListApiKeys(CancellationToken ct) {
        var keys = await db.UserApiKeys.AsNoTracking().Where(k => k.UserId == currentUser.UserId).OrderByDescending(k => k.Id)
            .Select(k => new ApiKeyDto(k.Id, k.Name, k.Prefix, k.Scope, k.CreatedAt, k.LastUsedAt, k.RevokedAt))
            .ToListAsync(ct);
        return Ok(keys);
    }

    [HttpGet("mint-proof")]
    public async Task<IActionResult> GetMintProof() {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        return Ok(
            new MintProofDto(
            await AccountCredentials.MintProofForAsync(userManager, oidc, user),
            (int)AccountCredentials.RecentSignInLeft(AccountCredentials.SessionSignedInAt(HttpContext), clock).TotalSeconds,
            await IsOidcLinkedAsync(user)));
    }

    [HttpPost("apikeys"), LoginRateLimit]
    public async Task<IActionResult> CreateApiKey([FromBody] CreateApiKeyRequest request, CancellationToken ct) {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) return this.Fail(localizer, "error.account.nameRequired");
        // The OPDS token has one home, the OPDS settings card (settings/opds), which mints, reveals and
        // rotates it. A second way to create one here left keys the card didn't know about.
        if (request.Scope == UserApiKeyScope.Opds) return this.Fail(localizer, "error.account.opdsKeyOnOpdsCard");
        // JsonStringEnumConverter deserializes an undefined numeric value (e.g. "7") into the enum
        // without complaint, and Full is the only scope this endpoint hands out.
        if (request.Scope != UserApiKeyScope.Full) return this.Fail(localizer, "error.account.invalidScope");
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        if (await AccountCredentials.ConfirmForMintAsync(userManager, signInManager, oidc, user, request.Password, AccountCredentials.SessionSignedInAt(HttpContext), clock)
            is { } refusal)
            return refusal == AccountCredentials.RecentSignInRequiredKey
                ? this.Forbidden(localizer, refusal)
                : this.Fail(localizer, refusal);
        var secret = ApiKeyCrypto.Generate();
        var key = new UserApiKey {
            UserId = currentUser.UserId, Name = name, KeyHash = ApiKeyCrypto.Hash(secret), Prefix = ApiKeyCrypto.Prefix(secret),
            Scope = request.Scope, CreatedAt = clock.GetUtcNow().UtcDateTime};
        db.UserApiKeys.Add(key);
        await db.SaveChangesAsync(ct);
        await auditLog.LogAsync(AuthEventType.ApiKeyCreated, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"{request.Scope} key \"{name}\"", ct: ct);
        await AlertAsync(currentUser.UserId, AccountSecurityAlerts.ApiKeyCreated, ct, name);
        return Ok(new CreatedApiKeyDto(new ApiKeyDto(key.Id, key.Name, key.Prefix, key.Scope, key.CreatedAt, null, null), secret));
    }

    [HttpDelete("apikeys/{id:int}")]
    public async Task<IActionResult> RevokeApiKey(int id, CancellationToken ct) {
        var key = await db.UserApiKeys.FirstOrDefaultAsync(k => k.Id == id && k.UserId == currentUser.UserId, ct);
        if (key is null) return NotFound();
        if (key.RevokedAt is null) {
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

    [HttpDelete("oidc")]
    public async Task<IActionResult> UnlinkOidc(CancellationToken ct) {
        var user = await LoadAsync();
        if (user is null) return Unauthorized();
        var logins = (await userManager.GetLoginsAsync(user)).Where(l => l.LoginProvider == AuthSchemes.Oidc).ToList();
        if (logins.Count == 0) return NotFound();
        if (!await PasswordLoginAvailableAsync(user)) return this.Conflict(localizer, "error.account.onlySignInMethod");
        foreach (var login in logins) {
            var removed = await userManager.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
            if (!removed.Succeeded) return BadRequest(new { error = Describe(removed) });
        }
        // RemoveLoginAsync rotates the security stamp.
        await signInManager.RefreshSessionAsync(user, HttpContext);
        await DropLiveConnectionsAsync(user.Id);
        await auditLog.LogAsync(AuthEventType.UserUpdated, user.UserName ?? string.Empty, user.Id,
            HttpContext, detail: "single sign-on login removed", ct: ct);
        return NoContent();
    }

    [HttpPost("sessions/revoke-all")]
    public async Task<IActionResult> RevokeSessions(CancellationToken ct) {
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

    [HttpPut("contentrating")]
    public async Task<IActionResult> SetContentRating([FromBody] string? rating, CancellationToken ct) {
        if (!currentUser.Has(MakiPermission.ChangeContentRating)) return Forbid();
        if (!ContentRating.IsValid(rating))
            return this.Fail(localizer, "error.account.invalidContentRating", new { ratings = string.Join(", ", ContentRating.All) });
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == currentUser.UserId, ct);
        if (user is null) return Unauthorized();
        user.MaxContentRating = rating!;
        await db.SaveChangesAsync(ct);
        snapshots.Evict(user.Id);
        return NoContent();
    }

    private static string FormatKey(string key) {
        var result = new StringBuilder();
        for (var i = 0; i < key.Length; i += 4) {
            if (i > 0) result.Append(' ');
            result.Append(key.AsSpan(i, Math.Min(4, key.Length - i)));
        }
        return result.ToString().ToLowerInvariant();
    }

    private static string Describe(IdentityResult result) => string.Join("; ", result.Errors.Select(e => e.Description));
}
