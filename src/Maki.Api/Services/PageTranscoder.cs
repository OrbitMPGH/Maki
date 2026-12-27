using Maki.Core.Download;
using Maki.Core.Images;
using Maki.Core.Io;

namespace Maki.Api.Services;

/// <summary>A page for a reading app that cannot decode the format it is stored in.</summary>
public static class PageTranscoder
{
    public sealed record Page(string ContentType, Stream? AsIs, byte[]? Converted);

    /// <summary>
    /// The page as <paramref name="format"/>. Judged by its bytes, not its name: a page already in that
    /// format goes out untouched. Null when no decoder Maki allows can read it. Takes over
    /// <paramref name="stream"/>.
    /// </summary>
    public static async Task<Page?> AsAsync(Stream stream, TranscodeFormat format, CancellationToken ct)
    {
        var src = await PooledStreams.EnsureSeekableAsync(stream, "page-convert", ct);
        var wanted = format == TranscodeFormat.Png ? "image/png" : "image/jpeg";
        try
        {
            var startPos = src.Position;
            var header = new byte[64];
            var read = await src.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
            src.Position = startPos;
            if (ImageValidator.SniffMediaType(header.AsSpan(0, read)) == wanted)
            {
                var passthrough = src;
                src = null!;
                return new Page(wanted, passthrough, null);
            }

            var weight = ImageWorkGate.Weigh(src);
            return new Page(wanted, null, await ImageWorkGate.RunAsync(
                () => Task.FromResult(ImageCodec.Transcode(src, format)), weight, ct));
        }
        catch (NetVips.VipsException)
        {
            return null;
        }
        finally
        {
            if (src is not null)
            {
                await src.DisposeAsync();
            }
        }
    }
}
