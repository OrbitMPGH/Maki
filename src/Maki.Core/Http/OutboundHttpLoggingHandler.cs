namespace Maki.Core.Http;

public class OutboundHttpLoggingHandler : DelegatingHandler {
    readonly ILogger logger;
    public OutboundHttpLoggingHandler(ILoggerFactory loggerFactory)
        => logger = loggerFactory.CreateLogger("Maki.Core.Http.OutboundHttp");
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        var started = Stopwatch.GetTimestamp();

        var host = request.RequestUri?.Host ?? "unknown";
        try {
            var response = await base.SendAsync(request, cancellationToken);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
                logger.LogWarning("{Method} {Host} responded {Status} in {Elapsed:0} ms",
                    request.Method.Method, host, (int)response.StatusCode, elapsed);
            else
                logger.LogDebug("{Method} {Host} responded {Status} in {Elapsed:0} ms",
                    request.Method.Method, host, (int)response.StatusCode, elapsed);
            return response;
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {

            throw;
        } catch (Exception ex) {

            logger.LogWarning("{Method} {Host} failed after {Elapsed:0} ms: {Error}",
                request.Method.Method, host, Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.Message);
            throw;
        }
    }
}
