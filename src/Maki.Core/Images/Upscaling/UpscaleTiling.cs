namespace Maki.Core.Images.Upscaling;

/// <summary>
/// One tile of a page. The interior (<see cref="X"/>, <see cref="Y"/>, <see cref="Width"/>,
/// <see cref="Height"/>) is what the tile contributes to the output. The model sees the interior
/// plus <see cref="Pad"/> px of context per side, rounded up to the model's multiple
/// (<see cref="ContextWidth"/>, <see cref="ContextHeight"/>). Any context past that runs off the
/// right and bottom.
/// </summary>
public readonly record struct UpscaleTile(
    int X, int Y, int Width, int Height, int Pad, int ContextWidth, int ContextHeight)
{
    /// <summary>The page column (or row) the model input reads at <paramref name="i"/>, edges reflected.</summary>
    public int SourceX(int i, int pageWidth) => UpscaleTiling.Reflect(X - Pad + i, pageWidth);

    /// <inheritdoc cref="SourceX"/>
    public int SourceY(int i, int pageHeight) => UpscaleTiling.Reflect(Y - Pad + i, pageHeight);
}

/// <summary>
/// Tiles with a reflected context pad, inferred independently and stitched back by their interiors.
/// Each axis takes as many tiles as fixed <see cref="TileSize"/> tiles would, split into equal spans,
/// and every tile of a page shares one context size: ORT plans memory per input shape.
///
/// <para>
/// Tiles are small so several run at once inside the memory one large tile took (a worker's
/// activations scale with its tile's area), and so blank margins, gutters and bubble interiors
/// become whole flat tiles that skip the model: about 20% of a sampled page at 96 to 192 px against
/// 12% at 384. A 12 px pad matches 16 px within 2 levels on SPAN-S; the extra context of a small
/// tile costs less than the parallelism gains.
/// </para>
/// </summary>
public static class UpscaleTiling
{
    public const int TileSize = 96;

    /// <summary>The tile size on a GPU, where a 96 px tile leaves the device idle between dispatches.</summary>
    public const int GpuTileSize = 256;

    /// <summary>
    /// The context sides a <see cref="GpuTileSize"/> plan rounds up to for the default <see cref="ContextPad"/>.
    /// The GPU compiles and verifies each context shape on its own, and an exact shape changed with almost every page
    /// height (webtoon slices), so each one sent a page to the CPU and recompiled the model. Multiples of 4, so every
    /// model's multiple divides them, and the last is a full tile plus its pads.
    /// </summary>
    public static readonly IReadOnlyList<int> GpuContextSides = [64, 96, 128, 160, 192, 224, 256, GpuTileSize + 2 * ContextPad];

    /// <summary>
    /// The bundled Maki 2x file is cropped for this pad and returns only the interior, so change it
    /// together with it (<c>distribution/upscale-models/crop_maki_2x.py --pad</c>). A pad smaller than a
    /// model's crop fails that model at load.
    /// </summary>
    public const int ContextPad = 12;

    /// <summary>Largest per-model context pad supported (Maki 2x Pro Colour uses 20 px per side).</summary>
    public const int MaxContextPad = 20;

    /// <summary>
    /// The GPU context side buckets for a model whose pad is <paramref name="pad"/>: <see cref="GpuContextSides"/>
    /// for <see cref="ContextPad"/>, and the same buckets topped with <c>GpuTileSize + 2 * pad</c> for wider pads.
    /// </summary>
    public static IReadOnlyList<int> GpuContextSidesFor(int pad) =>
        pad == ContextPad
            ? GpuContextSides
            : [64, 96, 128, 160, 192, 224, 256, GpuTileSize + 2 * pad];

    public static int RoundUp(int value, int multiple) =>
        multiple <= 1 ? value : (value + multiple - 1) / multiple * multiple;

    /// <summary>
    /// Mirrors <paramref name="i"/> into [0, n) without repeating the edge pixel (numpy "reflect"),
    /// as many times as it takes.
    /// </summary>
    public static int Reflect(int i, int n)
    {
        if (n <= 1)
        {
            return 0;
        }

        var period = 2 * (n - 1);
        i %= period;
        if (i < 0)
        {
            i += period;
        }

        return i < n ? i : period - i;
    }

    /// <param name="multiple">The context tile is rounded up to this (4 for SPAN-S, else 1).</param>
    /// <param name="square">
    /// Every page gets the same <c>tile + 2 * pad</c> square context, whatever its size, so an engine that
    /// compiles per input shape compiles once. Interiors and positions do not change; the extra context
    /// runs off the right and bottom like any rounding.
    /// </param>
    /// <remarks>
    /// A <see cref="GpuTileSize"/> plan rounds each context side up to the next of <see cref="GpuContextSidesFor"/>,
    /// with the same interiors and positions: the extra context runs off the right and bottom as with <paramref name="square"/>.
    /// </remarks>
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
        if (!square && tile == GpuTileSize && pad >= ContextPad && pad <= MaxContextPad)
        {
            contextWidth = GpuSide(contextWidth, multiple, pad);
            contextHeight = GpuSide(contextHeight, multiple, pad);
        }

        var tiles = new List<UpscaleTile>(columns.Count * rows.Count);
        foreach (var (y, th) in rows)
        foreach (var (x, tw) in columns)
        {
            tiles.Add(new UpscaleTile(x, y, tw, th, pad, contextWidth, contextHeight));
        }

        return tiles;
    }

    /// <summary>
    /// The smallest of <see cref="GpuContextSidesFor"/> that holds <paramref name="side"/> and is a multiple of
    /// <paramref name="multiple"/>; <paramref name="side"/> itself when none is.
    /// </summary>
    public static int GpuSide(int side, int multiple = 1, int pad = ContextPad)
    {
        foreach (var bucket in GpuContextSidesFor(pad))
        {
            if (side <= bucket && bucket % Math.Max(1, multiple) == 0)
            {
                return bucket;
            }
        }

        return side;
    }

    /// <summary><c>ceil(length / tile)</c> spans whose lengths differ by at most one, longest first.</summary>
    private static List<(int Start, int Length)> Spans(int length, int tile)
    {
        var count = (length + tile - 1) / tile;
        var size = length / count;
        var longer = length % count;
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
