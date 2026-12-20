namespace Maki.Api.Auth;

public sealed class HubOriginMiddleware(RequestDelegate next) {
    public const string HubPath = "/signalr/events";
    public Task InvokeAsync(HttpContext context, AuthRuntimeOptions authOptions) {
        if (context.Request.Path.StartsWithSegments(HubPath) && !IsAllowedOrigin(context, authOptions)) {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        return next(context);
    }

    internal static bool IsAllowedOrigin(HttpContext context, AuthRuntimeOptions authOptions) {
        var values = context.Request.Headers.Origin;
        if (values.Count == 0) return true;
        if (values.Count > 1) return false;
        var raw = values[0];
        if (Empty(raw) || raw != raw.Trim() || raw.EndsWith('/') || raw.Contains('?') ||
            raw.Contains('#') ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var origin) ||
            (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps) ||
            origin.UserInfo.Length > 0 ||
            origin.AbsolutePath != "/")
            return false;
        if (context.Request.IsHttps) {
            if (origin.Scheme != Uri.UriSchemeHttps) return false;
        } else if (authOptions.RequireHttps && AuthRuntimeOptions.IsInsecureOrigin(raw)) return false;

        var host = context.Request.Host;
        if (!host.HasValue || AsciiHost(host.Host) is not { } requestHost ||
            !string.Equals(Unbracket(origin.IdnHost), requestHost, OrdinalIgnoreCase))
            return false;

        var expectedPort = host.Port ?? (origin.Scheme == Uri.UriSchemeHttps ? 443 : 80);
        return origin.Port == expectedPort;
    }

    static string? AsciiHost(string host) {
        host = Unbracket(host);
        if (Ascii.IsValid(host)) return host;
        try { return new IdnMapping().GetAscii(host); } catch (ArgumentException) { return null; }
    }

    static string Unbracket(string host) => host.Length > 1 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
}
