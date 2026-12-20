using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Maki.Api.Auth;

public sealed class AntiforgeryCookieFilter(ILocalizer localizer, IAntiforgery antiforgery) : IAsyncAuthorizationFilter {
    public const string HeaderName = "X-XSRF-TOKEN";
    static readonly HashSet<string> SafeMethods =
        new(OrdIgnoreCase) { "GET", "HEAD", "OPTIONS", "TRACE" };
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context) {
        var request = context.HttpContext.Request;
        if (SafeMethods.Contains(request.Method)) return;
        if (context.ActionDescriptor.EndpointMetadata.OfType<IAntiforgeryPolicy>()
            .Any(m => m is IgnoreAntiforgeryTokenAttribute))
            return;

        if (context.HttpContext.User.Identity?.AuthenticationType != IdentityConstants.ApplicationScheme) return;

        if (Empty(request.Headers[HeaderName])) {
            Reject(context);
            return;
        }
        try { await antiforgery.ValidateRequestAsync(context.HttpContext); } catch (AntiforgeryValidationException) { Reject(context); }
    }

    void Reject(AuthorizationFilterContext context) {

        const string key = "error.auth.antiforgeryTokenInvalid";
        context.Result = new BadRequestObjectResult(new { code = key, error = localizer.Get(key) });
    }
}

public class AntiforgeryTokenMiddleware(RequestDelegate next, IAntiforgery antiforgery) {
    public const string CookieName = "XSRF-TOKEN";
    public async Task InvokeAsync(HttpContext context) {

        if (HttpMethods.IsGet(context.Request.Method) && ShouldIssue(context)) IssueToken(context, antiforgery);
        await next(context);
    }

    internal static bool ShouldIssue(HttpContext context) {
        var identity = context.User.Identity;
        if (identity is { IsAuthenticated: true } && identity.AuthenticationType != IdentityConstants.ApplicationScheme)
            return false;
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/v1/mediacover", OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/search/cover", OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/suwayomi/thumbnail", OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/signin/mosaic.webp", OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api/v1/sourcemapping/compare/image", OrdinalIgnoreCase))
            return false;
        if (path.StartsWithSegments("/api/v1/preview", OrdinalIgnoreCase) &&
            (path.Value ?? "").Contains("/page/", OrdinalIgnoreCase))
            return false;
        if (path.StartsWithSegments("/api/v1/creditgroups/notices", OrdinalIgnoreCase) &&
            (path.Value ?? "").EndsWith("/image", OrdinalIgnoreCase))
            return false;
        if (path.StartsWithSegments("/api/v1/reader/chapter", OrdinalIgnoreCase)) {
            var value = path.Value ?? "";
            return !(value.Contains("/page/", OrdinalIgnoreCase) ||
                     value.Contains("/thumb/", OrdinalIgnoreCase));
        }
        return true;
    }

    public static void IssueToken(HttpContext context, IAntiforgery antiforgery) {
        var tokens = antiforgery.GetAndStoreTokens(context);
        if (tokens.RequestToken is null) return;
        context.Response.Cookies.Append(CookieName, tokens.RequestToken, new CookieOptions {

            HttpOnly = false,
            SameSite = SameSiteMode.Lax,
            Secure = AuthRuntimeOptions.UseSecureCookie(context),
            Path = "/"
        });
    }
}
