using System.Numerics;
using System.Runtime.InteropServices;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// The direction of the edges in a part of a page, at the detector's working size. Every edge is divided by
/// its own strength plus <see cref="Soft"/> levels, so a strong art line counts little more than the edge of
/// a faint mark. <see cref="Left"/> and <see cref="Top"/> say where the part lies on the page.
/// </summary>
internal sealed class WatermarkEdges
{
    private const float Soft = 8f;

    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }
    public float[] X { get; }
    public float[] Y { get; }

    /// <summary>X² + Y² of each pixel.</summary>
    public float[] Energy { get; }

    private WatermarkEdges(int left, int top, int width, int height)
    {
        (Left, Top, Width, Height) = (left, top, width, height);
        (X, Y, Energy) = (new float[width * height], new float[width * height], new float[width * height]);
    }

    /// <summary>The part must be at least a vector wide (16 pixels on the widest hardware).</summary>
    public static WatermarkEdges Of(ReadOnlySpan<byte> grey, int left, int top, int width, int height)
    {
        // A light blur (1 2 1 both ways) keeps compression noise out of the directions. Rows carry one more
        // pixel on each side, a copy of their last.
        var stride = width + 2;
        var across = new float[stride * height];
        var line = new float[stride];
        for (var y = 0; y < height; y++)
        {
            var row = grey.Slice(y * width, width);
            for (var x = 0; x < width; x++)
            {
                line[x + 1] = row[x];
            }

            (line[0], line[^1]) = (row[0], row[^1]);
            var into = across.AsSpan(y * stride + 1, width);
            for (var x = 0; x < width; x = Next(x, width))
            {
                (Load(line, x) + Load(line, x + 1) * 2 + Load(line, x + 2)).CopyTo(into[x..]);
            }
        }

        var soft = new float[across.Length];
        for (var y = 0; y < height; y++)
        {
            var (above, here, below) = (Math.Max(0, y - 1) * stride + 1, y * stride + 1, Math.Min(height - 1, y + 1) * stride + 1);
            var into = soft.AsSpan(here - 1, stride);
            for (var x = 0; x < width; x = Next(x, width))
            {
                ((Load(across, above + x) + Load(across, here + x) * 2 + Load(across, below + x)) * (1 / 16f)).CopyTo(into[(x + 1)..]);
            }

            (into[0], into[^1]) = (into[1], into[^2]);
        }

        var edges = new WatermarkEdges(left, top, width, height);
        for (var y = 0; y < height; y++)
        {
            var (above, here, below) = (Math.Max(0, y - 1) * stride + 1, y * stride + 1, Math.Min(height - 1, y + 1) * stride + 1);
            var at = y * width;
            for (var x = 0; x < width; x = Next(x, width))
            {
                var dx = Load(soft, here + x + 1) - Load(soft, here + x - 1);
                var dy = Load(soft, below + x) - Load(soft, above + x);
                var strength = Vector.SquareRoot(dx * dx + dy * dy) + new Vector<float>(Soft);
                dx /= strength;
                dy /= strength;
                dx.CopyTo(edges.X, at + x);
                dy.CopyTo(edges.Y, at + x);
                (dx * dx + dy * dy).CopyTo(edges.Energy, at + x);
            }
        }

        return edges;

        static Vector<float> Load(float[] from, int at) => new(from, at);

        // The last step overlaps the one before, so a row needs no remainder.
        static int Next(int x, int width) => x + Vector<float>.Count >= width ? width : Math.Min(x + Vector<float>.Count, width - Vector<float>.Count);
    }

    /// <summary>
    /// The same edges without their sign, by doubling each one's angle: a grey letter is an edge up on a dark
    /// page and an edge down on a light one.
    /// </summary>
    public WatermarkEdges Unsigned()
    {
        var edges = new WatermarkEdges(Left, Top, Width, Height);
        for (var i = 0; i < X.Length; i++)
        {
            var strength = MathF.Sqrt(Energy[i]) + 1e-6f;
            edges.Set(i, (X[i] * X[i] - Y[i] * Y[i]) / strength, 2 * X[i] * Y[i] / strength);
        }

        return edges;
    }

    private void Set(int at, float x, float y) => (X[at], Y[at], Energy[at]) = (x, y, x * x + y * y);

    /// <summary>The same part at half the size. <see cref="Left"/> and <see cref="Top"/> must be even.</summary>
    public WatermarkEdges Half()
    {
        var half = new WatermarkEdges(Left / 2, Top / 2, Width / 2, Height / 2);
        for (var y = 0; y < half.Height; y++)
        {
            for (var x = 0; x < half.Width; x++)
            {
                var at = 2 * y * Width + 2 * x;
                half.Set(
                    y * half.Width + x,
                    (X[at] + X[at + 1] + X[at + Width] + X[at + Width + 1]) / 4,
                    (Y[at] + Y[at + 1] + Y[at + Width] + Y[at + Width + 1]) / 4);
            }
        }

        return half;
    }
}

/// <summary>Where a stamp lies in a part of a page, how well the edges there agree with it (1 is exactly), and how much of it is inside.</summary>
internal readonly record struct WatermarkMatch(float Score, float Share, int X, int Y);

/// <summary>The edges every copy of a mark has in common; zero where the copies differ or have no edge.</summary>
internal sealed class WatermarkStamp
{
    private readonly float[] _mask;
    private readonly float[] _sums;

    public int Width { get; }
    public int Height { get; }
    public float[] X { get; }
    public float[] Y { get; }

    public WatermarkStamp(int width, int height, float[] x, float[] y)
    {
        (Width, Height, X, Y) = (width, height, x, y);
        _mask = new float[x.Length];
        _sums = new float[(width + 1) * (height + 1)];
        for (var row = 0; row < height; row++)
        {
            var sum = 0f;
            for (var column = 0; column < width; column++)
            {
                var at = row * width + column;
                var weight = x[at] * x[at] + y[at] * y[at];
                _mask[at] = weight > 0 ? 1 : 0;
                sum += weight;
                _sums[(row + 1) * (width + 1) + column + 1] = _sums[row * (width + 1) + column + 1] + sum;
            }
        }
    }

    /// <summary>The stamp seen in a mirror: no page has it, so what it still matches is chance.</summary>
    public WatermarkStamp Mirror(bool upDown)
    {
        var (x, y) = (new float[X.Length], new float[Y.Length]);
        for (var row = 0; row < Height; row++)
        {
            for (var column = 0; column < Width; column++)
            {
                var from = upDown ? (Height - 1 - row) * Width + column : row * Width + Width - 1 - column;
                var at = row * Width + column;
                (x[at], y[at]) = upDown ? (X[from], -Y[from]) : (-X[from], Y[from]);
            }
        }

        return new WatermarkStamp(Width, Height, x, y);
    }

    public WatermarkStamp Half()
    {
        var (width, height) = ((Width + 1) / 2, (Height + 1) / 2);
        var (x, y) = (new float[width * height], new float[width * height]);
        for (var row = 0; row < Height; row++)
        {
            for (var column = 0; column < Width; column++)
            {
                x[row / 2 * width + column / 2] += X[row * Width + column] / 4;
                y[row / 2 * width + column / 2] += Y[row * Width + column] / 4;
            }
        }

        return new WatermarkStamp(width, height, x, y);
    }

    /// <summary>The share of the stamp inside the part of the page when it lies at (x, y).</summary>
    private float Share(WatermarkEdges page, int x, int y)
    {
        var (left, right) = (Math.Clamp(page.Left - x, 0, Width), Math.Clamp(page.Left + page.Width - x, 0, Width));
        var (top, bottom) = (Math.Clamp(page.Top - y, 0, Height), Math.Clamp(page.Top + page.Height - y, 0, Height));
        var inside = At(bottom, right) - At(top, right) - At(bottom, left) + At(top, left);
        return Math.Max(0, inside) / Math.Max(1e-3f, _sums[^1]);

        float At(int row, int column) => _sums[row * (Width + 1) + column];
    }

    /// <summary>A mark cut by the page's edge has less to go by, so more agreement is asked of it.</summary>
    private float Weigh(float product, float energy, float share) =>
        share <= 0.2f ? 0 : product / MathF.Sqrt(Math.Max(energy, 1e-3f) * Math.Max(share * _sums[^1], 1e-3f)) * MathF.Min(1, MathF.Sqrt(share / 0.6f));

    /// <summary>The agreement at every offset from (x0, y0) to (x1, y1), both included.</summary>
    private float[] Scores(WatermarkEdges page, int x0, int x1, int y0, int y1)
    {
        var (columns, rows) = (x1 - x0 + 1, y1 - y0 + 1);
        var scores = new float[columns * rows];
        var product = new float[columns];
        var energy = new float[columns];
        for (var row = 0; row < rows; row++)
        {
            var y = y0 + row;
            if (columns < 32)
            {
                Dots(page, x0, y, product, energy);
            }
            else
            {
                Sweep(page, x0, y, product, energy);
            }

            for (var column = 0; column < columns; column++)
            {
                scores[row * columns + column] = Weigh(product[column], energy[column], Share(page, x0 + column, y));
            }
        }

        return scores;
    }

    /// <summary>One row of offsets, one offset at a time: best for a few.</summary>
    private void Dots(WatermarkEdges page, int x0, int y, float[] product, float[] energy)
    {
        for (var column = 0; column < product.Length; column++)
        {
            var x = x0 + column - page.Left;
            var (from, to) = (Math.Max(0, -x), Math.Min(Width, page.Width - x));
            var (sum, all) = (0f, 0f);
            for (var line = Math.Max(0, page.Top - y); to > from && line < Math.Min(Height, page.Top + page.Height - y); line++)
            {
                var mine = line * Width + from;
                var there = (y + line - page.Top) * page.Width + x + from;
                var length = to - from;
                sum += Dot(X.AsSpan(mine, length), page.X.AsSpan(there, length)) + Dot(Y.AsSpan(mine, length), page.Y.AsSpan(there, length));
                all += Dot(_mask.AsSpan(mine, length), page.Energy.AsSpan(there, length));
            }

            (product[column], energy[column]) = (sum, all);
        }
    }

    /// <summary>One row of offsets, one pixel of the stamp at a time over all of them: best for many.</summary>
    private void Sweep(WatermarkEdges page, int x0, int y, float[] product, float[] energy)
    {
        Array.Clear(product);
        Array.Clear(energy);
        for (var line = Math.Max(0, page.Top - y); line < Math.Min(Height, page.Top + page.Height - y); line++)
        {
            var there = (y + line - page.Top) * page.Width;
            for (var column = 0; column < Width; column++)
            {
                var mine = line * Width + column;
                var x = x0 + column - page.Left;
                var (from, to) = (Math.Max(0, -x), Math.Min(product.Length, page.Width - x));
                if (_mask[mine] == 0 || to <= from)
                {
                    continue;
                }

                var length = to - from;
                Add(product.AsSpan(from, length), energy.AsSpan(from, length), page.X.AsSpan(there + x + from, length), X[mine],
                    page.Y.AsSpan(there + x + from, length), Y[mine], page.Energy.AsSpan(there + x + from, length));
            }
        }
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var first = MemoryMarshal.Cast<float, Vector<float>>(a);
        var second = MemoryMarshal.Cast<float, Vector<float>>(b);
        var sum = Vector<float>.Zero;
        for (var i = 0; i < first.Length; i++)
        {
            sum += first[i] * second[i];
        }

        var total = Vector.Sum(sum);
        for (var i = first.Length * Vector<float>.Count; i < a.Length; i++)
        {
            total += a[i] * b[i];
        }

        return total;
    }

    private static void Add(
        Span<float> product, Span<float> energy, ReadOnlySpan<float> x, float byX, ReadOnlySpan<float> y, float byY, ReadOnlySpan<float> all)
    {
        var sums = MemoryMarshal.Cast<float, Vector<float>>(product);
        var energies = MemoryMarshal.Cast<float, Vector<float>>(energy);
        var xs = MemoryMarshal.Cast<float, Vector<float>>(x);
        var ys = MemoryMarshal.Cast<float, Vector<float>>(y);
        var alls = MemoryMarshal.Cast<float, Vector<float>>(all);
        for (var i = 0; i < sums.Length; i++)
        {
            sums[i] += xs[i] * byX + ys[i] * byY;
            energies[i] += alls[i];
        }

        for (var i = sums.Length * Vector<float>.Count; i < product.Length; i++)
        {
            product[i] += x[i] * byX + y[i] * byY;
            energy[i] += all[i];
        }
    }

    /// <summary>The best offsets in a range, best first, with none within <paramref name="apartX"/> and <paramref name="apartY"/> of a better one.</summary>
    public List<WatermarkMatch> Best(WatermarkEdges page, int x0, int x1, int y0, int y1, int count, float floor, int apartX, int apartY)
    {
        var scores = Scores(page, x0, x1, y0, y1);
        var columns = x1 - x0 + 1;
        var rows = y1 - y0 + 1;
        var found = new List<WatermarkMatch>();
        while (found.Count < count)
        {
            var at = 0;
            for (var i = 1; i < scores.Length; i++)
            {
                at = scores[i] > scores[at] ? i : at;
            }

            if (scores[at] < floor)
            {
                break;
            }

            var (row, column) = Math.DivRem(at, columns);
            found.Add(new WatermarkMatch(scores[at], Share(page, x0 + column, y0 + row), x0 + column, y0 + row));
            for (var y = Math.Max(0, row - apartY); y <= Math.Min(rows - 1, row + apartY); y++)
            {
                var from = Math.Max(0, column - apartX);
                scores.AsSpan(y * columns + from, Math.Min(columns - 1, column + apartX) - from + 1).Clear();
            }
        }

        return found;
    }
}
