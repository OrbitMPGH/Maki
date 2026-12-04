using System.Buffers;
using Maki.Core.Images;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Quality;

/// <summary>
/// Tells whether a copy's pages were enlarged from a smaller original by a plain resize or an
/// upscaler. An enlarged page has no detail above its original's Nyquist frequency, so its radial
/// spectrum drops off at the original's size: at a quarter of the sampling rate for a 2x upscale.
/// The test compares the spectrum just above that frequency with the spectrum just below it, on the
/// busiest tile of a few pages.
/// </summary>
/// <remarks>
/// Idea from zzyil/AIO-Webtoon-Downloader (GPL-3.0, <c>sites/bw_signals.py</c> compute_upscaler_score).
/// Its own signals, a spectral bump at a quarter against an eighth of the sampling rate and one-sided
/// edge overshoot, pointed the wrong way on Maki's calibration pages, so only the radial spectrum is
/// kept. It reliably catches plain resizes and soft AI upscales; a crisp modern AI upscale saved at
/// high quality mostly passes as native. Calibration: <c>research/upscaled-copy-detection/2026-12-01-l1</c>
/// in the owner's checkout.
/// </remarks>
public static class UpscaleDetector
{
    /// <summary>Pages decoded per copy. Each costs one decode and one FFT of <see cref="TileSize"/>.</summary>
    public const int SamplePages = 3;

    public const int TileSize = 512;
    private const int MinTileSize = 256;

    /// <summary>A tile flatter than this (luma standard deviation) says nothing about detail.</summary>
    private const double MinTileDeviation = 12;

    /// <summary>Pages larger than this are skipped rather than decoded.</summary>
    private const long MaxPixels = 40_000_000;

    /// <summary>
    /// A copy whose median page falloff is below this reads as upscaled. Native pages sit at 0.17 to
    /// 0.50 (median 0.32), a plain 2x resize at 0.06 to 0.17; of 156 wide library copies only a page
    /// of a flat dot pattern crossed it.
    /// </summary>
    public const double FalloffThreshold = 0.15;

    /// <summary>
    /// Copies narrower than this are never called upscaled: a native colour webtoon at 700 to 1100 px
    /// is smooth enough to look like one, and a narrow copy earns few resolution points to take back.
    /// </summary>
    public const int MinWidth = 1200;

    /// <summary>A copy the check read as not enlarged. No verdict (narrow, unreadable, converted) is null, never this.</summary>
    public const double Native = 1.0;

    /// <summary>
    /// What an upscaled copy is taken to be enlarged by. The test cannot tell 1.5x from 2x reliably,
    /// and 2x is what waifu2x, Real-ESRGAN and the other common upscalers produce.
    /// </summary>
    public const double Upscaled = 2.0;

    /// <summary>A page file larger than this is skipped rather than read.</summary>
    public const long MaxPageBytes = 48L * 1024 * 1024;

    /// <summary>Whether a copy this wide can get a verdict at all; narrower ones are never read.</summary>
    public static bool Judges(int? medianWidth) => medianWidth is >= MinWidth;

    /// <summary>
    /// The copy's verdict: <see cref="Upscaled"/> or <see cref="Native"/>, null when it is narrower
    /// than <see cref="MinWidth"/> (nothing is read then) or no page could be read. Pages are
    /// enumerated one at a time, so a lazy sequence holds only the page being analysed.
    /// </summary>
    public static async Task<double?> FactorOfAsync(IEnumerable<byte[]> pages, int? medianWidth, CancellationToken ct = default)
    {
        if (!Judges(medianWidth))
        {
            return null;
        }

        var falloffs = new List<double>();
        foreach (var page in pages)
        {
            if (await AnalyseAsync(page, ct) is { } falloff)
            {
                falloffs.Add(falloff);
            }
        }

        return Combine(falloffs, medianWidth);
    }

    /// <summary>The median of the pages' falloffs against <see cref="FalloffThreshold"/>; null for no pages or a narrow copy.</summary>
    public static double? Combine(IReadOnlyCollection<double> falloffs, int? medianWidth)
    {
        if (falloffs.Count == 0 || !Judges(medianWidth))
        {
            return null;
        }

        return Median(falloffs) < FalloffThreshold ? Upscaled : Native;
    }

    /// <summary>
    /// The page's falloff at a quarter of the sampling rate, or null when it does not decode, is too
    /// small or too large, or is flat throughout (a blank or solid page). The decode holds
    /// <see cref="ImageWorkGate"/> at the page's weight, so a backfill over a large library never
    /// decodes more pages at once than the reader's budget allows; the FFT runs after it is released.
    /// Never call it from inside gated work: the gate is not reentrant.
    /// </summary>
    public static Task<double?> AnalyseAsync(byte[] page, CancellationToken ct = default) =>
        AnalyseAsync(page.AsMemory(), ct);

    /// <inheritdoc cref="AnalyseAsync(byte[], CancellationToken)"/>
    internal static async Task<double?> AnalyseAsync(ReadOnlyMemory<byte> page, CancellationToken ct = default)
    {
        if (ImageCodec.TryShape(page.Span) is not { } shape ||
            (long)shape.Width * shape.Height > MaxPixels ||
            Math.Min(shape.Width, shape.Height) < MinTileSize)
        {
            return null;
        }

        var floats = Floats;
        float[]? tile = null;
        try
        {
            int size;
            using (await ImageWorkGate.HoldAsync(ImageWorkGate.Weigh(shape.Width, shape.Height), ct))
            {
                try
                {
                    using var loaded = ImageCodec.Load(page.Span, failOn: Enums.FailOn.None);
                    (tile, size) = BusiestTile(loaded, floats);
                }
                catch (VipsException)
                {
                    return null;
                }
            }

            if (tile is null)
            {
                return null;
            }

            AfterTileForTest.Value?.Invoke();
            return Falloff(RadialSpectrum(tile, size), size, Upscaled);
        }
        finally
        {
            if (tile is not null) floats.Return(tile);
        }
    }

    /// <summary>Runs between renting the tile and the FFT, on the flow that set it.</summary>
    internal static readonly AsyncLocal<Action?> AfterTileForTest = new();

    private static volatile ArrayPool<float> _floats = NewFloats();
    private static volatile ArrayPool<double> _doubles = NewDoubles();

    private static ArrayPool<float> Floats => _floats;

    private static ArrayPool<double> Doubles => _doubles;

    private static ArrayPool<float> NewFloats() => ArrayPool<float>.Create(TileSize * TileSize, 2);

    private static ArrayPool<double> NewDoubles() => ArrayPool<double>.Create(TileSize * TileSize, 4);

    /// <summary>
    /// Replaces the tile and FFT pools so their buffers (about 5 MB on the large object heap once a
    /// check has run) are freed on the next collect. Called by the measure backfill's deferred collect,
    /// just before it collects; a check still running returns its buffers to the pool it rented them from.
    /// </summary>
    public static void ResetPools()
    {
        _floats = NewFloats();
        _doubles = NewDoubles();
    }

    /// <summary>
    /// The square tile with the most luma variance among a 3 x 3 grid over the page, in a buffer rented
    /// from <paramref name="floats"/> as floats with the mean removed. Null when every tile is flat. The
    /// luma pipeline is point operations over the decoded page, so each probe computes only its own tile
    /// and the whole luma plane is never copied; only the chosen tile is materialised.
    /// </summary>
    private static unsafe (float[]? Tile, int Size) BusiestTile(VipsImage loaded, ArrayPool<float> floats)
    {
        var size = TileSize;
        while (size > Math.Min(loaded.Width, loaded.Height)) size /= 2;
        if (size < MinTileSize) return (null, 0);

        using var flat = loaded.HasAlpha() ? loaded.Flatten(background: [255, 255, 255]) : loaded.Copy();
        using var grey = flat.Bands >= 3 ? flat.Colourspace(Enums.Interpretation.Bw) : flat.Copy();
        using var band = grey.Bands > 1 ? grey.ExtractBand(0) : grey.Copy();
        using var luma = band.Format == Enums.BandFormat.Uchar ? band.Copy() : band.Cast(Enums.BandFormat.Uchar);

        (int Left, int Top)? best = null;
        var bestDeviation = MinTileDeviation;
        for (var gy = 0; gy < 3; gy++)
        for (var gx = 0; gx < 3; gx++)
        {
            var left = (luma.Width - size) * (gx + 1) / 4;
            var top = (luma.Height - size) * (gy + 1) / 4;
            using var crop = luma.Crop(left, top, size, size);
            var deviation = crop.Deviate();
            if (deviation <= bestDeviation) continue;
            bestDeviation = deviation;
            best = (left, top);
        }

        if (best is not { } at)
        {
            return (null, 0);
        }

        using var region = luma.Crop(at.Left, at.Top, size, size);
        using var chosen = region.CopyMemory();
        var mean = chosen.Avg();
        var count = size * size;
        var tile = floats.Rent(count);
        var pixels = chosen.WriteToMemory(out var length);
        try
        {
            var bytes = new ReadOnlySpan<byte>((void*)pixels, (int)Math.Min((ulong)count, length));
            for (var i = 0; i < bytes.Length; i++) tile[i] = (float)(bytes[i] - mean);
        }
        catch
        {
            floats.Return(tile);
            throw;
        }
        finally
        {
            global::NetVips.NetVips.Free(pixels);
        }

        return (tile, size);
    }

    /// <summary>Mean FFT magnitude per integer radius, of the Hann-windowed tile. The two grids are pooled.</summary>
    internal static double[] RadialSpectrum(float[] tile, int n)
    {
        var doubles = Doubles;
        var re = doubles.Rent(n * n);
        var im = doubles.Rent(n * n);
        try
        {
            return RadialSpectrum(tile, n, re, im);
        }
        finally
        {
            doubles.Return(re);
            doubles.Return(im);
        }
    }

    private static double[] RadialSpectrum(float[] tile, int n, double[] re, double[] im)
    {
        Array.Clear(im, 0, n * n);
        var window = new double[n];
        for (var i = 0; i < n; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
        for (var y = 0; y < n; y++)
        for (var x = 0; x < n; x++)
            re[y * n + x] = tile[y * n + x] * window[x] * window[y];

        Fft.Transform2D(re, im, n);

        var half = n / 2;
        var sums = new double[half + 1];
        var counts = new int[half + 1];
        for (var y = 0; y < n; y++)
        {
            var fy = y < half ? y : y - n;
            for (var x = 0; x < n; x++)
            {
                var fx = x < half ? x : x - n;
                var r = (int)Math.Sqrt(fx * fx + fy * fy);
                if (r > half) continue;
                var i = y * n + x;
                sums[r] += Math.Sqrt(re[i] * re[i] + im[i] * im[i]);
                counts[r]++;
            }
        }

        for (var r = 0; r <= half; r++) sums[r] = counts[r] > 0 ? sums[r] / counts[r] : 0;
        return sums;
    }

    /// <summary>Spectrum just above an original's Nyquist frequency over just below it, for an upscale by <paramref name="factor"/>.</summary>
    internal static double Falloff(double[] radial, int n, double factor)
    {
        var cutoff = n / (2 * factor);
        var above = Mean(radial, (int)(cutoff * 1.15), (int)(cutoff * 1.6));
        var below = Mean(radial, (int)(cutoff * 0.5), (int)(cutoff * 0.85));
        return below > 1e-9 ? above / below : 0;
    }

    private static double Mean(double[] values, int from, int to)
    {
        to = Math.Min(to, values.Length);
        if (to <= from) return 0;
        double sum = 0;
        for (var i = from; i < to; i++) sum += values[i];
        return sum / (to - from);
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}

/// <summary>In-place radix-2 FFT, for the few small tiles <see cref="UpscaleDetector"/> transforms.</summary>
internal static class Fft
{
    /// <summary>Rows, then columns, of an <paramref name="n"/> x <paramref name="n"/> grid; <paramref name="n"/> a power of two.</summary>
    public static void Transform2D(double[] re, double[] im, int n)
    {
        var rowRe = new double[n];
        var rowIm = new double[n];
        for (var y = 0; y < n; y++)
        {
            Array.Copy(re, y * n, rowRe, 0, n);
            Array.Copy(im, y * n, rowIm, 0, n);
            Transform(rowRe, rowIm);
            Array.Copy(rowRe, 0, re, y * n, n);
            Array.Copy(rowIm, 0, im, y * n, n);
        }

        for (var x = 0; x < n; x++)
        {
            for (var y = 0; y < n; y++)
            {
                rowRe[y] = re[y * n + x];
                rowIm[y] = im[y * n + x];
            }

            Transform(rowRe, rowIm);
            for (var y = 0; y < n; y++)
            {
                re[y * n + x] = rowRe[y];
                im[y * n + x] = rowIm[y];
            }
        }
    }

    public static void Transform(double[] re, double[] im)
    {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = -2 * Math.PI / len;
            var stepRe = Math.Cos(angle);
            var stepIm = Math.Sin(angle);
            for (var start = 0; start < n; start += len)
            {
                double wRe = 1, wIm = 0;
                for (var k = 0; k < len / 2; k++)
                {
                    var a = start + k;
                    var b = a + len / 2;
                    var tRe = re[b] * wRe - im[b] * wIm;
                    var tIm = re[b] * wIm + im[b] * wRe;
                    re[b] = re[a] - tRe;
                    im[b] = im[a] - tIm;
                    re[a] += tRe;
                    im[a] += tIm;
                    var next = wRe * stepRe - wIm * stepIm;
                    wIm = wRe * stepIm + wIm * stepRe;
                    wRe = next;
                }
            }
        }
    }
}
