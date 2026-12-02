namespace Maki.Core.Images.Watermarks;

/// <summary>A decoded page handed to the learner: interleaved 8-bit RGB, and the chapter it came from.</summary>
public sealed record WatermarkPage(int Chapter, byte[] Rgb, int Width, int Height);

/// <summary>
/// A stamp found by repetition before any fit: where its mark box sits, how it looks over white (and
/// over black when it was seen there), and on how many pages.
/// </summary>
public sealed record WatermarkSeed(int PageWidth, int MarkX, int MarkWidth, int MarkHeight, float[] OverWhite, float[]? OverBlack, int Pages, int Chapters);

/// <summary>
/// Learns a translucent stamp from the pages that carry it, with no template to start from.
/// <list type="number">
/// <item><see cref="Discover"/> looks for the same small shape alone on a white (or black) background,
/// at the same column, on many pages and more than once in some chapter. On a flat background a stamp comes out the same pixels every
/// time, which art and lettering do not.</item>
/// <item><see cref="Fit"/> finds that shape again on every page, whatever is under it, keeps the copies
/// whose surroundings are flat or a plain gradient, and fits per pixel how the page under the stamp
/// maps to what the reader sees (Y = (1 - a) B + d) by robust regression. That needs copies over
/// both light and dark backgrounds.</item>
/// </list>
/// </summary>
public static class WatermarkLearner
{
    private const int Margin = 14;

    /// <summary>How far past the box it was seen in on white a stamp may reach (shadows, faint outlines).</summary>
    private const int Reach = 6;
    private const int MaxInstances = 600;

    /// <summary>Share of the pages a stamp must be seen alone on a flat background on.</summary>
    public const double MinFlatShare = 0.06;

    /// <summary>Pages a stamp must be seen alone on a flat background on, at least.</summary>
    public const int MinFlatPages = 4;

    /// <summary>Copies over a flat background the fit needs, spread over light and dark.</summary>
    public const int MinFitInstances = 12;

    private sealed class Blob
    {
        public required int Page;
        public required int PageWidth;
        public required int Chapter;
        public required bool White;
        public required int X0, Y0, X1, Y1;
        public required float[] Crop;
        public required int CropX, CropY, CropW, CropH;
    }

    private sealed class Cluster
    {
        public required Blob Rep;
        public readonly List<Blob> Members = [];
    }

    /// <summary>
    /// Per-pixel work arrays for one discovery (about 7 bytes a pixel of the largest page), grown only
    /// for a bigger page. Whoever supplies the pages may <see cref="Release"/> them between pages, as
    /// before a long wait; the next page allocates them again.
    /// </summary>
    public sealed class Scratch
    {
        internal bool[] Ink = [], Tmp = [], Grown = [];
        internal int[] Labels = [];

        internal void Hold(int n)
        {
            if (Ink.Length >= n)
            {
                return;
            }

            Ink = new bool[n];
            Tmp = new bool[n];
            Grown = new bool[n];
            Labels = new int[n];
        }

        public void Release()
        {
            Ink = Tmp = Grown = [];
            Labels = [];
        }
    }

    /// <summary>Stamps repeated on enough pages of one width, the most common first.</summary>
    public static List<WatermarkSeed> Discover(IEnumerable<WatermarkPage> pages) => Discover(pages, new Scratch());

    /// <inheritdoc cref="Discover(IEnumerable{WatermarkPage})"/>
    public static List<WatermarkSeed> Discover(IEnumerable<WatermarkPage> pages, Scratch scratch)
    {
        var blobs = new List<Blob>();
        var counts = new Dictionary<int, int>();
        var index = 0;
        foreach (var page in pages)
        {
            counts[page.Width] = counts.GetValueOrDefault(page.Width) + 1;
            foreach (var white in new[] { true, false })
            {
                blobs.AddRange(Blobs(page, index, white, scratch));
            }

            index++;
        }

        var seeds = new List<WatermarkSeed>();
        foreach (var (width, total) in counts)
        {
            var need = Math.Max(MinFlatPages, (int)Math.Ceiling(total * MinFlatShare));
            var white = ClusterBlobs(blobs.Where(b => b.White && b.PageWidth == width));
            var black = ClusterBlobs(blobs.Where(b => !b.White && b.PageWidth == width));
            foreach (var c in white.Where(c => PageCount(c) >= need && Repeats(c)).OrderByDescending(PageCount))
            {
                var r = c.Rep;
                if (seeds.Any(s => s.PageWidth == width && Math.Abs(s.MarkX - r.X0) < r.X1 - r.X0))
                {
                    continue;
                }

                var dark = black
                    .Where(k => PageCount(k) >= 2 && Overlaps(k.Rep, r))
                    .OrderByDescending(PageCount)
                    .FirstOrDefault();
                var overWhite = Median(c, r);
                int ww = r.X1 - r.X0 + 1, wh = r.Y1 - r.Y0 + 1;
                var chapters = c.Members.Select(m => m.Chapter).Distinct().Count();
                if (dark is null)
                {
                    seeds.Add(new WatermarkSeed(width, r.X0, ww, wh, overWhite, null, PageCount(c), chapters));
                    continue;
                }

                // Parts of a stamp can show over one background only (a white fill over white), so the box
                // is what either shows; outside its own box each look is its background.
                var (dy, overBlack, kw, kh) = Register(overWhite, r, dark);
                var dx = dark.Rep.X0 - r.X0;
                int ux0 = Math.Min(0, dx), uy0 = Math.Min(0, dy);
                int uw = Math.Max(ww, dx + kw) - ux0, uh = Math.Max(wh, dy + kh) - uy0;
                var white2 = new float[uw * uh];
                var black2 = new float[uw * uh];
                for (var y = 0; y < uh; y++)
                {
                    for (var x = 0; x < uw; x++)
                    {
                        int wx = x + ux0, wy = y + uy0, kx = wx - dx, ky = wy - dy;
                        white2[y * uw + x] = wx >= 0 && wx < ww && wy >= 0 && wy < wh ? overWhite[wy * ww + wx] : WatermarkMath.WhiteLuma;
                        black2[y * uw + x] = kx >= 0 && kx < kw && ky >= 0 && ky < kh ? overBlack[ky * kw + kx] : WatermarkMath.BlackLuma;
                    }
                }

                seeds.Add(new WatermarkSeed(width, r.X0 + ux0, uw, uh, white2, black2, PageCount(c), chapters));
            }
        }

        return seeds.OrderByDescending(s => s.Pages).ToList();
    }

    private static bool Overlaps(Blob a, Blob b)
    {
        var overlap = Math.Min(a.X1, b.X1) - Math.Max(a.X0, b.X0) + 1;
        return overlap >= 0.5 * Math.Min(a.X1 - a.X0 + 1, b.X1 - b.X0 + 1);
    }

    private static int PageCount(Cluster c) => c.Members.Select(m => m.Page).Distinct().Count();

    /// <summary>
    /// Whether the shape shows on two pages of one chapter. A shape seen once a chapter is part of a
    /// credits or end card the group repeats (a title word, a QR code corner), not an aggregator stamp,
    /// and the sample would hold too few copies of it to fit anyway.
    /// </summary>
    private static bool Repeats(Cluster c) =>
        c.Members.GroupBy(m => m.Chapter).Any(g => g.Select(m => m.Page).Distinct().Count() >= 2);

    /// <summary>
    /// Where the black cluster's look sits against the white one. The two boxes start where each
    /// background lets the stamp show, so the rows between them are found where their edges line up
    /// best. Returns that offset and the black look on its own box.
    /// </summary>
    private static (int Dy, float[] Look, int Width, int Height) Register(float[] white, Blob r, Cluster dark)
    {
        var k = dark.Rep;
        var dm = Median(dark, k);
        int kw = k.X1 - k.X0 + 1, kh = k.Y1 - k.Y0 + 1, w = r.X1 - r.X0 + 1, h = r.Y1 - r.Y0 + 1;
        var dx = k.X0 - r.X0;
        var gw = WatermarkFinder.Gradient(white, w, h);
        var gk = WatermarkFinder.Gradient(dm, kw, kh);
        var best = (Dy: 0, Score: double.MinValue);
        for (var dy = -8; dy <= 8; dy++)
        {
            double sab = 0, saa = 0, sbb = 0, sa = 0, sb = 0;
            var n = 0;
            for (var y = 0; y < h; y++)
            {
                var ky = y - dy;
                if (ky < 0 || ky >= kh)
                {
                    continue;
                }

                for (var x = 0; x < w; x++)
                {
                    var kx = x - dx;
                    if (kx < 0 || kx >= kw)
                    {
                        continue;
                    }

                    double a = gw[y * w + x], b = gk[ky * kw + kx];
                    sa += a; sb += b; sab += a * b; saa += a * a; sbb += b * b;
                    n++;
                }
            }

            if (n < w * h / 2)
            {
                continue;
            }

            var cov = sab - sa * sb / n;
            var score = cov / Math.Sqrt(Math.Max(1e-9, (saa - sa * sa / n) * (sbb - sb * sb / n)));
            if (score > best.Score)
            {
                best = (dy, score);
            }
        }

        return (best.Dy, dm, kw, kh);
    }

    /// <summary>The pixelwise median look of a cluster on the representative's box.</summary>
    private static float[] Median(Cluster c, Blob r)
    {
        int w = r.X1 - r.X0 + 1, h = r.Y1 - r.Y0 + 1;
        var stack = new List<float[]>();
        foreach (var m in c.Members)
        {
            var a = new float[w * h];
            var ok = true;
            for (var y = 0; y < h && ok; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    int cx = m.X0 + x - m.CropX, cy = m.Y0 + y - m.CropY;
                    if (cx < 0 || cy < 0 || cx >= m.CropW || cy >= m.CropH)
                    {
                        ok = false;
                        break;
                    }

                    a[y * w + x] = m.Crop[cy * m.CropW + cx];
                }
            }

            if (ok)
            {
                stack.Add(a);
            }
        }

        var o = new float[w * h];
        var col = new float[stack.Count];
        for (var p = 0; p < o.Length; p++)
        {
            for (var i = 0; i < stack.Count; i++)
            {
                col[i] = stack[i][p];
            }

            Array.Sort(col);
            o[p] = col[col.Length / 2];
        }

        return o;
    }

    private static List<Cluster> ClusterBlobs(IEnumerable<Blob> blobs)
    {
        var clusters = new List<Cluster>();
        foreach (var b in blobs)
        {
            var home = clusters.FirstOrDefault(c => Same(c.Rep, b));
            if (home is null)
            {
                home = new Cluster { Rep = b };
                clusters.Add(home);
            }

            home.Members.Add(b);
        }

        return clusters;
    }

    private static bool Same(Blob a, Blob b)
    {
        if (Math.Abs(a.X0 - b.X0) > 2 || Math.Abs(a.X1 - b.X1) > 2 || Math.Abs((a.Y1 - a.Y0) - (b.Y1 - b.Y0)) > 2)
        {
            return false;
        }

        int w = Math.Min(a.X1 - a.X0, b.X1 - b.X0) + 1, h = Math.Min(a.Y1 - a.Y0, b.Y1 - b.Y0) + 1;
        var best = double.MaxValue;
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                double sum = 0;
                var n = 0;
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        int ax = a.X0 + x - a.CropX, ay = a.Y0 + y - a.CropY;
                        int bx = b.X0 + x + dx - b.CropX, by = b.Y0 + y + dy - b.CropY;
                        if (bx < 0 || by < 0 || bx >= b.CropW || by >= b.CropH)
                        {
                            continue;
                        }

                        sum += Math.Abs(a.Crop[ay * a.CropW + ax] - b.Crop[by * b.CropW + bx]);
                        n++;
                    }
                }

                if (n > w * h / 2)
                {
                    best = Math.Min(best, sum / n);
                }
            }
        }

        return best <= 10;
    }

    /// <summary>Small shapes standing alone on a flat white (or black) background, cut off from everything else by 3 px of it.</summary>
    private static List<Blob> Blobs(WatermarkPage page, int index, bool white, Scratch scratch)
    {
        int w = page.Width, h = page.Height, n = w * h;
        scratch.Hold(n);
        var ink = scratch.Ink;
        var rgb = page.Rgb;
        for (var p = 0; p < n; p++)
        {
            byte r = rgb[3 * p], g = rgb[3 * p + 1], b = rgb[3 * p + 2];
            ink[p] = white ? Math.Min(r, Math.Min(g, b)) < 247 : Math.Max(r, Math.Max(g, b)) > 8;
        }

        var grown = scratch.Grown;
        Dilate(ink, scratch.Tmp, grown, w, h, 3);

        // Not cleared: a label is read only where grown is set, and every grown pixel gets one below.
        var labels = scratch.Labels;
        var parent = new List<int> { 0 };
        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var p = y * w + x;
                if (!grown[p])
                {
                    continue;
                }

                var left = x > 0 && grown[p - 1] ? labels[p - 1] : 0;
                var up = y > 0 && grown[p - w] ? labels[p - w] : 0;
                if (left == 0 && up == 0)
                {
                    labels[p] = parent.Count;
                    parent.Add(parent.Count);
                }
                else if (left != 0 && up != 0)
                {
                    int a = Find(left), b = Find(up);
                    labels[p] = Math.Min(a, b);
                    parent[Math.Max(a, b)] = Math.Min(a, b);
                }
                else
                {
                    labels[p] = left != 0 ? left : up;
                }
            }
        }

        var boxes = new Dictionary<int, (int X0, int Y0, int X1, int Y1, int Count)>();
        for (var p = 0; p < n; p++)
        {
            if (!ink[p])
            {
                continue;
            }

            var l = Find(labels[p]);
            int x = p % w, y = p / w;
            boxes[l] = boxes.TryGetValue(l, out var bb)
                ? (Math.Min(bb.X0, x), Math.Min(bb.Y0, y), Math.Max(bb.X1, x), Math.Max(bb.Y1, y), bb.Count + 1)
                : (x, y, x, y, 1);
        }

        var o = new List<Blob>();
        foreach (var (_, bb) in boxes)
        {
            int bw = bb.X1 - bb.X0 + 1, bh = bb.Y1 - bb.Y0 + 1;
            if (bw < 12 || bw > Math.Min(600, w * 3 / 4) || bh < 8 || bh > 200 || bb.Count < 40
                || bb.Y0 <= 0 || bb.Y1 >= h - 1)
            {
                continue;
            }

            int cx = Math.Max(0, bb.X0 - 2), cy = Math.Max(0, bb.Y0 - 2);
            int cw = Math.Min(w, bb.X1 + 3) - cx, ch = Math.Min(h, bb.Y1 + 3) - cy;
            var crop = new float[cw * ch];
            for (var y = 0; y < ch; y++)
            {
                for (var x = 0; x < cw; x++)
                {
                    var i = ((cy + y) * w + cx + x) * 3;
                    crop[y * cw + x] = WatermarkMath.Luma(rgb[i], rgb[i + 1], rgb[i + 2]);
                }
            }

            o.Add(new Blob
            {
                Page = index, PageWidth = page.Width, Chapter = page.Chapter, White = white,
                X0 = bb.X0, Y0 = bb.Y0, X1 = bb.X1, Y1 = bb.Y1,
                Crop = crop, CropX = cx, CropY = cy, CropW = cw, CropH = ch,
            });
        }

        return o;
    }

    /// <summary>Square dilation of <paramref name="a"/> into <paramref name="o"/>. Each pass's first sweep writes every pixel, so neither output needs clearing.</summary>
    private static void Dilate(bool[] a, bool[] tmp, bool[] o, int w, int h, int r)
    {
        for (var y = 0; y < h; y++)
        {
            var last = -1_000_000;
            for (var x = 0; x < w; x++)
            {
                if (a[y * w + x])
                {
                    last = x;
                }

                tmp[y * w + x] = x - last <= r;
            }

            last = 1_000_000;
            for (var x = w - 1; x >= 0; x--)
            {
                if (a[y * w + x])
                {
                    last = x;
                }

                if (last - x <= r)
                {
                    tmp[y * w + x] = true;
                }
            }
        }

        for (var x = 0; x < w; x++)
        {
            var last = -1_000_000;
            for (var y = 0; y < h; y++)
            {
                if (tmp[y * w + x])
                {
                    last = y;
                }

                o[y * w + x] = y - last <= r;
            }

            last = 1_000_000;
            for (var y = h - 1; y >= 0; y--)
            {
                if (tmp[y * w + x])
                {
                    last = y;
                }

                if (last - y <= r)
                {
                    o[y * w + x] = true;
                }
            }
        }
    }

    /// <summary>The outcome of a fit: the template, or why there is none yet.</summary>
    public sealed record FitResult(WatermarkTemplate? Template, int Found, int Flat, string? Reason);

    /// <summary>
    /// Finds the seed's stamp on every page and fits its template. <see cref="FitResult.Template"/> is
    /// null when too few copies sit on flat backgrounds of different brightness; more chapters may fix that.
    /// </summary>
    public static FitResult Fit(IEnumerable<WatermarkPage> pages, WatermarkSeed seed)
    {
        var finder = new WatermarkFinder(seed.OverWhite, seed.OverBlack, seed.MarkWidth, seed.MarkHeight, seed.PageWidth, seed.MarkX)
        {
            MinScore = 0.55f,
            Tolerance = 2,
        };
        var left = seed.MarkX - Margin;
        left -= left & 1;
        left = Math.Max(0, left);
        var bw = Math.Min(seed.PageWidth, seed.MarkX + seed.MarkWidth + Margin) - left;
        var bh = seed.MarkHeight + 2 * Margin;
        var mark = (X: seed.MarkX - left, Y: Margin, Width: seed.MarkWidth, Height: seed.MarkHeight);

        var ring = new bool[bw * bh];
        for (var y = 0; y < bh; y++)
        {
            for (var x = 0; x < bw; x++)
            {
                ring[y * bw + x] = x < mark.X - Reach || x >= mark.X + mark.Width + Reach || y < mark.Y - Reach || y >= mark.Y + mark.Height + Reach;
            }
        }

        const int e = Shift;
        int ew = bw + 2 * e, eh = bh + 2 * e;
        var bigRing = new bool[ew * eh];
        for (var y = 0; y < bh; y++)
        {
            Array.Copy(ring, y * bw, bigRing, (y + e) * ew + e, bw);
        }

        var found = 0;
        var flat = new List<Copy>();
        foreach (var page in pages)
        {
            if (page.Width != seed.PageWidth)
            {
                continue;
            }

            foreach (var hit in finder.Find(page.Rgb, page.Width, page.Height))
            {
                found++;
                if (hit.Y < 0 || hit.Y + mark.Height > page.Height || hit.X < 0 || hit.X + mark.Width > page.Width)
                {
                    continue;
                }

                var copy = Copy.Of(page, hit.X - mark.X - e, hit.Y - mark.Y - e, ew, eh);
                if (PlaneBackground(copy, ew, eh, bigRing))
                {
                    flat.Add(copy);
                }
            }
        }

        if (flat.Count < MinFitInstances)
        {
            return new FitResult(null, found, flat.Count, "too few copies on a flat background");
        }

        var lumas = flat.Select(f => f.Luma).Order().ToArray();
        var spread = lumas[(int)(lumas.Length * 0.9)] - lumas[(int)(lumas.Length * 0.1)];
        if (lumas.Count(l => l < 128) < 3 || lumas.Count(l => l >= 128) < 3 || spread < 60)
        {
            return new FitResult(null, found, flat.Count, "copies only seen over one brightness");
        }

        if (flat.Count > MaxInstances)
        {
            flat = Balance(flat, MaxInstances);
        }

        Align(flat, bw, bh, mark);
        var kept = flat.Count;

        // Each copy is let go as it is cut, so the small copies and the cut ones are never all held at once.
        var copies = new List<(float[] Crop, float[] Background, float Luma)>(kept);
        for (var i = 0; i < kept; i++)
        {
            var f = flat[i];
            copies.Add((f.CutSeen(f.Dx + e, f.Dy + e, bw, bh), f.CutUnder(f.Dx + e, f.Dy + e, bw, bh), f.Luma));
            flat[i] = null!;
        }

        flat = [];
        var template = Regress(copies, bw, bh, left, mark, seed.PageWidth);
        return template is null
            ? new FitResult(null, found, kept, "the fit did not explain the copies")
            : new FitResult(template, found, kept, null);
    }

    /// <summary>Pixels a copy may be moved by when the fit realigns it.</summary>
    private const int Shift = 2;

    /// <summary>
    /// One copy of the stamp in its padded box: the page's bytes there (a quarter of the floats they
    /// stand for), off-page pixels known by position, and the background as its plane's coefficients.
    /// Every value reads back exactly as the float arrays it replaces held it.
    /// </summary>
    private sealed class Copy
    {
        private readonly byte[] _rgb;
        private readonly int _width, _left, _top, _pageWidth, _pageHeight;

        private Copy(byte[] rgb, int width, int left, int top, int pageWidth, int pageHeight)
        {
            _rgb = rgb;
            _width = width;
            _left = left;
            _top = top;
            _pageWidth = pageWidth;
            _pageHeight = pageHeight;
        }

        /// <summary>The background plane per channel: c0 + c1 x + c2 y.</summary>
        public double[] Plane { get; set; } = [];

        public float Luma { get; set; }
        public int Dx { get; set; }
        public int Dy { get; set; }

        public static Copy Of(WatermarkPage page, int left, int top, int width, int height)
        {
            var rgb = new byte[width * height * 3];
            for (var y = 0; y < height; y++)
            {
                var py = top + y;
                if (py < 0 || py >= page.Height)
                {
                    continue;
                }

                int x0 = Math.Max(0, -left), x1 = Math.Min(width, page.Width - left);
                if (x1 > x0)
                {
                    Array.Copy(page.Rgb, (py * page.Width + left + x0) * 3, rgb, (y * width + x0) * 3, (x1 - x0) * 3);
                }
            }

            return new Copy(rgb, width, left, top, page.Width, page.Height);
        }

        public bool Off(int x, int y)
        {
            int px = _left + x, py = _top + y;
            return py < 0 || py >= _pageHeight || px < 0 || px >= _pageWidth;
        }

        /// <summary>A channel as seen, NaN off the page.</summary>
        public float Seen(int x, int y, int c) => Off(x, y) ? float.NaN : _rgb[(y * _width + x) * 3 + c];

        /// <summary>A channel of the page as seen, on the page only.</summary>
        public byte SeenOnPage(int x, int y, int c) => _rgb[(y * _width + x) * 3 + c];

        public float Under(int x, int y, int c) => UnderPlane(Plane, x, y, c);

        public static float UnderPlane(double[] plane, int x, int y, int c) =>
            (float)(plane[c * 3] + plane[c * 3 + 1] * x + plane[c * 3 + 2] * y);

        public float SeenLuma(int x, int y) =>
            Off(x, y) ? float.NaN : WatermarkMath.Luma(SeenOnPage(x, y, 0), SeenOnPage(x, y, 1), SeenOnPage(x, y, 2));

        public float UnderLuma(int x, int y) => WatermarkMath.Luma(Under(x, y, 0), Under(x, y, 1), Under(x, y, 2));

        public float[] CutSeen(int x0, int y0, int w, int h)
        {
            var o = new float[w * h * 3];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        o[(y * w + x) * 3 + c] = Seen(x0 + x, y0 + y, c);
                    }
                }
            }

            return o;
        }

        public float[] CutUnder(int x0, int y0, int w, int h)
        {
            var o = new float[w * h * 3];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        o[(y * w + x) * 3 + c] = Under(x0 + x, y0 + y, c);
                    }
                }
            }

            return o;
        }
    }

    /// <summary>
    /// Lines the copies up with each other. Copies over one background agree only at the same offset,
    /// but a copy over a very different background fits any offset, since two backgrounds give every
    /// pixel a line of its own. Those are placed where the opacity they imply against the reference group
    /// is smoothest, as a stamp's opacity is: off by a pixel, its letter edges turn into ridges. The
    /// copies in between are then placed where the template from the others explains them best.
    /// </summary>
    private static void Align(List<Copy> flat, int bw, int bh, (int X, int Y, int Width, int Height) mark)
    {
        var bright = flat.Where(f => f.Luma >= 200).ToList();
        var dark = flat.Where(f => f.Luma < 60).ToList();
        var reference = bright.Count >= dark.Count ? bright : dark;
        if (reference.Count == 0)
        {
            return;
        }

        int x0 = Math.Max(0, mark.X - Reach), y0 = Math.Max(0, mark.Y - Reach);
        int x1 = Math.Min(bw, mark.X + mark.Width + Reach), y1 = Math.Min(bh, mark.Y + mark.Height + Reach);
        var refY = new float[bw * bh];
        var refB = new float[bw * bh];
        var col = new List<float>();
        var colB = new List<float>();
        for (var y = 0; y < bh; y++)
        {
            for (var x = 0; x < bw; x++)
            {
                col.Clear();
                colB.Clear();
                foreach (var f in reference)
                {
                    int cx = x + Shift + f.Dx, cy = y + Shift + f.Dy;
                    if (!f.Off(cx, cy))
                    {
                        col.Add(f.SeenLuma(cx, cy));
                        colB.Add(f.UnderLuma(cx, cy));
                    }
                }

                refY[y * bw + x] = col.Count == 0 ? float.NaN : Median(col);
                refB[y * bw + x] = colB.Count == 0 ? float.NaN : Median(colB);
            }
        }

        var refLuma = Median(reference.Select(f => f.Luma).ToList());
        var far = flat.Where(f => !reference.Contains(f) && Math.Abs(f.Luma - refLuma) >= 80).ToList();
        var a = new float[bw * bh];
        foreach (var f in far)
        {
            var best = (Dx: f.Dx, Dy: f.Dy, Tv: double.MaxValue);
            for (var dy = -Shift; dy <= Shift; dy++)
            {
                for (var dx = -Shift; dx <= Shift; dx++)
                {
                    for (var y = y0; y < y1; y++)
                    {
                        for (var x = x0; x < x1; x++)
                        {
                            var p = y * bw + x;
                            int cx = x + Shift + dx, cy = y + Shift + dy;
                            if (f.Off(cx, cy) || float.IsNaN(refY[p]))
                            {
                                a[p] = float.NaN;
                                continue;
                            }

                            var seen = f.SeenLuma(cx, cy);
                            var under = f.UnderLuma(cx, cy);
                            a[p] = 1 - (refY[p] - seen) / (refB[p] - under);
                        }
                    }

                    double tv = 0;
                    var n = 0;
                    for (var y = y0; y < y1 - 1; y++)
                    {
                        for (var x = x0; x < x1 - 1; x++)
                        {
                            var p = y * bw + x;
                            float ax = Math.Abs(a[p] - a[p + 1]), ay = Math.Abs(a[p] - a[p + bw]);
                            if (!float.IsNaN(ax) && !float.IsNaN(ay))
                            {
                                tv += ax + ay;
                                n++;
                            }
                        }
                    }

                    if (n > 0 && tv / n < best.Tv)
                    {
                        best = (dx, dy, tv / n);
                    }
                }
            }

            f.Dx = best.Dx;
            f.Dy = best.Dy;
        }

        var rest = flat.Where(f => !reference.Contains(f) && !far.Contains(f)).ToList();
        if (rest.Count == 0 || far.Count == 0)
        {
            return;
        }

        var placed = reference.Concat(far).ToList();
        var copies = placed.Select(f => (f.CutSeen(f.Dx + Shift, f.Dy + Shift, bw, bh), f.CutUnder(f.Dx + Shift, f.Dy + Shift, bw, bh), f.Luma)).ToList();
        var t = Regress(copies, bw, bh, 0, mark, 0);
        if (t is null)
        {
            return;
        }

        foreach (var f in rest)
        {
            var best = (Dx: f.Dx, Dy: f.Dy, Err: double.MaxValue);
            for (var dy = -Shift; dy <= Shift; dy++)
            {
                for (var dx = -Shift; dx <= Shift; dx++)
                {
                    var err = Misfit(t, f, dx + Shift, dy + Shift);
                    if (err < best.Err)
                    {
                        best = (dx, dy, err);
                    }
                }
            }

            f.Dx = best.Dx;
            f.Dy = best.Dy;
        }
    }

    private static float Median(List<float> v)
    {
        v.Sort();
        return v[v.Count / 2];
    }

    /// <summary>How badly the template explains a copy placed at (<paramref name="x0"/>, <paramref name="y0"/>) in its padded crop: mean absolute luma error over the stamp.</summary>
    private static double Misfit(WatermarkTemplate t, Copy f, int x0, int y0)
    {
        double err = 0;
        var n = 0;
        for (var y = 0; y < t.Height; y++)
        {
            for (var x = 0; x < t.Width; x++)
            {
                var p = y * t.Width + x;
                if (!t.Support[p])
                {
                    continue;
                }

                int cx = x0 + x, cy = y0 + y;
                if (f.Off(cx, cy))
                {
                    continue;
                }

                var seen = f.SeenLuma(cx, cy);
                var under = f.UnderLuma(cx, cy);
                err += Math.Abs(seen - ((1 - t.AY[p]) * under + t.DY[p]));
                n++;
            }
        }

        return n == 0 ? double.MaxValue : err / n;
    }

    private static List<Copy> Balance(List<Copy> flat, int max)
    {
        var bins = flat.GroupBy(f => Bin(f.Luma)).ToDictionary(g => g.Key, g => g.ToList());
        var o = new List<Copy>();
        var i = 0;
        while (o.Count < max && bins.Values.Any(b => i < b.Count))
        {
            foreach (var b in bins.Values)
            {
                if (i < b.Count && o.Count < max)
                {
                    o.Add(b[i]);
                }
            }

            i++;
        }

        return o;
    }

    private static int Bin(float luma) => luma < 40 ? 0 : luma < 100 ? 1 : luma < 180 ? 2 : luma < 225 ? 3 : 4;

    /// <summary>
    /// The background under a copy: a plane per channel through the ring around the mark, kept only
    /// when the ring is flat enough (RMS under 3.5 grey levels) to stand for what is under the stamp.
    /// Sets the copy's plane and mean luma when it is.
    /// </summary>
    private static bool PlaneBackground(Copy copy, int w, int h, bool[] ring)
    {
        double s00 = 0, s01 = 0, s02 = 0, s11 = 0, s12 = 0, s22 = 0;
        var b = new double[3, 3];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (!ring[y * w + x] || copy.Off(x, y))
                {
                    continue;
                }

                double fx = x, fy = y;
                s00 += 1; s01 += fx; s02 += fy; s11 += fx * fx; s12 += fx * fy; s22 += fy * fy;
                for (var c = 0; c < 3; c++)
                {
                    double v = copy.SeenOnPage(x, y, c);
                    b[c, 0] += v; b[c, 1] += fx * v; b[c, 2] += fy * v;
                }
            }
        }

        var m = new[,] { { s00, s01, s02 }, { s01, s11, s12 }, { s02, s12, s22 } };
        var plane = new double[9];
        for (var c = 0; c < 3; c++)
        {
            var sol = Solve3(m, b[c, 0], b[c, 1], b[c, 2]);
            if (sol is null)
            {
                return false;
            }

            plane[c * 3] = sol.Value.A; plane[c * 3 + 1] = sol.Value.B; plane[c * 3 + 2] = sol.Value.C;
        }

        double err = 0;
        var cnt = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (!ring[y * w + x] || copy.Off(x, y))
                {
                    continue;
                }

                for (var c = 0; c < 3; c++)
                {
                    var v = plane[c * 3] + plane[c * 3 + 1] * x + plane[c * 3 + 2] * y;
                    var e = copy.SeenOnPage(x, y, c) - v;
                    err += e * e;
                    cnt++;
                }
            }
        }

        if (cnt < 600 || Math.Sqrt(err / cnt) > 3.5)
        {
            return false;
        }

        var luma = 0f;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                luma += WatermarkMath.Luma(Copy.UnderPlane(plane, x, y, 0), Copy.UnderPlane(plane, x, y, 1), Copy.UnderPlane(plane, x, y, 2));
            }
        }

        copy.Plane = plane;
        copy.Luma = luma / (w * h);
        return true;
    }

    private static (double A, double B, double C)? Solve3(double[,] m, double r0, double r1, double r2)
    {
        double a = m[0, 0], b = m[0, 1], c = m[0, 2], d = m[1, 0], e = m[1, 1], f = m[1, 2], g = m[2, 0], h = m[2, 1], i = m[2, 2];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (Math.Abs(det) < 1e-9)
        {
            return null;
        }

        var x = (r0 * (e * i - f * h) - b * (r1 * i - f * r2) + c * (r1 * h - e * r2)) / det;
        var y = (a * (r1 * i - f * r2) - r0 * (d * i - f * g) + c * (d * r2 - r1 * g)) / det;
        var z = (a * (e * r2 - r1 * h) - b * (d * r2 - r1 * g) + r0 * (d * h - e * g)) / det;
        return (x, y, z);
    }

    /// <summary>
    /// Per pixel, a Huber-weighted regression of the seen luma on the background luma, Y = k B + d, over
    /// copies balanced across brightness; opacity is 1 - k. Chroma offsets follow with the opacity on the
    /// 4:2:0 grid, and the noise the inverse will carry is the residual scaled by 1 / (1 - a).
    /// </summary>
    private static WatermarkTemplate? Regress(
        List<(float[] Crop, float[] Background, float Luma)> flat, int w, int h, int left,
        (int X, int Y, int Width, int Height) mark, int pageWidth)
    {
        int n = w * h, m = flat.Count;
        var bins = flat.GroupBy(f => Bin(f.Luma)).ToDictionary(g => g.Key, g => g.Count());
        var sw = flat.Select(f => 1f / MathF.Sqrt(Math.Max(bins[Bin(f.Luma)], 8))).ToArray();
        var swMean = sw.Average();
        for (var i = 0; i < m; i++)
        {
            sw[i] /= swMean;
        }

        var ys = new float[m][];
        var us = new float[m][];
        var vs = new float[m][];
        var yb = new float[m][];
        var ub = new float[m][];
        var vb = new float[m][];
        for (var i = 0; i < m; i++)
        {
            (ys[i], us[i], vs[i]) = Yuv(flat[i].Crop, n);
            (yb[i], ub[i], vb[i]) = Yuv(flat[i].Background, n);
        }

        var ay = new float[n];
        var dy = new float[n];
        var noise = new float[n];
        var wts = new float[m];
        var weights = new float[m][];
        for (var i = 0; i < m; i++)
        {
            weights[i] = new float[n];
        }

        for (var p = 0; p < n; p++)
        {
            for (var i = 0; i < m; i++)
            {
                wts[i] = float.IsNaN(ys[i][p]) ? 0 : sw[i];
            }

            if (wts.All(v => v == 0))
            {
                continue;
            }

            double k = 1, d = 0;
            for (var it = 0; it < 6; it++)
            {
                double s = 0, mx = 0, my = 0;
                for (var i = 0; i < m; i++)
                {
                    if (wts[i] == 0)
                    {
                        continue;
                    }

                    s += wts[i];
                    mx += wts[i] * yb[i][p];
                    my += wts[i] * ys[i][p];
                }

                mx /= s;
                my /= s;
                double sxy = 0, sxx = 0;
                for (var i = 0; i < m; i++)
                {
                    if (wts[i] == 0)
                    {
                        continue;
                    }

                    var dx = yb[i][p] - mx;
                    sxy += wts[i] * dx * (ys[i][p] - my);
                    sxx += wts[i] * dx * dx;
                }

                k = sxy / Math.Max(1e-3, sxx);
                d = my - k * mx;
                for (var i = 0; i < m; i++)
                {
                    if (wts[i] == 0)
                    {
                        continue;
                    }

                    var res = Math.Abs(ys[i][p] - (k * yb[i][p] + d));
                    wts[i] = sw[i] / (float)Math.Max(1, res / 4);
                }
            }

            ay[p] = (float)Math.Clamp(1 - k, 0, 0.95);
            dy[p] = (float)d;
            double rs = 0, ws = 0;
            for (var i = 0; i < m; i++)
            {
                weights[i][p] = wts[i];
                if (wts[i] == 0)
                {
                    continue;
                }

                var res = ys[i][p] - (k * yb[i][p] + d);
                rs += wts[i] * res * res;
                ws += wts[i];
            }

            noise[p] = (float)(Math.Sqrt(rs / Math.Max(ws, 1e-6)) / Math.Max(0.03, 1 - ay[p]));
        }

        var ac = WatermarkMath.Up2(WatermarkMath.Down2(ay, w, h, out var dw, out var dh), dw, dh, w, h);
        var du = new float[n];
        var dv = new float[n];
        for (var p = 0; p < n; p++)
        {
            double su = 0, sv = 0, s = 0;
            for (var i = 0; i < m; i++)
            {
                var wt = weights[i][p];
                if (wt == 0)
                {
                    continue;
                }

                su += wt * (us[i][p] - (1 - ac[p]) * ub[i][p]);
                sv += wt * (vs[i][p] - (1 - ac[p]) * vb[i][p]);
                s += wt;
            }

            du[p] = s > 0 ? (float)(su / s) : 0;
            dv[p] = s > 0 ? (float)(sv / s) : 0;
        }

        var strong = new bool[n];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var p = y * w + x;
                var overWhite = Math.Abs(dy[p] - ay[p] * WatermarkMath.WhiteLuma);
                var overBlack = Math.Abs(dy[p] - ay[p] * WatermarkMath.BlackLuma);
                var inside = x >= mark.X - Reach && x < mark.X + mark.Width + Reach && y >= mark.Y - Reach && y < mark.Y + mark.Height + Reach;
                strong[p] = inside && Math.Max(Math.Max(overWhite, overBlack), Math.Max(Math.Abs(du[p]), Math.Abs(dv[p]))) > 2;
            }
        }

        var support = new bool[n];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var inside = x >= mark.X - Reach && x < mark.X + mark.Width + Reach && y >= mark.Y - Reach && y < mark.Y + mark.Height + Reach;
                if (!inside)
                {
                    continue;
                }

                for (var yy = Math.Max(0, y - 2); yy <= Math.Min(h - 1, y + 2) && !support[y * w + x]; yy++)
                {
                    for (var xx = Math.Max(0, x - 2); xx <= Math.Min(w - 1, x + 2); xx++)
                    {
                        if (strong[yy * w + xx])
                        {
                            support[y * w + x] = true;
                            break;
                        }
                    }
                }
            }
        }

        var any = false;
        for (var p = 0; p < n; p++)
        {
            if (!float.IsFinite(ay[p]) || !float.IsFinite(dy[p]) || !float.IsFinite(du[p]) || !float.IsFinite(dv[p]) || !float.IsFinite(noise[p]))
            {
                support[p] = false;
            }

            if (!support[p])
            {
                ay[p] = dy[p] = du[p] = dv[p] = noise[p] = 0;
            }
            else
            {
                any = true;
            }
        }

        if (!any)
        {
            return null;
        }

        return new WatermarkTemplate
        {
            Width = w, Height = h, PageWidth = pageWidth, Left = left, Mark = mark,
            AY = ay, DY = dy, DU = du, DV = dv, Noise = noise, Support = support,
        };
    }

    private static (float[] Y, float[] U, float[] V) Yuv(float[] rgb, int n)
    {
        float[] y = new float[n], u = new float[n], v = new float[n];
        WatermarkMath.RgbToYuv(rgb, y, u, v);
        return (y, u, v);
    }
}
