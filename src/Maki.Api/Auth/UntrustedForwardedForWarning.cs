namespace Maki.Api.Auth;

public class UntrustedForwardedForWarning(RequestDelegate next, ILogger<UntrustedForwardedForWarning> logger) {
    private int _warned;
    public Task InvokeAsync(HttpContext context) {
        if (context.Request.Headers.ContainsKey("X-Forwarded-For")
            && !context.Request.Headers.ContainsKey("X-Original-For")
            && Interlocked.Exchange(ref _warned, 1) == 0)
            logger.LogWarning(
                "A request arrived with X-Forwarded-For from {Remote}, which is not in auth.trustedproxies. " + "If that is your reverse proxy, add it to Trusted proxies in the security settings, or every client will " + "share one sign-in rate limit and lockout counter",
                context.Connection.RemoteIpAddress);
        return next(context);
    }
}
