using Maki.Core.Images;

namespace Maki.Core.Tests;

public class ImageWorkGateTests
{
    [Fact]
    public async Task Conversion_encodes_never_run_more_than_the_limit_at_once()
    {
        ImageWorkGate.SetConversionLimit(2);
        try
        {
            var running = 0;
            var peak = 0;
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
            {
                var now = Interlocked.Increment(ref running);
                lock (this)
                {
                    peak = Math.Max(peak, now);
                }

                Thread.Sleep(30);
                Interlocked.Decrement(ref running);
                return 0;
            }, new ConversionWeight(1, false), CancellationToken.None))));

            Assert.InRange(peak, 1, 2);
            Assert.Equal(2, ImageWorkGate.ConversionLimit);
        }
        finally
        {
            ImageWorkGate.SetConversionLimit(null);
        }

        Assert.Equal(ImageWorkGate.Parallelism, ImageWorkGate.ConversionLimit);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    public async Task Avif_encodes_take_half_the_limit_rounded_up(int limit, int avifAtOnce)
    {
        // The limit clamps to the core count, so a small runner gets a lower one than asked.
        if (limit > ImageWorkGate.MaxConversionLimit)
        {
            limit = ImageWorkGate.MaxConversionLimit;
            avifAtOnce = (limit + 1) / 2;
        }

        ImageWorkGate.SetConversionLimit(limit);
        try
        {
            Assert.Equal(avifAtOnce, ImageWorkGate.ConversionsInFlight(avif: true));
            Assert.Equal(limit, ImageWorkGate.ConversionsInFlight(avif: false));
            var running = 0;
            var avifRunning = 0;
            var peak = 0;
            var avifPeak = 0;
            await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
            {
                var avif = i % 2 == 0;
                var now = Interlocked.Increment(ref running);
                var avifNow = avif ? Interlocked.Increment(ref avifRunning) : 0;
                lock (this)
                {
                    peak = Math.Max(peak, now);
                    avifPeak = Math.Max(avifPeak, avifNow);
                }

                Thread.Sleep(30);
                if (avif)
                {
                    Interlocked.Decrement(ref avifRunning);
                }

                Interlocked.Decrement(ref running);
                return 0;
            }, new ConversionWeight(1, i % 2 == 0), CancellationToken.None))));

            Assert.InRange(peak, 1, limit);
            Assert.InRange(avifPeak, 1, avifAtOnce);
        }
        finally
        {
            ImageWorkGate.SetConversionLimit(null);
        }

        Assert.Equal((ImageWorkGate.Parallelism + 1) / 2, ImageWorkGate.ConversionsInFlight(avif: true));
    }

    [Fact]
    public async Task Encodes_that_together_pass_the_memory_budget_run_one_at_a_time()
    {
        ImageWorkGate.SetConversionLimit(Math.Min(4, ImageWorkGate.MaxConversionLimit));
        try
        {
            var running = 0;
            var peak = 0;
            var heavy = new ConversionWeight(ImageWorkGate.ConversionBudgetMegabytes / 2 + 1, false);
            var oversized = new ConversionWeight(ImageWorkGate.ConversionBudgetMegabytes * 3, false);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
            {
                var now = Interlocked.Increment(ref running);
                lock (this)
                {
                    peak = Math.Max(peak, now);
                }

                Thread.Sleep(20);
                Interlocked.Decrement(ref running);
                return 0;
            }, i == 5 ? oversized : heavy, CancellationToken.None))));

            Assert.Equal(1, peak);
        }
        finally
        {
            ImageWorkGate.SetConversionLimit(null);
        }
    }

    [Fact]
    public async Task Background_encodes_hold_only_their_share_and_leave_the_rest_to_a_preview()
    {
        ImageWorkGate.SetConversionLimit(Math.Min(4, ImageWorkGate.MaxConversionLimit));
        try
        {
            Assert.Equal(Math.Min(640, ImageWorkGate.ConversionBudgetMegabytes), ImageWorkGate.BackgroundConversionBudgetMegabytes);
            var running = 0;
            var peak = 0;
            var half = new ConversionWeight(ImageWorkGate.BackgroundConversionBudgetMegabytes / 2, false);
            var spare = ImageWorkGate.ConversionBudgetMegabytes - 2 * half.Megabytes;
            var checkPreview = spare > 0 && ImageWorkGate.ConversionLimit >= 3;
            using var previewDone = new ManualResetEventSlim(!checkPreview);
            var background = Enumerable.Range(0, 5).Select(_ => Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
            {
                var now = Interlocked.Increment(ref running);
                lock (this)
                {
                    peak = Math.Max(peak, now);
                }

                previewDone.Wait(TimeSpan.FromSeconds(10));
                Thread.Sleep(20);
                Interlocked.Decrement(ref running);
                return 0;
            }, half, CancellationToken.None, background: true))).ToList();

            if (checkPreview)
            {
                while (Volatile.Read(ref running) < 2)
                {
                    await Task.Delay(5);
                }

                // Two background pages hold their whole share; a preview still gets the rest at once.
                var preview = ImageWorkGate.RunConversionAsync(() => 1, new ConversionWeight(spare, false), CancellationToken.None);
                Assert.Same(preview, await Task.WhenAny(preview, Task.Delay(TimeSpan.FromSeconds(5))));
                previewDone.Set();
            }

            await Task.WhenAll(background);
            Assert.Equal(Math.Min(2, ImageWorkGate.ConversionLimit), peak);
        }
        finally
        {
            ImageWorkGate.SetConversionLimit(null);
        }
    }

    [Fact]
    public void An_encode_is_weighed_by_its_encoder_memory()
    {
        Assert.InRange(ImageWorkGate.ConversionBudgetMegabytes, 64, 1024);
        var avif = ImageWorkGate.WeighConversion(1115, 1600, 3, PageEncoding.Avif);
        Assert.Equal(new ConversionWeight(1115 * 1600 * 50 / (1 << 20) + 10, true), avif);
        var webp = ImageWorkGate.WeighConversion(1115, 1600, 3, PageEncoding.Webp);
        var lossless = ImageWorkGate.WeighConversion(1115, 1600, 3, PageEncoding.LosslessWebp);
        Assert.True(webp.Megabytes < lossless.Megabytes && lossless.Megabytes < avif.Megabytes);
        Assert.False(webp.Avif);

        // Tall even AVIF strips tile via AvifGrid so their weight stays bounded well below single-frame 50 B/px.
        var tallAvif = ImageWorkGate.WeighConversion(900, 16_000, 3, PageEncoding.Avif);
        Assert.True(tallAvif.Avif);
        Assert.InRange(tallAvif.Megabytes, 150, 230);

        // Odd-dimension and alpha pages fall back to single-frame AVIF and keep the full single-frame weight.
        Assert.Equal(ImageWorkGate.ConversionBudgetMegabytes,
            ImageWorkGate.WeighConversion(16_001, 16_000, 3, PageEncoding.Avif).Megabytes);
        Assert.Equal(ImageWorkGate.ConversionBudgetMegabytes,
            ImageWorkGate.WeighConversion(16_000, 16_000, 4, PageEncoding.Avif).Megabytes);
        Assert.Equal(ImageWorkGate.ConversionBudgetMegabytes,
            ImageWorkGate.WeighConversion(16_000, 16_000, 3, PageEncoding.LosslessWebp).Megabytes);

        // Split weighting covers the heaviest legal untiled AVIF piece even when maxPieceHeight would tile.
        var splitAt5000 = ImageWorkGate.WeighSplitConversion(900, 16_000, 6000, 3, PageEncoding.Avif, heavySourceDecoder: false);
        var untiledPiece = ImageWorkGate.WeighConversion(900, 4096, 3, PageEncoding.Avif);
        Assert.True(splitAt5000.Megabytes >= untiledPiece.Megabytes + (int)((long)900 * 16_000 * 3 / (1 << 20)));

        // Heavy source decoders (WebP/AVIF/JXL) add extra buffer weight on splits.
        var splitWebpSource = ImageWorkGate.WeighSplitConversion(900, 16_000, 6000, 3, PageEncoding.Webp, heavySourceDecoder: true);
        var splitJpegSource = ImageWorkGate.WeighSplitConversion(900, 16_000, 6000, 3, PageEncoding.Webp, heavySourceDecoder: false);
        Assert.True(splitWebpSource.Megabytes > splitJpegSource.Megabytes);

        // 90-degree EXIF orientation swaps width and height before weighing a tiled AVIF strip.
        using var tall = NetVips.Image.Black(900, 6000, bands: 3).Cast(NetVips.Enums.BandFormat.Uchar);
        using var turned = tall.Rot90();
        using var tagged = turned.Mutate(m => m.Set(NetVips.GValue.GIntType, "orientation", 6));
        var rotatedJpeg = tagged.JpegsaveBuffer(q: 80);
        var avifSettings = new PageConversionSettings(PageConversionFormat.Avif, PageConversionStop.High, false);
        Assert.Equal(ImageWorkGate.WeighConversion(900, 6000, 3, PageEncoding.Avif),
            PageConversion.WeightOf(rotatedJpeg, ".jpg", avifSettings));

        var settings = new PageConversionSettings(PageConversionFormat.Avif, PageConversionStop.High, false);
        var page = ArchivePageConverterTests.Scan(600, 900, 1).EncodeJpeg(95);
        Assert.Equal(ImageWorkGate.WeighConversion(600, 900, 3, PageEncoding.Avif), PageConversion.WeightOf(page, ".jpg", settings));
        Assert.Equal(ImageWorkGate.LightConversion, PageConversion.WeightOf(page, ".jpg",
            new PageConversionSettings(PageConversionFormat.Webp, PageConversionStop.Lossless, false)));
        Assert.Equal(ImageWorkGate.LightConversion, PageConversion.WeightOf("not an image"u8.ToArray(), ".jpg", settings));
    }

    [Fact]
    public void A_limit_past_the_core_count_is_clamped()
    {
        ImageWorkGate.SetConversionLimit(ImageWorkGate.MaxConversionLimit + 10);
        try
        {
            Assert.Equal(ImageWorkGate.MaxConversionLimit, ImageWorkGate.ConversionLimit);
        }
        finally
        {
            ImageWorkGate.SetConversionLimit(null);
        }
    }

    [Fact]
    public async Task Heavy_splits_scale_with_quarter_limit_leave_previews_unblocked_and_multi_threaded_takes_half()
    {
        var limit = Math.Min(4, ImageWorkGate.MaxConversionLimit);
        ImageWorkGate.SetConversionLimit(limit);
        try
        {
            var expectedMtPeak = limit >= 3 ? (limit + 1) / 2 : limit;
            var mtRunning = 0;
            var mtPeak = 0;
            var mtWeight = new ConversionWeight(1, Avif: false, MultiThreaded: true);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
            {
                var now = Interlocked.Increment(ref mtRunning);
                lock (this) mtPeak = Math.Max(mtPeak, now);
                Thread.Sleep(25);
                Interlocked.Decrement(ref mtRunning);
                return 0;
            }, mtWeight, CancellationToken.None))));
            Assert.InRange(mtPeak, 1, expectedMtPeak);

            var heavyRunning = 0;
            var heavyPeak = 0;
            var heavySplit = new ConversionWeight(1, Avif: true, MultiThreaded: true, HeavySplit: true, SplitPieces: 2);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
            {
                var now = Interlocked.Increment(ref heavyRunning);
                lock (this) heavyPeak = Math.Max(heavyPeak, now);
                Thread.Sleep(25);
                Interlocked.Decrement(ref heavyRunning);
                return 0;
            }, heavySplit, CancellationToken.None, background: true))));
            Assert.Equal((limit + 3) / 4, heavyPeak);

            // A foreground preview of a HeavySplit weight must not block behind a background heavy split when limit >= 3.
            if (limit >= 3)
            {
                using var bgStarted = new ManualResetEventSlim();
                using var releaseBg = new ManualResetEventSlim();
                var bg = Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
                {
                    bgStarted.Set();
                    releaseBg.Wait(TimeSpan.FromSeconds(10));
                    return 0;
                }, heavySplit, CancellationToken.None, background: true));
                Assert.True(bgStarted.Wait(TimeSpan.FromSeconds(5)));

                var preview = ImageWorkGate.RunConversionAsync(() => 1, heavySplit, CancellationToken.None, background: false);
                Assert.Same(preview, await Task.WhenAny(preview, Task.Delay(TimeSpan.FromSeconds(5))));
                releaseBg.Set();
                await bg;
            }

            // Resizing ConversionLimit upward unblocks queued work cleanly without deadlock.
            if (ImageWorkGate.MaxConversionLimit >= 6)
            {
                ImageWorkGate.SetConversionLimit(1);
                using var firstStarted = new ManualResetEventSlim();
                using var releaseFirst = new ManualResetEventSlim();
                var first = Task.Run(() => ImageWorkGate.RunConversionAsync(() =>
                {
                    firstStarted.Set();
                    releaseFirst.Wait(TimeSpan.FromSeconds(10));
                    return 1;
                }, heavySplit, CancellationToken.None, background: true));
                Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(5)));

                var second = Task.Run(() => ImageWorkGate.RunConversionAsync(() => 2, heavySplit, CancellationToken.None, background: true));
                ImageWorkGate.SetConversionLimit(6);
                Assert.Same(second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5))));
                releaseFirst.Set();
                await first;
            }
        }
        finally
        {
            ImageWorkGate.SetConversionLimit(null);
        }
    }

    [Fact]
    public void In_flight_slots_and_jxl_threads_adapt_to_page_weight_and_limit()
    {
        var limit = Math.Min(4, ImageWorkGate.MaxConversionLimit);
        ImageWorkGate.SetConversionLimit(limit);
        try
        {
            var smallWebp = new ConversionWeight(10, Avif: false);
            var smallJxl = new ConversionWeight(10, Avif: false, MultiThreaded: true);
            var tallJxl = new ConversionWeight(ImageWorkGate.BackgroundConversionBudgetMegabytes / 2 + 10, Avif: false, MultiThreaded: true);
            var heavySplit = new ConversionWeight(10, Avif: true, MultiThreaded: true, HeavySplit: true, SplitPieces: 2);

            Assert.Equal(
                Math.Min(limit, Math.Max(1, ImageWorkGate.BackgroundConversionBudgetMegabytes / smallWebp.Megabytes)),
                ImageWorkGate.InFlightSlotsFor(smallWebp, background: true));
            var expectedSmallJxlLanes = limit >= 3 ? (limit + 1) / 2 : limit;
            Assert.Equal(
                Math.Min(expectedSmallJxlLanes, Math.Max(1, ImageWorkGate.BackgroundConversionBudgetMegabytes / smallJxl.Megabytes)),
                ImageWorkGate.InFlightSlotsFor(smallJxl, background: true));
            Assert.Equal(1, ImageWorkGate.InFlightSlotsFor(tallJxl, background: true));
            Assert.Equal((limit + 3) / 4, ImageWorkGate.InFlightSlotsFor(heavySplit, background: true));

            if (JpegXl.ThreadsAvailable && limit >= 4)
            {
                Assert.Equal(2, ImageWorkGate.JxlThreadsFor(smallJxl, background: true));
                Assert.Equal(4, ImageWorkGate.JxlThreadsFor(tallJxl, background: true));
                Assert.Equal(4, ImageWorkGate.JxlThreadsFor(heavySplit, background: true));
                Assert.Equal(2, ImageWorkGate.SplitPieceParallelism(SplitEncoding.Avif, maxPieces: 2));
                Assert.Equal(2, ImageWorkGate.SplitPieceParallelism(SplitEncoding.Webp, maxPieces: 2));
                Assert.Equal(1, ImageWorkGate.SplitPieceParallelism(SplitEncoding.Jxl, maxPieces: 2));
            }

            ImageWorkGate.SetConversionLimit(1);
            Assert.Equal(1, ImageWorkGate.JxlThreadsFor(tallJxl, background: true));
            Assert.Equal(1, ImageWorkGate.SplitPieceParallelism(SplitEncoding.Webp, maxPieces: 2));
            Assert.Equal(1, ImageWorkGate.SplitPieceParallelism(SplitEncoding.Avif, maxPieces: 2));
        }
        finally
        {
            ImageWorkGate.SetConversionLimit(null);
        }
    }

    [Fact]
    public void Rotated_webp_over_64kb_reports_oriented_dimensions_for_weighting()
    {
        // WebP stores EXIF after the image bitstream, so a >64 KB rotated WebP must not miss orientation 6.
        using var tall = NetVips.Image.Gaussnoise(900, 1800, sigma: 40, mean: 128).Cast(NetVips.Enums.BandFormat.Uchar);
        using var rgb = tall.Bandjoin(tall, tall).Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
        using var turned = rgb.Rot90();
        using var tagged = turned.Mutate(m => m.Set(NetVips.GValue.GIntType, "orientation", 6));
        var webp = tagged.WebpsaveBuffer(q: 95, keep: NetVips.Enums.ForeignKeep.Exif);
        Assert.True(webp.Length > 64 * 1024, $"Expected >64 KB WebP fixture, got {webp.Length} bytes");

        Assert.Equal((900, 1800, 3), ImageCodec.TryOrientedShape(webp));
        Assert.Equal((900, 1800, 3), ImageCodec.TryOrientedShape(webp.AsSpan(), () => new MemoryStream(webp, writable: false)));
    }
}
