namespace Maki.Core.Images;

public static class ImageWorkGate {
    public static readonly int Parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    private static readonly SemaphoreSlim Permits = new(Parallelism);
    public const int BudgetMegapixels = 64;
    private static readonly WeightedGate Pixels = new(BudgetMegapixels);
    private static readonly WeightedGate Conversions = new(Parallelism);
    public static readonly int ConversionBudgetMegabytes = (int)Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4 / (1 << 20), 64, 1024);
    private static readonly WeightedGate ConversionMemory = new(ConversionBudgetMegabytes);
    public static readonly int BackgroundConversionBudgetMegabytes = Math.Min(640, ConversionBudgetMegabytes);
    private static readonly WeightedGate BackgroundConversionMemory = new(BackgroundConversionBudgetMegabytes);
    private static readonly WeightedGate MultiThreadedConversions = new(HalfLimit(Parallelism));
    private static readonly WeightedGate BackgroundQuarterConversions = new(QuarterLimit(Parallelism));
    private static readonly AsyncLocal<bool> EnforceGate = new();
    private static readonly IDisposable NoopHandle = new NoopDisposable();
    internal static bool BypassInTests { get; set; }
    private static bool ShouldBypass => BypassInTests && !EnforceGate.Value;
    internal static IDisposable EnforceGateScope() {
        var previous = EnforceGate.Value;
        EnforceGate.Value = true;
        return new GateScope(previous);
    }

    private sealed class GateScope(bool previous) : IDisposable {
        public void Dispose() => EnforceGate.Value = previous;
    }

    private sealed class NoopDisposable : IDisposable {
        public void Dispose() { }
    }

    private static int _conversionLimit = Parallelism;
    private static int HalfLimit(int limit) => (limit + 1) / 2;
    private static int QuarterLimit(int limit) => (limit + 3) / 4;
    public static int ConversionsInFlight(bool avif) => avif ? HalfLimit(ConversionLimit) : ConversionLimit;
    internal static int InFlightSlotsFor(ConversionWeight weight, bool background) {
        var limit = ConversionLimit;
        var useHalfLane = weight.Avif || (weight.MultiThreaded && HalfLimit(limit) >= 2);
        var lanes = background && weight.HeavySplit ? QuarterLimit(limit) : useHalfLane ? HalfLimit(limit) : limit;
        var budget = background ? BackgroundConversionBudgetMegabytes : ConversionBudgetMegabytes;
        var byBudget = Math.Max(1, budget / Math.Max(1, weight.Megabytes));
        return Math.Max(1, Math.Min(lanes, byBudget));
    }

    internal static int JxlThreadsFor(ConversionWeight weight, bool background) {
        if (!JpegXl.ThreadsAvailable) return 1;
        var limit = ConversionLimit;
        if (limit <= 1) return 1;
        var budget = background ? BackgroundConversionBudgetMegabytes : ConversionBudgetMegabytes;
        if (weight.Megabytes > budget / 2 || (background && weight.HeavySplit && limit >= 3)) return Math.Clamp(limit, 1, 4);
        return HalfLimit(limit) >= 2 ? 2 : 1;
    }

    internal static int DefaultJxlThreads() => JpegXl.ThreadsAvailable && ConversionLimit >= 2 ? 2 : 1;
    internal static int SplitPieceParallelism(PageEncoding encoding, int? limitOverride = null) {
        var limit = limitOverride ?? ConversionLimit;
        if (limit < 3) return 1;
        return encoding switch {
            PageEncoding.Jxl when JpegXl.ThreadsAvailable => 1,
            _ => 2
        };
    }

    internal static int SplitPieceParallelism(SplitEncoding encoding, int maxPieces) =>
        Math.Max(1, Math.Min(maxPieces, SplitPieceParallelism(encoding switch {
            SplitEncoding.Avif => PageEncoding.Avif,
            SplitEncoding.Jxl => PageEncoding.Jxl,
            SplitEncoding.Png or SplitEncoding.LosslessWebp => PageEncoding.LosslessWebp,
            _ => PageEncoding.Webp
        })));
    public static int MaxConversionLimit => Math.Max(Environment.ProcessorCount, 1);
    public static int ConversionLimit => Volatile.Read(ref _conversionLimit);
    public static void SetConversionLimit(int? limit) {
        var next = Math.Clamp(limit ?? Parallelism, 1, MaxConversionLimit);
        var previous = Interlocked.Exchange(ref _conversionLimit, next);
        Conversions.Resize(next - previous);
        MultiThreadedConversions.Resize(HalfLimit(next) - HalfLimit(previous));
        BackgroundQuarterConversions.Resize(QuarterLimit(next) - QuarterLimit(previous));
    }

    public static async Task<T> RunConversionAsync<T>(Func<T> work, ConversionWeight weight, CancellationToken ct, bool background = false) {
        if (ShouldBypass) {
            ct.ThrowIfCancellationRequested();
            return work();
        }
        var megabytes = Math.Clamp(weight.Megabytes, 1, ConversionBudgetMegabytes);
        var taken = new List<(WeightedGate Gate, int Weight)>(5);
        try {
            if (background) {
                var share = Math.Min(megabytes, BackgroundConversionBudgetMegabytes);
                await BackgroundConversionMemory.WaitAsync(share, ct);
                taken.Add((BackgroundConversionMemory, share));
                if (weight.HeavySplit) {
                    await BackgroundQuarterConversions.WaitAsync(1, ct);
                    taken.Add((BackgroundQuarterConversions, 1));
                }
            }
            if (weight.Avif || (weight.MultiThreaded && HalfLimit(ConversionLimit) >= 2)) {
                await MultiThreadedConversions.WaitAsync(1, ct);
                taken.Add((MultiThreadedConversions, 1));
            }
            await Conversions.WaitAsync(1, ct);
            taken.Add((Conversions, 1));
            await ConversionMemory.WaitAsync(megabytes, ct);
            taken.Add((ConversionMemory, megabytes));
        } catch {
            ReleaseAll(taken);
            throw;
        }
        Interlocked.Increment(ref _active);
        try { return work(); } finally {
            ReleaseAll(taken);
            Left();
        }
    }

    public static int BytesPerPixel(PageEncoding encoding) => encoding switch {
        PageEncoding.Avif => 50,
        PageEncoding.LosslessWebp or PageEncoding.Jxl => 36,
        _ => 16
    };
    public static ConversionWeight WeighConversion(int width, int height, int bands, PageEncoding encoding) {
        var megabytes = encoding == PageEncoding.Avif
            ? AvifGrid.EstimatedPeakMegabytes(width, height, bands, BytesPerPixel(encoding), EncodeOverheadMegabytes)
            : (long)width * height * BytesPerPixel(encoding) / (1 << 20) + EncodeOverheadMegabytes;
        var avif = encoding == PageEncoding.Avif;
        var multiThreaded = encoding == PageEncoding.Jxl && JpegXl.ThreadsAvailable;
        return new ConversionWeight((int)Math.Clamp(megabytes, 1, ConversionBudgetMegabytes), avif, multiThreaded);
    }

    internal static ConversionWeight WeighSplitConversion(int width, int height, int maxPieceHeight, int bands, PageEncoding encoding, bool heavySourceDecoder) {
        var rasterBytesPerPixel = Math.Max(bands, 1) + (heavySourceDecoder ? 3 : 0);
        var stripMb = (long)width * height * rasterBytesPerPixel / (1 << 20);
        var piece = WeighConversion(width, maxPieceHeight, bands, encoding);
        if (encoding == PageEncoding.Avif) {
            // A piece just below the grid ceiling stays single-frame and can weigh more than a taller tiled piece.
            var untiledHeight = AvifGrid.MaxUntiledHeight(width, maxPieceHeight);
            if (untiledHeight > 0 && untiledHeight < maxPieceHeight) {
                var untiled = WeighConversion(width, untiledHeight, bands, encoding);
                if (untiled.Megabytes > piece.Megabytes) piece = untiled;
            }
        }
        var splitPieces = SplitPieceParallelism(encoding);
        var heavySplit = encoding == PageEncoding.Avif && splitPieces > 1;
        var multiThreaded = heavySplit || splitPieces > 1 || piece.MultiThreaded;
        var totalMegabytes = stripMb + (long)piece.Megabytes * splitPieces;
        return new ConversionWeight(
            (int)Math.Clamp(totalMegabytes, 1, ConversionBudgetMegabytes), piece.Avif, MultiThreaded: multiThreaded,
            HeavySplit: heavySplit, SplitPieces: splitPieces);
    }

    public static readonly ConversionWeight LightConversion = new(EncodeOverheadMegabytes, false);
    private const int EncodeOverheadMegabytes = 10;
    private static void ReleaseAll(List<(WeightedGate Gate, int Weight)> taken) {
        foreach (var (gate, weight) in taken)
            gate.Release(weight);
    }

    private static readonly TimeSpan TrimAfter = TimeSpan.FromMinutes(2);
    private static int _active;
    public static bool IsBusy => Volatile.Read(ref _active) > 0;
    private static readonly Timer IdleTrim = new(_ => {
        if (Volatile.Read(ref _active) == 0) NativeHeap.Trim();
    });
    public static int Weigh(int width, int height) =>
        (int)Math.Clamp(((long)width * height + 999_999) / 1_000_000, 1, BudgetMegapixels);
    public static int Weigh(byte[] bytes) {
        try {
            var header = ImageCodec.Identify(bytes);
            return Weigh(header.Width, header.Height);
        } catch (Exception) {
            // The decode itself reports what is wrong with the bytes.
            return 1;
        }
    }

    public static int Weigh(Stream stream) {
        try { return ImageCodec.TryStreamShape(stream) is var (width, height, _) ? Weigh(width, height) : 1; } catch (Exception) { return 1; }
    }

    public static Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct = default) => RunAsync(work, 1, ct);
    public static async Task<T> RunAsync<T>(Func<Task<T>> work, int megapixels, CancellationToken ct = default) {
        if (ShouldBypass) {
            ct.ThrowIfCancellationRequested();
            return await work();
        }
        megapixels = Math.Clamp(megapixels, 1, BudgetMegapixels);
        await EnterAsync(megapixels, ct);
        try { return await work(); } finally { Exit(megapixels); }
    }

    public static async Task<IDisposable> HoldAsync(int megapixels, CancellationToken ct = default) {
        if (ShouldBypass) {
            ct.ThrowIfCancellationRequested();
            return NoopHandle;
        }
        megapixels = Math.Clamp(megapixels, 1, BudgetMegapixels);
        await EnterAsync(megapixels, ct);
        return new Held(megapixels);
    }

    private sealed class Held(int megapixels) : IDisposable {
        private int _released;
        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) == 0) Exit(megapixels);
        }
    }

    public static async Task RunAsync(Func<Task> work, CancellationToken ct = default) {
        if (ShouldBypass) {
            ct.ThrowIfCancellationRequested();
            await work();
            return;
        }
        await EnterAsync(1, ct);
        try { await work(); } finally { Exit(1); }
    }

    public static async Task<IDisposable> AcquireBackgroundMemoryAsync(int megabytes, CancellationToken ct = default) {
        if (ShouldBypass) {
            ct.ThrowIfCancellationRequested();
            return NoopHandle;
        }
        var reserve = Math.Clamp(megabytes, 1, Math.Max(1, BackgroundConversionBudgetMegabytes - 64));
        await BackgroundConversionMemory.WaitAsync(reserve, ct);
        return new BackgroundMemoryLease(reserve);
    }

    private sealed class BackgroundMemoryLease(int megabytes) : IDisposable {
        private int _released;
        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) == 0) BackgroundConversionMemory.Release(megabytes);
        }
    }

    private static async Task EnterAsync(int megapixels, CancellationToken ct) {
        await Pixels.WaitAsync(megapixels, ct);
        try { await Permits.WaitAsync(ct); } catch {
            Pixels.Release(megapixels);
            throw;
        }
        Interlocked.Increment(ref _active);
    }

    private static void Exit(int megapixels) {
        Permits.Release();
        Pixels.Release(megapixels);
        Left();
    }

    private static void Left() {
        if (Interlocked.Decrement(ref _active) == 0) {
            // Re-armed by every last release, so it fires once the burst is over, not during it.
            IdleTrim.Change(TrimAfter, Timeout.InfiniteTimeSpan);
        }
    }
}

public readonly record struct ConversionWeight(int Megabytes, bool Avif, bool MultiThreaded = false, bool HeavySplit = false, int SplitPieces = 1);
