using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// The direction of the edges in a part of a page, at the detector's working size. Every edge is divided by
/// its own strength plus <see cref="Soft"/> levels, so a strong art line counts little more than the edge of
/// a faint mark. <see cref="Left"/> and <see cref="Top"/> say where the part lies on the page.
/// </summary>
internal sealed class WatermarkEdges : IDisposable
{
    private const float Soft = 8f;

    /// <summary>How far an edge looks round its pixel, and the least width there is a vector for.</summary>
    private const int Border = 2;
    internal const int LeastWidth = 16;

    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }
    public float[] X { get; private set; }
    public float[] Y { get; private set; }

    /// <summary>X² + Y² of each pixel.</summary>
    public float[] Energy { get; private set; }

    /// <summary>Set while whole searches of this part go by its frequencies (<see cref="Prepare"/>).</summary>
    public WatermarkWaves? Waves { get; private set; }

    /// <summary>
    /// For a part that is searched whole, for several stamps. Its frequencies take ten times the memory of its edges, so
    /// they go with <see cref="Dispose"/>, before the next part.
    /// </summary>
    public void Prepare(ArrayPool<float> room) => Waves ??= new WatermarkWaves(this, room);

    public void Dispose()
    {
        Waves?.Dispose();
        Waves = null;
        if (_room is not null)
        {
            _room.Return(X);
            _room.Return(Y);
            _room.Return(Energy);
            (X, Y, Energy, _room) = ([], [], [], null);
        }
    }

    /// <summary>Set when the planes above are borrowed. They can be longer than the part then, and go back with <see cref="Dispose"/>.</summary>
    private ArrayPool<float>? _room;

    private WatermarkEdges(int left, int top, int width, int height, ArrayPool<float>? room = null)
    {
        (Left, Top, Width, Height, _room) = (left, top, width, height, room);
        var size = width * height;
        (X, Y, Energy) = room is null ? (new float[size], new float[size], new float[size]) : (room.Rent(size), room.Rent(size), room.Rent(size));
    }

    /// <summary>The part must be at least a vector wide (16 pixels on the widest hardware).</summary>
    public static WatermarkEdges Of(ReadOnlySpan<byte> grey, int left, int top, int width, int height, ArrayPool<float>? room = null)
    {
        // A light blur (1 2 1 both ways) keeps compression noise out of the directions. Rows carry one more
        // pixel on each side, a copy of their last.
        var stride = width + 2;
        var across = room?.Rent(stride * height) ?? new float[stride * height];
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

        var soft = room?.Rent(stride * height) ?? new float[stride * height];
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

        room?.Return(across);
        var edges = new WatermarkEdges(left, top, width, height, room);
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

        room?.Return(soft);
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
        for (var i = 0; i < Width * Height; i++)
        {
            var strength = MathF.Sqrt(Energy[i]) + 1e-6f;
            edges.Set(i, (X[i] * X[i] - Y[i] * Y[i]) / strength, 2 * X[i] * Y[i] / strength);
        }

        return edges;
    }

    private void Set(int at, float x, float y) => (X[at], Y[at], Energy[at]) = (x, y, x * x + y * y);

    /// <summary>The same part at half the size. <see cref="Left"/> and <see cref="Top"/> must be even.</summary>
    public WatermarkEdges Half(ArrayPool<float>? room = null)
    {
        var half = new WatermarkEdges(Left / 2, Top / 2, Width / 2, Height / 2, room);
        Halve(0, half, 0, half.Height);
        return half;
    }

    /// <summary>
    /// What <see cref="Half"/> of <see cref="Of"/> gives, for a part of whole rows. The edges at full size take twelve times
    /// the memory of the page, so they exist for a few rows at a time only.
    /// </summary>
    public static WatermarkEdges HalfOf(ReadOnlySpan<byte> grey, int top, int width, int height, ArrayPool<float> room)
    {
        const int band = 64;
        var half = new WatermarkEdges(0, top / 2, width / 2, height / 2, room);
        for (var row = 0; row < half.Height; row += band / 2)
        {
            var (from, to) = (Math.Max(0, 2 * row - Border), Math.Min(height, 2 * row + band + Border));
            using var edges = Of(grey[(from * width)..(to * width)], 0, from, width, to - from, room);
            edges.Halve(2 * row - from, half, row, Math.Min(band / 2, half.Height - row));
        }

        return half;
    }

    private void Halve(int first, WatermarkEdges half, int into, int rows)
    {
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < half.Width; x++)
            {
                var at = (first + 2 * y) * Width + 2 * x;
                half.Set(
                    (into + y) * half.Width + x,
                    (X[at] + X[at + 1] + X[at + Width] + X[at + Width + 1]) / 4,
                    (Y[at] + Y[at + 1] + Y[at + Width] + Y[at + Width + 1]) / 4);
            }
        }
    }

    /// <summary>
    /// The edges of a part of whole rows between two corners and a little round them, the same there as in <see cref="Of"/>
    /// all of it.
    /// </summary>
    public static WatermarkEdges Near(ReadOnlySpan<byte> grey, int top, int width, int height, int x0, int y0, int x1, int y1, ArrayPool<float> room)
    {
        var left = Math.Clamp(x0 - Border, 0, Math.Max(0, width - LeastWidth));
        var right = Math.Clamp(x1 + Border, Math.Min(width, left + LeastWidth), width);
        var above = Math.Clamp(y0 - top - Border, 0, height - 1);
        var below = Math.Clamp(y1 - top + Border, above + 1, height);
        var part = ArrayPool<byte>.Shared.Rent((right - left) * (below - above));
        for (var row = above; row < below; row++)
        {
            grey.Slice(row * width + left, right - left).CopyTo(part.AsSpan((row - above) * (right - left)));
        }

        var edges = Of(part, left, top + above, right - left, below - above, room);
        ArrayPool<byte>.Shared.Return(part);
        return edges;
    }
}

/// <summary>Where a stamp lies in a part of a page, how well the edges there agree with it (1 is exactly), and how much of it is inside.</summary>
internal readonly record struct WatermarkMatch(float Score, float Share, int X, int Y);

/// <summary>The edges every copy of a mark has in common; zero where the copies differ or have no edge.</summary>
internal sealed class WatermarkStamp : IDisposable
{
    /// <summary>From this many offsets in a row on, a search first sums up the page's rows.</summary>
    private const int Wide = 32;

    /// <summary>Vectors of offsets a wide search takes at a time.</summary>
    private const int Block = 8;

    private readonly float[] _sums;

    /// <summary>The pixels that have an edge, and the stretches they form in each row.</summary>
    private readonly (int Row, int Column, float X, float Y)[] _on;
    private readonly (int Row, int From, int To)[] _runs;

    public int Width { get; }
    public int Height { get; }
    public float[] X { get; }
    public float[] Y { get; }

    public WatermarkStamp(int width, int height, float[] x, float[] y)
    {
        (Width, Height, X, Y) = (width, height, x, y);
        var on = new List<(int, int, float, float)>();
        var runs = new List<(int Row, int From, int To)>();
        _sums = new float[(width + 1) * (height + 1)];
        for (var row = 0; row < height; row++)
        {
            var sum = 0f;
            for (var column = 0; column < width; column++)
            {
                var at = row * width + column;
                var weight = x[at] * x[at] + y[at] * y[at];
                if (weight > 0)
                {
                    on.Add((row, column, x[at], y[at]));
                    if (runs is [.., var run] && run.Row == row && run.To == column)
                    {
                        runs[^1] = run with { To = column + 1 };
                    }
                    else
                    {
                        runs.Add((row, column, column + 1));
                    }
                }

                sum += weight;
                _sums[(row + 1) * (width + 1) + column + 1] = _sums[row * (width + 1) + column + 1] + sum;
            }
        }

        (_on, _runs) = ([.. on], [.. runs]);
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
    private void Score(WatermarkEdges page, int x0, int x1, int y0, int y1, Span<float> scores)
    {
        var (columns, rows) = (x1 - x0 + 1, y1 - y0 + 1);

        // Offsets that have the whole stamp on the page share their weight.
        var (from, to) = (Math.Clamp(page.Left - x0, 0, columns), Math.Clamp(page.Left + page.Width - Width - x0 + 1, 0, columns));
        if (page.Waves is { } waves && columns >= Wide && x0 > page.Left - Width && x1 <= page.Left + page.Width && y0 > page.Top - Height && y1 < page.Top + page.Height
            && waves.Pays(this, _on.Length, x0, columns, rows))
        {
            var strength = waves.Room.Rent(scores.Length);
            waves.Products(this, x0, y0, columns, rows, scores, strength);
            for (var row = 0; row < rows; row++)
            {
                var part = scores.Slice(row * columns, columns);
                WeighRow(row, part, strength.AsSpan(row * columns, columns), part);
            }

            waves.Room.Return(strength);
            return;
        }

        var wide = columns >= Wide;
        var step = Vector<float>.Count * (wide ? Block : 1);
        var lanes = (columns + step - 1) / step * step;
        var (product, energy) = (new float[lanes], new float[lanes]);

        // Past the page there are no edges: a search that reaches there runs on a copy with zeros round it. So does a wide
        // one, whose copy has the running sum of each row in place of the strength, which a stretch of pixels then takes two reads of.
        var (left, top, right, bottom) = (x0, y0, x0 + lanes + Width + 1, y1 + Height);
        var inside = !wide && left >= page.Left && top >= page.Top && right <= page.Left + page.Width && bottom <= page.Top + page.Height;
        var (width, size) = (right - left, (right - left) * (bottom - top));
        var room = inside ? [] : ArrayPool<float>.Shared.Rent(3 * size);
        ReadOnlySpan<float> x = page.X, y = page.Y, all = page.Energy;
        if (inside)
        {
            width = page.Width;
        }
        else
        {
            Copy(page.X, page, room.AsSpan(0, size), left, top, width);
            Copy(page.Y, page, room.AsSpan(size, size), left, top, width);
            Copy(page.Energy, page, room.AsSpan(2 * size, size), left, top, width);
            for (var row = 0; wide && row < bottom - top; row++)
            {
                var sum = 0f;
                foreach (ref var value in room.AsSpan(2 * size + row * width, width))
                {
                    (value, sum) = (sum, sum + value);
                }
            }

            x = room.AsSpan(0, size);
            y = room.AsSpan(size, size);
            all = room.AsSpan(2 * size, size);
        }

        // A large mark next to a small area lies past it for the most part, and those pixels add nothing: whole columns of
        // them go here, whole rows of them at each row of offsets.
        var (near, far) = (page.Left - x0 - lanes + 1, page.Left + page.Width - x0);
        var pixels = ArrayPool<(int Row, int Column, float X, float Y)>.Shared.Rent(_on.Length);
        var on = ArrayPool<int>.Shared.Rent(_on.Length);
        var (pixelsTo, runs, runsTo) = (new int[Height + 1], new List<(int Row, int From, int To)>(_runs.Length), new int[Height + 1]);
        var count = 0;
        foreach (var pixel in _on)
        {
            if (pixel.Column >= near && pixel.Column < far)
            {
                (pixels[count], on[count]) = (pixel, pixel.Row * width + pixel.Column);
                pixelsTo[pixel.Row + 1] = ++count;
            }
        }

        foreach (var run in _runs)
        {
            if (run.To > near && run.From < far)
            {
                runs.Add(run);
                runsTo[run.Row + 1] = runs.Count;
            }
        }

        for (var line = 1; line <= Height; line++)
        {
            (pixelsTo[line], runsTo[line]) = (Math.Max(pixelsTo[line], pixelsTo[line - 1]), Math.Max(runsTo[line], runsTo[line - 1]));
        }

        for (var row = 0; row < rows; row++)
        {
            var first = inside ? (y0 + row - page.Top) * width + x0 - page.Left : row * width;
            var (above, below) = (Math.Clamp(page.Top - y0 - row, 0, Height), Math.Clamp(page.Top + page.Height - y0 - row, 0, Height));
            var part = pixelsTo[above]..Math.Max(pixelsTo[above], pixelsTo[below]);
            if (wide)
            {
                Products(x, y, first, pixels.AsSpan(part), on.AsSpan(part), width, product);
                Stretches(all, first, CollectionsMarshal.AsSpan(runs)[runsTo[above]..Math.Max(runsTo[above], runsTo[below])], width, energy);
            }
            else
            {
                Both(x, y, all, first, pixels.AsSpan(part), on.AsSpan(part), width, product, energy);
            }

            WeighRow(row, product, energy, scores.Slice(row * columns, columns));
        }

        ArrayPool<int>.Shared.Return(on);
        ArrayPool<(int, int, float, float)>.Shared.Return(pixels);
        if (!inside)
        {
            ArrayPool<float>.Shared.Return(room);
        }

        void WeighRow(int row, ReadOnlySpan<float> product, ReadOnlySpan<float> energy, Span<float> into)
        {
            var whole = y0 + row >= page.Top && y0 + row + Height <= page.Top + page.Height && to > from;
            for (var column = 0; column < columns; column++)
            {
                if (whole && column == from)
                {
                    Weigh(product[from..to], energy[from..to], into[from..to]);
                    column = to - 1;
                    continue;
                }

                into[column] = Weigh(product[column], energy[column], Share(page, x0 + column, y0 + row));
            }
        }
    }

    private (WatermarkPlane Edges, WatermarkPlane Mask)? _waves;

    /// <summary>
    /// The stamp's frequencies, and those of where it has edges, for blocks of one size. To <paramref name="keep"/> them
    /// is for the next page, until another size is asked for or <see cref="Dispose"/>. Otherwise they are the caller's.
    /// </summary>
    public (WatermarkPlane Edges, WatermarkPlane Mask) Waves(int width, int height, ArrayPool<float> room, bool keep)
    {
        if (_waves is { } known && (known.Edges.Width, known.Edges.Height) == (width, height))
        {
            return known;
        }

        var (edges, mask) = (new WatermarkPlane(width, height, room).Cleared(), new WatermarkPlane(width, height, room).Cleared());
        foreach (var (row, column, x, y) in _on)
        {
            var at = row * width + column;
            (edges.Re[at], edges.Im[at], mask.Re[at]) = (x, y, 1);
        }

        edges.Forward(Width);
        mask.Forward(Width);
        if (keep)
        {
            Dispose();
            _waves = (edges, mask);
        }

        return (edges, mask);
    }

    public void Dispose()
    {
        _waves?.Edges.Dispose();
        _waves?.Mask.Dispose();
        _waves = null;
    }

    /// <summary><see cref="Weigh(float, float, float)"/> for offsets with the whole stamp on the page.</summary>
    private void Weigh(ReadOnlySpan<float> product, ReadOnlySpan<float> energy, Span<float> scores)
    {
        var all = Math.Max(_sums[^1] / Math.Max(1e-3f, _sums[^1]) * _sums[^1], 1e-3f);
        var i = 0;
        for (; i + Vector<float>.Count <= scores.Length; i += Vector<float>.Count)
        {
            var strength = Vector.Max(new Vector<float>(energy[i..]), new Vector<float>(1e-3f)) * all;
            (new Vector<float>(product[i..]) / Vector.SquareRoot(strength)).CopyTo(scores[i..]);
        }

        for (; i < scores.Length; i++)
        {
            scores[i] = product[i] / MathF.Sqrt(Math.Max(energy[i], 1e-3f) * all);
        }
    }

    /// <summary>Part of a plane of the page, zero where it lies past the page.</summary>
    private static void Copy(float[] plane, WatermarkEdges page, Span<float> into, int left, int top, int width)
    {
        into.Clear();
        var (from, to) = (Math.Max(left, page.Left), Math.Min(left + width, page.Left + page.Width));
        for (var row = Math.Max(0, page.Top - top); from < to && row < Math.Min(into.Length / width, page.Top + page.Height - top); row++)
        {
            plane.AsSpan((top + row - page.Top) * page.Width + from - page.Left, to - from).CopyTo(into[(row * width + from - left)..]);
        }
    }

    /// <summary>
    /// The product of the stamp with the page at a wide row of offsets from <paramref name="first"/> on. 8 vectors of
    /// offsets at a time go over the stamp's pixels (<paramref name="on"/> says where those lie), with their sums kept in registers.
    /// </summary>
    private void Products(
        ReadOnlySpan<float> x, ReadOnlySpan<float> y, int first, ReadOnlySpan<(int Row, int Column, float X, float Y)> pixels, ReadOnlySpan<int> on,
        int width, Span<float> product)
    {
        CheckRange(first, width, product.Length, Math.Min(x.Length, y.Length));
        ref var xs = ref MemoryMarshal.GetReference(x);
        ref var ys = ref MemoryMarshal.GetReference(y);
        var step = Vector<float>.Count;
        var n = (nuint)step;
        for (var column = 0; column < product.Length; column += Block * step)
        {
            var (a, b, c, d) = (Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero);
            var (e, f, g, h) = (Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero);
            for (var i = 0; i < pixels.Length; i++)
            {
                var at = (nuint)(first + column + on[i]);
                var (byX, byY) = (new Vector<float>(pixels[i].X), new Vector<float>(pixels[i].Y));
                a += Vector.LoadUnsafe(ref xs, at) * byX + Vector.LoadUnsafe(ref ys, at) * byY;
                b += Vector.LoadUnsafe(ref xs, at + n) * byX + Vector.LoadUnsafe(ref ys, at + n) * byY;
                c += Vector.LoadUnsafe(ref xs, at + 2 * n) * byX + Vector.LoadUnsafe(ref ys, at + 2 * n) * byY;
                d += Vector.LoadUnsafe(ref xs, at + 3 * n) * byX + Vector.LoadUnsafe(ref ys, at + 3 * n) * byY;
                e += Vector.LoadUnsafe(ref xs, at + 4 * n) * byX + Vector.LoadUnsafe(ref ys, at + 4 * n) * byY;
                f += Vector.LoadUnsafe(ref xs, at + 5 * n) * byX + Vector.LoadUnsafe(ref ys, at + 5 * n) * byY;
                g += Vector.LoadUnsafe(ref xs, at + 6 * n) * byX + Vector.LoadUnsafe(ref ys, at + 6 * n) * byY;
                h += Vector.LoadUnsafe(ref xs, at + 7 * n) * byX + Vector.LoadUnsafe(ref ys, at + 7 * n) * byY;
            }

            a.CopyTo(product[column..]);
            b.CopyTo(product[(column + step)..]);
            c.CopyTo(product[(column + 2 * step)..]);
            d.CopyTo(product[(column + 3 * step)..]);
            e.CopyTo(product[(column + 4 * step)..]);
            f.CopyTo(product[(column + 5 * step)..]);
            g.CopyTo(product[(column + 6 * step)..]);
            h.CopyTo(product[(column + 7 * step)..]);
        }
    }

    /// <summary>The product and the page's own strength under the stamp at a few offsets, two vectors of them at a time.</summary>
    private void Both(
        ReadOnlySpan<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> all, int first, ReadOnlySpan<(int Row, int Column, float X, float Y)> pixels,
        ReadOnlySpan<int> on, int width, Span<float> product, Span<float> energy)
    {
        CheckRange(first, width, product.Length, Math.Min(all.Length, Math.Min(x.Length, y.Length)));
        ref var xs = ref MemoryMarshal.GetReference(x);
        ref var ys = ref MemoryMarshal.GetReference(y);
        ref var alls = ref MemoryMarshal.GetReference(all);
        var step = Vector<float>.Count;
        var n = (nuint)step;
        var column = 0;
        for (; column + 2 * step <= product.Length; column += 2 * step)
        {
            var (a, b, c, d) = (Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero);
            for (var i = 0; i < pixels.Length; i++)
            {
                var at = (nuint)(first + column + on[i]);
                var (byX, byY) = (new Vector<float>(pixels[i].X), new Vector<float>(pixels[i].Y));
                a += Vector.LoadUnsafe(ref xs, at) * byX + Vector.LoadUnsafe(ref ys, at) * byY;
                b += Vector.LoadUnsafe(ref xs, at + n) * byX + Vector.LoadUnsafe(ref ys, at + n) * byY;
                c += Vector.LoadUnsafe(ref alls, at);
                d += Vector.LoadUnsafe(ref alls, at + n);
            }

            a.CopyTo(product[column..]);
            b.CopyTo(product[(column + step)..]);
            c.CopyTo(energy[column..]);
            d.CopyTo(energy[(column + step)..]);
        }

        if (column < product.Length)
        {
            var (a, c) = (Vector<float>.Zero, Vector<float>.Zero);
            for (var i = 0; i < pixels.Length; i++)
            {
                var at = (nuint)(first + column + on[i]);
                a += Vector.LoadUnsafe(ref xs, at) * pixels[i].X + Vector.LoadUnsafe(ref ys, at) * pixels[i].Y;
                c += Vector.LoadUnsafe(ref alls, at);
            }

            a.CopyTo(product[column..]);
            c.CopyTo(energy[column..]);
        }
    }

    /// <summary>The page's own strength under the stamp from the running sum of each row.</summary>
    private void Stretches(ReadOnlySpan<float> sums, int first, ReadOnlySpan<(int Row, int From, int To)> runs, int width, Span<float> energy)
    {
        CheckRange(first, width, energy.Length + 1, sums.Length);
        ref var all = ref MemoryMarshal.GetReference(sums);
        for (var column = 0; column < energy.Length; column += Vector<float>.Count)
        {
            var sum = Vector<float>.Zero;
            foreach (var (row, from, to) in runs)
            {
                var at = first + column + row * width;
                sum += Vector.LoadUnsafe(ref all, (nuint)(at + to)) - Vector.LoadUnsafe(ref all, (nuint)(at + from));
            }

            sum.CopyTo(energy[column..]);
        }
    }

    /// <summary>The sums above read without a check of their own.</summary>
    private void CheckRange(int first, int width, int offsets, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(first + (Height - 1) * width + Width - 1 + offsets, length);
    }

    /// <summary>The best offsets in a range, best first, with none within <paramref name="apartX"/> and <paramref name="apartY"/> of a better one.</summary>
    public List<WatermarkMatch> Best(WatermarkEdges page, int x0, int x1, int y0, int y1, int count, float floor, int apartX, int apartY)
    {
        var (columns, rows) = (x1 - x0 + 1, y1 - y0 + 1);
        var room = page.Waves?.Room ?? ArrayPool<float>.Shared;
        var scores = room.Rent(columns * rows);
        Score(page, x0, x1, y0, y1, scores.AsSpan(0, columns * rows));
        var found = new List<WatermarkMatch>();
        var most = new float[rows];
        for (var y = 0; y < rows; y++)
        {
            most[y] = Most(scores.AsSpan(y * columns, columns));
        }

        while (found.Count < count)
        {
            var score = Most(most);
            if (score < floor)
            {
                break;
            }

            var row = most.AsSpan().IndexOf(score);
            var column = scores.AsSpan(row * columns, columns).IndexOf(score);
            found.Add(new WatermarkMatch(score, Share(page, x0 + column, y0 + row), x0 + column, y0 + row));
            for (var y = Math.Max(0, row - apartY); y <= Math.Min(rows - 1, row + apartY); y++)
            {
                var from = Math.Max(0, column - apartX);
                scores.AsSpan(y * columns + from, Math.Min(columns - 1, column + apartX) - from + 1).Clear();
                most[y] = Most(scores.AsSpan(y * columns, columns));
            }
        }

        room.Return(scores);
        return found;
    }

    private static float Most(ReadOnlySpan<float> values)
    {
        var most = float.MinValue;
        var i = 0;
        if (values.Length >= Vector<float>.Count)
        {
            var all = new Vector<float>(values);
            for (i = Vector<float>.Count; i + Vector<float>.Count <= values.Length; i += Vector<float>.Count)
            {
                all = Vector.Max(all, new Vector<float>(values[i..]));
            }

            for (var lane = 0; lane < Vector<float>.Count; lane++)
            {
                most = Math.Max(most, all[lane]);
            }
        }

        for (; i < values.Length; i++)
        {
            most = Math.Max(most, values[i]);
        }

        return most;
    }
}
