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

    /// <summary>
    /// The page as the browser can show it: the stored bytes when it decodes them, else WebP (JPEG past
    /// WebP's edge limit). <c>Converted</c> is false when the page had to be sent as stored because it
    /// did not decode. Disposes <paramref name="page"/>.
    /// </summary>
    public static async Task<(byte[] Bytes, string ContentType, bool Converted)> ServeAsync(
        Stream page, AvifSupport support, CancellationToken ct)
    {
        byte[] bytes;
        await using (page)
        {
            using var buffer = PooledStreams.Get("avif-page");
            await page.CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }

        if (!NeedsTranscode(bytes, support))
        {
            return (bytes, "image/avif", true);
        }

        try
        {
            var (converted, type) = await ImageWorkGate.RunAsync(
                () => Task.FromResult(ImageCodec.TranscodeForBrowser(bytes)), 2 * ImageWorkGate.Weigh(bytes), ct);
            return (converted, type, true);
        }
        catch (NetVips.VipsException)
        {
            return (bytes, "image/avif", false);
        }
    }
}
