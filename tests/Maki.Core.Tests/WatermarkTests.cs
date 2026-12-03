using Maki.Core.Images;
using Maki.Core.Images.Watermarks;

namespace Maki.Core.Tests;

/// <summary>
/// Pages here are flat panels, gradients and noisy texture with a made-up two-colour stamp blended in
/// at opacity 0.45 at a fixed column and a random row, then saved as lossy WebP the way aggregator pages
/// arrive. The learner has to find the stamp with no template, fit its opacity, and the finder and
/// remover have to work on pages it never saw.
/// </summary>
public class WatermarkTests
{
    private const int PageWidth = 800;
    private const int PageHeight = 520;
    private const int StampX = 560;
    private const int StampW = 168;
    private const int StampH = 30;
    private const float Alpha = 0.45f;

    private static readonly bool[] Shape = MakeShape();

    private static readonly int InkWidth = Enumerable.Range(0, StampW).Last(x => Enumerable.Range(0, StampH).Any(y => Shape[y * StampW + x])) + 1;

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

    private enum Ground { White, Black, Flat, Gradient, Noise }

    private static byte[] Background(Random random, Ground ground, int left = StampX)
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

    private static void Stamp(byte[] rgb, int top, int left = StampX)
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

    private sealed record Made(WatermarkPage Page, byte[] Clean, int Top);

    private static List<Made> Pages(int seed, int count, bool stamped = true, bool nearTop = false, int left = StampX)
    {
        var random = new Random(seed);
        var grounds = new[] { Ground.White, Ground.White, Ground.White, Ground.Black, Ground.Flat, Ground.Gradient, Ground.Noise };
        var o = new List<Made>();
        for (var n = 0; n < count; n++)
        {
            var ground = grounds[n % grounds.Length];
            var bg = Background(random, ground, left);
            var clean = Lossy(bg);
            var top = nearTop && n % 2 == 0 ? random.Next(1, 5) : random.Next(20, PageHeight - StampH - 20);
            var marked = (byte[])bg.Clone();
            if (stamped)
            {
                Stamp(marked, top, left);
            }

            o.Add(new Made(new WatermarkPage(n / 10, Lossy(marked), PageWidth, PageHeight), clean, top));
        }

        return o;
    }

    private static readonly Lazy<(List<Made> Train, WatermarkSeed Seed, WatermarkLearner.FitResult Fit)> Learned = new(() =>
    {
        var train = Pages(1, 42);
        var seeds = WatermarkLearner.Discover(train.Select(m => m.Page));
        Assert.NotEmpty(seeds);
        var fit = WatermarkLearner.Fit(train.Select(m => m.Page), seeds[0]);
        return (train, seeds[0], fit);
    });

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

    private static string Hash(float[] a) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan())))[..16];

    [Fact]
    public void Pages_of_other_sizes_in_between_change_nothing_discovery_finds()
    {
        var small = Pages(1, 42).Select(m => m.Page).ToList();
        var large = small.Select(p => Padded(p, 960, 780)).ToList();
        var expected = Describe(WatermarkLearner.Discover(small).Concat(WatermarkLearner.Discover(large)));
        Assert.Contains("\n960 ", expected);

        var speckled = Speckled(5, 1100, 1300);
        var smallFirst = small.Zip(large).SelectMany(p => new[] { p.First, p.Second }).Prepend(speckled);
        var largeFirst = large.Zip(small).SelectMany(p => new[] { p.First, p.Second }).Prepend(speckled);
        Assert.Equal(expected, Describe(WatermarkLearner.Discover(smallFirst)));
        Assert.Equal(expected, Describe(WatermarkLearner.Discover(largeFirst)));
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

    private static byte[] Columns(byte[] rgb, int left, int right)
    {
        var o = new byte[(right - left) * PageHeight * 3];
        for (var y = 0; y < PageHeight; y++)
        {
            Array.Copy(rgb, (y * PageWidth + left) * 3, o, y * (right - left) * 3, (right - left) * 3);
        }

        return o;
    }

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
        foreach (var bytes in new[] { raster.EncodeWebp(85), raster.EncodeJpeg(88), raster.EncodePng() })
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
        var rgb = Pages(13, 1)[0].Page.Rgb;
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

    /// <summary>
    /// Recorded on the fit as it was before its copies were made smaller: flat and plane backgrounds,
    /// boxes running off the top of the page, and more copies than the fit keeps. The templates must
    /// stay exactly these, to the last bit.
    /// </summary>
    [Fact]
    public void The_fit_gives_exactly_the_recorded_templates()
    {
        var train = RawPages(1, 42).ToList();
        var seed = WatermarkLearner.Discover(train)[0];
        var nearTop = RawPages(21, 42, nearTop: true).ToList();
        var nearTopSeed = Assert.Single(WatermarkLearner.Discover(nearTop));

        var actual = new[]
        {
            Fingerprint(WatermarkLearner.Fit(train, seed)),
            Fingerprint(WatermarkLearner.Fit(nearTop, nearTopSeed)),
            Fingerprint(WatermarkLearner.Fit(BandedPages(71, 9, 80), seed)),
        };

        Assert.Equal(
        [
            "42 36 190x58 546 (14, 14, 162, 30) 82A842532C4073F441EA2A52",
            "42 36 190x58 546 (14, 14, 162, 30) A4DF37CFEDAAD1B892F06C1F",
            "720 600 190x58 546 (14, 14, 162, 30) 33A48A80D1A52854B21CB150",
        ], actual);
    }
}
