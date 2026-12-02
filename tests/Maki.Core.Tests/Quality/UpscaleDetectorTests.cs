using Maki.Core.Quality;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Tests.Quality;

public class UpscaleDetectorTests
{
    /// <summary>
    /// Hard-edged discs and rings on white: line art, whose step edges carry detail up to the
    /// sampling rate as an inked page does.
    /// </summary>
    internal static VipsImage LineArt(int width, int height, int seed)
    {
        var random = new Random(seed);
        var pixels = new byte[width * height];
        Array.Fill(pixels, (byte)255);
        for (var shape = 0; shape < 400; shape++)
        {
            var cx = random.NextDouble() * width;
            var cy = random.NextDouble() * height;
            var radius = 4 + random.NextDouble() * 60;
            var ink = (byte)random.Next(0, 160);
            var ring = random.Next(2) == 0;
            for (var y = (int)Math.Max(0, cy - radius); y < Math.Min(height, cy + radius); y++)
            for (var x = (int)Math.Max(0, cx - radius); x < Math.Min(width, cx + radius); x++)
            {
                var d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (ring ? Math.Abs(d - radius * 0.8) < 1.5 : d < radius) pixels[y * width + x] = ink;
            }
        }

        return VipsImage.NewFromMemory(pixels, width, height, 1, Enums.BandFormat.Uchar);
    }

    internal static byte[] NativePage(int width = 1600, int height = 2200, int seed = 1)
    {
        using var image = LineArt(width, height, seed);
        return image.JpegsaveBuffer(q: 92);
    }

    /// <summary>A native page reduced to half its size, then enlarged 2x again.</summary>
    internal static byte[] UpscaledPage(int width = 1600, int height = 2200, int seed = 1)
    {
        using var native = LineArt(width, height, seed);
        using var small = native.Resize(0.5);
        using var large = small.Resize(2);
        return large.JpegsaveBuffer(q: 92);
    }

    private static byte[] FlatPage()
    {
        using var black = VipsImage.Black(1600, 2200);
        using var image = (black + 240).Cast(Enums.BandFormat.Uchar);
        return image.PngsaveBuffer();
    }

    [Fact]
    public async Task A_native_page_falls_off_above_the_threshold_and_an_enlarged_one_below_it()
    {
        var native = await UpscaleDetector.AnalyseAsync(NativePage());
        var upscaled = await UpscaleDetector.AnalyseAsync(UpscaledPage());
        Assert.True(native > UpscaleDetector.FalloffThreshold, $"native {native}");
        Assert.True(upscaled < UpscaleDetector.FalloffThreshold, $"upscaled {upscaled}");
    }

    [Fact]
    public async Task A_copy_is_called_upscaled_from_the_median_of_its_pages()
    {
        byte[][] pages = [UpscaledPage(seed: 1), UpscaledPage(seed: 2), NativePage(seed: 3)];

        Assert.Equal(UpscaleDetector.Upscaled, await UpscaleDetector.FactorOfAsync(pages, 1600));
        Assert.Equal(UpscaleDetector.Native,
            await UpscaleDetector.FactorOfAsync([NativePage(seed: 1), NativePage(seed: 2)], 1600));
    }

    [Fact]
    public async Task A_narrow_copy_gets_no_verdict_and_no_page_is_read()
    {
        static IEnumerable<byte[]> NeverRead()
        {
            throw new InvalidOperationException("A narrow copy must not read its pages.");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        Assert.Null(await UpscaleDetector.FactorOfAsync(NeverRead(), UpscaleDetector.MinWidth - 1));
        Assert.Null(await UpscaleDetector.FactorOfAsync(NeverRead(), null));
        Assert.Null(UpscaleDetector.Combine([0.01], 1000));
    }

    [Fact]
    public async Task Flat_unreadable_and_tiny_pages_say_nothing()
    {
        Assert.Null(await UpscaleDetector.AnalyseAsync(FlatPage()));
        Assert.Null(await UpscaleDetector.AnalyseAsync("not an image"u8.ToArray()));
        Assert.Null(await UpscaleDetector.AnalyseAsync(NativePage(200, 200)));
        Assert.Null(await UpscaleDetector.FactorOfAsync([FlatPage()], 1600));
    }

    [Fact]
    public void The_fft_matches_a_direct_transform()
    {
        var random = new Random(4);
        var re = Enumerable.Range(0, 16).Select(_ => random.NextDouble()).ToArray();
        var im = new double[16];
        var expected = Enumerable.Range(0, 16).Select(k =>
        {
            double sumRe = 0, sumIm = 0;
            for (var n = 0; n < 16; n++)
            {
                var angle = -2 * Math.PI * k * n / 16;
                sumRe += re[n] * Math.Cos(angle);
                sumIm += re[n] * Math.Sin(angle);
            }

            return (sumRe, sumIm);
        }).ToList();

        Fft.Transform(re, im);

        for (var k = 0; k < 16; k++)
        {
            Assert.Equal(expected[k].sumRe, re[k], 9);
            Assert.Equal(expected[k].sumIm, im[k], 9);
        }
    }

}

/// <summary>
/// Holds the process-wide image gate's whole budget, so it runs alone: in parallel it would stall every
/// other test that decodes an image.
/// </summary>
[CollectionDefinition(nameof(ImageGateHolders), DisableParallelization = true)]
public class ImageGateHolders;

[Collection(nameof(ImageGateHolders))]
public class UpscaleDetectorGateTests
{
    [Fact]
    public async Task The_decode_waits_for_room_in_the_image_gate()
    {
        var page = UpscaleDetectorTests.NativePage();
        Task<double?> analysis;
        using (await Maki.Core.Images.ImageWorkGate.HoldAsync(Maki.Core.Images.ImageWorkGate.BudgetMegapixels))
        {
            analysis = Task.Run(() => UpscaleDetector.AnalyseAsync(page));
            await Task.Delay(300);
            Assert.False(analysis.IsCompleted);
        }

        Assert.NotNull(await analysis.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
