namespace Maki.Api.Auth;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class LoginRateLimitAttribute : Attribute;

public sealed class LoginRateLimitMiddleware(RequestDelegate next, LoginRateLimiter limiter) {
    public async Task InvokeAsync(HttpContext context) {
        if (context.GetEndpoint()?.Metadata.GetMetadata<LoginRateLimitAttribute>() is null
            || limiter.TryAcquire(LoginRateLimiter.KeyFor(context.Connection.RemoteIpAddress), out var retryAfter)) {
            await next(context);
            return;
        }
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter =
            Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
    }
}

public sealed class LoginRateLimiter(TimeProvider time) {
    public const int PermitLimit = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, Bucket> _byAddress = new();
    private long _lastSweep;
    internal int TrackedAddresses => _byAddress.Count;
    internal static string KeyFor(IPAddress? address) {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(address)) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    internal bool TryAcquire(string address, out TimeSpan retryAfter) {
        var now = time.GetUtcNow().UtcTicks;
        Sweep(now);
        while (true) {
            var bucket = _byAddress.GetOrAdd(address, _ => new Bucket());
            lock (bucket) {
                if (bucket.Removed) continue; // swept between the lookup and the lock; take the fresh one
                if (now - bucket.Start >= Window.Ticks) {
                    bucket.Start = now;
                    bucket.Count = 0;
                }
                if (bucket.Count >= PermitLimit) {
                    retryAfter = TimeSpan.FromTicks(bucket.Start + Window.Ticks - now);
                    return false;
                }
                bucket.Count++;
                retryAfter = TimeSpan.Zero;
                return true;
            }
        }
    }

    private void Sweep(long now) {
        var last = Interlocked.Read(ref _lastSweep);
        if (now - last < Window.Ticks || Interlocked.CompareExchange(ref _lastSweep, now, last) != last) return;
        foreach (var (address, bucket) in _byAddress)
            lock (bucket)
                if (now - bucket.Start >= Window.Ticks) {
                    bucket.Removed = true;
                    _byAddress.TryRemove(new KeyValuePair<string, Bucket>(address, bucket));
                }
    }

    private sealed class Bucket {
        public long Start;
        public int Count;
        public bool Removed;
    }
}
