using Microsoft.AspNetCore.DataProtection;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Komga;

public class KomgaAuthenticator(OpdsAccessService access, IDataProtectionProvider protection) {
    public const string CookieName = "Maki.Komga";
    public const string ApiKeyHeader = "X-API-Key";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);
    private ITimeLimitedDataProtector Protector => protection.CreateProtector("Maki.Komga.Session").ToTimeLimitedDataProtector();
    public async Task<OpdsAccess?> AuthenticateAsync(HttpContext http, CancellationToken ct) {
        var request = http.Request;
        var fromCookie = request.Cookies.TryGetValue(CookieName, out var cookie) ? Unprotect(cookie) : null;
        var presented = HeaderToken(request);
        var token = presented ?? (CookieAuthenticates(http) ? fromCookie : null);
        if (string.IsNullOrEmpty(token)) return null;
        if (await access.ResolveAsync(token, ct) is not { Komga: true } resolved) return null;
        if (presented is not null && presented != fromCookie)
            http.Response.Cookies.Append(CookieName, Protector.Protect(presented, CookieLifetime), new CookieOptions {
                HttpOnly = true,
                // Lax, as Komga's own session cookie is: Android's cookie store is what the Mihon
                // tracker reads from, and it is not a browser context that Strict was designed for.
                SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
                Secure = AuthRuntimeOptions.UseSecureCookie(http),
                Path = $"{request.PathBase}/komga",
                MaxAge = CookieLifetime,
            });
        return resolved;
    }

    private static bool CookieAuthenticates(HttpContext http) =>
        !HttpMethods.IsPost(http.Request.Method) ||
        http.GetEndpoint()?.Metadata.GetMetadata<KomgaReadOnlyPostAttribute>() is not null;
    private static string? HeaderToken(HttpRequest request) {
        if (request.Headers[ApiKeyHeader].FirstOrDefault() is { Length: > 0 } key) return key;
        var authorization = request.Headers[HeaderNames.Authorization].FirstOrDefault();
        const string basic = "Basic ";
        if (authorization is null || !authorization.StartsWith(basic, StringComparison.OrdinalIgnoreCase)) return null;
        try {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[basic.Length..].Trim()));
            var colon = decoded.IndexOf(':');
            return colon >= 0 && colon < decoded.Length - 1 ? decoded[(colon + 1)..] : null;
        } catch (FormatException) { return null; }
    }

    private string? Unprotect(string value) {
        try { return Protector.Unprotect(value); } catch (CryptographicException) { return null; }
    }
}
