using Microsoft.AspNetCore.DataProtection;

namespace Maki.Api.Auth;

public static class OidcLinkIntent {
    public const string CookieName = "Maki.OidcLinkIntent";
    public const string PropertyKey = "maki.linkUserId";
    const string CookiePath = "/api/v1/auth/oidc";
    const string Purpose = "Maki.OidcLinkIntent";
    static readonly TimeSpan Lifetime = Mins(5);
    public static void Issue(HttpContext context, int userId) {
        var token = Protector(context).Protect(userId.ToString(Inv), Lifetime);
        context.Response.Cookies.Append(
        CookieName, token,
        new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = AuthRuntimeOptions.UseSecureCookie(context), Path = CookiePath, MaxAge = Lifetime});
    }

    public static bool IsValidFor(HttpContext context, int userId) {
        var token = context.Request.Cookies[CookieName];
        if (Empty(token)) return false;
        try { return Protector(context).Unprotect(token) == userId.ToString(Inv); } catch (System.Security.Cryptography.CryptographicException) {

            return false;
        }
    }

    public static void Clear(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = CookiePath });
    static ITimeLimitedDataProtector Protector(HttpContext context) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose)
            .ToTimeLimitedDataProtector();
}
