namespace Maki.Core.Http;

public class RateLimitDetectingHandler(bool treat503AsRateLimit = true) : DelegatingHandler {
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        var response = await base.SendAsync(request, cancellationToken);
        if (!IsRateLimited(response.StatusCode)) return response;
        var retryAfter = response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        var host = request.RequestUri?.Host;
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new RateLimitException($"Rate limited by {host} (HTTP {status})", retryAfter);
    }

    private bool IsRateLimited(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests ||
        (treat503AsRateLimit && status == HttpStatusCode.ServiceUnavailable);
}
