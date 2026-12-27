using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// A plane of complex numbers and its Fourier transform. The transform leaves the frequencies out of order
/// and the plane on its side, which <see cref="WatermarkWaves"/> can do without: it only multiplies two of
/// them and goes back.
/// </summary>
internal sealed class WatermarkPlane(int width, int height, ArrayPool<float> room) : IDisposable
{
    /// <summary>Columns that go through a pass together, so what they touch stays in the processor's cache.</summary>
    private const int Strip = 64;

    public int Width => width;
    public int Height => height;
    public int Size => width * height;
    public float[] Re { get; private set; } = room.Rent(width * height);
    public float[] Im { get; private set; } = room.Rent(width * height);

    public WatermarkPlane Cleared()
    {
        Re.AsSpan(0, Size).Clear();
        Im.AsSpan(0, Size).Clear();
        return this;
    }

    public void Dispose()
    {
        room.Return(Re);
        room.Return(Im);
        (Re, Im) = ([], []);
    }

    /// <summary>To frequencies. Only the first <paramref name="used"/> columns may have something in them.</summary>
    public void Forward(int used)
    {
        Down(Re, Im, width, height, Math.Min(width, (used + Vector<float>.Count - 1) / Vector<float>.Count * Vector<float>.Count), false);
        Turn(width, height);
        Down(Re, Im, height, width, height, false);
    }

    /// <summary>Back again, <see cref="Size"/> times too large.</summary>
    public void Back()
    {
        Down(Re, Im, height, width, height, true);
        Turn(height, width);
        Down(Re, Im, width, height, width, true);
    }

    private void Turn(int across, int down)
    {
        const int tile = 16;
        var (re, im) = (room.Rent(Size), room.Rent(Size));
        var (fromRe, fromIm) = (Re, Im);
        for (var top = 0; top < down; top += tile)
        {
            for (var left = 0; left < across; left += tile)
            {
                for (var y = top; y < Math.Min(down, top + tile); y++)
                {
                    for (var x = left; x < Math.Min(across, left + tile); x++)
                    {
                        re[x * down + y] = fromRe[y * across + x];
                        im[x * down + y] = fromIm[y * across + x];
                    }
                }
            }
        }

        room.Return(fromRe);
        room.Return(fromIm);
        (Re, Im) = (re, im);
    }

    /// <summary>
    /// Transforms the first <paramref name="used"/> columns of a plane, four rows at a time. Forward goes from large
    /// steps to small ones and leaves the frequencies in the order of <see cref="Order"/>; back takes that order.
    /// </summary>
    private static void Down(float[] re, float[] im, int width, int height, int used, bool back)
    {
        var waves = Waves(height);
        for (var left = 0; left < used; left += Strip)
        {
            var count = Math.Min(Strip, used - left);
            if (!back)
            {
                var size = height;
                for (; size >= 4; size /= 4)
                {
                    Fours(re, im, width, height, left, count, size, waves, false);
                }

                if (size == 2)
                {
                    Twos(re, im, width, height, left, count);
                }
            }
            else
            {
                var size = BitOperations.Log2((uint)height) % 2 == 0 ? 4 : 8;
                if (size == 8)
                {
                    Twos(re, im, width, height, left, count);
                }

                for (; size <= height; size *= 4)
                {
                    Fours(re, im, width, height, left, count, size, waves, true);
                }
            }
        }
    }

    private static void Twos(float[] re, float[] im, int width, int height, int left, int count)
    {
        for (var row = 0; row < height; row += 2)
        {
            foreach (var plane in (ReadOnlySpan<float[]>)[re, im])
            {
                var a = MemoryMarshal.Cast<float, Vector<float>>(plane.AsSpan(row * width + left, count));
                var b = MemoryMarshal.Cast<float, Vector<float>>(plane.AsSpan((row + 1) * width + left, count));
                for (var i = 0; i < a.Length; i++)
                {
                    (a[i], b[i]) = (a[i] + b[i], a[i] - b[i]);
                }
            }
        }
    }

    private static void Fours(float[] re, float[] im, int width, int height, int left, int count, int size, (float Re, float Im)[] waves, bool back)
    {
        var quarter = size / 4;
        var every = height / size;
        for (var j = 0; j < quarter; j++)
        {
            var (w1, w2, w3) = (waves[j * every], waves[2 * j * every], waves[3 * j * every]);
            var (c1, s1) = (new Vector<float>(w1.Re), new Vector<float>(w1.Im));
            var (c2, s2) = (new Vector<float>(w2.Re), new Vector<float>(w2.Im));
            var (c3, s3) = (new Vector<float>(w3.Re), new Vector<float>(w3.Im));
            for (var start = j; start < height; start += size)
            {
                var (at, step) = (start * width + left, quarter * width);
                var r0 = Row(re, at);
                var i0 = Row(im, at);
                var r1 = Row(re, at + step);
                var i1 = Row(im, at + step);
                var r2 = Row(re, at + 2 * step);
                var i2 = Row(im, at + 2 * step);
                var r3 = Row(re, at + 3 * step);
                var i3 = Row(im, at + 3 * step);
                if (back)
                {
                    for (var i = 0; i < r0.Length; i++)
                    {
                        // Times the wave's mirror image, then the four sums.
                        var (br, bi) = (r1[i] * c1 + i1[i] * s1, i1[i] * c1 - r1[i] * s1);
                        var (cr, ci) = (r2[i] * c2 + i2[i] * s2, i2[i] * c2 - r2[i] * s2);
                        var (dr, di) = (r3[i] * c3 + i3[i] * s3, i3[i] * c3 - r3[i] * s3);
                        var (pr, pi, qr, qi) = (r0[i] + cr, i0[i] + ci, r0[i] - cr, i0[i] - ci);
                        var (sr, si, tr, ti) = (br + dr, bi + di, br - dr, bi - di);
                        (r0[i], i0[i], r2[i], i2[i]) = (pr + sr, pi + si, pr - sr, pi - si);
                        (r1[i], i1[i], r3[i], i3[i]) = (qr - ti, qi + tr, qr + ti, qi - tr);
                    }
                }
                else
                {
                    for (var i = 0; i < r0.Length; i++)
                    {
                        var (pr, pi, qr, qi) = (r0[i] + r2[i], i0[i] + i2[i], r0[i] - r2[i], i0[i] - i2[i]);
                        var (sr, si, tr, ti) = (r1[i] + r3[i], i1[i] + i3[i], r1[i] - r3[i], i1[i] - i3[i]);
                        var (br, bi) = (qr + ti, qi - tr);
                        var (cr, ci) = (pr - sr, pi - si);
                        var (dr, di) = (qr - ti, qi + tr);
                        (r0[i], i0[i]) = (pr + sr, pi + si);
                        (r1[i], i1[i]) = (br * c1 - bi * s1, br * s1 + bi * c1);
                        (r2[i], i2[i]) = (cr * c2 - ci * s2, cr * s2 + ci * c2);
                        (r3[i], i3[i]) = (dr * c3 - di * s3, dr * s3 + di * c3);
                    }
                }
            }
        }

        Span<Vector<float>> Row(float[] plane, int at) => MemoryMarshal.Cast<float, Vector<float>>(plane.AsSpan(at, count));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (float Re, float Im)[]> Known = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int[]> Opposites = new();

    private static (float Re, float Im)[] Waves(int size) => Known.GetOrAdd(
        size, static n => [.. Enumerable.Range(0, n).Select(k => ((float)Math.Cos(2 * Math.PI * k / n), (float)-Math.Sin(2 * Math.PI * k / n)))]);

    /// <summary>For each place in the order the transform leaves, the place of the frequency with the other sign.</summary>
    public static int[] Opposite(int size) => Opposites.GetOrAdd(size, static n =>
    {
        var order = Enumerable.Range(0, n).Select(at => Order(at, n)).ToArray();
        var places = new int[n];
        for (var at = 0; at < n; at++)
        {
            places[order[at]] = at;
        }

        return [.. order.Select(k => places[(n - k) % n])];
    });

    private static int Order(int at, int size) => size <= 2 ? at : at / (size / 4) + 4 * Order(at % (size / 4), size / 4);
}

/// <summary>
/// Searches a whole page for a stamp with Fourier transforms: every place at once, for the cost of one pass
/// over the page whatever the stamp's size. The page is cut into blocks of rows, and columns past the page
/// come round from its other side, where there is room without edges.
/// </summary>
internal sealed class WatermarkWaves : IDisposable
{
    private readonly record struct Shape(int Width, int Height, int Reach)
    {
        public int Step => Height - Reach;
        public int Blocks(int rows) => (rows + Reach + Step - 1) / Step;
        public double Cost => (double)Width * Height * BitOperations.Log2((uint)(Width * Height));
    }

    /// <summary>What one step of a transform costs next to one pixel of a stamp at one place. Measured on ARM.</summary>
    private const double StepCost = 1.1;

    private const int Largest = 1024;

    /// <summary>A stamp keeps its frequencies from page to page up to this many of them, which take 2 MB.</summary>
    private const int MostKept = 1 << 17;

    private readonly WatermarkEdges _page;
    private readonly ArrayPool<float> _room;
    private readonly Dictionary<Shape, (WatermarkPlane Edges, WatermarkPlane Strength)[]> _blocks = [];

    public WatermarkWaves(WatermarkEdges page, ArrayPool<float> room) => (_page, _room) = (page, room);

    /// <summary>Where the memory of a search comes from.</summary>
    public ArrayPool<float> Room => _room;

    public void Dispose()
    {
        foreach (var (edges, strength) in _blocks.Values.SelectMany(b => b))
        {
            edges.Dispose();
            strength.Dispose();
        }

        _blocks.Clear();
    }

    /// <summary>
    /// The smallest block that costs hardly more than any other for each row it searches: a small one leaves less over at
    /// the page's end and stays in the processor's cache. It hardly depends on the page's height, so a stamp's own
    /// frequencies serve every page of a file.
    /// </summary>
    private Shape? For(WatermarkStamp stamp, int x0, int columns)
    {
        // As much room as the stamp hangs over the page's side: one side's share serves the other as well.
        var over = Math.Max(_page.Left - x0, x0 + columns - 1 + stamp.Width - _page.Left - _page.Width);
        var width = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(_page.Width + Math.Max(0, over), Math.Max(columns, stamp.Width)));
        var reach = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, stamp.Height));
        Shape? best = null;
        var most = Math.Min(Largest, (int)BitOperations.RoundUpToPowerOf2((uint)(_page.Height + reach)));
        for (var height = 2 * reach; height <= most && width <= Largest; height *= 2)
        {
            var shape = new Shape(width, height, reach);
            if (best is not { } other || shape.Cost / shape.Step < 0.9 * other.Cost / other.Step)
            {
                best = shape;
            }
        }

        return best;
    }

    /// <summary>Whether this is the cheaper way to search <paramref name="rows"/> rows of places for a stamp with <paramref name="pixels"/> edges.</summary>
    public bool Pays(WatermarkStamp stamp, int pixels, int x0, int columns, int rows) =>
        For(stamp, x0, columns) is { } shape && StepCost * shape.Blocks(_page.Height) * shape.Cost < (double)pixels * columns * rows;

    /// <summary>The product of the stamp with the page, and the page's own strength under it, at every offset from (x0, y0) on.</summary>
    public void Products(WatermarkStamp stamp, int x0, int y0, int columns, int rows, Span<float> product, Span<float> strength)
    {
        var shape = For(stamp, x0, columns)!.Value;
        if (!_blocks.TryGetValue(shape, out var blocks))
        {
            _blocks[shape] = blocks = [.. Enumerable.Range(0, shape.Blocks(_page.Height)).Select(b => Block(shape, b))];
        }

        var kept = shape.Width * shape.Height <= MostKept;
        var (edges, mask) = stamp.Waves(shape.Width, shape.Height, _room, kept);
        var (left, top) = (x0 - _page.Left, y0 - _page.Top + shape.Reach);
        for (var row = 0; row < rows;)
        {
            var (block, line) = Math.DivRem(top + row, shape.Step);
            var count = Math.Min(rows - row, shape.Step - line);
            using var both = Times(blocks[block], edges, mask, 1f / (shape.Width * shape.Height));
            both.Back();
            for (var y = 0; y < count; y++)
            {
                for (var x = 0; x < columns;)
                {
                    var from = (left + x) & (shape.Width - 1);
                    var run = Math.Min(columns - x, shape.Width - from);
                    both.Re.AsSpan((line + y) * shape.Width + from, run).CopyTo(product[((row + y) * columns + x)..]);
                    both.Im.AsSpan((line + y) * shape.Width + from, run).CopyTo(strength[((row + y) * columns + x)..]);
                    x += run;
                }
            }

            row += count;
        }

        if (!kept)
        {
            edges.Dispose();
            mask.Dispose();
        }
    }

    private (WatermarkPlane, WatermarkPlane) Block(Shape shape, int number)
    {
        var (edges, strength) = (new WatermarkPlane(shape.Width, shape.Height, _room).Cleared(), new WatermarkPlane(shape.Width, shape.Height, _room).Cleared());
        var top = number * shape.Step - shape.Reach;
        for (var y = Math.Max(0, -top); y < Math.Min(shape.Height, _page.Height - top); y++)
        {
            var (from, to) = ((top + y) * _page.Width, y * shape.Width);
            _page.X.AsSpan(from, _page.Width).CopyTo(edges.Re.AsSpan(to));
            _page.Y.AsSpan(from, _page.Width).CopyTo(edges.Im.AsSpan(to));
            _page.Energy.AsSpan(from, _page.Width).CopyTo(strength.Re.AsSpan(to));
        }

        edges.Forward(_page.Width);
        strength.Forward(_page.Width);
        return (edges, strength);
    }

    /// <summary>
    /// The frequencies of both answers in one plane, the product in its real part and the strength in the other. The
    /// product of two planes of directions has their agreement in its real part only, which half of the sum with its
    /// mirror image keeps.
    /// </summary>
    private WatermarkPlane Times((WatermarkPlane Edges, WatermarkPlane Strength) page, WatermarkPlane edges, WatermarkPlane mask, float scale)
    {
        // The planes lie on their side here.
        var (across, down) = (edges.Height, edges.Width);
        var both = new WatermarkPlane(edges.Width, edges.Height, _room);
        var (acrossBack, downBack) = (WatermarkPlane.Opposite(across), WatermarkPlane.Opposite(down));
        var (pageRe, pageIm, re, im) = (page.Edges.Re, page.Edges.Im, edges.Re, edges.Im);
        var (allRe, allIm, maskRe, maskIm) = (page.Strength.Re, page.Strength.Im, mask.Re, mask.Im);
        var (intoRe, intoIm) = (both.Re, both.Im);
        for (var y = 0; y < down; y++)
        {
            var (row, other) = (y * across, downBack[y] * across);
            for (var x = 0; x < across; x++)
            {
                var (i, j) = (row + x, other + acrossBack[x]);
                var oneRe = pageRe[i] * re[i] + pageIm[i] * im[i];
                var oneIm = pageIm[i] * re[i] - pageRe[i] * im[i];
                var twoRe = pageRe[j] * re[j] + pageIm[j] * im[j];
                var twoIm = pageIm[j] * re[j] - pageRe[j] * im[j];
                var strongRe = allRe[i] * maskRe[i] + allIm[i] * maskIm[i];
                var strongIm = allIm[i] * maskRe[i] - allRe[i] * maskIm[i];
                intoRe[i] = ((oneRe + twoRe) / 2 - strongIm) * scale;
                intoIm[i] = ((oneIm - twoIm) / 2 + strongRe) * scale;
            }
        }

        return both;
    }
}
