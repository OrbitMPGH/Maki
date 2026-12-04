using System.Numerics;
using System.Text;
using Maki.Core.Images;
using Maki.Metadata.Embedding;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;

namespace Maki.Api.Services.Ocr;

/// <summary>Reads the text on a page, for telling a scanlator's credit page from a publisher's.</summary>
public interface IPageTextReader
{
    /// <summary>False once the models turned out to be missing or broken; true before the first read.</summary>
    bool Available { get; }

    /// <summary>
    /// The text lines read off the top <paramref name="share"/> of the page (1 for all of it), joined
    /// with <c>" | "</c>, or null when the reader is not available or the page could not be read.
    /// Never throws for either.
    /// </summary>
    Task<string?> ReadAsync(byte[] image, double share, CancellationToken ct);

    /// <summary>
    /// <see cref="ReadAsync"/> on the bottom <paramref name="share"/> of the page instead of the top: a
    /// banner fused into the bottom of a chapter's last page.
    /// </summary>
    Task<string?> ReadBottomAsync(byte[] image, double share, CancellationToken ct);

    /// <summary>Loads the models now, so a read that follows does not wait for them. Never throws.</summary>
    Task PrepareAsync();
}

/// <summary>
/// PP-OCRv3 text detection and recognition (PaddleOCR, Apache-2.0; the ONNX files as RapidOCR 1.2.3
/// ships them) on the CPU, without OpenCV: connected components on the detector's map, each turned
/// into an oriented box by its principal direction, cut out upright and read in batches.
/// <para>
/// Ported from the reference in the git-ignored <c>research/credit-pages/2026-11-12-probe</c>
/// (<c>ocr_ref.py</c>, <c>OCR_SPEC.md</c>), which matched RapidOCR's own pipeline on the
/// hand-labelled credit pages. Change a constant only against that set.
/// </para>
/// <para>
/// Both sessions load on the first read and go after <see cref="IdleWindow"/> without one
/// (<see cref="ReleaseIfIdle"/>, from <c>UpscalerIdleUnloadJob</c>). One read runs at a time, and
/// only its decode runs under <see cref="ImageWorkGate"/>, taken after the reader's own lock.
/// </para>
/// </summary>
public sealed class PageTextReader : IPageTextReader, IDisposable
{
    public const string FolderName = "OcrModels";

    /// <summary>Bumped whenever the models or the reading steps change what text comes out; stored text below it is read again.</summary>
    public const int Version = 1;
    public const string DetectionFile = "ch_PP-OCRv3_det_infer.onnx";
    public const string RecognitionFile = "ch_PP-OCRv3_rec_infer.onnx";

    public static readonly TimeSpan IdleWindow = TimeSpan.FromMinutes(1);

    private const int ShortSide = 736;
    private const int LongSide = 1600;
    private const double MaxUpscale = 2.0;
    private const float Threshold = 0.3f;
    private const double BoxThreshold = 0.5;
    private const double Unclip = 1.6;
    private const double MinSide = 5;
    private const double AspectForAngle = 1.5;
    private const int MinComponentSide = 3;
    private const int LineHeight = 48;
    private const int LineWidth = 320;
    private const int Batch = 6;
    private const double TextScore = 0.5;

    /// <summary>A region taller than this many widths is read in tiles <see cref="TileWidths"/> widths tall.</summary>
    private const double TileAbove = 2.2;

    private const double TileWidths = 2.0;
    private const double TileStep = 1.8;

    /// <summary>Detection tiles larger than this shrink the shared CPU arena once the page finishes.</summary>
    private const int ShrinkAbovePixels = 900_000;

    /// <summary>
    /// Flush a large cached ORT arena before decoding images at or above this megapixel weight
    /// (over 7 MP, such as tall webtoon strips) so a large decode does not stack on top of it.
    /// </summary>
    private const int FlushBeforeDecodeMegapixels = 8;

    /// <summary>Minimum cached detection pixel area before a pre-decode flush is worthwhile.</summary>
    private const int FlushBeforeDecodeArenaPixels = 500_000;

    /// <summary>Initial chunk size for the shared <c>kSameAsRequested</c> CPU arena.</summary>
    private const int ArenaInitialChunkBytes = 4 * 1024 * 1024;

    /// <summary>Smallest valid recognition input width used to flush an unreferenced CPU arena when no boxes ran.</summary>
    private const int ArenaFlushWidth = 32;

    private static readonly float[] DetectionMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] DetectionStd = [0.229f, 0.224f, 0.225f];
    private static readonly IComparer<Box> BoxTopToBottomComparer = Comparer<Box>.Create(CompareBoxTopToBottom);

    private readonly string _folder;
    private readonly ILogger<PageTextReader> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Models? _models;
    private Scratch? _scratch;
    private volatile bool _failed;
    private int _disposed;
    private DateTime _lastUsedUtc;

    public PageTextReader(ILogger<PageTextReader> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName))
    {
    }

    public PageTextReader(ILogger<PageTextReader> logger, string folder)
    {
        _logger = logger;
        _folder = folder;
    }

    public bool Available => !_failed;

    internal bool HasScratch => _scratch is not null;

    public async Task PrepareAsync()
    {
        if (_failed || _models is not null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (_failed || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _models ??= Load();
            _lastUsedUtc = DateTime.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<string?> ReadAsync(byte[] image, double share, CancellationToken ct) => ReadAsync(image, share, bottom: false, ct);

    public Task<string?> ReadBottomAsync(byte[] image, double share, CancellationToken ct) => ReadAsync(image, share, bottom: true, ct);

    private async Task<string?> ReadAsync(byte[] image, double share, bool bottom, CancellationToken ct)
    {
        if (_failed || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_failed || Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            var models = _models ??= Load();
            if (models is null)
            {
                return null;
            }

            var scratch = _scratch ??= new Scratch();
            _lastUsedUtc = DateTime.UtcNow;
            try
            {
                var weight = ImageWorkGate.Weigh(image);
                if (models.UsesEnvArena &&
                    weight >= FlushBeforeDecodeMegapixels &&
                    models.ArenaMaxHeight * models.ArenaMaxWidth > FlushBeforeDecodeArenaPixels)
                {
                    FlushArena(models, scratch);
                }

                // Only the decode holds an image permit; inference runs outside the gate.
                using var page = await ImageWorkGate.RunAsync(
                    () => Task.FromResult(Decode(image, share, bottom)), weight, ct);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return null;
                }

                return Read(models, scratch, page);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogDebug(e, "Could not read the text on a page");
                return null;
            }
            finally
            {
                scratch.TrimOversized();
                _lastUsedUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Disposes both sessions and drops scratch buffers when nothing has read for <paramref name="idleFor"/>. True when they went.</summary>
    public bool ReleaseIfIdle(TimeSpan idleFor)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_gate.Wait(0))
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                _models is null ||
                (idleFor > TimeSpan.Zero && DateTime.UtcNow - _lastUsedUtc < idleFor))
            {
                return false;
            }

            _models.Dispose();
            _models = null;
            _scratch = null;
            if (idleFor > TimeSpan.Zero)
            {
                _logger.LogInformation("Unloaded the OCR models after {Minutes:F0} idle minute(s)", idleFor.TotalMinutes);
            }
            else
            {
                _logger.LogDebug("Unloaded the OCR models");
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Wait for any in-flight read or prepare to leave native ORT sessions before disposing them.
        // _gate is intentionally not disposed (no AvailableWaitHandle is allocated), so queued
        // callers wake up, see _disposed, and exit without throwing ObjectDisposedException.
        _gate.Wait();
        try
        {
            _models?.Dispose();
            _models = null;
            _scratch = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private Models? Load()
    {
        var detection = Path.Combine(_folder, DetectionFile);
        var recognition = Path.Combine(_folder, RecognitionFile);
        if (!File.Exists(detection) || !File.Exists(recognition))
        {
            _failed = true;
            _logger.LogInformation("OCR models not found in {Folder}; credit pages are judged by colour alone", _folder);
            return null;
        }

        OcrArenaLease? arenaLease = null;
        InferenceSession? det = null;
        InferenceSession? rec = null;
        RunOptions? normalRunOptions = null;
        RunOptions? shrinkRunOptions = null;
        try
        {
            // Two threads cost 20% less CPU than four for 12% longer reads (identical text); almost
            // every read is the background scan's, and a reader's cold search does at most a few.
            // Keep the CPU arena enabled: turning it off slows reads ~2.4x (471 ms vs 197 ms).
            // Detection and recognition run sequentially behind _gate and share one kSameAsRequested
            // env arena (with adaptive page-end shrinkage), avoiding power-of-two over-allocation and
            // keeping both sessions in one working set until ReleaseIfIdle unloads them.
            arenaLease = OcrArenaLease.TryAcquire();
            using var options = OnnxMemoryOptions.Create(
                intraOpThreads: Math.Clamp(Environment.ProcessorCount / 2, 1, 2), fixedShapes: false);
            options.EnableCpuMemArena = true;
            if (arenaLease is not null)
            {
                options.AddSessionConfigEntry("session.use_env_allocators", "1");
            }
            else
            {
                _logger.LogDebug("Shared OCR CPU arena could not be registered; using per-session arenas");
            }

            det = new InferenceSession(detection, options);
            rec = new InferenceSession(recognition, options);
            if (!rec.ModelMetadata.CustomMetadataMap.TryGetValue("character", out var list))
            {
                throw new InvalidDataException("The recognition model carries no character list");
            }

            normalRunOptions = new RunOptions();
            shrinkRunOptions = new RunOptions();
            shrinkRunOptions.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", "cpu:0");

            // Class 0 is the CTC blank, then the model's list, then a space.
            string[] characters = ["", .. list.Split('\n'), " "];
            return new Models(
                det, det.InputMetadata.Keys.First(),
                rec, rec.InputMetadata.Keys.First(),
                characters, normalRunOptions, shrinkRunOptions, arenaLease);
        }
        catch (Exception e)
        {
            det?.Dispose();
            rec?.Dispose();
            normalRunOptions?.Dispose();
            shrinkRunOptions?.Dispose();
            arenaLease?.Dispose();
            _failed = true;
            _logger.LogWarning(e, "Could not load the OCR models from {Folder}; credit pages are judged by colour alone", _folder);
            return null;
        }
    }

    /// <summary>
    /// The page as 8-bit sRGB with alpha flattened on white in native memory, cut to its top
    /// <paramref name="share"/>, or its bottom one. Like the top, the bottom is cut from the stored
    /// orientation (no EXIF rotation) and is at least 8 rows tall.
    /// </summary>
    internal static NativeRaster Decode(byte[] image, double share, bool bottom)
    {
        using var source = ImageCodec.Load(image, access: Enums.Access.Sequential);
        // The bottom rounds its top edge down, as the research read it, so it never starts inside the region.
        var rows = bottom ? source.Height - (int)Math.Floor(source.Height * (1 - share)) : (int)(source.Height * share);
        var height = share >= 1 ? source.Height : Math.Clamp(rows, Math.Min(8, source.Height), source.Height);
        using var cut = height == source.Height ? source.Copy() : source.Crop(0, bottom ? source.Height - height : 0, source.Width, height);
        using var srgb = cut.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        using var cast = flat.Cast(Enums.BandFormat.Uchar);
        using var rgb = cast.Bands switch
        {
            3 => cast.Copy(),
            > 3 => cast.ExtractBand(0, 3),
            _ => cast.Bandjoin(cast, cast),
        };
        return NativeRaster.FromVips(rgb);
    }

    private static string Read(Models models, Scratch scratch, NativeRaster page)
    {
        var lines = scratch.Lines;
        lines.Clear();
        var tiles = scratch.Tiles;
        ComputeTiles(page.Width, page.Height, tiles);
        var multiTile = tiles.Count > 1;

        for (var t = 0; t < tiles.Count; t++)
        {
            var (top, bottom) = tiles[t];
            var tileHeight = bottom - top;
            var tile = page.Rows(top, tileHeight);
            var detShape = DetectionShape(page.Width, tileHeight);

            if (models.UsesEnvArena &&
                models.ArenaMaxHeight > 0 &&
                (detShape.Height > models.ArenaMaxHeight || detShape.Width > models.ArenaMaxWidth))
            {
                FlushArena(models, scratch);
            }

            Boxes(models, scratch, tile, page.Width, tileHeight, detShape.Width, detShape.Height);
            if (models.UsesEnvArena)
            {
                if (detShape.Height > models.ArenaMaxHeight) models.ArenaMaxHeight = detShape.Height;
                if (detShape.Width > models.ArenaMaxWidth) models.ArenaMaxWidth = detShape.Width;
                if (multiTile || detShape.Height * detShape.Width > ShrinkAbovePixels)
                {
                    models.NeedsShrink = true;
                }
            }

            var isLastTile = t == tiles.Count - 1;
            var shrinkNow = models.UsesEnvArena && models.NeedsShrink && isLastTile;
            if (Recognise(models, scratch, tile, page.Width, tileHeight, lines, shrinkNow))
            {
                models.NeedsShrink = false;
                models.ArenaMaxHeight = 0;
                models.ArenaMaxWidth = 0;
            }
            else if (shrinkNow)
            {
                FlushArena(models, scratch);
            }
        }

        var joined = string.Join(" | ", lines);
        lines.Clear();
        return joined;
    }

    private static (int Height, int Width) DetectionShape(int w, int h)
    {
        var s = Math.Min(Math.Min((double)ShortSide / Math.Min(h, w), (double)LongSide / Math.Max(h, w)), MaxUpscale);
        var dw = Math.Max(32, (int)Math.Round(w * s / 32) * 32);
        var dh = Math.Max(32, (int)Math.Round(h * s / 32) * 32);
        return (dh, dw);
    }

    /// <summary>
    /// Runs a minimal recognition inference with <see cref="Models.ShrinkRunOptions"/> so ORT's
    /// <c>BFCArena::Shrink()</c> releases all unreferenced <c>cpu:0</c> arena regions.
    /// </summary>
    private static void FlushArena(Models models, Scratch scratch)
    {
        const int flushFloats = 3 * LineHeight * ArenaFlushWidth;
        var buf = scratch.RentRecInput(flushFloats);
        buf.AsSpan(0, flushFloats).Clear();
        var input = new DenseTensor<float>(buf.AsMemory(0, flushFloats), [1, 3, LineHeight, ArenaFlushWidth]);
        using var _ = models.Recognition.Run(
            [NamedOnnxValue.CreateFromTensor(models.RecognitionInput, input)],
            models.Recognition.OutputNames,
            models.ShrinkRunOptions);
        models.NeedsShrink = false;
        models.ArenaMaxHeight = 0;
        models.ArenaMaxWidth = 0;
    }

    private static void ComputeTiles(int width, int height, List<(int Top, int Bottom)> tiles)
    {
        tiles.Clear();
        if (height <= TileAbove * width)
        {
            tiles.Add((0, height));
            return;
        }

        var step = (int)(TileStep * width);
        var tall = (int)(TileWidths * width);
        var end = Math.Max(1, height - (int)((TileWidths - TileStep) * width));
        for (var y = 0; y < end; y += step)
        {
            tiles.Add((y, Math.Min(height, y + tall)));
        }
    }

    /// <summary>Oriented text boxes in the tile's own pixels, top to bottom, written into <see cref="Scratch.Boxes"/>.</summary>
    private static void Boxes(Models models, Scratch scratch, ReadOnlySpan<byte> tile, int w, int h, int dw, int dh)
    {
        var plane = dw * dh;
        var detFloats = 3 * plane;
        var detBuf = scratch.RentDetInput(detFloats);
        Resample.ResizeToDetectionTensor(tile, w, h, dw, dh, detBuf.AsSpan(0, detFloats), DetectionMean, DetectionStd, scratch.Resample);

        var input = new DenseTensor<float>(detBuf.AsMemory(0, detFloats), [1, 3, dh, dw]);
        // The map is read where ORT wrote it, so the results stay alive to the end: a copy was 5 MB of LOH a page.
        using var results = models.Detection.Run(
            [NamedOnnxValue.CreateFromTensor(models.DetectionInput, input)], models.Detection.OutputNames, models.NormalRunOptions);
        var output = results[0].AsTensor<float>();
        var mapH = output.Dimensions[2];
        var mapW = output.Dimensions[3];
        ReadOnlySpan<float> prob = output is DenseTensor<float> dense ? dense.Buffer.Span : output.ToArray();

        var total = mapW * mapH;
        var words = (total + 63) >> 6;
        var maskBits = scratch.RentMaskBits(words);
        maskBits.AsSpan(0, words).Clear();

        var thresholdVec = new Vector<float>(Threshold);
        var vecWidth = Vector<float>.Count;
        for (var y = 0; y < mapH; y++)
        {
            var row = y * mapW;
            var hasBelow = y + 1 < mapH;
            var x = 0;
            if (Vector.IsHardwareAccelerated && mapW >= vecWidth)
            {
                var limit = mapW - vecWidth;
                for (; x <= limit; x += vecWidth)
                {
                    if (!Vector.GreaterThanAny(new Vector<float>(prob.Slice(row + x, vecWidth)), thresholdVec))
                    {
                        continue;
                    }

                    for (var i = 0; i < vecWidth; i++)
                    {
                        var cx = x + i;
                        if (prob[row + cx] > Threshold)
                        {
                            MarkDilated2x2(maskBits, row + cx, cx, mapW, hasBelow);
                        }
                    }
                }
            }

            for (; x < mapW; x++)
            {
                if (prob[row + x] > Threshold)
                {
                    MarkDilated2x2(maskBits, row + x, x, mapW, hasBelow);
                }
            }
        }

        double fx = (double)w / mapW, fy = (double)h / mapH;
        var boxes = scratch.Boxes;
        boxes.Clear();
        var pixels = scratch.Pixels;
        var stack = scratch.Stack;
        stack.Clear();

        for (var wordIndex = 0; wordIndex < words; wordIndex++)
        {
            ulong word;
            while ((word = maskBits[wordIndex]) != 0)
            {
                var bit = BitOperations.TrailingZeroCount(word);
                var start = (wordIndex << 6) + bit;
                maskBits[wordIndex] = word & (word - 1);

                pixels.Clear();
                stack.Push(start);
                while (stack.Count > 0)
                {
                    var at = stack.Pop();
                    pixels.Add(at);
                    int ax = at % mapW, ay = at / mapW;
                    var nyStart = ay > 0 ? ay - 1 : 0;
                    var nyEnd = ay + 1 < mapH ? ay + 1 : mapH - 1;
                    var nxStart = ax > 0 ? ax - 1 : 0;
                    var nxEnd = ax + 1 < mapW ? ax + 1 : mapW - 1;
                    for (var ny = nyStart; ny <= nyEnd; ny++)
                    {
                        var nRow = ny * mapW;
                        for (var nx = nxStart; nx <= nxEnd; nx++)
                        {
                            var next = nRow + nx;
                            var nextWord = next >> 6;
                            var nextMask = 1UL << (next & 63);
                            if ((maskBits[nextWord] & nextMask) != 0)
                            {
                                maskBits[nextWord] &= ~nextMask;
                                stack.Push(next);
                            }
                        }
                    }
                }

                if (Component(pixels, prob, mapW, fx, fy, boxes.Count) is { } box)
                {
                    boxes.Add(box);
                }
            }
        }

        boxes.Sort(BoxTopToBottomComparer);
    }

    private static int CompareBoxTopToBottom(Box a, Box b)
    {
        var cmp = (a.Cy - a.Thickness / 2).CompareTo(b.Cy - b.Thickness / 2);
        if (cmp != 0) return cmp;
        cmp = a.Cx.CompareTo(b.Cx);
        return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
    }

    private static void MarkDilated2x2(ulong[] maskBits, int idx, int x, int mapW, bool hasBelow)
    {
        maskBits[idx >> 6] |= 1UL << (idx & 63);
        var hasRight = x + 1 < mapW;
        if (hasRight)
        {
            var rIdx = idx + 1;
            maskBits[rIdx >> 6] |= 1UL << (rIdx & 63);
        }

        if (hasBelow)
        {
            var bIdx = idx + mapW;
            maskBits[bIdx >> 6] |= 1UL << (bIdx & 63);
            if (hasRight)
            {
                var brIdx = bIdx + 1;
                maskBits[brIdx >> 6] |= 1UL << (brIdx & 63);
            }
        }
    }

    private static Box? Component(List<int> pixels, ReadOnlySpan<float> prob, int mapW, double fx, double fy, int order)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        double score = 0, mx = 0, my = 0;
        foreach (var at in pixels)
        {
            int x = at % mapW, y = at / mapW;
            (x0, x1, y0, y1) = (Math.Min(x0, x), Math.Max(x1, x), Math.Min(y0, y), Math.Max(y1, y));
            score += prob[at];
            mx += (x + 0.5) * fx;
            my += (y + 0.5) * fy;
        }

        if (Math.Min(x1 - x0 + 1, y1 - y0 + 1) < MinComponentSide || score / pixels.Count < BoxThreshold)
        {
            return null;
        }

        mx /= pixels.Count;
        my /= pixels.Count;
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var at in pixels)
        {
            var dx = (at % mapW + 0.5) * fx - mx;
            var dy = (at / mapW + 0.5) * fy - my;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }

        var theta = 0.5 * Math.Atan2(2 * sxy / pixels.Count, (sxx - syy) / pixels.Count);
        var (ux, uy) = (Math.Cos(theta), Math.Sin(theta));
        var (minU, maxU, minV, maxV) = Spans(pixels, mapW, fx, fy, mx, my, ux, uy);
        double length = maxU - minU + fx, thickness = maxV - minV + fy;
        if (length < AspectForAngle * thickness)
        {
            // Too square for its direction to mean anything: keep it upright.
            (ux, uy) = (1, 0);
            (minU, maxU, minV, maxV) = Spans(pixels, mapW, fx, fy, mx, my, ux, uy);
            (length, thickness) = (maxU - minU + fx, maxV - minV + fy);
        }

        double cu = (maxU + minU) / 2, cv = (maxV + minV) / 2;
        var cx = mx + cu * ux - cv * uy;
        var cy = my + cu * uy + cv * ux;
        var grow = length * thickness * Unclip / (2 * (length + thickness));
        length += 2 * grow;
        thickness += 2 * grow;
        if (Math.Min(length, thickness) < MinSide * fx)
        {
            return null;
        }

        if (thickness > length)
        {
            // A tall upright box is vertical text: read it top to bottom.
            (ux, uy, length, thickness) = (0, 1, thickness, length);
        }

        return new Box(cx, cy, ux, uy, length, thickness, order);
    }

    private static (double MinU, double MaxU, double MinV, double MaxV) Spans(
        List<int> pixels, int mapW, double fx, double fy, double mx, double my, double ux, double uy)
    {
        double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
        foreach (var at in pixels)
        {
            var dx = (at % mapW + 0.5) * fx - mx;
            var dy = (at / mapW + 0.5) * fy - my;
            var u = dx * ux + dy * uy;
            var v = -dx * uy + dy * ux;
            (minU, maxU, minV, maxV) = (Math.Min(minU, u), Math.Max(maxU, u), Math.Min(minV, v), Math.Max(maxV, v));
        }

        return (minU, maxU, minV, maxV);
    }

    private static (int Width, int Height) CropSize(Box box) =>
        (Math.Max(1, (int)Math.Round(box.Length)), Math.Max(1, (int)Math.Round(box.Thickness)));

    /// <summary>The box cut out upright into <see cref="Scratch.CropBuffer"/>: its length along x, its thickness along y, sampled bilinearly with edges repeated.</summary>
    private static (int Width, int Height) CropInto(ReadOnlySpan<byte> source, int w, int h, Box box, Scratch scratch)
    {
        var (wd, ht) = CropSize(box);
        double vx = -box.Uy, vy = box.Ux;
        var ox = box.Cx - box.Ux * box.Length / 2 - vx * box.Thickness / 2;
        var oy = box.Cy - box.Uy * box.Length / 2 - vy * box.Thickness / 2;
        var output = scratch.RentCropBuffer(wd * ht * 3);
        var maxX = w - 1;
        var maxY = h - 1;
        for (var y = 0; y < ht; y++)
        {
            var rowBase = y * wd;
            var vxY = vx * y;
            var vyY = vy * y;
            for (var x = 0; x < wd; x++)
            {
                // Keep (Ux * x + vx * y) + ox association identical to the reference crop.
                var sx = box.Ux * x + vxY + ox;
                var sy = box.Uy * x + vyY + oy;
                var ix = (int)Math.Floor(sx);
                var iy = (int)Math.Floor(sy);
                var ax = sx - ix;
                var ay = sy - iy;
                var oneMinusAx = 1 - ax;
                var oneMinusAy = 1 - ay;
                int xa = Math.Clamp(ix, 0, maxX), xb = Math.Clamp(ix + 1, 0, maxX);
                int ya = Math.Clamp(iy, 0, maxY), yb = Math.Clamp(iy + 1, 0, maxY);
                var yaW = ya * w;
                var ybW = yb * w;
                var o00 = (yaW + xa) * 3;
                var o01 = (yaW + xb) * 3;
                var o10 = (ybW + xa) * 3;
                var o11 = (ybW + xb) * 3;
                var dst = (rowBase + x) * 3;
                for (var c = 0; c < 3; c++)
                {
                    var top = source[o00 + c] * oneMinusAx + source[o01 + c] * ax;
                    var bottom = source[o10 + c] * oneMinusAx + source[o11 + c] * ax;
                    output[dst + c] = (byte)Math.Clamp(Math.Round(top * oneMinusAy + bottom * ay), 0, 255);
                }
            }
        }

        return (wd, ht);
    }

    /// <summary>
    /// Crops and recognises every box in <see cref="Scratch.Boxes"/> in batches of similar shape,
    /// appending accepted lines to <paramref name="lines"/>. Returns true if the arena was shrunk.
    /// </summary>
    private static bool Recognise(
        Models models, Scratch scratch, ReadOnlySpan<byte> tile, int tileWidth, int tileHeight,
        List<string> lines, bool shrinkOnLastBatch)
    {
        var boxes = scratch.Boxes;
        var count = boxes.Count;
        if (count == 0)
        {
            return false;
        }

        var order = scratch.RentOrder(count);
        var aspects = scratch.RentAspects(count);
        for (var i = 0; i < count; i++)
        {
            order[i] = i;
            var (wd, ht) = CropSize(boxes[i]);
            aspects[i] = (double)wd / ht;
        }

        // Stable O(n log n) sort matching Enumerable.Range(0, count).OrderBy(aspect).
        scratch.SortOrderByAspect(count);

        var results = scratch.RentResults(count);
        var shrunk = false;

        for (var b = 0; b < count; b += Batch)
        {
            var batchLen = Math.Min(Batch, count - b);
            var ratio = (double)LineWidth / LineHeight;
            for (var j = 0; j < batchLen; j++)
            {
                var a = aspects[order[b + j]];
                if (a > ratio)
                {
                    ratio = a;
                }
            }

            var width = (int)(LineHeight * ratio);
            var plane = LineHeight * width;
            var batchFloats = batchLen * 3 * plane;
            var recBuf = scratch.RentRecInput(batchFloats);
            recBuf.AsSpan(0, batchFloats).Clear();

            for (var j = 0; j < batchLen; j++)
            {
                var box = boxes[order[b + j]];
                var (wd, ht) = CropInto(tile, tileWidth, tileHeight, box, scratch);
                var rw = Math.Min(width, (int)Math.Ceiling((double)LineHeight * wd / ht));
                Resample.ResizeToRecognitionTensor(
                    scratch.CropBuffer.AsSpan(0, wd * ht * 3), wd, ht, rw, LineHeight, width,
                    recBuf.AsSpan(j * 3 * plane, 3 * plane), scratch.Resample);
            }

            var input = new DenseTensor<float>(recBuf.AsMemory(0, batchFloats), [batchLen, 3, LineHeight, width]);
            var isLastBatch = b + batchLen >= count;
            var runOptions = shrinkOnLastBatch && isLastBatch ? models.ShrinkRunOptions : models.NormalRunOptions;
            using var output = models.Recognition.Run(
                [NamedOnnxValue.CreateFromTensor(models.RecognitionInput, input)], models.Recognition.OutputNames, runOptions);
            if (shrinkOnLastBatch && isLastBatch)
            {
                shrunk = true;
            }

            var probs = output[0].AsTensor<float>();
            var steps = probs.Dimensions[1];
            var classes = probs.Dimensions[2];
            ReadOnlySpan<float> flat = probs is DenseTensor<float> dense ? dense.Buffer.Span : probs.ToArray();
            for (var j = 0; j < batchLen; j++)
            {
                results[order[b + j]] = DecodeCtc(
                    flat.Slice(j * steps * classes, steps * classes), steps, classes, models.Characters, scratch.TextBuilder);
            }
        }

        for (var i = 0; i < count; i++)
        {
            var (text, score) = results[i];
            if (score >= TextScore && !string.IsNullOrWhiteSpace(text))
            {
                lines.Add(text);
            }
        }

        results.AsSpan(0, count).Clear();
        return shrunk;
    }

    /// <summary>Greedy CTC: the best class per step, blanks and repeats dropped; the score is the mean of the kept steps.</summary>
    private static (string Text, double Score) DecodeCtc(
        ReadOnlySpan<float> probs, int steps, int classes, string[] characters, StringBuilder text)
    {
        text.Clear();
        double total = 0;
        var kept = 0;
        var previous = 0;
        var vecWidth = Vector<float>.Count;
        for (var t = 0; t < steps; t++)
        {
            var row = probs.Slice(t * classes, classes);
            var best = 0;
            var bestVal = row[0];
            var k = 1;
            if (Vector.IsHardwareAccelerated && classes > vecWidth)
            {
                var bestVec = new Vector<float>(bestVal);
                var limit = classes - vecWidth;
                for (; k <= limit; k += vecWidth)
                {
                    if (Vector.GreaterThanAny(new Vector<float>(row.Slice(k, vecWidth)), bestVec))
                    {
                        for (var i = 0; i < vecWidth; i++)
                        {
                            var v = row[k + i];
                            if (v > bestVal)
                            {
                                best = k + i;
                                bestVal = v;
                            }
                        }

                        bestVec = new Vector<float>(bestVal);
                    }
                }
            }

            for (; k < classes; k++)
            {
                var v = row[k];
                if (v > bestVal)
                {
                    best = k;
                    bestVal = v;
                }
            }

            if (best != 0 && best != previous)
            {
                text.Append(best < characters.Length ? characters[best] : "");
                total += bestVal;
                kept++;
            }

            previous = best;
        }

        return (text.ToString(), kept == 0 ? 0 : total / kept);
    }

    internal static (byte[] Pixels, int Width, int Height) CropForTest(
        ReadOnlySpan<byte> source, int width, int height,
        double cx, double cy, double ux, double uy, double length, double thickness)
    {
        var scratch = new Scratch();
        var (wd, ht) = CropInto(source, width, height, new Box(cx, cy, ux, uy, length, thickness, 0), scratch);
        return (scratch.CropBuffer.AsSpan(0, wd * ht * 3).ToArray(), wd, ht);
    }

    private readonly record struct Box(double Cx, double Cy, double Ux, double Uy, double Length, double Thickness, int Order);

    /// <summary>
    /// Reusable per-tile and per-batch scratch buffers owned behind <see cref="_gate"/>.
    /// Detection buffers (<c>_detInput</c>, <c>_maskBits</c>) are naturally bounded by
    /// <see cref="LongSide"/> and released on idle unload; unbounded recognition and component
    /// buffers are also trimmed after any oversized outlier page.
    /// </summary>
    private sealed class Scratch
    {
        private const int MaxRetainedCropBytes = 1 * 1024 * 1024;
        private const int MaxRetainedRecFloats = 1 * 1024 * 1024;
        private const int MaxRetainedComponentCapacity = 65_536;
        private const int MaxRetainedBoxArrays = 1024;

        public ResampleScratch Resample { get; } = new();
        public List<string> Lines { get; } = new(32);
        public List<(int Top, int Bottom)> Tiles { get; } = new(8);
        public List<Box> Boxes { get; } = new(64);
        public List<int> Pixels { get; } = new(1024);
        public Stack<int> Stack { get; } = new(1024);
        public StringBuilder TextBuilder { get; } = new(128);

        private float[] _detInput = [];
        private ulong[] _maskBits = [];
        public byte[] CropBuffer { get; private set; } = [];
        private float[] _recInput = [];
        private int[] _order = [];
        private double[] _aspects = [];
        private (string Text, double Score)[] _results = [];
        private readonly IComparer<int> _aspectComparer;

        public Scratch()
        {
            _aspectComparer = Comparer<int>.Create((a, b) =>
            {
                var cmp = _aspects[a].CompareTo(_aspects[b]);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }

        public void SortOrderByAspect(int count) => Array.Sort(_order, 0, count, _aspectComparer);

        public float[] RentDetInput(int required)
        {
            if (_detInput.Length < required)
            {
                _detInput = new float[required];
            }

            return _detInput;
        }

        public ulong[] RentMaskBits(int words)
        {
            if (_maskBits.Length < words)
            {
                _maskBits = new ulong[words];
            }

            return _maskBits;
        }

        public byte[] RentCropBuffer(int required)
        {
            if (CropBuffer.Length < required)
            {
                CropBuffer = new byte[required];
            }

            return CropBuffer;
        }

        public float[] RentRecInput(int required)
        {
            if (_recInput.Length < required)
            {
                _recInput = new float[required];
            }

            return _recInput;
        }

        public int[] RentOrder(int count)
        {
            if (_order.Length < count)
            {
                _order = new int[count];
            }

            return _order;
        }

        public double[] RentAspects(int count)
        {
            if (_aspects.Length < count)
            {
                _aspects = new double[count];
            }

            return _aspects;
        }

        public (string Text, double Score)[] RentResults(int count)
        {
            if (_results.Length < count)
            {
                _results = new (string, double)[count];
            }

            return _results;
        }

        public void TrimOversized()
        {
            Resample.TrimOversized();
            Lines.Clear();
            Tiles.Clear();
            Boxes.Clear();
            Pixels.Clear();
            Stack.Clear();
            TextBuilder.Clear();
            Array.Clear(_results);
            if (CropBuffer.Length > MaxRetainedCropBytes) CropBuffer = [];
            if (_recInput.Length > MaxRetainedRecFloats) _recInput = [];
            if (_order.Length > MaxRetainedBoxArrays) _order = [];
            if (_aspects.Length > MaxRetainedBoxArrays) _aspects = [];
            if (_results.Length > MaxRetainedBoxArrays) _results = [];
            if (Pixels.Capacity > MaxRetainedComponentCapacity) Pixels.TrimExcess();
            if (Stack.Capacity > MaxRetainedComponentCapacity) Stack.TrimExcess();
            if (TextBuilder.Capacity > 4096) TextBuilder.Capacity = 128;
        }
    }

    /// <summary>
    /// Ref-counted lease for the process-wide ORT CPU env arena (<c>kSameAsRequested</c>) shared
    /// between the detection and recognition sessions while any <see cref="PageTextReader"/> is loaded.
    /// </summary>
    private sealed class OcrArenaLease : IDisposable
    {
        private static readonly object Sync = new();
        private static int _users;
        private static OrtMemoryInfo? _memInfo;
        private static OrtArenaCfg? _arenaCfg;

        private int _disposed;

        private OcrArenaLease()
        {
        }

        public static OcrArenaLease? TryAcquire()
        {
            lock (Sync)
            {
                if (_users > 0)
                {
                    _users++;
                    return new OcrArenaLease();
                }

                OrtArenaCfg? cfg = null;
                OrtMemoryInfo? mem = null;
                try
                {
                    // arenaExtendStrategy = 1 (kSameAsRequested), initialChunkSizeBytes = 4 MiB.
                    cfg = new OrtArenaCfg(0, 1, ArenaInitialChunkBytes, -1);
                    mem = new OrtMemoryInfo(OrtMemoryInfo.allocatorCPU, OrtAllocatorType.ArenaAllocator, 0, OrtMemType.Default);
                    OrtEnv.Instance().CreateAndRegisterAllocator(mem, cfg);
                    _arenaCfg = cfg;
                    _memInfo = mem;
                    _users = 1;
                    return new OcrArenaLease();
                }
                catch (OnnxRuntimeException)
                {
                    mem?.Dispose();
                    cfg?.Dispose();
                    return null;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (Sync)
            {
                if (_users == 0 || --_users > 0)
                {
                    return;
                }

                var mem = _memInfo;
                var cfg = _arenaCfg;
                _memInfo = null;
                _arenaCfg = null;
                try
                {
                    if (mem is not null)
                    {
                        OrtEnv.Instance().UnregisterAllocator(mem);
                    }
                }
                catch (OnnxRuntimeException)
                {
                }
                finally
                {
                    mem?.Dispose();
                    cfg?.Dispose();
                }
            }
        }
    }

    private sealed class Models(
        InferenceSession detection,
        string detectionInput,
        InferenceSession recognition,
        string recognitionInput,
        string[] characters,
        RunOptions normalRunOptions,
        RunOptions shrinkRunOptions,
        OcrArenaLease? arenaLease)
        : IDisposable
    {
        public InferenceSession Detection { get; } = detection;
        public string DetectionInput { get; } = detectionInput;
        public InferenceSession Recognition { get; } = recognition;
        public string RecognitionInput { get; } = recognitionInput;
        public string[] Characters { get; } = characters;
        public RunOptions NormalRunOptions { get; } = normalRunOptions;
        public RunOptions ShrinkRunOptions { get; } = shrinkRunOptions;
        public bool UsesEnvArena => arenaLease is not null;
        public int ArenaMaxHeight { get; set; }
        public int ArenaMaxWidth { get; set; }
        public bool NeedsShrink { get; set; }

        public void Dispose()
        {
            Detection.Dispose();
            Recognition.Dispose();
            NormalRunOptions.Dispose();
            ShrinkRunOptions.Dispose();
            arenaLease?.Dispose();
        }
    }
}
