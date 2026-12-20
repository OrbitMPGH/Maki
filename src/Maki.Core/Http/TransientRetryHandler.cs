namespace Maki.Core.Http;

public class TransientRetryHandler(int maxAttempts = 3, TimeSpan? baseDelay = null) : DelegatingHandler {
    readonly TimeSpan _baseDelay = baseDelay ?? Ms(500);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        if (!IsRetryable(request.Method)) return await base.SendAsync(request, cancellationToken);
        for (var attempt = 1; ; attempt++) {
            var lastAttempt = attempt >= maxAttempts;
            try {
                var response = await base.SendAsync(request, cancellationToken);
                if (lastAttempt || !IsTransient(response.StatusCode)) return response;
                response.Dispose();
            } catch (Exception ex) when (!lastAttempt && IsTransientException(ex, cancellationToken)) {

            }
            await Task.Delay(DelayFor(attempt), cancellationToken);
        }
    }

    static bool IsRetryable(HttpMethod method) => method == HttpMethod.Get || method == HttpMethod.Head;
    static bool IsTransient(HttpStatusCode status) => status switch {
        HttpStatusCode.RequestTimeout => true,
        HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => false,
        HttpStatusCode.NotImplemented or HttpStatusCode.HttpVersionNotSupported => false,
        >= (HttpStatusCode)500 => true,
        _ => false,
    };
    static bool IsTransientException(Exception ex, CancellationToken ct) => ex switch {

        OperationCanceledException when ct.IsCancellationRequested => false,
        RateLimitException => false,
        HttpRequestException when IsBlockedDestination(ex) => false,

        SourceProxyException { Failure: not SourceProxyFailure.Unreachable } => false,
        HttpRequestException => true,

        TaskCanceledException or OperationCanceledException => true,
        _ => false,
    };

    static bool IsBlockedDestination(Exception? ex) {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is BlockedDestinationException) return true;
        return false;
    }

    TimeSpan DelayFor(int attempt) {
        var backoff = _baseDelay * Pow(2, attempt - 1);
        var jitter = Random.Shared.NextDouble() * 0.3 + 0.85;
        return backoff * jitter;
    }
}
