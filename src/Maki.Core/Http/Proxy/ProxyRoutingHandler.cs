namespace Maki.Core.Http.Proxy;

public sealed class ProxyRoutingHandler(Func<Uri?, HttpMessageHandler> build) : HttpMessageHandler {
    public static readonly TimeSpan HandlerLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Lazy<HttpMessageInvoker>> _routes = new();
    private bool _disposed;
    public static HttpMessageHandler DefaultBuild(Uri? proxy) => new SocketsHttpHandler {
        AutomaticDecompression = DecompressionMethods.All, Proxy = proxy is null ? null : new WebProxy(proxy), UseProxy = true,
        PooledConnectionLifetime = PooledConnectionLifetime, EnableMultipleHttp2Connections = true};
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var route = ProxyRoute.Of(request);
        var invoker = _routes.GetOrAdd(route.Fingerprint, _ => new Lazy<HttpMessageInvoker>(() => new HttpMessageInvoker(build(route.Proxy), disposeHandler: true))).Value;
        if (route.IsDirect) return await invoker.SendAsync(request, ct);
        HttpResponseMessage response;
        try { response = await invoker.SendAsync(request, ct); } catch (HttpRequestException ex) when (Classify(ex) is { } failure) {
            throw new SourceProxyException(null, failure, ex,
                $"Could not go through the proxy {route.Fingerprint} for {request.RequestUri?.Host}: {ex.Message}");
        }
        if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired) {
            response.Dispose();
            throw new SourceProxyException(null, SourceProxyFailure.Rejected, null,
                $"The proxy {route.Fingerprint} asked for credentials for {request.RequestUri?.Host}");
        }
        return response;
    }

    internal static SourceProxyFailure? Classify(HttpRequestException ex) {
        if (ex is SourceProxyException) return null;
        for (Exception? e = ex; e != null; e = e.InnerException)
            if (e is BlockedDestinationException) return null;
        // A connection that is accepted and then closed or answered with something that is not HTTP
        // ends the CONNECT exchange early. Docker does this for a stopped container's published
        // port, and so does a port that serves something other than an HTTP proxy.
        return ex.HttpRequestError switch {
            HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
                HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse => SourceProxyFailure.Unreachable,
            HttpRequestError.ProxyTunnelError => SourceProxyFailure.Rejected,
            _ => null,
        };
    }

    protected override void Dispose(bool disposing) {
        if (disposing && !_disposed) {
            _disposed = true;
            foreach (var route in _routes.Values)
                if (route.IsValueCreated) route.Value.Dispose();
        }
        base.Dispose(disposing);
    }
}

public sealed class SourceProxyTagHandler(ISourceProxyResolver resolver, string sourceName) : DelegatingHandler {
    public string SourceName { get; } = sourceName;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        if (!request.Options.TryGetValue(ProxyRoute.Option, out _))
            (await resolver.ResolveAsync(SourceName, ct)).ApplyTo(request);
        return await base.SendAsync(request, ct);
    }
}
