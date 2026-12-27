using System.Buffers;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// How a copy differs in size from the mark as it was worked out: <paramref name="Share"/> of its size in
/// ten-thousandths, and where between two pixels its corner lies, in quarters. Zero for a copy of the same size.
/// </summary>
public readonly record struct WatermarkSize(int Share, int QuarterX, int QuarterY)
{
    public bool Same => Share == 0;
    public float Scale => Share / 10_000f;
}

/// <summary>
/// Finds a mark that was worked out where a site drew it larger or smaller. Some sites fit theirs to each
/// panel, so its copies never have quite the same size.
/// </summary>
internal static class WatermarkSizes
{
    private const float Smallest = 0.6f;
    private const float Largest = 1.5f;
    private const float Step = 1.04f;

    /// <summary>The search runs at half the page's size, this many pixels past the box.</summary>
    private const int Margin = 32;

    /// <summary>An edge of the mark counts from this much of the strongest one there is.</summary>
    private const float LeastEdge = 0.15f;

    /// <summary>The empty rim round the mark whose edges are compared, so its outline counts.</summary>
    private const int Rim = 2;

    /// <summary>A larger part is searched the slow way, or its frequencies would take hundreds of MB.</summary>
    private const int MostPrepared = 1 << 20;

    /// <summary>The least agreement of the edges.</summary>
    private const float Agrees = 0.5f;

    /// <summary>The mark at the size it best fits in or round a box, and its corner there. Null when it is not there at any size.</summary>
    public static (WatermarkInk Ink, WatermarkSize Size, int X, int Y)? Find(WatermarkInk mark, WatermarkBox box, NativeRaster page)
    {
        var (left, top) = (Math.Max(0, box.X - Margin), Math.Max(0, box.Y - Margin));
        var (width, height) = ((Math.Min(page.Width, box.Right + Margin) - left) / 2, (Math.Min(page.Height, box.Bottom + Margin) - top) / 2);
        if (width < 32 || height < 8)
        {
            return null;
        }

        var (grey, mean) = Half(page, left, top, width, height);
        using var there = WatermarkEdges.Of(grey, 0, 0, width, height);
        if (width * height <= MostPrepared)
        {
            there.Prepare(ArrayPool<float>.Shared);
        }

        var best = (Score: 0f, Scale: 1f, X: 0f, Y: 0f);
        for (var scale = Smallest; scale <= Largest; scale *= Step)
        {
            Try(scale);
        }

        for (var (middle, by) = (best.Scale, -3); by <= 3; by++)
        {
            Try(middle * (1 + 0.01f * by));
        }

        if (best.Score < Agrees)
        {
            return null;
        }

        // From here at the page's own size: the size that leaves the fewest edges of the mark with it taken off.
        var (x, y) = (left + 2 * best.X, top + 2 * best.Y);
        var least = (Left: float.MaxValue, Ink: mark, Size: default(WatermarkSize), X: 0, Y: 0);
        for (var by = -5; by <= 5; by++)
        {
            Fit((int)(10_000 * best.Scale * (1 + 0.004f * by)), 0, 0, 3);
        }

        if (least.Left == float.MaxValue)
        {
            return null;
        }

        for (var (middle, by) = (least.Size.Share, -3); by <= 3; by++)
        {
            Fit(middle + 10 * by, 0, 0, 2);
        }

        for (var (share, quarter) = (least.Size.Share, 1); quarter < 4; quarter++)
        {
            Fit(share, quarter, 0, 1);
        }

        for (var (size, quarter) = (least.Size, 1); quarter < 4; quarter++)
        {
            Fit(size.Share, size.QuarterX, quarter, 1);
        }

        return (least.Ink, least.Size, least.X, least.Y);

        void Try(float scale)
        {
            using var stamp = Stamp(mark.Resize(scale / 2), mean);
            var (acrossX, acrossY) = (width - stamp.Width, height - stamp.Height);
            // Where the box touches the page's edge, the edge may cut the mark.
            var (x0, x1) = (Math.Min(0, acrossX) - (box.X == 0 ? stamp.Width / 3 : 0), Math.Max(0, acrossX) + (box.Right >= page.Width ? stamp.Width / 3 : 0));
            var (y0, y1) = (Math.Min(0, acrossY) - (box.Y == 0 ? stamp.Height / 2 : 0), Math.Max(0, acrossY) + (box.Bottom >= page.Height ? stamp.Height / 2 : 0));
            foreach (var hit in stamp.Best(there, x0, x1, y0, y1, 1, 0.01f, 1, 1))
            {
                if (hit.Score > best.Score)
                {
                    best = (hit.Score, scale, hit.X + Rim, hit.Y + Rim);
                }
            }
        }

        void Fit(int share, int quarterX, int quarterY, int reach)
        {
            var size = new WatermarkSize(share, quarterX, quarterY);
            var ink = mark.Resize(size);
            // The place is kept by the mark's middle, which stays put when the size is a little off.
            var (atX, atY) = least.Left == float.MaxValue
                ? (x + (mark.Width * best.Scale - ink.Width) / 2, y + (mark.Height * best.Scale - ink.Height) / 2)
                : (least.X + (least.Ink.Width - ink.Width) / 2f, least.Y + (least.Ink.Height - ink.Height) / 2f);
            var (foundX, foundY, rest) = ink.Least(page.Span, page.Width, page.Height, (int)MathF.Round(atX), (int)MathF.Round(atY), reach);
            if (rest < least.Left)
            {
                least = (rest, ink, size, foundX, foundY);
            }
        }
    }

    private static (byte[] Grey, float Mean) Half(NativeRaster page, int left, int top, int width, int height)
    {
        var rgb = page.Span;
        var grey = new byte[width * height];
        var all = 0L;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var sum = 0;
                for (var row = 0; row < 2; row++)
                {
                    var at = 3 * ((top + 2 * y + row) * page.Width + left + 2 * x);
                    for (var i = 0; i < 6; i++)
                    {
                        sum += rgb[at + i];
                    }
                }

                grey[y * width + x] = (byte)(sum / 12);
                all += sum / 12;
            }
        }

        return (grey, all / (float)grey.Length);
    }

    /// <summary>The mark's edges on a page of one shade.</summary>
    private static WatermarkStamp Stamp(WatermarkInk ink, float shade)
    {
        var (width, height) = (Math.Max(WatermarkEdges.LeastWidth, ink.Width + 2 * Rim), ink.Height + 2 * Rim);
        var grey = new byte[width * height];
        Array.Fill(grey, (byte)shade);
        for (var i = 0; i < ink.Opacity.Length; i++)
        {
            var (y, x) = Math.DivRem(i, ink.Width);
            var own = (ink.Colour[3 * i] + ink.Colour[3 * i + 1] + ink.Colour[3 * i + 2]) / 3f;
            grey[(y + Rim) * width + x + Rim] = (byte)Math.Min(255, own + (255 - ink.Opacity[i]) / 255f * shade);
        }

        var edges = WatermarkEdges.Of(grey, 0, 0, width, height);
        for (var i = 0; i < grey.Length; i++)
        {
            if (edges.Energy[i] < LeastEdge)
            {
                (edges.X[i], edges.Y[i]) = (0, 0);
            }
        }

        return new WatermarkStamp(width, height, edges.X, edges.Y);
    }
}
