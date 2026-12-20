using Microsoft.AspNetCore.DataProtection;

namespace Maki.Api.Auth;

public static class OidcLinkIntent {
    public const string CookieName = "Maki.OidcLinkIntent";
    public const string PropertyKey = "maki.linkUserId";
    private const string CookiePath = "/api/v1/auth/oidc";
    private const string Purpose = "Maki.OidcLinkIntent";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    public static void Issue(HttpContext context, int userId) {
        var token = Protector(context).Protect(userId.ToString(CultureInfo.InvariantCulture), Lifetime);
        context.Response.Cookies.Append(
        CookieName, token,
        new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = AuthRuntimeOptions.UseSecureCookie(context), Path = CookiePath, MaxAge = Lifetime});
    }

    public static bool IsValidFor(HttpContext context, int userId) {
        var token = context.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(token)) return false;
        try { return Protector(context).Unprotect(token) == userId.ToString(CultureInfo.InvariantCulture); } catch (System.Security.Cryptography.CryptographicException) {
            // Expired, tampered with, or minted under a key ring that no longer exists.
            return false;
        }
    }

    public static void Clear(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = CookiePath });
    private static ITimeLimitedDataProtector Protector(HttpContext context) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose)
            .ToTimeLimitedDataProtector();
}
