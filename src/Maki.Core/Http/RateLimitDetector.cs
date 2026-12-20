namespace Maki.Core.Http;

public static class RateLimitDetector {
    public static bool IsRateLimit(Exception ex, out TimeSpan? retryAfter) {
        retryAfter = null;
        switch (ex) {
            case RateLimitException rle: retryAfter = rle.RetryAfter; return true;
            case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable }:
                return true;
            case AggregateException agg:
                foreach (var aggregated in agg.InnerExceptions)
                    if (IsRateLimit(aggregated, out retryAfter)) return true;
                return false;
            default: return ex.InnerException is { } inner && IsRateLimit(inner, out retryAfter);
        }
    }
}
