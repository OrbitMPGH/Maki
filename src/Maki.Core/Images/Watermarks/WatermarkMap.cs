namespace Maki.Core.Images.Watermarks;

/// <summary>A site's mark on a page: its box in the page's own pixels, and how sure the detector was (0 to 1).</summary>
public readonly record struct WatermarkBox(int X, int Y, int Width, int Height, float Score = 1)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>The page round a find in grey, at the size the detector saw it, and where that lies on the page at that size.</summary>
public sealed record WatermarkPatch(int Left, int Top, int Width, int Height, byte[] Grey)
{
    /// <summary>Cuts the patch of a mark, with more than half its size on every side: the mark can be larger than what was found. <paramref name="scale"/> is the page's working size over its own.</summary>
    public static WatermarkPatch Cut(NativeRaster page, WatermarkBox mark, double scale)
    {
        var (left, top) = ((int)(mark.X * scale), (int)(mark.Y * scale));
        var (width, height) = ((int)(mark.Width * scale), (int)(mark.Height * scale));
        var (aroundX, aroundY) = (Math.Max(40, width * 3 / 5), Math.Max(40, height * 3 / 4));
        var (right, bottom) = (Math.Min(page.Width, left + width + aroundX), Math.Min(page.Height, top + height + aroundY));

        // Corners on whole cells of a quarter of the size, so the patch can be halved twice.
        (left, top) = (Math.Max(0, left - aroundX) & ~3, Math.Max(0, top - aroundY) & ~3);
        return new WatermarkPatch(left, top, right - left, bottom - top, Shades(page, left, top, right - left, bottom - top));
    }

    /// <summary>Part of an RGB image in grey.</summary>
    public static byte[] Shades(NativeRaster page, int left, int top, int width, int height)
    {
        var grey = new byte[width * height];
        Shades(page, left, top, width, height, grey);
        return grey;
    }

    /// <summary>The same into <paramref name="grey"/>.</summary>
    public static void Shades(NativeRaster page, int left, int top, int width, int height, Span<byte> grey)
    {
        for (var y = 0; y < height; y++)
        {
            var row = page.Row(top + y).Slice(left * 3, width * 3);
            for (var x = 0; x < width; x++)
            {
                grey[y * width + x] = (byte)((row[x * 3] * 299 + row[x * 3 + 1] * 587 + row[x * 3 + 2] * 114 + 500) / 1000);
            }
        }
    }
}

/// <summary>
/// A place on a page that looks like a mark. <paramref name="Whole"/> also takes in the weaker response
/// joined to the box, since a box round the sure part alone can leave half a mark behind.
/// <paramref name="Look"/> is its lettering without the art behind it, <see cref="WatermarkMap.LookWidth"/> x
/// <see cref="WatermarkMap.LookHeight"/> levels, so the same mark on two pages can be told by its look.
/// <paramref name="Patch"/> is what <see cref="WatermarkCopies"/> learns the mark from.
/// </summary>
public readonly record struct WatermarkFind(WatermarkBox Box, WatermarkBox Whole, byte[] Look, WatermarkPatch? Patch = null);

/// <summary>Turns the detector's two maps (is this cell part of a mark, and is it the mark's ink) into finds on the page.</summary>
public static class WatermarkMap
{
    /// <summary>Cells a mark covers at least: smaller ones are specks.</summary>
    private const int MinCells = 24;

    /// <summary>The response that still counts as the rest of a mark, and how much larger it may make the box.</summary>
    private const float WeakThreshold = 0.12f;
    private const float MaxGrowth = 2.5f;

    public const int LookWidth = 32;
    public const int LookHeight = 8;

    /// <summary>
    /// One find for each connected region of cells above <paramref name="threshold"/>, after gaps up to
    /// 8 cells wide and 2 high are closed (the letters of one line). <paramref name="scale"/> is page
    /// pixels a cell. A region that lies in the padding outside the page is left out.
    /// </summary>
    public static List<WatermarkFind> Finds(
        ReadOnlySpan<float> map, ReadOnlySpan<float> ink, int width, int height, float threshold, double scale, int pageWidth, int pageHeight)
    {
        var on = Close(map, width, height, threshold);
        var weak = (bool[]?)null;
        var finds = new List<WatermarkFind>();
        var stack = new Stack<int>();
        var values = new List<float>();
        for (var start = 0; start < on.Length; start++)
        {
            if (!on[start])
            {
                continue;
            }

            values.Clear();
            var (left, top, right, bottom) = Take(on, start, map, values);
            if (values.Count < MinCells || right - left < 6 || bottom - top < 2
                || left * scale > pageWidth - 8 || top * scale > pageHeight - 4)
            {
                continue;
            }

            var box = Box(left, top, right, bottom, Confidence(values));

            // Two finds can share one weak region, so each fills a copy of it.
            weak ??= Close(map, width, height, WeakThreshold);
            var (l, t, r, b) = Take((bool[])weak.Clone(), start, map, null);
            var whole = Box(l, t, r, b, box.Score);
            if ((long)whole.Width * whole.Height > MaxGrowth * box.Width * box.Height)
            {
                whole = box;
            }

            finds.Add(new WatermarkFind(box, whole, Look(ink, width, left, top, right - left, bottom - top)));
        }

        return finds;

        WatermarkBox Box(int left, int top, int right, int bottom, float score)
        {
            var (x, y) = (Math.Max(0, (int)(left * scale)), Math.Max(0, (int)(top * scale)));
            return new WatermarkBox(x, y, Math.Min(pageWidth, (int)(right * scale)) - x, Math.Min(pageHeight, (int)(bottom * scale)) - y, score);
        }

        // Clears the region a cell belongs to and gives its bounds.
        (int Left, int Top, int Right, int Bottom) Take(bool[] cells, int start, ReadOnlySpan<float> map, List<float>? into)
        {
            int left = width, right = 0, top = height, bottom = 0;
            cells[start] = false;
            stack.Push(start);
            while (stack.TryPop(out var at))
            {
                var (y, x) = Math.DivRem(at, width);
                into?.Add(map[at]);
                left = Math.Min(left, x);
                right = Math.Max(right, x + 1);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y + 1);
                for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                {
                    for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                    {
                        var next = ny * width + nx;
                        if (cells[next])
                        {
                            cells[next] = false;
                            stack.Push(next);
                        }
                    }
                }
            }

            return (left, top, right, bottom);
        }
    }

    /// <summary>The ink map inside a box, averaged by area to one size.</summary>
    internal static byte[] Look(ReadOnlySpan<float> ink, int stride, int left, int top, int width, int height)
    {
        var look = new byte[LookWidth * LookHeight];
        for (var y = 0; y < LookHeight; y++)
        {
            for (var x = 0; x < LookWidth; x++)
            {
                // In units of 1/LookHeight and 1/LookWidth of a cell, so the overlaps are whole numbers.
                var (y0, y1, x0, x1) = (y * height, (y + 1) * height, x * width, (x + 1) * width);
                var sum = 0.0;
                for (var cy = y0 / LookHeight; cy * LookHeight < y1; cy++)
                {
                    var tall = Math.Min(y1, (cy + 1) * LookHeight) - Math.Max(y0, cy * LookHeight);
                    for (var cx = x0 / LookWidth; cx * LookWidth < x1; cx++)
                    {
                        var wide = Math.Min(x1, (cx + 1) * LookWidth) - Math.Max(x0, cx * LookWidth);
                        sum += (double)ink[(top + cy) * stride + left + cx] * tall * wide;
                    }
                }

                look[y * LookWidth + x] = (byte)Math.Clamp(sum / (width * height) * 255, 0, 255);
            }
        }

        return look;
    }

    /// <summary>The mean of the surer half: a mark's rim is always unsure, and says nothing about its middle.</summary>
    private static float Confidence(List<float> values)
    {
        values.Sort();
        var take = Math.Min(values.Count, Math.Max(8, values.Count / 2));
        var sum = 0.0;
        for (var i = values.Count - take; i < values.Count; i++)
        {
            sum += values[i];
        }

        return (float)(sum / take);
    }

    /// <summary>Cells above the threshold, dilated and eroded with a 9 x 3 box. Outside the map counts as on for the erosion, so nothing is cut at its edge.</summary>
    private static bool[] Close(ReadOnlySpan<float> map, int width, int height, float threshold)
    {
        var on = new bool[width * height];
        for (var i = 0; i < on.Length; i++)
        {
            on[i] = map[i] > threshold;
        }

        return Spread(Spread(on, width, height, value: true), width, height, value: false);
    }

    private static bool[] Spread(bool[] source, int width, int height, bool value)
    {
        var rows = new bool[source.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var hit = false;
                for (var k = Math.Max(0, x - 4); k <= Math.Min(width - 1, x + 4) && !hit; k++)
                {
                    hit = source[y * width + k] == value;
                }

                rows[y * width + x] = hit;
            }
        }

        var result = new bool[source.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var hit = rows[y * width + x]
                    || (y > 0 && rows[(y - 1) * width + x])
                    || (y < height - 1 && rows[(y + 1) * width + x]);
                result[y * width + x] = hit == value;
            }
        }

        return result;
    }
}
