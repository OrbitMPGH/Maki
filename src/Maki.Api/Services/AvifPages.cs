using Maki.Core.Images;
using Maki.Core.Io;

namespace Maki.Api.Services;

/// <summary>What AVIF the browser behind a page request decodes, from the reader's <c>avif</c> flag.</summary>
public enum AvifSupport
{
    Full,
    NoGrid,
    None,
}

/// <summary>
/// Stored AVIF pages for browsers that cannot decode them. Firefox decodes no grid AVIF (a large page split
/// into tiles, which releases and Maki's own conversion both write), so the reader probes once and asks with
/// <c>avif=nogrid</c>, or <c>avif=none</c> when the browser decodes no AVIF at all. Such pages go out as WebP
/// made on the way out; every other client gets the stored bytes.
/// </summary>
public static class AvifPages
{
    public static bool IsAvif(string entryName) =>
        Path.GetExtension(entryName).Equals(".avif", StringComparison.OrdinalIgnoreCase);

    public static AvifSupport SupportOf(HttpRequest request) => request.Query["avif"].ToString() switch
    {
        "nogrid" => AvifSupport.NoGrid,
        "none" => AvifSupport.None,
        _ => AvifSupport.Full,
    };

    /// <summary>The ETag suffix that keeps a flagged answer apart from the stored page.</summary>
    public static string ETagSuffix(AvifSupport support) => support switch
    {
        AvifSupport.NoGrid => "-nogrid",
        AvifSupport.None => "-noavif",
        _ => "",
    };

    public static bool NeedsTranscode(ReadOnlySpan<byte> page, AvifSupport support) =>
        support == AvifSupport.None || (support == AvifSupport.NoGrid && ImageCodec.IsAvifGrid(page));

    public static bool NeedsTranscode(Stream page, AvifSupport support) =>
        support == AvifSupport.None || (support == AvifSupport.NoGrid && ImageCodec.IsAvifGrid(page));

    /// <summary>
    /// Result of <see cref="ServeAsync"/>: either a transcoded buffer (<see cref="Bytes"/>) or the original
    /// <see cref="Stream"/> ready to stream directly (owned by the caller when non-null).
    /// </summary>
    public readonly record struct ServedAvif(byte[]? Bytes, Stream? Stream, string ContentType, bool Converted);

    /// <summary>
    /// The page as the browser can show it: the stored stream when it decodes it, else WebP (JPEG past
    /// WebP's edge limit). <c>Converted</c> is false when the page had to be sent as stored because it
    /// did not decode. Takes ownership of <paramref name="page"/>, disposing it when returning <see cref="ServedAvif.Bytes"/>.
    /// </summary>
    public static async Task<ServedAvif> ServeAsync(
        Stream page, AvifSupport support, CancellationToken ct)
    {
        Stream src = page;
        if (!page.CanSeek)
        {
            var copy = PooledStreams.Get("avif-page");
            try
            {
                await using (page)
                {
                    await page.CopyToAsync(copy, ct);
                }

                copy.Position = 0;
                src = copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        var startPos = src.Position;
        try
        {
            int weight;
            if (support == AvifSupport.NoGrid)
            {
                var (isGrid, width, height) = ImageCodec.InspectAvif(src);
                if (!isGrid)
                {
                    return new ServedAvif(null, src, "image/avif", true);
                }

                weight = 2 * (width > 0 && height > 0 ? ImageWorkGate.Weigh(width, height) : ImageWorkGate.Weigh(src));
            }
            else if (support == AvifSupport.None)
            {
                var (_, width, height) = ImageCodec.InspectAvif(src);
                weight = 2 * (width > 0 && height > 0 ? ImageWorkGate.Weigh(width, height) : ImageWorkGate.Weigh(src));
            }
            else
            {
                return new ServedAvif(null, src, "image/avif", true);
            }

            try
            {
                var (converted, type) = await ImageWorkGate.RunAsync(
                    () => Task.FromResult(ImageCodec.TranscodeForBrowser(src)), weight, ct);
                await src.DisposeAsync();
                return new ServedAvif(converted, null, type, true);
            }
            catch (NetVips.VipsException)
            {
                src.Position = startPos;
                return new ServedAvif(null, src, "image/avif", false);
            }
        }
        catch
        {
            await src.DisposeAsync();
            throw;
        }
    }
}
