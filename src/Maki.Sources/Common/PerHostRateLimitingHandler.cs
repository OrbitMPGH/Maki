using System.Threading.RateLimiting;

namespace Maki.Sources.Common;

public sealed class HostRateLimiters(Func<RateLimiter> create) : IDisposable
{
    private readonly ConcurrentDictionary<string, RateLimiter> _byHost = new(StringComparer.OrdinalIgnoreCase);

    public RateLimiter For(string? host) => _byHost.GetOrAdd(host ?? string.Empty, _ => create());

    public void Dispose()
    {
        foreach (var limiter in _byHost.Values) limiter.Dispose();
    }
}

public sealed class PerHostRateLimitingHandler(HostRateLimiters limiters) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var lease = await limiters.For(request.RequestUri?.Host).AcquireAsync(1, cancellationToken);
        if (!lease.IsAcquired) throw new InvalidOperationException($"Rate limit queue exhausted for {request.RequestUri?.Host}");
        return await base.SendAsync(request, cancellationToken);
    }
}
