using NetVips;

namespace Maki.Core.Images;

// 64-bit difference hash (dHash) on a 9x8 box-averaged greyscale grid.
public static class PerceptualHash
{
    private const int Cell = 16;
    internal const int ThumbWidth = 9 * Cell;
    internal const int ThumbHeight = 8 * Cell;

    public static ulong OfFile(string path)
    {
        // Shrink-on-load thumbnail avoids decoding the full page into memory.
        using var thumb = ImageCodec.ThumbnailFile(path, ThumbWidth, ThumbHeight);
        return OfThumbnail(thumb);
    }

    internal static unsafe ulong OfThumbnail(NetVips.Image thumb)
    {
        // Through 8-bit sRGB first so 16-bit PNGs do not stay 16-bit in greyscale.
        using var srgb = thumb.Colourspace(Enums.Interpretation.Srgb);
        using var grey = srgb.Colourspace(Enums.Interpretation.Bw);
        using var flat = grey.HasAlpha() ? grey.Flatten(background: [255]) : grey.Copy();
        var ptr = flat.WriteToMemory(out var size);
        try { return Of(new ReadOnlySpan<byte>((void*)ptr, (int)size), flat.Width, flat.Height); }
        finally { if (ptr != IntPtr.Zero) global::NetVips.NetVips.Free(ptr); }
    }

    public static ulong Of(byte[] grey, int width, int height) => Of(grey.AsSpan(), width, height);

    public static ulong Of(ReadOnlySpan<byte> grey, int width, int height)
    {
        // Box averaging (no ringing/sharpening) keeps cross-resolution gradients consistent.
        Span<long> cells = stackalloc long[72], counts = stackalloc long[72];
        for (var y = 0; y < height; y++)
        {
            var cy = y * 8 / height * 9;
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var cell = cy + x * 9 / width;
                cells[cell] += grey[row + x];
                counts[cell]++;
            }
        }

        ulong hash = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++, bit++)
                if (cells[y * 9 + x] * counts[y * 9 + x + 1] > cells[y * 9 + x + 1] * counts[y * 9 + x])
                    hash |= 1UL << bit;
        return hash;
    }

    public static int Distance(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);
}
