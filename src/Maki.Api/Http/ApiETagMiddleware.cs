using System.Security.Cryptography;
using Maki.Core.Io;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Http;

/// <summary>
/// Adds weak ETags and conditional <c>304 Not Modified</c> responses for JSON <c>GET</c> endpoints
/// under <c>/api/v1/</c> and <c>/initialize.json</c>.
/// <para>
/// Sits inside <c>UseResponseCompression</c> so the hash covers uncompressed JSON bytes (stable
/// across encodings), a <c>304</c> skips compression completely, and a <c>200</c> writes the whole
/// payload in one call so Brotli/Gzip see the full buffer without mid-response flush boundaries.
/// </para>
/// </summary>
public sealed class ApiETagMiddleware(RequestDelegate next)
{
    private const int MaxBufferBytes = 4 * 1024 * 1024;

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

            if (bypassed || context.Response.HasStarted)
            {
                return;
            }

            if (context.Response.StatusCode == StatusCodes.Status200OK &&
                IsJson(context.Response.ContentType) &&
                !context.Response.Headers.ContainsKey(HeaderNames.ETag))
            {
                var etag = ComputeWeakETag(buffer);
                context.Response.Headers.ETag = etag;
                // Replace Antiforgery's no-store with private, no-cache so the browser keeps the
                // ETag and revalidates with If-None-Match while still never serving stale data or
                // letting a shared proxy cache a user-scoped response.
                context.Response.Headers.CacheControl = "private, no-cache";
                context.Response.Headers.Remove(HeaderNames.Pragma);

                if (MatchesIfNoneMatch(context.Request, etag))
                {
                    context.Response.StatusCode = StatusCodes.Status304NotModified;
                    context.Response.ContentLength = 0;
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
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        var path = request.Path;
        if (path.Equals("/initialize.json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Skip binary/image/streaming/OPDS paths so they stream straight to Kestrel untouched.
        return !path.StartsWithSegments("/api/v1/mediacover", StringComparison.OrdinalIgnoreCase) &&
               !path.StartsWithSegments("/api/v1/opds", StringComparison.OrdinalIgnoreCase) &&
               !path.StartsWithSegments("/api/v1/search/cover", StringComparison.OrdinalIgnoreCase) &&
               !path.StartsWithSegments("/api/v1/suwayomi/thumbnail", StringComparison.OrdinalIgnoreCase) &&
               !path.StartsWithSegments("/api/v1/signin/mosaic.webp", StringComparison.OrdinalIgnoreCase) &&
               !path.StartsWithSegments("/api/v1/reader/chapter", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsJson(string? contentType) =>
        contentType is not null &&
        contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);

    internal static string ComputeWeakETag(MemoryStream buffer)
    {
        Span<byte> hash = stackalloc byte[32];
        if (buffer.TryGetBuffer(out var segment))
        {
            SHA256.HashData(segment.AsSpan(), hash);
        }
        else
        {
            buffer.Position = 0;
            SHA256.HashData(buffer, hash);
        }

        return $"W/\"{Convert.ToHexString(hash[..8]).ToLowerInvariant()}\"";
    }

    internal static bool MatchesIfNoneMatch(HttpRequest request, string weakETag)
    {
        var header = request.Headers.IfNoneMatch;
        if (header.Count == 0)
        {
            return false;
        }

        var targetTag = StripWeakPrefix(weakETag);
        foreach (var raw in header)
        {
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(','))
            {
                var candidate = part.Trim();
                if (candidate == "*" || StripWeakPrefix(candidate).Equals(targetTag, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripWeakPrefix(string tag)
    {
        var span = tag.AsSpan().Trim();
        if (span.Length >= 2 && (span[0] == 'W' || span[0] == 'w') && span[1] == '/')
        {
            span = span[2..];
        }

        return span;
    }

    /// <summary>
    /// Buffers writes up to <paramref name="maxBytes"/>; if a response exceeds the cap, flushes
    /// everything buffered so far into <paramref name="downstream"/> and streams the rest directly.
    /// </summary>
    private sealed class CappedBufferStream(
        MemoryStream buffer, Stream downstream, int maxBytes, Action onBypass) : Stream
    {
        private bool _passthrough;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => buffer.Length;
        public override long Position
        {
            get => buffer.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            if (_passthrough) downstream.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _passthrough ? downstream.FlushAsync(cancellationToken) : Task.CompletedTask;

        public override int Read(byte[] b, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] b, int offset, int count) => Write(b.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            if (_passthrough)
            {
                downstream.Write(data);
                return;
            }

            if (buffer.Length + data.Length > maxBytes)
            {
                SwitchToPassthrough();
                downstream.Write(data);
                return;
            }

            buffer.Write(data);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (_passthrough)
            {
                await downstream.WriteAsync(data, cancellationToken);
                return;
            }

            if (buffer.Length + data.Length > maxBytes)
            {
                await SwitchToPassthroughAsync(cancellationToken);
                await downstream.WriteAsync(data, cancellationToken);
                return;
            }

            await buffer.WriteAsync(data, cancellationToken);
        }

        public override Task WriteAsync(byte[] b, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(b.AsMemory(offset, count), cancellationToken).AsTask();

        private void SwitchToPassthrough()
        {
            _passthrough = true;
            onBypass();
            if (buffer.Length > 0)
            {
                buffer.Position = 0;
                buffer.CopyTo(downstream);
                buffer.SetLength(0);
            }
        }

        private async ValueTask SwitchToPassthroughAsync(CancellationToken ct)
        {
            _passthrough = true;
            onBypass();
            if (buffer.Length > 0)
            {
                buffer.Position = 0;
                await buffer.CopyToAsync(downstream, ct);
                buffer.SetLength(0);
            }
        }
    }
}
