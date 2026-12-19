using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Maki.Api;

public sealed class PrecompressedFileProvider(IFileProvider inner, IHttpContextAccessor accessor) : IFileProvider
{
    private const string HasSiblingKey = "Maki.Precompressed.HasSibling";
    private static readonly (string Token, string Extension)[] Encodings = [("br", ".br"), ("gzip", ".gz")];

    public IDirectoryContents GetDirectoryContents(string subpath) => inner.GetDirectoryContents(subpath);
    public IChangeToken Watch(string filter) => inner.Watch(filter);

    public IFileInfo GetFileInfo(string subpath)
    {
        var plain = inner.GetFileInfo(subpath);
        if (!plain.Exists || accessor.HttpContext is not { } context ||
            !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return plain;

        var accepted = context.Request.GetTypedHeaders().AcceptEncoding;
        IFileInfo? chosen = null;
        var bestQ = 0.0;
        foreach (var (token, extension) in Encodings)
        {
            var sibling = inner.GetFileInfo(subpath + extension);
            if (!sibling.Exists) continue;
            context.Items[HasSiblingKey] = true;
            if (sibling.LastModified >= plain.LastModified)
            {
                var q = QualityFor(accepted, token);
                if (q > bestQ) { bestQ = q; chosen = new EncodedFileInfo(sibling, token); }
            }
        }
        return chosen is not null && ExplicitQualityFor(accepted, "identity") is { } identityQ && identityQ > bestQ
            ? plain : chosen ?? plain;
    }

    private static double QualityFor(IList<StringWithQualityHeaderValue> accepted, string token) =>
        ExplicitQualityFor(accepted, token) ?? ExplicitQualityFor(accepted, "*") ?? 0.0;

    private static double? ExplicitQualityFor(IList<StringWithQualityHeaderValue> accepted, string token)
    {
        double? best = null;
        foreach (var entry in accepted)
            if (string.Equals(entry.Value.Value, token, StringComparison.OrdinalIgnoreCase))
            {
                var q = entry.Quality ?? 1.0;
                best = best is { } cur ? Math.Max(cur, q) : q;
            }
        return best;
    }

    public static void Apply(StaticFileResponseContext context)
    {
        var http = context.Context;
        var response = http.Response;
        if (http.Items.ContainsKey(HasSiblingKey))
            response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
        if (context.File is EncodedFileInfo encoded &&
            response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status206PartialContent)
            response.Headers.ContentEncoding = encoded.Encoding;
    }

    private sealed class EncodedFileInfo(IFileInfo file, string encoding) : IFileInfo
    {
        public string Encoding { get; } = encoding;
        public bool Exists => file.Exists;
        public long Length => file.Length;
        public string? PhysicalPath => file.PhysicalPath;
        public string Name => file.Name;
        public DateTimeOffset LastModified => file.LastModified;
        public bool IsDirectory => file.IsDirectory;
        public Stream CreateReadStream() => file.CreateReadStream();
    }
}
