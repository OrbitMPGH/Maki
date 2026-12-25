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

    /// <summary>Paints the marks in <paramref name="boxes"/> out of an RGB image, in place. False when nothing was changed.</summary>
    bool Restore(Span<byte> rgb, int width, int height, IReadOnlyList<WatermarkBox> boxes);
}

/// <summary>
/// The two networks trained for this (<c>WatermarkModels/</c>) on the CPU. The detector sees a page
/// 768 px wide in tiles and gives a map of where marks are; the restorer gets a cut-out of the page with
/// the mark's box and gives the art back. Each loads on first use and goes after a while without one
/// (<see cref="ReleaseIfIdle"/>).
/// </summary>
public sealed class WatermarkNet(ILogger<WatermarkNet> logger, string folder) : IWatermarkNet, IDisposable
{
    public const string FolderName = "WatermarkModels";
    public const string DetectorFile = "marks-find.onnx";
    public const string RestorerFile = "marks-remove.onnx";

    /// <summary>Boxes below this are never reported.</summary>
    internal const float Floor = 0.4f;

    /// <summary>The width a page is shown to the detector at; a two-page spread gets twice that.</summary>
    private const int PageWidth = 768;
    private const int TileHeight = 1024;
    private const int TileOverlap = 128;

    /// <summary>One cell of the detector's map is 4 x 4 of its input.</summary>
    private const int Cell = 4;

    /// <summary>Input sides must be multiples of these: the detector halves its input five times, the restorer four.</summary>
    private const int DetectorStep = 32;
    private const int RestorerStep = 16;

    /// <summary>Page pixels round a mark's box the restorer may also change, since a box can cut a mark's rim.</summary>
    private const int Margin = 8;

    /// <summary>Page pixels round a mark the restorer sees, to carry the art on from.</summary>
    internal const int Context = 72;

    private readonly SemaphoreSlim _finding = new(1, 1);
    private readonly Model _detector = new(Path.Combine(folder, DetectorFile), threads: 1, logger);
    private readonly Model _restorer = new(Path.Combine(folder, RestorerFile), threads: 2, logger);

    public WatermarkNet(ILogger<WatermarkNet> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName))
    {
    }

    public bool Available => !_detector.Failed && !_restorer.Failed;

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

            var spread = width > height * 1.1 && width > 1400;
            var scale = PageWidth / (spread ? width / 2.0 : width);
            var w = Math.Max(DetectorStep, (int)Math.Round(width * scale));
            var h = Math.Max(DetectorStep, (int)Math.Round(height * scale));
            using var scaled = await ImageWorkGate.RunAsync(
                () => Task.FromResult(Raster.DecodeScaledNative(page, w, h)), ImageWorkGate.Weigh(width, height), ct);
            return Find(use.Session, scaled, scale, width, height, ct);
        }
        finally
        {
            _finding.Release();
        }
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
        foreach (var region in Regions(boxes, width, height))
        {
            Restore(use.Session, rgb, width, region);
            changed = true;
        }

        return changed;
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

        return regions;

        static bool Near(WatermarkBox a, WatermarkBox b) =>
            a.X < b.Right + Context && b.X < a.Right + Context && a.Y < b.Bottom + Context && b.Y < a.Bottom + Context;
    }

    private static void Restore(InferenceSession session, Span<byte> rgb, int width, Region region)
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
                rgb[i] = Level(clean[at]);
                rgb[i + 1] = Level(clean[size + at]);
                rgb[i + 2] = Level(clean[2 * size + at]);
            }
        }

        static byte Level(float value) => (byte)Math.Clamp((int)(value * 255f + 0.5f), 0, 255);
    }

    private static int RoundUp(int value, int step) => (value + step - 1) / step * step;

    /// <summary>Unloads each network nothing has used for <paramref name="idleFor"/>. True when one went.</summary>
    public bool ReleaseIfIdle(TimeSpan idleFor) => _detector.ReleaseIfIdle(idleFor) | _restorer.ReleaseIfIdle(idleFor);

    public void Dispose()
    {
        _detector.Dispose();
        _restorer.Dispose();
    }

    /// <summary>One network: loaded on first use, never unloaded under a run.</summary>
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
                        using var options = OnnxMemoryOptions.Create(threads, fixedShapes: false);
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
