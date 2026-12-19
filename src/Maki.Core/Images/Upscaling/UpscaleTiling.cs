namespace Maki.Core.Images.Upscaling;

public readonly record struct UpscaleTile(
    int X, int Y, int Width, int Height, int Pad, int ContextWidth, int ContextHeight)
{
    public int SourceX(int i, int pageWidth) => UpscaleTiling.Reflect(X - Pad + i, pageWidth);
    public int SourceY(int i, int pageHeight) => UpscaleTiling.Reflect(Y - Pad + i, pageHeight);
}

public static class UpscaleTiling
{
    public const int TileSize = 96;
    public const int GpuTileSize = 256;

    // Multiples of 4 so GPU engines compile a fixed set of context shapes instead of recompiling per page height.
    public static readonly IReadOnlyList<int> GpuContextSides = [64, 96, 128, 160, 192, 224, 256, GpuTileSize + 2 * ContextPad];

    // Must match bundled Maki 2x crop pad (distribution/upscale-models/crop_maki_2x.py --pad).
    public const int ContextPad = 12;

    public static int RoundUp(int value, int multiple) =>
        multiple <= 1 ? value : (value + multiple - 1) / multiple * multiple;

    // Mirrors i into [0, n) without repeating the edge pixel (numpy "reflect").
    public static int Reflect(int i, int n)
    {
        if (n <= 1) return 0;
        var period = 2 * (n - 1);
        i %= period;
        if (i < 0) i += period;
        return i < n ? i : period - i;
    }

    public static IReadOnlyList<UpscaleTile> Plan(
        int width, int height, int multiple = 1, int tile = TileSize, int pad = ContextPad, bool square = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(tile, 1);
        var columns = Spans(width, tile);
        var rows = Spans(height, tile);
        var contextWidth = RoundUp((square ? tile : columns[0].Length) + 2 * pad, multiple);
        var contextHeight = RoundUp((square ? tile : rows[0].Length) + 2 * pad, multiple);
        if (!square && tile == GpuTileSize && pad == ContextPad)
        {
            contextWidth = GpuSide(contextWidth, multiple);
            contextHeight = GpuSide(contextHeight, multiple);
        }

        var tiles = new List<UpscaleTile>(columns.Count * rows.Count);
        foreach (var (y, th) in rows)
        foreach (var (x, tw) in columns)
            tiles.Add(new UpscaleTile(x, y, tw, th, pad, contextWidth, contextHeight));
        return tiles;
    }

    public static int GpuSide(int side, int multiple = 1)
    {
        var m = Math.Max(1, multiple);
        foreach (var bucket in GpuContextSides)
            if (side <= bucket && bucket % m == 0) return bucket;
        return side;
    }

    private static List<(int Start, int Length)> Spans(int length, int tile)
    {
        var count = (length + tile - 1) / tile;
        int size = length / count, longer = length % count;
        var spans = new List<(int, int)>(count);
        for (int i = 0, start = 0; i < count; i++)
        {
            var span = size + (i < longer ? 1 : 0);
            spans.Add((start, span));
            start += span;
        }
        return spans;
    }
}
