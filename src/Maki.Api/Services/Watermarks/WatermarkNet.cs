using System.Buffers;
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

    /// <summary>
    /// How sure it is that a find is a mark and not something the comic drew, such as a clock, a sign or a
    /// message on a screen, 0 to 1. Slower than finding it, so only for the finds nothing else backs up.
    /// </summary>
    float Sure(NativeRaster page, WatermarkBox find);

    /// <summary>
    /// Works out a mark by itself from its cut-outs, and where its corner lies from the corner of the box it
    /// was found in. Null when they do not show one thing clearly enough.
    /// </summary>
    (WatermarkInk Ink, int X, int Y)? Learn(WatermarkCutouts cutouts, CancellationToken ct);

    /// <summary>
    /// Takes the marks out of an RGB image, in place. False when nothing was changed. When the image is only some rows
    /// of a page, <paramref name="pageHeight"/> is the page's own height, which says at what size to look at the result.
    /// </summary>
    bool Restore(Span<byte> rgb, int width, int height, IReadOnlyList<WatermarkSpot> spots, int? pageHeight = null);

    /// <summary>Unloads each network nothing has used for <paramref name="idleFor"/>, and the memory of the search. True when something went.</summary>
    bool ReleaseIfIdle(TimeSpan idleFor);
}

/// <summary>
/// Five small networks (<c>WatermarkModels/</c>) on the CPU. The detector sees a page 768 px wide in tiles
/// and gives a map of where marks are. The judge looks at a single find with what lies round it, and says
/// whether it is a mark or something the comic drew. The learner sees the copies of one mark and gives the mark by itself.
/// The restorer gets a cut-out of the page with the mark's box, and with the mark taken off it where that is
/// known; it brings back the art that shows through, and says which pixels the mark hides wholly. The filler
/// then paints those from what surrounds them. Where the detector still sees the mark after that, both go
/// over it once more. Each loads on first use and goes after a while without one (<see cref="ReleaseIfIdle"/>).
/// </summary>
public sealed class WatermarkNet(ILogger<WatermarkNet> logger, string folder) : IWatermarkNet, IDisposable
{
    public const string FolderName = "WatermarkModels";
    public const string DetectorFile = "marks-find.onnx";
    public const string JudgeFile = "marks-judge.onnx";
    public const string LearnerFile = "marks-learn.onnx";
    public const string RestorerFile = "marks-remove.onnx";
    public const string FillerFile = "marks-fill.onnx";

    /// <summary>Boxes below this are never reported.</summary>
    internal const float Floor = 0.3f;

    private const int TileHeight = 1024;
    private const int TileOverlap = 128;

    /// <summary>
    /// The judge's view: a find fills at most one part in <see cref="JudgeAcross"/> of its width and one in
    /// <see cref="JudgeDown"/> of its height, and it is never closer than a share of the page's width. It looks
    /// twice, the second time from farther off.
    /// </summary>
    private const int JudgeWidth = 320;
    private const int JudgeHeight = 224;
    private const double JudgeAcross = 1.6;
    private const double JudgeDown = 2;
    private const double JudgeLeast = 0.16;
    private static readonly double[] JudgeSizes = [1, 1.25];

    /// <summary>One cell of the detector's map is 4 x 4 of its input.</summary>
    private const int Cell = 4;

    /// <summary>
    /// Input sides are multiples of these. The detector halves its input five times and the restorer four, but a
    /// size a network has seen before runs in half the time (<see cref="Model"/>), so the restorer's are rounded
    /// further than it needs.
    /// </summary>
    private const int DetectorStep = 32;
    private const int RestorerStep = 32;

    /// <summary>The largest cut-out the restorer sees at once (about 300 MB). A larger one goes to it in squares of this many pixels a side, with <see cref="Context"/> round each.</summary>
    private const int MostRestored = 1 << 20;
    private const int RestorerSide = 832;

    /// <summary>Marks that lie close together are looked at in one go up to this many pixels.</summary>
    private const int MostTogether = 1 << 22;

    /// <summary>
    /// The learner takes a mark in pieces of at most this side, which share this many pixels: it holds every
    /// copy at once, so a large mark in one piece would take hundreds of megabytes.
    /// </summary>
    private const int LearnerSide = 320;
    private const int LearnerOverlap = 64;
    private const int LearnerStep = 32;

    /// <summary>How often a mark is worked out while its copies still move to better places.</summary>
    private const int LearnerTurns = 3;

    /// <summary>The estimate is sharpened at least twice, and on while a round still moves its opacity by more than this many levels (of 255) in the mean.</summary>
    private const int LearnerRounds = 10;
    private const float Settled = 2;

    /// <summary>A round that moves it by more than this share of what the round before did brings it no closer: it goes back and forth.</summary>
    private const float Closing = 0.7f;

    /// <summary>Page pixels round a mark the restorer sees while the mark is learned, <see cref="Context"/> after that.</summary>
    private const int LearnerContext = 40;

    /// <summary>Page pixels round a mark's box the restorer may also change, since a box can cut a mark's rim.</summary>
    private const int Margin = 8;

    /// <summary>Page pixels round a mark the restorer sees, to carry the art on from.</summary>
    internal const int Context = 72;

    /// <summary>The filler sees a hole with <see cref="Context"/> round it, its sides multiples of the step and at most this long.</summary>
    private const int FillerSide = 512;
    private const int FillerStep = 32;

    /// <summary>Hidden pixels grow by this before they are painted: a mark's edge is mixed with the art beside it.</summary>
    private const int Grow = 3;

    /// <summary>The edge of a known mark is taken off exactly, so on art only the pixels right beside the hidden ones are painted with them.</summary>
    private const int GrowKnown = 1;
    private const int EdgeReach = 3;
    private const float Solid = 0.9f;
    private const float HalfSolid = 0.4f;
    private const float EdgeStep = 0.04f;

    /// <summary>
    /// Past the rim of a known mark there is only what the page's compression smeared: this many pixels far, and at
    /// most this many levels brighter or darker. The restorer sometimes makes up more beside busy art.
    /// </summary>
    private const int Smear = 6;
    private const int MostSmear = 24;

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
    private const int Flat = 10;
    private const int Reach = 9;

    // One page at a time each, so the next one can be decoded meanwhile without more than that in memory.
    private readonly SemaphoreSlim _finding = new(1, 1);
    private readonly SemaphoreSlim _looking = new(1, 1);

    /// <summary>
    /// Most of a scan's time goes here, and it holds while someone reads. Two threads need 5% more processor time than
    /// one, four need 14% more and end a scan hardly sooner, since pages are not decoded that fast.
    /// </summary>
    private readonly Model _detector = new(Path.Combine(folder, DetectorFile), Math.Clamp(Environment.ProcessorCount / 2, 1, 2), logger);

    /// <summary>What the search of a page leaves for the next one. The shared pool would keep a set for every thread a page happened to run on.</summary>
    private ArrayPool<float> _room = NewRoom();

    /// <summary>Instance-scoped scratch pools reused across restore, fill, and StillSeen passes and dropped on idle unload.</summary>
    private readonly Lock _scratchSync = new();
    private ScratchPools? _scratch;
    private int _scratchActive;
    private long _scratchLastUsed;
    private bool _scratchDisposed;

    private static readonly float[] KnownFlag = [1f];
    private static readonly float[] UnknownFlag = [0f];

    /// <summary>The detector's input and the searched page in grey, used again for every page: as garbage they pile up faster than they are collected.</summary>
    private byte[] _input = [];
    private byte[] _grey = [];
    private long? _looked;
    private WatermarkCopies? _copies;

    private readonly Model _judge = new(Path.Combine(folder, JudgeFile), Math.Min(4, Environment.ProcessorCount), logger);
    private readonly Model _learner = new(Path.Combine(folder, LearnerFile), Math.Min(4, Environment.ProcessorCount), logger);

    // A reader waits for these two.
    private readonly Model _restorer = new(Path.Combine(folder, RestorerFile), Math.Min(4, Environment.ProcessorCount), logger);
    private readonly Model _filler = new(Path.Combine(folder, FillerFile), Math.Min(4, Environment.ProcessorCount), logger);

    public WatermarkNet(ILogger<WatermarkNet> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName))
    {
    }

    public bool Available => !_detector.Failed && !_judge.Failed && !_learner.Failed && !_restorer.Failed && !_filler.Failed;

    public async Task<List<WatermarkFind>> FindAsync(byte[] page, int width, int height, CancellationToken ct)
    {
        if (_detector.Failed)
        {
            return [];
        }

        using var scaled = await ScaledAsync(page, width, height, ct);
        await _finding.WaitAsync(ct);
        try
        {
            using var use = _detector.Use();
            if (use is null)
            {
                return [];
            }

            var scale = WatermarkCopies.Scale(width, height);
            using var scratch = AcquireScratch();
            return Find(use.Session, scaled, scale, width, height, ref _input, scratch.Pools, ct)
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
        await _looking.WaitAsync(ct);
        try
        {
            var (w, h) = (scaled.Width, scaled.Height);
            WatermarkPatch.Shades(scaled, 0, 0, w, h, Sized(ref _grey, w * h));
            scaled.Dispose();
            _copies = copies;
            copies.Look(index, _grey, w, h, width, height, _room);
        }
        finally
        {
            _looked = Environment.TickCount64;
            _looking.Release();
        }
    }

    public float Sure(NativeRaster page, WatermarkBox find)
    {
        using var judge = _judge.Use();
        if (judge is null)
        {
            return 1;
        }

        const int size = JudgeWidth * JudgeHeight;
        var viewBytes = JudgeSizes.Length * 4 * size;
        using var scratch = AcquireScratch();
        var pools = scratch.Pools;
        var views = pools.Bytes.Rent(viewBytes);
        try
        {
            for (var i = 0; i < JudgeSizes.Length; i++)
            {
                View(page, find, JudgeSizes[i], views.AsSpan(i * 4 * size, 4 * size));
            }

            using var tensor = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, views.AsMemory(0, viewBytes), [JudgeSizes.Length, 4, JudgeHeight, JudgeWidth]);
            using var run = new RunOptions();
            using var result = judge.Session.Run(run, judge.Session.InputNames, [tensor], judge.Session.OutputNames);
            var sure = result[0].GetTensorDataAsSpan<float>();
            return (sure[0] + sure[1]) / 2;
        }
        finally
        {
            pools.Bytes.Return(views);
        }
    }

    /// <summary>A find with what lies round it as three planes, grey past the page's edge, and a fourth that says where the find is.</summary>
    internal static void View(NativeRaster page, WatermarkBox find, double farther, Span<byte> planes)
    {
        const int size = JudgeWidth * JudgeHeight;
        const double shape = (double)JudgeHeight / JudgeWidth;
        planes[..(3 * size)].Fill(127);
        planes[(3 * size)..].Clear();
        var pageWidth = WatermarkCopies.WorkingWidth / WatermarkCopies.Scale(page.Width, page.Height);
        var width = farther * Math.Max(Math.Max(find.Width * JudgeAcross, find.Height * JudgeDown / shape), JudgeLeast * pageWidth);
        var scale = JudgeWidth / width;
        var (left, top) = ((int)Math.Floor(find.X + (find.Width - width) / 2.0), (int)Math.Floor(find.Y + (find.Height - width * shape) / 2.0));
        var (fromX, toX) = (Math.Max(0, left), Math.Min(page.Width, left + (int)Math.Round(width)));
        var (fromY, toY) = (Math.Max(0, top), Math.Min(page.Height, top + (int)Math.Round(width * shape)));
        using var scaled = Raster.CutScaledNative(
            page.Span, page.Width, fromX, fromY, toX, toY,
            Math.Max(1, (int)Math.Round((toX - fromX) * scale)), Math.Max(1, (int)Math.Round((toY - fromY) * scale)));
        var (atX, atY) = (Math.Min(JudgeWidth - 1, (int)Math.Round((fromX - left) * scale)), Math.Min(JudgeHeight - 1, (int)Math.Round((fromY - top) * scale)));
        for (var y = 0; y < Math.Min(scaled.Height, JudgeHeight - atY); y++)
        {
            var row = scaled.Row(y);
            for (var x = 0; x < Math.Min(scaled.Width, JudgeWidth - atX); x++)
            {
                var to = (atY + y) * JudgeWidth + atX + x;
                (planes[to], planes[size + to], planes[2 * size + to]) = (row[3 * x], row[3 * x + 1], row[3 * x + 2]);
            }
        }

        var (firstX, lastX) = (On(find.X - left, JudgeWidth), On(find.Right - left, JudgeWidth));
        for (var y = On(find.Y - top, JudgeHeight); y < On(find.Bottom - top, JudgeHeight); y++)
        {
            planes.Slice(3 * size + y * JudgeWidth + firstX, lastX - firstX).Fill(255);
        }

        int On(int pixel, int limit) => Math.Clamp((int)Math.Round(pixel * scale), 0, limit);
    }

    private static byte[] Sized(ref byte[] buffer, int size) => buffer.Length >= size ? buffer : buffer = new byte[size];

    /// <summary>The page at the detector's working size.</summary>
    private static Task<NativeRaster> ScaledAsync(byte[] page, int width, int height, CancellationToken ct)
    {
        var scale = WatermarkCopies.Scale(width, height);
        var w = Math.Max(DetectorStep, (int)Math.Round(width * scale));
        var h = Math.Max(DetectorStep, (int)Math.Round(height * scale));
        return ImageWorkGate.RunAsync(
            () => Task.FromResult(Raster.DecodeScaledNative(page, w, h)), Math.Max(ImageWorkGate.Weigh(width, height), ImageWorkGate.Weigh(w, h)), ct);
    }

    private static List<WatermarkFind> Find(
        InferenceSession session, NativeRaster page, double scale, int width, int height,
        ref byte[] input, ScratchPools pools, CancellationToken ct)
    {
        var (map, ink, mapWidth, mapHeight) = Maps(session, page, ref input, pools, ct);
        try
        {
            var mapLength = mapWidth * mapHeight;
            return WatermarkMap.Finds(
                map.AsSpan(0, mapLength), ink.AsSpan(0, mapLength),
                mapWidth, mapHeight, Floor, Cell / scale, width, height);
        }
        finally
        {
            pools.Floats.Return(map);
            pools.Floats.Return(ink);
        }
    }

    /// <summary>The detector's two maps of a page at its working size: how likely each cell is part of a mark, and of its ink.</summary>
    private static (float[] Map, float[] Ink, int Width, int Height) Maps(
        InferenceSession session, NativeRaster page, ref byte[] input, ScratchPools pools, CancellationToken ct)
    {
        var padded = RoundUp(page.Width, DetectorStep);
        var rows = RoundUp(page.Height, DetectorStep);
        var (mapWidth, mapHeight) = (padded / Cell, rows / Cell);
        var mapLength = mapWidth * mapHeight;
        var map = pools.Floats.Rent(mapLength);
        var ink = pools.Floats.Rent(mapLength);
        try
        {
            Sized(ref input, 3 * padded * Math.Min(TileHeight, rows));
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

            return (map, ink, mapWidth, mapHeight);
        }
        catch
        {
            pools.Floats.Return(map);
            pools.Floats.Return(ink);
            throw;
        }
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

    public (WatermarkInk Ink, int X, int Y)? Learn(WatermarkCutouts cutouts, CancellationToken ct)
    {
        using var learner = _learner.Use();
        using var restorer = _restorer.Use();
        if (learner is null || restorer is null || !cutouts.Align(WatermarkCopies.MinPages))
        {
            return null;
        }

        WatermarkInk? whole;
        do
        {
            whole = Learn(learner.Session, restorer.Session, cutouts, ct);
        }
        while (whole is not null && cutouts.Grow(whole));

        return whole is null ? null : cutouts.Settle(cutouts.Level(whole));
    }

    private WatermarkInk? Learn(InferenceSession learner, InferenceSession restorer, WatermarkCutouts cutouts, CancellationToken ct)
    {
        WatermarkInk whole;
        var turn = 0;
        do
        {
            var (colour, opacity) = Estimate(learner, cutouts, ct);
            whole = cutouts.Only(colour, opacity);
        }
        while ((++turn < LearnerTurns && cutouts.Refine(whole)) || cutouts.Grow(whole));

        // The network's answer is a little soft. With it the restorer brings the art back on every copy, and that gives the mark exactly.
        var first = whole;
        var blind = Restored((x, y) => new WatermarkSpot(cutouts.Found(x, y)));
        WatermarkBox? reached = null;
        var off = float.MaxValue;
        for (var round = 1; round <= LearnerRounds; round++)
        {
            if (whole.Trim() is not { } mark)
            {
                return null;
            }

            var seen = Around(reached, mark);
            reached = seen;
            var restored = Restored((x, y) => new WatermarkSpot(seen with { X = x + seen.X, Y = y + seen.Y }, mark.Ink, x + mark.X, y + mark.Y));
            var fit = cutouts.Fit(whole, restored, first, blind);
            var last = whole;
            whole = cutouts.Only(fit.Colour, fit.Opacity);
            var moved = cutouts.Refine(whole);
            var before = off;
            off = whole.Off(last);
            if (round > 1 && !moved && (off <= Settled || off > Closing * before) && whole.Trim() is { } now && Around(seen, now) == seen)
            {
                break;
            }
        }

        return whole;

        List<byte[]> Restored(Func<int, int, WatermarkSpot> spot)
        {
            using var scratch = AcquireScratch();
            var pools = scratch.Pools;
            var restored = new List<byte[]>();
            foreach (var (rgb, width, height, x, y) in cutouts.Copies())
            {
                ct.ThrowIfCancellationRequested();
                var (hidden, touched) = Restore(restorer, rgb, width, Regions([spot(x, y)], width, height, LearnerContext)[0], pools);
                pools.Bools.Return(hidden);
                pools.Bools.Return(touched);
                restored.Add(rgb);
            }

            return restored;
        }

        // A part the first estimate lacked comes out a little further each round. Its rim also comes and goes by a pixel, which is no growth.
        static WatermarkBox Around(WatermarkBox? before, (WatermarkInk Ink, int X, int Y) mark)
        {
            var now = new WatermarkBox(mark.X, mark.Y, mark.Ink.Width, mark.Ink.Height);
            var box = before ?? now;
            var (left, top) = (Math.Min(box.X, now.X), Math.Min(box.Y, now.Y));
            return new WatermarkBox(left, top, Math.Max(box.Right, now.Right) - left, Math.Max(box.Bottom, now.Bottom) - top);
        }
    }

    private static (byte[] Colour, byte[] Opacity) Estimate(InferenceSession session, WatermarkCutouts cutouts, CancellationToken ct)
    {
        var (width, height) = (cutouts.Width, cutouts.Height);
        var (colour, opacity) = (new byte[3 * width * height], new byte[width * height]);
        var (w, h) = (Math.Min(LearnerSide, RoundUp(width, LearnerStep)), Math.Min(LearnerSide, RoundUp(height, LearnerStep)));
        foreach (var top in Starts(height, h))
        {
            foreach (var left in Starts(width, w))
            {
                ct.ThrowIfCancellationRequested();
                var (copies, onPage) = cutouts.Planes(left, top, w, h);
                using var pixels = OrtValue.CreateTensorValueFromMemory(copies, [cutouts.Count, 3, h, w]);
                using var inside = OrtValue.CreateTensorValueFromMemory(onPage, [cutouts.Count, 1, h, w]);
                using var run = new RunOptions();
                using var result = session.Run(run, ["copies", "inside"], [pixels, inside], session.OutputNames);
                var ink = result[0].GetTensorDataAsSpan<float>();
                var cover = result[1].GetTensorDataAsSpan<float>();

                // Two pieces meet in the middle of what they share.
                for (var y = top == 0 ? 0 : LearnerOverlap / 2; y < Math.Min(h, height - top); y++)
                {
                    for (var x = left == 0 ? 0 : LearnerOverlap / 2; x < Math.Min(w, width - left); x++)
                    {
                        var (from, to) = (y * w + x, (top + y) * width + left + x);
                        opacity[to] = Level(cover[from]);
                        for (var band = 0; band < 3; band++)
                        {
                            colour[3 * to + band] = Level(ink[band * w * h + from]);
                        }
                    }
                }
            }
        }

        return (colour, opacity);

        static IEnumerable<int> Starts(int length, int side)
        {
            for (var at = 0; ; at += side - LearnerOverlap)
            {
                if (at + side >= length)
                {
                    yield return Math.Max(0, length - side);
                    yield break;
                }

                yield return at;
            }
        }
    }

    public bool Restore(Span<byte> rgb, int width, int height, IReadOnlyList<WatermarkSpot> spots, int? pageHeight = null)
    {
        var scale = WatermarkCopies.Scale(width, pageHeight ?? height);
        using var use = _restorer.Use();
        if (use is null)
        {
            return false;
        }

        // Known marks first and apart from the others: the restorer is told for a whole cut-out whether it gets one.
        using var scratch = AcquireScratch();
        var pools = scratch.Pools;
        var placed = Settle(rgb, width, height, spots);
        var changed = false;
        var again = new List<(Region Region, byte[] First)>();
        try
        {
            for (var turn = 1; turn <= Turns && placed.Count > 0; turn++)
            {
                var seen = new List<WatermarkSpot>();
                var known = placed.FindAll(s => s.Ink is not null);
                foreach (var found in placed.GroupBy(s => s.Ink is null).OrderBy(g => g.Key).SelectMany(g => Regions([.. g], width, height)))
                {
                    // A find on a known mark is mostly that mark again, which is off by now.
                    var region = found;
                    if (found.Spots[0].Ink is null && found.Spots.Exists(OnKnown))
                    {
                        var still = StillSeen(rgb, width, scale, found, pools).ToList();
                        region = found with { Spots = found.Spots.FindAll(s => !OnKnown(s) || still.Contains(s.Box)) };
                        if (region.Spots.Count == 0)
                        {
                            continue;
                        }
                    }

                    var isKnown = region.Spots[0].Ink is not null;
                    var before = isKnown ? CutPooled(rgb, width, region, pools) : null;
                    bool[]? hidden = null;
                    bool[]? touched = null;
                    try
                    {
                        try
                        {
                            (hidden, touched) = Restore(use.Session, rgb, width, region, pools);
                            AddFlat(rgb, width, region, touched, hidden, pools);
                            foreach (var spot in region.Spots)
                            {
                                if (!Fill(rgb, width, height, region, spot, hidden, pools))
                                {
                                    // Half a cleaning is no cleaning: the caller serves the page as it is.
                                    return false;
                                }
                            }
                        }
                        finally
                        {
                            if (hidden is not null) pools.Bools.Return(hidden);
                            if (touched is not null) pools.Bools.Return(touched);
                        }

                        changed = true;
                        if (turn == Turns)
                        {
                            continue;
                        }

                        var left = StillSeen(rgb, width, scale, region, pools).Select(b => new WatermarkSpot(b)).ToList();
                        if (isKnown && left.Count > 0)
                        {
                            // Going over a known mark again only blurs the art it gave back. When it can still be seen, what was
                            // learned of it is wrong here, and it is taken out of the page as it was, as an unknown one.
                            again.Add((region with { Spots = left }, CutPooled(rgb, width, region, pools)));
                            foreach (var spot in left)
                            {
                                PutBack(rgb, width, region, before!, spot.Box);
                            }
                        }

                        seen.AddRange(left);
                    }
                    finally
                    {
                        if (before is not null) pools.Bytes.Return(before);
                    }
                }

                placed = seen;

                bool OnKnown(WatermarkSpot spot) => known.Exists(k => 2 * Shared(k.Box, spot.Box) >= (long)spot.Box.Width * spot.Box.Height);
            }

            foreach (var (region, first) in again)
            {
                foreach (var box in StillSeen(rgb, width, scale, region, pools).ToList())
                {
                    PutBack(rgb, width, region, first, box);
                }
            }

            return changed;
        }
        finally
        {
            foreach (var (_, first) in again)
            {
                pools.Bytes.Return(first);
            }
        }
    }

    private static byte[] CutPooled(ReadOnlySpan<byte> rgb, int width, Region region, ScratchPools pools)
    {
        var row = (region.Right - region.Left) * 3;
        var pixels = pools.Bytes.Rent(row * (region.Bottom - region.Top));
        for (var y = region.Top; y < region.Bottom; y++)
        {
            rgb.Slice((y * width + region.Left) * 3, row).CopyTo(pixels.AsSpan((y - region.Top) * row));
        }

        return pixels;
    }

    /// <summary>Puts back what the page was when <paramref name="before"/> was cut from it, in a box and as far round it as the restorer may change it.</summary>
    private static void PutBack(Span<byte> rgb, int width, Region region, ReadOnlySpan<byte> before, WatermarkBox box)
    {
        var (left, right) = (Math.Max(region.Left, box.X - Margin), Math.Min(region.Right, box.Right + Margin));
        for (var y = Math.Max(region.Top, box.Y - Margin); y < Math.Min(region.Bottom, box.Bottom + Margin); y++)
        {
            before.Slice(((y - region.Top) * (region.Right - region.Left) + left - region.Left) * 3, (right - left) * 3)
                .CopyTo(rgb.Slice((y * width + left) * 3));
        }
    }

    /// <summary>The pixels two boxes share.</summary>
    private static long Shared(WatermarkBox a, WatermarkBox b) =>
        Math.Max(0L, Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X)) * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));

    /// <summary>
    /// Moves each known mark to its exact place on this page. One that fits nowhere near is taken out as an unknown
    /// one. Of two at one place, which are two estimates of one mark, the one that fits best stays: taken off twice,
    /// a mark leaves its opposite.
    /// </summary>
    private static List<WatermarkSpot> Settle(ReadOnlySpan<byte> rgb, int width, int height, IReadOnlyList<WatermarkSpot> spots)
    {
        var known = new List<(WatermarkSpot Spot, float Clear)>();
        var settled = new List<WatermarkSpot>();
        foreach (var spot in spots)
        {
            if (spot.Ink is { } ink && ink.Place(rgb, width, height, spot.X, spot.Y, WatermarkCutouts.Reach) is { Clear: > WatermarkCutouts.Fits } at)
            {
                var (left, top) = (Math.Max(0, at.X), Math.Max(0, at.Y));
                var (right, bottom) = (Math.Min(width, at.X + ink.Width), Math.Min(height, at.Y + ink.Height));
                known.Add((new WatermarkSpot(new WatermarkBox(left, top, right - left, bottom - top), ink, at.X, at.Y), at.Clear));
            }
            else
            {
                settled.Add(new WatermarkSpot(spot.Box));
            }
        }

        foreach (var (spot, _) in known.OrderByDescending(k => k.Clear))
        {
            if (!settled.Exists(s => s.Ink is not null && SamePlace(s.Box, spot.Box)))
            {
                settled.Add(spot);
            }
        }

        return settled;

        static bool SamePlace(WatermarkBox a, WatermarkBox b)
        {
            var shared = Shared(a, b);
            return 2 * shared > (long)a.Width * a.Height + (long)b.Width * b.Height - shared;
        }
    }

    /// <summary>The marks of a cleaned region the detector still sees.</summary>
    private IEnumerable<WatermarkBox> StillSeen(ReadOnlySpan<byte> rgb, int width, double scale, Region region, ScratchPools pools)
    {
        using var use = _detector.Use();
        if (use is null)
        {
            return [];
        }

        var (w, h) = (region.Right - region.Left, region.Bottom - region.Top);
        using var scaled = Raster.CutScaledNative(
            rgb, width, region.Left, region.Top, region.Right, region.Bottom,
            Math.Max(DetectorStep, (int)Math.Round(w * scale)), Math.Max(DetectorStep, (int)Math.Round(h * scale)));
        var padded = RoundUp(scaled.Width, DetectorStep);
        var rows = RoundUp(scaled.Height, DetectorStep);
        var input = pools.Bytes.Rent(3 * padded * Math.Min(TileHeight, rows));
        try
        {
            var finds = Find(use.Session, scaled, scale, w, h, ref input, pools, CancellationToken.None);
            return region.Spots.Select(s => s.Box).Where(b => finds.Exists(f => Inside(f.Box, b))).ToList();
        }
        finally
        {
            pools.Bytes.Return(input);
        }

        // Half of the find on the mark: art beside it can look like one too.
        bool Inside(WatermarkBox find, WatermarkBox mark)
        {
            var onPage = new WatermarkBox(find.X + region.Left, find.Y + region.Top, find.Width, find.Height);
            return 2 * Shared(onPage, mark) >= (long)find.Width * find.Height;
        }
    }

    internal sealed record Region(int Left, int Top, int Right, int Bottom, List<WatermarkSpot> Spots);

    /// <summary>What the restorer looks at: each mark with its surroundings, marks that lie close together in one look.</summary>
    internal static List<Region> Regions(IReadOnlyList<WatermarkSpot> spots, int width, int height, int context = Context)
    {
        var regions = new List<Region>();
        foreach (var spot in spots)
        {
            var box = spot.Box;
            if (box.X >= width || box.Y >= height || box.Right <= 0 || box.Bottom <= 0)
            {
                continue;
            }

            var region = new Region(
                Math.Max(0, box.X - context), Math.Max(0, box.Y - context),
                Math.Min(width, box.Right + context), Math.Min(height, box.Bottom + context), [spot]);
            while (regions.Find(r => Together(r, region) <= MostTogether && r.Spots.Exists(b => region.Spots.Exists(c => Near(b.Box, c.Box)))) is { } other)
            {
                regions.Remove(other);
                region = new Region(
                    Math.Min(region.Left, other.Left), Math.Min(region.Top, other.Top),
                    Math.Max(region.Right, other.Right), Math.Max(region.Bottom, other.Bottom), [.. region.Spots, .. other.Spots]);
            }

            regions.Add(region);
        }

        return regions.ConvertAll(r =>
        {
            var (left, right) = Widen(r.Left, r.Right, width);
            var (top, bottom) = Widen(r.Top, r.Bottom, height);
            return new Region(left, top, right, bottom, r.Spots);
        });

        // More of the page up to the next whole step, which a run would otherwise fill with nothing.
        static (int From, int To) Widen(int from, int to, int limit)
        {
            var length = Math.Min(limit, RoundUp(to - from, RestorerStep));
            from = Math.Min(from, limit - length);
            return (from, from + length);
        }

        static long Together(Region a, Region b) =>
            (long)(Math.Max(a.Right, b.Right) - Math.Min(a.Left, b.Left)) * (Math.Max(a.Bottom, b.Bottom) - Math.Min(a.Top, b.Top));

        static bool Near(WatermarkBox a, WatermarkBox b) =>
            a.X < b.Right + Context && b.X < a.Right + Context && a.Y < b.Bottom + Context && b.Y < a.Bottom + Context;
    }

    /// <summary>Brings back what shows through the marks of a region, in place, and gives the pixels of the region they hide wholly and those that changed.</summary>
    private static (bool[] Hidden, bool[] Changed) Restore(InferenceSession session, Span<byte> rgb, int width, Region region, ScratchPools pools)
    {
        var (w, h) = (region.Right - region.Left, region.Bottom - region.Top);
        if ((long)w * h > MostRestored)
        {
            return RestoreInParts(session, rgb, width, region, pools);
        }

        var (paddedWidth, paddedHeight) = (RoundUp(w, RestorerStep), RoundUp(h, RestorerStep));
        var size = paddedWidth * paddedHeight;
        var pixelCount = w * h;
        var image = pools.Floats.Rent(3 * size);
        var mask = pools.Floats.Rent(size);
        var ink = pools.Floats.Rent(3 * size);
        var opacity = pools.Floats.Rent(size);
        bool[]? hidden = null;
        bool[]? changed = null;
        bool[]? onMark = null;
        bool[]? dense = null;
        bool[]? edges = null;
        bool[]? grownEdges = null;
        try
        {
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

            mask.AsSpan(0, size).Clear();
            foreach (var (box, _, _, _) in region.Spots)
            {
                var left = Math.Max(0, box.X - Margin - region.Left);
                var right = Math.Min(w, box.Right + Margin - region.Left);
                var bottom = Math.Min(h, box.Bottom + Margin - region.Top);
                for (var y = Math.Max(0, box.Y - Margin - region.Top); y < bottom; y++)
                {
                    mask.AsSpan(y * paddedWidth + left, right - left).Fill(1);
                }
            }

            ink.AsSpan(0, 3 * size).Clear();
            opacity.AsSpan(0, size).Clear();
            foreach (var spot in region.Spots)
            {
                Lay(spot, region, ink, opacity, size, paddedWidth, w, h);
            }

            using var pixels = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, image.AsMemory(0, 3 * size), [1, 3, paddedHeight, paddedWidth]);
            using var where = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, mask.AsMemory(0, size), [1, 1, paddedHeight, paddedWidth]);
            using var mark = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, ink.AsMemory(0, 3 * size), [1, 3, paddedHeight, paddedWidth]);
            using var cover = OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance, opacity.AsMemory(0, size), [1, 1, paddedHeight, paddedWidth]);
            using var known = OrtValue.CreateTensorValueFromMemory(
                region.Spots[0].Ink is null ? UnknownFlag : KnownFlag, [1, 1, 1, 1]);
            using var run = new RunOptions();
            using var result = session.Run(run, ["img", "mask", "ink", "opacity", "known"], [pixels, where, mark, cover, known], session.OutputNames);
            var clean = result[0].GetTensorDataAsSpan<float>();
            var covered = result[1].GetTensorDataAsSpan<float>();
            hidden = pools.Bools.Rent(pixelCount);
            changed = pools.Bools.Rent(pixelCount);
            hidden.AsSpan(0, pixelCount).Clear();
            changed.AsSpan(0, pixelCount).Clear();
            var isKnown = region.Spots[0].Ink is not null;
            if (isKnown)
            {
                var onZero = pools.Bools.Rent(pixelCount);
                try
                {
                    FillOn(onZero, 0);
                    onMark = GrownPooled(onZero.AsSpan(0, pixelCount), w, h, Smear, pools);
                }
                finally
                {
                    pools.Bools.Return(onZero);
                }

                var onHalf = pools.Bools.Rent(pixelCount);
                try
                {
                    FillOn(onHalf, HalfSolid);
                    dense = GrownPooled(onHalf.AsSpan(0, pixelCount), w, h, 1, pools);
                }
                finally
                {
                    pools.Bools.Return(onHalf);
                }
            }

            Span<int> level = stackalloc int[3];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var at = y * paddedWidth + x;
                    if (mask[at] == 0 || onMark?[y * w + x] == false)
                    {
                        continue;
                    }

                    // In busy art the restorer can take more for hidden than a known mark hides. There the mark comes off by arithmetic.
                    var i = ((region.Top + y) * width + region.Left + x) * 3;
                    hidden[y * w + x] = covered[at] > 0.5f;
                    var thin = dense?[y * w + x] == false && hidden[y * w + x];
                    hidden[y * w + x] &= !thin;
                    for (var band = 0; band < 3; band++)
                    {
                        level[band] = Level(thin ? (image[band * size + at] - ink[band * size + at]) / (1 - opacity[at]) : clean[band * size + at]);
                    }

                    if (isKnown && opacity[at] == 0)
                    {
                        var brighter = Grey(level[0], level[1], level[2]) - Grey(rgb[i], rgb[i + 1], rgb[i + 2]);
                        var over = brighter - Math.Clamp(brighter, -MostSmear, MostSmear);
                        for (var band = 0; over != 0 && band < 3; band++)
                        {
                            level[band] = Math.Clamp(level[band] - over, 0, 255);
                        }
                    }

                    for (var band = 0; band < 3; band++)
                    {
                        changed[y * w + x] |= Math.Abs(level[band] - rgb[i + band]) > Changed;
                        rgb[i + band] = (byte)level[band];
                    }
                }
            }

            if (isKnown)
            {
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        if (opacity[y * paddedWidth + x] > Solid)
                        {
                            hidden[y * w + x] = true;
                        }
                    }
                }

                // Inside a wide even part a known mark comes off cleanly; only its edges can leave a trace on flat ground.
                edges = pools.Bools.Rent(pixelCount);
                edges.AsSpan(0, pixelCount).Clear();
                for (var y = 0; y < h - 1; y++)
                {
                    for (var x = 0; x < w - 1; x++)
                    {
                        var at = y * paddedWidth + x;
                        if (Step(at, at + 1) || Step(at, at + paddedWidth))
                        {
                            edges[y * w + x] = true;
                        }
                    }
                }

                grownEdges = GrownPooled(edges.AsSpan(0, pixelCount), w, h, EdgeReach, pools);
                for (var i = 0; i < pixelCount; i++)
                {
                    changed[i] &= grownEdges[i];
                }
            }

            var retHidden = hidden;
            var retChanged = changed;
            hidden = null;
            changed = null;
            return (retHidden, retChanged);

            // The pixels where the known marks are more opaque than a level.
            void FillOn(bool[] on, float above)
            {
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        on[y * w + x] = opacity[y * paddedWidth + x] > above;
                    }
                }
            }

            bool Step(int one, int other)
            {
                var step = Math.Abs(opacity[one] - opacity[other]);
                for (var band = 0; band < 3; band++)
                {
                    step = Math.Max(step, Math.Abs(ink[band * size + one] - ink[band * size + other]));
                }

                return step > EdgeStep;
            }
        }
        finally
        {
            pools.Floats.Return(image);
            pools.Floats.Return(mask);
            pools.Floats.Return(ink);
            pools.Floats.Return(opacity);
            if (onMark is not null) pools.Bools.Return(onMark);
            if (dense is not null) pools.Bools.Return(dense);
            if (edges is not null) pools.Bools.Return(edges);
            if (grownEdges is not null) pools.Bools.Return(grownEdges);
            if (hidden is not null) pools.Bools.Return(hidden);
            if (changed is not null) pools.Bools.Return(changed);
        }
    }

    /// <summary>As <see cref="Restore(InferenceSession, Span{byte}, int, Region, ScratchPools)"/>, square by square. Each one sees the page as it was round it.</summary>
    private static (bool[] Hidden, bool[] Changed) RestoreInParts(InferenceSession session, Span<byte> rgb, int width, Region region, ScratchPools pools)
    {
        var (w, h) = (region.Right - region.Left, region.Bottom - region.Top);
        var pixelCount = w * h;
        var before = CutPooled(rgb, width, region, pools);
        var hidden = pools.Bools.Rent(pixelCount);
        var changed = pools.Bools.Rent(pixelCount);
        hidden.AsSpan(0, pixelCount).Clear();
        changed.AsSpan(0, pixelCount).Clear();
        try
        {
            for (var y0 = 0; y0 < h; y0 += RestorerSide)
            {
                for (var x0 = 0; x0 < w; x0 += RestorerSide)
                {
                    var (x1, y1) = (Math.Min(w, x0 + RestorerSide), Math.Min(h, y0 + RestorerSide));
                    var part = new Region(Math.Max(0, x0 - Context), Math.Max(0, y0 - Context), Math.Min(w, x1 + Context), Math.Min(h, y1 + Context), []);
                    var (partWidth, partHeight) = (part.Right - part.Left, part.Bottom - part.Top);
                    foreach (var spot in region.Spots)
                    {
                        var box = spot.Box with { X = spot.Box.X - region.Left - part.Left, Y = spot.Box.Y - region.Top - part.Top };
                        if (box.X - Margin < partWidth && box.Right + Margin > 0 && box.Y - Margin < partHeight && box.Bottom + Margin > 0)
                        {
                            part.Spots.Add(spot with { Box = box, X = spot.X - region.Left - part.Left, Y = spot.Y - region.Top - part.Top });
                        }
                    }

                    if (part.Spots.Count == 0)
                    {
                        continue;
                    }

                    var pixels = CutPooled(before.AsSpan(0, 3 * pixelCount), w, part, pools);
                    bool[]? partHidden = null;
                    bool[]? partChanged = null;
                    try
                    {
                        (partHidden, partChanged) = Restore(session, pixels.AsSpan(0, 3 * partWidth * partHeight), partWidth, new Region(0, 0, partWidth, partHeight, part.Spots), pools);
                        for (var y = y0; y < y1; y++)
                        {
                            var (from, to) = ((y - part.Top) * partWidth + x0 - part.Left, y * w + x0);
                            pixels.AsSpan(3 * from, 3 * (x1 - x0)).CopyTo(rgb[(3 * ((region.Top + y) * width + region.Left + x0))..]);
                            partHidden.AsSpan(from, x1 - x0).CopyTo(hidden.AsSpan(to));
                            partChanged.AsSpan(from, x1 - x0).CopyTo(changed.AsSpan(to));
                        }
                    }
                    finally
                    {
                        pools.Bytes.Return(pixels);
                        if (partHidden is not null) pools.Bools.Return(partHidden);
                        if (partChanged is not null) pools.Bools.Return(partChanged);
                    }
                }
            }

            var retHidden = hidden;
            var retChanged = changed;
            hidden = null!;
            changed = null!;
            return (retHidden, retChanged);
        }
        finally
        {
            pools.Bytes.Return(before);
            if (hidden is not null) pools.Bools.Return(hidden);
            if (changed is not null) pools.Bools.Return(changed);
        }
    }

    /// <summary>Lays a known mark over the ones already in the region's planes.</summary>
    private static void Lay(WatermarkSpot spot, Region region, float[] ink, float[] opacity, int planeSize, int stride, int width, int height)
    {
        if (spot.Ink is not { } mark)
        {
            return;
        }

        var (left, top) = (spot.X - region.Left, spot.Y - region.Top);
        for (var y = Math.Max(0, -top); y < Math.Min(mark.Height, height - top); y++)
        {
            for (var x = Math.Max(0, -left); x < Math.Min(mark.Width, width - left); x++)
            {
                var from = y * mark.Width + x;
                var at = (top + y) * stride + left + x;
                var through = 1 - mark.Opacity[from] / 255f;
                opacity[at] = 1 - (1 - opacity[at]) * through;
                for (var band = 0; band < 3; band++)
                {
                    ink[band * planeSize + at] = ink[band * planeSize + at] * through + mark.Colour[3 * from + band] / 255f;
                }
            }
        }
    }

    private static bool[] GrownPooled(ReadOnlySpan<bool> on, int width, int height, int by, ScratchPools pools)
    {
        var grown = pools.Bools.Rent(on.Length);
        grown.AsSpan(0, on.Length).Clear();
        for (var at = 0; at < on.Length; at++)
        {
            if (on[at])
            {
                var (y, x) = Math.DivRem(at, width);
                for (var row = Math.Max(0, y - by); row < Math.Min(height, y + by + 1); row++)
                {
                    grown.AsSpan(row * width + Math.Max(0, x - by), Math.Min(width, x + by + 1) - Math.Max(0, x - by)).Fill(true);
                }
            }
        }

        return grown;
    }

    /// <summary>Adds the changed pixels on flat ground to <paramref name="hidden"/>, by the spread of the brightness in a window round each.</summary>
    internal static void AddFlat(ReadOnlySpan<byte> rgb, int width, Region region, bool[] changed, bool[] hidden) =>
        AddFlat(rgb, width, region, changed, hidden, new ScratchPools());

    private static void AddFlat(ReadOnlySpan<byte> rgb, int width, Region region, bool[] changed, bool[] hidden, ScratchPools pools)
    {
        var (w, h) = (region.Right - region.Left, region.Bottom - region.Top);
        bool[]? grownChanged = null;
        var activeChanged = changed;
        if (region.Spots[0].Ink is not null)
        {
            // The page's compression smears a mark's edge past the mark, which shows on flat ground only.
            grownChanged = GrownPooled(changed.AsSpan(0, w * h), w, h, Grow - GrowKnown, pools);
            activeChanged = grownChanged;
        }

        try
        {
            Span<long> sums = w <= 512 ? stackalloc long[w] : new long[w];
            Span<long> squares = w <= 512 ? stackalloc long[w] : new long[w];
            sums.Clear();
            squares.Clear();
            var rows = 0;
            for (var y = -Reach; y < h; y++)
            {
                Row(rgb, y + Reach, 1, sums, squares);
                Row(rgb, y - Reach - 1, -1, sums, squares);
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

                    if (x >= 0 && activeChanged[y * w + x])
                    {
                        long count = rows * (Math.Min(w - 1, x + Reach) - Math.Max(0, x - Reach) + 1);
                        hidden[y * w + x] |= square * count - sum * sum < Flat * Flat * count * count;
                    }
                }
            }

            void Row(ReadOnlySpan<byte> pixels, int y, int sign, Span<long> rowSums, Span<long> rowSquares)
            {
                if (y < 0 || y >= h)
                {
                    return;
                }

                rows += sign;
                var row = pixels.Slice(((region.Top + y) * width + region.Left) * 3, w * 3);
                for (var x = 0; x < w; x++)
                {
                    var grey = Grey(row[x * 3], row[x * 3 + 1], row[x * 3 + 2]);
                    rowSums[x] += sign * grey;
                    rowSquares[x] += sign * grey * grey;
                }
            }
        }
        finally
        {
            if (grownChanged is not null) pools.Bools.Return(grownChanged);
        }
    }

    private static int Grey(int red, int green, int blue) => (red * 299 + green * 587 + blue * 114) / 1000;

    private static byte Level(float value) => (byte)Math.Clamp((int)(value * 255f + 0.5f), 0, 255);

    /// <summary>
    /// Paints the hidden pixels of one mark from what surrounds them. They are cleared from
    /// <paramref name="hidden"/>, so marks that overlap are painted once. False when there was something to paint and no filler.
    /// </summary>
    private bool Fill(Span<byte> rgb, int width, int height, Region region, WatermarkSpot spot, bool[] hidden, ScratchPools pools)
    {
        if (Hole(width, height, region, spot, hidden, pools) is not { } hole)
        {
            return true;
        }

        try
        {
            using var use = _filler.Use();
            if (use is null)
            {
                return false;
            }

            // A mark too large for the filler is shown to it smaller: this many page pixels as FillerSide of its own.
            var side = Math.Max(FillerSide, Math.Max(hole.Width, hole.Height) + 2 * Context);
            var (across, down) = (Seen(hole.Width), Seen(hole.Height));
            var (left, top) = (Start(hole.X, hole.Width, across, width), Start(hole.Y, hole.Height, down, height));
            var planeSize = across * down;
            var image = pools.Floats.Rent(3 * planeSize);
            var mask = pools.Floats.Rent(planeSize);
            float[]? paint = null;
            byte[]? page = null;
            bool[]? on = null;
            try
            {
                for (var y = 0; y < down; y++)
                {
                    var (y0, y1) = (y * side / FillerSide, (y + 1) * side / FillerSide);
                    for (var x = 0; x < across; x++)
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

                        var at = y * across + x;
                        var full = 255f * (y1 - y0) * (x1 - x0);
                        image[at] = r / full;
                        image[planeSize + at] = g / full;
                        image[2 * planeSize + at] = b / full;
                        mask[at] = any ? 1 : 0;
                    }
                }

                using var pixels = OrtValue.CreateTensorValueFromMemory(
                    OrtMemoryInfo.DefaultInstance, image.AsMemory(0, 3 * planeSize), [1, 3, down, across]);
                using var where = OrtValue.CreateTensorValueFromMemory(
                    OrtMemoryInfo.DefaultInstance, mask.AsMemory(0, planeSize), [1, 1, down, across]);
                using var run = new RunOptions();
                using var result = use.Session.Run(run, ["img", "hole_mask"], [pixels, where], use.Session.OutputNames);
                var painted = result[0].GetTensorDataAsSpan<float>();
                var step = (float)FillerSide / side;
                var (x0Page, y0Page) = (Math.Max(0, hole.X - WatermarkTint.Rim), Math.Max(0, hole.Y - WatermarkTint.Rim));
                var (w, h) = (Math.Min(width, hole.X + hole.Width + WatermarkTint.Rim) - x0Page, Math.Min(height, hole.Y + hole.Height + WatermarkTint.Rim) - y0Page);
                var pixelCount = w * h;
                var channelCount = 3 * pixelCount;
                paint = pools.Floats.Rent(channelCount);
                page = pools.Bytes.Rent(channelCount);
                on = pools.Bools.Rent(pixelCount);
                paint.AsSpan(0, channelCount).Clear();
                for (var y = 0; y < h; y++)
                {
                    rgb.Slice(((y0Page + y) * width + x0Page) * 3, 3 * w).CopyTo(page.AsSpan(3 * y * w));
                    for (var x = 0; x < w; x++)
                    {
                        on[y * w + x] = hole.Has(x0Page + x, y0Page + y);
                        var (fx, fy) = ((x0Page + x - left + 0.5f) * step - 0.5f, (y0Page + y - top + 0.5f) * step - 0.5f);
                        for (var band = 0; on[y * w + x] && band < 3; band++)
                        {
                            paint[3 * (y * w + x) + band] = 255 * Sample(painted.Slice(band * planeSize, planeSize), fx, fy);
                        }
                    }
                }

                WatermarkTint.Match(paint.AsSpan(0, channelCount), page.AsSpan(0, channelCount), on.AsSpan(0, pixelCount), w, h);
                for (var i = 0; i < channelCount; i++)
                {
                    if (on[i / 3])
                    {
                        rgb[((y0Page + i / 3 / w) * width + x0Page + i / 3 % w) * 3 + i % 3] = Level(paint[i] / 255);
                    }
                }

                return true;
            }
            finally
            {
                pools.Floats.Return(image);
                pools.Floats.Return(mask);
                if (paint is not null) pools.Floats.Return(paint);
                if (page is not null) pools.Bytes.Return(page);
                if (on is not null) pools.Bools.Return(on);
            }

            int Seen(int length) => Math.Min(FillerSide, RoundUp((int)Math.Ceiling((length + 2 * Context) * (double)FillerSide / side), FillerStep));

            // What it sees lies round the hole, moved to stay on the page where the page is large enough.
            int Start(int from, int length, int seen, int limit)
            {
                var span = seen * side / FillerSide;
                return limit <= span ? 0 : Math.Clamp(from + (length - span) / 2, 0, limit - span);
            }

            float Sample(ReadOnlySpan<float> plane, float x, float y)
            {
                var (x0, y0) = (Math.Clamp((int)MathF.Floor(x), 0, across - 1), Math.Clamp((int)MathF.Floor(y), 0, down - 1));
                var (x1, y1) = (Math.Min(x0 + 1, across - 1), Math.Min(y0 + 1, down - 1));
                var (dx, dy) = (Math.Clamp(x - x0, 0, 1), Math.Clamp(y - y0, 0, 1));
                var above = plane[y0 * across + x0] * (1 - dx) + plane[y0 * across + x1] * dx;
                var below = plane[y1 * across + x0] * (1 - dx) + plane[y1 * across + x1] * dx;
                return above * (1 - dy) + below * dy;
            }
        }
        finally
        {
            pools.Bools.Return(hole.On);
        }
    }

    /// <summary>Pixels of the page to paint, as a box and a flag for each pixel in it.</summary>
    private sealed record Holes(int X, int Y, int Width, int Height, bool[] On)
    {
        public bool Has(int x, int y) => x >= X && y >= Y && x < X + Width && y < Y + Height && On[(y - Y) * Width + x - X];
    }

    private static Holes? Hole(int width, int height, Region region, WatermarkSpot spot, bool[] hidden, ScratchPools pools)
    {
        var box = spot.Box;
        var grow = spot.Ink is null ? Grow : GrowKnown;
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
                }
            }
        }

        if (points.Count < MinHidden)
        {
            return null;
        }

        points.ForEach(p => hidden[(p.Y - region.Top) * stride + p.X - region.Left] = false);
        var (x0, y0) = (Math.Max(0, points.Min(p => p.X) - grow), Math.Max(0, points.Min(p => p.Y) - grow));
        var (x1, y1) = (Math.Min(width, points.Max(p => p.X) + grow + 1), Math.Min(height, points.Max(p => p.Y) + grow + 1));
        var holeWidth = x1 - x0;
        var holeHeight = y1 - y0;
        var holeLength = holeWidth * holeHeight;
        var on = pools.Bools.Rent(holeLength);
        try
        {
            on.AsSpan(0, holeLength).Clear();
            foreach (var (px, py) in points)
            {
                var (from, to) = (Math.Max(x0, px - grow), Math.Min(x1, px + grow + 1));
                for (var y = Math.Max(y0, py - grow); y < Math.Min(y1, py + grow + 1); y++)
                {
                    on.AsSpan((y - y0) * holeWidth + from - x0, to - from).Fill(true);
                }
            }

            FillGaps(on.AsSpan(0, holeLength), holeWidth, holeHeight, pools.Bools);
            return new Holes(x0, y0, holeWidth, holeHeight, on);
        }
        catch
        {
            pools.Bools.Return(on);
            throw;
        }
    }

    /// <summary>Turns on each gap that lies wholly inside the pixels that are on, unless it is large beside them (<see cref="MaxGap"/>).</summary>
    internal static void FillGaps(bool[] on, int width, int height) =>
        FillGaps(on.AsSpan(), width, height, boolPool: null);

    private static void FillGaps(Span<bool> on, int width, int height, ArrayPool<bool>? boolPool)
    {
        var countOn = 0;
        for (var i = 0; i < on.Length; i++)
        {
            if (on[i]) countOn++;
        }

        var room = MaxGap * countOn;
        var seen = boolPool is not null ? boolPool.Rent(on.Length) : new bool[on.Length];
        try
        {
            seen.AsSpan(0, on.Length).Clear();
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
                    Visit(on, seen, gap, x > 0, gap[next] - 1);
                    Visit(on, seen, gap, x < width - 1, gap[next] + 1);
                    Visit(on, seen, gap, y > 0, gap[next] - width);
                    Visit(on, seen, gap, y < height - 1, gap[next] + width);
                }

                if (!open && gap.Count <= room)
                {
                    for (var i = 0; i < gap.Count; i++)
                    {
                        on[gap[i]] = true;
                    }
                }
            }
        }
        finally
        {
            if (boolPool is not null)
            {
                boolPool.Return(seen);
            }
        }

        static void Visit(ReadOnlySpan<bool> mask, bool[] visited, List<int> gap, bool inside, int at)
        {
            if (inside && !mask[at] && !visited[at])
            {
                visited[at] = true;
                gap.Add(at);
            }
        }
    }

    private static int RoundUp(int value, int step) => (value + step - 1) / step * step;

    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        var released = false;
        if (_looking.Wait(0))
        {
            if (_looked is { } at && Environment.TickCount64 - at >= idleFor.TotalMilliseconds)
            {
                // A paused search holds on to the old room by what it keeps.
                _copies?.Release();
                (_room, _grey, _looked, _copies, released) = (NewRoom(), [], null, null, true);
            }

            _looking.Release();
        }

        if (_finding.Wait(0))
        {
            if (_detector.ReleaseIfIdle(idleFor))
            {
                (_input, released) = ([], true);
            }

            _finding.Release();
        }

        var modelsReleased = _judge.ReleaseIfIdle(idleFor) | _learner.ReleaseIfIdle(idleFor) | _restorer.ReleaseIfIdle(idleFor) | _filler.ReleaseIfIdle(idleFor);
        lock (_scratchSync)
        {
            if (_scratch is not null && _scratchActive == 0 &&
                Environment.TickCount64 - _scratchLastUsed >= idleFor.TotalMilliseconds)
            {
                _scratch = null;
                released = true;
            }
        }

        return released | modelsReleased;
    }

    private static ArrayPool<float> NewRoom() => ArrayPool<float>.Create(1 << 23, 24);

    public void Dispose()
    {
        _detector.Dispose();
        _judge.Dispose();
        _learner.Dispose();
        _restorer.Dispose();
        _filler.Dispose();
        lock (_scratchSync)
        {
            _scratchDisposed = true;
            if (_scratchActive == 0)
            {
                _scratch = null;
            }
        }
    }

    private ScratchLease AcquireScratch()
    {
        lock (_scratchSync)
        {
            if (_scratchDisposed)
            {
                return new ScratchLease(this, new ScratchPools(), tracked: false);
            }

            _scratch ??= new ScratchPools();
            _scratchActive++;
            return new ScratchLease(this, _scratch, tracked: true);
        }
    }

    private void ReleaseScratch()
    {
        lock (_scratchSync)
        {
            _scratchLastUsed = Environment.TickCount64;
            if (--_scratchActive == 0 && _scratchDisposed)
            {
                _scratch = null;
            }
        }
    }

    internal void ClearScratchForTest()
    {
        lock (_scratchSync)
        {
            if (_scratchActive == 0)
            {
                _scratch = null;
            }
        }
    }

    private readonly struct ScratchLease(WatermarkNet owner, ScratchPools pools, bool tracked) : IDisposable
    {
        public ScratchPools Pools => pools;

        public void Dispose()
        {
            if (tracked)
            {
                owner.ReleaseScratch();
            }
        }
    }

    private sealed class ScratchPools
    {
        // Bounded instance-scoped pools dropped on idle unload so large restore buffers never pin
        // per-thread buckets inside ArrayPool<T>.Shared.
        public ArrayPool<float> Floats { get; } = ArrayPool<float>.Create(1 << 22, 4);
        public ArrayPool<byte> Bytes { get; } = ArrayPool<byte>.Create(1 << 22, 4);
        public ArrayPool<bool> Bools { get; } = ArrayPool<bool>.Create(1 << 21, 4);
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
