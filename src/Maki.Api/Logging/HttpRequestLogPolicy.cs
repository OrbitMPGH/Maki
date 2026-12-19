using Serilog.Events;

namespace Maki.Api.Logging;

public static class HttpRequestLogPolicy
{
    /// <summary>OPDS carries its token in the path; demoted here and dropped by MakiLogging.IsDroppedRequest.</summary>
    internal const string OpdsPrefix = "/api/v1/opds";

    private static readonly string[] BulkReadPrefixes = ["/api/v1/mediacover"];

    public static Func<HttpContext, double, Exception?, LogEventLevel> For(LoggingOptions options) =>
        (context, elapsedMs, exception) => Resolve(context, elapsedMs, exception, options);

    public static Func<HttpContext, double, Exception?, LogEventLevel> For(Func<LoggingOptions> options) =>
        (context, elapsedMs, exception) => Resolve(context, elapsedMs, exception, options());

    private static LogEventLevel Resolve(HttpContext context, double elapsedMs, Exception? exception, LoggingOptions options)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments(OpdsPrefix)) return LogEventLevel.Verbose;

        var status = context.Response.StatusCode;
        if (exception is not null || status >= 500) return LogEventLevel.Error;
        if (options.HttpRequests == HttpRequestLogMode.Full) return LogEventLevel.Information;
        if (status >= 400)
            return status is 401 or 403 or 404 or 499
                ? (IsBulkRead(path) ? LogEventLevel.Verbose : LogEventLevel.Debug)
                : LogEventLevel.Warning;
        if (elapsedMs >= options.SlowRequestMs && !IsLongLived(context, path)) return LogEventLevel.Warning;
        if (options.HttpRequests == HttpRequestLogMode.Off) return LogEventLevel.Verbose;
        if (IsMutation(context.Request.Method)) return LogEventLevel.Information;
        return IsBulkRead(path) ? LogEventLevel.Verbose : LogEventLevel.Debug;
    }

    private static bool IsLongLived(HttpContext context, PathString path) =>
        context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols || path.StartsWithSegments("/signalr");

    private static bool IsMutation(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    private static bool IsBulkRead(PathString path)
    {
        if (!path.StartsWithSegments("/api") || BulkReadPrefixes.Any(p => path.StartsWithSegments(p)))
            return true;
        var value = path.Value;
        return value is not null && path.StartsWithSegments("/api/v1/reader/chapter")
            && (value.Contains("/page/", StringComparison.Ordinal) || value.Contains("/thumb/", StringComparison.Ordinal));
    }
}
