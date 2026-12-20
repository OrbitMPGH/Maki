namespace Maki.Api.Auth;

public sealed record OidcSignInResult(
    MakiUser? User, string? ErrorKey, object? ErrorArgs = null, string? RawError = null,
    bool Linked = false, bool Provisioned = false) {
    public static OidcSignInResult Fail(string key, object? args = null) => new(null, key, args);
    public static OidcSignInResult FailRaw(string message) => new(null, null, RawError: message);
}

public class OidcSignInService(
    MakiDbContext db, UserManager<MakiUser> userManager, OidcRuntimeOptions options, TimeProvider clock,
    ILogger<OidcSignInService> logger, IUserSnapshotCache snapshots, IHubContext<EventsHub> hub) {
    public async Task<OidcSignInResult> SignInAsync(string provider, string subject, IReadOnlyCollection<Claim> claims, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(subject)) return OidcSignInResult.Fail("error.auth.ssoNoSubject");
        // Scoped by the configured authority, not the bare subject: see OidcClaimMapper.ScopedProviderKey.
        var providerKey = OidcClaimMapper.ScopedProviderKey(options, subject);
        var user = await userManager.FindByLoginAsync(provider, providerKey);
        var linked = false;
        if (user is null) {
            bool linkFailed;
            (user, linked, linkFailed) = await MatchByEmailAsync(provider, providerKey, subject, claims, ct);
            if (linkFailed) return OidcSignInResult.Fail("error.auth.ssoLinkFailed");
        }
        if (user is null) {
            if (!options.AutoProvision) {
                logger.LogWarning("Rejected single sign-on for an unknown subject; auto-provisioning is off");
                return OidcSignInResult.Fail("error.auth.ssoNoAccountLinked");
            }
            return await ProvisionAsync(provider, providerKey, subject, claims, ct);
        }
        if (user.Disabled) return OidcSignInResult.Fail("error.auth.ssoAccountDisabled");
        // The placeholder the multi-user migration inserts owns the entire pre-upgrade library. Only
        // POST auth/setup may claim it: otherwise the first person the provider will authenticate —
        // which with auto-provisioning on is anyone in the realm — walks into somebody else's
        // library as an admin.
        if (user.PendingSetup) return OidcSignInResult.Fail("error.auth.ssoAccountNotSetUp");
        await ApplyClaimsAsync(user, provider, providerKey, subject, claims, ct);
        return new OidcSignInResult(user, null, Linked: linked);
    }

    private async Task<(MakiUser? User, bool Linked, bool LinkFailed)> MatchByEmailAsync(string provider, string providerKey, string subject, IReadOnlyCollection<Claim> claims, CancellationToken ct) {
        var email = OidcClaimMapper.Email(claims);
        if (string.IsNullOrWhiteSpace(email) || !OidcClaimMapper.EmailVerified(claims)) return (null, false, false);
        // Only an address Maki itself holds as confirmed counts: an unconfirmed one was typed by
        // somebody (or stored from an unverified claim) and proves nothing about who owns it.
        var normalized = userManager.NormalizeEmail(email);
        var matches = await db.Users.Where(u => u.NormalizedEmail == normalized && u.EmailConfirmed).Take(2).ToListAsync(ct);
        // Email is not unique in this schema (RequireUniqueEmail is off; this is a self-hosted app
        // with no mail server), so two accounts can legitimately share an address. Linking to a
        // guess would be a coin flip over whose library the caller gets.
        if (matches.Count != 1) return (null, false, false);
        var user = matches[0];
        if (user.PendingSetup) return (null, false, false);
        // An account already linked to a subject at this provider keeps that one. A second subject
        // claiming the same address is a different identity, not a reason to add a second way in.
        // Logins under an earlier authority do not count, so an account can re-link after
        // auth.oidcauthority moves.
        var authorityPrefix = $"{OidcClaimMapper.NormalizeAuthority(options.Authority)}|";
        var existingKeys = await db.UserLogins.Where(l => l.UserId == user.Id && l.LoginProvider == provider).Select(l => l.ProviderKey)
            .ToListAsync(ct);
        if (existingKeys.Any(k => k.StartsWith(authorityPrefix, StringComparison.Ordinal))) {
            logger.LogWarning("Refused to link a second single sign-on subject to {UserName} by email", user.UserName);
            return (null, false, false);
        }
        // Handed back unlinked so the caller refuses it as disabled instead of provisioning around it.
        if (user.Disabled) return (user, false, false);
        var displayName = OidcClaimMapper.UserName(options, claims, subject);
        var result = await userManager.AddLoginAsync(user, new UserLoginInfo(provider, providerKey, displayName));
        if (!result.Succeeded) {
            logger.LogWarning("Could not link single sign-on to {UserName}: {Errors}",
                user.UserName, string.Join("; ", result.Errors.Select(e => e.Description)));
            return (null, false, true);
        }
        logger.LogInformation("Linked single sign-on to existing account {UserName} by verified email", user.UserName);
        return (user, true, false);
    }

    private async Task<OidcSignInResult> ProvisionAsync(string provider, string providerKey, string subject, IReadOnlyCollection<Claim> claims, CancellationToken ct) {
        var userName = OidcClaimMapper.UserName(options, claims, subject);
        // A name collision is refused rather than resolved by suffixing or by linking: linking would
        // hand the new subject an existing person's library, and a silent "reader2" is a support
        // question nobody can answer later.
        if (await db.Users.AnyAsync(u => u.NormalizedUserName == userManager.NormalizeName(userName), ct)) {
            logger.LogWarning("Refused to provision {UserName} — an account with that name already exists", userName);
            return OidcSignInResult.Fail("error.auth.ssoUsernameExists");
        }
        // An unverified address is never stored: a later verified sign-in matches on stored
        // addresses, so keeping one here would let anyone claim another person's email in advance.
        var verifiedEmail = VerifiedEmail(claims);
        var user = new MakiUser {
            UserName = userName,
            Email = verifiedEmail,
            EmailConfirmed = verifiedEmail is not null,
            DisplayName = OidcClaimMapper.DisplayName(claims),
            Permissions = OidcClaimMapper.Map(options, claims, MakiPermissions.DefaultForNewUser),
            MaxContentRating = ContentRating.Safe,
            // Fail closed, exactly as a hand-created user does: an empty library until an admin
            // grants a root folder. The provider says who somebody is, never what they may read.
            AllRootFolders = false,
            CreatedAt = clock.GetUtcNow().UtcDateTime
        };
        // No password. PendingSetup stays false — that flag means "unclaimed placeholder", and this
        // account is fully real; it simply signs in through the provider.
        var created = await userManager.CreateAsync(user);
        if (!created.Succeeded) {
            var detail = string.Join("; ", created.Errors.Select(e => e.Description));
            logger.LogWarning("Could not provision {UserName}: {Errors}", userName, detail);
            return OidcSignInResult.FailRaw(detail);
        }
        var linked = await userManager.AddLoginAsync(user, new UserLoginInfo(provider, providerKey, userName));
        if (!linked.Succeeded) {
            // Without the link the account could never be signed into again and would block the name
            // forever, so it does not get to exist half-made.
            await userManager.DeleteAsync(user);
            return OidcSignInResult.Fail("error.auth.ssoLinkNewAccountFailed");
        }
        // Nobody is signed in yet, so the id is passed explicitly rather than read off the scope.
        await ReadingProfileSeeder.SeedAsync(db, user.Id, ct);
        logger.LogInformation("Provisioned {UserName} from single sign-on with {Permissions}", userName, user.Permissions);
        return new OidcSignInResult(user, null, Provisioned: true);
    }

    private async Task ApplyClaimsAsync(
        MakiUser user, string provider, string providerKey, string subject, IReadOnlyCollection<Claim> claims,
        CancellationToken ct) {
        var changed = false;
        var before = user.Permissions;
        using var adminLock = options.MapsPermissions && user.Permissions.Grants(MakiPermission.Admin)
            ? await AdminGuard.LockAsync(ct)
            : null;
        if (options.MapsPermissions) {
            var mapped = OidcClaimMapper.Map(options, claims, user.Permissions);
            if (user.Permissions.Grants(MakiPermission.Admin) && !mapped.Grants(MakiPermission.Admin) &&
                await new AdminGuard(db).IsLastAdminAsync(user.Id, ct)) {
                // Same rule as the Users page: dropping the last usable admin cannot be undone from
                // the UI, so a claim mapping does not get to do it either.
                logger.LogWarning(
                    "Single sign-on claims would remove Admin from {UserName}, the last administrator; keeping it", user.UserName);
                mapped |= MakiPermission.Admin;
            }
            if (mapped != user.Permissions) {
                logger.LogInformation("Single sign-on changed {UserName} from {Before} to {After}", user.UserName, user.Permissions, mapped);
                user.Permissions = mapped;
                changed = true;
            }
        }
        // A missing or unverified claim leaves the stored address alone.
        var email = VerifiedEmail(claims);
        if (email is not null && (!string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase) || !user.EmailConfirmed)) {
            user.Email = email;
            user.NormalizedEmail = userManager.NormalizeEmail(email);
            user.EmailConfirmed = true;
            changed = true;
        }
        if (changed) {
            await db.SaveChangesAsync(ct);
            snapshots.Evict(user.Id);
            OpdsAccessService.EvictUser(user.Id);
        }
        // Same as an edit on the Users page: taking access away ends other sessions and push
        // subscriptions, and hub connections keep the groups they joined with. The sign-in this is part
        // of issues its cookie afterwards, so it picks up the new stamp, and its page load re-posts
        // this device's subscription.
        var isAdmin = user.Permissions.Grants(MakiPermission.Admin);
        var revokeSessions = !isAdmin && (before & ~user.Permissions) != 0;
        if (revokeSessions) {
            await userManager.UpdateSecurityStampAsync(user);
            await WebPushSender.DropSubscriptionsAsync(db, user.Id, ct);
        }
        if (before.Grants(MakiPermission.Admin) != isAdmin || revokeSessions) await EventsHub.DisconnectUserAsync(hub, user.Id);
        await RefreshLoginDisplayNameAsync(user, provider, providerKey, subject, claims, ct);
    }

    private static string? VerifiedEmail(IReadOnlyCollection<Claim> claims) {
        var email = OidcClaimMapper.Email(claims);
        return !string.IsNullOrWhiteSpace(email) && OidcClaimMapper.EmailVerified(claims) ? email : null;
    }

    private async Task RefreshLoginDisplayNameAsync(
        MakiUser user, string provider, string providerKey, string subject, IReadOnlyCollection<Claim> claims,
        CancellationToken ct) {
        var freshName = OidcClaimMapper.UserName(options, claims, subject);
        try {
            var login = await db.UserLogins.FirstOrDefaultAsync(l => l.LoginProvider == provider && l.ProviderKey == providerKey && l.UserId == user.Id, ct);
            if (login is null || string.Equals(login.ProviderDisplayName, freshName, StringComparison.Ordinal)) return;
            login.ProviderDisplayName = freshName;
            await db.SaveChangesAsync(ct);
        } catch (Exception ex) {
            // Never fails the sign-in: the label is decoration, and the durable link is the subject.
            logger.LogWarning(ex, "Could not refresh the single sign-on display name for {UserName}", user.UserName);
        }
    }
}
