using System.Security.Cryptography;
using System.Text;
using Maki.Api.Auth;
using Maki.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Komga;

/// <summary>
/// Resolves a Komga client's credential to the OPDS token it stands for.
/// <para>
/// Three ways in, all carrying the same <c>UserApiKeyScope.Opds</c> token: the <c>X-API-Key</c>
/// header (Komga's own API keys), HTTP Basic with the token as the password (clients that only ask
/// for a username and password), and the session issued here after either succeeds. The session is
/// not optional: Komelia, KMReader for iOS and older Mihon trackers send nothing else after signing in.
/// It goes out as a cookie, as Komga's remember-me cookie to an app that asks to be remembered (Komelia
/// keeps no other), and as <c>X-Auth-Token</c> to one that sends that header (KMReader's background
/// downloads carry no cookie).
/// </para>
/// <para>
/// The session holds the token under data protection, so revoking or rotating the token, switching
/// either catalogue off or disabling the owner all apply to it at once. The cookie never authenticates
/// a POST that changes state and comes from a web page: that is the one unsafe method a page on the same
/// site can send cross-origin without a preflight. Browsers name the page in <c>Origin</c> or
/// <c>Sec-Fetch-Site</c>, which apps do not send. POSTs that only read opt out with
/// <see cref="KomgaReadOnlyPostAttribute"/>. A page cannot set <c>X-Auth-Token</c> without a preflight.
/// </para>
/// </summary>
public class KomgaAuthenticator(OpdsAccessService access, IDataProtectionProvider protection)
{
    public const string CookieName = "Maki.Komga";
    public const string RememberMeCookieName = "komga-remember-me";
    public const string ApiKeyHeader = "X-API-Key";
    public const string SessionHeader = "X-Auth-Token";

    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);

    private ITimeLimitedDataProtector Protector =>
        protection.CreateProtector("Maki.Komga.Session").ToTimeLimitedDataProtector();

    /// <returns>Null when no credential resolves to a user with the Komga API switched on.</returns>
    public async Task<OpdsAccess?> AuthenticateAsync(HttpContext http, CancellationToken ct)
    {
        var request = http.Request;
        var fromCookie = FromCookie(request, CookieName);
        var remembered = FromCookie(request, RememberMeCookieName);
        var presented = HeaderToken(request);
        var token = presented ?? Unprotect(request.Headers[SessionHeader].FirstOrDefault()) ??
                    (CookieAuthenticates(http) ? fromCookie ?? remembered : null);
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        if (await access.ResolveAsync(token, ct) is not { Komga: true } resolved)
        {
            return null;
        }

        if (presented is not null && presented != fromCookie)
        {
            Remember(http, CookieName, presented);
        }

        if (presented is not null && presented != remembered && request.Query["remember-me"] == "true")
        {
            Remember(http, RememberMeCookieName, presented);
        }

        if (presented is not null && request.Headers.ContainsKey(SessionHeader))
        {
            http.Response.Headers[SessionHeader] = Protector.Protect(presented, CookieLifetime);
        }

        return resolved;
    }

    private void Remember(HttpContext http, string name, string token) =>
        http.Response.Cookies.Append(name, Protector.Protect(token, CookieLifetime), new CookieOptions
        {
            HttpOnly = true,
            // Lax, as Komga's own session cookie is: Android's cookie store is what the Mihon
            // tracker reads from, and it is not a browser context that Strict was designed for.
            SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
            Secure = AuthRuntimeOptions.UseSecureCookie(http),
            Path = $"{http.Request.PathBase}/komga",
            MaxAge = CookieLifetime,
        });

    private string? FromCookie(HttpRequest request, string name) =>
        request.Cookies.TryGetValue(name, out var cookie) ? Unprotect(cookie) : null;

    private static bool CookieAuthenticates(HttpContext http) =>
        !HttpMethods.IsPost(http.Request.Method) ||
        (!http.Request.Headers.ContainsKey(HeaderNames.Origin) && !http.Request.Headers.ContainsKey("Sec-Fetch-Site")) ||
        http.GetEndpoint()?.Metadata.GetMetadata<KomgaReadOnlyPostAttribute>() is not null;

    private static string? HeaderToken(HttpRequest request)
    {
        if (request.Headers[ApiKeyHeader].FirstOrDefault() is { Length: > 0 } key)
        {
            return key;
        }

        return BasicCredential(request) is { Password: { Length: > 0 } password } ? password : null;
    }

    public static (string Name, string Password)? BasicCredential(HttpRequest request)
    {
        var authorization = request.Headers[HeaderNames.Authorization].FirstOrDefault();
        const string basic = "Basic ";
        if (authorization is null || !authorization.StartsWith(basic, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[basic.Length..].Trim()));
            var colon = decoded.IndexOf(':');
            return colon >= 0 ? (decoded[..colon], decoded[(colon + 1)..]) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private string? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return Protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
