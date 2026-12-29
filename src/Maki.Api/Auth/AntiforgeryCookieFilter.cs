using Maki.Api.Localization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Maki.Api.Auth;

/// <summary>
/// CSRF protection for state-changing requests, applied only to the requests that actually have a
/// CSRF surface.
/// <para>
/// A cookie session is sent by the browser on any request the attacker's page can provoke, so every
/// mutating endpoint needs a second factor the attacker cannot read cross-origin. <c>SameSite=Lax</c>
/// on the session cookie already blocks cross-site POST/PUT/DELETE; this is the defence in depth
/// behind it, and it is what still holds if the cookie policy is ever loosened.
/// </para>
/// <para>
/// Requests authenticated by an API key are skipped deliberately: a header credential is never sent
/// automatically by a browser, so there is nothing to forge — and requiring a token there would break
/// every script and third-party client for no security gain.
/// </para>
/// </summary>
public sealed class AntiforgeryCookieFilter(ILocalizer localizer, IAntiforgery antiforgery) : IAsyncAuthorizationFilter
{
    /// <summary>Matches <c>AntiforgeryOptions.HeaderName</c> in <c>AddMakiAuth</c> and the SPA's client.</summary>
    public const string HeaderName = "X-XSRF-TOKEN";

    private static readonly HashSet<string> SafeMethods =
        new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS", "TRACE" };

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var request = context.HttpContext.Request;

        if (SafeMethods.Contains(request.Method))
        {
            return;
        }

        if (context.ActionDescriptor.EndpointMetadata.OfType<IAntiforgeryPolicy>()
            .Any(m => m is IgnoreAntiforgeryTokenAttribute))
        {
            return;
        }

        // Only the cookie scheme is browser-ambient. IdentityConstants.ApplicationScheme is the
        // AuthenticationType the Identity claims factory stamps on a cookie-signed principal.
        if (context.HttpContext.User.Identity?.AuthenticationType != IdentityConstants.ApplicationScheme)
        {
            return;
        }

        // The header only, never the __RequestVerificationToken form field ASP.NET would otherwise
        // fall back to. Another app on the same host is same-site, so it can read the XSRF-TOKEN
        // cookie and post it in a plain HTML form, which needs no CORS preflight. A custom header
        // does, and a cross-origin page cannot pass one. The SPA never posts a form.
        if (string.IsNullOrEmpty(request.Headers[HeaderName]))
        {
            Reject(context);
            return;
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context.HttpContext);
        }
        catch (AntiforgeryValidationException)
        {
            Reject(context);
        }
    }

    private void Reject(AuthorizationFilterContext context)
    {
        // Not a ControllerBase, so ApiResults.Fail is unavailable here. This is the same
        // { code, error } shape it produces, built by hand.
        const string key = "error.auth.antiforgeryTokenInvalid";
        context.Result = new BadRequestObjectResult(new { code = key, error = localizer.Get(key) });
    }
}

/// <summary>
/// Publishes the antiforgery request token in a JavaScript-readable cookie so the SPA can echo it
/// back in the <c>X-XSRF-TOKEN</c> header.
/// <para>
/// This cookie is <em>not</em> the secret — the antiforgery system's own companion cookie is, and it
/// stays <c>HttpOnly</c>. Same-origin policy is what stops an attacker's page from reading this one,
/// which is the whole basis of the double-submit pattern.
/// </para>
/// </summary>
public class AntiforgeryTokenMiddleware(RequestDelegate next, IAntiforgery antiforgery)
{
    public const string CookieName = "XSRF-TOKEN";

    public async Task InvokeAsync(HttpContext context)
    {
        // Reissued on *every* GET, not only when the cookie is absent.
        //
        // An antiforgery token is bound to the identity it was issued to, so the one handed to an
        // anonymous visitor stops validating the moment they sign in — and a "only if missing" check
        // would keep serving that dead token, making every mutation after login fail with "invalid or
        // missing antiforgery token". Reissuing on each GET means the first read after any identity
        // change rebinds it. It costs an HMAC and a cookie header, which is nothing next to the
        // database work a typical GET here already does.
        if (HttpMethods.IsGet(context.Request.Method) && ShouldIssue(context))
        {
            IssueToken(context, antiforgery);
        }

        await next(context);
    }

    /// <summary>
    /// False for image and file GETs and for API-key requests. Neither feeds the SPA's token, and
    /// minting one stamps <c>Cache-Control: no-cache</c> and <c>Pragma</c> on the response and adds a
    /// <c>Set-Cookie</c> to every cover and page.
    /// </summary>
    internal static bool ShouldIssue(HttpContext context)
    {
        var identity = context.User.Identity;
        if (identity is { IsAuthenticated: true } && identity.AuthenticationType != IdentityConstants.ApplicationScheme)
        {
            return false;
        }

        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/v1/mediacover", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/search/cover", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/suwayomi/thumbnail", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/signin/mosaic.webp", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/sourcemapping/compare/image", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (path.StartsWithSegments("/api/v1/preview", StringComparison.OrdinalIgnoreCase) &&
            (path.Value ?? string.Empty).Contains("/page/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (path.StartsWithSegments("/api/v1/creditgroups/notices", StringComparison.OrdinalIgnoreCase) &&
            (path.Value ?? string.Empty).EndsWith("/image", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (path.StartsWithSegments("/api/v1/series", StringComparison.OrdinalIgnoreCase) &&
            (path.Value ?? string.Empty).Contains("/volume-cover/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (path.StartsWithSegments("/api/v1/reader/chapter", StringComparison.OrdinalIgnoreCase))
        {
            var value = path.Value ?? string.Empty;
            return !(value.Contains("/page/", StringComparison.OrdinalIgnoreCase) ||
                     value.Contains("/thumb/", StringComparison.OrdinalIgnoreCase));
        }

        return true;
    }

    /// <summary>
    /// Writes a freshly bound request token to the readable cookie. Also called straight after
    /// sign-in, where waiting for the next GET would leave a window in which a mutation fails once.
    /// </summary>
    public static void IssueToken(HttpContext context, IAntiforgery antiforgery)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        if (tokens.RequestToken is null)
        {
            return;
        }

        context.Response.Cookies.Append(CookieName, tokens.RequestToken, new CookieOptions
        {
            // Readable by design — this is the half the SPA echoes back in a header. The secret half
            // is the antiforgery system's own companion cookie, which stays HttpOnly.
            HttpOnly = false,
            SameSite = SameSiteMode.Lax,
            Secure = AuthRuntimeOptions.UseSecureCookie(context),
            Path = "/"
        });
    }
}
