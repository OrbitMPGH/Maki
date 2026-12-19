using Microsoft.Net.Http.Headers;

namespace Maki.Api.Http;

// Weak ETags + 304 for allowlisted non-secret JSON GETs; sits inside UseResponseCompression so
// the hash covers uncompressed bytes and 304 skips compression. Unlisted routes keep no-store.
public sealed class ApiETagMiddleware(RequestDelegate next)
{
    private const int MaxBufferBytes = 4 * 1024 * 1024;

    private static readonly PathString[] AllowedPrefixes =
    [
        "/api/v1/series", "/api/v1/home", "/api/v1/recommendations", "/api/v1/rails",
        "/api/v1/progress", "/api/v1/queue", "/api/v1/rootfolder", "/api/v1/tags",
        "/api/v1/library/bundle", "/api/v1/library/filters", "/api/v1/stats", "/api/v1/shortlist",
        "/api/v1/discover/filters", "/api/v1/readingprofiles", "/api/v1/inbox", "/api/v1/requests",
        "/api/v1/reader/series",
    ];

    private static readonly PathString[] AllowedExact =
    [
        "/initialize.json", "/api/v1/chapter", "/api/v1/reader/used", "/api/v1/system/status",
        "/api/v1/system/health", "/api/v1/system/update", "/api/v1/settings/ui",
        "/api/v1/settings/reader", "/api/v1/settings/shortcuts", "/api/v1/settings/setup",
        "/api/v1/settings/announcements", "/api/v1/settings/metadata/dump-progress",
    ];

    public async Task InvokeAsync(HttpContext context)
    {
        if (!ShouldHandle(context.Request))
        {
            await next(context);
            return;
        }

        var originalBody = context.Response.Body;
        using var buffer = PooledStreams.Get("api-etag");
        var bypassed = false;
        await using var tee = new CappedBufferStream(buffer, originalBody, MaxBufferBytes, () => bypassed = true);
        context.Response.Body = tee;

        try
        {
            await next(context);
            if (bypassed || context.Response.HasStarted) return;

            if (context.Response.StatusCode == StatusCodes.Status200OK
                && IsJson(context.Response.ContentType)
                && !context.Response.Headers.ContainsKey(HeaderNames.ETag))
            {
                var etag = ComputeWeakETag(buffer);
                context.Response.Headers.ETag = etag;
                // Replace Antiforgery's no-store on allowlisted reads so browsers revalidate via If-None-Match without shared caching.
                context.Response.Headers.CacheControl = "private, no-cache";
                context.Response.Headers.Remove(HeaderNames.Pragma);

                if (MatchesIfNoneMatch(context.Request, etag))
                {
                    context.Response.StatusCode = StatusCodes.Status304NotModified;
                    context.Response.ContentLength = null;
                    context.Response.Headers.Remove(HeaderNames.ContentType);
                    return;
                }
            }

            context.Response.Body = originalBody;
            if (buffer.Length > 0)
            {
                buffer.Position = 0;
                await buffer.CopyToAsync(originalBody, context.RequestAborted);
            }
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    internal static bool ShouldHandle(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method)) return false;

        var path = request.Path;
        foreach (var exact in AllowedExact)
            if (path.Equals(exact, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var prefix in AllowedPrefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return true;

        // Allow JSON reader chapter metadata routes while keeping binary page/thumb routes unbuffered.
        if (path.StartsWithSegments("/api/v1/reader/chapter", StringComparison.OrdinalIgnoreCase))
        {
            var raw = path.Value ?? string.Empty;
            return !raw.Contains("/page/", StringComparison.OrdinalIgnoreCase)
                && !raw.Contains("/thumb/", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsJson(string? contentType) =>
        contentType is not null && contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);

    internal static string ComputeWeakETag(MemoryStream buffer)
    {
        Span<byte> hash = stackalloc byte[32];
        if (buffer.TryGetBuffer(out var segment))
            SHA256.HashData(segment.AsSpan(), hash);
        else
        {
            buffer.Position = 0;
            SHA256.HashData(buffer, hash);
        }

        return $"W/\"{Convert.ToHexStringLower(hash[..8])}\"";
    }

    internal static bool MatchesIfNoneMatch(HttpRequest request, string weakETag)
    {
        var header = request.Headers.IfNoneMatch;
        if (header.Count == 0) return false;

        var targetTag = StripWeakPrefix(weakETag);
        foreach (var raw in header)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            foreach (var part in raw.Split(','))
            {
                var candidate = part.Trim();
                if (candidate == "*" || StripWeakPrefix(candidate).Equals(targetTag, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripWeakPrefix(string tag)
    {
        var span = tag.AsSpan().Trim();
        return span.Length >= 2 && (span[0] is 'W' or 'w') && span[1] == '/' ? span[2..] : span;
    }

    private sealed class CappedBufferStream(MemoryStream buffer, Stream downstream, int maxBytes, Action onBypass) : Stream
    {
        private bool _passthrough;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => buffer.Length;
        public override long Position { get => buffer.Position; set => throw new NotSupportedException(); }

        public override void Flush() { if (_passthrough) downstream.Flush(); }
        public override Task FlushAsync(CancellationToken ct) => _passthrough ? downstream.FlushAsync(ct) : Task.CompletedTask;
        public override int Read(byte[] b, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] b, int offset, int count) => Write(b.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            if (!_passthrough && buffer.Length + data.Length <= maxBytes)
            {
                buffer.Write(data);
                return;
            }

            if (!_passthrough) SwitchToPassthrough();
            downstream.Write(data);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            if (!_passthrough && buffer.Length + data.Length <= maxBytes)
            {
                await buffer.WriteAsync(data, ct);
                return;
            }

            if (!_passthrough) await SwitchToPassthroughAsync(ct);
            await downstream.WriteAsync(data, ct);
        }

        public override Task WriteAsync(byte[] b, int offset, int count, CancellationToken ct) =>
            WriteAsync(b.AsMemory(offset, count), ct).AsTask();

        private void SwitchToPassthrough()
        {
            _passthrough = true;
            onBypass();
            if (buffer.Length == 0) return;
            buffer.Position = 0;
            buffer.CopyTo(downstream);
            buffer.SetLength(0);
        }

        private async ValueTask SwitchToPassthroughAsync(CancellationToken ct)
        {
            _passthrough = true;
            onBypass();
            if (buffer.Length == 0) return;
            buffer.Position = 0;
            await buffer.CopyToAsync(downstream, ct);
            buffer.SetLength(0);
        }
    }
}
