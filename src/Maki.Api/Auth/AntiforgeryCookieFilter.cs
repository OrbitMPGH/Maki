using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Maki.Api.Auth;

public sealed class AntiforgeryCookieFilter(ILocalizer localizer, IAntiforgery antiforgery) : IAsyncAuthorizationFilter {
    public const string HeaderName = "X-XSRF-TOKEN";
    private static readonly HashSet<string> SafeMethods =
        new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS", "TRACE" };
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context) {
        var request = context.HttpContext.Request;
        if (SafeMethods.Contains(request.Method)) return;
        if (context.ActionDescriptor.EndpointMetadata.OfType<IAntiforgeryPolicy>()
            .Any(m => m is IgnoreAntiforgeryTokenAttribute))
            return;
        // Only the cookie scheme is browser-ambient. IdentityConstants.ApplicationScheme is the
        // AuthenticationType the Identity claims factory stamps on a cookie-signed principal.
        if (context.HttpContext.User.Identity?.AuthenticationType != IdentityConstants.ApplicationScheme) return;
        // The header only, never the __RequestVerificationToken form field ASP.NET would otherwise
        // fall back to. Another app on the same host is same-site, so it can read the XSRF-TOKEN
        // cookie and post it in a plain HTML form, which needs no CORS preflight. A custom header
        // does, and a cross-origin page cannot pass one. The SPA never posts a form.
        if (string.IsNullOrEmpty(request.Headers[HeaderName])) {
            Reject(context);
            return;
        }
        try { await antiforgery.ValidateRequestAsync(context.HttpContext); } catch (AntiforgeryValidationException) { Reject(context); }
    }

    private void Reject(AuthorizationFilterContext context) {
        // Not a ControllerBase, so ApiResults.Fail is unavailable here. This is the same
        // { code, error } shape it produces, built by hand.
        const string key = "error.auth.antiforgeryTokenInvalid";
        context.Result = new BadRequestObjectResult(new { code = key, error = localizer.Get(key) });
    }
}

public class AntiforgeryTokenMiddleware(RequestDelegate next, IAntiforgery antiforgery) {
    public const string CookieName = "XSRF-TOKEN";
    public async Task InvokeAsync(HttpContext context) {
        // Reissued on *every* GET, not only when the cookie is absent.
        //
        // An antiforgery token is bound to the identity it was issued to, so the one handed to an
        // anonymous visitor stops validating the moment they sign in — and a "only if missing" check
        // would keep serving that dead token, making every mutation after login fail with "invalid or
        // missing antiforgery token". Reissuing on each GET means the first read after any identity
        // change rebinds it. It costs an HMAC and a cookie header, which is nothing next to the
        // database work a typical GET here already does.
        if (HttpMethods.IsGet(context.Request.Method) && ShouldIssue(context)) IssueToken(context, antiforgery);
        await next(context);
    }

    internal static bool ShouldIssue(HttpContext context) {
        var identity = context.User.Identity;
        if (identity is { IsAuthenticated: true } && identity.AuthenticationType != IdentityConstants.ApplicationScheme)
            return false;
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/v1/mediacover", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/search/cover", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/suwayomi/thumbnail", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/signin/mosaic.webp", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/sourcemapping/compare/image", StringComparison.OrdinalIgnoreCase))
            return false;
        if (path.StartsWithSegments("/api/v1/preview", StringComparison.OrdinalIgnoreCase) &&
            (path.Value ?? string.Empty).Contains("/page/", StringComparison.OrdinalIgnoreCase))
            return false;
        if (path.StartsWithSegments("/api/v1/creditgroups/notices", StringComparison.OrdinalIgnoreCase) &&
            (path.Value ?? string.Empty).EndsWith("/image", StringComparison.OrdinalIgnoreCase))
            return false;
        if (path.StartsWithSegments("/api/v1/reader/chapter", StringComparison.OrdinalIgnoreCase)) {
            var value = path.Value ?? string.Empty;
            return !(value.Contains("/page/", StringComparison.OrdinalIgnoreCase) ||
                     value.Contains("/thumb/", StringComparison.OrdinalIgnoreCase));
        }
        return true;
    }

    public static void IssueToken(HttpContext context, IAntiforgery antiforgery) {
        var tokens = antiforgery.GetAndStoreTokens(context);
        if (tokens.RequestToken is null) return;
        context.Response.Cookies.Append(CookieName, tokens.RequestToken, new CookieOptions {
            // Readable by design — this is the half the SPA echoes back in a header. The secret half
            // is the antiforgery system's own companion cookie, which stays HttpOnly.
            HttpOnly = false,
            SameSite = SameSiteMode.Lax,
            Secure = AuthRuntimeOptions.UseSecureCookie(context),
            Path = "/"
        });
    }
}
