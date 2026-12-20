namespace Maki.Api.Auth;

public class SecurityHeadersMiddleware(RequestDelegate next) {
    private const string StaticDirectives =
        "default-src 'self'; " + "script-src 'self'; " + "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob: https:; " +
        "media-src 'self' https:; " +
        "font-src 'self' data:; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'";
    private const string NonDocumentCsp = "default-src 'none'; frame-ancestors 'none'";
    private static string PolicyFor(HttpContext context) {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/assets", StringComparison.OrdinalIgnoreCase))
            return NonDocumentCsp;
        var host = context.Request.Host.Value;
        return string.IsNullOrEmpty(host)
            ? $"{StaticDirectives}; connect-src 'self'"
            : $"{StaticDirectives}; connect-src 'self' ws://{host} wss://{host}";
    }

    public async Task InvokeAsync(HttpContext context) {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        // no-referrer rather than same-origin: the OPDS catalogue carries its token in the path, so
        // any Referer leaving the origin from an OPDS-rendered page would carry the token with it.
        headers["Referrer-Policy"] = "no-referrer";
        headers["Content-Security-Policy"] = PolicyFor(context);
        await next(context);
    }
}
