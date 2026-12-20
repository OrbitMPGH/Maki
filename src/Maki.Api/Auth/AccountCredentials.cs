namespace Maki.Api.Auth;

public static class AccountCredentials {
    public static async Task<string?> ConfirmPasswordAsync(
        UserManager<MakiUser> users, SignInManager<MakiUser> signIn, MakiUser user, string? password, bool requirePassword = false) {
        if (!requirePassword && !await users.HasPasswordAsync(user)) return null;
        if (string.IsNullOrEmpty(password)) return "error.account.incorrectPassword";
        var check = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        if (check.IsLockedOut) return "error.account.lockedOut";
        return check.Succeeded ? null : "error.account.incorrectPassword";
    }

    public const string RecentSignInRequiredKey = "error.account.recentSignInRequired";
    public static readonly TimeSpan PasswordlessSignInWindow = TimeSpan.FromMinutes(10);
    public static async Task<MintProof> MintProofForAsync(UserManager<MakiUser> users, OidcRuntimeOptions oidc, MakiUser user) =>
        await PasswordLoginAvailableAsync(users, oidc, user) ? MintProof.Password : MintProof.RecentSignIn;
    public const string SignedInAtItem = ".maki.signedInAt";
    public const string RefreshingSignInItem = "maki.refreshingSignIn";
    public static void StampSignIn(HttpContext http, AuthenticationProperties properties, TimeProvider clock) {
        if (http.Items.ContainsKey(RefreshingSignInItem)) return;
        properties.Items.TryAdd(SignedInAtItem, clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
    }

    public static async Task RefreshSessionAsync(this SignInManager<MakiUser> signIn, MakiUser user, HttpContext http) {
        var items = http.Items;
        items[RefreshingSignInItem] = true;
        try { await signIn.RefreshSignInAsync(user); } finally { items.Remove(RefreshingSignInItem); }
    }

    public static DateTimeOffset? SessionSignedInAt(HttpContext? http) {
        var items = http?.Features.Get<Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature>()?
            .AuthenticateResult?.Properties?.Items;
        return items is not null && items.TryGetValue(SignedInAtItem, out var raw) &&
               DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;
    }

    public static TimeSpan RecentSignInLeft(DateTimeOffset? sessionSignedInAt, TimeProvider clock) {
        if (sessionSignedInAt is not { } at) return TimeSpan.Zero;
        var left = at + PasswordlessSignInWindow - clock.GetUtcNow();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    public static async Task<string?> ConfirmForMintAsync(
        UserManager<MakiUser> users, SignInManager<MakiUser> signIn, OidcRuntimeOptions oidc, MakiUser user,
        string? password, DateTimeOffset? sessionSignedInAt, TimeProvider clock) {
        if (await MintProofForAsync(users, oidc, user) == MintProof.Password)
            return await ConfirmPasswordAsync(users, signIn, user, password, requirePassword: true);
        return RecentSignInLeft(sessionSignedInAt, clock) > TimeSpan.Zero ? null : RecentSignInRequiredKey;
    }

    public static async Task<bool> PasswordLoginAvailableAsync(UserManager<MakiUser> users, OidcRuntimeOptions oidc, MakiUser user) =>
        await users.HasPasswordAsync(user) && (!oidc.OidcOnly || user.Permissions.Grants(MakiPermission.Admin));
}

public enum MintProof { Password, RecentSignIn }
