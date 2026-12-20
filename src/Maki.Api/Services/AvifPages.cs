namespace Maki.Api.Services;

public enum AvifSupport { Full, NoGrid, None }
public static class AvifPages {
    public static bool IsAvif(string entryName) =>
        Path.GetExtension(entryName).Equals(".avif", StringComparison.OrdinalIgnoreCase);
    public static AvifSupport SupportOf(HttpRequest request) => request.Query["avif"].ToString() switch {
        "nogrid" => AvifSupport.NoGrid,
        "none" => AvifSupport.None,
        _ => AvifSupport.Full,
    };
    public static string ETagSuffix(AvifSupport support) => support switch {
        AvifSupport.NoGrid => "-nogrid",
        AvifSupport.None => "-noavif",
        _ => "",
    };
    public static bool NeedsTranscode(ReadOnlySpan<byte> page, AvifSupport support) =>
        support == AvifSupport.None || (support == AvifSupport.NoGrid && ImageCodec.IsAvifGrid(page));
    public static bool NeedsTranscode(Stream page, AvifSupport support) =>
        support == AvifSupport.None || (support == AvifSupport.NoGrid && ImageCodec.IsAvifGrid(page));
    public readonly record struct ServedAvif(byte[]? Bytes, Stream? Stream, string ContentType, bool MatchesETag);
    public static async Task<ServedAvif> ServeAsync(Stream page, AvifSupport support, CancellationToken ct) {
        var src = await PooledStreams.EnsureSeekableAsync(page, "avif-page", ct);
        var startPos = src.Position;
        try {
            if (support == AvifSupport.Full) return new ServedAvif(null, src, "image/avif", true);
            var (isGrid, width, height, unknown) = ImageCodec.InspectAvif(src);
            if (support == AvifSupport.NoGrid && !isGrid && !unknown) return new ServedAvif(null, src, "image/avif", true);
            var weight = 2 * (width > 0 && height > 0 ? ImageWorkGate.Weigh(width, height) : ImageWorkGate.Weigh(src));
            try {
                var (converted, type) = await ImageWorkGate.RunAsync(() => Task.FromResult(ImageCodec.TranscodeForBrowser(src)), weight, ct);
                await src.DisposeAsync();
                return new ServedAvif(converted, null, type, true);
            } catch (NetVips.VipsException) {
                src.Position = startPos;
                return new ServedAvif(null, src, "image/avif", false);
            }
        } catch {
            await src.DisposeAsync();
            throw;
        }
    }
}
