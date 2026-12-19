using System.Net;
using Maki.Api.Services;
using Serilog.Core;
using Serilog.Events;

namespace Maki.Api.Logging;

public sealed class AccessLogMiddleware(RequestDelegate next, AccessLogWriter writer)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var started = DateTimeOffset.Now;
        // Capture before SPA fallback rewrites Request.Path to /index.html.
        var target = AccessLogLine.Target(context.Request);
        var failed = true;
        try
        {
            await next(context);
            failed = false;
        }
        finally
        {
            writer.Write(AccessLogLine.Format(context, started, failed, target));
        }
    }
}

public sealed class AccessLogWriter(Logger logger) : IDisposable
{
    public void Write(string line) => logger.Write(LogEventLevel.Information, "{Line:l}", line);
    public void Dispose() => logger.Dispose();
}

/// <summary>Builds nginx/Apache combined log lines for CrowdSec and fail2ban, redacting credentials.</summary>
public static class AccessLogLine
{
    internal const string Redacted = "redacted";
    internal const int ClientClosedRequest = 499;

    private static readonly HashSet<string> SensitiveParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "state", "session_state", "token", "access_token", "id_token", "apikey", "api_key", "password",
    };

    public static string Format(HttpContext context, DateTimeOffset at, bool failed = false, string? target = null)
    {
        var req = context.Request;
        var res = context.Response;
        var status = !failed || res.HasStarted
            ? res.StatusCode
            : context.RequestAborted.IsCancellationRequested ? ClientClosedRequest : StatusCodes.Status500InternalServerError;
        var protocol = string.IsNullOrEmpty(req.Protocol) ? "HTTP/1.1" : req.Protocol;
        var userAgent = req.Headers.UserAgent.ToString();

        return new StringBuilder(256)
            .Append(ClientAddress(context.Connection.RemoteIpAddress)).Append(" - ")
            .Append(UserField(context)).Append(" [").Append(Timestamp(at)).Append("] \"")
            .Append(Escape(req.Method)).Append(' ').Append(Escape(target ?? Target(req))).Append(' ').Append(Escape(protocol))
            .Append("\" ").Append(status.ToString(CultureInfo.InvariantCulture))
            .Append(' ').Append((res.ContentLength ?? 0).ToString(CultureInfo.InvariantCulture))
            .Append(" \"").Append(Escape(Referer(req.Headers.Referer.ToString())))
            .Append("\" \"").Append(Escape(userAgent.Length == 0 ? "-" : userAgent)).Append('"')
            .ToString();
    }

    private static string ClientAddress(IPAddress? address) =>
        address is null ? "-" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

    private static string UserField(HttpContext context)
    {
        var name = context.User.Identity is { IsAuthenticated: true, Name: { Length: > 0 } signedIn }
            ? signedIn
            : context.Items.TryGetValue(typeof(OpdsAccess), out var item) && item is OpdsAccess access
                ? $"opds-user-{access.UserId.ToString(CultureInfo.InvariantCulture)}"
                : null;
        return name is null ? "-" : EncodeUser(name);
    }

    private static string EncodeUser(string name)
    {
        if (name == "-") return "%2D";
        var encoded = new StringBuilder(name.Length);
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '@' or '+' or '_' or '-') encoded.Append(c);
            else encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return encoded.ToString();
    }

    private static string Timestamp(DateTimeOffset at)
    {
        var sign = at.Offset < TimeSpan.Zero ? '-' : '+';
        var abs = at.Offset.Duration();
        return at.ToString("dd/MMM/yyyy:HH:mm:ss", CultureInfo.InvariantCulture) + $" {sign}{abs.Hours:00}{abs.Minutes:00}";
    }

    public static string Target(HttpRequest request)
    {
        var path = request.Path;
        if (path.StartsWithSegments(HttpRequestLogPolicy.OpdsPrefix, out var rest))
        {
            var remainder = rest.Value ?? "";
            var afterToken = remainder.Length > 1 ? remainder.IndexOf('/', 1) : -1;
            if (remainder.Length > 0)
                path = new PathString($"{HttpRequestLogPolicy.OpdsPrefix}/{Redacted}{(afterToken < 0 ? "" : remainder[afterToken..])}");
        }
        return request.PathBase.Add(path).ToUriComponent() + RedactQuery(request.QueryString.Value);
    }

    private static string Referer(string referer)
    {
        if (referer.Length == 0) return "-";
        var query = referer.IndexOf('?');
        var redactedPath = RedactOpdsInUrl(query < 0 ? referer : referer[..query]);
        return query < 0 ? redactedPath : redactedPath + RedactQuery(referer[query..]);
    }

    private static string RedactOpdsInUrl(string value)
    {
        var idx = value.IndexOf(HttpRequestLogPolicy.OpdsPrefix + "/", StringComparison.OrdinalIgnoreCase);
        var tokenStart = idx < 0 ? -1 : idx + HttpRequestLogPolicy.OpdsPrefix.Length + 1;
        if (tokenStart < 0 || tokenStart >= value.Length) return value;

        var afterToken = value.IndexOfAny(['/', '#'], tokenStart);
        return string.Concat(value.AsSpan(0, tokenStart), Redacted,
            afterToken < 0 ? ReadOnlySpan<char>.Empty : value.AsSpan(afterToken));
    }

    private static string RedactQuery(string? query)
    {
        if (string.IsNullOrEmpty(query) || query.Length == 1) return query ?? "";
        var parts = query[1..].Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq >= 0 && SensitiveParameters.Contains(Uri.UnescapeDataString(parts[i][..eq])))
                parts[i] = $"{parts[i][..eq]}={Redacted}";
        }
        return "?" + string.Join('&', parts);
    }

    private static string Escape(string value)
    {
        if (!value.Any(c => c is '"' or '\\' || char.IsControl(c))) return value;
        var escaped = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '"' or '\\' || char.IsControl(c))
                escaped.Append("\\x").Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else
                escaped.Append(c);
        }
        return escaped.ToString();
    }
}
