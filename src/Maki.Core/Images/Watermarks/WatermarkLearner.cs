namespace Maki.Core.Images.Watermarks;

/// <summary>A decoded page handed to the learner: interleaved 8-bit RGB, and the chapter it came from.</summary>
public sealed record WatermarkPage(int Chapter, byte[] Rgb, int Width, int Height);

/// <summary>
/// A page supplied to <see cref="WatermarkLearner.Discover(IEnumerable{WatermarkBandedPage}, WatermarkLearner.Scratch)"/>
/// in overlapping horizontal RGB bands so tall strips never need a full-page managed pixel buffer.
/// <see cref="ReadBands"/> returns false when the page could not be decoded and should be skipped.
/// </summary>
public sealed record WatermarkBandedPage(int Chapter, int Width, int Height, Func<int, int, Raster.BandAction, bool> ReadBands);

/// <summary>
/// A column strip of a page supplied to <see cref="WatermarkLearner.Fit(IEnumerable{WatermarkColumnPage}, WatermarkSeed)"/>
/// in native memory and disposed as soon as that page has been scanned.
/// </summary>
public readonly record struct WatermarkColumnPage(int Width, int Height, int CropX, int CropWidth, NativeRaster Raster) : IDisposable
{
    public void Dispose() => Raster.Dispose();
}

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

    /// <summary>Maximum blob height kept by discovery; bands overlap by more than this plus the dilation margin.</summary>
    private const int MaxBlobHeight = 200;
    private const int DilateRadius = 3;

    /// <summary>Rows per horizontal band scanned during discovery.</summary>
    public const int BandHeight = 1024;

    /// <summary>Shared rows between adjacent discovery bands (>= <see cref="MaxBlobHeight"/> + 2 * (<see cref="DilateRadius"/> + 3) + 1).</summary>
    public const int BandOverlap = 224;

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

    internal struct CompStats
    {
        public int X0, Y0, X1, Y1, Count;
        public int GrownY0, GrownY1;
        public long FirstInkPos;
    }

    /// <summary>
    /// Reusable per-row and per-band work arrays for discovery (a few hundred KB regardless of page height),
    /// grown only for a wider page or denser band. Whoever supplies the pages may <see cref="Release"/> them
    /// between pages, as before a long wait; the next page allocates them again.
    /// </summary>
    public sealed class Scratch
    {
        internal byte[] ColMask = [], HRow = [], InkRing = [];
        internal int[] PrevLabels = [], CurrLabels = [], Parent = [];
        internal CompStats[] Stats = [];

        internal void HoldWidth(int width)
        {
            if (ColMask.Length >= width)
            {
                return;
            }

            ColMask = new byte[width];
            HRow = new byte[width];
            InkRing = new byte[width * 4];
            PrevLabels = new int[width];
            CurrLabels = new int[width];
        }

        internal void EnsureLabelCapacity(int needed)
        {
            if (Parent.Length >= needed)
            {
                return;
            }

            var next = Math.Max(256, Parent.Length == 0 ? 1024 : Parent.Length * 2);
            while (next < needed)
            {
                next *= 2;
            }

            Array.Resize(ref Parent, next);
            Array.Resize(ref Stats, next);
        }

        public void Release()
        {
            ColMask = HRow = InkRing = [];
            PrevLabels = CurrLabels = Parent = [];
            Stats = [];
        }
    }

    /// <summary>Stamps repeated on enough pages of one width, the most common first.</summary>
    public static List<WatermarkSeed> Discover(IEnumerable<WatermarkPage> pages) => Discover(pages, new Scratch());

    /// <inheritdoc cref="Discover(IEnumerable{WatermarkPage})"/>
    public static List<WatermarkSeed> Discover(IEnumerable<WatermarkPage> pages, Scratch scratch) =>
        Discover(pages.Select(WrapBanded), scratch);

    /// <summary>
    /// As <see cref="Discover(IEnumerable{WatermarkPage}, Scratch)"/>, streaming each page in overlapping
    /// horizontal bands so tall strips never hold a full-page managed raster.
    /// </summary>
    public static List<WatermarkSeed> Discover(IEnumerable<WatermarkBandedPage> pages, Scratch scratch)
    {
        var blobs = new List<Blob>();
        var counts = new Dictionary<int, int>();
        var index = 0;
        var whitePage = new List<(long Pos, Blob Blob)>();
        var blackPage = new List<(long Pos, Blob Blob)>();
        const int step = BandHeight - BandOverlap;

        foreach (var page in pages)
        {
            whitePage.Clear();
            blackPage.Clear();
            var pageIndex = index;
            var chapter = page.Chapter;
            var ok = page.ReadBands(BandHeight, BandOverlap, (rgb, w, h, bandTop, bandH) =>
            {
                var bandBottom = bandTop + bandH;
                var ownerStart = bandTop == 0 ? 0 : bandTop + DilateRadius + 4;
                var ownerEnd = bandBottom >= h ? h : bandTop + step + DilateRadius + 4;
                BlobsInBand(rgb, w, h, bandTop, bandH, ownerStart, ownerEnd, pageIndex, chapter, white: true, scratch, whitePage);
                BlobsInBand(rgb, w, h, bandTop, bandH, ownerStart, ownerEnd, pageIndex, chapter, white: false, scratch, blackPage);
            });
            if (!ok)
            {
                continue;
            }

            counts[page.Width] = counts.GetValueOrDefault(page.Width) + 1;

            if (whitePage.Count > 1)
            {
                whitePage.Sort(static (a, b) => a.Pos.CompareTo(b.Pos));
            }

            foreach (var (_, b) in whitePage)
            {
                blobs.Add(b);
            }

            if (blackPage.Count > 1)
            {
                blackPage.Sort(static (a, b) => a.Pos.CompareTo(b.Pos));
            }

            foreach (var (_, b) in blackPage)
            {
                blobs.Add(b);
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

    private static WatermarkBandedPage WrapBanded(WatermarkPage page) =>
        new(page.Chapter, page.Width, page.Height, (bandHeight, overlap, onBand) =>
        {
            int w = page.Width, h = page.Height, stride = w * 3;
            if (h <= bandHeight)
            {
                onBand(page.Rgb.AsSpan(0, h * stride), w, h, 0, h);
                return true;
            }

            var step = bandHeight - overlap;
            for (var top = 0; ; top += step)
            {
                var rows = Math.Min(bandHeight, h - top);
                onBand(page.Rgb.AsSpan(top * stride, rows * stride), w, h, top, rows);
                if (top + rows >= h)
                {
                    break;
                }
            }

            return true;
        });

    /// <summary>
    /// Small shapes standing alone on a flat white (or black) background inside one horizontal band,
    /// cut off from everything else by <see cref="DilateRadius"/> px of it. Streams row by row with a
    /// 7-row vertical dilation bitmask and two-row union-find so memory stays O(width + components).
    /// </summary>
    private static void BlobsInBand(
        ReadOnlySpan<byte> rgb, int w, int h, int bandTop, int bandH,
        int ownerY0Start, int ownerY0End, int index, int chapter, bool white,
        Scratch scratch, List<(long Pos, Blob Blob)> output)
    {
        if (bandH <= 0 || w <= 0)
        {
            return;
        }

        scratch.HoldWidth(w);
        scratch.EnsureLabelCapacity(1024);

        var colMask = scratch.ColMask;
        var hRow = scratch.HRow;
        var inkRing = scratch.InkRing;
        var prevLabels = scratch.PrevLabels;
        var currLabels = scratch.CurrLabels;
        Array.Clear(colMask, 0, w);
        Array.Clear(prevLabels, 0, w);

        var parent = scratch.Parent;
        var stats = scratch.Stats;
        parent[0] = 0;
        var labelCount = 1;

        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        static void FeedRow(
            ReadOnlySpan<byte> src, int localRow, int height, int width, bool isWhite,
            byte[] ring, byte[] horiz, byte[] mask)
        {
            if (localRow < height)
            {
                var inkDst = ring.AsSpan((localRow & 3) * width, width);
                var rowRgb = src.Slice(localRow * width * 3, width * 3);
                ComputeHorizontalDilate(rowRgb, width, isWhite, inkDst, horiz);
                for (var x = 0; x < width; x++)
                {
                    mask[x] = (byte)(((mask[x] << 1) | horiz[x]) & 0x7F);
                }
            }
            else
            {
                for (var x = 0; x < width; x++)
                {
                    mask[x] = (byte)((mask[x] << 1) & 0x7F);
                }
            }
        }

        // Preload local rows 0..2 so that feeding y + 3 at row y leaves bits 0..6 covering [y - 3, y + 3].
        for (var r = 0; r < DilateRadius; r++)
        {
            FeedRow(rgb, r, bandH, w, white, inkRing, hRow, colMask);
        }

        for (var y = 0; y < bandH; y++)
        {
            FeedRow(rgb, y + DilateRadius, bandH, w, white, inkRing, hRow, colMask);
            var fullY = bandTop + y;
            var inkRow = inkRing.AsSpan((y & 3) * w, w);

            for (var x = 0; x < w; x++)
            {
                if (colMask[x] == 0)
                {
                    currLabels[x] = 0;
                    continue;
                }

                var left = x > 0 ? currLabels[x - 1] : 0;
                var up = prevLabels[x];
                int lbl;
                if (left == 0 && up == 0)
                {
                    if (labelCount >= parent.Length)
                    {
                        scratch.EnsureLabelCapacity(labelCount + 1);
                        parent = scratch.Parent;
                        stats = scratch.Stats;
                    }

                    lbl = labelCount++;
                    parent[lbl] = lbl;
                    stats[lbl] = new CompStats
                    {
                        GrownY0 = y,
                        GrownY1 = y,
                        FirstInkPos = long.MaxValue,
                    };
                }
                else if (left != 0 && up != 0)
                {
                    if (left == up)
                    {
                        lbl = left;
                    }
                    else
                    {
                        int a = Find(left), b = Find(up);
                        if (a <= b)
                        {
                            lbl = a;
                            parent[b] = a;
                        }
                        else
                        {
                            lbl = b;
                            parent[a] = b;
                        }
                    }
                }
                else
                {
                    lbl = left != 0 ? left : up;
                }

                currLabels[x] = lbl;
                ref var st = ref stats[lbl];
                st.GrownY1 = y;

                if (inkRow[x] != 0)
                {
                    if (st.Count == 0)
                    {
                        st.X0 = st.X1 = x;
                        st.Y0 = st.Y1 = fullY;
                        st.Count = 1;
                        st.FirstInkPos = (long)fullY * w + x;
                    }
                    else
                    {
                        if (x < st.X0) st.X0 = x;
                        if (x > st.X1) st.X1 = x;
                        if (fullY > st.Y1) st.Y1 = fullY;
                        st.Count++;
                    }
                }
            }

            (prevLabels, currLabels) = (currLabels, prevLabels);
        }

        // Fold every provisional label into its root component.
        for (var i = 1; i < labelCount; i++)
        {
            if (parent[i] == i)
            {
                continue;
            }

            var root = Find(i);
            ref var src = ref stats[i];
            ref var dst = ref stats[root];
            if (src.GrownY0 < dst.GrownY0) dst.GrownY0 = src.GrownY0;
            if (src.GrownY1 > dst.GrownY1) dst.GrownY1 = src.GrownY1;
            if (src.Count > 0)
            {
                if (dst.Count == 0)
                {
                    dst.X0 = src.X0;
                    dst.Y0 = src.Y0;
                    dst.X1 = src.X1;
                    dst.Y1 = src.Y1;
                    dst.Count = src.Count;
                    dst.FirstInkPos = src.FirstInkPos;
                }
                else
                {
                    if (src.X0 < dst.X0) dst.X0 = src.X0;
                    if (src.Y0 < dst.Y0) dst.Y0 = src.Y0;
                    if (src.X1 > dst.X1) dst.X1 = src.X1;
                    if (src.Y1 > dst.Y1) dst.Y1 = src.Y1;
                    dst.Count += src.Count;
                    if (src.FirstInkPos < dst.FirstInkPos) dst.FirstInkPos = src.FirstInkPos;
                }
            }
        }

        var bandBottom = bandTop + bandH;
        var maxBw = Math.Min(600, w * 3 / 4);
        for (var i = 1; i < labelCount; i++)
        {
            if (parent[i] != i)
            {
                continue;
            }

            ref var bb = ref stats[i];
            if (bb.Count < 40)
            {
                continue;
            }

            // Reject components touching the top or bottom dilation margin of an interior band:
            // they may connect across the band edge and are captured cleanly by the adjacent band.
            if ((bandTop > 0 && bb.GrownY0 <= DilateRadius)
                || (bandBottom < h && bb.GrownY1 >= bandH - DilateRadius - 1))
            {
                continue;
            }

            if (bb.Y0 < ownerY0Start || bb.Y0 >= ownerY0End)
            {
                continue;
            }

            int bw = bb.X1 - bb.X0 + 1, bh = bb.Y1 - bb.Y0 + 1;
            if (bw < 12 || bw > maxBw || bh < 8 || bh > MaxBlobHeight
                || bb.Y0 <= 0 || bb.Y1 >= h - 1)
            {
                continue;
            }

            int cx = Math.Max(0, bb.X0 - 2), cy = Math.Max(0, bb.Y0 - 2);
            int cw = Math.Min(w, bb.X1 + 3) - cx, ch = Math.Min(h, bb.Y1 + 3) - cy;
            var crop = new float[cw * ch];
            for (var y = 0; y < ch; y++)
            {
                var rowBase = ((cy - bandTop + y) * w + cx) * 3;
                for (var x = 0; x < cw; x++)
                {
                    var p = rowBase + x * 3;
                    crop[y * cw + x] = WatermarkMath.Luma(rgb[p], rgb[p + 1], rgb[p + 2]);
                }
            }

            output.Add((bb.FirstInkPos, new Blob
            {
                Page = index, PageWidth = w, Chapter = chapter, White = white,
                X0 = bb.X0, Y0 = bb.Y0, X1 = bb.X1, Y1 = bb.Y1,
                Crop = crop, CropX = cx, CropY = cy, CropW = cw, CropH = ch,
            }));
        }
    }

    private static void ComputeHorizontalDilate(
        ReadOnlySpan<byte> rowRgb, int w, bool white, Span<byte> inkDst, Span<byte> hDst)
    {
        var last = -1_000_000;
        if (white)
        {
            for (var x = 0; x < w; x++)
            {
                var o = x * 3;
                var isInk = rowRgb[o] < 247 || rowRgb[o + 1] < 247 || rowRgb[o + 2] < 247;
                inkDst[x] = isInk ? (byte)1 : (byte)0;
                if (isInk) last = x;
                hDst[x] = x - last <= DilateRadius ? (byte)1 : (byte)0;
            }
        }
        else
        {
            for (var x = 0; x < w; x++)
            {
                var o = x * 3;
                var isInk = rowRgb[o] > 8 || rowRgb[o + 1] > 8 || rowRgb[o + 2] > 8;
                inkDst[x] = isInk ? (byte)1 : (byte)0;
                if (isInk) last = x;
                hDst[x] = x - last <= DilateRadius ? (byte)1 : (byte)0;
            }
        }

        last = 1_000_000;
        for (var x = w - 1; x >= 0; x--)
        {
            if (inkDst[x] != 0) last = x;
            if (last - x <= DilateRadius) hDst[x] = 1;
        }
    }

    /// <summary>The outcome of a fit: the template, or why there is none yet.</summary>
    public sealed record FitResult(WatermarkTemplate? Template, int Found, int Flat, string? Reason);

    private const int FitTolerance = 2;

    /// <summary>The columns <see cref="Fit(IEnumerable{WatermarkColumnPage}, WatermarkSeed)"/> reads on a page of <see cref="WatermarkSeed.PageWidth"/>.</summary>
    public static (int Left, int Right) FitColumns(WatermarkSeed seed)
    {
        var left = seed.MarkX - Margin;
        left -= left & 1;
        left = Math.Max(0, left);
        var bw = Math.Min(seed.PageWidth, seed.MarkX + seed.MarkWidth + Margin) - left;
        var (finderLeft, finderRight) = WatermarkFinder.ColumnsFor(seed.PageWidth, seed.MarkX, seed.MarkWidth, FitTolerance);
        var copyLeft = Math.Max(0, left - FitTolerance - Shift);
        var copyRight = Math.Min(seed.PageWidth, left + bw + FitTolerance + Shift);
        return (Math.Min(finderLeft, copyLeft), Math.Max(finderRight, copyRight));
    }

    /// <summary>
    /// Finds the seed's stamp on every page and fits its template. <see cref="FitResult.Template"/> is
    /// null when too few copies sit on flat backgrounds of different brightness; more chapters may fix that.
    /// </summary>
    public static FitResult Fit(IEnumerable<WatermarkPage> pages, WatermarkSeed seed) =>
        FitCore(seed, scan =>
        {
            foreach (var page in pages)
            {
                if (page.Width != seed.PageWidth)
                {
                    continue;
                }

                scan(page.Rgb.AsSpan(), page.Width, page.Height, 0, page.Width);
            }
        });

    /// <summary>
    /// As <see cref="Fit(IEnumerable{WatermarkPage}, WatermarkSeed)"/>, scanning column-cropped native
    /// rasters covering <see cref="FitColumns"/> and disposing each page immediately after scanning it.
    /// </summary>
    public static FitResult Fit(IEnumerable<WatermarkColumnPage> pages, WatermarkSeed seed) =>
        FitCore(seed, scan =>
        {
            foreach (var page in pages)
            {
                using (page)
                {
                    if (page.Width != seed.PageWidth)
                    {
                        continue;
                    }

                    scan(page.Raster.Span, page.Width, page.Height, page.CropX, page.CropWidth);
                }
            }
        });

    private delegate void ScanPageAction(ReadOnlySpan<byte> rgb, int width, int height, int cropX, int cropWidth);

    private static FitResult FitCore(WatermarkSeed seed, Action<ScanPageAction> enumeratePages)
    {
        var finder = new WatermarkFinder(seed.OverWhite, seed.OverBlack, seed.MarkWidth, seed.MarkHeight, seed.PageWidth, seed.MarkX)
        {
            MinScore = 0.55f,
            Tolerance = FitTolerance,
        };
        var left = seed.MarkX - Margin;
        left -= left & 1;
        left = Math.Max(0, left);
        var bw = Math.Min(seed.PageWidth, seed.MarkX + seed.MarkWidth + Margin) - left;
        var bh = seed.MarkHeight + 2 * Margin;
        var mark = (X: seed.MarkX - left, Y: Margin, Width: seed.MarkWidth, Height: seed.MarkHeight);
        var (colLeft, colRight) = FitColumns(seed);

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
        enumeratePages((rgb, pageWidth, pageHeight, cropX, cropWidth) =>
        {
            if (cropX > colLeft || cropX + cropWidth < colRight)
            {
                throw new ArgumentException($"Columns {cropX} to {cropX + cropWidth} do not cover {colLeft} to {colRight}");
            }

            foreach (var hit in finder.Find(rgb, pageWidth, pageHeight, cropX, cropWidth))
            {
                found++;
                if (hit.Y < 0 || hit.Y + mark.Height > pageHeight || hit.X < 0 || hit.X + mark.Width > pageWidth)
                {
                    continue;
                }

                var copy = Copy.Of(rgb, pageWidth, pageHeight, cropX, cropWidth, hit.X - mark.X - e, hit.Y - mark.Y - e, ew, eh);
                if (PlaneBackground(copy, ew, eh, bigRing))
                {
                    flat.Add(copy);
                }
            }
        });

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
        var template = Regress(flat, bw, bh, left, mark, seed.PageWidth);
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
        public readonly byte[] Rgb;
        public readonly int Width, Left, Top, PageWidth, PageHeight;

        private Copy(byte[] rgb, int width, int left, int top, int pageWidth, int pageHeight)
        {
            Rgb = rgb;
            Width = width;
            Left = left;
            Top = top;
            PageWidth = pageWidth;
            PageHeight = pageHeight;
        }

        /// <summary>The background plane per channel: c0 + c1 x + c2 y.</summary>
        public double[] Plane { get; set; } = [];

        public float Luma { get; set; }
        public int Dx { get; set; }
        public int Dy { get; set; }

        public static Copy Of(
            ReadOnlySpan<byte> pageRgb, int pageWidth, int pageHeight, int cropX, int cropWidth,
            int left, int top, int width, int height)
        {
            var rgb = new byte[width * height * 3];
            for (var y = 0; y < height; y++)
            {
                var py = top + y;
                if (py < 0 || py >= pageHeight)
                {
                    continue;
                }

                int x0 = Math.Max(0, -left), x1 = Math.Min(width, pageWidth - left);
                if (x1 > x0)
                {
                    pageRgb.Slice((py * cropWidth + (left + x0 - cropX)) * 3, (x1 - x0) * 3)
                        .CopyTo(rgb.AsSpan((y * width + x0) * 3, (x1 - x0) * 3));
                }
            }

            return new Copy(rgb, width, left, top, pageWidth, pageHeight);
        }

        public bool Off(int x, int y)
        {
            int px = Left + x, py = Top + y;
            return py < 0 || py >= PageHeight || px < 0 || px >= PageWidth;
        }

        /// <summary>A channel of the page as seen, on the page only.</summary>
        public byte SeenOnPage(int x, int y, int c) => Rgb[(y * Width + x) * 3 + c];

        public float Under(int x, int y, int c) => UnderPlane(Plane, x, y, c);

        public static float UnderPlane(double[] plane, int x, int y, int c) =>
            (float)(plane[c * 3] + plane[c * 3 + 1] * x + plane[c * 3 + 2] * y);

        public float SeenLuma(int x, int y) =>
            Off(x, y) ? float.NaN : WatermarkMath.Luma(SeenOnPage(x, y, 0), SeenOnPage(x, y, 1), SeenOnPage(x, y, 2));

        public float UnderLuma(int x, int y) => WatermarkMath.Luma(Under(x, y, 0), Under(x, y, 1), Under(x, y, 2));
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
        var t = Regress(placed, bw, bh, 0, mark, 0);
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
    /// Evaluates each copy's bytes and background plane on the fly in small horizontal tiles so the copies
    /// are never expanded into full-float RGB/YUV/weight arrays simultaneously.
    /// </summary>
    private static WatermarkTemplate? Regress(
        List<Copy> flat, int w, int h, int left,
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

        var rgbs = new byte[m][];
        var planes = new double[m][];
        var copyW = new int[m];
        var offX = new int[m];
        var offY = new int[m];
        var copyLeft = new int[m];
        var copyTop = new int[m];
        var copyPageW = new int[m];
        var copyPageH = new int[m];
        for (var i = 0; i < m; i++)
        {
            var f = flat[i];
            rgbs[i] = f.Rgb;
            planes[i] = f.Plane;
            copyW[i] = f.Width;
            offX[i] = Shift + f.Dx;
            offY[i] = Shift + f.Dy;
            copyLeft[i] = f.Left;
            copyTop[i] = f.Top;
            copyPageW[i] = f.PageWidth;
            copyPageH[i] = f.PageHeight;
        }

        var ay = new float[n];
        var dy = new float[n];
        var noise = new float[n];
        var ks = new double[n];
        var ds = new double[n];

        const int block = 32;
        var ysBlock = new float[block * m];
        var ybBlock = new float[block * m];
        var validBlock = new byte[block * m];
        var wts = new float[m];

        for (var y = 0; y < h; y++)
        {
            for (var x0 = 0; x0 < w; x0 += block)
            {
                var bxLen = Math.Min(block, w - x0);
                for (var i = 0; i < m; i++)
                {
                    var cy = y + offY[i];
                    var py = copyTop[i] + cy;
                    if ((uint)py >= (uint)copyPageH[i])
                    {
                        for (var bx = 0; bx < bxLen; bx++)
                        {
                            validBlock[bx * m + i] = 0;
                        }

                        continue;
                    }

                    var rgb = rgbs[i];
                    var plane = planes[i];
                    double p0 = plane[0], p1 = plane[1], p2 = plane[2];
                    double p3 = plane[3], p4 = plane[4], p5 = plane[5];
                    double p6 = plane[6], p7 = plane[7], p8 = plane[8];
                    var rowOff = cy * copyW[i];
                    var ox = offX[i];
                    var cl = copyLeft[i];
                    var pw = copyPageW[i];
                    for (var bx = 0; bx < bxLen; bx++)
                    {
                        var cx = x0 + bx + ox;
                        var dstIdx = bx * m + i;
                        if ((uint)(cl + cx) >= (uint)pw)
                        {
                            validBlock[dstIdx] = 0;
                            continue;
                        }

                        var idx = (rowOff + cx) * 3;
                        ysBlock[dstIdx] = WatermarkMath.Luma(rgb[idx], rgb[idx + 1], rgb[idx + 2]);
                        var br = (float)(p0 + p1 * cx + p2 * cy);
                        var bg = (float)(p3 + p4 * cx + p5 * cy);
                        var bb = (float)(p6 + p7 * cx + p8 * cy);
                        ybBlock[dstIdx] = WatermarkMath.Luma(br, bg, bb);
                        validBlock[dstIdx] = 1;
                    }
                }

                for (var bx = 0; bx < bxLen; bx++)
                {
                    var p = y * w + x0 + bx;
                    var baseIdx = bx * m;
                    var anyValid = false;
                    for (var i = 0; i < m; i++)
                    {
                        if (validBlock[baseIdx + i] != 0)
                        {
                            wts[i] = sw[i];
                            anyValid = true;
                        }
                        else
                        {
                            wts[i] = 0;
                        }
                    }

                    if (!anyValid)
                    {
                        continue;
                    }

                    var ys = ysBlock.AsSpan(baseIdx, m);
                    var yb = ybBlock.AsSpan(baseIdx, m);
                    double k = 1, d = 0;
                    for (var it = 0; it < 6; it++)
                    {
                        double s = 0, mx = 0, my = 0;
                        for (var i = 0; i < m; i++)
                        {
                            var wt = wts[i];
                            if (wt == 0)
                            {
                                continue;
                            }

                            s += wt;
                            mx += wt * yb[i];
                            my += wt * ys[i];
                        }

                        mx /= s;
                        my /= s;
                        double sxy = 0, sxx = 0;
                        for (var i = 0; i < m; i++)
                        {
                            var wt = wts[i];
                            if (wt == 0)
                            {
                                continue;
                            }

                            var dx = yb[i] - mx;
                            sxy += wt * dx * (ys[i] - my);
                            sxx += wt * dx * dx;
                        }

                        k = sxy / Math.Max(1e-3, sxx);
                        d = my - k * mx;
                        for (var i = 0; i < m; i++)
                        {
                            if (wts[i] == 0)
                            {
                                continue;
                            }

                            var res = Math.Abs(ys[i] - (k * yb[i] + d));
                            wts[i] = sw[i] / (float)Math.Max(1, res / 4);
                        }
                    }

                    ks[p] = k;
                    ds[p] = d;
                    ay[p] = (float)Math.Clamp(1 - k, 0, 0.95);
                    dy[p] = (float)d;
                    double rs = 0, ws = 0;
                    for (var i = 0; i < m; i++)
                    {
                        var wt = wts[i];
                        if (wt == 0)
                        {
                            continue;
                        }

                        var res = ys[i] - (k * yb[i] + d);
                        rs += wt * res * res;
                        ws += wt;
                    }

                    noise[p] = (float)(Math.Sqrt(rs / Math.Max(ws, 1e-6)) / Math.Max(0.03, 1 - ay[p]));
                }
            }
        }

        var ac = WatermarkMath.Up2(WatermarkMath.Down2(ay, w, h, out var dw, out var dh), dw, dh, w, h);
        var du = new float[n];
        var dv = new float[n];
        var su = new double[w];
        var sv = new double[w];
        var swSum = new double[w];
        for (var y = 0; y < h; y++)
        {
            Array.Clear(su);
            Array.Clear(sv);
            Array.Clear(swSum);
            var rowBase = y * w;
            for (var i = 0; i < m; i++)
            {
                var cy = y + offY[i];
                var py = copyTop[i] + cy;
                if ((uint)py >= (uint)copyPageH[i])
                {
                    continue;
                }

                var ox = offX[i];
                var cl = copyLeft[i];
                var xStart = Math.Max(0, -cl - ox);
                var xEnd = Math.Min(w, copyPageW[i] - cl - ox);
                if (xStart >= xEnd)
                {
                    continue;
                }

                var rgb = rgbs[i];
                var plane = planes[i];
                double p0 = plane[0], p1 = plane[1], p2 = plane[2];
                double p3 = plane[3], p4 = plane[4], p5 = plane[5];
                double p6 = plane[6], p7 = plane[7], p8 = plane[8];
                var rowOff = cy * copyW[i];
                var swi = sw[i];
                for (var x = xStart; x < xEnd; x++)
                {
                    var cx = x + ox;
                    var idx = (rowOff + cx) * 3;
                    float sr = rgb[idx], sg = rgb[idx + 1], sb = rgb[idx + 2];
                    var br = (float)(p0 + p1 * cx + p2 * cy);
                    var bg = (float)(p3 + p4 * cx + p5 * cy);
                    var bb = (float)(p6 + p7 * cx + p8 * cy);
                    var p = rowBase + x;
                    var ys = WatermarkMath.Luma(sr, sg, sb);
                    var yb = WatermarkMath.Luma(br, bg, bb);
                    var res = Math.Abs(ys - (ks[p] * yb + ds[p]));
                    var wt = swi / (float)Math.Max(1, res / 4);
                    if (wt == 0)
                    {
                        continue;
                    }

                    var us = WatermarkMath.ChromaU(sr, sg, sb);
                    var vs = WatermarkMath.ChromaV(sr, sg, sb);
                    var ub = WatermarkMath.ChromaU(br, bg, bb);
                    var vb = WatermarkMath.ChromaV(br, bg, bb);
                    var oneMinusAc = 1 - ac[p];
                    su[x] += wt * (us - oneMinusAc * ub);
                    sv[x] += wt * (vs - oneMinusAc * vb);
                    swSum[x] += wt;
                }
            }

            for (var x = 0; x < w; x++)
            {
                var s = swSum[x];
                du[rowBase + x] = s > 0 ? (float)(su[x] / s) : 0;
                dv[rowBase + x] = s > 0 ? (float)(sv[x] / s) : 0;
            }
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
}
