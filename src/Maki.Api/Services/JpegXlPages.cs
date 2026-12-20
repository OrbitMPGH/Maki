using Microsoft.Net.Http.Headers;

namespace Maki.Api.Services;

public static class JpegXlPages {
    public const string MediaType = "image/jxl";
    public static bool IsJpegXl(string entryName) =>
        Path.GetExtension(entryName).Equals(".jxl", StringComparison.OrdinalIgnoreCase);
    public static bool Accepts(HttpRequest request) =>
        request.Query["jxl"] == "1" ||
        request.GetTypedHeaders().Accept.Any(a => a.MediaType.Equals(MediaType, StringComparison.OrdinalIgnoreCase) && a.Quality is not 0);
    public static (string ContentType, string ETagSuffix) Representation(string entryName, bool acceptsJpegXl) =>
        !IsJpegXl(entryName) ? (CbzReader.ContentType(entryName), "")
        : acceptsJpegXl ? (MediaType, "-jxl") : ("image/webp", "-webp");
    public readonly record struct TranscodedPage(byte[]? Bytes, Stream? Stored, string ContentType);
    private delegate ReadOnlySpan<byte> PageBytes();
    public static Task<(byte[] Bytes, string ContentType)?> TranscodeAsync(byte[] page, CancellationToken ct) =>
        TryTranscodeAsync(() => page, ct);
    public static async Task<TranscodedPage> TranscodeAsync(Stream page, CancellationToken ct) {
        NativeByteBuffer raw;
        await using (page) raw = await NativeByteBuffer.ReadStreamAsync(page, ct);
        try {
            if (await TryTranscodeAsync(() => raw.Span, ct) is var (bytes, type)) {
                raw.Dispose();
                return new TranscodedPage(bytes, null, type);
            }
        } catch {
            raw.Dispose();
            throw;
        }
        return new TranscodedPage(null, raw.OpenReadOwned(), MediaType);
    }

    private static async Task<(byte[] Bytes, string ContentType)?> TryTranscodeAsync(PageBytes page, CancellationToken ct) {
        try {
            var (width, height) = JpegXl.ReadSize(page());
            var converted = await ImageWorkGate.RunAsync(
                () => Task.FromResult(ImageCodec.TranscodeJpegXl(page(), ArchiveHealthAnalyzer.MaxPixels)),
                2 * ImageWorkGate.Weigh(width, height), ct);
            return (converted.Bytes, converted.Extension == "webp" ? "image/webp" : "image/jpeg");
        } catch (Exception ex) when (ex is JpegXlException or NetVips.VipsException) { return null; }
    }
}
