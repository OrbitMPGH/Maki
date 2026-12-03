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

    /// <summary>
    /// The columns <see cref="Find"/> reads on a page of <see cref="PageWidth"/>, from <c>Left</c> up to
    /// but not including <c>Right</c>: the search strip, the column either side its gradient needs, and
    /// the physics check's margin around any position the strip can name.
    /// </summary>
    public (int Left, int Right) ColumnsRead =>
        (Math.Max(0, _markX - Tolerance - PhysicsMargin), Math.Min(PageWidth, _markX + Tolerance + MarkSize.Width + PhysicsMargin));

    /// <summary>Stamps on an interleaved 8-bit RGB page, best first, none overlapping.</summary>
    public List<WatermarkHit> Find(byte[] rgb, int width, int height) => Find(rgb, width, height, 0, width);

    /// <summary>
    /// <see cref="Find(byte[], int, int)"/> on part of a page <paramref name="width"/> wide:
    /// <paramref name="rgb"/> holds only columns <paramref name="cropX"/> to <paramref name="cropX"/> +
    /// <paramref name="cropWidth"/>, which must cover <see cref="ColumnsRead"/>. Hits are in page pixels
    /// and are the same as on the whole page.
    /// </summary>
    public List<WatermarkHit> Find(byte[] rgb, int width, int height, int cropX, int cropWidth)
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

        // The search strip may run off the page at a side: those columns stay flat, as the rows past the
        // top and bottom do, so a stamp flush with a side edge is matched at its own column.
        var x0 = _markX - Pad - Tolerance;
        var sw = _tw + 2 * Tolerance;
        var lo = Math.Max(0, x0);
        var hi = Math.Min(width, x0 + sw);
        if (hi - lo < MarkSize.Width / 2 + Pad)
        {
            return hits;
        }

        var lw = hi - lo;
        var luma = Luma(rgb, width, height, lo - 1, lw + 2, cropX: cropX, cropWidth: cropWidth);
        var onPage = Gradient(luma, lw + 2, height);
        onPage = Crop(onPage, lw + 2, height, 1, lw);
        for (var p = 0; p < onPage.Length; p++)
        {
            onPage[p] = MathF.Min(onPage[p], _cap);
        }

        // A few flat rows past each edge, so a stamp touching the top or bottom is matched at its own row.
        var gh0 = height + 2 * Edge;
        var g = new float[sw * gh0];
        for (var y = 0; y < height; y++)
        {
            Array.Copy(onPage, y * lw, g, (Edge + y) * sw + (lo - x0), lw);
        }

        var hsw = sw / 2;
        var hgh = gh0 / 2;
        var gh = Halve(g, sw, gh0);
        var coarse = new List<(int Y, int X, float S)>();
        var hint = new Integral(gh, hsw, hgh);
        for (var y = 0; y + _hh <= hgh; y++)
        {
            var best = (X: 0, S: float.MinValue);
            for (var x = 0; x + _hw <= hsw; x++)
            {
                var s = Score(gh, hsw, hint, _half, _halfNorm, _hw, _hh, x, y);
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

        var gint = new Integral(g, sw, gh0);
        var tried = new List<int>();
        foreach (var c in coarse.OrderByDescending(c => c.S))
        {
            if (tried.Any(y => Math.Abs(y - c.Y) <= 2)
                || hits.Any(h => Math.Abs(h.Y + Edge - Pad - 2 * c.Y) < _th * 3 / 4))
            {
                continue;
            }

            tried.Add(c.Y);

            var best = (X: 0, Y: 0, S: float.MinValue);
            for (var y = Math.Max(0, 2 * c.Y - 3); y <= Math.Min(gh0 - _th, 2 * c.Y + 3); y++)
            {
                for (var x = 0; x + _tw <= sw; x++)
                {
                    var s = Score(g, sw, gint, _full, _fullNorm, _tw, _th, x, y);
                    if (s > best.S)
                    {
                        best = (x, y, s);
                    }
                }
            }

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

        return hits;
    }

    /// <summary>
    /// The physics check: the page's gradient inside the mark box must correlate with the gradient the
    /// stamp would add over the local background, and undoing the stamp at the best gain must remove most
    /// of that energy.
    /// </summary>
    private bool Verify(byte[] rgb, int width, int height, int mx, int my, int cropX, int cropWidth)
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
        Physics(rgb, width, height, mx, my, 0, width);

    private (double Correlation, double Drop)? Physics(byte[] rgb, int width, int height, int mx, int my, int cropX, int cropWidth)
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

    private static float Score(float[] g, int gw, Integral sums, float[][] tpls, float[] norms, int tw, int th, int x, int y)
    {
        var n = tw * th;
        var (s1, s2) = sums.Sum(x, y, tw, th);
        var den = MathF.Sqrt(MathF.Max(0, (float)(s2 - s1 * s1 / n)) + MinStd * MinStd * n);
        var best = float.MinValue;
        for (var i = 0; i < tpls.Length; i++)
        {
            var t = tpls[i];
            double num = 0;
            for (var r = 0; r < th; r++)
            {
                var gr = (y + r) * gw + x;
                var tr = r * tw;
                for (var c = 0; c < tw; c++)
                {
                    num += t[tr + c] * g[gr + c];
                }
            }

            var s = (float)(num / (den * norms[i]));
            if (s > best)
            {
                best = s;
            }
        }

        return best;
    }

    private sealed class Integral
    {
        private readonly double[] _s1;
        private readonly double[] _s2;
        private readonly int _w;

        public Integral(float[] g, int w, int h)
        {
            _w = w + 1;
            _s1 = new double[(w + 1) * (h + 1)];
            _s2 = new double[(w + 1) * (h + 1)];
            for (var y = 0; y < h; y++)
            {
                double r1 = 0, r2 = 0;
                for (var x = 0; x < w; x++)
                {
                    var v = g[y * w + x];
                    r1 += v;
                    r2 += v * v;
                    _s1[(y + 1) * _w + x + 1] = _s1[y * _w + x + 1] + r1;
                    _s2[(y + 1) * _w + x + 1] = _s2[y * _w + x + 1] + r2;
                }
            }
        }

        public (double S1, double S2) Sum(int x, int y, int w, int h)
        {
            int a = y * _w + x, b = y * _w + x + w, c = (y + h) * _w + x, d = (y + h) * _w + x + w;
            return (_s1[d] - _s1[b] - _s1[c] + _s1[a], _s2[d] - _s2[b] - _s2[c] + _s2[a]);
        }
    }

    /// <summary>
    /// Luma of a block of a page <paramref name="width"/> wide, columns mirrored at the page's sides. The
    /// pixels hold columns <paramref name="cropX"/> on, <paramref name="cropWidth"/> of them (-1: the whole width).
    /// </summary>
    internal static float[] Luma(byte[] rgb, int width, int height, int x0, int w, int y0 = 0, int h = -1, int cropX = 0, int cropWidth = -1)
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

    private static float[] Crop(float[] a, int w, int h, int x0, int cw)
    {
        var o = new float[cw * h];
        for (var y = 0; y < h; y++)
        {
            Array.Copy(a, y * w + x0, o, y * cw, cw);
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
