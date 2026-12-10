using Maki.Core.Io;

namespace Maki.Core.Images;

/// <summary>
/// Process-wide ceiling on how many images are being decoded at once.
///
/// <para>
/// A decoded page is uncompressed pixels, not the file on disk: RGBA makes a 2000×3000 scan
/// ~24 MB, and a descramble holds two of them. Nothing used to bound how many of those existed together, because the limits that do exist are about something
/// else — <c>PageDownloader</c> caps pages per chapter, the download worker caps chapters, the
/// reader's thumbnail endpoint caps nothing at all — and they multiply rather than compose. Raising
/// the chapter-concurrency setting therefore bought a proportional rise in peak RSS that no
/// image-facing code had asked for.
/// </para>
///
/// <para>
/// Static rather than injected because it models a machine limit, not a policy: two callers in
/// different projects have to queue behind the same permits or the ceiling is not one. Gated work
/// must never gate again inside itself — the permits are not reentrant, and every current caller is
/// a leaf.
/// </para>
///
/// <para>
/// Two limits, both taken: a count of concurrent jobs, and a budget of
/// <see cref="BudgetMegapixels"/> shared by everything decoded at once. The count alone let four
/// 40 MP pages (about 160 MB of pixels each) decode together during a conversion pass. Callers that
/// decode a whole page pass its weight (<see cref="Weigh(int, int)"/>); a thumbnail decoded with
/// shrink-on-load costs the default of one.
/// </para>
/// </summary>
public static class ImageWorkGate
{
    /// <summary>
    /// Half the cores, floored at 2 so a single-core container still makes progress and capped at 4
    /// because past that the limit is memory rather than CPU: four concurrent decodes of a large
    /// page is already ~100 MB of live pixels.
    /// </summary>
    public static readonly int Parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    /// <summary>
    /// Shrink-on-load thumbnails hold only a few megabytes of pixels each, so they can use up to 8
    /// cores while still sharing <see cref="Pixels"/> with full-page decodes.
    /// </summary>
    public static readonly int ThumbnailParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    private static readonly SemaphoreSlim Permits = new(Parallelism);
    private static readonly SemaphoreSlim ThumbnailPermits = new(ThumbnailParallelism);

    /// <summary>About 256 MB of RGBA pixels in flight at most, or one page larger than that on its own.</summary>
    public const int BudgetMegapixels = 64;

    private static readonly WeightedGate Pixels = new(BudgetMegapixels);

    /// <summary>
    /// Page conversion encodes count against their own limit instead of <see cref="Parallelism"/>, so
    /// an admin can give the pass more cores than reading needs, and a reader's decode never queues
    /// behind seconds of AV1. Their memory is bounded by <see cref="ConversionBudgetMegabytes"/>.
    /// </summary>
    private static readonly WeightedGate Conversions = new(Parallelism);

    /// <summary>
    /// Encoder memory all conversion encodes share: a gigabyte, or a quarter of what the runtime may use
    /// when a container limit makes that lower. An encode costs far more than its pixels (an AVIF page
    /// about 50 bytes per pixel), so the reader's pixel budget let four AVIF encoders reach 2.7 GB.
    /// </summary>
    public static readonly int ConversionBudgetMegabytes = (int)Math.Clamp(
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4 / (1 << 20), 64, 1024);

    private static readonly WeightedGate ConversionMemory = new(ConversionBudgetMegabytes);

    /// <summary>
    /// How much of <see cref="ConversionBudgetMegabytes"/> the queue and the library pass may hold at
    /// once. Two 12 MP colour WebP strips fit, three do not: a tall-strip file's peak goes from about
    /// 710 to 495 MB and it converts about 40% slower, while paged chapters still run as many pages as
    /// before. A cap on the background side rather than a smaller budget, so the setup page's previews
    /// and estimate, which someone is watching, never wait longer than they did.
    /// </summary>
    public static readonly int BackgroundConversionBudgetMegabytes = Math.Min(256, ConversionBudgetMegabytes);

    private static readonly WeightedGate BackgroundConversionMemory = new(BackgroundConversionBudgetMegabytes);

    /// <summary>
    /// Encodes that already parallelize internally across two lanes (AVIF via <see cref="ImageCodec.EncoderThreads"/>,
    /// multi-threaded JPEG XL via <c>jxl_threads</c>, and two-piece splits) take one of half the conversion limit,
    /// rounded up. Single-threaded unsplit WebP keeps one page per permit.
    /// </summary>
    private static readonly WeightedGate MultiThreadedConversions = new(HalfLimit(Parallelism));

    /// <summary>
    /// Four-lane background splits (AVIF encoding two two-thread pieces, or multi-threaded JPEG XL splits using
    /// up to four threads) scale with <see cref="QuarterLimit"/> so higher limits still scale while default
    /// four-core passes keep one decoded strip in memory at a time and never block foreground previews.
    /// </summary>
    private static readonly WeightedGate BackgroundQuarterConversions = new(QuarterLimit(Parallelism));

    private static readonly AsyncLocal<bool> EnforceGate = new();
    private static readonly IDisposable NoopHandle = new NoopDisposable();

    /// <summary>
    /// Allows test suites with many parallel image tests to bypass the machine-wide concurrency
    /// cap while keeping <see cref="Parallelism"/> and <see cref="ConversionLimit"/> intact.
    /// Individual tests that assert gate blocking opt back in with <see cref="EnforceGateScope"/>.
    /// </summary>
    internal static bool BypassInTests { get; set; }

    private static bool ShouldBypass => BypassInTests && !EnforceGate.Value;

    internal static IDisposable EnforceGateScope()
    {
        var previous = EnforceGate.Value;
        EnforceGate.Value = true;
        return new GateScope(previous);
    }

    private sealed class GateScope(bool previous) : IDisposable
    {
        public void Dispose() => EnforceGate.Value = previous;
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private static int _conversionLimit = Parallelism;

    private static int HalfLimit(int limit) => (limit + 1) / 2;

    private static int QuarterLimit(int limit) => (limit + 3) / 4;

    /// <summary>How many encodes of one kind run at once at the current limit.</summary>
    public static int ConversionsInFlight(bool avif) => avif ? HalfLimit(ConversionLimit) : ConversionLimit;

    /// <summary>How many pages of this weight can run concurrently in the conversion gate.</summary>
    internal static int InFlightSlotsFor(ConversionWeight weight, bool background)
    {
        var limit = ConversionLimit;
        var useHalfLane = weight.Avif || (weight.MultiThreaded && HalfLimit(limit) >= 2);
        var lanes = background && weight.HeavySplit ? QuarterLimit(limit)
            : useHalfLane ? HalfLimit(limit)
            : limit;
        var budget = background ? BackgroundConversionBudgetMegabytes : ConversionBudgetMegabytes;
        var byBudget = Math.Max(1, budget / Math.Max(1, weight.Megabytes));
        return Math.Max(1, Math.Min(lanes, byBudget));
    }

    /// <summary>
    /// libjxl worker threads for a page conversion encode. At limit &gt;= 3 normal pages share the limit
    /// as two-thread pairs (cutting concurrent libjxl encoders in half); a tall page that runs alone in its
    /// budget gets up to four threads so all cores stay saturated. At limit &lt;= 2 small pages stay
    /// single-threaded so two pages overlap decode and zip I/O without per-page thread-pool overhead.
    /// </summary>
    internal static int JxlThreadsFor(ConversionWeight weight, bool background)
    {
        if (!JpegXl.ThreadsAvailable)
        {
            return 1;
        }

        var limit = ConversionLimit;
        if (limit <= 1)
        {
            return 1;
        }

        var budget = background ? BackgroundConversionBudgetMegabytes : ConversionBudgetMegabytes;
        if (weight.Megabytes > budget / 2 || (background && weight.HeavySplit && limit >= 3))
        {
            return Math.Clamp(limit, 1, 4);
        }

        return HalfLimit(limit) >= 2 ? 2 : 1;
    }

    /// <summary>Default libjxl threads for standalone conversion calls (previews, estimates, direct API callers).</summary>
    internal static int DefaultJxlThreads() =>
        JpegXl.ThreadsAvailable && ConversionLimit >= 2 ? 2 : 1;

    /// <summary>How many split pieces one <see cref="TallPageSplitter.Split"/> call encodes at once for <paramref name="encoding"/>.</summary>
    internal static int SplitPieceParallelism(PageEncoding encoding, int? limitOverride = null)
    {
        var limit = limitOverride ?? ConversionLimit;
        if (limit < 3)
        {
            return 1;
        }

        return encoding switch
        {
            PageEncoding.Jxl when JpegXl.ThreadsAvailable => 1,
            _ => 2
        };
    }

    /// <summary>How many split pieces one <see cref="TallPageSplitter.Split"/> call encodes at once for <paramref name="encoding"/>.</summary>
    internal static int SplitPieceParallelism(SplitEncoding encoding, int maxPieces) =>
        Math.Max(1, Math.Min(maxPieces, SplitPieceParallelism(encoding switch
        {
            SplitEncoding.Avif => PageEncoding.Avif,
            SplitEncoding.Jxl => PageEncoding.Jxl,
            SplitEncoding.Png or SplitEncoding.LosslessWebp => PageEncoding.LosslessWebp,
            _ => PageEncoding.Webp
        })));

    /// <summary>The highest conversion limit an admin can set.</summary>
    public static int MaxConversionLimit => Math.Max(Environment.ProcessorCount, 1);

    /// <summary>How many conversion encodes run at once.</summary>
    public static int ConversionLimit => Volatile.Read(ref _conversionLimit);

    /// <summary>Null restores the default of <see cref="Parallelism"/>. Encodes already running finish first.</summary>
    public static void SetConversionLimit(int? limit)
    {
        var next = Math.Clamp(limit ?? Parallelism, 1, MaxConversionLimit);
        var previous = Interlocked.Exchange(ref _conversionLimit, next);
        Conversions.Resize(next - previous);
        MultiThreadedConversions.Resize(HalfLimit(next) - HalfLimit(previous));
        BackgroundQuarterConversions.Resize(QuarterLimit(next) - QuarterLimit(previous));
    }

    /// <summary>
    /// A page conversion encode: one of <see cref="ConversionLimit"/>, for an AVIF or multi-threaded page also one of
    /// <see cref="ConversionsInFlight"/>, plus its encoder memory. A page heavier than the whole budget
    /// runs alone. <paramref name="background"/> work (the queue and the library pass) also takes its
    /// memory from <see cref="BackgroundConversionBudgetMegabytes"/>, first, so a page waiting there holds
    /// none of the permits a preview needs.
    /// </summary>
    public static async Task<T> RunConversionAsync<T>(
        Func<T> work, ConversionWeight weight, CancellationToken ct, bool background = false)
    {
        if (ShouldBypass)
        {
            ct.ThrowIfCancellationRequested();
            return work();
        }

        var megabytes = Math.Clamp(weight.Megabytes, 1, ConversionBudgetMegabytes);
        var taken = new List<(WeightedGate Gate, int Weight)>(5);
        try
        {
            if (background)
            {
                var share = Math.Min(megabytes, BackgroundConversionBudgetMegabytes);
                await BackgroundConversionMemory.WaitAsync(share, ct);
                taken.Add((BackgroundConversionMemory, share));

                if (weight.HeavySplit)
                {
                    await BackgroundQuarterConversions.WaitAsync(1, ct);
                    taken.Add((BackgroundQuarterConversions, 1));
                }
            }

            if (weight.Avif || (weight.MultiThreaded && HalfLimit(ConversionLimit) >= 2))
            {
                await MultiThreadedConversions.WaitAsync(1, ct);
                taken.Add((MultiThreadedConversions, 1));
            }

            await Conversions.WaitAsync(1, ct);
            taken.Add((Conversions, 1));
            await ConversionMemory.WaitAsync(megabytes, ct);
            taken.Add((ConversionMemory, megabytes));
        }
        catch
        {
            ReleaseAll(taken);
            throw;
        }

        Interlocked.Increment(ref _active);
        try
        {
            return work();
        }
        finally
        {
            ReleaseAll(taken);
            Left();
        }
    }

    /// <summary>
    /// Peak encoder memory per pixel, measured on 1.8 to 14.4 MP pages including rotated, progressive and
    /// noisy inputs: AVIF up to 50 per tile pixel (large even-sized pages without alpha tile via
    /// <see cref="AvifGrid"/>), lossless WebP and JPEG XL 36, lossy WebP 16 without sharp YUV.
    /// </summary>
    public static int BytesPerPixel(PageEncoding encoding) => encoding switch
    {
        PageEncoding.Avif => 50,
        PageEncoding.LosslessWebp or PageEncoding.Jxl => 36,
        _ => 16
    };

    /// <summary>What encoding a page of this size costs: its encoder peak plus 10 MB.</summary>
    public static ConversionWeight WeighConversion(int width, int height, int bands, PageEncoding encoding)
    {
        var megabytes = encoding == PageEncoding.Avif
            ? AvifGrid.EstimatedPeakMegabytes(width, height, bands, BytesPerPixel(encoding), EncodeOverheadMegabytes)
            : (long)width * height * BytesPerPixel(encoding) / (1 << 20) + EncodeOverheadMegabytes;
        var avif = encoding == PageEncoding.Avif;
        var multiThreaded = encoding == PageEncoding.Jxl && JpegXl.ThreadsAvailable;
        return new ConversionWeight((int)Math.Clamp(megabytes, 1, ConversionBudgetMegabytes), avif, multiThreaded);
    }

    /// <summary>
    /// What splitting a tall strip costs: the full decoded raster plus source-decoder working buffers held
    /// during <see cref="ImageCodec.LoadForSplit"/>, plus the heaviest legal pieces encoded concurrently
    /// (up to <paramref name="maxPieceHeight"/> rows each).
    /// </summary>
    internal static ConversionWeight WeighSplitConversion(int width, int height, int maxPieceHeight, int bands,
        PageEncoding encoding, bool heavySourceDecoder)
    {
        var rasterBytesPerPixel = Math.Max(bands, 1) + (heavySourceDecoder ? 3 : 0);
        var stripMb = (long)width * height * rasterBytesPerPixel / (1 << 20);
        var piece = WeighConversion(width, maxPieceHeight, bands, encoding);
        if (encoding == PageEncoding.Avif)
        {
            // A piece just below the grid ceiling stays single-frame and can weigh more than a taller tiled piece.
            var untiledHeight = AvifGrid.MaxUntiledHeight(width, maxPieceHeight);
            if (untiledHeight > 0 && untiledHeight < maxPieceHeight)
            {
                var untiled = WeighConversion(width, untiledHeight, bands, encoding);
                if (untiled.Megabytes > piece.Megabytes)
                {
                    piece = untiled;
                }
            }
        }

        var splitPieces = SplitPieceParallelism(encoding);
        var heavySplit = encoding == PageEncoding.Avif && splitPieces > 1;
        var multiThreaded = heavySplit || splitPieces > 1 || piece.MultiThreaded;
        var totalMegabytes = stripMb + (long)piece.Megabytes * splitPieces;
        return new ConversionWeight(
            (int)Math.Clamp(totalMegabytes, 1, ConversionBudgetMegabytes),
            piece.Avif,
            MultiThreaded: multiThreaded,
            HeavySplit: heavySplit,
            SplitPieces: splitPieces);
    }

    /// <summary>The weight of a page that is not decoded, or whose header does not parse.</summary>
    public static readonly ConversionWeight LightConversion = new(EncodeOverheadMegabytes, false);

    private const int EncodeOverheadMegabytes = 10;

    private static void ReleaseAll(List<(WeightedGate Gate, int Weight)> taken)
    {
        foreach (var (gate, weight) in taken)
        {
            gate.Release(weight);
        }
    }

    /// <summary>
    /// How long the gate has to stay empty before the decoders' freed buffers go back to the
    /// kernel. Long enough that a reader paging through a chapter or a scan between files never
    /// pays for it, short enough that a finished burst does not leave its heap behind for hours.
    /// </summary>
    private static readonly TimeSpan TrimAfter = TimeSpan.FromMinutes(2);

    private static int _active;

    /// <summary>Whether any image decode or page conversion encode is currently in flight.</summary>
    public static bool IsBusy => Volatile.Read(ref _active) > 0;

    private static readonly Timer IdleTrim = new(_ =>
    {
        if (Volatile.Read(ref _active) == 0)
        {
            NativeHeap.Trim();
        }
    });

    /// <summary>Megapixels started, at least one and at most the whole budget.</summary>
    public static int Weigh(int width, int height) =>
        (int)Math.Clamp(((long)width * height + 999_999) / 1_000_000, 1, BudgetMegapixels);

    /// <summary>The weight of decoding <paramref name="bytes"/>, read from the header; one when the header does not parse.</summary>
    public static int Weigh(byte[] bytes)
    {
        try
        {
            var header = ImageCodec.Identify(bytes);
            return Weigh(header.Width, header.Height);
        }
        catch (Exception)
        {
            // The decode itself reports what is wrong with the bytes.
            return 1;
        }
    }

    /// <summary>The weight of decoding a seekable <paramref name="stream"/>, read from its header without copying; one when unknown.</summary>
    public static int Weigh(Stream stream)
    {
        try
        {
            return ImageCodec.TryStreamShape(stream) is var (width, height, _)
                ? Weigh(width, height)
                : 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    public static Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct = default) =>
        RunAsync(work, 1, ct);

    public static async Task<T> RunAsync<T>(Func<Task<T>> work, int megapixels, CancellationToken ct = default)
    {
        if (ShouldBypass)
        {
            ct.ThrowIfCancellationRequested();
            return await work();
        }

        megapixels = Math.Clamp(megapixels, 1, BudgetMegapixels);
        await EnterAsync(megapixels, ct);
        try
        {
            return await work();
        }
        finally
        {
            Exit(megapixels);
        }
    }

    /// <summary>
    /// <see cref="RunAsync{T}(Func{Task{T}}, int, CancellationToken)"/>'s permit and megapixels for work that
    /// cannot sit inside one call: a streamed JPEG XL encode holds them while libjxl works on a strip and
    /// gives them back while it waits for the next. Dispose to give them back.
    /// </summary>
    public static async Task<IDisposable> HoldAsync(int megapixels, CancellationToken ct = default)
    {
        if (ShouldBypass)
        {
            ct.ThrowIfCancellationRequested();
            return NoopHandle;
        }

        megapixels = Math.Clamp(megapixels, 1, BudgetMegapixels);
        await EnterAsync(megapixels, ct);
        return new Held(megapixels);
    }

    private sealed class Held(int megapixels) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Exit(megapixels);
            }
        }
    }

    public static async Task RunAsync(Func<Task> work, CancellationToken ct = default)
    {
        if (ShouldBypass)
        {
            ct.ThrowIfCancellationRequested();
            await work();
            return;
        }

        await EnterAsync(1, ct);
        try
        {
            await work();
        }
        finally
        {
            Exit(1);
        }
    }

    /// <summary>
    /// Runs a shrink-on-load thumbnail under <see cref="ThumbnailParallelism"/> and 1 megapixel of
    /// <see cref="Pixels"/>, so thumbnail strips scale across more cores without starving full-page decodes.
    /// </summary>
    public static async Task RunThumbnailAsync(Func<Task> work, CancellationToken ct = default)
    {
        if (ShouldBypass)
        {
            ct.ThrowIfCancellationRequested();
            await work();
            return;
        }

        await ThumbnailPermits.WaitAsync(ct);
        try
        {
            await Pixels.WaitAsync(1, ct);
        }
        catch
        {
            ThumbnailPermits.Release();
            throw;
        }

        Interlocked.Increment(ref _active);
        try
        {
            await work();
        }
        finally
        {
            Pixels.Release(1);
            ThumbnailPermits.Release();
            Left();
        }
    }

    /// <summary>
    /// Reserves <paramref name="megabytes"/> from <see cref="BackgroundConversionMemory"/> while another
    /// heavy background job (such as server upscaling) is active, so mixed loads stay bounded.
    /// </summary>
    public static async Task<IDisposable> AcquireBackgroundMemoryAsync(int megabytes, CancellationToken ct = default)
    {
        if (ShouldBypass)
        {
            ct.ThrowIfCancellationRequested();
            return NoopHandle;
        }

        var reserve = Math.Clamp(megabytes, 1, Math.Max(1, BackgroundConversionBudgetMegabytes - 64));
        await BackgroundConversionMemory.WaitAsync(reserve, ct);
        return new BackgroundMemoryLease(reserve);
    }

    private sealed class BackgroundMemoryLease(int megabytes) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                BackgroundConversionMemory.Release(megabytes);
            }
        }
    }

    private static async Task EnterAsync(int megapixels, CancellationToken ct)
    {
        await Pixels.WaitAsync(megapixels, ct);
        try
        {
            await Permits.WaitAsync(ct);
        }
        catch
        {
            Pixels.Release(megapixels);
            throw;
        }

        Interlocked.Increment(ref _active);
    }

    private static void Exit(int megapixels)
    {
        Permits.Release();
        Pixels.Release(megapixels);
        Left();
    }

    private static void Left()
    {
        if (Interlocked.Decrement(ref _active) == 0)
        {
            // Re-armed by every last release, so it fires once the burst is over, not during it.
            IdleTrim.Change(TrimAfter, Timeout.InfiniteTimeSpan);
        }
    }
}

/// <summary>What one conversion encode takes from <see cref="ImageWorkGate"/>: encoder memory, whether it is AVIF, its internal parallelism class, and concurrent split pieces.</summary>
public readonly record struct ConversionWeight(
    int Megabytes, bool Avif, bool MultiThreaded = false, bool HeavySplit = false, int SplitPieces = 1);
