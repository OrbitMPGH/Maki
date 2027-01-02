using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Maki.Core.Images.Watermarks;

/// <summary>A mark to take out of a page: its box and, when it could be worked out by itself, the mark and where its corner should lie.</summary>
public readonly record struct WatermarkSpot(WatermarkBox Box, WatermarkInk? Ink = null, int X = 0, int Y = 0);

/// <summary>
/// A mark by itself, without a page behind it, in the page's own pixels: what it adds to each pixel (its
/// colour times its opacity) and its opacity. A page with the mark on it shows this and whatever the opacity
/// lets through, so the art under a see-through mark can be worked out instead of guessed.
/// </summary>
public sealed class WatermarkInk
{
    /// <summary>Opacity below this (of 255) is noise in the estimate.</summary>
    public const int Faint = 8;

    /// <summary>An edge of the mark is a step of more than this many levels between two pixels, in colour or opacity.</summary>
    private const int EdgeStep = 12;

    /// <summary>Edges looked at in each direction at most, spread evenly over the mark.</summary>
    private const int MostEdges = 3000;
    private const int FewestEdges = 120;

    /// <summary>Edges looked at everywhere when a mark is searched for.</summary>
    private const int SearchEdges = 300;

    /// <summary>A leftover edge counts up to this many levels, so one hard line in the art does not decide.</summary>
    private const float MostLeft = 40;

    /// <summary>The least share of the page a pixel is taken to show: under a solid part nothing can be worked out.</summary>
    private const float LeastShown = 0.12f;

    private readonly List<(int First, int Second)> _edges;

    public int Width { get; }
    public int Height { get; }

    /// <summary>What the mark adds, RGB.</summary>
    public byte[] Colour { get; }

    /// <summary>How much of the page it hides, 255 for all of it.</summary>
    public byte[] Opacity { get; }

    public WatermarkInk(int width, int height, byte[] colour, byte[] opacity)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(colour.Length, 3 * width * height);
        ArgumentOutOfRangeException.ThrowIfNotEqual(opacity.Length, width * height);
        (Width, Height, Colour, Opacity) = (width, height, colour, opacity);
        _edges = [.. Edges(1, 0), .. Edges(0, 1)];
    }

    /// <summary>How far another estimate of the same size is off this one: the mean difference in opacity, in levels, where either has something.</summary>
    public float Off(WatermarkInk other)
    {
        var (sum, n) = (0L, 0);
        for (var i = 0; i < Opacity.Length; i++)
        {
            if (Opacity[i] >= Faint || other.Opacity[i] >= Faint)
            {
                sum += Math.Abs(Opacity[i] - other.Opacity[i]);
                n++;
            }
        }

        return n == 0 ? 0 : (float)sum / n;
    }

    /// <summary>The pairs of neighbours the mark's edges lie between.</summary>
    private List<(int, int)> Edges(int right, int down)
    {
        var all = new List<(int, int)>();
        for (var y = 0; y < Height - down; y++)
        {
            for (var x = 0; x < Width - right; x++)
            {
                var first = y * Width + x;
                var second = first + down * Width + right;
                var colour = 0;
                for (var band = 0; band < 3; band++)
                {
                    colour = Math.Max(colour, Math.Abs(Colour[first * 3 + band] - Colour[second * 3 + band]));
                }

                if (Math.Abs(Opacity[first] - Opacity[second]) + colour > EdgeStep)
                {
                    all.Add((first, second));
                }
            }
        }

        var step = Math.Max(1, all.Count / MostEdges);
        return step == 1 ? all : [.. all.Where((_, i) => i % step == 0)];
    }

    /// <summary>
    /// Where the mark lies exactly, within <paramref name="reach"/> pixels of (<paramref name="x"/>,
    /// <paramref name="y"/>): there, taking it off leaves the fewest edges of its own. Each edge counts by how
    /// much of the page shows beside it, so a solid part is judged by its own lettering. <c>Clear</c> is how
    /// many times more edges the next best place leaves: near 1, the mark is not there or the estimate is poor.
    /// </summary>
    public (int X, int Y, float Clear) Place(ReadOnlySpan<byte> rgb, int width, int height, int x, int y, int reach)
    {
        var side = 2 * reach + 1;
        if (_edges.Count < FewestEdges)
        {
            return (x, y, 0);
        }

        var left = Left(rgb, width, height, x - reach, y - reach, side, side);
        var best = Array.IndexOf(left, left.Min());
        var next = float.MaxValue;
        for (var i = 0; i < left.Length; i++)
        {
            if (Math.Abs(i % side - best % side) > 1 || Math.Abs(i / side - best / side) > 1)
            {
                next = Math.Min(next, left[i]);
            }
        }

        return left[best] == float.MaxValue
            ? (x, y, 0)
            : (x - reach + best % side, y - reach + best / side, next / Math.Max(1e-3f, left[best]));
    }

    /// <summary>The place within <paramref name="reach"/> pixels that leaves the fewest edges of the mark, and how strong those are. The most there is for hardly any mark.</summary>
    internal (int X, int Y, float Left) Least(ReadOnlySpan<byte> rgb, int width, int height, int x, int y, int reach)
    {
        if (_edges.Count < FewestEdges)
        {
            return (x, y, float.MaxValue);
        }

        var side = 2 * reach + 1;
        var left = Left(rgb, width, height, x - reach, y - reach, side, side);
        var best = Array.IndexOf(left, left.Min());
        return left[best] == float.MaxValue ? (x, y, float.MaxValue) : (x - reach + best % side, y - reach + best / side, left[best]);
    }

    /// <summary>
    /// Looks for the mark in a wider area, its corner anywhere from (<paramref name="left"/>, <paramref name="top"/>)
    /// to (<paramref name="right"/>, <paramref name="bottom"/>): with a few of its edges everywhere, then exactly
    /// (<see cref="Place"/>) round the best place.
    /// </summary>
    public (int X, int Y, float Clear) Find(ReadOnlySpan<byte> rgb, int width, int height, int left, int top, int right, int bottom, int reach)
    {
        if (right < left || bottom < top)
        {
            return Place(rgb, width, height, left, top, reach);
        }

        // Some rows of places at a time, or a box as large as a page would take hundreds of MB.
        const int band = 256;
        var columns = right - left + 1;
        var (least, x, y) = (float.PositiveInfinity, left, top);
        for (var from = top; from <= bottom; from += band)
        {
            var rest = Left(rgb, width, height, left, from, columns, Math.Min(band, bottom - from + 1), Math.Max(1, _edges.Count / SearchEdges));
            if (rest.Min() is var best && best < least)
            {
                var (row, column) = Math.DivRem(Array.IndexOf(rest, best), columns);
                (least, x, y) = (best, left + column, from + row);
            }
        }

        return Place(rgb, width, height, x, y, reach);
    }

    /// <summary>
    /// The mean strength of the edges left with the mark taken off at each place of a grid whose first is
    /// (<paramref name="left"/>, <paramref name="top"/>); the most there is where hardly any of it is on the page.
    /// </summary>
    private float[] Left(ReadOnlySpan<byte> rgb, int width, int height, int left, int top, int columns, int rows, int every = 1)
    {
        // The part of the page all places cover as three planes, and a fourth that is 1 on the page when some of it lies past it.
        var lanes = (columns + Vector<float>.Count - 1) / Vector<float>.Count * Vector<float>.Count;
        var (stride, tall) = (Width + lanes, Height + rows - 1);
        var size = stride * tall;
        var inside = left >= 0 && top >= 0 && left + stride <= width && top + tall <= height;
        var room = ArrayPool<float>.Shared.Rent(4 * size);
        var red = room.AsSpan(0, size);
        var green = room.AsSpan(size, size);
        var blue = room.AsSpan(2 * size, size);
        var on = room.AsSpan(3 * size, size);
        if (!inside)
        {
            room.AsSpan(0, 4 * size).Clear();
        }

        var (from, to) = (Math.Max(0, -left), Math.Min(stride, width - left));
        for (var y = Math.Max(0, -top); y < Math.Min(tall, height - top); y++)
        {
            var at = 3 * ((top + y) * width + left + from);
            for (var i = y * stride + from; i < y * stride + to; i++, at += 3)
            {
                (red[i], green[i], blue[i]) = (rgb[at], rgb[at + 1], rgb[at + 2]);
            }

            if (!inside && to > from)
            {
                on.Slice(y * stride + from, to - from).Fill(1);
            }
        }

        var (sums, counts) = (new float[lanes * rows], new float[lanes * rows]);
        ref var reds = ref MemoryMarshal.GetReference(red);
        ref var greens = ref MemoryMarshal.GetReference(green);
        ref var blues = ref MemoryMarshal.GetReference(blue);
        var n = 0;
        for (var i = 0; i < _edges.Count; i += every, n++)
        {
            var (first, second) = _edges[i];
            var (one, other) = (Shown(first), Shown(second));
            var (byOne, byOther) = (new Vector<float>(1 / one), new Vector<float>(1 / other));
            var offRed = new Vector<float>(Colour[first * 3] / one - Colour[second * 3] / other);
            var offGreen = new Vector<float>(Colour[first * 3 + 1] / one - Colour[second * 3 + 1] / other);
            var offBlue = new Vector<float>(Colour[first * 3 + 2] / one - Colour[second * 3 + 2] / other);
            var weight = new Vector<float>(Math.Min(one, other) / 3);
            var (a, b) = (first / Width * stride + first % Width, second / Width * stride + second % Width);
            for (var row = 0; row < rows; row++, a += stride, b += stride)
            {
                for (var column = 0; column < lanes; column += Vector<float>.Count)
                {
                    var (p, q, into) = ((nuint)(a + column), (nuint)(b + column), row * lanes + column);
                    var step = Vector.Abs(Vector.LoadUnsafe(ref reds, p) * byOne - Vector.LoadUnsafe(ref reds, q) * byOther - offRed)
                        + Vector.Abs(Vector.LoadUnsafe(ref greens, p) * byOne - Vector.LoadUnsafe(ref greens, q) * byOther - offGreen)
                        + Vector.Abs(Vector.LoadUnsafe(ref blues, p) * byOne - Vector.LoadUnsafe(ref blues, q) * byOther - offBlue);
                    var rest = Vector.Min(step * weight, new Vector<float>(MostLeft));
                    if (!inside)
                    {
                        var both = new Vector<float>(on[(int)p..]) * new Vector<float>(on[(int)q..]);
                        rest *= both;
                        (new Vector<float>(counts, into) + both).CopyTo(counts, into);
                    }

                    (new Vector<float>(sums, into) + rest).CopyTo(sums, into);
                }
            }
        }

        ArrayPool<float>.Shared.Return(room);
        var means = new float[columns * rows];
        for (var i = 0; i < means.Length; i++)
        {
            var at = i / columns * lanes + i % columns;
            var count = inside ? n : (int)counts[at];
            means[i] = count < FewestEdges / 2 / every ? float.MaxValue : sums[at] / count;
        }

        return means;
    }

    /// <summary>The mark as large as a copy of another size (<see cref="WatermarkSizes"/>).</summary>
    public WatermarkInk Resize(WatermarkSize size) => size.Same ? this : Resize(size.Scale, size.QuarterX / 4f, size.QuarterY / 4f);

    internal WatermarkInk Resize(float scale, float byX = 0, float byY = 0)
    {
        var (across, down) = (Weights(Width, scale, byX), Weights(Height, scale, byY));
        var rows = new float[4 * across.Length * Height];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < across.Length; x++)
            {
                var into = 4 * (y * across.Length + x);
                for (var i = 0; i < across[x].By.Length; i++)
                {
                    var from = y * Width + across[x].From + i;
                    var by = across[x].By[i];
                    rows[into] += by * Colour[3 * from];
                    rows[into + 1] += by * Colour[3 * from + 1];
                    rows[into + 2] += by * Colour[3 * from + 2];
                    rows[into + 3] += by * Opacity[from];
                }
            }
        }

        var (colour, opacity) = (new byte[3 * across.Length * down.Length], new byte[across.Length * down.Length]);
        Span<float> sum = stackalloc float[4];
        for (var i = 0; i < opacity.Length; i++)
        {
            var (y, x) = Math.DivRem(i, across.Length);
            sum.Clear();
            for (var j = 0; j < down[y].By.Length; j++)
            {
                var from = 4 * ((down[y].From + j) * across.Length + x);
                for (var band = 0; band < 4; band++)
                {
                    sum[band] += down[y].By[j] * rows[from + band];
                }
            }

            for (var band = 0; band < 3; band++)
            {
                colour[3 * i + band] = (byte)(sum[band] + 0.5f);
            }

            opacity[i] = (byte)(sum[3] + 0.5f);
        }

        return new WatermarkInk(across.Length, down.Length, colour, opacity);
    }

    /// <summary>Which pixels each pixel of the other size is made of, and how much of each. What lies outside the mark is clear.</summary>
    private static (int From, float[] By)[] Weights(int size, float scale, float by)
    {
        var reach = Math.Max(1, 1 / scale);
        var weights = new (int, float[])[Math.Max(1, (int)MathF.Ceiling(size * scale + by))];
        for (var i = 0; i < weights.Length; i++)
        {
            var middle = (i + 0.5f - by) / scale - 0.5f;
            var (from, to) = ((int)MathF.Ceiling(middle - reach), (int)MathF.Floor(middle + reach));
            var all = Enumerable.Range(from, to - from + 1).Sum(j => Math.Max(0, 1 - Math.Abs(j - middle) / reach));
            var (first, last) = (Math.Clamp(from, 0, size - 1), Math.Clamp(to, 0, size - 1));
            weights[i] = (first, [.. Enumerable.Range(first, last - first + 1).Select(j => Math.Max(0, 1 - Math.Abs(j - middle) / reach) / all)]);
        }

        return weights;
    }

    /// <summary>The mark without the empty rows and columns round it, and its corner in this one. Null when there is hardly anything.</summary>
    public (WatermarkInk Ink, int X, int Y)? Trim()
    {
        int left = Width, top = Height, right = 0, bottom = 0, count = 0;
        for (var i = 0; i < Opacity.Length; i++)
        {
            if (Opacity[i] > 0)
            {
                var (y, x) = Math.DivRem(i, Width);
                (left, right, top, bottom) = (Math.Min(left, x), Math.Max(right, x + 1), Math.Min(top, y), Math.Max(bottom, y + 1));
                count++;
            }
        }

        if (count < FewestEdges)
        {
            return null;
        }

        var (width, height) = (right - left, bottom - top);
        var (colour, opacity) = (new byte[3 * width * height], new byte[width * height]);
        for (var y = 0; y < height; y++)
        {
            Colour.AsSpan(3 * ((top + y) * Width + left), 3 * width).CopyTo(colour.AsSpan(3 * y * width));
            Opacity.AsSpan((top + y) * Width + left, width).CopyTo(opacity.AsSpan(y * width));
        }

        return (new WatermarkInk(width, height, colour, opacity), left, top);
    }

    private float Shown(int pixel) => Math.Max(LeastShown, 1 - Opacity[pixel] / 255f);

    /// <summary>Several marks as bytes for the database: each as a lossless four-band WebP after its length.</summary>
    public static byte[] Pack(IReadOnlyList<WatermarkInk> inks)
    {
        using var all = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var ink in inks)
        {
            var pixels = new byte[4 * ink.Width * ink.Height];
            for (var i = 0; i < ink.Opacity.Length; i++)
            {
                ink.Colour.AsSpan(3 * i, 3).CopyTo(pixels.AsSpan(4 * i));
                pixels[4 * i + 3] = ink.Opacity[i];
            }

            var bytes = Raster.Wrap(ink.Width, ink.Height, 4, pixels).EncodeWebpLossless();
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            all.Write(length);
            all.Write(bytes);
        }

        return all.ToArray();
    }

    public static List<WatermarkInk> Unpack(byte[] packed)
    {
        var inks = new List<WatermarkInk>();
        for (var at = 0; at + 4 <= packed.Length;)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(at));
            if (length <= 0 || length > packed.Length - at - 4)
            {
                throw new InvalidDataException("The stored marks are cut short");
            }

            // A mark without a see-through pixel comes back without its fourth band; decoding adds an opaque one.
            var raster = Raster.Decode(packed.AsSpan(at + 4, length).ToArray());
            var (colour, opacity) = (new byte[3 * raster.Width * raster.Height], new byte[raster.Width * raster.Height]);
            for (var i = 0; i < opacity.Length; i++)
            {
                raster.Pixels.AsSpan(4 * i, 3).CopyTo(colour.AsSpan(3 * i));
                opacity[i] = raster.Pixels[4 * i + 3];
            }

            inks.Add(new WatermarkInk(raster.Width, raster.Height, colour, opacity));
            at += 4 + length;
        }

        return inks;
    }
}
