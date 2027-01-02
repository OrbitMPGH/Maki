using System.Buffers;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// A mark to take out of a page. A copy of a mark the file repeats has that mark's number and where its box
/// lies, past the page's edge where it is cut; <paramref name="Shade"/> is how light the page is there, 0 to 255,
/// and <paramref name="Size"/> how large the copy is.
/// </summary>
public readonly record struct WatermarkHit(int Page, WatermarkBox Box, int Mark = -1, int X = 0, int Y = 0, int PageWidth = 0, int PageHeight = 0, int Shade = 0, WatermarkSize Size = default);

/// <summary>
/// The second look at a chapter file. A site puts the same mark on many pages, and the detector misses it
/// where the art is busy or the page's edge cuts it. So each mark that is on three pages or more gets a
/// stamp, the edges all its copies share, and every page is searched for that stamp. How much agreement
/// counts is set by the file itself: a mirrored stamp is on no page, so the best a mirrored one reaches
/// anywhere in the file is what chance can do.
/// </summary>
public sealed class WatermarkCopies
{
    /// <summary>The page's width at the size the detector sees it, half of it for a two-page spread.</summary>
    public const int WorkingWidth = 768;

    /// <summary>A stamp needs its mark on this many pages.</summary>
    public const int MinPages = 3;

    /// <summary>Copies a stamp is made from at most.</summary>
    private const int MaxCopies = 40;

    /// <summary>Copies a mark's own colour and opacity are worked out from at most.</summary>
    private const int MostToLearnFrom = 12;

    /// <summary>
    /// Memory for the copies of all of a file's marks, which are held at the same time. Above it the largest marks
    /// get fewer copies, and one that cannot have <see cref="MinPages"/> is not learned.
    /// </summary>
    internal const long MostCopyBytes = 200L << 20;

    /// <summary>Starts tried in one file at most, from kept finds and again from the others.</summary>
    private const int MaxTries = 12;

    /// <summary>
    /// A find that was not kept can start a stamp too, from this score. It only counts when the mark is in
    /// one place on more than <see cref="MinPages"/> pages: the same picture twice in the art is not.
    /// </summary>
    private const float UnsureStart = 0.4f;

    /// <summary>The least agreement that counts, whatever the mirrored stamps reached.</summary>
    private const float MinScore = 0.3f;

    /// <summary>At the mark's fixed place on the page less will do, but this much over the mirrored stamps there.</summary>
    private const float MinScoreInPlace = 0.2f;
    private const float InPlaceMargin = 1.1f;

    /// <summary>A stamp whose mirror image matches this well somewhere, or nearly this well often, has no shape of its own.</summary>
    private const float ShapelessBest = 0.8f;
    private const float ShapelessOften = 0.65f;

    /// <summary>
    /// A stamp whose copies lie over each other this often is a line of text that fits other lines in the same
    /// typeface, as on a page of credits. Copies of a mark do not.
    /// </summary>
    private const float MostLapped = 0.3f;
    private const float LeastLap = 0.1f;

    /// <summary>The detector's score that lets a find stand in a file whose marks are known and look different.</summary>
    private const float AloneScore = 0.5f;

    /// <summary>An edge every page has, such as a panel border, is at least this long and straight.</summary>
    private const int LineLength = 48;

    /// <summary>Rows of a page searched at a time.</summary>
    private const int SlabHeight = 2048;

    /// <summary>Empty working pixels a stamp keeps on each side.</summary>
    private const int Rim = 2;

    /// <summary>A copy of a mark: the page, and where the stamp's corner lies on it at the working size.</summary>
    private readonly record struct Place(int Page, int X, int Y);

    /// <summary>A page and its own size.</summary>
    private readonly record struct Sheet(int Index, int Width, int Height);

    /// <summary>A place that agrees with a stamp, and the mean brightness of the page there.</summary>
    private readonly record struct Copy(Sheet Page, WatermarkMatch At, int Shade);

    private readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        public Bounds Move(int x, int y) => new(Left + x, Top + y, Right + x, Bottom + y);
    }

    private sealed class Mark(WatermarkStamp stamp, WatermarkStamp[] mirrors, Bounds box, int? x, int? fromTop, int? fromBottom)
    {
        public WatermarkStamp Stamp => stamp;
        public WatermarkStamp[] Mirrors => mirrors;

        /// <summary>The stamp and each mirrored one at every size it is searched at, kept from page to page with what the search works out of them.</summary>
        public WatermarkStamp[] Sizes { get; } = Levels(stamp);
        public WatermarkStamp[][] MirrorSizes { get; } = [.. mirrors.Select(Levels)];

        /// <summary>What to take out round a copy, from the stamp's corner.</summary>
        public Bounds Box => box;

        /// <summary>Where the mark always is, when it is always there: its column, and its row from the top or the bottom.</summary>
        public int? X => x;
        public int? FromTop => fromTop;
        public int? FromBottom => fromBottom;
        public bool Placed => fromTop is not null || fromBottom is not null;

        public List<Copy> Hits { get; } = [];
        public List<Copy> InPlace { get; } = [];
        public List<float> Chance { get; } = [];
        public List<float> ChanceInPlace { get; } = [];
    }

    private readonly List<Mark> _marks = [];

    /// <summary>False when no mark of the file repeats enough to search for.</summary>
    public bool Any => _marks.Count > 0;

    /// <summary>Makes the stamps from all finds of a file and the ones that were kept.</summary>
    public static WatermarkCopies Learn(IReadOnlyList<WatermarkSeen> seen, IReadOnlyCollection<WatermarkSeen> kept)
    {
        var copies = new WatermarkCopies();
        var sure = kept.Select(k => (k.Page, k.Find.Box)).ToHashSet();
        var left = seen.Where(s => s.Find.Patch is not null)
            .OrderByDescending(s => sure.Contains((s.Page, s.Find.Box)))
            .ThenByDescending(s => s.Find.Box.Score)
            .ToList();
        // A pool of its own, gone with this method: the shared one keeps what comes back to it, for each core.
        var room = ArrayPool<float>.Create(1 << 23, 4);
        var small = left.ToDictionary(s => s.Find.Patch!, s =>
        {
            using var edges = Edges(s, room);
            return Smaller(edges);
        });
        var (sureTries, unsureTries) = (0, 0);
        while (left.Select(s => s.Page).Distinct().Count() >= MinPages)
        {
            var start = left[0];
            var known = sure.Contains((start.Page, start.Find.Box));
            if (known ? sureTries++ >= MaxTries : start.Find.Box.Score < UnsureStart || unsureTries++ >= MaxTries)
            {
                break;
            }

            left.RemoveAt(0);
            if (Group(start, [start, .. left], small, room) is not { } group)
            {
                continue;
            }

            var members = group.Copies.Select(c => (c.Find.Page, c.Find.Find.Box)).ToHashSet();
            left.RemoveAll(s => members.Contains((s.Page, s.Find.Box)));
            var mark = MarkOf(group.Stamp, group.Copies, seen);
            if (known || mark.Placed)
            {
                copies._marks.Add(mark);
            }
        }

        return copies;
    }

    private static Mark MarkOf(WatermarkStamp stamp, List<(WatermarkSeen Find, Place At)> copies, IReadOnlyList<WatermarkSeen> seen)
    {
        var places = copies.ConvertAll(c => c.At);
        var heights = seen.GroupBy(s => s.Page).ToDictionary(g => g.Key, g => Working(g.First().PageHeight, Scale(g.First().PageWidth, g.First().PageHeight)));
        var x = Usual(places.ConvertAll(p => p.X));
        int? top = null, bottom = null;
        if (x is not null && places.Count > MinPages)
        {
            top = Usual(places.ConvertAll(p => p.Y));
            bottom = top is null ? Usual(places.ConvertAll(p => heights[p.Page] - p.Y)) : null;
        }

        // A mark's faint parts can be missing from the stamp, so what the finds usually cover counts too.
        var finds = copies.ConvertAll(c => InWorkingPixels(c.Find, c.Find.Find.Box).Move(-c.At.X, -c.At.Y));
        var box = new Bounds(
            Math.Min(Rim, Middle(finds.ConvertAll(f => f.Left))),
            Math.Min(Rim, Middle(finds.ConvertAll(f => f.Top))),
            Math.Max(stamp.Width - Rim, Middle(finds.ConvertAll(f => f.Right))),
            Math.Max(stamp.Height - Rim, Middle(finds.ConvertAll(f => f.Bottom))));
        return new Mark(stamp, [stamp.Mirror(upDown: false), stamp.Mirror(upDown: true)], box, x, top, bottom);

        static int Middle(List<int> values) => values.Order().ElementAt(values.Count / 2);

        // The median, when four in five lie within three pixels of it.
        static int? Usual(List<int> values)
        {
            var middle = Middle(values);
            return values.Count(v => Math.Abs(v - middle) <= 3) > 0.8 * values.Count ? middle : null;
        }
    }

    public static double Scale(int pageWidth, int pageHeight) =>
        WorkingWidth / (pageWidth > pageHeight * 1.1 && pageWidth > 1400 ? pageWidth / 2.0 : pageWidth);

    /// <summary>The pixels of a page at the detector's size. A narrow strip is enlarged for it, so this can be several times the page.</summary>
    public static long WorkingPixels(int pageWidth, int pageHeight)
    {
        var scale = Scale(pageWidth, pageHeight);
        return (long)(pageWidth * scale * pageHeight * scale);
    }

    private static int Working(int length, double scale) => (int)Math.Round(length * scale);

    /// <summary>The finds that show the same mark as <paramref name="start"/>, and the stamp of it.</summary>
    private static (WatermarkStamp Stamp, List<(WatermarkSeen Find, Place At)> Copies)? Group(
        WatermarkSeen start, List<WatermarkSeen> finds, Dictionary<WatermarkPatch, WatermarkEdges[]> small, ArrayPool<float> room)
    {
        var first = InWorkingPixels(start, start.Find.Whole);
        var (padX, padY) = (Math.Max(12, (first.Right - first.Left) / 5), Math.Max(12, (first.Bottom - first.Top) / 4));
        var (width, height) = (first.Right - first.Left + 2 * padX, first.Bottom - first.Top + 2 * padY);
        var core = new Bounds(padX, padY, width - padX, height - padY);
        WatermarkStamp stamp;
        using (var edges = Edges(start, room))
        {
            stamp = Cut(edges, first.Left - padX, first.Top - padY, width, height);
        }

        List<(WatermarkSeen Find, Place At)> copies = [];
        for (var pass = 0; pass < 2; pass++)
        {
            var stamps = Levels(stamp);
            var floor = pass == 0 ? 0.3f : 0.35f;
            copies = [];
            foreach (var find in finds)
            {
                var box = InWorkingPixels(find, find.Find.Whole);
                var (x, y) = ((box.Left + box.Right - stamp.Width) / 2, (box.Top + box.Bottom - stamp.Height) / 2);
                var reachX = Math.Max(16, Math.Abs(box.Right - box.Left - stamp.Width) / 2 + 12);
                var reachY = Math.Max(16, Math.Abs(box.Bottom - box.Top - stamp.Height) / 2 + 12);
                var half = small[find.Find.Patch!];
                if (Search(half, stamps[1..], (x - reachX) >> 1, (x + reachX) >> 1, (y - reachY) >> 1, (y + reachY) >> 1, 1) is not [var near]
                    || near.Score < floor - 0.1f)
                {
                    continue;
                }

                using var edges = Edges(find, room);
                var best = Search([edges], [stamp], 2 * near.X - 2, 2 * near.X + 2, 2 * near.Y - 2, 2 * near.Y + 2, 1);
                if (best.Count > 0 && best[0].Score > floor)
                {
                    copies.Add((find, new Place(find.Page, best[0].X, best[0].Y)));
                }
            }

            if (copies.Select(c => c.Find.Page).Distinct().Count() < MinPages
                || Fit(copies, stamp.Width, stamp.Height, core) is not { } fit)
            {
                return null;
            }

            (stamp, core) = (fit.Stamp, fit.Core);
            copies = copies.Zip(fit.Places, (copy, at) => (copy.Find, at)).ToList();
        }

        return (stamp, copies);
    }

    private static Bounds InWorkingPixels(WatermarkSeen seen, WatermarkBox box)
    {
        var scale = Scale(seen.PageWidth, seen.PageHeight);
        return new Bounds(Working(box.X, scale), Working(box.Y, scale), Working(box.Right, scale), Working(box.Bottom, scale));
    }

    /// <summary>The edges round a find. Borrowed memory is up to twice as large, so only for one at a time.</summary>
    private static WatermarkEdges Edges(WatermarkSeen seen, ArrayPool<float>? room = null)
    {
        var patch = seen.Find.Patch!;
        return WatermarkEdges.Of(patch.Grey, patch.Left, patch.Top, patch.Width, patch.Height, room);
    }

    /// <summary>The edges at half and quarter size.</summary>
    private static WatermarkEdges[] Smaller(WatermarkEdges edges)
    {
        var half = edges.Half();
        return [half, half.Half()];
    }

    private static WatermarkStamp Cut(WatermarkEdges edges, int left, int top, int width, int height)
    {
        var (x, y) = (new float[width * height], new float[width * height]);
        for (var row = Math.Max(0, edges.Top - top); row < Math.Min(height, edges.Top + edges.Height - top); row++)
        {
            for (var column = Math.Max(0, edges.Left - left); column < Math.Min(width, edges.Left + edges.Width - left); column++)
            {
                var at = (top + row - edges.Top) * edges.Width + left + column - edges.Left;
                (x[row * width + column], y[row * width + column]) = (edges.X[at], edges.Y[at]);
            }
        }

        return new WatermarkStamp(width, height, x, y);
    }

    /// <summary>The stamp of the copies at these places. Its window grows while the common edges reach its border, so a find that saw half a mark still gives all of it.</summary>
    private static (WatermarkStamp Stamp, List<Place> Places, Bounds Core)? Fit(List<(WatermarkSeen Find, Place At)> copies, int width, int height, Bounds core)
    {
        // Large marks have more pixels to average, so fewer copies will do.
        var take = Math.Clamp(4_000_000 / Math.Max(1, width * height * 4), 9, MaxCopies);
        var edges = copies.Take(take).Select(c => Edges(c.Find)).ToList();
        var places = copies.ConvertAll(c => c.At);
        for (var step = 0; ; step++)
        {
            var (x, y, on) = Common(edges, places, width, height, core);
            int left = width, top = height, right = 0, bottom = 0, strong = 0;
            for (var row = 0; row < height; row++)
            {
                for (var column = 0; column < width; column++)
                {
                    var at = row * width + column;
                    if (!on[at])
                    {
                        continue;
                    }

                    (left, right) = (Math.Min(left, column), Math.Max(right, column + 1));
                    (top, bottom) = (Math.Min(top, row), Math.Max(bottom, row + 1));
                    strong += Math.Abs(x[at]) + Math.Abs(y[at]) > 0.1f ? 1 : 0;
                }
            }

            if (strong < 80)
            {
                return null;
            }

            var (moreLeft, moreTop, moreRight, moreBottom) = (left < 4, top < 4, right > width - 4, bottom > height - 4);
            if (step == 3 || width > WorkingWidth || height > WorkingWidth || !(moreLeft || moreTop || moreRight || moreBottom))
            {
                (left, top) = (Math.Max(0, left - Rim), Math.Max(0, top - Rim));
                (right, bottom) = (Math.Min(width, right + Rim), Math.Min(height, bottom + Rim));
                var (w, h) = (right - left, bottom - top);
                var (cutX, cutY) = (new float[w * h], new float[w * h]);
                for (var row = 0; row < h; row++)
                {
                    x.AsSpan((top + row) * width + left, w).CopyTo(cutX.AsSpan(row * w));
                    y.AsSpan((top + row) * width + left, w).CopyTo(cutY.AsSpan(row * w));
                }

                return (new WatermarkStamp(w, h, cutX, cutY), places.ConvertAll(p => new Place(p.Page, p.X + left, p.Y + top)), core.Move(-left, -top));
            }

            var (growX, growY) = (Math.Max(12, width / 5), Math.Max(12, height / 4));
            var (shiftX, shiftY) = (moreLeft ? growX : 0, moreTop ? growY : 0);
            places = places.ConvertAll(p => new Place(p.Page, p.X - shiftX, p.Y - shiftY));
            width += shiftX + (moreRight ? growX : 0);
            height += shiftY + (moreBottom ? growY : 0);
            core = core.Move(shiftX, shiftY);
        }
    }

    /// <summary>The median edge of each pixel over the copies, kept where they agree and where it is joined to the mark itself.</summary>
    private static (float[] X, float[] Y, bool[] On) Common(List<WatermarkEdges> copies, List<Place> places, int width, int height, Bounds core)
    {
        var size = width * height;
        var (x, y, energy, sure, seen) = (new float[size], new float[size], new float[size], new float[size], new byte[size]);
        for (var i = 0; i < copies.Count; i++)
        {
            var copy = copies[i];
            var (left, top) = (copy.Left - places[i].X, copy.Top - places[i].Y);
            var (from, to) = (Math.Max(0, left), Math.Min(width, left + copy.Width));
            for (var row = Math.Max(0, top); to > from && row < Math.Min(height, top + copy.Height); row++)
            {
                var (at, there) = (row * width + from, (row - top) * copy.Width + from - left);
                for (var n = to - from; n > 0; n--, at++, there++)
                {
                    x[at] += copy.X[there];
                    y[at] += copy.Y[there];
                    energy[at] += copy.Energy[there];
                    seen[at]++;
                }
            }
        }

        for (var i = 0; i < size; i++)
        {
            if (seen[i] < MinPages)
            {
                (x[i], y[i]) = (0, 0);
                continue;
            }

            // How far the mean lies from zero, in its own standard errors. The added spread keeps a few copies that agree by luck from looking sure.
            (x[i], y[i]) = (x[i] / seen[i], y[i] / seen[i]);
            var strength = x[i] * x[i] + y[i] * y[i];
            var spread = Math.Max(0, energy[i] / seen[i] - strength);
            sure[i] = MathF.Sqrt(strength * seen[i] / (spread + 0.16f * MathF.Sqrt(2 * spread) + 0.0128f));
        }

        var on = Smooth(sure, width, height);
        var (across, down) = (Lines(x, y, width, height), Lines(y, x, width, height, down: true));
        for (var i = 0; i < size; i++)
        {
            on[i] &= seen[i] >= MinPages && !across[i] && !down[i];
        }

        KeepRegions(on, width, height, reachX: 4, reachY: 2, (cells, _) => cells >= 60);
        KeepRegions(on, width, height, reachX: 10, reachY: 5, (_, touches) => touches, core);
        var (xs, ys) = (new float[copies.Count], new float[copies.Count]);
        for (var i = 0; i < size; i++)
        {
            if (!on[i])
            {
                (x[i], y[i]) = (0, 0);
                continue;
            }

            var n = 0;
            var (row, column) = Math.DivRem(i, width);
            for (var k = 0; k < copies.Count; k++)
            {
                var copy = copies[k];
                var (px, py) = (places[k].X + column - copy.Left, places[k].Y + row - copy.Top);
                if (px >= 0 && py >= 0 && px < copy.Width && py < copy.Height)
                {
                    (xs[n], ys[n++]) = (copy.X[py * copy.Width + px], copy.Y[py * copy.Width + px]);
                }
            }

            (x[i], y[i]) = (Median(xs.AsSpan(0, n)), Median(ys.AsSpan(0, n)));
        }

        return (x, y, on);

        static float Median(Span<float> values)
        {
            values.Sort();
            return (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
        }
    }

    /// <summary>Where the mean over 5 x 5 pixels shows the copies agree.</summary>
    private static bool[] Smooth(float[] sure, int width, int height)
    {
        var on = new bool[sure.Length];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var (sum, n) = (0f, 0);
                for (var y = Math.Max(0, row - 2); y <= Math.Min(height - 1, row + 2); y++)
                {
                    for (var x = Math.Max(0, column - 2); x <= Math.Min(width - 1, column + 2); x++)
                    {
                        sum += sure[y * width + x];
                        n++;
                    }
                }

                on[row * width + column] = sum > 3 * n;
            }
        }

        return on;
    }

    /// <summary>
    /// Long straight edges and the pixels beside them. <paramref name="along"/> is the edge's part in the
    /// line's own direction, near zero on such a line; <paramref name="over"/> is the part across it.
    /// </summary>
    private static bool[] Lines(float[] along, float[] over, int width, int height, bool down = false)
    {
        var on = new bool[along.Length];
        var (lines, length) = down ? (width, height) : (height, width);
        for (var line = 0; line < lines; line++)
        {
            var run = 0;
            for (var i = 0; i <= length; i++)
            {
                if (i < length && Math.Abs(over[At(line, i)]) is var strength && strength > 0.1f && strength > 3 * Math.Abs(along[At(line, i)]))
                {
                    run++;
                    continue;
                }

                for (var k = i - run; run >= LineLength && k < i; k++)
                {
                    for (var near = Math.Max(0, line - 1); near <= Math.Min(lines - 1, line + 1); near++)
                    {
                        on[At(near, k)] = true;
                    }
                }

                run = 0;
            }
        }

        return on;

        int At(int line, int i) => down ? i * width + line : line * width + i;
    }

    /// <summary>
    /// Clears the regions <paramref name="keep"/> turns down. Pixels within twice the reach of each other
    /// belong together; it is given a region's size with the reach added, and whether it touches <paramref name="core"/>.
    /// </summary>
    private static void KeepRegions(bool[] on, int width, int height, int reachX, int reachY, Func<int, bool, bool> keep, Bounds core = default)
    {
        var wide = new bool[on.Length];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                if (!on[row * width + column])
                {
                    continue;
                }

                var (from, to) = (Math.Max(0, column - reachX), Math.Min(width - 1, column + reachX));
                for (var y = Math.Max(0, row - reachY); y <= Math.Min(height - 1, row + reachY); y++)
                {
                    wide.AsSpan(y * width + from, to - from + 1).Fill(true);
                }
            }
        }

        var stack = new Stack<int>();
        var region = new List<int>();
        for (var start = 0; start < wide.Length; start++)
        {
            if (!wide[start])
            {
                continue;
            }

            region.Clear();
            var touches = false;
            wide[start] = false;
            stack.Push(start);
            while (stack.TryPop(out var at))
            {
                region.Add(at);
                var (y, x) = Math.DivRem(at, width);
                touches |= x >= core.Left && x < core.Right && y >= core.Top && y < core.Bottom;
                for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                {
                    for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                    {
                        var next = ny * width + nx;
                        if (wide[next])
                        {
                            wide[next] = false;
                            stack.Push(next);
                        }
                    }
                }
            }

            if (!keep(region.Count, touches))
            {
                region.ForEach(at => on[at] = false);
            }
        }
    }

    /// <summary>
    /// The best places of a stamp in a range of offsets. <paramref name="page"/> and <paramref name="stamp"/>
    /// hold the same picture at full, half and quarter size: the smallest is searched whole, and each larger
    /// one only round the best places of the one before.
    /// </summary>
    private static List<WatermarkMatch> Search(WatermarkEdges[] page, WatermarkStamp[] stamp, int x0, int x1, int y0, int y1, int count)
    {
        var level = Math.Min(page.Length, stamp.Length) - 1;
        return level == 0
            ? stamp[0].Best(page[0], x0, x1, y0, y1, count, 0.12f, Math.Max(1, stamp[0].Width / 2), Math.Max(1, stamp[0].Height / 2))
            : Search(page[1..], (at, reach) => stamp[0].Best(page[0], at.X - reach, at.X + reach, at.Y - reach, at.Y + reach, 1, 0.01f, 9, 9), stamp, x0, x1, y0, y1, count);
    }

    /// <summary>The same with <paramref name="smaller"/> from half size on, and <paramref name="near"/> for the best place at full size round another.</summary>
    private static List<WatermarkMatch> Search(
        WatermarkEdges[] smaller, Func<(int X, int Y), int, List<WatermarkMatch>> near, WatermarkStamp[] stamp, int x0, int x1, int y0, int y1, int count)
    {
        var full = stamp[0];
        var level = Math.Min(smaller.Length + 1, stamp.Length) - 1;

        // Close places stay apart here: at this size lettering can fit a few pixels beside itself better than on itself.
        var places = stamp[level].Best(smaller[level - 1], x0 >> level, -(-x1 >> level), y0 >> level, -(-y1 >> level), 48, 0.08f, 2, 2);
        while (--level >= 0)
        {
            var next = new List<WatermarkMatch>();
            foreach (var place in places.SelectMany(Closer).OrderByDescending(p => p.Score))
            {
                if (next.Count < (level > 0 ? Math.Max(count, 8) : count)
                    && !next.Exists(o => Math.Abs(o.X - place.X) <= full.Width >> (level + 1) && Math.Abs(o.Y - place.Y) <= full.Height >> (level + 1)))
                {
                    next.Add(place);
                }
            }

            places = next;
        }

        return places;

        List<WatermarkMatch> Closer(WatermarkMatch p) => level == 0
            ? near((2 * p.X, 2 * p.Y), 2)
            : stamp[level].Best(smaller[level - 1], 2 * p.X - 2, 2 * p.X + 2, 2 * p.Y - 2, 2 * p.Y + 2, 1, 0.01f, 9, 9);
    }

    /// <summary>
    /// Searches one page for every stamp. <paramref name="grey"/> is the page at the working size. A tall
    /// strip is searched in slabs that share the height of the largest stamp, since the edges take several
    /// times the memory of the page. That comes from <paramref name="room"/>, for the next page to use again. Pages may
    /// come in any order, one at a time.
    /// </summary>
    public void Look(int page, byte[] grey, int width, int height, int pageWidth, int pageHeight, ArrayPool<float> room)
    {
        var shared = (_marks.Max(m => m.Stamp.Height) + 7) & ~3;
        for (var top = 0; ; top += SlabHeight)
        {
            var slab = new Slab(grey, width, height, top, Math.Min(SlabHeight + shared, height - top), room);
            using var half = WatermarkEdges.HalfOf(slab.Rows, top, width, slab.Height, room);
            using var quarter = half.Half(room);
            half.Prepare(room);
            quarter.Prepare(room);
            foreach (var mark in _marks)
            {
                Look(mark, new Sheet(page, pageWidth, pageHeight), slab, [half, quarter]);
            }

            if (slab.Last)
            {
                return;
            }
        }
    }

    /// <summary>Some rows of a page in grey, whose edges at full size are worked out only where a stamp is compared with them.</summary>
    private sealed record Slab(byte[] Grey, int Width, int PageHeight, int Top, int Height, ArrayPool<float> Room)
    {
        public bool Last => Top + Height == PageHeight;
        public ReadOnlySpan<byte> Rows => Grey.AsSpan(Top * Width, Height * Width);

        /// <summary>The best places of a stamp with its corner between two others.</summary>
        public List<WatermarkMatch> Best(WatermarkStamp stamp, int x0, int x1, int y0, int y1, float floor, int apartX, int apartY)
        {
            using var edges = WatermarkEdges.Near(Rows, Top, Width, Height, x0, y0, x1 + stamp.Width, y1 + stamp.Height, Room);
            return stamp.Best(edges, x0, x1, y0, y1, 1, floor, apartX, apartY);
        }
    }

    private static void Look(Mark mark, Sheet page, Slab slab, WatermarkEdges[] smaller)
    {
        var (width, height) = (slab.Width, slab.PageHeight);
        var (w, h) = (mark.Stamp.Width, mark.Stamp.Height);
        var (x0, x1) = mark.X is { } x ? (x - 4, x + 4) : (-w / 2, width - w / 2);

        // The page's edge may cut a mark; at a slab's edge the next slab has all of it.
        var y0 = slab.Top == 0 ? -(int)(h * 0.8) : slab.Top;
        var y1 = slab.Last ? height - (int)(h * 0.2) : slab.Top + SlabHeight - 1;
        if (y1 <= y0 || x1 < x0)
        {
            return;
        }

        foreach (var hit in Whole(mark.Sizes, 12))
        {
            mark.Hits.Add(new Copy(page, hit, Shade(slab.Grey, width, height, mark.Box.Move(hit.X, hit.Y))));
        }

        foreach (var mirror in mark.MirrorSizes)
        {
            mark.Chance.Add(Whole(mirror, 1).Select(m => m.Score).FirstOrDefault());
        }

        if (mark.Placed && (mark.FromTop ?? height - mark.FromBottom!.Value) is var y && y >= y0 && y <= y1)
        {
            foreach (var hit in InPlace(mark.Stamp, y))
            {
                mark.InPlace.Add(new Copy(page, hit, Shade(slab.Grey, width, height, mark.Box.Move(hit.X, hit.Y))));
            }

            // The mirrored stamps beside the place as well, or a short file has too few of them to go by.
            foreach (var mirror in mark.Mirrors)
            {
                foreach (var beside in (ReadOnlySpan<int>)[0, -h, h])
                {
                    mark.ChanceInPlace.Add(InPlace(mirror, y + beside).Select(m => m.Score).FirstOrDefault());
                }
            }
        }

        List<WatermarkMatch> Whole(WatermarkStamp[] stamp, int count) => Search(
            smaller, (at, reach) => slab.Best(stamp[0], at.X - reach, at.X + reach, at.Y - reach, at.Y + reach, 0.01f, 9, 9), stamp, x0, x1, y0, y1, count);

        List<WatermarkMatch> InPlace(WatermarkStamp stamp, int at) => slab.Best(stamp, x0, x1, at - 3, at + 3, 0.12f, Math.Max(1, w / 2), Math.Max(1, h / 2));
    }

    private static int Shade(ReadOnlySpan<byte> grey, int width, int height, Bounds box)
    {
        var (sum, count) = (0L, 0);
        for (var y = Math.Max(0, box.Top); y < Math.Min(height, box.Bottom); y++)
        {
            for (var x = Math.Max(0, box.Left); x < Math.Min(width, box.Right); x++)
            {
                sum += grey[y * width + x];
                count++;
            }
        }

        return (int)(sum / Math.Max(1, count));
    }

    /// <summary>A stamp at full, half and, unless its lines would be lost, quarter size.</summary>
    private static WatermarkStamp[] Levels(WatermarkStamp stamp)
    {
        var half = stamp.Half();
        return Math.Min(stamp.Width, stamp.Height) >= 36 ? [stamp, half, half.Half()] : [stamp, half];
    }

    /// <summary>
    /// What to take out: the copies found, and the kept finds that are something else. A find a copy covers,
    /// or a much larger one round a copy, is that copy with a worse box. And once the file's marks are known,
    /// a find that is none of them needs <see cref="AloneScore"/>.
    /// </summary>
    public static List<WatermarkHit> Merge(IReadOnlyList<WatermarkSeen> kept, List<WatermarkHit> found) =>
    [
        .. found,
        .. kept.Where(k => (found.Count == 0 || k.Find.Box.Score >= AloneScore) && !found.Exists(f => f.Page == k.Page && Same(f.Box, k.Find)))
            .Select(k => new WatermarkHit(k.Page, k.Find.Whole, PageWidth: k.PageWidth, PageHeight: k.PageHeight)),
    ];

    private static bool Same(WatermarkBox copy, WatermarkFind find) =>
        Shared(copy, find.Box) >= 0.8 * Area(find.Box)
        || (Shared(copy, find.Whole) >= 0.8 * Area(copy) && Area(find.Whole) >= 2.5 * Area(copy));

    private static double Area(WatermarkBox box) => (double)box.Width * box.Height;

    private static double Shared(WatermarkBox a, WatermarkBox b) =>
        (double)Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X)) * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));

    /// <summary>
    /// Gives back what the search keeps from page to page. Another page works it out again. Not while <see cref="Look"/>
    /// runs, but from two places at once is fine.
    /// </summary>
    public void Release()
    {
        lock (_marks)
        {
            foreach (var stamp in _marks.SelectMany(m => m.MirrorSizes.Append(m.Sizes)).SelectMany(s => s))
            {
                stamp.Dispose();
            }
        }
    }

    /// <summary>Every place in the file that agrees with a stamp better than chance can.</summary>
    public List<WatermarkHit> Found()
    {
        var found = new List<WatermarkHit>();
        for (var number = 0; number < _marks.Count; number++)
        {
            var mark = _marks[number];
            var chance = mark.Chance.Order().ToList();
            if (chance.Count == 0 || chance[^1] >= ShapelessBest || chance[(int)(0.9 * (chance.Count - 1))] >= ShapelessOften)
            {
                continue;
            }

            var hits = mark.Hits.Where(h => h.At.Score >= Math.Max(MinScore, chance[^1])).OrderBy(h => h.Page.Index).ToList();
            if (mark.ChanceInPlace.Count > 0)
            {
                var bar = Math.Max(MinScoreInPlace, InPlaceMargin * mark.ChanceInPlace.Max());
                hits.AddRange(mark.InPlace.OrderBy(p => p.Page.Index).Where(p => p.At.Score >= bar && !hits.Exists(
                    h => h.Page == p.Page && Math.Abs(h.At.X - p.At.X) < 9 && Math.Abs(h.At.Y - p.At.Y) < 9)));
            }

            if (hits.Count(h => hits.Exists(o => o.Page == h.Page && o.At != h.At && Lap(mark.Box, o.At, h.At) > LeastLap)) > MostLapped * hits.Count)
            {
                continue;
            }

            foreach (var (page, at, shade) in hits)
            {
                var scale = Scale(page.Width, page.Height);
                var box = mark.Box.Move(at.X, at.Y);
                var (x, y) = ((int)Math.Round(box.Left / scale), (int)Math.Round(box.Top / scale));
                var (left, top) = (Math.Max(0, (int)(box.Left / scale)), Math.Max(0, (int)(box.Top / scale)));
                var (right, bottom) = (Math.Min(page.Width, (int)(box.Right / scale)), Math.Min(page.Height, (int)(box.Bottom / scale)));
                if (right - left > 4 && bottom - top > 3)
                {
                    found.Add(new WatermarkHit(page.Index, new WatermarkBox(left, top, right - left, bottom - top, at.Score), number, x, y, page.Width, page.Height, shade));
                }
            }
        }

        return found;

        // The share of a copy that another one covers.
        static float Lap(Bounds box, WatermarkMatch one, WatermarkMatch other) =>
            Math.Max(0, 1 - Math.Abs(one.X - other.X) / (float)(box.Right - box.Left)) * Math.Max(0, 1 - Math.Abs(one.Y - other.Y) / (float)(box.Bottom - box.Top));
    }

    /// <summary>
    /// The marks that are on enough pages of one width to be worked out by themselves
    /// (<see cref="WatermarkCutouts"/>), each with the copies to do that from: spread from the darkest page to
    /// the lightest, since a mark's opacity shows in how much the page behind it still changes.
    /// </summary>
    public static List<WatermarkRepeat> Repeats(IReadOnlyList<WatermarkHit> hits)
    {
        var marks = new List<(int Mark, int PageWidth, int Width, int Height, List<WatermarkHit> Copies)>();
        foreach (var mark in hits.Where(h => h.Mark >= 0).GroupBy(h => (h.Mark, h.PageWidth)))
        {
            // One copy a page: two can overlap where lettering repeats itself.
            var copies = mark.GroupBy(h => h.Page).Select(g => g.MaxBy(h => h.Box.Score)).ToList();
            var (width, height) = (copies.Max(h => h.Box.Width), copies.Max(h => h.Box.Height));
            var whole = copies.Where(h => h.Box.Width > width - 3 && h.Box.Height > height - 3).ToList();
            if (whole.Count >= MinPages)
            {
                // Copies the page's edge cuts only make up the number: with a few copies on art of one colour, that colour passes for the mark's.
                copies = [.. whole, .. copies.Except(whole).Where(h => 2 * Shown(h) >= width * height).OrderByDescending(Shown).Take(Math.Max(0, MostToLearnFrom - whole.Count))];
            }

            copies = [.. copies.OrderBy(h => h.Shade)];
            if (copies.Count >= MinPages)
            {
                marks.Add((mark.Key.Mark, mark.Key.PageWidth, width, height, copies));
            }
        }

        var takes = Takes(marks.ConvertAll(m => (WatermarkCutouts.CopyBytes(m.Width, m.Height), Math.Min(m.Copies.Count, MostToLearnFrom))));
        var repeats = new List<WatermarkRepeat>();
        foreach (var ((mark, pageWidth, width, height, copies), take) in marks.Zip(takes))
        {
            if (take == 0)
            {
                continue;
            }

            // The darkest and the lightest page, then always the one least like those taken: most pages are white
            // under the mark, and those say nothing about how much shows through.
            var picked = new List<WatermarkHit> { copies[0] };
            while (picked.Count < take)
            {
                picked.Add(copies.Except(picked).MaxBy(h => (picked.Min(p => Math.Abs(p.Shade - h.Shade)), h.Box.Score)));
            }

            repeats.Add(new WatermarkRepeat(
                mark, pageWidth, width, height,
                [.. picked.OrderByDescending(h => h.Box.Score).Select(h => new WatermarkCopy(h.Page, h.X, h.Y))]));
        }

        return repeats;

        static int Shown(WatermarkHit hit) => hit.Box.Width * hit.Box.Height;
    }

    /// <summary>How many copies of each mark fit in <see cref="MostCopyBytes"/> together, 0 for a mark that is left out.</summary>
    private static List<int> Takes(List<(long Bytes, int Copies)> marks)
    {
        var takes = marks.ConvertAll(m => m.Copies);
        var all = Enumerable.Range(0, takes.Count).ToList();

        // The largest go first when even the least that will do is too much, or they would cost the others their copies.
        while (all.Where(i => takes[i] > 0).Sum(i => marks[i].Bytes * MinPages) > MostCopyBytes)
        {
            takes[all.Where(i => takes[i] > 0).MaxBy(i => marks[i].Bytes)] = 0;
        }

        while (all.Sum(i => marks[i].Bytes * takes[i]) > MostCopyBytes)
        {
            takes[all.Where(i => takes[i] > MinPages).MaxBy(i => marks[i].Bytes * takes[i])]--;
        }

        return takes;
    }

    /// <summary>Clears the parts that are not joined to a box. Pixels within twice the reach of each other belong together.</summary>
    internal static void KeepJoined(bool[] on, int width, int height, int reachX, int reachY, int left, int top, int right, int bottom) =>
        KeepRegions(on, width, height, reachX, reachY, (_, touches) => touches, new Bounds(left, top, right, bottom));
}
