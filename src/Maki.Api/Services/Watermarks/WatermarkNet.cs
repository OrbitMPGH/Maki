using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Maki.Metadata.Embedding;
using Microsoft.ML.OnnxRuntime;

namespace Maki.Api.Services.Watermarks;

/// <summary>Finds the marks sites put on pages, and paints them out.</summary>
public interface IWatermarkNet
{
    /// <summary>False once a model turned out to be missing or broken; true before the first use.</summary>
    bool Available { get; }

    /// <summary>
    /// Every place on a page that looks like a site's mark, the unsure ones included: one page says little,
    /// so <see cref="WatermarkFilter"/> decides over a whole file.
    /// </summary>
    Task<List<WatermarkFind>> FindAsync(byte[] page, int width, int height, CancellationToken ct);

    /// <summary>Searches a page for the marks its file was found to repeat.</summary>
    Task LookAgainAsync(WatermarkCopies copies, int index, byte[] page, int width, int height, CancellationToken ct);

    /// <summary>Paints the marks in <paramref name="boxes"/> out of an RGB image, in place. False when nothing was changed.</summary>
    bool Restore(Span<byte> rgb, int width, int height, IReadOnlyList<WatermarkBox> boxes);
}

/// <summary>
/// Three small networks (<c>WatermarkModels/</c>) on the CPU. The detector sees a page 768 px wide in tiles
/// and gives a map of where marks are. The restorer gets a cut-out of the page with the mark's box, brings
/// back the art that shows through, and says which pixels the mark hides wholly; the filler then paints
/// those, and the flat ground under a mark, from what surrounds them. Where the detector still sees the
/// mark after that, both go over it once more. Each loads on first use and goes after a while without one
/// (<see cref="ReleaseIfIdle"/>).
/// </summary>
public sealed class WatermarkNet(ILogger<WatermarkNet> logger, string folder) : IWatermarkNet, IDisposable
{
    public const string FolderName = "WatermarkModels";
    public const string DetectorFile = "marks-find.onnx";
    public const string RestorerFile = "marks-remove.onnx";
    public const string FillerFile = "marks-fill.onnx";

    /// <summary>Boxes below this are never reported.</summary>
    internal const float Floor = 0.3f;

    private const int TileHeight = 1024;
    private const int TileOverlap = 128;

    /// <summary>One cell of the detector's map is 4 x 4 of its input.</summary>
    private const int Cell = 4;

    /// <summary>
    /// Input sides are multiples of these. The detector halves its input five times and the restorer four,
    /// and a size a network has seen before runs in half the time (<see cref="Model"/>), so the restorer's
    /// are rounded further.
    /// </summary>
    private const int DetectorStep = 32;
    private const int RestorerStep = 64;

    /// <summary>Page pixels round a mark's box the restorer may also change, since a box can cut a mark's rim.</summary>
    private const int Margin = 8;

    /// <summary>Page pixels round a mark the restorer sees, to carry the art on from.</summary>
    internal const int Context = 72;

    /// <summary>The filler takes a square of exactly this side.</summary>
    private const int FillerSide = 512;

    /// <summary>Hidden pixels grow by this before they are painted: a mark's edge is mixed with the art beside it.</summary>
    private const int Grow = 3;

    /// <summary>
    /// A gap inside the hidden pixels is painted too while it is at most this share of them. The restorer
    /// takes spots of a picture on a badge for art; a larger gap is art inside a frame.
    /// </summary>
    private const float MaxGap = 0.25f;

    /// <summary>How often a mark is gone over while it can still be seen. A third time changed nothing on the benchmark.</summary>
    private const int Turns = 2;

    /// <summary>Fewer hidden pixels than this are noise the restorer's own guess is good enough for.</summary>
    private const int MinHidden = 40;

    /// <summary>
    /// A pixel the restorer changed by more than <see cref="Changed"/> levels, with no more contrast than
    /// <see cref="Flat"/> within <see cref="Reach"/> pixels of it, is on ground where nothing is drawn. The
    /// faint rest of a mark shows most there, and the filler paints it without one.
    /// </summary>
    private const int Changed = 6;
    private const int Flat = 16;
    private const int Reach = 9;

    private readonly SemaphoreSlim _finding = new(1, 1);
    private readonly Model _detector = new(Path.Combine(folder, DetectorFile), threads: 1, logger);

    // A reader waits for these two.
    private readonly Model _restorer = new(Path.Combine(folder, RestorerFile), Math.Min(4, Environment.ProcessorCount), logger);
    private readonly Model _filler = new(Path.Combine(folder, FillerFile), Math.Min(4, Environment.ProcessorCount), logger);

    public WatermarkNet(ILogger<WatermarkNet> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName))
    {
    }

    public bool Available => !_detector.Failed && !_restorer.Failed && !_filler.Failed;

    public async Task<List<WatermarkFind>> FindAsync(byte[] page, int width, int height, CancellationToken ct)
    {
        await _finding.WaitAsync(ct);
        try
        {
            using var use = _detector.Use();
            if (use is null)
            {
                return [];
            }

            using var scaled = await ScaledAsync(page, width, height, ct);
            var scale = WatermarkCopies.Scale(width, height);
            return Find(use.Session, scaled, scale, width, height, ct)
                .ConvertAll(f => f with { Patch = WatermarkPatch.Cut(scaled, f.Whole, scale) });
        }
        finally
        {
            _finding.Release();
        }
    }

    public async Task LookAgainAsync(WatermarkCopies copies, int index, byte[] page, int width, int height, CancellationToken ct)
    {
        using var scaled = await ScaledAsync(page, width, height, ct);
        copies.Look(index, WatermarkPatch.Shades(scaled, 0, 0, scaled.Width, scaled.Height), scaled.Width, scaled.Height, width, height);
    }

    /// <summary>The page at the detector's working size.</summary>
    private static Task<NativeRaster> ScaledAsync(byte[] page, int width, int height, CancellationToken ct)
    {
        var scale = WatermarkCopies.Scale(width, height);
        var w = Math.Max(DetectorStep, (int)Math.Round(width * scale));
        var h = Math.Max(DetectorStep, (int)Math.Round(height * scale));
        return ImageWorkGate.RunAsync(
            () => Task.FromResult(Raster.DecodeScaledNative(page, w, h)), ImageWorkGate.Weigh(width, height), ct);
    }

    private static List<WatermarkFind> Find(InferenceSession session, NativeRaster page, double scale, int width, int height, CancellationToken ct)
    {
        var padded = RoundUp(page.Width, DetectorStep);
        var rows = RoundUp(page.Height, DetectorStep);
        var (mapWidth, mapHeight) = (padded / Cell, rows / Cell);
        var map = new float[mapWidth * mapHeight];
        var ink = new float[map.Length];
        var input = new byte[3 * padded * Math.Min(TileHeight, rows)];
        for (var top = 0; ; top += TileHeight - TileOverlap)
        {
            ct.ThrowIfCancellationRequested();
            var tile = Math.Min(TileHeight, rows - top);
            Planar(page, top, tile, padded, input);
            using var tensor = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, input.AsMemory(0, 3 * padded * tile), [1, 3, tile, padded]);
            using var run = new RunOptions();
            using var result = session.Run(run, session.InputNames, [tensor], session.OutputNames);

            // Two tiles meet in the middle of the rows they share, where both see enough on either side.
            var skip = top == 0 ? 0 : TileOverlap / Cell / 2;
            var output = result[0].GetTensorDataAsSpan<float>();
            var (from, count, to) = (skip * mapWidth, (tile / Cell - skip) * mapWidth, (top / Cell + skip) * mapWidth);
            output.Slice(from, count).CopyTo(map.AsSpan(to));
            output.Slice(tile / Cell * mapWidth + from, count).CopyTo(ink.AsSpan(to));
            if (top + TileHeight >= rows)
            {
                break;
            }
        }

        return WatermarkMap.Finds(map, ink, mapWidth, mapHeight, Floor, Cell / scale, width, height);
    }

    /// <summary>Rows of the page as three planes, its last column and row repeated past its edges.</summary>
    private static void Planar(NativeRaster page, int top, int rows, int width, byte[] planes)
    {
        var size = rows * width;
        for (var y = 0; y < rows; y++)
        {
            var row = page.Row(Math.Min(top + y, page.Height - 1));
            var at = y * width;
            for (var x = 0; x < width; x++, at++)
            {
                var i = Math.Min(x, page.Width - 1) * 3;
                planes[at] = row[i];
                planes[size + at] = row[i + 1];
                planes[2 * size + at] = row[i + 2];
            }
        }
    }

    public bool Restore(Span<byte> rgb, int width, int height, IReadOnlyList<WatermarkBox> boxes)
    {
        using var use = _restorer.Use();
        if (use is null)
        {
            return false;
        }

        var changed = false;
        for (var turn = 1; turn <= Turns && boxes.Count > 0; turn++)
        {
            var seen = new List<WatermarkBox>();
            foreach (var region in Regions(boxes, width, height))
            {
                var hidden = Restore(use.Session, rgb, width, region);
                foreach (var box in region.Boxes)
                {
                    Fill(rgb, width, height, region, box, hidden);
                }

                changed = true;
                if (turn < Turns)
                {
                    seen.AddRange(StillSeen(rgb, width, height, region));
                }
            }

            boxes = seen;
        }

        return changed;
    }

    /// <summary>The marks of a cleaned region the detector still sees.</summary>
    private IEnumerable<WatermarkBox> StillSeen(ReadOnlySpan<byte> rgb, int width, int height, Region region)
    {
        using var use = _detector.Use();
        if (use is null)
        {
            return [];
        }

        var scale = WatermarkCopies.Scale(width, height);
        var (w, h) = (region.Right - region.Left, region.Bottom - region.Top);
        using var scaled = Raster.CutScaledNative(
            rgb, width, region.Left, region.Top, region.Right, region.Bottom,
            Math.Max(DetectorStep, (int)Math.Round(w * scale)), Math.Max(DetectorStep, (int)Math.Round(h * scale)));
        var finds = Find(use.Session, scaled, scale, w, h, CancellationToken.None);
        return region.Boxes.Where(b => finds.Exists(f => Inside(f.Box, b)));

        // Half of the find on the mark: art beside it can look like one too.
        bool Inside(WatermarkBox find, WatermarkBox mark)
        {
            var across = Math.Min(find.Right + region.Left, mark.Right) - Math.Max(find.X + region.Left, mark.X);
            var down = Math.Min(find.Bottom + region.Top, mark.Bottom) - Math.Max(find.Y + region.Top, mark.Y);
            return across > 0 && down > 0 && 2L * across * down >= (long)find.Width * find.Height;
        }
    }

    internal sealed record Region(int Left, int Top, int Right, int Bottom, List<WatermarkBox> Boxes);

    /// <summary>What the restorer looks at: each mark with its surroundings, marks that lie close together in one look.</summary>
    internal static List<Region> Regions(IReadOnlyList<WatermarkBox> boxes, int width, int height)
    {
        var regions = new List<Region>();
        foreach (var box in boxes)
        {
            if (box.X >= width || box.Y >= height || box.Right <= 0 || box.Bottom <= 0)
            {
                continue;
            }

            var region = new Region(
                Math.Max(0, box.X - Context), Math.Max(0, box.Y - Context),
                Math.Min(width, box.Right + Context), Math.Min(height, box.Bottom + Context), [box]);
            while (regions.Find(r => r.Boxes.Exists(b => region.Boxes.Exists(c => Near(b, c)))) is { } other)
            {
                regions.Remove(other);
                region = new Region(
                    Math.Min(region.Left, other.Left), Math.Min(region.Top, other.Top),
                    Math.Max(region.Right, other.Right), Math.Max(region.Bottom, other.Bottom), [.. region.Boxes, .. other.Boxes]);
            }

            regions.Add(region);
        }

        return regions.ConvertAll(r =>
        {
            var (left, right) = Widen(r.Left, r.Right, width);
            var (top, bottom) = Widen(r.Top, r.Bottom, height);
            return new Region(left, top, right, bottom, r.Boxes);
        });

        // More of the page up to the next whole step, which a run would otherwise fill with nothing.
        static (int From, int To) Widen(int from, int to, int limit)
        {
            var length = Math.Min(limit, RoundUp(to - from, RestorerStep));
            from = Math.Min(from, limit - length);
            return (from, from + length);
        }

        static bool Near(WatermarkBox a, WatermarkBox b) =>
            a.X < b.Right + Context && b.X < a.Right + Context && a.Y < b.Bottom + Context && b.Y < a.Bottom + Context;
    }

    /// <summary>Brings back what shows through the marks of a region, in place, and gives the pixels of the region the filler does better.</summary>
    private static bool[] Restore(InferenceSession session, Span<byte> rgb, int width, Region region)
    {
        var (w, h) = (region.Right - region.Left, region.Bottom - region.Top);
        var (paddedWidth, paddedHeight) = (RoundUp(w, RestorerStep), RoundUp(h, RestorerStep));
        var size = paddedWidth * paddedHeight;
        var image = new float[3 * size];
        var mask = new float[size];
        for (var y = 0; y < paddedHeight; y++)
        {
            var row = rgb.Slice(((region.Top + Math.Min(y, h - 1)) * width + region.Left) * 3, w * 3);
            for (var x = 0; x < paddedWidth; x++)
            {
                var i = Math.Min(x, w - 1) * 3;
                var at = y * paddedWidth + x;
                image[at] = row[i] / 255f;
                image[size + at] = row[i + 1] / 255f;
                image[2 * size + at] = row[i + 2] / 255f;
            }
        }

        foreach (var box in region.Boxes)
        {
            var left = Math.Max(0, box.X - Margin - region.Left);
            var right = Math.Min(w, box.Right + Margin - region.Left);
            var bottom = Math.Min(h, box.Bottom + Margin - region.Top);
            for (var y = Math.Max(0, box.Y - Margin - region.Top); y < bottom; y++)
            {
                mask.AsSpan(y * paddedWidth + left, right - left).Fill(1);
            }
        }

        using var pixels = OrtValue.CreateTensorValueFromMemory(image, [1, 3, paddedHeight, paddedWidth]);
        using var where = OrtValue.CreateTensorValueFromMemory(mask, [1, 1, paddedHeight, paddedWidth]);
        using var run = new RunOptions();
        using var result = session.Run(run, ["img", "mask"], [pixels, where], session.OutputNames);
        var clean = result[0].GetTensorDataAsSpan<float>();
        var covered = result[1].GetTensorDataAsSpan<float>();
        var hidden = new bool[w * h];
        var changed = new bool[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var at = y * paddedWidth + x;
                if (mask[at] == 0)
                {
                    continue;
                }

                var i = ((region.Top + y) * width + region.Left + x) * 3;
                for (var band = 0; band < 3; band++)
                {
                    var level = Level(clean[band * size + at]);
                    changed[y * w + x] |= Math.Abs(level - rgb[i + band]) > Changed;
                    rgb[i + band] = level;
                }

                hidden[y * w + x] = covered[at] > 0.5f;
            }
        }

        AddFlat(rgb, width, region, changed, hidden);
        return hidden;
    }

    /// <summary>Adds the changed pixels on flat ground to <paramref name="hidden"/>, by the spread of the brightness in a window round each.</summary>
    private static void AddFlat(ReadOnlySpan<byte> rgb, int width, Region region, bool[] changed, bool[] hidden)
    {
        var (w, h) = (region.Right - region.Left, region.Bottom - region.Top);
        var sums = new long[w];
        var squares = new long[w];
        var rows = 0;
        for (var y = -Reach; y < h; y++)
        {
            Row(rgb, y + Reach, 1);
            Row(rgb, y - Reach - 1, -1);
            if (y < 0)
            {
                continue;
            }

            var (sum, square) = (0L, 0L);
            for (var x = -Reach; x < w; x++)
            {
                if (x + Reach < w)
                {
                    sum += sums[x + Reach];
                    square += squares[x + Reach];
                }

                if (x - Reach > 0)
                {
                    sum -= sums[x - Reach - 1];
                    square -= squares[x - Reach - 1];
                }

                if (x >= 0 && changed[y * w + x])
                {
                    long count = rows * (Math.Min(w - 1, x + Reach) - Math.Max(0, x - Reach) + 1);
                    hidden[y * w + x] |= square * count - sum * sum < Flat * Flat * count * count;
                }
            }
        }

        void Row(ReadOnlySpan<byte> pixels, int y, int sign)
        {
            if (y < 0 || y >= h)
            {
                return;
            }

            rows += sign;
            var row = pixels.Slice(((region.Top + y) * width + region.Left) * 3, w * 3);
            for (var x = 0; x < w; x++)
            {
                var grey = (row[x * 3] * 299 + row[x * 3 + 1] * 587 + row[x * 3 + 2] * 114) / 1000;
                sums[x] += sign * grey;
                squares[x] += sign * grey * grey;
            }
        }
    }

    private static byte Level(float value) => (byte)Math.Clamp((int)(value * 255f + 0.5f), 0, 255);

    /// <summary>
    /// Paints the hidden pixels of one mark from what surrounds them. They are cleared from
    /// <paramref name="hidden"/>, so marks that overlap are painted once.
    /// </summary>
    private void Fill(Span<byte> rgb, int width, int height, Region region, WatermarkBox box, bool[] hidden)
    {
        if (Hole(width, height, region, box, hidden) is not { } hole)
        {
            return;
        }

        using var use = _filler.Use();
        if (use is null)
        {
            return;
        }

        // A mark too large for the filler's square is shown to it smaller.
        var side = Math.Max(FillerSide, Math.Max(hole.Width, hole.Height) + 2 * Context);
        var (left, top) = (Start(hole.X, hole.Width, width), Start(hole.Y, hole.Height, height));
        var image = new float[3 * FillerSide * FillerSide];
        var mask = new float[FillerSide * FillerSide];
        for (var y = 0; y < FillerSide; y++)
        {
            var (y0, y1) = (y * side / FillerSide, (y + 1) * side / FillerSide);
            for (var x = 0; x < FillerSide; x++)
            {
                var (x0, x1) = (x * side / FillerSide, (x + 1) * side / FillerSide);
                var (r, g, b, any) = (0, 0, 0, false);
                for (var sy = y0; sy < y1; sy++)
                {
                    var row = Math.Min(top + sy, height - 1) * width;
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var i = (row + Math.Min(left + sx, width - 1)) * 3;
                        r += rgb[i];
                        g += rgb[i + 1];
                        b += rgb[i + 2];
                        any |= hole.Has(left + sx, top + sy);
                    }
                }

                var at = y * FillerSide + x;
                var full = 255f * (y1 - y0) * (x1 - x0);
                image[at] = r / full;
                image[mask.Length + at] = g / full;
                image[2 * mask.Length + at] = b / full;
                mask[at] = any ? 1 : 0;
            }
        }

        using var pixels = OrtValue.CreateTensorValueFromMemory(image, [1, 3, FillerSide, FillerSide]);
        using var where = OrtValue.CreateTensorValueFromMemory(mask, [1, 1, FillerSide, FillerSide]);
        using var run = new RunOptions();
        using var result = use.Session.Run(run, ["img", "hole_mask"], [pixels, where], use.Session.OutputNames);
        var painted = result[0].GetTensorDataAsSpan<float>();
        var step = (float)FillerSide / side;
        for (var y = hole.Y; y < hole.Y + hole.Height; y++)
        {
            for (var x = hole.X; x < hole.X + hole.Width; x++)
            {
                if (!hole.Has(x, y))
                {
                    continue;
                }

                var i = (y * width + x) * 3;
                var (fx, fy) = ((x - left + 0.5f) * step - 0.5f, (y - top + 0.5f) * step - 0.5f);
                for (var band = 0; band < 3; band++)
                {
                    rgb[i + band] = Level(Sample(painted.Slice(band * mask.Length, mask.Length), fx, fy));
                }
            }
        }

        // The square round the mark, moved to stay on the page where the page is large enough.
        int Start(int from, int length, int limit) =>
            limit <= side ? 0 : Math.Clamp(from + (length - side) / 2, 0, limit - side);

        static float Sample(ReadOnlySpan<float> plane, float x, float y)
        {
            var (x0, y0) = (Math.Clamp((int)MathF.Floor(x), 0, FillerSide - 1), Math.Clamp((int)MathF.Floor(y), 0, FillerSide - 1));
            var (x1, y1) = (Math.Min(x0 + 1, FillerSide - 1), Math.Min(y0 + 1, FillerSide - 1));
            var (dx, dy) = (Math.Clamp(x - x0, 0, 1), Math.Clamp(y - y0, 0, 1));
            var above = plane[y0 * FillerSide + x0] * (1 - dx) + plane[y0 * FillerSide + x1] * dx;
            var below = plane[y1 * FillerSide + x0] * (1 - dx) + plane[y1 * FillerSide + x1] * dx;
            return above * (1 - dy) + below * dy;
        }
    }

    /// <summary>Pixels of the page to paint, as a box and a flag for each pixel in it.</summary>
    private sealed record Holes(int X, int Y, int Width, int Height, bool[] On)
    {
        public bool Has(int x, int y) => x >= X && y >= Y && x < X + Width && y < Y + Height && On[(y - Y) * Width + x - X];
    }

    private static Holes? Hole(int width, int height, Region region, WatermarkBox box, bool[] hidden)
    {
        var stride = region.Right - region.Left;
        var (left, right) = (Math.Max(region.Left, box.X - Margin), Math.Min(region.Right, box.Right + Margin));
        var (top, bottom) = (Math.Max(region.Top, box.Y - Margin), Math.Min(region.Bottom, box.Bottom + Margin));
        var points = new List<(int X, int Y)>();
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                var at = (y - region.Top) * stride + x - region.Left;
                if (hidden[at])
                {
                    points.Add((x, y));
                    hidden[at] = false;
                }
            }
        }

        if (points.Count < MinHidden)
        {
            return null;
        }

        var (x0, y0) = (Math.Max(0, points.Min(p => p.X) - Grow), Math.Max(0, points.Min(p => p.Y) - Grow));
        var (x1, y1) = (Math.Min(width, points.Max(p => p.X) + Grow + 1), Math.Min(height, points.Max(p => p.Y) + Grow + 1));
        var on = new bool[(x1 - x0) * (y1 - y0)];
        foreach (var (px, py) in points)
        {
            var (from, to) = (Math.Max(x0, px - Grow), Math.Min(x1, px + Grow + 1));
            for (var y = Math.Max(y0, py - Grow); y < Math.Min(y1, py + Grow + 1); y++)
            {
                on.AsSpan((y - y0) * (x1 - x0) + from - x0, to - from).Fill(true);
            }
        }

        FillGaps(on, x1 - x0, y1 - y0);
        return new Holes(x0, y0, x1 - x0, y1 - y0, on);
    }

    /// <summary>Turns on each gap that lies wholly inside the pixels that are on, unless it is large beside them (<see cref="MaxGap"/>).</summary>
    internal static void FillGaps(bool[] on, int width, int height)
    {
        var room = MaxGap * on.Count(p => p);
        var seen = new bool[on.Length];
        var gap = new List<int>();
        for (var start = 0; start < on.Length; start++)
        {
            if (on[start] || seen[start])
            {
                continue;
            }

            gap.Clear();
            gap.Add(start);
            seen[start] = true;
            var open = false;
            for (var next = 0; next < gap.Count; next++)
            {
                var (y, x) = Math.DivRem(gap[next], width);
                open |= x == 0 || y == 0 || x == width - 1 || y == height - 1;
                Visit(x > 0, gap[next] - 1);
                Visit(x < width - 1, gap[next] + 1);
                Visit(y > 0, gap[next] - width);
                Visit(y < height - 1, gap[next] + width);
            }

            if (!open && gap.Count <= room)
            {
                gap.ForEach(at => on[at] = true);
            }
        }

        void Visit(bool inside, int at)
        {
            if (inside && !on[at] && !seen[at])
            {
                seen[at] = true;
                gap.Add(at);
            }
        }
    }

    private static int RoundUp(int value, int step) => (value + step - 1) / step * step;

    /// <summary>Unloads each network nothing has used for <paramref name="idleFor"/>. True when one went.</summary>
    public bool ReleaseIfIdle(TimeSpan idleFor) =>
        _detector.ReleaseIfIdle(idleFor) | _restorer.ReleaseIfIdle(idleFor) | _filler.ReleaseIfIdle(idleFor);

    public void Dispose()
    {
        _detector.Dispose();
        _restorer.Dispose();
        _filler.Dispose();
    }

    /// <summary>
    /// One network: loaded on first use, never unloaded under a run. It plans its memory for each input size
    /// the first time it sees one.
    /// </summary>
    private sealed class Model(string path, int threads, ILogger logger) : IDisposable
    {
        private readonly Lock _sync = new();
        private InferenceSession? _session;
        private int _running;
        private bool _disposed;
        private long _lastUsed;

        public bool Failed { get; private set; }

        public Lease? Use()
        {
            lock (_sync)
            {
                if (Failed || _disposed)
                {
                    return null;
                }

                if (_session is null)
                {
                    try
                    {
                        using var options = OnnxMemoryOptions.Create(threads, fixedShapes: true);
                        _session = new InferenceSession(path, options);
                    }
                    catch (Exception e) when (e is OnnxRuntimeException or IOException or UnauthorizedAccessException)
                    {
                        Failed = true;
                        logger.LogWarning(e, "Could not load the watermark model {Path}; pages keep their marks", path);
                        return null;
                    }
                }

                _running++;
                return new Lease(this, _session);
            }
        }

        private void Done()
        {
            lock (_sync)
            {
                _lastUsed = Environment.TickCount64;
                if (--_running == 0 && _disposed)
                {
                    Unload();
                }
            }
        }

        public bool ReleaseIfIdle(TimeSpan idleFor)
        {
            lock (_sync)
            {
                if (_session is null || _running > 0 || Environment.TickCount64 - _lastUsed < idleFor.TotalMilliseconds)
                {
                    return false;
                }

                Unload();
                return true;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                if (_running == 0)
                {
                    Unload();
                }
            }
        }

        private void Unload()
        {
            _session?.Dispose();
            _session = null;
        }

        public sealed class Lease(Model model, InferenceSession session) : IDisposable
        {
            public InferenceSession Session => session;

            public void Dispose() => model.Done();
        }
    }
}
