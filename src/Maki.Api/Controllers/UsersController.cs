using System.Data;
using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

/// <summary>
/// Admin user management.
/// <para>
/// Three guards run through everything here, and they exist because the failure they prevent is
/// unrecoverable without shell access to the database: the instance must never end up with zero
/// usable admins. An admin cannot drop their own Admin flag, cannot disable or delete themselves,
/// and cannot remove the Admin flag from the last account that has it.
/// </para>
/// <para>
/// Session cookie only: an admin API key that leaked could otherwise create accounts, reset their
/// passwords or strip their second factor, all of which outlive revoking the key.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/users")]
[Authorize(Policy = Policies.Admin)]
[CookieSessionOnly]
public class UsersController(
    ILocalizer localizer,
    MakiDbContext db,
    UserManager<MakiUser> userManager,
    AdminGuard adminGuard,
    ICurrentUser currentUser,
    AuthEventLogger auditLog,
    TimeProvider clock,
    ILogger<UsersController> logger,
    OidcRuntimeOptions oidc,
    IHubContext<EventsHub> hub,
    IUserSnapshotCache snapshots,
    SignInManager<MakiUser> signInManager,
    KavitaUserResolver kavitaUser,
    AccountSecurityAlerts? alerts = null) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var users = await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(ct);
        var grants = await db.UserRootFolders.AsNoTracking().ToListAsync(ct);
        var linked = (await db.UserLogins.AsNoTracking()
            .Where(l => l.LoginProvider == AuthSchemes.Oidc)
            .Select(l => l.UserId)
            .ToListAsync(ct)).ToHashSet();

        return Ok(users.Select(u => UserDtoMapper.ToSummary(
            u,
            grants.Where(g => g.UserId == u.Id).Select(g => g.RootFolderId).ToList(),
            linked.Contains(u.Id))));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SaveUserRequest request, CancellationToken ct)
    {
        var username = request.Username?.Trim();
        if (string.IsNullOrEmpty(username))
        {
            return this.Fail(localizer, "error.users.usernameRequired");
        }

        if (string.IsNullOrEmpty(request.Password))
        {
            return this.Fail(localizer, "error.users.passwordRequired");
        }

        var rating = request.MaxContentRating;
        if (rating is not null && !ContentRating.IsValid(rating))
        {
            return this.Fail(localizer, "error.users.invalidContentRating",
                new { ratings = string.Join(", ", ContentRating.All) });
        }

        var user = new MakiUser
        {
            UserName = username,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
            // A conservative default rather than the instance-wide one: a new account should not
            // silently inherit whatever the admin set for themselves.
            Permissions = DefinedBitsOnly(request.Permissions) ?? MakiPermissions.DefaultForNewUser,
            MaxContentRating = rating ?? ContentRating.Safe,
            // Fail closed. A new user sees an empty library until they are granted a folder, rather
            // than the whole thing until someone remembers to restrict them.
            AllRootFolders = request.AllRootFolders ?? false,
            Disabled = request.Disabled ?? false,
            CreatedAt = clock.GetUtcNow().UtcDateTime
        };

        var created = await userManager.CreateAsync(user, request.Password);
        if (!created.Succeeded)
        {
            return BadRequest(new { error = Describe(created) });
        }

        await ReplaceRootFolderGrantsAsync(user, request.RootFolderIds, ct);

        // Explicit id, not the ambient scope: this is running as the admin who pressed Create.
        await ReadingProfileSeeder.SeedAsync(db, user.Id, ct);

        await auditLog.LogAsync(AuthEventType.UserCreated, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"created \"{username}\" with {user.Permissions}", ct: ct);
        logger.LogInformation("User {UserName} created by {Admin}", username, currentUser.UserName);

        return Ok(UserDtoMapper.ToSummary(user, await RootFolderIdsAsync(user, ct)));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] SaveUserRequest request, CancellationToken ct)
    {
        if (request.MaxContentRating is { } requestedRating && !ContentRating.IsValid(requestedRating))
        {
            return this.Fail(localizer, "error.users.invalidContentRating",
                new { ratings = string.Join(", ", ContentRating.All) });
        }

        using var adminLock = await AdminGuard.LockAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null)
        {
            return NotFound();
        }

        // SetUserNameAsync and ResetPasswordAsync each save every tracked change, so without this a
        // later refusal would leave the earlier edits committed while skipping the stamp rotation,
        // the hub disconnect and the audit row below.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var wasAdmin = user.Permissions.Grants(MakiPermission.Admin);
        var before = user.Permissions;
        var wasDisabled = user.Disabled;
        var stampBefore = user.SecurityStamp;
        var allFoldersBefore = user.AllRootFolders;
        var grantsBefore = request.RootFolderIds is null
            ? null
            : (await RootFolderIdsAsync(user, ct)).ToHashSet();

        if (DefinedBitsOnly(request.Permissions) is { } permissions)
        {
            var losingAdmin = wasAdmin && !permissions.Grants(MakiPermission.Admin);

            if (losingAdmin && user.Id == currentUser.UserId)
            {
                return this.Fail(localizer, "error.users.cannotRemoveOwnAdmin");
            }

            if (losingAdmin && await IsLastAdminAsync(user.Id, ct))
            {
                return this.Fail(localizer, "error.users.lastAdministrator");
            }

            user.Permissions = permissions;
        }

        if (request.Disabled is { } disabled)
        {
            if (disabled && user.Id == currentUser.UserId)
            {
                return this.Fail(localizer, "error.users.cannotDisableSelf");
            }

            if (disabled && user.Permissions.Grants(MakiPermission.Admin) && await IsLastAdminAsync(user.Id, ct))
            {
                return this.Fail(localizer, "error.users.lastAdministrator");
            }

            user.Disabled = disabled;
        }

        if (request.Username?.Trim() is { Length: > 0 } username &&
            !string.Equals(username, user.UserName, StringComparison.Ordinal))
        {
            var renamed = await userManager.SetUserNameAsync(user, username);
            if (!renamed.Succeeded)
            {
                return BadRequest(new { error = Describe(renamed) });
            }

            // Identity rotates the stamp on a rename. A rename is not an access change, and the name
            // claim is reloaded from the snapshot per request, so keep every session alive.
            user.SecurityStamp = stampBefore;
        }

        if (request.DisplayName is not null)
        {
            user.DisplayName = request.DisplayName.Trim() is { Length: > 0 } name ? name : null;
        }

        if (request.MaxContentRating is { } rating)
        {
            user.MaxContentRating = rating;
        }

        if (request.AllRootFolders is { } allFolders)
        {
            user.AllRootFolders = allFolders;
        }

        if (!string.IsNullOrEmpty(request.Password))
        {
            // An admin reset goes through the token, not through ChangePassword: the admin does not
            // know the current password and must not have to.
            var token = await userManager.GeneratePasswordResetTokenAsync(user);
            var reset = await userManager.ResetPasswordAsync(user, token, request.Password);
            if (!reset.Succeeded)
            {
                return BadRequest(new { error = Describe(reset) });
            }
        }

        await ReplaceRootFolderGrantsAsync(user, request.RootFolderIds, ct);
        await db.SaveChangesAsync(ct);

        // Only a change that takes access away, or a password reset, ends existing sessions. Permission
        // checks read the database per request and are current once the snapshot cache is evicted
        // below, so widening a grant or editing a name, rating or folder list must not sign anyone out.
        var revokeSessions = user.Disabled != wasDisabled
            || !string.IsNullOrEmpty(request.Password)
            || (!user.Permissions.Grants(MakiPermission.Admin) && (before & ~user.Permissions) != 0);
        IReadOnlyList<PushDevice>? devices = null;
        if (revokeSessions)
        {
            await userManager.UpdateSecurityStampAsync(user);
            devices = await WebPushSender.DropSubscriptionsAsync(db, user.Id, ct);
        }

        await transaction.CommitAsync(ct);
        snapshots.Evict(user.Id);
        OpdsAccessService.EvictUser(user.Id);
        kavitaUser.Invalidate();

        if (user.Id == currentUser.UserId && user.SecurityStamp != stampBefore)
        {
            await signInManager.RefreshSessionAsync(user, HttpContext);
        }

        var isAdmin = user.Permissions.Grants(MakiPermission.Admin);
        if (wasAdmin != isAdmin || user.Disabled || revokeSessions)
        {
            await EventsHub.DisconnectUserAsync(hub, user.Id);
        }

        if (user.Permissions != before)
        {
            await auditLog.LogAsync(AuthEventType.PermissionsChanged, currentUser.UserName, currentUser.UserId,
                HttpContext, detail: $"\"{user.UserName}\": {before} -> {user.Permissions}", ct: ct);
        }
        else
        {
            await auditLog.LogAsync(AuthEventType.UserUpdated, currentUser.UserName, currentUser.UserId,
                HttpContext, detail: $"updated \"{user.UserName}\"", ct: ct);
        }

        var rootFolderIds = await RootFolderIdsAsync(user, ct);
        var foldersChanged = allFoldersBefore != user.AllRootFolders
            || (!user.AllRootFolders && grantsBefore is not null && !grantsBefore.SetEquals(rootFolderIds));
        if (foldersChanged)
        {
            ReleaseOutlookService.Invalidate();
            ChapterFoldPreviewService.Invalidate();
            SeriesPageSharedCache.InvalidateScopeDependent();
        }

        if (alerts is not null && user.Id != currentUser.UserId)
        {
            if (!string.IsNullOrEmpty(request.Password))
            {
                await alerts.RaiseAsync(user.Id, AccountSecurityAlerts.PasswordReset, ct: ct, devices: devices);
            }

            if (user.Permissions != before)
            {
                await alerts.RaiseAsync(user.Id, AccountSecurityAlerts.PermissionsChanged, ct: ct, devices: devices);
            }

            if (foldersChanged)
            {
                await alerts.RaiseAsync(user.Id, AccountSecurityAlerts.FolderAccessChanged, ct: ct, devices: devices);
            }
        }

        return Ok(UserDtoMapper.ToSummary(user, rootFolderIds));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        using var adminLock = await AdminGuard.LockAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null)
        {
            return NotFound();
        }

        if (user.Id == currentUser.UserId)
        {
            return this.Fail(localizer, "error.users.cannotDeleteSelf");
        }

        if (user.Permissions.Grants(MakiPermission.Admin) && await IsLastAdminAsync(user.Id, ct))
        {
            return this.Fail(localizer, "error.users.lastAdministrator");
        }

        var name = user.UserName ?? string.Empty;
        // Holds the write lock from here on, or somebody who joins one of this account's requests in between
        // would lose it with the account.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await SeriesRequestPeople.ForgetAsync(db, user.Id, ct);
        await ChapterNoteCleanup.ForgetAuthorAsync(db, user.Id, ct);
        db.Users.Remove(user);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        snapshots.Evict(id);
        OpdsAccessService.EvictUser(id);
        kavitaUser.Invalidate();
        await EventsHub.DisconnectUserAsync(hub, id);

        await auditLog.LogAsync(AuthEventType.UserDeleted, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"deleted \"{name}\"", ct: ct);
        logger.LogInformation("User {UserName} deleted by {Admin}", name, currentUser.UserName);

        return NoContent();
    }

    /// <summary>
    /// Turns off another account's two-factor and clears its authenticator, for someone who lost
    /// their phone and their recovery codes. Refused on your own account: that goes through account
    /// settings, which ask for the password.
    /// </summary>
    [HttpPost("{id:int}/2fa/reset")]
    public async Task<IActionResult> ResetTwoFactor(int id, CancellationToken ct)
    {
        if (id == currentUser.UserId)
        {
            return this.Fail(localizer, "error.users.cannotResetOwnTwoFactor");
        }

        var user = await userManager.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return NotFound();
        }

        await userManager.SetTwoFactorEnabledAsync(user, false);
        await userManager.ResetAuthenticatorKeyAsync(user);
        await TotpReplayGuard.ClearAsync(userManager, user);
        var devices = await WebPushSender.DropSubscriptionsAsync(db, user.Id, ct);
        await EventsHub.DisconnectUserAsync(hub, user.Id);

        await auditLog.LogAsync(AuthEventType.TwoFactorDisabled, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"reset two-factor for \"{user.UserName}\"", ct: ct);
        if (alerts is not null)
        {
            await alerts.RaiseAsync(user.Id, AccountSecurityAlerts.TwoFactorReset, ct: ct, devices: devices);
        }

        logger.LogInformation("Two-factor reset for {UserName} by {Admin}", user.UserName, currentUser.UserName);

        return NoContent();
    }

    /// <summary>
    /// Removes another account's single sign-on login. Refused when it is that account's only way
    /// in, which would leave nobody able to sign in to it.
    /// </summary>
    [HttpDelete("{id:int}/oidc")]
    public async Task<IActionResult> UnlinkOidc(int id, CancellationToken ct)
    {
        var user = await userManager.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return NotFound();
        }

        var logins = (await userManager.GetLoginsAsync(user)).Where(l => l.LoginProvider == AuthSchemes.Oidc).ToList();
        if (logins.Count == 0)
        {
            return NotFound();
        }

        if (!await AccountCredentials.PasswordLoginAvailableAsync(userManager, oidc, user))
        {
            return this.Conflict(localizer, "error.users.onlySignInMethod");
        }

        foreach (var login in logins)
        {
            var removed = await userManager.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
            if (!removed.Succeeded)
            {
                return BadRequest(new { error = Describe(removed) });
            }
        }

        if (user.Id == currentUser.UserId)
        {
            await signInManager.RefreshSessionAsync(user, HttpContext);
        }

        await WebPushSender.DropSubscriptionsAsync(db, user.Id, ct);
        await EventsHub.DisconnectUserAsync(hub, user.Id);

        await auditLog.LogAsync(AuthEventType.UserUpdated, currentUser.UserName, currentUser.UserId,
            HttpContext, detail: $"removed single sign-on login from \"{user.UserName}\"", ct: ct);

        return NoContent();
    }

    /// <summary>
    /// The security audit trail. Newest first, bounded — the table is capped on write, and an
    /// unbounded read of it would be the largest response the API produces.
    /// </summary>
    [HttpGet("auditlog")]
    public async Task<IActionResult> AuditLog([FromQuery] int limit = 200, CancellationToken ct = default)
    {
        var events = await db.AuthEvents
            .AsNoTracking()
            .OrderByDescending(a => a.Id)
            .Take(Math.Clamp(limit, 1, 1000))
            .Select(a => new AuthEventDto(a.Timestamp, a.Type, a.UserId, a.UserName, a.ClientIp, a.UserAgent, a.Detail))
            .ToListAsync(ct);

        return Ok(events);
    }

    // An undefined bit stored today becomes a real grant the day a permission is appended there.
    private static MakiPermission? DefinedBitsOnly(MakiPermission? permissions) =>
        permissions & (MakiPermission.Admin | MakiPermissions.AllNonAdmin);

    private Task<bool> IsLastAdminAsync(int userId, CancellationToken ct) =>
        adminGuard.IsLastAdminAsync(userId, ct);

    private async Task ReplaceRootFolderGrantsAsync(
        MakiUser user, IReadOnlyList<int>? rootFolderIds, CancellationToken ct)
    {
        if (rootFolderIds is null)
        {
            return;
        }

        var existing = await db.UserRootFolders.Where(g => g.UserId == user.Id).ToListAsync(ct);
        db.UserRootFolders.RemoveRange(existing);

        // Filter against real root folders so a stale id from the client cannot create a grant that
        // the FK would reject on save.
        var valid = await db.RootFolders
            .Where(r => rootFolderIds.Contains(r.Id))
            .Select(r => r.Id)
            .ToListAsync(ct);

        foreach (var folderId in valid)
        {
            db.UserRootFolders.Add(new UserRootFolder { UserId = user.Id, RootFolderId = folderId });
        }

        await db.SaveChangesAsync(ct);
    }

    // The stored grants even for an all-folders account, so unticking "All root folders" in the editor
    // brings back the selection that was kept rather than every folder.
    private async Task<IReadOnlyList<int>> RootFolderIdsAsync(MakiUser user, CancellationToken ct) =>
        await db.UserRootFolders.Where(g => g.UserId == user.Id).Select(g => g.RootFolderId).ToListAsync(ct);

    private static string Describe(IdentityResult result) =>
        string.Join("; ", result.Errors.Select(e => e.Description));
}
