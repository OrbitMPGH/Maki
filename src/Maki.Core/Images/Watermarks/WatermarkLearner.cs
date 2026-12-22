using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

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

    /// <summary>Rows of the vertical dilation window, as a ring.</summary>
    private const int RingRows = 8;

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

    /// <summary>Columns [<see cref="Start"/>, <see cref="End"/>) of one row, all of one dilated shape.</summary>
    internal struct Run
    {
        public int Start, End, Label;
    }

    /// <summary>
    /// Reusable per-row and per-band work arrays for discovery (a few hundred KB regardless of page height),
    /// grown only for a wider page or denser band. Whoever supplies the pages may <see cref="Release"/> them
    /// between pages, as before a long wait; the next page allocates them again.
    /// </summary>
    public sealed class Scratch
    {
        internal ulong[] Ink = [], Wide = [];
        internal Run[] PrevRuns = [], CurrRuns = [];
        internal int[] Parent = [];
        internal CompStats[] Stats = [];

        internal void HoldWidth(int width)
        {
            var words = (width + 63) >> 6;
            if (Ink.Length < words * RingRows)
            {
                Ink = new ulong[words * RingRows];
                Wide = new ulong[words * RingRows];
            }

            var runs = (width >> 1) + 1;
            if (PrevRuns.Length < runs)
            {
                PrevRuns = new Run[runs];
                CurrRuns = new Run[runs];
            }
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
            Ink = Wide = [];
            PrevRuns = CurrRuns = [];
            Parent = [];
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
        var nextInBucket = new List<int>();
        var buckets = new Dictionary<(int Bx, int Bw), (int Head, int Tail)>();
        foreach (var b in blobs)
        {
            var bx = b.X0 >> 2;
            var bw = (b.X1 - b.X0) >> 2;
            var bestIdx = int.MaxValue;
            for (var dw = -1; dw <= 1; dw++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (!buckets.TryGetValue((bx + dx, bw + dw), out var span))
                    {
                        continue;
                    }

                    for (var ci = span.Head; ci >= 0 && ci < bestIdx; ci = nextInBucket[ci])
                    {
                        if (Same(clusters[ci].Rep, b))
                        {
                            bestIdx = ci;
                            break;
                        }
                    }
                }
            }

            Cluster home;
            if (bestIdx == int.MaxValue)
            {
                var idx = clusters.Count;
                home = new Cluster { Rep = b };
                clusters.Add(home);
                nextInBucket.Add(-1);
                var key = (bx, bw);
                if (buckets.TryGetValue(key, out var span))
                {
                    nextInBucket[span.Tail] = idx;
                    buckets[key] = (span.Head, idx);
                }
                else
                {
                    buckets[key] = (idx, idx);
                }
            }
            else
            {
                home = clusters[bestIdx];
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
        var minN = w * h / 2;
        int ax0 = a.X0 - a.CropX, ay0 = a.Y0 - a.CropY;
        int bxBase = b.X0 - b.CropX, byBase = b.Y0 - b.CropY;
        var aCrop = a.Crop;
        var bCrop = b.Crop;
        int aW = a.CropW, bW = b.CropW, bH = b.CropH;

        for (var dy = -1; dy <= 1; dy++)
        {
            var yStart = Math.Max(0, -(byBase + dy));
            var yEnd = Math.Min(h, bH - (byBase + dy));
            if (yEnd <= yStart)
            {
                continue;
            }

            for (var dx = -1; dx <= 1; dx++)
            {
                var xStart = Math.Max(0, -(bxBase + dx));
                var xEnd = Math.Min(w, bW - (bxBase + dx));
                if (xEnd <= xStart)
                {
                    continue;
                }

                var n = (yEnd - yStart) * (xEnd - xStart);
                if (n <= minN)
                {
                    continue;
                }

                double sum = 0;
                var limit = 10.0 * n;
                for (var y = yStart; y < yEnd; y++)
                {
                    var aRow = (ay0 + y) * aW + ax0;
                    var bRow = (byBase + dy + y) * bW + (bxBase + dx);
                    for (var x = xStart; x < xEnd; x++)
                    {
                        sum += Math.Abs(aCrop[aRow + x] - bCrop[bRow + x]);
                    }

                    if (sum > limit)
                    {
                        break;
                    }
                }

                if (sum <= limit)
                {
                    return true;
                }
            }
        }

        return false;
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
    /// cut off from everything else by <see cref="DilateRadius"/> px of it. Streams row by row, one bit a
    /// pixel, joining the runs of each dilated row to the row above, so memory stays O(width + components).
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

        var labelCount = LabelBand(rgb, w, bandTop, bandH, white, scratch);
        FoldLabels(scratch.Parent, scratch.Stats, labelCount);
        EmitBlobs(rgb, w, h, bandTop, bandH, ownerY0Start, ownerY0End, index, chapter, white, scratch.Parent, scratch.Stats, labelCount, output);
    }

    /// <summary>
    /// Labels the band's dilated shapes row by row into <see cref="Scratch.Parent"/> and <see cref="Scratch.Stats"/>,
    /// recording each provisional label's grown rows and ink box. Returns how many labels were used, label 0 being the background.
    /// </summary>
    private static int LabelBand(ReadOnlySpan<byte> rgb, int w, int bandTop, int bandH, bool white, Scratch scratch)
    {
        scratch.HoldWidth(w);
        scratch.EnsureLabelCapacity(1024);

        var words = (w + 63) >> 6;
        var ink = scratch.Ink;
        var wide = scratch.Wide;
        Array.Clear(wide, 0, words * RingRows);

        var parent = scratch.Parent;
        var stats = scratch.Stats;
        parent[0] = 0;
        var labelCount = 1;
        var prev = scratch.PrevRuns;
        var curr = scratch.CurrRuns;
        var prevCount = 0;

        // The window at row y is rows y - 3 to y + 3, so three rows are read ahead.
        for (var y = -DilateRadius; y < bandH; y++)
        {
            var ahead = y + DilateRadius;
            var aheadWide = wide.AsSpan((ahead & (RingRows - 1)) * words, words);
            if (ahead < bandH)
            {
                var aheadInk = ink.AsSpan((ahead & (RingRows - 1)) * words, words);
                InkBits(rgb.Slice(ahead * w * 3, w * 3), w, white, aheadInk);
                DilateBits(aheadInk, w, aheadWide);
            }
            else
            {
                aheadWide.Clear();
            }

            // The row that just left the window: read four rows ago, about to be overwritten next.
            wide.AsSpan(((ahead + 1) & (RingRows - 1)) * words, words).Clear();
            if (y < 0)
            {
                continue;
            }

            var count = RowRuns(wide, words, w, curr);
            var inkRow = ink.AsSpan((y & (RingRows - 1)) * words, words);
            var above = 0;
            for (var i = 0; i < count; i++)
            {
                ref var run = ref curr[i];
                while (above < prevCount && prev[above].End <= run.Start)
                {
                    above++;
                }

                var label = 0;
                for (var k = above; k < prevCount && prev[k].Start < run.End; k++)
                {
                    var root = FindRoot(parent, prev[k].Label);
                    if (label == 0 || label == root)
                    {
                        label = root;
                    }
                    else if (label < root)
                    {
                        parent[root] = label;
                    }
                    else
                    {
                        parent[label] = root;
                        label = root;
                    }
                }

                if (label == 0)
                {
                    if (labelCount >= parent.Length)
                    {
                        scratch.EnsureLabelCapacity(labelCount + 1);
                        parent = scratch.Parent;
                        stats = scratch.Stats;
                    }

                    label = labelCount++;
                    parent[label] = label;
                    stats[label] = new CompStats { GrownY0 = y, GrownY1 = y, FirstInkPos = long.MaxValue };
                }

                run.Label = label;
                ref var st = ref stats[label];
                st.GrownY1 = y;
                AddInk(ref st, inkRow, run.Start, run.End, bandTop + y, w);
            }

            (prev, curr) = (curr, prev);
            prevCount = count;
        }

        return labelCount;
    }

    /// <summary>Counts the ink of one run into its shape.</summary>
    private static void AddInk(ref CompStats st, ReadOnlySpan<ulong> ink, int start, int end, int fullY, int w)
    {
        int first = -1, last = -1, count = 0;
        int from = start >> 6, to = (end - 1) >> 6;
        for (var i = from; i <= to; i++)
        {
            var bits = ink[i];
            if (i == from)
            {
                bits &= ulong.MaxValue << (start & 63);
            }

            if (i == to)
            {
                bits &= ulong.MaxValue >> (63 - ((end - 1) & 63));
            }

            if (bits == 0)
            {
                continue;
            }

            if (first < 0)
            {
                first = (i << 6) + BitOperations.TrailingZeroCount(bits);
            }

            last = (i << 6) + 63 - BitOperations.LeadingZeroCount(bits);
            count += BitOperations.PopCount(bits);
        }

        if (count == 0)
        {
            return;
        }

        if (st.Count == 0)
        {
            st.X0 = first;
            st.X1 = last;
            st.Y0 = fullY;
            st.FirstInkPos = (long)fullY * w + first;
        }
        else
        {
            st.X0 = Math.Min(st.X0, first);
            st.X1 = Math.Max(st.X1, last);
        }

        st.Y1 = fullY;
        st.Count += count;
    }

    /// <summary>The runs of set columns over all rows of the window, left to right.</summary>
    private static int RowRuns(ulong[] wide, int words, int w, Run[] runs)
    {
        var count = 0;
        var open = -1;
        for (var i = 0; i < words; i++)
        {
            var bits = 0UL;
            for (var r = 0; r < RingRows; r++)
            {
                bits |= wide[r * words + i];
            }

            var at = 0;
            while (at < 64)
            {
                var rest = (open < 0 ? bits : ~bits) >> at;
                if (rest == 0)
                {
                    break;
                }

                at += BitOperations.TrailingZeroCount(rest);
                if (open < 0)
                {
                    open = (i << 6) + at;
                }
                else
                {
                    runs[count++] = new Run { Start = open, End = (i << 6) + at };
                    open = -1;
                }
            }
        }

        if (open >= 0)
        {
            runs[count++] = new Run { Start = open, End = w };
        }

        return count;
    }

    private static int FindRoot(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }

        return i;
    }

    /// <summary>Folds every provisional label's stats into its root component.</summary>
    private static void FoldLabels(int[] parent, CompStats[] stats, int labelCount)
    {
        for (var i = 1; i < labelCount; i++)
        {
            if (parent[i] == i)
            {
                continue;
            }

            var root = FindRoot(parent, i);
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
    }

    /// <summary>
    /// Adds each root component that is a stamp-sized shape owned by this band to <paramref name="output"/>,
    /// with the luma of its box and a 2 px margin.
    /// </summary>
    private static void EmitBlobs(
        ReadOnlySpan<byte> rgb, int w, int h, int bandTop, int bandH,
        int ownerY0Start, int ownerY0End, int index, int chapter, bool white,
        int[] parent, CompStats[] stats, int labelCount, List<(long Pos, Blob Blob)> output)
    {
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

    /// <summary>One bit a column: whether the pixel is not background, meaning any channel under 247 (white) or over 8 (black).</summary>
    private static void InkBits(ReadOnlySpan<byte> rowRgb, int w, bool white, Span<ulong> ink)
    {
        ink.Clear();
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref var src = ref MemoryMarshal.GetReference(rowRgb);
            var bright = Vector128.Create((byte)247);
            var dark = Vector128.Create((byte)8);
            for (; x <= w - 16; x += 16)
            {
                var a = Vector128.LoadUnsafe(ref src, (nuint)(x * 3));
                var b = Vector128.LoadUnsafe(ref src, (nuint)(x * 3 + 16));
                var c = Vector128.LoadUnsafe(ref src, (nuint)(x * 3 + 32));
                if (white)
                {
                    a = Vector128.LessThan(a, bright);
                    b = Vector128.LessThan(b, bright);
                    c = Vector128.LessThan(c, bright);
                }
                else
                {
                    a = Vector128.GreaterThan(a, dark);
                    b = Vector128.GreaterThan(b, dark);
                    c = Vector128.GreaterThan(c, dark);
                }

                // Each line gathers one channel of the 16 pixels; an index of 255 gives 0.
                var any =
                    Vector128.Shuffle(a, Vector128.Create((byte)0, 3, 6, 9, 12, 15, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255)) |
                    Vector128.Shuffle(b, Vector128.Create((byte)255, 255, 255, 255, 255, 255, 2, 5, 8, 11, 14, 255, 255, 255, 255, 255)) |
                    Vector128.Shuffle(c, Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 1, 4, 7, 10, 13)) |
                    Vector128.Shuffle(a, Vector128.Create((byte)1, 4, 7, 10, 13, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255)) |
                    Vector128.Shuffle(b, Vector128.Create((byte)255, 255, 255, 255, 255, 0, 3, 6, 9, 12, 15, 255, 255, 255, 255, 255)) |
                    Vector128.Shuffle(c, Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 2, 5, 8, 11, 14)) |
                    Vector128.Shuffle(a, Vector128.Create((byte)2, 5, 8, 11, 14, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255)) |
                    Vector128.Shuffle(b, Vector128.Create((byte)255, 255, 255, 255, 255, 1, 4, 7, 10, 13, 255, 255, 255, 255, 255, 255)) |
                    Vector128.Shuffle(c, Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0, 3, 6, 9, 12, 15));
                ink[x >> 6] |= (ulong)any.ExtractMostSignificantBits() << (x & 63);
            }
        }

        for (; x < w; x++)
        {
            byte r = rowRgb[x * 3], g = rowRgb[x * 3 + 1], b = rowRgb[x * 3 + 2];
            if (white ? r < 247 || g < 247 || b < 247 : r > 8 || g > 8 || b > 8)
            {
                ink[x >> 6] |= 1UL << (x & 63);
            }
        }
    }

    /// <summary>Sets every column within <see cref="DilateRadius"/> of a set one.</summary>
    private static void DilateBits(ReadOnlySpan<ulong> ink, int w, Span<ulong> wide)
    {
        for (var i = 0; i < ink.Length; i++)
        {
            var bits = ink[i];
            var before = i > 0 ? ink[i - 1] : 0;
            var after = i + 1 < ink.Length ? ink[i + 1] : 0;
            wide[i] = bits
                | (bits << 1) | (bits << 2) | (bits << 3) | (before >> 63) | (before >> 62) | (before >> 61)
                | (bits >> 1) | (bits >> 2) | (bits >> 3) | (after << 63) | (after << 62) | (after << 61);
        }

        if ((w & 63) != 0)
        {
            wide[ink.Length - 1] &= ulong.MaxValue >> (64 - (w & 63));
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
        Fit(pages, [seed])[0];

    /// <summary>
    /// Fits multiple seeds of the same <see cref="WatermarkSeed.PageWidth"/> in a single pass over
    /// column-cropped native rasters covering the union of their <see cref="FitColumns"/>, so sample
    /// pages are decoded once instead of once per seed.
    /// </summary>
    public static List<FitResult> Fit(IEnumerable<WatermarkColumnPage> pages, IReadOnlyList<WatermarkSeed> seeds)
    {
        if (seeds.Count == 0)
        {
            return [];
        }

        var pageWidth = seeds[0].PageWidth;
        for (var i = 1; i < seeds.Count; i++)
        {
            if (seeds[i].PageWidth != pageWidth)
            {
                throw new ArgumentException("All seeds must share the same PageWidth.", nameof(seeds));
            }
        }

        return FitCoreMany(seeds, scan =>
        {
            foreach (var page in pages)
            {
                using (page)
                {
                    if (page.Width != pageWidth)
                    {
                        continue;
                    }

                    scan(page.Raster.Span, page.Width, page.Height, page.CropX, page.CropWidth);
                }
            }
        });
    }

    private delegate void ScanPageAction(ReadOnlySpan<byte> rgb, int width, int height, int cropX, int cropWidth);

    private sealed class SeedFitState
    {
        public required WatermarkSeed Seed;
        public required WatermarkFinder Finder;
        public required int Left, Bw, Bh, Ew, Eh, ColLeft, ColRight;
        public required (int X, int Y, int Width, int Height) Mark;
        public required bool[] BigRing;
        public int Found;
        public List<Copy> Flat = [];
    }

    private static FitResult FitCore(WatermarkSeed seed, Action<ScanPageAction> enumeratePages) =>
        FitCoreMany([seed], enumeratePages)[0];

    private static List<FitResult> FitCoreMany(IReadOnlyList<WatermarkSeed> seeds, Action<ScanPageAction> enumeratePages)
    {
        const int e = Shift;
        var states = new SeedFitState[seeds.Count];
        for (var i = 0; i < seeds.Count; i++)
        {
            var seed = seeds[i];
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

            int ew = bw + 2 * e, eh = bh + 2 * e;
            var bigRing = new bool[ew * eh];
            for (var y = 0; y < bh; y++)
            {
                Array.Copy(ring, y * bw, bigRing, (y + e) * ew + e, bw);
            }

            states[i] = new SeedFitState
            {
                Seed = seed, Finder = finder, Left = left, Bw = bw, Bh = bh, Ew = ew, Eh = eh,
                ColLeft = colLeft, ColRight = colRight, Mark = mark, BigRing = bigRing,
            };
        }

        enumeratePages((rgb, pageWidth, pageHeight, cropX, cropWidth) =>
        {
            for (var i = 0; i < states.Length; i++)
            {
                var st = states[i];
                if (cropX > st.ColLeft || cropX + cropWidth < st.ColRight)
                {
                    throw new ArgumentException($"Columns {cropX} to {cropX + cropWidth} do not cover {st.ColLeft} to {st.ColRight}");
                }

                foreach (var hit in st.Finder.Find(rgb, pageWidth, pageHeight, cropX, cropWidth))
                {
                    st.Found++;
                    if (hit.Y < 0 || hit.Y + st.Mark.Height > pageHeight || hit.X < 0 || hit.X + st.Mark.Width > pageWidth)
                    {
                        continue;
                    }

                    var copy = Copy.Of(rgb, pageWidth, pageHeight, cropX, cropWidth, hit.X - st.Mark.X - e, hit.Y - st.Mark.Y - e, st.Ew, st.Eh);
                    if (PlaneBackground(copy, st.Ew, st.Eh, st.BigRing))
                    {
                        st.Flat.Add(copy);
                    }
                }
            }
        });

        var results = new FitResult[states.Length];
        // Drop finder/ring buffers before regression, and process largest copy list first to free it sooner.
        for (var i = 0; i < states.Length; i++)
        {
            states[i].Finder = null!;
            states[i].BigRing = [];
        }

        var order = Enumerable.Range(0, states.Length).OrderByDescending(i => states[i].Flat.Count).ToArray();
        foreach (var i in order)
        {
            var st = states[i];
            var flat = st.Flat;
            st.Flat = [];
            if (flat.Count < MinFitInstances)
            {
                results[i] = new FitResult(null, st.Found, flat.Count, "too few copies on a flat background");
                continue;
            }

            var lumas = flat.Select(f => f.Luma).Order().ToArray();
            var spread = lumas[(int)(lumas.Length * 0.9)] - lumas[(int)(lumas.Length * 0.1)];
            if (lumas.Count(l => l < 128) < 3 || lumas.Count(l => l >= 128) < 3 || spread < 60)
            {
                results[i] = new FitResult(null, st.Found, flat.Count, "copies only seen over one brightness");
                continue;
            }

            if (flat.Count > MaxInstances)
            {
                flat = Balance(flat, MaxInstances);
            }

            Align(flat, st.Bw, st.Bh, st.Mark);
            var kept = flat.Count;
            var template = Regress(flat, st.Bw, st.Bh, st.Left, st.Mark, st.Seed.PageWidth);
            results[i] = template is null
                ? new FitResult(null, st.Found, kept, "the fit did not explain the copies")
                : new FitResult(template, st.Found, kept, null);
        }

        return [.. results];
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
    private static unsafe void Align(List<Copy> flat, int bw, int bh, (int X, int Y, int Width, int Height) mark)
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
        var col = new List<float>(reference.Count);
        var colB = new List<float>(reference.Count);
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

        var refSet = new HashSet<Copy>(reference);
        var refLuma = Median(reference.Select(f => f.Luma).ToList());
        var far = flat.Where(f => !refSet.Contains(f) && Math.Abs(f.Luma - refLuma) >= 80).ToList();
        int ew = bw + 2 * Shift, eh = bh + 2 * Shift;
        var seenBuf = new float[ew * eh];
        var underBuf = new float[ew * eh];
        var a = new float[bw * bh];
        var useAvx = Avx.IsSupported;
        var vOne = Vector256.Create(1f);

        fixed (float* pRefY = refY)
        fixed (float* pRefB = refB)
        fixed (float* pSeen = seenBuf)
        fixed (float* pUnder = underBuf)
        fixed (float* pA = a)
        {
            foreach (var f in far)
            {
                FillSeenUnder(f, ew, eh, seenBuf, underBuf);
                var best = (Dx: f.Dx, Dy: f.Dy, Tv: double.MaxValue);
                for (var dy = -Shift; dy <= Shift; dy++)
                {
                    for (var dx = -Shift; dx <= Shift; dx++)
                    {
                        var ox = Shift + dx;
                        var oy = Shift + dy;
                        for (var y = y0; y < y1; y++)
                        {
                            var pRow = y * bw;
                            var cRow = (y + oy) * ew + ox;
                            var x = x0;
                            if (useAvx)
                            {
                                var vecEnd = x1 - Vector256<float>.Count;
                                for (; x <= vecEnd; x += Vector256<float>.Count)
                                {
                                    var p = pRow + x;
                                    var c = cRow + x;
                                    var num = Avx.Subtract(Avx.LoadVector256(pRefY + p), Avx.LoadVector256(pSeen + c));
                                    var den = Avx.Subtract(Avx.LoadVector256(pRefB + p), Avx.LoadVector256(pUnder + c));
                                    Avx.Store(pA + p, Avx.Subtract(vOne, Avx.Divide(num, den)));
                                }
                            }

                            for (; x < x1; x++)
                            {
                                var p = pRow + x;
                                var c = cRow + x;
                                pA[p] = 1f - (pRefY[p] - pSeen[c]) / (pRefB[p] - pUnder[c]);
                            }
                        }

                        double tv = 0;
                        var n = 0;
                        var vTv = Vector256<double>.Zero;
                        for (var y = y0; y < y1 - 1; y++)
                        {
                            var pRow = y * bw;
                            var x = x0;
                            if (useAvx)
                            {
                                var vecEnd = x1 - 1 - Vector256<float>.Count;
                                for (; x <= vecEnd; x += Vector256<float>.Count)
                                {
                                    var p = pRow + x;
                                    var cur = Avx.LoadVector256(pA + p);
                                    var ax = Vector256.Abs(Avx.Subtract(cur, Avx.LoadVector256(pA + p + 1)));
                                    var ay = Vector256.Abs(Avx.Subtract(cur, Avx.LoadVector256(pA + p + bw)));
                                    var valid = Avx.And(
                                        Avx.Compare(ax, ax, FloatComparisonMode.OrderedEqualNonSignaling),
                                        Avx.Compare(ay, ay, FloatComparisonMode.OrderedEqualNonSignaling));
                                    var mask = Avx.MoveMask(valid);
                                    if (mask != 0)
                                    {
                                        var sum = Avx.And(Avx.Add(ax, ay), valid);
                                        vTv = Avx.Add(vTv, Avx.ConvertToVector256Double(sum.GetLower()));
                                        vTv = Avx.Add(vTv, Avx.ConvertToVector256Double(sum.GetUpper()));
                                        n += System.Numerics.BitOperations.PopCount((uint)mask);
                                    }
                                }
                            }

                            for (; x < x1 - 1; x++)
                            {
                                var p = pRow + x;
                                float ax = MathF.Abs(pA[p] - pA[p + 1]), ay = MathF.Abs(pA[p] - pA[p + bw]);
                                if (!float.IsNaN(ax) && !float.IsNaN(ay))
                                {
                                    tv += ax + ay;
                                    n++;
                                }
                            }
                        }

                        tv += Vector256.Sum(vTv);
                        if (n > 0 && tv / n < best.Tv)
                        {
                            best = (dx, dy, tv / n);
                        }
                    }
                }

                f.Dx = best.Dx;
                f.Dy = best.Dy;
            }
        }

        var farSet = new HashSet<Copy>(far);
        var rest = flat.Where(f => !refSet.Contains(f) && !farSet.Contains(f)).ToList();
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
            FillSeenUnder(f, ew, eh, seenBuf, underBuf);
            var best = (Dx: f.Dx, Dy: f.Dy, Err: double.MaxValue);
            for (var dy = -Shift; dy <= Shift; dy++)
            {
                for (var dx = -Shift; dx <= Shift; dx++)
                {
                    var err = Misfit(t, seenBuf, underBuf, ew, dx + Shift, dy + Shift);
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

    private static void FillSeenUnder(Copy f, int ew, int eh, float[] seen, float[] under)
    {
        var rgb = f.Rgb;
        var plane = f.Plane;
        double p0 = plane[0], p1 = plane[1], p2 = plane[2];
        double p3 = plane[3], p4 = plane[4], p5 = plane[5];
        double p6 = plane[6], p7 = plane[7], p8 = plane[8];
        int copyW = f.Width, left = f.Left, top = f.Top, pw = f.PageWidth, ph = f.PageHeight;

        for (var cy = 0; cy < eh; cy++)
        {
            var dstRow = cy * ew;
            if ((uint)(top + cy) >= (uint)ph)
            {
                Array.Fill(seen, float.NaN, dstRow, ew);
                continue;
            }

            var rowOff = cy * copyW;
            var xStart = Math.Max(0, -left);
            var xEnd = Math.Min(ew, pw - left);
            for (var cx = 0; cx < xStart; cx++)
            {
                seen[dstRow + cx] = float.NaN;
            }

            for (var cx = xStart; cx < xEnd; cx++)
            {
                var idx = (rowOff + cx) * 3;
                seen[dstRow + cx] = WatermarkMath.Luma(rgb[idx], rgb[idx + 1], rgb[idx + 2]);
                var br = (float)(p0 + p1 * cx + p2 * cy);
                var bg = (float)(p3 + p4 * cx + p5 * cy);
                var bb = (float)(p6 + p7 * cx + p8 * cy);
                under[dstRow + cx] = WatermarkMath.Luma(br, bg, bb);
            }

            for (var cx = xEnd; cx < ew; cx++)
            {
                seen[dstRow + cx] = float.NaN;
            }
        }
    }

    private static float Median(List<float> v)
    {
        v.Sort();
        return v[v.Count / 2];
    }

    /// <summary>How badly the template explains a copy placed at (<paramref name="x0"/>, <paramref name="y0"/>) in its padded crop: mean absolute luma error over the stamp.</summary>
    private static double Misfit(WatermarkTemplate t, float[] seenBuf, float[] underBuf, int ew, int x0, int y0)
    {
        double err = 0;
        var n = 0;
        var support = t.Support;
        var ay = t.AY;
        var dy = t.DY;
        int tw = t.Width, th = t.Height;
        for (var y = 0; y < th; y++)
        {
            var tRow = y * tw;
            var cRow = (y0 + y) * ew + x0;
            for (var x = 0; x < tw; x++)
            {
                var p = tRow + x;
                if (!support[p])
                {
                    continue;
                }

                var seen = seenBuf[cRow + x];
                if (float.IsNaN(seen))
                {
                    continue;
                }

                var under = underBuf[cRow + x];
                err += MathF.Abs(seen - ((1f - ay[p]) * under + dy[p]));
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

        var useAvx = Avx.IsSupported;

        // Single-threaded 4-pixel Vector256<double> tiles iterate i = 0..m-1 in exact serial order
        // without FMA, keeping every float output bit-identical while staying within the background
        // single-thread CPU budget and using ~31 KB of scratch (vs ~172 KB previously).
        var ys4 = new float[4 * m];
        var yb4 = new float[4 * m];
        var wts4 = new float[4 * m];
        var valid4 = new byte[4 * m];
        for (var y = 0; y < h; y++)
        {
            RegressLumaRow(
                y, w, m, useAvx, sw, rgbs, planes, copyW, offX, offY, copyLeft, copyTop, copyPageW, copyPageH,
                ys4, yb4, wts4, valid4, ay, dy, noise, ks, ds);
        }

        var ac = WatermarkMath.Up2(WatermarkMath.Down2(ay, w, h, out var dw, out var dh), dw, dh, w, h);
        var du = new float[n];
        var dv = new float[n];
        var su = new double[w];
        var sv = new double[w];
        var swSum = new double[w];
        for (var y = 0; y < h; y++)
        {
            RegressChromaRow(
                y, w, m, useAvx, sw, rgbs, planes, copyW, offX, offY, copyLeft, copyTop, copyPageW, copyPageH,
                ks, ds, ac, su, sv, swSum, du, dv);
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

    private static unsafe void RegressLumaRow(
        int y, int w, int m, bool useAvx, float[] sw, byte[][] rgbs, double[][] planes,
        int[] copyW, int[] offX, int[] offY, int[] copyLeft, int[] copyTop, int[] copyPageW, int[] copyPageH,
        float[] ys4, float[] yb4, float[] wts4, byte[] valid4,
        float[] ay, float[] dy, float[] noise, double[] ks, double[] ds)
    {
        var rowBase = y * w;
        var vYr = Vector128.Create(WatermarkMath.Yr);
        var vYg = Vector128.Create(WatermarkMath.Yg);
        var vYb = Vector128.Create(WatermarkMath.Yb);
        var v16 = Vector128.Create(16f);
        var vZeroF = Vector128<float>.Zero;
        var vZeroD = Vector256<double>.Zero;
        var vOneD = Vector256.Create(1.0);
        var vFourD = Vector256.Create(4.0);
        var vMinSxx = Vector256.Create(1e-3);
        var vOffsets = Vector256.Create(0.0, 1.0, 2.0, 3.0);

        fixed (float* pYs = ys4)
        fixed (float* pYb = yb4)
        fixed (float* pWts = wts4)
        {
            var x0 = 0;
            if (useAvx)
            {
                for (; x0 + 4 <= w; x0 += 4)
                {
                    var validLanes = 0;
                    for (var i = 0; i < m; i++)
                    {
                        var dst = i * 4;
                        var cy = y + offY[i];
                        var py = copyTop[i] + cy;
                        if ((uint)py >= (uint)copyPageH[i])
                        {
                            Sse.Store(pYs + dst, vZeroF);
                            Sse.Store(pYb + dst, vZeroF);
                            Sse.Store(pWts + dst, vZeroF);
                            continue;
                        }

                        var rgb = rgbs[i];
                        var plane = planes[i];
                        double p0 = plane[0], p1 = plane[1], p2 = plane[2];
                        double p3 = plane[3], p4 = plane[4], p5 = plane[5];
                        double p6 = plane[6], p7 = plane[7], p8 = plane[8];
                        var rowOff = cy * copyW[i];
                        var cx0 = x0 + offX[i];
                        var cl = copyLeft[i];
                        var pw = copyPageW[i];
                        var swi = sw[i];

                        if ((uint)(cl + cx0) < (uint)pw && (uint)(cl + cx0 + 3) < (uint)pw)
                        {
                            var baseIdx = (rowOff + cx0) * 3;
                            var sr = Vector128.Create((float)rgb[baseIdx], rgb[baseIdx + 3], rgb[baseIdx + 6], rgb[baseIdx + 9]);
                            var sg = Vector128.Create((float)rgb[baseIdx + 1], rgb[baseIdx + 4], rgb[baseIdx + 7], rgb[baseIdx + 10]);
                            var sb = Vector128.Create((float)rgb[baseIdx + 2], rgb[baseIdx + 5], rgb[baseIdx + 8], rgb[baseIdx + 11]);
                            var vYsVec = Sse.Add(Sse.Add(Sse.Add(Sse.Multiply(vYr, sr), Sse.Multiply(vYg, sg)), Sse.Multiply(vYb, sb)), v16);

                            var vCx = Avx.Add(Vector256.Create((double)cx0), vOffsets);
                            var br = Avx.ConvertToVector128Single(Avx.Add(Avx.Add(Vector256.Create(p0), Avx.Multiply(Vector256.Create(p1), vCx)), Vector256.Create(p2 * cy)));
                            var bg = Avx.ConvertToVector128Single(Avx.Add(Avx.Add(Vector256.Create(p3), Avx.Multiply(Vector256.Create(p4), vCx)), Vector256.Create(p5 * cy)));
                            var bb = Avx.ConvertToVector128Single(Avx.Add(Avx.Add(Vector256.Create(p6), Avx.Multiply(Vector256.Create(p7), vCx)), Vector256.Create(p8 * cy)));
                            var vYbVec = Sse.Add(Sse.Add(Sse.Add(Sse.Multiply(vYr, br), Sse.Multiply(vYg, bg)), Sse.Multiply(vYb, bb)), v16);

                            Sse.Store(pYs + dst, vYsVec);
                            Sse.Store(pYb + dst, vYbVec);
                            Sse.Store(pWts + dst, Vector128.Create(swi));
                            validLanes = 0xF;
                        }
                        else
                        {
                            for (var lane = 0; lane < 4; lane++)
                            {
                                var cx = cx0 + lane;
                                if ((uint)(cl + cx) >= (uint)pw)
                                {
                                    pYs[dst + lane] = 0;
                                    pYb[dst + lane] = 0;
                                    pWts[dst + lane] = 0;
                                    continue;
                                }

                                var idx = (rowOff + cx) * 3;
                                pYs[dst + lane] = WatermarkMath.Luma(rgb[idx], rgb[idx + 1], rgb[idx + 2]);
                                var br = (float)(p0 + p1 * cx + p2 * cy);
                                var bg = (float)(p3 + p4 * cx + p5 * cy);
                                var bb = (float)(p6 + p7 * cx + p8 * cy);
                                pYb[dst + lane] = WatermarkMath.Luma(br, bg, bb);
                                pWts[dst + lane] = swi;
                                validLanes |= 1 << lane;
                            }
                        }
                    }

                    if (validLanes == 0)
                    {
                        continue;
                    }

                    var vK = vOneD;
                    var vD = vZeroD;
                    for (var it = 0; it < 6; it++)
                    {
                        var vS = vZeroD;
                        var vMx = vZeroD;
                        var vMy = vZeroD;
                        for (var i = 0; i < m; i++)
                        {
                            var off = i * 4;
                            var vWtF = Sse.LoadVector128(pWts + off);
                            var vYbF = Sse.LoadVector128(pYb + off);
                            var vYsF = Sse.LoadVector128(pYs + off);
                            vS = Avx.Add(vS, Avx.ConvertToVector256Double(vWtF));
                            vMx = Avx.Add(vMx, Avx.ConvertToVector256Double(Sse.Multiply(vWtF, vYbF)));
                            vMy = Avx.Add(vMy, Avx.ConvertToVector256Double(Sse.Multiply(vWtF, vYsF)));
                        }

                        vMx = Avx.Divide(vMx, vS);
                        vMy = Avx.Divide(vMy, vS);

                        var vSxy = vZeroD;
                        var vSxx = vZeroD;
                        for (var i = 0; i < m; i++)
                        {
                            var off = i * 4;
                            var vWt = Avx.ConvertToVector256Double(Sse.LoadVector128(pWts + off));
                            var nzMask = Avx.Compare(vWt, vZeroD, FloatComparisonMode.OrderedNotEqualNonSignaling);
                            var vYbD = Avx.ConvertToVector256Double(Sse.LoadVector128(pYb + off));
                            var vYsD = Avx.ConvertToVector256Double(Sse.LoadVector128(pYs + off));
                            var vDx = Avx.Subtract(vYbD, vMx);
                            var vWtDx = Avx.Multiply(vWt, vDx);
                            vSxy = Avx.Add(vSxy, Avx.And(Avx.Multiply(vWtDx, Avx.Subtract(vYsD, vMy)), nzMask));
                            vSxx = Avx.Add(vSxx, Avx.And(Avx.Multiply(vWtDx, vDx), nzMask));
                        }

                        vK = Avx.Divide(vSxy, Avx.Max(vMinSxx, vSxx));
                        vD = Avx.Subtract(vMy, Avx.Multiply(vK, vMx));

                        for (var i = 0; i < m; i++)
                        {
                            var off = i * 4;
                            var vWtF = Sse.LoadVector128(pWts + off);
                            var nzMaskF = Sse.CompareNotEqual(vWtF, vZeroF);
                            var vYbD = Avx.ConvertToVector256Double(Sse.LoadVector128(pYb + off));
                            var vYsD = Avx.ConvertToVector256Double(Sse.LoadVector128(pYs + off));
                            var vRes = Vector256.Abs(Avx.Subtract(vYsD, Avx.Add(Avx.Multiply(vK, vYbD), vD)));
                            var vDenF = Avx.ConvertToVector128Single(Avx.Max(vOneD, Avx.Divide(vRes, vFourD)));
                            var vNewWt = Sse.Divide(Vector128.Create(sw[i]), vDenF);
                            Sse.Store(pWts + off, Sse.And(vNewWt, nzMaskF));
                        }
                    }

                    var vRs = vZeroD;
                    var vWs = vZeroD;
                    for (var i = 0; i < m; i++)
                    {
                        var off = i * 4;
                        var vWt = Avx.ConvertToVector256Double(Sse.LoadVector128(pWts + off));
                        var nzMask = Avx.Compare(vWt, vZeroD, FloatComparisonMode.OrderedNotEqualNonSignaling);
                        var vYbD = Avx.ConvertToVector256Double(Sse.LoadVector128(pYb + off));
                        var vYsD = Avx.ConvertToVector256Double(Sse.LoadVector128(pYs + off));
                        var vRes = Avx.Subtract(vYsD, Avx.Add(Avx.Multiply(vK, vYbD), vD));
                        vRs = Avx.Add(vRs, Avx.And(Avx.Multiply(Avx.Multiply(vWt, vRes), vRes), nzMask));
                        vWs = Avx.Add(vWs, vWt);
                    }

                    for (var lane = 0; lane < 4; lane++)
                    {
                        if ((validLanes & (1 << lane)) == 0)
                        {
                            continue;
                        }

                        var p = rowBase + x0 + lane;
                        var kv = vK.GetElement(lane);
                        var dv = vD.GetElement(lane);
                        ks[p] = kv;
                        ds[p] = dv;
                        var ayv = (float)Math.Clamp(1 - kv, 0, 0.95);
                        ay[p] = ayv;
                        dy[p] = (float)dv;
                        noise[p] = (float)(Math.Sqrt(vRs.GetElement(lane) / Math.Max(vWs.GetElement(lane), 1e-6)) / Math.Max(0.03, 1 - ayv));
                    }
                }
            }

            // Scalar tail for remaining columns (or non-AVX fallback)
            for (; x0 < w; x0++)
            {
                var p = rowBase + x0;
                var anyValid = false;
                for (var i = 0; i < m; i++)
                {
                    var cy = y + offY[i];
                    var py = copyTop[i] + cy;
                    var cx = x0 + offX[i];
                    if ((uint)py >= (uint)copyPageH[i] || (uint)(copyLeft[i] + cx) >= (uint)copyPageW[i])
                    {
                        valid4[i] = 0;
                        wts4[i] = 0;
                        continue;
                    }

                    var rgb = rgbs[i];
                    var plane = planes[i];
                    var idx = (cy * copyW[i] + cx) * 3;
                    ys4[i] = WatermarkMath.Luma(rgb[idx], rgb[idx + 1], rgb[idx + 2]);
                    var br = (float)(plane[0] + plane[1] * cx + plane[2] * cy);
                    var bg = (float)(plane[3] + plane[4] * cx + plane[5] * cy);
                    var bb = (float)(plane[6] + plane[7] * cx + plane[8] * cy);
                    yb4[i] = WatermarkMath.Luma(br, bg, bb);
                    valid4[i] = 1;
                    wts4[i] = sw[i];
                    anyValid = true;
                }

                if (!anyValid)
                {
                    continue;
                }

                double k = 1, d = 0;
                for (var it = 0; it < 6; it++)
                {
                    double s = 0, mx = 0, my = 0;
                    for (var i = 0; i < m; i++)
                    {
                        var wt = wts4[i];
                        if (wt == 0) continue;
                        s += wt;
                        mx += wt * yb4[i];
                        my += wt * ys4[i];
                    }

                    mx /= s;
                    my /= s;
                    double sxy = 0, sxx = 0;
                    for (var i = 0; i < m; i++)
                    {
                        var wt = wts4[i];
                        if (wt == 0) continue;
                        var dxv = yb4[i] - mx;
                        sxy += wt * dxv * (ys4[i] - my);
                        sxx += wt * dxv * dxv;
                    }

                    k = sxy / Math.Max(1e-3, sxx);
                    d = my - k * mx;
                    for (var i = 0; i < m; i++)
                    {
                        if (wts4[i] == 0) continue;
                        var res = Math.Abs(ys4[i] - (k * yb4[i] + d));
                        wts4[i] = sw[i] / (float)Math.Max(1, res / 4);
                    }
                }

                ks[p] = k;
                ds[p] = d;
                ay[p] = (float)Math.Clamp(1 - k, 0, 0.95);
                dy[p] = (float)d;
                double rs = 0, ws = 0;
                for (var i = 0; i < m; i++)
                {
                    var wt = wts4[i];
                    if (wt == 0) continue;
                    var res = ys4[i] - (k * yb4[i] + d);
                    rs += wt * res * res;
                    ws += wt;
                }

                noise[p] = (float)(Math.Sqrt(rs / Math.Max(ws, 1e-6)) / Math.Max(0.03, 1 - ay[p]));
            }
        }
    }

    private static unsafe void RegressChromaRow(
        int y, int w, int m, bool useAvx, float[] sw, byte[][] rgbs, double[][] planes,
        int[] copyW, int[] offX, int[] offY, int[] copyLeft, int[] copyTop, int[] copyPageW, int[] copyPageH,
        double[] ks, double[] ds, float[] ac, double[] su, double[] sv, double[] swSum, float[] du, float[] dv)
    {
        Array.Clear(su);
        Array.Clear(sv);
        Array.Clear(swSum);
        var rowBase = y * w;

        var vYr = Vector128.Create(WatermarkMath.Yr);
        var vYg = Vector128.Create(WatermarkMath.Yg);
        var vYb = Vector128.Create(WatermarkMath.Yb);
        var v16 = Vector128.Create(16f);
        var vUr = Vector128.Create(WatermarkMath.Ur);
        var vUg = Vector128.Create(WatermarkMath.Ug);
        var vUb = Vector128.Create(WatermarkMath.Ub);
        var vVr = Vector128.Create(WatermarkMath.Vr);
        var vVg = Vector128.Create(WatermarkMath.Vg);
        var vVb = Vector128.Create(WatermarkMath.Vb);
        var vOneF = Vector128.Create(1f);
        var vOneD = Vector256.Create(1.0);
        var vFourD = Vector256.Create(4.0);
        var vZeroD = Vector256<double>.Zero;
        var vOffsets = Vector256.Create(0.0, 1.0, 2.0, 3.0);

        fixed (double* pKs = ks)
        fixed (double* pDs = ds)
        fixed (float* pAc = ac)
        fixed (double* pSu = su)
        fixed (double* pSv = sv)
        fixed (double* pSwSum = swSum)
        {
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
                var x = xStart;

                if (useAvx)
                {
                    var vSwi = Vector128.Create(swi);
                    var vP0 = Vector256.Create(p0);
                    var vP1 = Vector256.Create(p1);
                    var vP2Cy = Vector256.Create(p2 * cy);
                    var vP3 = Vector256.Create(p3);
                    var vP4 = Vector256.Create(p4);
                    var vP5Cy = Vector256.Create(p5 * cy);
                    var vP6 = Vector256.Create(p6);
                    var vP7 = Vector256.Create(p7);
                    var vP8Cy = Vector256.Create(p8 * cy);
                    var vecEnd = xEnd - 4;
                    for (; x <= vecEnd; x += 4)
                    {
                        var cx0 = x + ox;
                        var baseIdx = (rowOff + cx0) * 3;
                        var sr = Vector128.Create((float)rgb[baseIdx], rgb[baseIdx + 3], rgb[baseIdx + 6], rgb[baseIdx + 9]);
                        var sg = Vector128.Create((float)rgb[baseIdx + 1], rgb[baseIdx + 4], rgb[baseIdx + 7], rgb[baseIdx + 10]);
                        var sb = Vector128.Create((float)rgb[baseIdx + 2], rgb[baseIdx + 5], rgb[baseIdx + 8], rgb[baseIdx + 11]);

                        var vCx = Avx.Add(Vector256.Create((double)cx0), vOffsets);
                        var br = Avx.ConvertToVector128Single(Avx.Add(Avx.Add(vP0, Avx.Multiply(vP1, vCx)), vP2Cy));
                        var bg = Avx.ConvertToVector128Single(Avx.Add(Avx.Add(vP3, Avx.Multiply(vP4, vCx)), vP5Cy));
                        var bb = Avx.ConvertToVector128Single(Avx.Add(Avx.Add(vP6, Avx.Multiply(vP7, vCx)), vP8Cy));

                        var ys = Sse.Add(Sse.Add(Sse.Add(Sse.Multiply(vYr, sr), Sse.Multiply(vYg, sg)), Sse.Multiply(vYb, sb)), v16);
                        var yb = Sse.Add(Sse.Add(Sse.Add(Sse.Multiply(vYr, br), Sse.Multiply(vYg, bg)), Sse.Multiply(vYb, bb)), v16);

                        var p = rowBase + x;
                        var vK = Avx.LoadVector256(pKs + p);
                        var vD = Avx.LoadVector256(pDs + p);
                        var vRes = Vector256.Abs(Avx.Subtract(Avx.ConvertToVector256Double(ys),
                            Avx.Add(Avx.Multiply(vK, Avx.ConvertToVector256Double(yb)), vD)));
                        var vDen = Avx.ConvertToVector128Single(Avx.Max(vOneD, Avx.Divide(vRes, vFourD)));
                        var vWtF = Sse.Divide(vSwi, vDen);
                        var vWtD = Avx.ConvertToVector256Double(vWtF);
                        var nzMask = Avx.Compare(vWtD, vZeroD, FloatComparisonMode.OrderedNotEqualNonSignaling);

                        var us = Sse.Add(Sse.Add(Sse.Multiply(vUr, sr), Sse.Multiply(vUg, sg)), Sse.Multiply(vUb, sb));
                        var vs = Sse.Add(Sse.Add(Sse.Multiply(vVr, sr), Sse.Multiply(vVg, sg)), Sse.Multiply(vVb, sb));
                        var ub = Sse.Add(Sse.Add(Sse.Multiply(vUr, br), Sse.Multiply(vUg, bg)), Sse.Multiply(vUb, bb));
                        var vb = Sse.Add(Sse.Add(Sse.Multiply(vVr, br), Sse.Multiply(vVg, bg)), Sse.Multiply(vVb, bb));
                        var oneMinusAc = Sse.Subtract(vOneF, Sse.LoadVector128(pAc + p));

                        var termU = Avx.And(Avx.ConvertToVector256Double(Sse.Multiply(vWtF, Sse.Subtract(us, Sse.Multiply(oneMinusAc, ub)))), nzMask);
                        var termV = Avx.And(Avx.ConvertToVector256Double(Sse.Multiply(vWtF, Sse.Subtract(vs, Sse.Multiply(oneMinusAc, vb)))), nzMask);
                        Avx.Store(pSu + x, Avx.Add(Avx.LoadVector256(pSu + x), termU));
                        Avx.Store(pSv + x, Avx.Add(Avx.LoadVector256(pSv + x), termV));
                        Avx.Store(pSwSum + x, Avx.Add(Avx.LoadVector256(pSwSum + x), Avx.And(vWtD, nzMask)));
                    }
                }

                for (; x < xEnd; x++)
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
                    var res = Math.Abs(ys - (pKs[p] * yb + pDs[p]));
                    var wt = swi / (float)Math.Max(1, res / 4);
                    if (wt == 0)
                    {
                        continue;
                    }

                    var us = WatermarkMath.ChromaU(sr, sg, sb);
                    var vs = WatermarkMath.ChromaV(sr, sg, sb);
                    var ub = WatermarkMath.ChromaU(br, bg, bb);
                    var vb = WatermarkMath.ChromaV(br, bg, bb);
                    var oneMinusAc = 1 - pAc[p];
                    pSu[x] += wt * (us - oneMinusAc * ub);
                    pSv[x] += wt * (vs - oneMinusAc * vb);
                    pSwSum[x] += wt;
                }
            }
        }

        for (var x = 0; x < w; x++)
        {
            var s = swSum[x];
            du[rowBase + x] = s > 0 ? (float)(su[x] / s) : 0;
            dv[rowBase + x] = s > 0 ? (float)(sv[x] / s) : 0;
        }
    }
}
