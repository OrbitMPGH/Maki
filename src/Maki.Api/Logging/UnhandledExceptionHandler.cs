using Microsoft.AspNetCore.Diagnostics;

namespace Maki.Api.Logging;

public sealed class UnhandledExceptionHandler(ILogger<UnhandledExceptionHandler> logger) : IExceptionHandler
{
    public const string Key = "error.server.unexpected";

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        // Redact OPDS path so the token in the URL is never logged.
        var path = context.Request.Path.StartsWithSegments(HttpRequestLogPolicy.OpdsPrefix)
            ? HttpRequestLogPolicy.OpdsPrefix
            : context.Request.Path.Value;

        if (exception is BadHttpRequestException bad)
        {
            logger.LogInformation("Rejected {Method} {Path} with {Status}: {Reason}",
                context.Request.Method, path, bad.StatusCode, bad.Message);
            context.Response.StatusCode = bad.StatusCode;
            return true;
        }

        logger.LogError(exception, "Unhandled exception in {Method} {Path}", context.Request.Method, path);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new { code = Key, error = Message(context) }, ct);
        return true;
    }

    private static string Message(HttpContext context)
    {
        try { return context.RequestServices.GetRequiredService<ILocalizer>().Get(Key); }
        catch (Exception) { return Key; }
    }
}
