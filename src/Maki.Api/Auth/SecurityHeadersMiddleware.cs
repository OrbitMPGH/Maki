namespace Maki.Api.Auth;

public class SecurityHeadersMiddleware(RequestDelegate next) {
    const string StaticDirectives =
        "default-src 'self'; " + "script-src 'self'; " + "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob: https:; " +
        "media-src 'self' https:; " +
        "font-src 'self' data:; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'";
    const string NonDocumentCsp = "default-src 'none'; frame-ancestors 'none'";
    static string PolicyFor(HttpContext context) {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/v1", OrdinalIgnoreCase) ||
            path.StartsWithSegments("/assets", OrdinalIgnoreCase))
            return NonDocumentCsp;
        var host = context.Request.Host.Value;
        return Empty(host)
            ? $"{StaticDirectives}; connect-src 'self'"
            : $"{StaticDirectives}; connect-src 'self' ws://{host} wss://{host}";
    }

    public async Task InvokeAsync(HttpContext context) {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";

        headers["Referrer-Policy"] = "no-referrer";
        headers["Content-Security-Policy"] = PolicyFor(context);
        await next(context);
    }
}
