using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Maki.Core.Images.Watermarks;

/// <summary>A stamp found on a page: the top-left corner of its mark box in page pixels, and how well it matched.</summary>
public readonly record struct WatermarkHit(int X, int Y, float Score);

/// <summary>
/// Finds a known stamp on a page. It is only looked for in a narrow column at the position it was
/// learned at, on the gradient of the luma (clipped, so ink lines cannot drown a faint stamp), matched
/// against how the stamp's edges look over white and over black, first at half resolution and then at
/// full. With a fitted model each candidate must also pass a physics check: removing it has to take
/// the stamp's own edges out of the page (round 1 of the research: 100% precise, no hit on 346 clean
/// pages).
/// </summary>
public sealed class WatermarkFinder
{
    private const int Pad = 2;
    private const float MinStd = 2.5f;

    /// <summary>Rows searched past the top and bottom of the page.</summary>
    private const int Edge = 4;

    /// <summary>Columns the physics check reads either side of the mark box.</summary>
    private const int PhysicsMargin = 4;

    private readonly int _markX;
    private readonly int _tw;
    private readonly int _th;
    private readonly float _cap;
    private readonly float[][] _full;
    private readonly float[] _fullNorm;
    private readonly float[][] _half;
    private readonly float[] _halfNorm;
    private readonly int _hw;
    private readonly int _hh;
    private readonly WatermarkTemplate? _model;

    /// <summary>Columns either side of the learned position searched.</summary>
    public int Tolerance { get; init; } = 3;

    /// <summary>Gradient match a candidate needs.</summary>
    public float MinScore { get; init; } = 0.42f;

    public float MinCorrelation { get; init; } = 0.42f;

    public float MinDrop { get; init; } = 0.28f;

    /// <summary>
    /// A correlation that passes without the energy drop. Over busy art the inverse amplifies the art's
    /// own edges as much as it removes the stamp's at opacity 0.45, so the drop says little there; the
    /// correlation alone kept a wide margin (0.51 on the weakest real mark, 0.17 on the strongest of
    /// 481 clean pages, measured on MANGAREST).
    /// </summary>
    public float StrongCorrelation { get; init; } = 0.45f;

    /// <summary>The page width the stamp was learned on; other widths are not searched.</summary>
    public int PageWidth { get; }

    /// <summary>Width and height of the mark box the hits name.</summary>
    public (int Width, int Height) MarkSize { get; }

    /// <summary>A finder for a fitted template; candidates must pass the physics check.</summary>
    public WatermarkFinder(WatermarkTemplate t)
        : this(PredictLuma(t, WatermarkMath.WhiteLuma), PredictLuma(t, WatermarkMath.BlackLuma), t.Mark.Width, t.Mark.Height,
            t.PageWidth, t.Left + t.Mark.X, t)
    {
    }

    /// <summary>
    /// A finder from the stamp's look alone (luma of its mark box over one or two backgrounds), as the
    /// learner has it before any fit. No physics check.
    /// </summary>
    public WatermarkFinder(float[] lumaA, float[]? lumaB, int markWidth, int markHeight, int pageWidth, int markX, WatermarkTemplate? model = null)
    {
        PageWidth = pageWidth;
        MarkSize = (markWidth, markHeight);
        _markX = markX;
        _model = model;
        _tw = markWidth + 2 * Pad;
        _th = markHeight + 2 * Pad;
        var looks = lumaB is null ? new[] { lumaA } : [lumaA, lumaB];
        var grads = looks.Select(l => Gradient(PadPlane(l, markWidth, markHeight, Pad), _tw, _th)).ToArray();
        _cap = grads.Max(g => Percentile(g, 0.995f)) * 1.4f + 10f;
        _full = new float[grads.Length][];
        _fullNorm = new float[grads.Length];
        _half = new float[grads.Length][];
        _halfNorm = new float[grads.Length];
        _hw = _tw / 2;
        _hh = _th / 2;
        for (var i = 0; i < grads.Length; i++)
        {
            for (var p = 0; p < grads[i].Length; p++)
            {
                grads[i][p] = MathF.Min(grads[i][p], _cap);
            }

            (_full[i], _fullNorm[i]) = ZeroMean(grads[i]);
            (_half[i], _halfNorm[i]) = ZeroMean(Halve(grads[i], _tw, _th));
        }
    }

    /// <summary>The luma a fitted stamp shows over a flat background of luma <paramref name="background"/>, on its mark box.</summary>
    internal static float[] PredictLuma(WatermarkTemplate t, float background)
    {
        var (mx, my, mw, mh) = t.Mark;
        var o = new float[mw * mh];
        for (var y = 0; y < mh; y++)
        {
            for (var x = 0; x < mw; x++)
            {
                var p = (my + y) * t.Width + mx + x;
                o[y * mw + x] = (1 - t.AY[p]) * background + t.DY[p];
            }
        }

        return o;
    }

    /// <summary>The columns <see cref="Find"/> reads on a page of <see cref="PageWidth"/>, from <c>Left</c> up to
    /// but not including <c>Right</c>: the search strip, the column either side its gradient needs, and
    /// the physics check's margin around any position the strip can name.
    /// </summary>
    public (int Left, int Right) ColumnsRead => ColumnsFor(PageWidth, _markX, MarkSize.Width, Tolerance);

    internal static (int Left, int Right) ColumnsFor(int pageWidth, int markX, int markWidth, int tolerance) =>
        (Math.Max(0, markX - tolerance - PhysicsMargin), Math.Min(pageWidth, markX + tolerance + markWidth + PhysicsMargin));

    /// <summary>Stamps on an interleaved 8-bit RGB page, best first, none overlapping.</summary>
    public List<WatermarkHit> Find(byte[] rgb, int width, int height) => Find(rgb.AsSpan(), width, height, 0, width);

    /// <inheritdoc cref="Find(byte[], int, int)"/>
    public List<WatermarkHit> Find(ReadOnlySpan<byte> rgb, int width, int height) => Find(rgb, width, height, 0, width);

    /// <summary>
    /// <see cref="Find(byte[], int, int)"/> on part of a page <paramref name="width"/> wide:
    /// <paramref name="rgb"/> holds only columns <paramref name="cropX"/> to <paramref name="cropX"/> +
    /// <paramref name="cropWidth"/>, which must cover <see cref="ColumnsRead"/>. Hits are in page pixels
    /// and are the same as on the whole page.
    /// </summary>
    public List<WatermarkHit> Find(byte[] rgb, int width, int height, int cropX, int cropWidth) =>
        Find(rgb.AsSpan(), width, height, cropX, cropWidth);

    /// <inheritdoc cref="Find(byte[], int, int, int, int)"/>
    public unsafe List<WatermarkHit> Find(ReadOnlySpan<byte> rgb, int width, int height, int cropX, int cropWidth)
    {
        var hits = new List<WatermarkHit>();
        if (width != PageWidth || height < _th)
        {
            return hits;
        }

        var (left, right) = ColumnsRead;
        if (cropX > left || cropX + cropWidth < right)
        {
            throw new ArgumentException($"Columns {cropX} to {cropX + cropWidth} do not cover {left} to {right}", nameof(cropX));
        }

        if (cropWidth <= 0 || (long)height * cropWidth * 3 > rgb.Length)
        {
            throw new ArgumentException($"RGB buffer length {rgb.Length} is smaller than {height}x{cropWidth}x3.", nameof(rgb));
        }

        // The search strip may run off the page at a side: those columns stay flat, as the rows past the
        // top and bottom do, so a stamp flush with a side edge is matched at its own column.
        var x0 = checked(_markX - Pad - Tolerance);
        var sw = checked(_tw + 2 * Tolerance);
        var lo = Math.Max(0, x0);
        var hi = Math.Min(width, checked(x0 + sw));
        if (hi - lo < MarkSize.Width / 2 + Pad)
        {
            return hits;
        }

        var lw = hi - lo;
        // A few flat rows past each edge, so a stamp touching the top or bottom is matched at its own row.
        var gh0 = checked(height + 2 * Edge);
        var gCount = checked((nuint)(long)sw * (nuint)(long)gh0);
        var g = (float*)NativeMemory.AllocZeroed(gCount, sizeof(float));
        try
        {
            FillGradient(rgb, width, height, cropX, cropWidth, lo, lw, lo - x0, sw, g);
            var coarse = CoarseSearch(g, sw, gh0);

            var tried = new List<int>();
            foreach (var c in coarse.OrderByDescending(c => c.S))
            {
                if (tried.Any(y => Math.Abs(y - c.Y) <= 2)
                    || hits.Any(h => Math.Abs(h.Y + Edge - Pad - 2 * c.Y) < _th * 3 / 4))
                {
                    continue;
                }

                tried.Add(c.Y);

                var best = RefineSearch(g, sw, gh0, c.Y);
                if (best.S < MinScore)
                {
                    continue;
                }

                var mx = x0 + best.X + Pad;
                var my = best.Y - Edge + Pad;
                if (my < -Pad || my + MarkSize.Height > height + Pad || mx < -Pad || mx + MarkSize.Width > width + Pad
                    || hits.Any(h => Math.Abs(h.Y - my) < _th * 3 / 4))
                {
                    continue;
                }

                if (_model is not null && !Verify(rgb, width, height, mx, my, cropX, cropWidth))
                {
                    continue;
                }

                hits.Add(new WatermarkHit(mx, my, best.S));
            }
        }
        finally
        {
            NativeMemory.Free(g);
        }

        return hits;
    }

    /// <summary>
    /// The half-resolution pass: for each row of the halved gradient, the column where the half template
    /// matches best, kept when it scores at least 0.6 of <see cref="MinScore"/>. Rows are in half pixels.
    /// </summary>
    private unsafe List<(int Y, int X, float S)> CoarseSearch(float* g, int sw, int gh0)
    {
        var hsw = sw / 2;
        var hgh = gh0 / 2;
        var coarse = new List<(int Y, int X, float S)>();
        var gh = (float*)NativeMemory.Alloc(checked((nuint)(long)hsw * (nuint)(long)hgh), sizeof(float));
        try
        {
            HalveGradient(g, sw, gh, hsw, hgh);

            // 1D sliding column sums for s1 and s2 (<2 KB) avoid recomputing patch variance in ScoreDot.
            double[]? col1Heap = hsw > 512 ? new double[hsw] : null;
            double[]? col2Heap = hsw > 512 ? new double[hsw] : null;
            Span<double> col1 = col1Heap is not null ? col1Heap : stackalloc double[hsw];
            Span<double> col2 = col2Heap is not null ? col2Heap : stackalloc double[hsw];

            for (var y = 0; y + _hh <= hgh; y++)
            {
                if ((y & 1023) == 0)
                {
                    col1.Clear();
                    col2.Clear();
                    for (var r = 0; r < _hh; r++)
                    {
                        var row = gh + (nint)(y + r) * hsw;
                        for (var c = 0; c < hsw; c++)
                        {
                            var gv = row[c];
                            col1[c] += gv;
                            col2[c] += gv * gv;
                        }
                    }
                }
                else
                {
                    var outRow = gh + (nint)(y - 1) * hsw;
                    var inRow = gh + (nint)(y + _hh - 1) * hsw;
                    for (var c = 0; c < hsw; c++)
                    {
                        var vo = outRow[c];
                        var vi = inRow[c];
                        col1[c] += (double)vi - vo;
                        col2[c] += (double)(vi * vi) - (vo * vo);
                    }
                }

                double s1 = 0, s2 = 0;
                for (var c = 0; c < _hw; c++)
                {
                    s1 += col1[c];
                    s2 += col2[c];
                }

                var best = (X: 0, S: float.MinValue);
                for (var x = 0; x + _hw <= hsw; x++)
                {
                    if (x > 0)
                    {
                        s1 += col1[x + _hw - 1] - col1[x - 1];
                        s2 += col2[x + _hw - 1] - col2[x - 1];
                    }

                    var s = ScoreDot(gh, hsw, _half, _halfNorm, _hw, _hh, x, y, s1, s2);
                    if (s > best.S)
                    {
                        best = (x, s);
                    }
                }

                if (best.S >= MinScore * 0.6f)
                {
                    coarse.Add((y, best.X, best.S));
                }
            }
        }
        finally
        {
            NativeMemory.Free(gh);
        }

        return coarse;
    }

    /// <summary>Averages each 2x2 block of the gradient strip <paramref name="g"/> into <paramref name="gh"/>.</summary>
    private static unsafe void HalveGradient(float* g, int sw, float* gh, int hsw, int hgh)
    {
        var vQuarter = Vector256.Create(0.25f);
        var useAvx2Halve = Avx2.IsSupported;
        for (var y = 0; y < hgh; y++)
        {
            var row0 = g + (nint)(2 * y) * sw;
            var row1 = row0 + sw;
            var dst = gh + (nint)y * hsw;
            var x = 0;
            if (useAvx2Halve)
            {
                var vecEnd = hsw - Vector256<float>.Count;
                for (; x <= vecEnd; x += Vector256<float>.Count)
                {
                    var p = 2 * x;
                    var s0 = Avx.Add(Avx.LoadVector256(row0 + p), Avx.LoadVector256(row1 + p));
                    var s1 = Avx.Add(Avx.LoadVector256(row0 + p + 8), Avx.LoadVector256(row1 + p + 8));
                    var hadd = Avx.HorizontalAdd(s0, s1);
                    var ordered = Avx2.Permute4x64(hadd.AsInt64(), 0xD8).AsSingle();
                    Avx.Store(dst + x, Avx.Multiply(ordered, vQuarter));
                }
            }

            for (; x < hsw; x++)
            {
                var p = 2 * x;
                dst[x] = 0.25f * (row0[p] + row0[p + 1] + row1[p] + row1[p + 1]);
            }
        }
    }

    /// <summary>The best full-resolution match within 3 rows of twice <paramref name="coarseY"/>; the first found wins a tie.</summary>
    private unsafe (int X, int Y, float S) RefineSearch(float* g, int sw, int gh0, int coarseY)
    {
        var best = (X: 0, Y: 0, S: float.MinValue);
        for (var y = Math.Max(0, 2 * coarseY - 3); y <= Math.Min(gh0 - _th, 2 * coarseY + 3); y++)
        {
            for (var x = 0; x + _tw <= sw; x++)
            {
                var s = Score(g, sw, _full, _fullNorm, _tw, _th, x, y);
                if (s > best.S)
                {
                    best = (x, y, s);
                }
            }
        }

        return best;
    }

    /// <summary>
    /// Streams 3 luma rows at a time to compute the clipped Sobel gradient directly into <paramref name="g"/>,
    /// avoiding full-strip intermediate luma and Sobel float planes.
    /// </summary>
    private unsafe void FillGradient(
        ReadOnlySpan<byte> rgb, int width, int height, int cropX, int cropWidth,
        int lo, int lw, int dstXOffset, int sw, float* g)
    {
        var lumaW = lw + 2;
        var r0 = new float[lumaW];
        var r1 = new float[lumaW];
        var r2 = new float[lumaW];
        var cap = _cap;

        fixed (byte* pRgb = &MemoryMarshal.GetReference(rgb))
        fixed (float* pR0 = r0)
        fixed (float* pR1 = r1)
        fixed (float* pR2 = r2)
        {
            float* cur0 = pR0, cur1 = pR1, cur2 = pR2;
            FillLumaRow(pRgb, width, cropX, cropWidth, 0, lo - 1, lumaW, cur0);
            FillLumaRow(pRgb, width, cropX, cropWidth, 1, lo - 1, lumaW, cur1);

            WriteGradRow(cur1, cur0, cur1, lw, cap, g + (nint)Edge * sw + dstXOffset);
            for (var y = 1; y < height - 1; y++)
            {
                FillLumaRow(pRgb, width, cropX, cropWidth, y + 1, lo - 1, lumaW, cur2);
                WriteGradRow(cur0, cur1, cur2, lw, cap, g + (nint)(Edge + y) * sw + dstXOffset);
                var tmp = cur0;
                cur0 = cur1;
                cur1 = cur2;
                cur2 = tmp;
            }

            WriteGradRow(cur0, cur1, cur0, lw, cap, g + (nint)(Edge + height - 1) * sw + dstXOffset);
        }

        static void FillLumaRow(byte* src, int pageWidth, int cx, int cw, int y, int startX, int count, float* dst)
        {
            var rowBase = (nint)y * cw - cx;
            var x = 0;
            while (x < count && startX + x < 0)
            {
                var px = WatermarkMath.Mirror(startX + x, pageWidth);
                var p = src + (rowBase + px) * 3;
                dst[x++] = WatermarkMath.Luma(p[0], p[1], p[2]);
            }

            var intEnd = Math.Min(count, pageWidth - startX);
            if (x < intEnd)
            {
                var p = src + (rowBase + startX + x) * 3;
                for (; x < intEnd; x++, p += 3)
                {
                    dst[x] = WatermarkMath.Luma(p[0], p[1], p[2]);
                }
            }

            for (; x < count; x++)
            {
                var px = WatermarkMath.Mirror(startX + x, pageWidth);
                var p = src + (rowBase + px) * 3;
                dst[x] = WatermarkMath.Luma(p[0], p[1], p[2]);
            }
        }

        static void WriteGradRow(float* ym, float* y0, float* yp, int count, float clip, float* dst)
        {
            var x = 1;
            if (Avx.IsSupported)
            {
                var vTwo = Vector256.Create(2f);
                var vClip = Vector256.Create(clip);
                var vecEnd = count + 1 - Vector256<float>.Count;
                for (; x <= vecEnd; x += Vector256<float>.Count)
                {
                    var ymM = Avx.LoadVector256(ym + x - 1);
                    var ym0 = Avx.LoadVector256(ym + x);
                    var ymP = Avx.LoadVector256(ym + x + 1);
                    var y0M = Avx.LoadVector256(y0 + x - 1);
                    var y0P = Avx.LoadVector256(y0 + x + 1);
                    var ypM = Avx.LoadVector256(yp + x - 1);
                    var yp0 = Avx.LoadVector256(yp + x);
                    var ypP = Avx.LoadVector256(yp + x + 1);

                    var gx = Avx.Add(
                        Avx.Add(Avx.Subtract(ymP, ymM), Avx.Multiply(vTwo, Avx.Subtract(y0P, y0M))),
                        Avx.Subtract(ypP, ypM));
                    var gy = Avx.Add(
                        Avx.Add(Avx.Subtract(ypM, ymM), Avx.Multiply(vTwo, Avx.Subtract(yp0, ym0))),
                        Avx.Subtract(ypP, ymP));
                    var mag = Avx.Sqrt(Avx.Add(Avx.Multiply(gx, gx), Avx.Multiply(gy, gy)));
                    Avx.Store(dst + x - 1, Avx.Min(mag, vClip));
                }
            }

            for (; x <= count; x++)
            {
                var gx = ym[x + 1] - ym[x - 1] + 2 * (y0[x + 1] - y0[x - 1]) + yp[x + 1] - yp[x - 1];
                var gy = yp[x - 1] - ym[x - 1] + 2 * (yp[x] - ym[x]) + yp[x + 1] - ym[x + 1];
                dst[x - 1] = MathF.Min(MathF.Sqrt(gx * gx + gy * gy), clip);
            }
        }
    }

    /// <summary>
    /// The physics check: the page's gradient inside the mark box must correlate with the gradient the
    /// stamp would add over the local background, and undoing the stamp at the best gain must remove most
    /// of that energy.
    /// </summary>
    private bool Verify(ReadOnlySpan<byte> rgb, int width, int height, int mx, int my, int cropX, int cropWidth)
    {
        var m = Physics(rgb, width, height, mx, my, cropX, cropWidth);
        return m is null
            || (m.Value.Correlation >= MinCorrelation && (m.Value.Drop >= MinDrop || m.Value.Correlation >= StrongCorrelation));
    }

    /// <summary>
    /// The physics check's two numbers for the mark box at (<paramref name="mx"/>, <paramref name="my"/>):
    /// how well the page's edges correlate with the edges the stamp adds, and the share of that energy
    /// undoing the stamp removes, over the part of the box on the page. Null without a fitted model or when too little of the box is on the page.
    /// </summary>
    public (double Correlation, double Drop)? Physics(byte[] rgb, int width, int height, int mx, int my) =>
        Physics(rgb.AsSpan(), width, height, mx, my, 0, width);

    private (double Correlation, double Drop)? Physics(ReadOnlySpan<byte> rgb, int width, int height, int mx, int my, int cropX, int cropWidth)
    {
        if (_model is null)
        {
            return null;
        }

        var t = _model;
        var (tmx, tmy, mw, mh) = t.Mark;
        const int m = PhysicsMargin;
        int bx = Math.Max(0, mx - m), by = Math.Max(0, my - m);
        int bw = Math.Min(width, mx + mw + m) - bx, bh = Math.Min(height, my + mh + m) - by;
        if (bw < 16 || bh < 16)
        {
            return null;
        }

        var y = Luma(rgb, width, height, bx, bw, by, bh, cropX, cropWidth);
        var bg = WatermarkMath.Gaussian(y, bw, bh, 5f);
        var ay = new float[bw * bh];
        var dy = new float[bw * bh];
        for (var r = 0; r < bh; r++)
        {
            for (var c = 0; c < bw; c++)
            {
                int tr = tmy + by + r - my, tc = tmx + bx + c - mx;
                if (tr >= 0 && tr < t.Height && tc >= 0 && tc < t.Width)
                {
                    ay[r * bw + c] = t.AY[tr * t.Width + tc];
                    dy[r * bw + c] = t.DY[tr * t.Width + tc];
                }
            }
        }

        var gp = new float[bw * bh];
        for (var p = 0; p < gp.Length; p++)
        {
            gp[p] = dy[p] - ay[p] * bg[p];
        }

        var (ix, iy) = Sobel(y, bw, bh);
        var (px, py) = Sobel(gp, bw, bh);
        double ep = 0, pmax = 0;
        for (var r = 1; r < bh - 1; r++)
        {
            for (var c = 1; c < bw - 1; c++)
            {
                var p = r * bw + c;
                ep += px[p] * px[p] + py[p] * py[p];
                pmax = Math.Max(pmax, Math.Max(Math.Abs(px[p]), Math.Abs(py[p])));
            }
        }

        if (ep < 1e-3)
        {
            return (0, -1);
        }

        var cap = (float)(pmax * 2.2 + 10);
        double dot = 0, eic = 0;
        for (var r = 1; r < bh - 1; r++)
        {
            for (var c = 1; c < bw - 1; c++)
            {
                var p = r * bw + c;
                float a = Math.Clamp(ix[p], -cap, cap), b = Math.Clamp(iy[p], -cap, cap);
                dot += a * px[p] + b * py[p];
                eic += a * a + b * b;
            }
        }

        var corr = dot / Math.Sqrt((eic + 1e4) * ep);
        var k = (float)Math.Clamp(dot / ep, 0.35, 1.35);
        var inv = new float[bw * bh];
        for (var p = 0; p < inv.Length; p++)
        {
            var a = Math.Clamp(k * ay[p], 0, 0.92f);
            inv[p] = Math.Clamp((y[p] - k * dy[p]) / MathF.Max(1 - a, 0.08f), 0, 255);
        }

        var (bxg, byg) = Sobel(inv, bw, bh);
        double ebc = 0;
        for (var r = 1; r < bh - 1; r++)
        {
            for (var c = 1; c < bw - 1; c++)
            {
                var p = r * bw + c;
                float a = Math.Clamp(bxg[p], -cap, cap), b = Math.Clamp(byg[p], -cap, cap);
                ebc += a * a + b * b;
            }
        }

        var drop = (eic - ebc) / (k * k * ep + 1e-6);
        return (corr, drop);
    }

    private static unsafe float ScoreDot(
        float* g, int gw, float[][] tpls, float[] norms, int tw, int th, int x, int y, double s1, double s2)
    {
        var n = tw * th;
        var den = MathF.Sqrt(MathF.Max(0, (float)(s2 - s1 * s1 / n)) + MinStd * MinStd * n);
        var useAvx = Avx.IsSupported;

        // Per-row Vector256<float> accumulation (no FMA) summed into double each row: 8-wide throughput
        // with deterministic results across FMA and non-FMA CPUs and <1e-6 score difference vs scalar.
        if (tpls.Length == 2)
        {
            double num0 = 0, num1 = 0;
            fixed (float* p0 = tpls[0], p1 = tpls[1])
            {
                if (useAvx)
                {
                    var vecEnd = tw - Vector256<float>.Count;
                    for (var r = 0; r < th; r++)
                    {
                        var gr = g + (nint)(y + r) * gw + x;
                        var tr = r * tw;
                        var tr0 = p0 + tr;
                        var tr1 = p1 + tr;
                        var v0 = Vector256<float>.Zero;
                        var v1 = Vector256<float>.Zero;
                        var c = 0;
                        for (; c <= vecEnd; c += Vector256<float>.Count)
                        {
                            var gv = Avx.LoadVector256(gr + c);
                            v0 = Avx.Add(v0, Avx.Multiply(Avx.LoadVector256(tr0 + c), gv));
                            v1 = Avx.Add(v1, Avx.Multiply(Avx.LoadVector256(tr1 + c), gv));
                        }

                        num0 += Vector256.Sum(v0);
                        num1 += Vector256.Sum(v1);
                        for (; c < tw; c++)
                        {
                            var gv = gr[c];
                            num0 += tr0[c] * gv;
                            num1 += tr1[c] * gv;
                        }
                    }
                }
                else
                {
                    for (var r = 0; r < th; r++)
                    {
                        var gr = g + (nint)(y + r) * gw + x;
                        var tr = r * tw;
                        var tr0 = p0 + tr;
                        var tr1 = p1 + tr;
                        for (var c = 0; c < tw; c++)
                        {
                            var gv = gr[c];
                            num0 += tr0[c] * gv;
                            num1 += tr1[c] * gv;
                        }
                    }
                }
            }

            var a = (float)(num0 / (den * norms[0]));
            var b = (float)(num1 / (den * norms[1]));
            return a > b ? a : b;
        }

        double num = 0;
        fixed (float* p0 = tpls[0])
        {
            if (useAvx)
            {
                var vecEnd = tw - Vector256<float>.Count;
                for (var r = 0; r < th; r++)
                {
                    var gr = g + (nint)(y + r) * gw + x;
                    var tr0 = p0 + r * tw;
                    var v0 = Vector256<float>.Zero;
                    var c = 0;
                    for (; c <= vecEnd; c += Vector256<float>.Count)
                    {
                        v0 = Avx.Add(v0, Avx.Multiply(Avx.LoadVector256(tr0 + c), Avx.LoadVector256(gr + c)));
                    }

                    num += Vector256.Sum(v0);
                    for (; c < tw; c++)
                    {
                        num += tr0[c] * gr[c];
                    }
                }
            }
            else
            {
                for (var r = 0; r < th; r++)
                {
                    var gr = g + (nint)(y + r) * gw + x;
                    var tr0 = p0 + r * tw;
                    for (var c = 0; c < tw; c++)
                    {
                        num += tr0[c] * gr[c];
                    }
                }
            }
        }

        return (float)(num / (den * norms[0]));
    }

    private static unsafe float Score(float* g, int gw, float[][] tpls, float[] norms, int tw, int th, int x, int y)
    {
        double s1 = 0, s2 = 0;
        var useAvx = Avx.IsSupported;

        for (var r = 0; r < th; r++)
        {
            var gr = g + (nint)(y + r) * gw + x;
            var c = 0;
            if (useAvx)
            {
                var vs1 = Vector256<double>.Zero;
                var vs2 = Vector256<double>.Zero;
                var vecEnd = tw - Vector128<float>.Count;
                for (; c <= vecEnd; c += Vector128<float>.Count)
                {
                    var gf = Sse.LoadVector128(gr + c);
                    vs1 = Avx.Add(vs1, Avx.ConvertToVector256Double(gf));
                    vs2 = Avx.Add(vs2, Avx.ConvertToVector256Double(Sse.Multiply(gf, gf)));
                }

                s1 += Vector256.Sum(vs1);
                s2 += Vector256.Sum(vs2);
            }

            for (; c < tw; c++)
            {
                var gv = gr[c];
                s1 += gv;
                s2 += gv * gv;
            }
        }

        return ScoreDot(g, gw, tpls, norms, tw, th, x, y, s1, s2);
    }

    /// <summary>
    /// Luma of a block of a page <paramref name="width"/> wide, columns mirrored at the page's sides. The
    /// pixels hold columns <paramref name="cropX"/> on, <paramref name="cropWidth"/> of them (-1: the whole width).
    /// </summary>
    internal static float[] Luma(ReadOnlySpan<byte> rgb, int width, int height, int x0, int w, int y0 = 0, int h = -1, int cropX = 0, int cropWidth = -1)
    {
        if (h < 0)
        {
            h = height;
        }

        if (cropWidth < 0)
        {
            cropWidth = width;
        }

        var o = new float[w * h];
        for (var y = 0; y < h; y++)
        {
            var row = (y0 + y) * cropWidth - cropX;
            for (var x = 0; x < w; x++)
            {
                var px = WatermarkMath.Mirror(x0 + x, width);
                var i = (row + px) * 3;
                o[y * w + x] = WatermarkMath.Luma(rgb[i], rgb[i + 1], rgb[i + 2]);
            }
        }

        return o;
    }

    internal static (float[] X, float[] Y) Sobel(float[] a, int w, int h)
    {
        var gx = new float[w * h];
        var gy = new float[w * h];
        for (var y = 0; y < h; y++)
        {
            int ym = WatermarkMath.Mirror(y - 1, h) * w, y0 = y * w, yp = WatermarkMath.Mirror(y + 1, h) * w;
            for (var x = 0; x < w; x++)
            {
                int xm = WatermarkMath.Mirror(x - 1, w), xp = WatermarkMath.Mirror(x + 1, w);
                gx[y0 + x] = a[ym + xp] - a[ym + xm] + 2 * (a[y0 + xp] - a[y0 + xm]) + a[yp + xp] - a[yp + xm];
                gy[y0 + x] = a[yp + xm] - a[ym + xm] + 2 * (a[yp + x] - a[ym + x]) + a[yp + xp] - a[ym + xp];
            }
        }

        return (gx, gy);
    }

    internal static float[] Gradient(float[] a, int w, int h)
    {
        var (gx, gy) = Sobel(a, w, h);
        var o = new float[w * h];
        for (var p = 0; p < o.Length; p++)
        {
            o[p] = MathF.Sqrt(gx[p] * gx[p] + gy[p] * gy[p]);
        }

        return o;
    }

    private static float[] PadPlane(float[] a, int w, int h, int pad)
    {
        int pw = w + 2 * pad, ph = h + 2 * pad;
        var o = new float[pw * ph];
        for (var y = 0; y < ph; y++)
        {
            var sy = Math.Clamp(y - pad, 0, h - 1);
            for (var x = 0; x < pw; x++)
            {
                o[y * pw + x] = a[sy * w + Math.Clamp(x - pad, 0, w - 1)];
            }
        }

        return o;
    }

    private static float[] Halve(float[] a, int w, int h)
    {
        int hw = w / 2, hh = h / 2;
        var o = new float[hw * hh];
        for (var y = 0; y < hh; y++)
        {
            for (var x = 0; x < hw; x++)
            {
                var p = 2 * y * w + 2 * x;
                o[y * hw + x] = 0.25f * (a[p] + a[p + 1] + a[p + w] + a[p + w + 1]);
            }
        }

        return o;
    }

    private static (float[] Zm, float Norm) ZeroMean(float[] a)
    {
        var mean = a.Average();
        var o = new float[a.Length];
        double n = 0;
        for (var p = 0; p < a.Length; p++)
        {
            o[p] = a[p] - mean;
            n += o[p] * o[p];
        }

        return (o, (float)Math.Sqrt(n));
    }

    private static float Percentile(float[] a, float q)
    {
        var s = (float[])a.Clone();
        Array.Sort(s);
        return s[Math.Clamp((int)(q * (s.Length - 1)), 0, s.Length - 1)];
    }
}
