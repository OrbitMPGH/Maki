using System.Threading.RateLimiting;

namespace Maki.Core.Http;

public class RateLimitingHandler(RateLimiter limiter) : DelegatingHandler {
    public static readonly HttpRequestOptionsKey<bool> Skip = new("Maki.RateLimit.Skip");
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        if (request.Options.TryGetValue(Skip, out var skip) && skip) return await base.SendAsync(request, cancellationToken);
        using var lease = await limiter.AcquireAsync(1, cancellationToken);
        if (!lease.IsAcquired) throw new InvalidOperationException($"Rate limit queue exhausted for {request.RequestUri?.Host}");
        return await base.SendAsync(request, cancellationToken);
    }

    public static RateLimiter TokenBucket(int tokensPerPeriod, TimeSpan period, int burst = 0) =>
        new LazyTokenBucket(tokensPerPeriod, period, Math.Max(burst, tokensPerPeriod));
}
