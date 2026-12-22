using System.Collections.Concurrent;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;

namespace Maki.Core.Tests;

/// <summary>
/// Pages here are flat panels, gradients and noisy texture with a made-up two-colour stamp blended in
/// at opacity 0.45 at a fixed column and a random row, then saved as lossy WebP the way aggregator pages
/// arrive. The learner has to find the stamp with no template, fit its opacity, and the finder and
/// remover have to work on pages it never saw.
/// </summary>
public abstract class WatermarkTestBase
{
    protected const int PageWidth = 800;
    protected const int PageHeight = 520;
    protected const int StampX = 560;
    protected const int StampW = 168;
    protected const int StampH = 30;
    protected const float Alpha = 0.45f;

    protected static readonly bool[] Shape = MakeShape();

    protected static readonly int InkWidth = Enumerable.Range(0, StampW).Last(x => Enumerable.Range(0, StampH).Any(y => Shape[y * StampW + x])) + 1;

    private static bool[] MakeShape()
    {
        var s = new bool[StampW * StampH];
        for (var letter = 0; letter < 7; letter++)
        {
            var x0 = letter * 24;
            for (var y = 0; y < StampH; y++)
            {
                for (var x = x0; x < x0 + 18; x++)
                {
                    var bar = x < x0 + 5 || x >= x0 + 13 || (letter % 2 == 0 ? y < 6 || (y >= 12 && y < 18) : y >= StampH - 6);
                    s[y * StampW + x] = bar;
                }
            }
        }

        return s;
    }

    private static (byte R, byte G, byte B) StampColour(int x) => x < StampW / 2 ? ((byte)235, (byte)90, (byte)110) : ((byte)250, (byte)250, (byte)250);

    protected enum Ground { White, Black, Flat, Gradient, Noise }

    protected static byte[] Background(Random random, Ground ground, int left = StampX)
    {
        var rgb = new byte[PageWidth * PageHeight * 3];
        var (r, g, b) = ((byte)random.Next(40, 220), (byte)random.Next(40, 220), (byte)random.Next(40, 220));
        for (var y = 0; y < PageHeight; y++)
        {
            for (var x = 0; x < PageWidth; x++)
            {
                var i = (y * PageWidth + x) * 3;
                (byte, byte, byte) c = ground switch
                {
                    Ground.White => (255, 255, 255),
                    Ground.Black => (0, 0, 0),
                    Ground.Flat => (r, g, b),
                    Ground.Gradient => ((byte)(r * y / PageHeight + 20), (byte)(g * (PageHeight - y) / PageHeight + 20), b),
                    _ => ((byte)Math.Clamp(r + random.Next(-12, 13), 0, 255), (byte)Math.Clamp(g + random.Next(-12, 13), 0, 255), (byte)Math.Clamp(b + random.Next(-12, 13), 0, 255)),
                };
                (rgb[i], rgb[i + 1], rgb[i + 2]) = c;
            }
        }

        // A few dark strokes away from the stamp's column, so pages are not empty.
        for (var k = 0; k < 4; k++)
        {
            var y0 = random.Next(0, PageHeight - 4);
            var x0 = left == StampX ? random.Next(0, 400) : random.Next(left + StampW + 20, left + StampW + 420);
            for (var y = y0; y < y0 + 3; y++)
            {
                for (var x = x0; x < Math.Min(PageWidth, x0 + 120); x++)
                {
                    var i = (y * PageWidth + x) * 3;
                    rgb[i] = rgb[i + 1] = rgb[i + 2] = 20;
                }
            }
        }

        return rgb;
    }

    protected static void Stamp(byte[] rgb, int top, int left = StampX)
    {
        for (var y = 0; y < StampH; y++)
        {
            for (var x = 0; x < StampW; x++)
            {
                if (!Shape[y * StampW + x])
                {
                    continue;
                }

                var (cr, cg, cb) = StampColour(x);
                var i = ((top + y) * PageWidth + left + x) * 3;
                rgb[i] = (byte)MathF.Round((1 - Alpha) * rgb[i] + Alpha * cr);
                rgb[i + 1] = (byte)MathF.Round((1 - Alpha) * rgb[i + 1] + Alpha * cg);
                rgb[i + 2] = (byte)MathF.Round((1 - Alpha) * rgb[i + 2] + Alpha * cb);
            }
        }
    }

    private static byte[] Lossy(byte[] rgb)
    {
        var r = new Raster(PageWidth, PageHeight, 3);
        rgb.CopyTo(r.Pixels, 0);
        return Raster.Decode(r.EncodeWebp(85), 3).Pixels;
    }

    protected sealed class Made(WatermarkPage page, byte[] rawBg, int top)
    {
        private byte[]? _clean;
        public WatermarkPage Page { get; } = page;
        public byte[] Clean => _clean ??= Lossy(rawBg);
        public int Top { get; } = top;
    }

    private static readonly ConcurrentDictionary<(int Seed, int Count, bool Stamped, bool NearTop, int Left), List<Made>> PagesCache = new();

    protected static List<Made> Pages(int seed, int count, bool stamped = true, bool nearTop = false, int left = StampX) =>
        PagesCache.GetOrAdd((seed, count, stamped, nearTop, left), static key =>
        {
            var (seed, count, stamped, nearTop, left) = key;
            var random = new Random(seed);
            var grounds = new[] { Ground.White, Ground.White, Ground.White, Ground.Black, Ground.Flat, Ground.Gradient, Ground.Noise };
            var raw = new (byte[] Bg, byte[] Marked, int Top)[count];
            for (var n = 0; n < count; n++)
            {
                var ground = grounds[n % grounds.Length];
                var bg = Background(random, ground, left);
                var top = nearTop && n % 2 == 0 ? random.Next(1, 5) : random.Next(20, PageHeight - StampH - 20);
                var marked = (byte[])bg.Clone();
                if (stamped)
                {
                    Stamp(marked, top, left);
                }

                raw[n] = (bg, marked, top);
            }

            var results = new Made[count];
            Parallel.For(0, count, n =>
            {
                var (bg, marked, top) = raw[n];
                results[n] = new Made(new WatermarkPage(n / 10, Lossy(marked), PageWidth, PageHeight), bg, top);
            });

            return [.. results];
        });

    protected static readonly Lazy<(List<Made> Train, WatermarkSeed Seed, WatermarkLearner.FitResult Fit)> Learned = new(() =>
    {
        var train = Pages(1, 42);
        var seeds = WatermarkLearner.Discover(train.Select(m => m.Page));
        Assert.NotEmpty(seeds);
        var fit = WatermarkLearner.Fit(train.Select(m => m.Page), seeds[0]);
        return (train, seeds[0], fit);
    });

    protected static byte[] Columns(byte[] rgb, int left, int right)
    {
        var o = new byte[(right - left) * PageHeight * 3];
        for (var y = 0; y < PageHeight; y++)
        {
            Array.Copy(rgb, (y * PageWidth + left) * 3, o, y * (right - left) * 3, (right - left) * 3);
        }

        return o;
    }

    protected static string Hash(float[] a) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan())))[..16];
}

public class WatermarkTests : WatermarkTestBase
{

    [Fact]
    public void The_learner_finds_the_stamp_by_its_repetition_on_flat_backgrounds()
    {
        var seed = Learned.Value.Seed;
        Assert.Equal(PageWidth, seed.PageWidth);
        Assert.InRange(seed.MarkX, StampX - 2, StampX + 2);
        Assert.InRange(seed.MarkWidth, InkWidth - 1, InkWidth + 3);
        Assert.NotNull(seed.OverBlack);
    }

    [Fact]
    public void The_fit_recovers_the_stamps_opacity()
    {
        var fit = Learned.Value.Fit;
        Assert.NotNull(fit.Template);
        var t = fit.Template!;
        var inside = Enumerable.Range(0, t.AY.Length).Where(p => t.Support[p] && t.AY[p] > 0.1f).Select(p => t.AY[p]).Order().ToArray();
        Assert.NotEmpty(inside);
        Assert.InRange(inside[inside.Length / 2], Alpha - 0.04f, Alpha + 0.04f);
        Assert.True(t.MaxOpacity < 0.7f, $"max opacity {t.MaxOpacity}");
    }

    [Fact]
    public void The_finder_finds_the_stamp_on_new_pages_and_nothing_on_clean_ones()
    {
        var t = Learned.Value.Fit.Template!;
        var finder = new WatermarkFinder(t);
        var test = Pages(7, 21);
        var found = 0;
        foreach (var m in test)
        {
            var hits = finder.Find(m.Page.Rgb, m.Page.Width, m.Page.Height);
            if (hits.Count == 1 && Math.Abs(hits[0].Y - m.Top) <= 2 && Math.Abs(hits[0].X - StampX) <= 2)
            {
                found++;
            }
        }

        Assert.True(found >= 19, $"found {found} of {test.Count}");
        foreach (var m in Pages(9, 14, stamped: false))
        {
            Assert.Empty(finder.Find(m.Page.Rgb, m.Page.Width, m.Page.Height));
        }
    }

    [Fact]
    public void Removal_brings_the_page_back_close_to_the_unmarked_one()
    {
        var t = Learned.Value.Fit.Template!;
        var finder = new WatermarkFinder(t);
        foreach (var m in Pages(11, 14))
        {
            var rgb = (byte[])m.Page.Rgb.Clone();
            var hit = Assert.Single(finder.Find(rgb, PageWidth, PageHeight));
            Assert.True(WatermarkRemover.Remove(rgb, PageWidth, PageHeight, t, hit.X - t.Mark.X, hit.Y - t.Mark.Y));
            double before = 0, after = 0;
            var n = 0;
            for (var y = m.Top; y < m.Top + StampH; y++)
            {
                for (var x = StampX; x < StampX + StampW; x++)
                {
                    if (!Shape[(y - m.Top) * StampW + x - StampX])
                    {
                        continue;
                    }

                    for (var c = 0; c < 3; c++)
                    {
                        var i = (y * PageWidth + x) * 3 + c;
                        before += Math.Abs(m.Page.Rgb[i] - m.Clean[i]);
                        after += Math.Abs(rgb[i] - m.Clean[i]);
                        n++;
                    }
                }
            }

            Assert.True(after / n < 6 && after < before / 5, $"error {before / n:F1} -> {after / n:F1}");
        }
    }

    [Fact]
    public void A_shape_seen_once_a_chapter_is_not_a_stamp()
    {
        var pages = Pages(41, 42).Select((m, n) => m.Page with { Chapter = n }).ToList();
        Assert.Empty(WatermarkLearner.Discover(pages));
        Assert.NotEmpty(WatermarkLearner.Discover(pages.Select((p, n) => p with { Chapter = n / 2 })));
    }

    private static WatermarkPage Padded(WatermarkPage p, int width, int height)
    {
        var rgb = new byte[width * height * 3];
        Array.Fill(rgb, (byte)255);
        for (var y = 0; y < p.Height; y++)
        {
            Array.Copy(p.Rgb, y * p.Width * 3, rgb, y * width * 3, p.Width * 3);
        }

        return p with { Rgb = rgb, Width = width, Height = height };
    }

    private static WatermarkPage Speckled(int seed, int width, int height)
    {
        var random = new Random(seed);
        var rgb = new byte[width * height * 3];
        for (var i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = rgb[i + 1] = rgb[i + 2] = random.Next(30) == 0 ? (byte)random.Next(256) : random.Next(2) == 0 ? (byte)255 : (byte)0;
        }

        return new WatermarkPage(0, rgb, width, height);
    }

    private static string Describe(IEnumerable<WatermarkSeed> seeds) =>
        string.Join("\n", seeds
            .OrderBy(s => s.PageWidth).ThenBy(s => s.MarkX).ThenBy(s => s.MarkHeight)
            .Select(s => $"{s.PageWidth} {s.MarkX} {s.MarkWidth}x{s.MarkHeight} {s.Pages} {s.Chapters} {Hash(s.OverWhite)} {(s.OverBlack is null ? "-" : Hash(s.OverBlack))}"));

    [Fact]
    public void Pages_of_other_sizes_in_between_change_nothing_discovery_finds()
    {
        var small = Pages(1, 42).Select(m => m.Page).ToList();
        var large = small.Select(p => Padded(p, 960, 780)).ToList();
        var speckled = Speckled(5, 1100, 1300);
        var smallFirst = small.Zip(large).SelectMany(p => new[] { p.First, p.Second }).Prepend(speckled).ToList();
        var largeFirst = large.Zip(small).SelectMany(p => new[] { p.First, p.Second }).Prepend(speckled).ToList();

        List<WatermarkSeed> largeSeeds = null!;
        string smallFirstDesc = null!;
        string largeFirstDesc = null!;
        Parallel.Invoke(
            () => largeSeeds = WatermarkLearner.Discover(large),
            () => smallFirstDesc = Describe(WatermarkLearner.Discover(smallFirst)),
            () => largeFirstDesc = Describe(WatermarkLearner.Discover(largeFirst)));

        var expected = Describe(new[] { Learned.Value.Seed }.Concat(largeSeeds));
        Assert.Contains("\n960 ", expected);
        Assert.Equal(expected, smallFirstDesc);
        Assert.Equal(expected, largeFirstDesc);
    }

    [Fact]
    public void Releasing_the_scratch_between_pages_changes_nothing_discovery_finds()
    {
        var small = Pages(1, 42).Select(m => m.Page).ToList();
        var mixed = small.Zip(small.Select(p => Padded(p, 960, 780))).SelectMany(p => new[] { p.First, p.Second })
            .Prepend(Speckled(5, 1100, 1300)).ToList();
        var expected = Describe(WatermarkLearner.Discover(mixed));

        var scratch = new WatermarkLearner.Scratch();
        IEnumerable<WatermarkPage> Releasing()
        {
            for (var n = 0; n < mixed.Count; n++)
            {
                if (n % 3 == 1)
                {
                    scratch.Release();
                }

                yield return mixed[n];
            }
        }

        Assert.Equal(expected, Describe(WatermarkLearner.Discover(Releasing(), scratch)));
    }

    [Theory]
    [InlineData(300, 41, true)]
    [InlineData(319, 52, true)]
    [InlineData(320, 60, false)]
    [InlineData(321, 63, true)]
    [InlineData(385, 64, false)]
    [InlineData(449, 121, false)]
    public void A_mark_is_boxed_exactly_wherever_its_columns_fall(int width, int left, bool white)
    {
        // Two bars joined only below, with a gap wider than the dilation, and the page's last column inked.
        const int height = 240, markWidth = 90, markHeight = 24;
        byte ground = white ? (byte)255 : (byte)0, ink = white ? (byte)246 : (byte)9;
        var pages = Enumerable.Range(0, 8).Select(n =>
        {
            var rgb = new byte[width * height * 3];
            Array.Fill(rgb, ground);
            var top = 20 + n * 17;
            for (var y = 0; y < markHeight; y++)
            {
                for (var x = 0; x < markWidth; x++)
                {
                    if (x < 8 || x >= markWidth - 8 || y >= markHeight - 4)
                    {
                        rgb[((top + y) * width + left + x) * 3 + (x + y) % 3] = ink;
                    }
                }
            }

            for (var y = 0; y < height; y++)
            {
                rgb[(y * width + width - 1) * 3] = ink;
            }

            return new WatermarkPage(n / 4, rgb, width, height);
        }).ToList();

        // A black look only counts next to a white one, so the black pages follow their inverse.
        if (!white)
        {
            pages.AddRange(pages.Select(p => p with { Rgb = [.. p.Rgb.Select(v => (byte)(255 - v))] }).ToList());
        }

        var seed = Assert.Single(WatermarkLearner.Discover(pages));
        Assert.Equal((left, markWidth, markHeight, 8), (seed.MarkX, seed.MarkWidth, seed.MarkHeight, seed.Pages));
        Assert.Equal(white, seed.OverBlack is null);
    }

    [Fact]
    public void Copies_whose_box_runs_off_the_page_do_not_spoil_the_fit()
    {
        var train = Pages(21, 42, nearTop: true);
        var seeds = WatermarkLearner.Discover(train.Select(m => m.Page));
        var t = WatermarkLearner.Fit(train.Select(m => m.Page), Assert.Single(seeds)).Template;
        Assert.NotNull(t);
        Assert.All(new[] { t!.AY, t.DY, t.DU, t.DV, t.Noise }, a => Assert.All(a, v => Assert.True(float.IsFinite(v))));

        var finder = new WatermarkFinder(t);
        foreach (var m in Pages(23, 7, nearTop: true).Where(m => m.Top < 5))
        {
            var rgb = (byte[])m.Page.Rgb.Clone();
            var hit = Assert.Single(finder.Find(rgb, PageWidth, PageHeight));
            WatermarkRemover.Remove(rgb, PageWidth, PageHeight, t, hit.X - t.Mark.X, hit.Y - t.Mark.Y);
            for (var y = 0; y < m.Top + StampH; y++)
            {
                for (var x = StampX; x < StampX + StampW; x++)
                {
                    var i = (y * PageWidth + x) * 3;
                    Assert.True(Math.Abs(rgb[i] - m.Clean[i]) < 40, $"pixel {x},{y}: {rgb[i]} against {m.Clean[i]}");
                }
            }
        }
    }

    [Fact]
    public void A_stamp_flush_with_the_side_of_the_page_is_found_at_its_own_column()
    {
        var train = Pages(31, 42, left: 0);
        var seeds = WatermarkLearner.Discover(train.Select(m => m.Page));
        var t = WatermarkLearner.Fit(train.Select(m => m.Page), Assert.Single(seeds)).Template;
        Assert.NotNull(t);

        var finder = new WatermarkFinder(t!);
        foreach (var m in Pages(33, 14, left: 0))
        {
            var rgb = (byte[])m.Page.Rgb.Clone();
            var hit = Assert.Single(finder.Find(rgb, PageWidth, PageHeight));
            Assert.InRange(hit.X, 0, 1);
            WatermarkRemover.Remove(rgb, PageWidth, PageHeight, t!, hit.X - t!.Mark.X, hit.Y - t.Mark.Y);
            double before = 0, after = 0;
            var n = 0;
            for (var y = m.Top; y < m.Top + StampH; y++)
            {
                for (var x = 0; x < StampW; x++)
                {
                    if (!Shape[(y - m.Top) * StampW + x])
                    {
                        continue;
                    }

                    for (var c = 0; c < 3; c++)
                    {
                        var i = (y * PageWidth + x) * 3 + c;
                        before += Math.Abs(m.Page.Rgb[i] - m.Clean[i]);
                        after += Math.Abs(rgb[i] - m.Clean[i]);
                        n++;
                    }
                }
            }

            // Less page around it to work from than the main test's stamp, so a little more is left.
            Assert.True(after / n < 8 && after < before / 5, $"top {m.Top} hit {hit.Y} error {before / n:F1} -> {after / n:F1}");
        }
    }
}

public class WatermarkColumnTests : WatermarkTestBase
{
    [Theory]
    [InlineData(StampX)]
    [InlineData(0)]
    [InlineData(PageWidth - StampW)]
    public void The_finder_finds_the_same_hits_in_its_columns_as_on_the_whole_page(int left)
    {
        var train = Pages(51 + left, 42, left: left);
        var t = WatermarkLearner.Fit(train.Select(m => m.Page), Assert.Single(WatermarkLearner.Discover(train.Select(m => m.Page)))).Template;
        Assert.NotNull(t);
        var finder = new WatermarkFinder(t!);
        var (l, r) = finder.ColumnsRead;
        Assert.Equal(left == 0 ? 0 : l, l);
        Assert.Equal(left == PageWidth - StampW ? PageWidth : r, r);

        var pages = Pages(53 + left, 14, left: left).Concat(Pages(55 + left, 7, stamped: false, left: left)).ToList();
        var hits = 0;
        foreach (var m in pages)
        {
            var whole = finder.Find(m.Page.Rgb, PageWidth, PageHeight);
            hits += whole.Count;
            Assert.Equal(whole, finder.Find(Columns(m.Page.Rgb, l, r), PageWidth, PageHeight, l, r - l));

            // A union with another finder's columns is wider; that changes nothing either.
            int wl = Math.Max(0, l - 37), wr = Math.Min(PageWidth, r + 11);
            Assert.Equal(whole, finder.Find(Columns(m.Page.Rgb, wl, wr), PageWidth, PageHeight, wl, wr - wl));
        }

        Assert.True(hits >= 12, $"{hits} hits");
        Assert.Throws<ArgumentException>(() => finder.Find(Columns(pages[0].Page.Rgb, l + 1, r), PageWidth, PageHeight, l + 1, r - l - 1));
    }

    [Fact]
    public void Decoding_columns_gives_the_whole_decodes_pixels()
    {
        var rgb = Pages(61, 1)[0].Page.Rgb;
        var raster = new Raster(PageWidth, PageHeight, 3);
        rgb.CopyTo(raster.Pixels, 0);
        foreach (var bytes in new[] { raster.EncodeWebp(85), raster.EncodeJpeg(88), raster.EncodePng(compression: 1) })
        {
            var whole = Raster.Decode(bytes, 3);
            foreach (var (left, right) in new[] { (0, 9), (541, 741), (PageWidth - 200, PageWidth), (-5, PageWidth + 5) })
            {
                var (columns, x, width, height) = Raster.DecodeColumns(bytes, left, right);
                Assert.Equal((PageWidth, PageHeight), (width, height));
                Assert.Equal(Math.Max(0, left), x);
                Assert.Equal(Columns(whole.Pixels, x, Math.Min(PageWidth, right)), columns!.Pixels);
            }

            Assert.Null(Raster.DecodeColumns(bytes, PageWidth, PageWidth + 4).Columns);
        }
    }

    [Fact]
    public void A_box_running_off_the_page_is_cut_to_it()
    {
        var t = Learned.Value.Fit.Template!;
        var rgb = (byte[])Pages(13, 1)[0].Page.Rgb.Clone();
        Assert.True(WatermarkRemover.Remove(rgb, PageWidth, PageHeight, t, t.Left, -t.Mark.Y - 4));
        Assert.True(WatermarkRemover.Remove(rgb, PageWidth, PageHeight, t, PageWidth - t.Width / 2, PageHeight - t.Height / 2));
        Assert.False(WatermarkRemover.Remove(rgb, PageWidth, PageHeight, t, PageWidth + 10, 0));
    }

    [Fact]
    public void A_template_survives_a_round_trip()
    {
        var t = Learned.Value.Fit.Template!;
        var back = WatermarkTemplate.Deserialize(t.Serialize());
        Assert.NotNull(back);
        Assert.Equal((t.Width, t.Height, t.PageWidth, t.Left, t.Mark), (back!.Width, back.Height, back.PageWidth, back.Left, back.Mark));
        Assert.Equal(t.Support, back.Support);
        for (var p = 0; p < t.AY.Length; p++)
        {
            Assert.InRange(back.AY[p] - t.AY[p], -0.002f, 0.002f);
            Assert.InRange(back.DY[p] - t.DY[p], -0.2f, 0.2f);
        }

        Assert.Null(WatermarkTemplate.Deserialize([1, 2, 3]));
    }

    [Fact]
    public void Chroma_upsampling_inverts_its_own_downsampling()
    {
        const int w = 20, h = 14;
        var low = Enumerable.Range(0, w / 2 * (h / 2)).Select(i => 40 * MathF.Sin(i % (w / 2) * 0.5f) * MathF.Cos(i / (w / 2) * 0.4f)).ToArray();
        var full = WatermarkMath.Up2(low, w / 2, h / 2, w, h);
        var back = WatermarkMath.LowresSamples(full, w, h, out var dw, out var dh);
        Assert.Equal((w / 2, h / 2), (dw, dh));
        Assert.True(low.Zip(back, (a, b) => Math.Abs(a - b)).Average() < 0.3);
    }
}

public class WatermarkFitTests : WatermarkTestBase
{
    /// <summary>Pages as <see cref="Pages"/> makes them but never encoded, so the golden fits below depend on no codec.</summary>
    private static IEnumerable<WatermarkPage> RawPages(int seed, int count, bool nearTop = false)
    {
        var random = new Random(seed);
        var grounds = new[] { Ground.White, Ground.White, Ground.White, Ground.Black, Ground.Flat, Ground.Gradient, Ground.Noise };
        for (var n = 0; n < count; n++)
        {
            var rgb = Background(random, grounds[n % grounds.Length]);
            Stamp(rgb, nearTop && n % 2 == 0 ? random.Next(1, 5) : random.Next(20, PageHeight - StampH - 20));
            yield return new WatermarkPage(n / 10, rgb, PageWidth, PageHeight);
        }
    }

    /// <summary>
    /// Tall pages of 80-row bands, each a flat colour or a gentle plane with one stamp on it, so a fit
    /// sees far more than <c>MaxInstances</c> flat copies over every brightness.
    /// </summary>
    private static IEnumerable<WatermarkPage> BandedPages(int seed, int pages, int bands)
    {
        const int band = 80;
        var random = new Random(seed);
        for (var n = 0; n < pages; n++)
        {
            var height = bands * band;
            var rgb = new byte[PageWidth * height * 3];
            for (var b = 0; b < bands; b++)
            {
                var level = random.Next(0, 256);
                var (r, g, bl) = (level, Math.Clamp(level + random.Next(-30, 31), 0, 255), Math.Clamp(level + random.Next(-30, 31), 0, 255));
                var slope = b % 3 == 0 ? random.Next(-3, 4) / 100.0 : 0;
                for (var y = 0; y < band; y++)
                {
                    for (var x = 0; x < PageWidth; x++)
                    {
                        var i = ((b * band + y) * PageWidth + x) * 3;
                        var tilt = slope * (x - StampX);
                        rgb[i] = (byte)Math.Clamp(r + tilt, 0, 255);
                        rgb[i + 1] = (byte)Math.Clamp(g + tilt, 0, 255);
                        rgb[i + 2] = (byte)Math.Clamp(bl + tilt, 0, 255);
                    }
                }

                Stamp(rgb, b * band + 25);
            }

            yield return new WatermarkPage(n, rgb, PageWidth, height);
        }
    }

    private static string Fingerprint(WatermarkLearner.FitResult fit)
    {
        var t = fit.Template;
        Assert.NotNull(t);
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var a in new[] { t!.AY, t.DY, t.DU, t.DV, t.Noise })
        {
            sha.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()));
        }

        sha.AppendData(t.Support.Select(v => v ? (byte)1 : (byte)0).ToArray());
        sha.AppendData(t.Serialize());
        return $"{fit.Found} {fit.Flat} {t.Width}x{t.Height} {t.Left} {t.Mark} {Convert.ToHexString(sha.GetHashAndReset())[..24]}";
    }

    private static readonly Lazy<(List<WatermarkPage> Train, WatermarkSeed Seed, List<WatermarkPage> Banded)> SharedGolden = new(() =>
    {
        var train = RawPages(1, 42).ToList();
        var seed = WatermarkLearner.Discover(train)[0];
        var banded = BandedPages(71, 9, 80).ToList();
        return (train, seed, banded);
    });

    /// <summary>
    /// Recorded on the fit as it was before its copies were made smaller: flat and plane backgrounds,
    /// boxes running off the top of the page, and more copies than the fit keeps. The templates must
    /// stay exactly these, to the last bit.
    /// </summary>
    [Fact]
    public void The_fit_gives_exactly_the_recorded_templates()
    {
        var (train, seed, banded) = SharedGolden.Value;
        var actual = new string[3];
        Parallel.Invoke(
            () => actual[0] = Fingerprint(WatermarkLearner.Fit(train, seed)),
            () =>
            {
                var nearTop = RawPages(21, 42, nearTop: true).ToList();
                var nearTopSeed = Assert.Single(WatermarkLearner.Discover(nearTop));
                actual[1] = Fingerprint(WatermarkLearner.Fit(nearTop, nearTopSeed));
            },
            () => actual[2] = Fingerprint(WatermarkLearner.Fit(banded, seed)));

        Assert.Equal(
        [
            "42 36 190x58 546 (14, 14, 162, 30) 82A842532C4073F441EA2A52",
            "42 36 190x58 546 (14, 14, 162, 30) A4DF37CFEDAAD1B892F06C1F",
            "720 600 190x58 546 (14, 14, 162, 30) 33A48A80D1A52854B21CB150",
        ], actual);
    }

    [Fact]
    public void Banded_discovery_matches_unbanded_on_stamps_around_and_spanning_band_boundaries()
    {
        const int height = 2600;
        // One stamp per page across every seam (just above, on, spanning, and below 807/1024 and 1607/1824)
        // so dropping even a single boundary stamp lowers seed.Pages.
        int[] stampYs = [780, 805, 806, 807, 808, 1005, 1015, 1020, 1024, 1030, 1607, 1810];
        var pages = new List<WatermarkPage>();
        for (var n = 0; n < stampYs.Length; n++)
        {
            var rgb = new byte[PageWidth * height * 3];
            var fill = n < 8 ? (byte)255 : (byte)0;
            Array.Fill(rgb, fill);

            // 200-row mark starting at band 0's last owned row (y = 806..1005): maximum valid height, must survive.
            if (n < 6)
            {
                for (var y = 806; y < 1006; y++)
                {
                    for (var x = 80; x < 120; x++)
                    {
                        var i = (y * PageWidth + x) * 3;
                        rgb[i] = rgb[i + 1] = rgb[i + 2] = 60;
                    }
                }
            }

            // 201-row mark at y = 806..1006 and a 270-row bar straddling y = 1024: both exceed 200 px and must be rejected.
            for (var y = 806; y < 1007; y++)
            {
                for (var x = 220; x < 260; x++)
                {
                    var i = (y * PageWidth + x) * 3;
                    var v = fill == 255 ? (byte)50 : (byte)205;
                    rgb[i] = rgb[i + 1] = rgb[i + 2] = v;
                }
            }

            for (var y = 890; y < 1160; y++)
            {
                for (var x = 360; x < 410; x++)
                {
                    var i = (y * PageWidth + x) * 3;
                    var v = fill == 255 ? (byte)40 : (byte)215;
                    rgb[i] = rgb[i + 1] = rgb[i + 2] = v;
                }
            }

            Stamp(rgb, stampYs[n]);
            pages.Add(new WatermarkPage(n / 4, rgb, PageWidth, height));
        }

        static string Ordered(IEnumerable<WatermarkSeed> seeds) =>
            string.Join("\n", seeds.Select(s =>
                $"{s.PageWidth} {s.MarkX} {s.MarkWidth}x{s.MarkHeight} {s.Pages} {s.Chapters} {Hash(s.OverWhite)} {(s.OverBlack is null ? "-" : Hash(s.OverBlack))}"));

        var unbanded = pages.Select(p => new WatermarkBandedPage(p.Chapter, p.Width, p.Height, (_, _, onBand) =>
        {
            onBand(p.Rgb.AsSpan(), p.Width, p.Height, 0, p.Height);
            return true;
        }));
        var expectedSeeds = WatermarkLearner.Discover(unbanded, new WatermarkLearner.Scratch());
        Assert.Equal(2, expectedSeeds.Count);
        Assert.Equal((StampX, StampH, 8), (expectedSeeds[0].MarkX, expectedSeeds[0].MarkHeight, expectedSeeds[0].Pages));
        Assert.Equal((80, 200, 6), (expectedSeeds[1].MarkX, expectedSeeds[1].MarkHeight, expectedSeeds[1].Pages));
        var expected = Ordered(expectedSeeds);

        var banded = Ordered(WatermarkLearner.Discover(pages));
        Assert.Equal(expected, banded);

        var encoded = pages.Select(p =>
        {
            var r = Raster.Wrap(p.Width, p.Height, 3, p.Rgb);
            return (p.Chapter, Bytes: r.EncodePng(compression: 1));
        }).ToList();
        var streamed = encoded.Select(e => new WatermarkBandedPage(e.Chapter, PageWidth, height, (bh, ov, onBand) =>
            Raster.DecodeBandsNative(e.Bytes, bh, ov, onBand, out _, out _, minWidth: 300, minHeight: 64)));
        Assert.Equal(expected, Ordered(WatermarkLearner.Discover(streamed, new WatermarkLearner.Scratch())));
    }

    [Fact]
    public void DecodeBandsNative_matches_full_decode_across_formats_and_tall_strips()
    {
        const int w = 400;
        var rng = new Random(99);
        foreach (var (h, expectedBands) in new[] { (1024, 1), (1025, 2), (1824, 2), (1825, 3), (2500, 3) })
        {
            var raster = new Raster(w, h, h == 2500 ? 4 : 3);
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    raster[x, y] = new Rgba((byte)((x + y) & 255), (byte)((x * 3 + y) & 255), (byte)rng.Next(256), 255);
                }
            }

            var encodings = h == 2500
                ? new[] { raster.EncodeWebp(85), raster.EncodeJpeg(88), raster.EncodePng(compression: 1) }
                : [raster.EncodePng(compression: 1)];
            foreach (var bytes in encodings)
            {
                var whole = Raster.Decode(bytes, 3);
                var bandCount = 0;
                var ok = Raster.DecodeBandsNative(bytes, WatermarkLearner.BandHeight, WatermarkLearner.BandOverlap,
                    (rgb, bw, bh, bandTop, bandRows) =>
                    {
                        bandCount++;
                        Assert.Equal((w, h), (bw, bh));
                        var expected = whole.Pixels.AsSpan(bandTop * w * 3, bandRows * w * 3);
                        Assert.True(rgb.SequenceEqual(expected), $"Band mismatch at h={h}, top={bandTop}, rows={bandRows}");
                    }, out var outW, out var outH, minWidth: 300, minHeight: 64);

                Assert.True(ok);
                Assert.Equal((w, h), (outW, outH));
                Assert.Equal(expectedBands, bandCount);
            }
        }

        var tiny = new Raster(100, 100, 3).EncodePng(compression: 1);
        var called = false;
        Assert.False(Raster.DecodeBandsNative(tiny, 1024, 224, (_, _, _, _, _) => called = true, out var tw, out var th, minWidth: 300, minHeight: 64));
        Assert.False(called);
        Assert.Equal((100, 100), (tw, th));
    }

    [Fact]
    public void Fit_over_column_cropped_native_rasters_matches_600_instance_recorded_template_bit_for_bit()
    {
        var (_, seed, banded) = SharedGolden.Value;
        var (colLeft, colRight) = WatermarkLearner.FitColumns(seed);
        var cropW = colRight - colLeft;
        var nativeRefs = new List<NativeRaster>();

        IEnumerable<WatermarkColumnPage> ColumnPages()
        {
            foreach (var p in banded)
            {
                var bytes = (long)cropW * p.Height * 3;
                var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)bytes);
                var nr = NativeRaster.FromHGlobal(ptr, bytes, cropW, p.Height, 3);
                var dst = nr.WritableSpan;
                for (var y = 0; y < p.Height; y++)
                {
                    p.Rgb.AsSpan((y * p.Width + colLeft) * 3, cropW * 3).CopyTo(dst.Slice(y * cropW * 3, cropW * 3));
                }

                nativeRefs.Add(nr);
                yield return new WatermarkColumnPage(p.Width, p.Height, colLeft, cropW, nr);
            }
        }

        var actual = Fingerprint(WatermarkLearner.Fit(ColumnPages(), seed));
        Assert.Equal("720 600 190x58 546 (14, 14, 162, 30) 33A48A80D1A52854B21CB150", actual);
        Assert.Equal(9, nativeRefs.Count);
        Assert.All(nativeRefs, nr => Assert.Throws<ObjectDisposedException>(() => _ = nr.Pointer));

        var narrowPtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(3 * 100);
        var narrow = NativeRaster.FromHGlobal(narrowPtr, 3 * 100, 1, 100, 3);
        Assert.Throws<ArgumentException>(() =>
            WatermarkLearner.Fit([new WatermarkColumnPage(PageWidth, 100, colLeft + 1, 1, narrow)], seed));
        Assert.Throws<ObjectDisposedException>(() => _ = narrow.Pointer);
    }

    [Fact]
    public void Tall_strip_discovery_and_finder_avoid_large_managed_allocations()
    {
        const int w = 1200, h = 6000;
        var strip = new byte[w * h * 3];
        Array.Fill(strip, (byte)255);
        for (var y = 100; y < h - 100; y += 900)
        {
            for (var r = 0; r < StampH; r++)
            {
                for (var c = 0; c < StampW; c++)
                {
                    if (!Shape[r * StampW + c]) continue;
                    var i = ((y + r) * w + 900 + c) * 3;
                    strip[i] = 180; strip[i + 1] = 180; strip[i + 2] = 180;
                }
            }
        }

        var scratch = new WatermarkLearner.Scratch();
        var page = new WatermarkPage(0, strip, w, h);
        _ = WatermarkLearner.Discover([page], scratch);

        var scratchBytes = (scratch.Ink.Length + scratch.Wide.Length) * sizeof(ulong) + scratch.Parent.Length * sizeof(int)
            + (scratch.PrevRuns.Length + scratch.CurrRuns.Length) * System.Runtime.CompilerServices.Unsafe.SizeOf<WatermarkLearner.Run>()
            + scratch.Stats.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<WatermarkLearner.CompStats>();
        Assert.True(scratchBytes < 1024 * 1024, $"Scratch held {scratchBytes} bytes");
        scratch.Release();

        var t = Learned.Value.Fit.Template!;
        var finder = new WatermarkFinder(t);
        var (l, rCol) = finder.ColumnsRead;
        var cw = rCol - l;
        var tallStrip = new byte[cw * 8000 * 3];
        Array.Fill(tallStrip, (byte)255);
        _ = finder.Find(tallStrip, PageWidth, 8000, l, cw);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var hits = finder.Find(tallStrip, PageWidth, 8000, l, cw);
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Empty(hits);
        Assert.True(allocBytes < 512 * 1024, $"Finder allocated {allocBytes} managed bytes on an 8000-row strip");
    }

    [Fact]
    public void Multi_seed_fit_scans_column_pages_once_and_matches_single_seed_fit()
    {
        var train = RawPages(1, 42).ToList();
        var seedA = WatermarkLearner.Discover(train)[0];
        var leftTrain = Pages(31, 42, left: 0).Select(m => m.Page).ToList();
        var seedB = WatermarkLearner.Discover(leftTrain)[0];
        var (lA, rA) = WatermarkLearner.FitColumns(seedA);
        var (lB, rB) = WatermarkLearner.FitColumns(seedB);
        int unionL = Math.Min(lA, lB), unionR = Math.Max(rA, rB), cropW = unionR - unionL;

        var expectedA = Fingerprint(WatermarkLearner.Fit(train, seedA));
        var expectedB = WatermarkLearner.Fit(train, seedB);

        var enumerated = 0;
        IEnumerable<WatermarkColumnPage> ColumnPages()
        {
            foreach (var p in train)
            {
                enumerated++;
                var bytes = (long)cropW * p.Height * 3;
                var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)bytes);
                var nr = NativeRaster.FromHGlobal(ptr, bytes, cropW, p.Height, 3);
                var dst = nr.WritableSpan;
                for (var y = 0; y < p.Height; y++)
                {
                    p.Rgb.AsSpan((y * p.Width + unionL) * 3, cropW * 3).CopyTo(dst.Slice(y * cropW * 3, cropW * 3));
                }

                yield return new WatermarkColumnPage(p.Width, p.Height, unionL, cropW, nr);
            }
        }

        var results = WatermarkLearner.Fit(ColumnPages(), [seedA, seedB]);
        Assert.Equal(train.Count, enumerated);
        Assert.Equal(2, results.Count);
        Assert.Equal(expectedA, Fingerprint(results[0]));
        Assert.Equal(expectedB.Found, results[1].Found);
        Assert.Equal(expectedB.Flat, results[1].Flat);
        Assert.Null(results[1].Template);
    }

    [Fact]
    public void Decoding_columns_native_matches_whole_decode_for_rgb_rgba_and_greyscale()
    {
        var rgb = Pages(61, 1)[0].Page.Rgb;
        var raster3 = new Raster(PageWidth, PageHeight, 3);
        rgb.CopyTo(raster3.Pixels, 0);
        var raster4 = new Raster(PageWidth, PageHeight, 4);
        for (var p = 0; p < PageWidth * PageHeight; p++)
        {
            raster4.Pixels[4 * p] = rgb[3 * p];
            raster4.Pixels[4 * p + 1] = rgb[3 * p + 1];
            raster4.Pixels[4 * p + 2] = rgb[3 * p + 2];
            raster4.Pixels[4 * p + 3] = 255;
        }

        using var greyVips = NetVips.Image.NewFromMemory(rgb, PageWidth, PageHeight, 3, NetVips.Enums.BandFormat.Uchar)
            .Copy(interpretation: NetVips.Enums.Interpretation.Srgb)
            .Colourspace(NetVips.Enums.Interpretation.Bw);
        var greyPng = greyVips.PngsaveBuffer();

        foreach (var bytes in new[] { raster3.EncodeWebp(85), raster4.EncodePng(compression: 1), greyPng })
        {
            using var whole = Raster.DecodeNative(bytes);
            foreach (var (left, right) in new[] { (0, 17), (541, 741), (PageWidth - 180, PageWidth) })
            {
                var (cols, x, width, height) = Raster.DecodeColumnsNative(bytes, left, right);
                using (cols)
                {
                    Assert.NotNull(cols);
                    Assert.Equal((PageWidth, PageHeight), (width, height));
                    Assert.Equal(left, x);
                    Assert.Equal(Columns(whole.Span.ToArray(), x, right), cols!.Span.ToArray());
                }
            }
        }
    }

    [Fact]
    public void BoxBlurRows_and_Gaussian_match_direct_reference()
    {
        const int w = 37, h = 29;
        var rng = new Random(123);
        var src = new float[w * h];
        for (var i = 0; i < src.Length; i++)
        {
            src[i] = (float)(rng.NextDouble() * 255.0);
        }

        foreach (var k in new[] { 5, 7 })
        {
            var r = k / 2;
            var dstFull = new float[w * h];
            var scratch = new float[w * h];
            WatermarkMath.BoxBlur(src, w, h, k, dstFull, scratch);

            var dstSub = new float[w * h];
            WatermarkMath.BoxBlurRows(src, w, h, k, dstSub, scratch, 4, 22);

            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    double expected = 0;
                    for (var dy = -r; dy <= r; dy++)
                    {
                        var sy = WatermarkMath.Mirror(y + dy, h) * w;
                        for (var dx = -r; dx <= r; dx++)
                        {
                            expected += src[sy + WatermarkMath.Mirror(x + dx, w)];
                        }
                    }

                    expected /= k * k;
                    Assert.True(Math.Abs(dstFull[y * w + x] - expected) < 1e-3, $"BoxBlur k={k} at ({x},{y})");
                    if (y is >= 4 and <= 22)
                    {
                        Assert.True(Math.Abs(dstSub[y * w + x] - expected) < 1e-3, $"BoxBlurRows k={k} at ({x},{y})");
                    }
                }
            }
        }

        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
        {
            float[] xs = [0f, -0.001f, -0.5f, -1f, -5f, -20f, -87.3f, -120f];
            var v = System.Runtime.Intrinsics.Vector256.Create(xs);
            var actual = WatermarkMath.FastExpNeg(v);
            for (var i = 0; i < 8; i++)
            {
                var expected = MathF.Exp(xs[i]);
                var got = System.Runtime.Intrinsics.Vector256.GetElement(actual, i);
                var tol = MathF.Max(1e-35f, expected * 2e-6f);
                Assert.True(MathF.Abs(got - expected) <= tol, $"FastExpNeg({xs[i]}): got {got}, expected {expected}");
            }
        }

        // Out-of-range row intervals must be no-ops without writing past dst.
        var emptyDst = new float[w * h];
        var emptyScratch = new float[w * h];
        WatermarkMath.BoxBlurRows(src, w, h, 7, emptyDst, emptyScratch, h + 5, h + 10);
        WatermarkMath.BoxBlurRows(src, w, h, 7, emptyDst, emptyScratch, -10, -1);
        Assert.All(emptyDst, v => Assert.Equal(0f, v));

        // Truncated RGB spans must be rejected before unsafe pointer reads in WatermarkFinder.Find.
        var t = Learned.Value.Fit.Template!;
        var finder = new WatermarkFinder(t);
        var (fl, fr) = finder.ColumnsRead;
        Assert.Throws<ArgumentException>(() => finder.Find(new byte[16], PageWidth, PageHeight, fl, fr - fl));

        // HEIC (ftyp heic) must be rejected by TryNonJxlShape just as DetectFormat rejects it.
        byte[] fakeHeic = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0, (byte)'m', (byte)'i', (byte)'f', (byte)'1', (byte)'h', (byte)'e', (byte)'i', (byte)'c'];
        Assert.False(Raster.IsSupportedRasterFormat(fakeHeic));
        Assert.Null(Raster.TryNonJxlShape(fakeHeic));
    }
}
