using System.Collections.Concurrent;
using System.Net;

namespace Maki.Core.Http.Proxy;

/// <summary>
/// Primary handler for source-facing clients: sends each request on an inner handler for the
/// <see cref="ProxyRoute"/> it carries, built by the client's own factory with that proxy applied.
/// A request with no route goes <see cref="ProxyRoute.Direct"/>, which is exactly the handler the
/// client had before routing existed.
/// <para>
/// Inner handlers live as long as this one: <c>IHttpClientFactory</c> retires the whole handler on
/// its rotation (<see cref="HandlerLifetime"/>), which is what eventually drops a proxy the admin
/// changed. A changed proxy is a new fingerprint, so new requests take it at once; the old route only
/// idles until then, its connections closing after the pool's idle timeout. Nothing is evicted early,
/// so a response stream from an old route stays readable.
/// </para>
/// </summary>
public sealed class ProxyRoutingHandler(Func<Uri?, HttpMessageHandler> build) : HttpMessageHandler
{
    /// <summary>
    /// How long the factory keeps one routing handler. Its two-minute default tore down every route's
    /// connections and TLS sessions twice in a chapter batch; DNS changes are picked up per connection
    /// by <see cref="PooledConnectionLifetime"/> instead.
    /// </summary>
    public static readonly TimeSpan HandlerLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long one pooled connection is reused before it is opened again (and DNS read again).</summary>
    public static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, Lazy<HttpMessageInvoker>> _routes = new();
    private bool _disposed;

    /// <summary>A plain handler with decompression on, the same as the default every other client gets.</summary>
    public static HttpMessageHandler DefaultBuild(Uri? proxy) => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        Proxy = proxy is null ? null : new WebProxy(proxy),
        UseProxy = true,
        PooledConnectionLifetime = PooledConnectionLifetime,
        EnableMultipleHttp2Connections = true,
    };

    private HttpMessageHandler Build(Uri? proxy, bool ownCookies)
    {
        var handler = build(proxy);
        if (ownCookies && handler is SocketsHttpHandler sockets)
        {
            sockets.UseCookies = false;
        }

        return handler;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var route = ProxyRoute.Of(request);
        var ownCookies = ProxyRoute.SendsOnlyOwnCookies(request);
        var invoker = _routes.GetOrAdd(ownCookies ? route.Fingerprint + "|own-cookies" : route.Fingerprint,
            _ => new Lazy<HttpMessageInvoker>(() => new HttpMessageInvoker(Build(route.Proxy, ownCookies), disposeHandler: true))).Value;

        if (route.IsDirect)
        {
            return await invoker.SendAsync(request, ct);
        }

        HttpResponseMessage response;
        try
        {
            response = await invoker.SendAsync(request, ct);
        }
        catch (HttpRequestException ex) when (Classify(ex) is { } failure)
        {
            throw new SourceProxyException(null, failure, ex,
                $"Could not go through the proxy {route.Fingerprint} for {request.RequestUri?.Host}: {ex.Message}");
        }

        if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
        {
            response.Dispose();
            throw new SourceProxyException(null, SourceProxyFailure.Rejected, null,
                $"The proxy {route.Fingerprint} asked for credentials for {request.RequestUri?.Host}");
        }

        return response;
    }

    /// <summary>
    /// Which proxy failure an exception on a proxied route is, or null for one that is not about the
    /// proxy. A refused destination is the SSRF guard speaking, and stays what it is.
    /// </summary>
    internal static SourceProxyFailure? Classify(HttpRequestException ex)
    {
        if (ex is SourceProxyException)
        {
            return null;
        }

        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is BlockedDestinationException)
            {
                return null;
            }
        }

        // A connection that is accepted and then closed or answered with something that is not HTTP
        // ends the CONNECT exchange early. Docker does this for a stopped container's published
        // port, and so does a port that serves something other than an HTTP proxy.
        return ex.HttpRequestError switch
        {
            HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
                HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse => SourceProxyFailure.Unreachable,
            HttpRequestError.ProxyTunnelError => SourceProxyFailure.Rejected,
            _ => null,
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            foreach (var route in _routes.Values)
            {
                if (route.IsValueCreated)
                {
                    route.Value.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// Puts a single-source client's <see cref="ProxyRoute"/> on each request that does not carry one
/// yet. Requests made inside a longer operation (a solved session, a chapter's pages) carry the
/// operation's route already and keep it.
/// </summary>
public sealed class SourceProxyTagHandler(ISourceProxyResolver resolver, string sourceName) : DelegatingHandler
{
    public string SourceName { get; } = sourceName;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!request.Options.TryGetValue(ProxyRoute.Option, out _))
        {
            (await resolver.ResolveAsync(SourceName, ct)).ApplyTo(request);
        }

        return await base.SendAsync(request, ct);
    }
}
