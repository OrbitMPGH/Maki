using System.Globalization;
using System.Text;

namespace Maki.Api.Auth;

/// <summary>
/// Refuses a browser connection to the events hub from a page on another origin. The hub rides the
/// session cookie and a WebSocket upgrade is not covered by CORS, while <c>SameSite=Lax</c> still
/// sends the cookie from a sibling host on the same site, so that page could otherwise open a
/// socket as the signed-in user and read their live events.
/// </summary>
public sealed class HubOriginMiddleware(RequestDelegate next)
{
    public const string HubPath = "/signalr/events";

    public Task InvokeAsync(HttpContext context, AuthRuntimeOptions authOptions)
    {
        if (context.Request.Path.StartsWithSegments(HubPath) && !IsAllowedOrigin(context, authOptions))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        return next(context);
    }

    /// <summary>
    /// No <c>Origin</c> is allowed: API-key scripts and native clients send none, and every browser
    /// sends one on a WebSocket upgrade and on the negotiate POST. One that is present has to name
    /// exactly the host and port the request arrived on.
    /// </summary>
    internal static bool IsAllowedOrigin(HttpContext context, AuthRuntimeOptions authOptions)
    {
        var values = context.Request.Headers.Origin;
        if (values.Count == 0)
        {
            return true;
        }

        if (values.Count > 1)
        {
            return false;
        }

        var raw = values[0];
        if (string.IsNullOrEmpty(raw) ||
            raw != raw.Trim() ||
            raw.EndsWith('/') ||
            raw.Contains('?') ||
            raw.Contains('#') ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var origin) ||
            (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps) ||
            origin.UserInfo.Length > 0 ||
            origin.AbsolutePath != "/")
        {
            return false;
        }

        if (context.Request.IsHttps)
        {
            if (origin.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }
        }
        else if (authOptions.RequireHttps && AuthRuntimeOptions.IsInsecureOrigin(raw))
        {
            return false;
        }

        // HttpRequest.Host turns punycode labels into Unicode while browsers send them as ASCII, so
        // both sides are compared in ASCII.
        var host = context.Request.Host;
        if (!host.HasValue ||
            AsciiHost(host.Host) is not { } requestHost ||
            !string.Equals(Unbracket(origin.IdnHost), requestHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Kestrel sees plain http behind a TLS proxy it does not trust, so a missing port defaults
        // by the scheme the browser used, not the one the request arrived with.
        var expectedPort = host.Port ?? (origin.Scheme == Uri.UriSchemeHttps ? 443 : 80);
        return origin.Port == expectedPort;
    }

    private static string? AsciiHost(string host)
    {
        host = Unbracket(host);
        if (Ascii.IsValid(host))
        {
            return host;
        }

        try
        {
            return new IdnMapping().GetAscii(host);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string Unbracket(string host) =>
        host.Length > 1 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
}
