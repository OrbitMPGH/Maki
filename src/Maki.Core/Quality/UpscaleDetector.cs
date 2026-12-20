using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Quality;

public static class UpscaleDetector {
    public const int SamplePages = 3;
    public const int TileSize = 512;
    private const int MinTileSize = 256;
    private const double MinTileDeviation = 12;
    private const long MaxPixels = 40_000_000;
    public const double FalloffThreshold = 0.15;
    public const int MinWidth = 1200;
    public const double Native = 1.0;
    public const double Upscaled = 2.0;
    public const long MaxPageBytes = 48L * 1024 * 1024;
    public static bool Judges(int? medianWidth) => medianWidth is >= MinWidth;
    public static async Task<double?> FactorOfAsync(IEnumerable<byte[]> pages, int? medianWidth, CancellationToken ct = default) {
        if (!Judges(medianWidth)) return null;
        var falloffs = new List<double>();
        foreach (var page in pages)
            if (await AnalyseAsync(page, ct) is { } falloff) falloffs.Add(falloff);
        return Combine(falloffs, medianWidth);
    }

    public static double? Combine(IReadOnlyCollection<double> falloffs, int? medianWidth) {
        if (falloffs.Count == 0 || !Judges(medianWidth)) return null;
        return Median(falloffs) < FalloffThreshold ? Upscaled : Native;
    }

    public static Task<double?> AnalyseAsync(byte[] page, CancellationToken ct = default) => AnalyseAsync(page.AsMemory(), ct);
    internal static Task<double?> AnalyseAsync(ReadOnlyMemory<byte> page, CancellationToken ct = default) {
        if (ImageCodec.TryShape(page.Span) is not { } shape || (long)shape.Width * shape.Height > MaxPixels ||
            Math.Min(shape.Width, shape.Height) < MinTileSize)
            return Task.FromResult<double?>(null);
        return AnalyseCoreAsync(
            shape.Width, shape.Height,
            () => ImageCodec.Load(page.Span, access: Enums.Access.Sequential, failOn: Enums.FailOn.None), ct);
    }

    public static async Task<double?> AnalyseFileAsync(string path, CancellationToken ct = default) {
        long fileLength;
        var prefix = new byte[12];
        int prefixRead;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1)) {
            fileLength = stream.Length;
            if (fileLength is <= 0 or > MaxPageBytes) return null;
            prefixRead = stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
        }
        if (JpegXl.HasSignature(prefix.AsSpan(0, prefixRead))) {
            var length = (int)fileLength;
            using var native = new NativeFileBuffer(length);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1))
                if (stream.ReadAtLeast(native.GetSpan(), length, throwOnEndOfStream: false) != length) return null;
            return await AnalyseAsync(native.Memory, ct);
        }
        ImageHeader header;
        try {
            // Also guarantees ImageCodec's static constructor has locked down libvips loaders and disabled its cache.
            header = ImageCodec.IdentifyFile(path);
        } catch (VipsException) { return null; }
        if (header.Format == ImageFormat.Bmp || (long)header.Width * header.Height > MaxPixels ||
            Math.Min(header.Width, header.Height) < MinTileSize)
            return null;
        return await AnalyseCoreAsync(
            header.Width, header.Height,
            () => VipsImage.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.None), ct);
    }

    private static async Task<double?> AnalyseCoreAsync(int width, int height, Func<VipsImage> open, CancellationToken ct) {
        var floats = Floats;
        float[]? tile = null;
        try {
            int size;
            using (await ImageWorkGate.HoldAsync(ImageWorkGate.Weigh(width, height), ct))
                try {
                    using var loaded = open();
                    (tile, size) = BusiestTile(loaded, floats);
                } catch (VipsException) { return null; }
            if (tile is null) return null;
            AfterTileForTest.Value?.Invoke();
            return Falloff(RadialSpectrum(tile, size), size, Upscaled);
        } finally { if (tile is not null) floats.Return(tile); }
    }

    private sealed unsafe class NativeFileBuffer : MemoryManager<byte> {
        private byte* _ptr;
        private readonly int _length;
        public NativeFileBuffer(int length) {
            _ptr = (byte*)NativeMemory.Alloc((nuint)length);
            _length = length;
        }
        public override Span<byte> GetSpan() => _ptr == null ? Span<byte>.Empty : new(_ptr, _length);
        public override MemoryHandle Pin(int elementIndex = 0) => new(_ptr + elementIndex);
        public override void Unpin() { }
        protected override void Dispose(bool disposing) {
            if (_ptr != null) {
                NativeMemory.Free(_ptr);
                _ptr = null;
            }
        }
    }

    internal static readonly AsyncLocal<Action?> AfterTileForTest = new();
    private static volatile ArrayPool<float> _floats = NewFloats();
    private static volatile ArrayPool<double> _doubles = NewDoubles();
    private static ArrayPool<float> Floats => _floats;
    private static ArrayPool<double> Doubles => _doubles;
    private static ArrayPool<float> NewFloats() => ArrayPool<float>.Create(TileSize * TileSize, 2);
    private static ArrayPool<double> NewDoubles() => ArrayPool<double>.Create(TileSize * TileSize, 4);
    public static void ResetPools() {
        _floats = NewFloats();
        _doubles = NewDoubles();
    }

    private const int MinSequentialBandGap = 256;
    private static unsafe (float[]? Tile, int Size) BusiestTile(VipsImage loaded, ArrayPool<float> floats) {
        var size = TileSize;
        while (size > Math.Min(loaded.Width, loaded.Height)) size /= 2;
        if (size < MinTileSize) return (null, 0);
        using var flat = loaded.HasAlpha() ? loaded.Flatten(background: [255, 255, 255]) : loaded.Copy();
        using var grey = flat.Bands >= 3 ? flat.Colourspace(Enums.Interpretation.Bw) : flat.Copy();
        using var band = grey.Bands > 1 ? grey.ExtractBand(0) : grey.Copy();
        using var luma = band.Format == Enums.BandFormat.Uchar ? band.Copy() : band.Cast(Enums.BandFormat.Uchar);

        var left0 = (luma.Width - size) / 4;
        var left2 = (luma.Width - size) * 3 / 4;
        var bandLeft = left0;
        var bandWidth = left2 + size - left0;
        var top0 = (luma.Height - size) / 4;
        var top1 = (luma.Height - size) * 2 / 4;
        var top2 = (luma.Height - size) * 3 / 4;
        var separateBands = top1 - (top0 + size) >= MinSequentialBandGap && top2 - (top1 + size) >= MinSequentialBandGap;
        var bufRows = separateBands ? size : top2 + size - top0;
        var bandBytes = checked((long)bandWidth * bufRows);
        var count = size * size;
        var bandBuf = (byte*)NativeMemory.Alloc((nuint)bandBytes);
        float[]? bestTile = null;
        try {
            var bestDeviation = MinTileDeviation;
            if (!separateBands) CopyStrip(luma, bandLeft, top0, bandWidth, bufRows, bandBuf);
            for (var gy = 0; gy < 3; gy++) {
                var top = gy switch { 0 => top0, 1 => top1, _ => top2 };
                byte* bandOrigin;
                if (separateBands) {
                    CopyStrip(luma, bandLeft, top, bandWidth, size, bandBuf);
                    bandOrigin = bandBuf;
                } else bandOrigin = bandBuf + (long)(top - top0) * bandWidth;
                for (var gx = 0; gx < 3; gx++) {
                    var relX = (luma.Width - size) * (gx + 1) / 4 - bandLeft;
                    var (sum, sum2) = TileStats(bandOrigin, bandWidth, relX, size);
                    var deviation = StandardDeviation(sum, sum2, count);
                    if (deviation <= bestDeviation) continue;
                    bestDeviation = deviation;
                    var mean = (double)sum / count;
                    bestTile ??= floats.Rent(count);
                    FillTile(bandOrigin, bandWidth, relX, size, mean, bestTile);
                }
            }
            return (bestTile, size);
        } catch {
            if (bestTile is not null) floats.Return(bestTile);
            throw;
        } finally { NativeMemory.Free(bandBuf); }
    }

    private static unsafe void CopyStrip(VipsImage luma, int left, int top, int width, int rows, byte* dst) {
        using var strip = luma.Crop(left, top, width, rows);
        var ptr = strip.WriteToMemory(out var length);
        try {
            var expected = (ulong)width * (ulong)rows;
            if (ptr == IntPtr.Zero || length < expected) throw new VipsException("Decoded luma strip size mismatch.");
            Buffer.MemoryCopy((void*)ptr, dst, (long)expected, (long)expected);
        } finally { if (ptr != IntPtr.Zero) global::NetVips.NetVips.Free(ptr); }
    }

    private static unsafe (long Sum, long Sum2) TileStats(byte* bandBuf, int bandWidth, int relX, int size) {
        long sum = 0;
        long sum2 = 0;
        for (var y = 0; y < size; y++) {
            var row = bandBuf + (long)y * bandWidth + relX;
            long rowSum = 0;
            long rowSum2 = 0;
            for (var x = 0; x < size; x++) {
                int v = row[x];
                rowSum += v;
                rowSum2 += v * v;
            }
            sum += rowSum;
            sum2 += rowSum2;
        }
        return (sum, sum2);
    }

    private static double StandardDeviation(long sum, long sum2, int count) {
        if (count <= 1) return 0;
        double vals = count;
        var s2 = Math.Abs(sum2 - (double)sum * sum / vals);
        return Math.Sqrt(s2 / (vals - 1));
    }

    private static unsafe void FillTile(byte* bandBuf, int bandWidth, int relX, int size, double mean, float[] tile) {
        var dst = 0;
        for (var y = 0; y < size; y++) {
            var row = bandBuf + (long)y * bandWidth + relX;
            for (var x = 0; x < size; x++) tile[dst++] = (float)(row[x] - mean);
        }
    }

    internal static double[] RadialSpectrum(float[] tile, int n) {
        var doubles = Doubles;
        var re = doubles.Rent(n * n);
        var im = doubles.Rent(n * n);
        try { return RadialSpectrum(tile, n, re, im); } finally {
            doubles.Return(re);
            doubles.Return(im);
        }
    }

    private static double[] RadialSpectrum(float[] tile, int n, double[] re, double[] im) {
        Array.Clear(im, 0, n * n);
        var window = new double[n];
        for (var i = 0; i < n; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
        for (var y = 0; y < n; y++)
        for (var x = 0; x < n; x++) re[y * n + x] = tile[y * n + x] * window[x] * window[y];
        Fft.Transform2D(re, im, n);
        var half = n / 2;
        var sums = new double[half + 1];
        var counts = new int[half + 1];
        for (var y = 0; y < n; y++) {
            var fy = y < half ? y : y - n;
            for (var x = 0; x < n; x++) {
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

    internal static double Falloff(double[] radial, int n, double factor) {
        var cutoff = n / (2 * factor);
        var above = Mean(radial, (int)(cutoff * 1.15), (int)(cutoff * 1.6));
        var below = Mean(radial, (int)(cutoff * 0.5), (int)(cutoff * 0.85));
        return below > 1e-9 ? above / below : 0;
    }

    private static double Mean(double[] values, int from, int to) {
        to = Math.Min(to, values.Length);
        if (to <= from) return 0;
        double sum = 0;
        for (var i = from; i < to; i++) sum += values[i];
        return sum / (to - from);
    }

    private static double Median(IEnumerable<double> values) {
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}

internal static class Fft {
    public static void Transform2D(double[] re, double[] im, int n) {
        var rowRe = new double[n];
        var rowIm = new double[n];
        for (var y = 0; y < n; y++) {
            Array.Copy(re, y * n, rowRe, 0, n);
            Array.Copy(im, y * n, rowIm, 0, n);
            Transform(rowRe, rowIm);
            Array.Copy(rowRe, 0, re, y * n, n);
            Array.Copy(rowIm, 0, im, y * n, n);
        }
        for (var x = 0; x < n; x++) {
            for (var y = 0; y < n; y++) {
                rowRe[y] = re[y * n + x];
                rowIm[y] = im[y * n + x];
            }
            Transform(rowRe, rowIm);
            for (var y = 0; y < n; y++) {
                re[y * n + x] = rowRe[y];
                im[y * n + x] = rowIm[y];
            }
        }
    }

    public static void Transform(double[] re, double[] im) {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++) {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (var len = 2; len <= n; len <<= 1) {
            var angle = -2 * Math.PI / len;
            var stepRe = Math.Cos(angle);
            var stepIm = Math.Sin(angle);
            for (var start = 0; start < n; start += len) {
                double wRe = 1, wIm = 0;
                for (var k = 0; k < len / 2; k++) {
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
