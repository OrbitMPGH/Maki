namespace Maki.Core.Http;

public class OutboundHttpLoggingHandler : DelegatingHandler {
    private readonly ILogger logger;
    public OutboundHttpLoggingHandler(ILoggerFactory loggerFactory)
        => logger = loggerFactory.CreateLogger("Maki.Core.Http.OutboundHttp");
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        var started = Stopwatch.GetTimestamp();
        // The host, not the full URI. Paths carry series ids, chapter slugs and, for a few sources,
        // a signed query string; the log is written to disk and kept for days. Host plus status plus
        // duration is what a "why is this source slow" question needs, and it is all it needs.
        var host = request.RequestUri?.Host ?? "unknown";
        try {
            var response = await base.SendAsync(request, cancellationToken);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            // A removed poster or an id a lookup does not have is an ordinary answer, not a fault.
            if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
                logger.LogWarning("{Method} {Host} responded {Status} in {Elapsed:0} ms",
                    request.Method.Method, host, (int)response.StatusCode, elapsed);
            else
                logger.LogDebug("{Method} {Host} responded {Status} in {Elapsed:0} ms",
                    request.Method.Method, host, (int)response.StatusCode, elapsed);
            return response;
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // The caller gave up, most often a shutdown. Not a fault of the call and not worth a line.
            throw;
        } catch (Exception ex) {
            // Message only, no stack trace. The interesting part of a refused connection or a DNS
            // failure is which host and what it said; the frames below SendAsync are always the same
            // dozen lines of SocketsHttpHandler and are what made these unreadable before.
            logger.LogWarning("{Method} {Host} failed after {Elapsed:0} ms: {Error}",
                request.Method.Method, host, Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.Message);
            throw;
        }
    }
}
