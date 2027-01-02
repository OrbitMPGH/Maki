using System.Buffers;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;

namespace Maki.Core.Tests;

public class WatermarkMapTests
{
    private const int W = 80, H = 40;

    private static float[] Map(params (int X, int Y, int Width, int Height, float Value)[] blocks)
    {
        var map = new float[W * H];
        foreach (var b in blocks)
        {
            for (var y = b.Y; y < b.Y + b.Height; y++)
            {
                map.AsSpan(y * W + b.X, b.Width).Fill(b.Value);
            }
        }

        return map;
    }

    private static List<WatermarkFind> Finds(float[] map, int pageWidth = 640, int pageHeight = 320) =>
        WatermarkMap.Finds(map, map, W, H, 0.4f, 8, pageWidth, pageHeight);

    [Fact]
    public void Letters_of_one_line_make_one_box_in_page_pixels()
    {
        var find = Assert.Single(Finds(Map((10, 10, 6, 4, 0.9f), (24, 10, 6, 4, 0.9f))));
        Assert.Equal((80, 80, 160, 32), (find.Box.X, find.Box.Y, find.Box.Width, find.Box.Height));

        Assert.Equal(2, Finds(Map((10, 10, 6, 4, 0.9f), (26, 10, 6, 4, 0.9f))).Count);
    }

    [Fact]
    public void Specks_and_finds_in_the_padding_are_left_out()
    {
        Assert.Empty(Finds(Map((10, 10, 6, 3, 0.9f))));
        Assert.Empty(Finds(Map((60, 10, 12, 4, 0.9f)), pageWidth: 480));
        Assert.Empty(Finds(Map((10, 30, 12, 4, 0.9f)), pageHeight: 240));
        Assert.Equal(480, Assert.Single(Finds(Map((52, 10, 12, 4, 0.9f)), pageWidth: 480)).Box.Right);
    }

    [Fact]
    public void A_marks_unsure_rim_does_not_lower_its_score()
    {
        var find = Assert.Single(Finds(Map((10, 10, 20, 8, 0.5f), (12, 11, 16, 6, 0.9f))));
        Assert.Equal(0.9f, find.Box.Score, 3);
        Assert.Equal(20 * 8, find.Box.Width);
    }

    [Fact]
    public void The_weak_rest_of_a_mark_joins_its_whole_box_but_not_its_score()
    {
        var find = Assert.Single(Finds(Map((10, 10, 40, 6, 0.2f), (20, 10, 20, 6, 0.9f))));
        Assert.Equal((160, 160), (find.Box.X, find.Box.Width));
        Assert.Equal((80, 320), (find.Whole.X, find.Whole.Width));
        Assert.Equal(0.9f, find.Whole.Score, 3);
    }

    [Fact]
    public void A_weak_haze_far_larger_than_the_mark_is_not_part_of_it()
    {
        var find = Assert.Single(Finds(Map((0, 0, 80, 40, 0.2f), (20, 10, 20, 6, 0.9f))));
        Assert.Equal(find.Box, find.Whole);
    }

    [Fact]
    public void The_look_averages_the_ink_by_area()
    {
        // The left half of the box is ink, at a size that does not divide evenly.
        var ink = Map((5, 3, 25, 11, 1f));
        var look = WatermarkMap.Look(ink, W, 5, 3, 50, 11);
        for (var y = 0; y < WatermarkMap.LookHeight; y++)
        {
            Assert.All(look[(y * 32)..(y * 32 + 16)], v => Assert.InRange(v, 254, 255));
            Assert.All(look[(y * 32 + 16)..(y * 32 + 32)], v => Assert.Equal(0, v));
        }
    }
}

public class WatermarkFilterTests
{
    private static readonly byte[] Name = Look(i => i / 3 % 2 == 0);
    private static readonly byte[] Other = Look(i => i / 32 % 2 == 0);

    private static byte[] Look(Func<int, bool> ink) =>
        [.. Enumerable.Range(0, WatermarkMap.LookWidth * WatermarkMap.LookHeight).Select(i => (byte)(ink(i) ? 220 : 10))];

    private static WatermarkSeen Seen(int page, float score, byte[] look, int x = 100, int width = 200, int height = 40, int pageWidth = 800) =>
        new(page, pageWidth, 1200, new WatermarkFind(new WatermarkBox(x, 300, width, height, score), default, look));

    [Fact]
    public void A_find_in_the_same_place_on_three_other_pages_is_in_place()
    {
        WatermarkHit At(int page, int x, int y, int pageWidth = 1000) => new(page, new WatermarkBox(x, y, 100, 30), PageWidth: pageWidth, PageHeight: 1500);

        Assert.True(WatermarkFilter.IsInPlace(At(0, 800, 1400), [At(0, 800, 1400), At(1, 805, 1395), At(2, 800, 1400), At(7, 795, 1410)]));
        Assert.False(WatermarkFilter.IsInPlace(At(0, 800, 1400), [At(0, 800, 1400), At(1, 800, 1400), At(1, 801, 1401), At(2, 800, 1400)]));
        Assert.False(WatermarkFilter.IsInPlace(At(0, 800, 1400), [At(1, 800, 1400), At(2, 800, 1400), At(3, 800, 700), At(4, 800, 1400, 1200)]));
    }

    [Fact]
    public void The_middle_copy_decides_whether_what_repeats_is_the_comics_own()
    {
        WatermarkHit At(int page, int mark, int x = 800) => new(page, new WatermarkBox(x, 1400, 100, 30), mark, PageWidth: 1000, PageHeight: 1500);
        WatermarkVotes Votes(int mark, params float[] sure)
        {
            var votes = new WatermarkVotes();
            for (var i = 0; i < sure.Length; i++)
            {
                votes.Add(At(i, mark), sure[i]);
            }

            return votes;
        }

        Assert.Equal([2], Votes(2, 0.05f, 0.7f, 0.1f).Art());
        Assert.Empty(Votes(2, 0.05f, 0.7f, 0.4f).Art());

        List<WatermarkHit> named = [At(0, -1), At(1, -1), At(2, -1), At(3, -1, x: 100)];
        Assert.True(Votes(-1, 0.05f, 0.7f, 0.1f).IsArt(named[0], named));
        Assert.False(Votes(-1, 0.05f, 0.7f, 0.4f).IsArt(named[0], named));
        Assert.False(Votes(-1, 0.05f, 0.7f, 0.1f).IsArt(named[0], [.. named, At(4, 0)]));
        Assert.False(Votes(-1, 0.05f, 0.7f, 0.1f).IsArt(named[3], named));
    }

    [Fact]
    public void A_find_nothing_backs_up_has_to_be_sure_by_itself()
    {
        var kept = WatermarkFilter.Keep([Seen(0, 0.95f, Name), Seen(1, 0.7f, Other, x: 500)]);
        Assert.Equal(0, Assert.Single(kept).Page);
    }

    [Fact]
    public void Unsure_finds_with_one_look_back_each_other_up_wherever_they_sit()
    {
        var kept = WatermarkFilter.Keep([.. Enumerable.Range(0, 5).Select(i => Seen(i, 0.6f, Name, x: 100 * i + 10)), Seen(5, 0.6f, Other, x: 700)]);
        Assert.Equal([0, 1, 2, 3, 4], kept.Select(k => k.Page));
    }

    [Fact]
    public void A_mark_in_a_fixed_place_is_kept_when_the_art_hides_its_look()
    {
        var kept = WatermarkFilter.Keep([.. Enumerable.Range(0, 5).Select(i => Seen(i, 0.7f, i == 2 ? Other : Name))]);
        Assert.Equal(5, kept.Count);
    }

    [Fact]
    public void One_page_has_one_voice_and_none_for_itself()
    {
        Assert.Empty(WatermarkFilter.Keep([.. Enumerable.Range(0, 6).Select(i => Seen(0, 0.6f, Name, x: 100 * i))]));
        Assert.Empty(WatermarkFilter.Keep([Seen(0, 0.5f, Name), .. Enumerable.Range(0, 6).Select(i => Seen(1, 0.6f, Name, x: 100 * i))]));
    }

    [Fact]
    public void The_same_look_at_another_size_is_another_thing()
    {
        Assert.Empty(WatermarkFilter.Keep([.. Enumerable.Range(0, 4).Select(i => Seen(i, 0.6f, Name, x: 20 * i, width: 60 * (i + 1)))]));
    }
}

public class WatermarkCopiesTests
{
    private const int W = 768, H = 900, MarkWidth = 150, MarkHeight = 40;

    /// <summary>A page of random blocks, with the mark half see-through at the places given.</summary>
    private static byte[] Page(int seed, params (int X, int Y)[] marks)
    {
        var random = new Random(seed);
        var page = new byte[W * H];
        page.AsSpan().Fill(230);
        for (var i = 0; i < 160; i++)
        {
            var (x, y, w, h, v) = (random.Next(W), random.Next(H), random.Next(8, 90), random.Next(8, 90), (byte)random.Next(20, 256));
            for (var row = y; row < Math.Min(H, y + h); row++)
            {
                page.AsSpan(row * W + x, Math.Min(w, W - x)).Fill(v);
            }
        }

        // The same lettering everywhere: two rows of blocks of uneven width.
        var letters = new Random(1);
        for (var line = 0; line < 2; line++)
        {
            for (var x = 4; x < MarkWidth - 14; x += letters.Next(10, 18))
            {
                var (w, h, drop) = (letters.Next(4, 9), letters.Next(9, 16), letters.Next(4));
                foreach (var (left, top) in marks)
                {
                    for (var row = top + line * 20 + drop; row < Math.Min(H, top + line * 20 + drop + h); row++)
                    {
                        for (var column = left + x; row >= 0 && column < left + x + w; column++)
                        {
                            page[row * W + column] = (byte)(page[row * W + column] / 2);
                        }
                    }
                }
            }
        }

        return page;
    }

    private static WatermarkSeen Seen(int index, byte[] page, int x, int y, float score = 0.9f)
    {
        var box = new WatermarkBox(x, y, MarkWidth, MarkHeight, score);
        var (left, top) = (Math.Max(0, x - 80) & ~3, Math.Max(0, y - 40) & ~3);
        var (width, height) = (Math.Min(W, x + MarkWidth + 80) - left, Math.Min(H, y + MarkHeight + 40) - top);
        var grey = new byte[width * height];
        for (var row = 0; row < height; row++)
        {
            page.AsSpan((top + row) * W + left, width).CopyTo(grey.AsSpan(row * width));
        }

        return new WatermarkSeen(index, W, H, new WatermarkFind(box, box, [], new WatermarkPatch(left, top, width, height, grey)));
    }

    private static List<WatermarkHit> Search(List<byte[]> pages, List<WatermarkSeen> seen)
    {
        var copies = WatermarkCopies.Learn(seen, seen);
        Assert.True(copies.Any);
        var room = new CountedPool();
        for (var i = 0; i < pages.Count; i++)
        {
            copies.Look(i, pages[i], W, H, W, H, room);
        }

        copies.Release();
        copies.Release();
        Assert.True(room.Lent > 0);
        Assert.Equal(room.Lent, room.Back);
        return copies.Found();
    }

    /// <summary>Counts what is borrowed and what comes back.</summary>
    [Fact]
    public void Large_marks_are_learned_from_fewer_copies_and_the_largest_not_at_all()
    {
        static IEnumerable<WatermarkHit> Marks(int mark, int width, int height) => Enumerable.Range(0, 20)
            .Select(page => new WatermarkHit(page, new WatermarkBox(10, 10, width, height, 0.8f), mark, 10, 10, 3000, 4000, page * 12));

        var small = WatermarkCopies.Repeats([.. Marks(0, 300, 60)]);
        Assert.Equal(12, Assert.Single(small).Copies.Count);

        var repeats = WatermarkCopies.Repeats([.. Marks(0, 300, 60), .. Marks(1, 1800, 900), .. Marks(2, 2900, 3500)]);

        // The third would take over 500 MB with three copies.
        Assert.Equal([0, 1], repeats.Select(r => r.Mark));
        Assert.Equal(small[0].Copies, repeats[0].Copies);
        Assert.InRange(repeats[1].Copies.Count, WatermarkCopies.MinPages, 11);
        Assert.InRange(repeats.Sum(r => r.Copies.Count * WatermarkCutouts.CopyBytes(r.Width, r.Height)), 1, WatermarkCopies.MostCopyBytes);
    }

    private sealed class CountedPool : ArrayPool<float>
    {
        public int Lent { get; private set; }
        public int Back { get; private set; }

        public override float[] Rent(int minimumLength)
        {
            Lent++;
            return new float[minimumLength];
        }

        public override void Return(float[] array, bool clearArray = false) => Back++;
    }

    [Fact]
    public void Copies_the_detector_missed_are_found_from_the_ones_it_saw()
    {
        (int X, int Y)[] at = [(60, 100), (400, 300), (210, 640), (500, 80), (333, 501), (120, H - 24)];
        List<byte[]> pages = [.. at.Select((p, i) => Page(i + 10, p)), Page(99)];
        var found = Search(pages, [.. at.Take(4).Select((p, i) => Seen(i, pages[i], p.X, p.Y))]);

        // Page 4 was never seen, page 5 shows the upper half at its bottom edge, page 6 has none.
        Assert.Equal([0, 1, 2, 3, 4, 5], found.Select(f => f.Page).Order());
        foreach (var (page, box) in found.Select(f => (f.Page, f.Box)))
        {
            Assert.InRange(box.X, at[page].X - 4, at[page].X + 8);
            Assert.InRange(box.Y, at[page].Y - 4, at[page].Y + 8);
            Assert.InRange(box.Right, at[page].X + MarkWidth - 30, at[page].X + MarkWidth + 4);
            Assert.InRange(box.Bottom, Math.Min(H, at[page].Y + 30), Math.Min(H, at[page].Y + MarkHeight + 4));
        }
    }

    /// <summary>Lines of a credits page fit each other in the same typeface; a mark never lies over its own copy.</summary>
    [Fact]
    public void Lettering_whose_copies_lie_over_each_other_is_not_a_mark()
    {
        (int X, int Y)[] at = [(60, 100), (400, 300), (210, 640), (500, 80)];
        List<byte[]> pages = [.. at.Select((p, i) => Page(i + 10, p, (p.X + 90 + 15 * i, p.Y + 10 * i)))];
        Assert.Empty(Search(pages, [.. at.Select((p, i) => Seen(i, pages[i], p.X, p.Y))]));
    }

    [Fact]
    public void The_box_covers_a_whole_mark_when_each_find_saw_only_part_of_it()
    {
        (int X, int Y)[] at = [(60, 100), (400, 300), (210, 640), (500, 80), (333, 501)];
        List<byte[]> pages = [.. at.Select((p, i) => Page(i + 10, p))];
        var found = Search(pages, [.. at.Select((p, i) => Half(Seen(i, pages[i], p.X, p.Y)))]);
        Assert.Equal(5, found.Count);
        Assert.All(found, f => Assert.True(f.Box.Width > MarkWidth - 30));

        static WatermarkSeen Half(WatermarkSeen seen)
        {
            var box = seen.Find.Box with { Width = MarkWidth / 2 };
            return seen with { Find = seen.Find with { Box = box, Whole = box } };
        }
    }

    [Fact]
    public void The_box_covers_what_most_finds_cover_though_the_stamp_lacks_it()
    {
        (int X, int Y)[] at = [(60, 100), (400, 300), (210, 640), (500, 80), (333, 501)];
        List<byte[]> pages = [.. at.Select((p, i) => Page(i + 10, p))];
        var found = Search(pages, [.. at.Take(4).Select((p, i) => Longer(Seen(i, pages[i], p.X, p.Y), i == 0 ? 0 : 50))]);
        Assert.Equal([0, 1, 2, 3, 4], found.Select(f => f.Page).Order());
        Assert.All(found, f => Assert.InRange(f.Box.Right, at[f.Page].X + MarkWidth + 46, at[f.Page].X + MarkWidth + 54));

        static WatermarkSeen Longer(WatermarkSeen seen, int by)
        {
            var box = seen.Find.Box with { Width = MarkWidth + by };
            return seen with { Find = seen.Find with { Box = box, Whole = box } };
        }
    }

    [Fact]
    public void Finds_that_show_different_things_teach_nothing()
    {
        List<WatermarkSeen> seen = [.. Enumerable.Range(0, 5).Select(i => Seen(i, Page(i + 10), 100 + 40 * i, 200))];
        Assert.False(WatermarkCopies.Learn(seen, seen).Any);

        // Three finds on one page are not three copies either.
        var page = Page(3, (60, 100), (400, 300), (210, 640));
        seen = [Seen(0, page, 60, 100), Seen(0, page, 400, 300), Seen(0, page, 210, 640)];
        Assert.False(WatermarkCopies.Learn(seen, seen).Any);
    }

    /// <summary>The search takes many places at a time and in three ways, one for wide ranges and one for whole pages; each must score as if it were alone.</summary>
    [Theory]
    [InlineData(40, 57, 30, 40)]
    [InlineData(20, 130, 30, 40)]
    [InlineData(-30, -12, -20, 5)]
    [InlineData(-30, 190, -20, 120)]
    [InlineData(-30, 190, -20, 119, true)]
    [InlineData(0, 163, 0, 99, true)]
    public void Every_place_in_a_search_scores_as_it_would_alone(int x0, int x1, int y0, int y1, bool prepared = false)
    {
        const int width = 37, height = 21, pageWidth = 200, pageHeight = 120;
        var random = new Random(5);
        var grey = new byte[pageWidth * pageHeight];
        random.NextBytes(grey);
        using var page = WatermarkEdges.Of(grey, 0, 0, pageWidth, pageHeight);
        var (x, y) = (new float[width * height], new float[width * height]);
        for (var i = 0; i < x.Length; i++)
        {
            var on = i / 5 % 3 != 0;
            (x[i], y[i]) = on ? (random.NextSingle() - 0.5f, random.NextSingle() - 0.5f) : (0, 0);
        }

        double Alone(int left, int top)
        {
            var (product, strength, inside, all) = (0d, 0d, 0d, 0d);
            for (var i = 0; i < x.Length; i++)
            {
                var weight = x[i] * x[i] + y[i] * y[i];
                all += weight;
                var (column, row) = (left + i % width, top + i / width);
                if (weight > 0 && column >= 0 && row >= 0 && column < pageWidth && row < pageHeight)
                {
                    var at = row * pageWidth + column;
                    product += x[i] * page.X[at] + y[i] * page.Y[at];
                    strength += page.Energy[at];
                    inside += weight;
                }
            }

            var share = inside / all;
            return share <= 0.2 ? 0 : product / Math.Sqrt(strength * inside) * Math.Min(1, Math.Sqrt(share / 0.6));
        }

        const float floor = 0.01f;
        using var stamp = new WatermarkStamp(width, height, x, y);
        if (prepared)
        {
            page.Prepare(ArrayPool<float>.Shared);
            Assert.True(page.Waves!.Pays(stamp, x.Count(v => v != 0), x0, x1 - x0 + 1, y1 - y0 + 1));
        }

        var found = stamp.Best(page, x0, x1, y0, y1, (x1 - x0 + 1) * (y1 - y0 + 1), floor, 0, 0).ToDictionary(m => (m.X, m.Y), m => m.Score);
        Assert.NotEmpty(found);
        for (var top = y0; top <= y1; top++)
        {
            for (var left = x0; left <= x1; left++)
            {
                var score = Alone(left, top);
                if (Math.Abs(score - floor) > 1e-4)
                {
                    Assert.Equal(score > floor ? score : 0, found.GetValueOrDefault((left, top)), 1e-4);
                }
            }
        }
    }

    /// <summary>A search works out the edges of a page in bands and round single places; they must not differ from those of the whole page.</summary>
    [Fact]
    public void Edges_worked_out_in_parts_are_those_of_the_whole_page()
    {
        const int width = 90, height = 210;
        var grey = new byte[width * height];
        new Random(7).NextBytes(grey);
        using var all = WatermarkEdges.Of(grey, 0, 0, width, height);
        using var half = all.Half();
        using var banded = WatermarkEdges.HalfOf(grey, 0, width, height, ArrayPool<float>.Shared);
        Assert.Equal((half.Width, half.Height), (banded.Width, banded.Height));
        Assert.Equal(half.X, banded.X[..half.X.Length]);
        Assert.Equal(half.Y, banded.Y[..half.Y.Length]);

        foreach (var (x0, y0, x1, y1) in new[] { (20, 50, 60, 90), (-10, -10, 5, 8), (80, 200, 120, 260), (40, 100, 43, 103) })
        {
            using var near = WatermarkEdges.Near(grey, 0, width, height, x0, y0, x1, y1, ArrayPool<float>.Shared);
            for (var y = Math.Max(0, y0); y < Math.Min(height, y1); y++)
            {
                for (var x = Math.Max(0, x0); x < Math.Min(width, x1); x++)
                {
                    var (at, part) = (y * width + x, (y - near.Top) * near.Width + x - near.Left);
                    Assert.Equal((all.X[at], all.Y[at], all.Energy[at]), (near.X[part], near.Y[part], near.Energy[part]));
                }
            }
        }
    }

    [Fact]
    public void A_copy_replaces_the_looser_find_on_it_and_leaves_the_rest()
    {
        var copy = new WatermarkBox(100, 100, 100, 40);
        WatermarkSeen Kept(int page, WatermarkBox box, WatermarkBox whole, float score = 0.9f) =>
            new(page, W, H, new WatermarkFind(box with { Score = score }, whole, []));
        var loose = new WatermarkBox(0, 0, 300, 200);
        var other = new WatermarkBox(500, 100, 100, 40);
        var merged = WatermarkCopies.Merge(
            [Kept(0, copy, copy), Kept(0, loose, loose), Kept(0, other, other), Kept(1, copy, copy), Kept(1, other, other, 0.4f)], [new(0, copy)]);
        Assert.Equal([(0, copy), (0, other), (1, copy)], merged.Select(m => (m.Page, m.Box)));

        Assert.Single(WatermarkCopies.Merge([Kept(1, other, other, 0.4f)], []));
    }
}

public class WatermarkInkTests
{
    private const int W = 400, H = 300;

    /// <summary>Lettering of uneven blocks at one opacity, light with a dark row under it.</summary>
    private static WatermarkInk Ink(int width = 120, int height = 30, float opacity = 0.4f)
    {
        var (colour, cover) = (new byte[3 * width * height], new byte[width * height]);
        var letters = new Random(1);
        for (var x = 0; x < width - 8; x += letters.Next(9, 15))
        {
            var (w, h, drop) = (letters.Next(4, 8), letters.Next(12, 24), letters.Next(5));
            for (var i = 0; i < w * h; i++)
            {
                var at = (drop + i / w) * width + x + i % w;
                cover[at] = (byte)(255 * opacity);
                var level = (byte)((i / w < h - 4 ? 250 : 20) * opacity);
                (colour[3 * at], colour[3 * at + 1], colour[3 * at + 2]) = (level, (byte)(level / 2), level);
            }
        }

        return new WatermarkInk(width, height, colour, cover);
    }

    /// <summary>Art without a mark: a shade that changes over the page, with blocks on it.</summary>
    private static Raster Art(int seed, int shade)
    {
        var random = new Random(seed);
        var page = new Raster(W, H, new Rgba((byte)shade, (byte)shade, (byte)shade), 3);
        for (var i = 0; i < 25; i++)
        {
            var (x, y, w, h, v) = (random.Next(W - 60), random.Next(H - 60), random.Next(10, 60), random.Next(10, 60), (byte)Math.Clamp(shade + random.Next(-60, 61), 0, 255));
            for (var at = 0; at < w * h; at++)
            {
                page[x + at % w, y + at / w] = new Rgba(v, v, (byte)(v / 2));
            }
        }

        return page;
    }

    private static Raster Stamp(Raster art, WatermarkInk ink, int left, int top)
    {
        var page = art.Clone();
        for (var i = 0; i < ink.Opacity.Length; i++)
        {
            var (x, y) = (left + i % ink.Width, top + i / ink.Width);
            if (x >= 0 && y >= 0 && x < W && y < H)
            {
                var (p, through) = (page[x, y], 1 - ink.Opacity[i] / 255f);
                page[x, y] = new Rgba(Level(p.R, 0), Level(p.G, 1), Level(p.B, 2));

                byte Level(byte own, int band) => (byte)(own * through + ink.Colour[3 * i + band] + 0.5f);
            }
        }

        return page;
    }

    [Theory]
    [InlineData(0.15f)]
    [InlineData(0.4f)]
    [InlineData(1f)]
    public void The_exact_place_of_a_mark_is_where_it_leaves_no_edges(float opacity)
    {
        var ink = Ink(opacity: opacity);
        var page = Stamp(Art(3, 140), ink, 203, 118);
        var at = ink.Place(page.Pixels, W, H, 199, 121, 6);
        Assert.Equal((203, 118), (at.X, at.Y));
        Assert.True(at.Clear > 1.4 * WatermarkCutouts.Fits, $"{at.Clear}");

        // Where the page's edge cuts it, too.
        page = Stamp(Art(4, 140), ink, -30, H - 20);
        at = ink.Place(page.Pixels, W, H, -27, H - 23, 6);
        Assert.Equal((-30, H - 20), (at.X, at.Y));
    }

    [Theory]
    [InlineData(118)]
    [InlineData(251)]
    public void A_mark_is_found_anywhere_in_an_area_taller_than_one_band_of_the_search(int y)
    {
        var ink = Ink();
        var at = ink.Find(Stamp(Art(3, 140), ink, 203, y).Pixels, W, H, 150, -20, 260, H - 20, 6);
        Assert.Equal((203, y), (at.X, at.Y));
    }

    [Fact]
    public void A_mark_that_is_not_there_has_no_clear_place()
    {
        for (var seed = 0; seed < 10; seed++)
        {
            Assert.InRange(Ink().Place(Art(seed, 140).Pixels, W, H, 140, 100, 6).Clear, 0, WatermarkCutouts.Fits);
        }
    }

    [Theory]
    [InlineData(0.4f)]
    [InlineData(1f)]
    public void Marks_come_back_from_the_database_as_they_were(float opacity)
    {
        var solid = new WatermarkInk(20, 20, [.. Enumerable.Range(0, 1200).Select(i => (byte)i)], [.. Enumerable.Repeat((byte)255, 400)]);
        WatermarkInk[] inks = [Ink(opacity: opacity), solid];
        var back = WatermarkInk.Unpack(WatermarkInk.Pack(inks));
        Assert.Equal(2, back.Count);
        foreach (var (was, now) in inks.Zip(back))
        {
            Assert.Equal((was.Width, was.Height), (now.Width, now.Height));
            Assert.Equal(was.Colour, now.Colour);
            Assert.Equal(was.Opacity, now.Opacity);
        }

        Assert.Throws<InvalidDataException>(() => WatermarkInk.Unpack(WatermarkInk.Pack(inks)[..^5]));
    }

    [Fact]
    public void A_mark_is_worked_out_from_copies_that_lie_a_little_off()
    {
        var ink = Ink();
        (int X, int Y, int Shade)[] at = [(50, 60, 250), (200, 180, 30), (90, 200, 90), (260, 40, 180), (30, 120, 140)];
        var art = at.Select((p, i) => Art(i + 20, p.Shade)).ToList();
        var pages = at.Select((p, i) => Stamp(art[i], ink, p.X, p.Y)).ToList();
        var random = new Random(5);
        var copies = at.Select((p, i) => new WatermarkCopy(i, p.X + random.Next(-4, 5), p.Y + random.Next(-4, 5))).ToList();
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, ink.Width, ink.Height, copies));
        var clean = new List<byte[]>();
        for (var i = 0; i < pages.Count; i++)
        {
            using var page = Raster.DecodeNative(pages[i].EncodePng(1));
            cutouts.Add(i, page);
        }

        Assert.True(cutouts.Align(3));

        // All of them may lie off by the same bit: the cut-out is larger than the mark.
        var places = cutouts.Copies().Select((c, i) => (X: copies[i].X + c.X - WatermarkCutouts.Reach, Y: copies[i].Y + c.Y - WatermarkCutouts.Reach)).ToList();
        var (offX, offY) = (places[0].X - at[0].X, places[0].Y - at[0].Y);
        Assert.Equal(at.Select(p => (p.X + offX, p.Y + offY)), places);

        // The restorer's part: the same cut-outs of the art without the mark.
        foreach (var (copy, i) in cutouts.Copies().Select((c, i) => (c, i)))
        {
            var (aroundX, aroundY) = ((cutouts.Width - ink.Width) / 2, (cutouts.Height - ink.Height) / 2);
            var (left, top) = (places[i].X - aroundX - copy.X, places[i].Y - aroundY - copy.Y);
            var cut = new byte[copy.Rgb.Length];
            for (var p = 0; p < copy.Width * copy.Height; p++)
            {
                var pixel = art[i][Math.Clamp(left + p % copy.Width, 0, W - 1), Math.Clamp(top + p / copy.Width, 0, H - 1)];
                (cut[3 * p], cut[3 * p + 1], cut[3 * p + 2]) = (pixel.R, pixel.G, pixel.B);
            }

            clean.Add(cut);
        }

        var none = new WatermarkInk(cutouts.Width, cutouts.Height, new byte[3 * cutouts.Width * cutouts.Height], new byte[cutouts.Width * cutouts.Height]);
        var (colour, opacity) = cutouts.Fit(none, clean, none, clean);
        var known = cutouts.Settle(cutouts.Only(colour, opacity));
        Assert.NotNull(known);
        Assert.InRange(known.Value.Ink.Width, ink.Width - 12, ink.Width);
        var trimmed = ink.Trim()!.Value.Ink;
        Assert.Equal((trimmed.Width, trimmed.Height), (known.Value.Ink.Width, known.Value.Ink.Height));
        Assert.InRange(trimmed.Opacity.Zip(known.Value.Ink.Opacity, (a, b) => Math.Abs(a - b)).Average(), 0, 4);
        Assert.InRange(trimmed.Colour.Zip(known.Value.Ink.Colour, (a, b) => Math.Abs(a - b)).Average(), 0, 4);
    }

    /// <summary>A black badge on black art changes nothing, and neither does a gutter that every copy has.</summary>
    [Theory]
    [InlineData(255, true)]
    [InlineData(60, false)]
    public void What_changed_no_copy_is_the_mark_only_in_its_box_and_when_it_is_sure(byte opacity, bool kept)
    {
        var ink = Ink();
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, ink.Width, ink.Height, [.. Enumerable.Range(0, 3).Select(i => new WatermarkCopy(i, 100, 100))]));
        for (var i = 0; i < 3; i++)
        {
            using var page = Raster.DecodeNative(Stamp(Art(20, 60), ink, 100, 100).EncodePng(1));
            cutouts.Add(i, page);
        }

        Assert.True(cutouts.Align(3));
        var size = cutouts.Width * cutouts.Height;
        var whole = new WatermarkInk(cutouts.Width, cutouts.Height, new byte[3 * size], [.. Enumerable.Repeat(opacity, size)]);
        List<byte[]> same = [.. cutouts.Copies().Select(c => c.Rgb)];
        var fit = cutouts.Fit(whole, same, whole, same).Opacity;
        Assert.Equal(kept, fit[cutouts.Height / 2 * cutouts.Width + cutouts.Width / 2] > 200);
        Assert.Equal(0, fit[cutouts.Height / 2 * cutouts.Width + 5]);
    }

    /// <summary>Copies on art of one colour fit a mark with a wash of it as well, so such a wash must not come in with the rounds.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void What_the_first_estimate_lacked_is_added_only_where_the_blind_restorer_took_something_off(bool took, bool added)
    {
        var ink = Ink();
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, ink.Width, ink.Height, [.. Enumerable.Range(0, 3).Select(i => new WatermarkCopy(i, 100, 100))]));
        for (var i = 0; i < 3; i++)
        {
            using var page = Raster.DecodeNative(Stamp(Art(20, 60), ink, 100, 100).EncodePng(1));
            cutouts.Add(i, page);
        }

        Assert.True(cutouts.Align(3));
        var size = cutouts.Width * cutouts.Height;
        var none = new WatermarkInk(cutouts.Width, cutouts.Height, new byte[3 * size], new byte[size]);
        var wash = new WatermarkInk(cutouts.Width, cutouts.Height, new byte[3 * size], [.. Enumerable.Repeat((byte)40, size)]);
        List<byte[]> same = [.. cutouts.Copies().Select(c => c.Rgb)];
        List<byte[]> darker = [.. same.Select(c => c.Select(v => (byte)Math.Max(0, v - 20)).ToArray())];

        var (colour, opacity) = cutouts.Fit(wash, darker, none, took ? darker : same);
        var at = cutouts.Height / 2 * cutouts.Width + cutouts.Width / 2;
        Assert.Equal(added, opacity[at] > 0 || colour[3 * at] > 0);
    }

    /// <summary>The detector can find a part of a large mark on every page, and then the mark goes on past the cut-outs.</summary>
    [Fact]
    public void Cut_outs_grow_once_where_the_mark_runs_into_their_side()
    {
        var ink = Ink();
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, ink.Width, ink.Height, [.. Enumerable.Range(0, 3).Select(i => new WatermarkCopy(i, 150, 100))]));
        for (var i = 0; i < 3; i++)
        {
            using var page = Raster.DecodeNative(Stamp(Art(i + 20, 60 + 60 * i), ink, 150, 100).EncodePng(1));
            cutouts.Add(i, page);
        }

        Assert.True(cutouts.Align(3));
        var (width, height, found) = (cutouts.Width, cutouts.Height, cutouts.Found(0, 0));
        var before = cutouts.Copies().First();

        // A line does not make them grow, such as the edge of a panel.
        Assert.False(cutouts.Grow(Whole(rows: 3)));
        Assert.True(cutouts.Grow(Whole(rows: 20)));
        Assert.Equal((width + found.X, height), (cutouts.Width, cutouts.Height));
        Assert.Equal((2 * found.X, found.Y), (cutouts.Found(0, 0).X, cutouts.Found(0, 0).Y));

        // What was cut out before is still there, with more to the left of it.
        var after = cutouts.Copies().First();
        for (var y = 0; y < before.Height; y++)
        {
            Assert.Equal(before.Rgb.AsSpan(3 * y * before.Width, 3 * before.Width), after.Rgb.AsSpan(3 * (y * after.Width + found.X), 3 * before.Width));
        }

        Assert.False(cutouts.Grow(Whole(rows: 20)));

        // A mark that touches the left side in so many rows.
        WatermarkInk Whole(int rows)
        {
            var opacity = new byte[cutouts.Width * cutouts.Height];
            for (var y = 30; y < 30 + rows; y++)
            {
                opacity.AsSpan(y * cutouts.Width, 60).Fill(200);
            }

            return new WatermarkInk(cutouts.Width, cutouts.Height, new byte[3 * opacity.Length], opacity);
        }
    }

    /// <summary>Copies on art of much the same colour can give a mark that is a little too blue. The art along its outline tells.</summary>
    [Theory]
    [InlineData(5, 14)]
    [InlineData(5, 0)]
    [InlineData(4, 14)]
    public void A_marks_colour_is_corrected_by_the_art_beside_it(int copies, int off)
    {
        const int width = 120, height = 60;
        var ink = new WatermarkInk(width, height, [.. Enumerable.Repeat((byte)60, 3 * width * height)], [.. Enumerable.Repeat((byte)102, width * height)]);
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, width, height, [.. Enumerable.Range(0, copies).Select(i => new WatermarkCopy(i, 150, 100))]));
        for (var i = 0; i < copies; i++)
        {
            using var page = Raster.DecodeNative(Stamp(Art(i + 20, 60 + 30 * i), ink, 150, 100).EncodePng(1));
            cutouts.Add(i, page);
        }

        Assert.True(cutouts.Align(3));
        var (box, colour, opacity) = (cutouts.Found(0, 0), new byte[3 * cutouts.Width * cutouts.Height], new byte[cutouts.Width * cutouts.Height]);
        for (var y = box.Y; y < box.Bottom; y++)
        {
            opacity.AsSpan(y * cutouts.Width + box.X, width).Fill(102);
            for (var x = box.X; x < box.Right; x++)
            {
                var at = 3 * (y * cutouts.Width + x);
                (colour[at], colour[at + 1], colour[at + 2]) = (60, 60, (byte)(60 + off));
            }
        }

        var level = cutouts.Level(new WatermarkInk(cutouts.Width, cutouts.Height, colour, opacity));
        var middle = 3 * (cutouts.Height / 2 * cutouts.Width + cutouts.Width / 2);
        Assert.Equal(60, level.Colour[middle]);
        Assert.InRange(level.Colour[middle + 2], copies < 5 ? 60 + off : 57, copies < 5 ? 60 + off : 63);
        Assert.Equal(0, level.Colour[0]);
    }

    /// <summary>A site that puts its mark at the foot of a panel has the panel's edge in every copy, and in the box the mark was found in.</summary>
    [Fact]
    public void A_panels_edge_through_the_box_is_not_part_of_the_mark()
    {
        var ink = Ink();
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, ink.Width, ink.Height, [.. Enumerable.Range(0, 3).Select(i => new WatermarkCopy(i, 150, 100))]));
        for (var i = 0; i < 3; i++)
        {
            using var page = Raster.DecodeNative(Stamp(Art(i + 20, 60 + 60 * i), ink, 150, 100).EncodePng(1));
            cutouts.Add(i, page);
        }

        Assert.True(cutouts.Align(3));
        var (box, opacity) = (cutouts.Found(0, 0), new byte[cutouts.Width * cutouts.Height]);
        var line = box.Bottom - 6;
        for (var y = box.Y; y < line + 3; y++)
        {
            // The badge covers the left half of its box and crosses the line there.
            opacity.AsSpan(y * cutouts.Width + box.X, box.Width / 2).Fill(255);
        }

        for (var y = line; y < line + 3; y++)
        {
            opacity.AsSpan(y * cutouts.Width, cutouts.Width).Fill(255);
        }

        var own = cutouts.Only(new byte[3 * opacity.Length], opacity);
        Assert.Equal(255, own.Opacity[(line + 1) * cutouts.Width + box.X + 10]);
        Assert.Equal(0, own.Opacity[(line + 1) * cutouts.Width + box.Right - 10]);
        Assert.Equal(0, own.Opacity[(line + 1) * cutouts.Width + 5]);
    }

    /// <summary>
    /// An estimate over the whole cut-out can hold art of one page and faint specks. Outside the box the mark was
    /// found in only what every copy shows belongs to it, such as the part the detector did not see.
    /// </summary>
    [Fact]
    public void Art_beside_the_box_and_specks_are_not_part_of_the_mark()
    {
        var ink = Ink();
        const int half = 60;
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, half, ink.Height, [.. Enumerable.Range(0, 5).Select(i => new WatermarkCopy(i, 150, 120))]));
        for (var i = 0; i < 5; i++)
        {
            using var page = Raster.DecodeNative(Stamp(Art(i + 40, 60 + 40 * i), ink, 150, 120).EncodePng(1));
            cutouts.Add(i, page);
        }

        Assert.True(cutouts.Align(3));
        var (left, top) = ((cutouts.Width - half) / 2, (cutouts.Height - ink.Height) / 2);
        var (colour, opacity) = (new byte[3 * cutouts.Width * cutouts.Height], new byte[cutouts.Width * cutouts.Height]);
        for (var y = 0; y < cutouts.Height; y++)
        {
            for (var x = 0; x < cutouts.Width; x++)
            {
                var (at, inX, inY) = (y * cutouts.Width + x, x - left, y - top);
                if (inX >= 0 && inX < ink.Width && inY >= 0 && inY < ink.Height)
                {
                    // The last row of the box lies apart from the lettering, and has faint specks.
                    opacity[at] = inY == ink.Height - 1 ? (byte)10 : ink.Opacity[inY * ink.Width + inX];
                    ink.Colour.AsSpan(3 * (inY * ink.Width + inX), 3).CopyTo(colour.AsSpan(3 * at));
                }
                else if (inX is > -36 and < -4 && inY is > 0 and < 30)
                {
                    // Bars no page has, near enough to the box to join it.
                    opacity[at] = (byte)(x / 3 % 2 == 0 ? 120 : 0);
                }
                else if (inY > ink.Height + 1)
                {
                    opacity[at] = 10;
                }
            }
        }

        var own = cutouts.Only(colour, opacity);
        for (var y = 0; y < cutouts.Height; y++)
        {
            for (var x = 0; x < cutouts.Width; x++)
            {
                var (inX, inY) = (x - left, y - top);
                if (inX < -16 || inY > ink.Height + 4 || (inY == ink.Height - 1 && inX >= 0))
                {
                    Assert.Equal(0, own.Opacity[y * cutouts.Width + x]);
                }
                else if (inX is >= 0 and < 80 && inY >= 0 && inY < ink.Height && ink.Opacity[inY * ink.Width + inX] > 0)
                {
                    Assert.Equal(ink.Opacity[inY * ink.Width + inX], own.Opacity[y * cutouts.Width + x]);
                }
            }
        }
    }

    [Fact]
    public void Two_estimates_differ_by_their_opacity_where_either_has_something()
    {
        var ink = Ink();
        Assert.Equal(0, ink.Off(ink));
        var stronger = new WatermarkInk(ink.Width, ink.Height, ink.Colour, [.. ink.Opacity.Select(o => (byte)(o == 0 ? 0 : o + 9))]);
        Assert.Equal(9, stronger.Off(ink), 3);
        var none = new WatermarkInk(ink.Width, ink.Height, new byte[ink.Colour.Length], new byte[ink.Opacity.Length]);
        Assert.Equal(0, none.Off(none));
    }

    [Fact]
    public void A_mark_is_learned_from_the_darkest_page_to_the_lightest_of_one_width()
    {
        static WatermarkHit Hit(int page, int shade, int mark = 0, int width = 800) =>
            new(page, new WatermarkBox(10, 10, 100, 30, 0.8f), mark, 10, 10, width, 1200, shade);
        var hits = Enumerable.Range(0, 40).Select(i => Hit(i, 250)).Append(Hit(50, 12)).Append(Hit(51, 120)).Append(Hit(52, 5, width: 900)).ToList();
        var repeat = Assert.Single(WatermarkCopies.Repeats([.. hits, Hit(60, 90, mark: 1), Hit(61, 90, mark: 1), Hit(62, 90, mark: -1), Hit(63, 90, mark: -1), Hit(64, 90, mark: -1)]));
        Assert.Equal(0, repeat.Mark);
        Assert.Equal(12, repeat.Copies.Count);
        Assert.Contains(repeat.Copies, c => c.Page == 50);
        Assert.Contains(repeat.Copies, c => c.Page == 51);
        Assert.DoesNotContain(repeat.Copies, c => c.Page == 52);
    }

    private static WatermarkHit Known(int page, int x, int y) =>
        new(page, new WatermarkBox(Math.Max(0, x), Math.Max(0, y), 120, 30, 0.9f), 0, x, y, W, H, 100);

    private static List<WatermarkHit> LookedFor(List<WatermarkHit> hits, int page, Raster raster, int pages)
    {
        using var native = Raster.DecodeNative(raster.EncodePng(1));
        WatermarkPlaces.Look(hits, page, native, [Ink()], pages);
        return hits.FindAll(h => h.Page == page);
    }

    [Fact]
    public void A_known_mark_is_looked_for_where_other_pages_have_it()
    {
        List<WatermarkHit> hits = [Known(0, 240, 200), Known(1, 240, 201), Known(2, 240, 200), Known(3, 30, 40)];
        Assert.Equal([4, 5, 6], WatermarkPlaces.Pages(hits, [Ink()], 7).Order());

        // One the detector saw there without knowing it is that mark.
        hits.Add(new WatermarkHit(4, new WatermarkBox(236, 196, 100, 30, 0.6f), PageWidth: W, PageHeight: H));
        var found = Assert.Single(LookedFor(hits, 4, Stamp(Art(3, 140), Ink(), 241, 199), 7));
        Assert.Equal((0, 241, 199), (found.Mark, found.X, found.Y));

        // Not on a page without it, and not where only one page has it.
        Assert.Empty(LookedFor(hits, 5, Art(4, 140), 7));
        Assert.Empty(LookedFor(hits, 6, Stamp(Art(5, 140), Ink(), 30, 40), 7));

        // Two pages of a long chapter agree by chance.
        Assert.Empty(WatermarkPlaces.Pages(hits, [Ink()], 100));
    }

    [Fact]
    public void A_mark_the_end_of_a_page_cuts_goes_on_on_the_next_one()
    {
        List<WatermarkHit> hits = [Known(5, 60, H - 12), Known(9, 100, -14)];
        Assert.Equal([6, 8], WatermarkPlaces.Pages(hits, [Ink()], 20, onlyCut: true).Order());
        var next = Assert.Single(LookedFor(hits, 6, Stamp(Art(6, 140), Ink(), 60, -12), 20));
        Assert.Equal((60, -12), (next.X, next.Y));
        var before = Assert.Single(LookedFor(hits, 8, Stamp(Art(7, 140), Ink(), 100, H - 14), 20));
        Assert.Equal((100, H - 14), (before.X, before.Y));
    }

    [Fact]
    public void A_find_is_a_known_mark_when_that_fits_somewhere_in_its_box()
    {
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, 120, 30, []));
        WatermarkHit Find(int page) => new(page, new WatermarkBox(150, 90, 180, 60, 0.6f), PageWidth: W, PageHeight: H);
        List<WatermarkHit> hits = [Find(0), Find(1)];
        for (var page = 0; page < 2; page++)
        {
            using var native = Raster.DecodeNative((page == 0 ? Stamp(Art(8, 140), Ink(), 183, 102) : Art(8, 140)).EncodePng(1));
            WatermarkCutouts.Recognise(hits, page, native, [cutouts], [Ink()]);
        }

        Assert.Equal((0, 183, 102), (hits[0].Mark, hits[0].X, hits[0].Y));
        Assert.Equal(Find(1), hits[1]);
    }

    [Fact]
    public void A_mark_a_few_pixels_wide_is_found_at_another_size()
    {
        const int width = 10, height = 90;
        var rows = new Random(3);
        var cover = Enumerable.Range(0, height / 6).SelectMany(_ => Enumerable.Repeat((byte)(rows.Next(2) * 255), 6 * width)).ToArray();
        var ink = new WatermarkInk(width, height, [.. cover.SelectMany(c => new[] { c, c, c })], cover);
        using var native = Raster.DecodeNative(Stamp(Art(8, 140), ink.Resize(1.2f), 133, 102).EncodePng(1));

        var found = WatermarkSizes.Find(ink, new WatermarkBox(130, 98, 18, 116), native);

        Assert.NotNull(found);
        Assert.InRange(found.Value.Size.Scale, 1.15f, 1.25f);
    }

    /// <summary>One the detector saw without knowing it, and one that was taken for a copy of the usual size.</summary>
    [Theory]
    [InlineData(0.75f, -1)]
    [InlineData(0.96f, 0)]
    [InlineData(1.3f, -1)]
    public void A_mark_the_site_drew_at_another_size_is_known_with_its_size(float scale, int mark)
    {
        var ink = Ink(180, 40);
        var sized = ink.Resize(scale);
        using var native = Raster.DecodeNative(Stamp(Art(8, 140), sized, 133, 102).EncodePng(1));
        List<WatermarkHit> hits = [new(0, new WatermarkBox(125, 95, sized.Width + 20, sized.Height + 14, 0.6f), mark, 131, 101, W, H)];
        WatermarkCutouts.Recognise(hits, 0, native, [new WatermarkCutouts(new WatermarkRepeat(0, W, 180, 40, []))], [ink]);

        Assert.Equal(0, hits[0].Mark);
        Assert.InRange(hits[0].Size.Scale, scale - 0.006f, scale + 0.006f);
        Assert.InRange(hits[0].X, 132, 134);
        Assert.InRange(hits[0].Y, 101, 103);
        Assert.InRange(hits[0].Box.Right, 133 + sized.Width, 133 + sized.Width + 8);
    }

    [Fact]
    public void A_hit_takes_the_known_mark_only_for_the_same_mark_at_the_same_size()
    {
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(2, 800, 100, 30, []));
        var hit = new WatermarkHit(4, new WatermarkBox(700, 0, 100, 25, 0.7f), 2, 700, -5, 800, 1200, 90);
        var named = cutouts.Name(hit, 1, (Ink(), -6, 3))!.Value;
        Assert.Equal((1, 694, -2), (named.Mark, named.X, named.Y));
        Assert.Equal(new WatermarkBox(688, 0, 112, 34, 0.7f), named.Box);
        Assert.Null(cutouts.Name(hit with { Mark = 1 }, 1, (Ink(), 0, 0)));
        Assert.Null(cutouts.Name(hit with { PageWidth = 1000 }, 1, (Ink(), 0, 0)));
        Assert.NotNull(cutouts.Name(hit with { PageWidth = 805 }, 1, (Ink(), 0, 0)));
    }
}

public class WatermarkRasterTests
{
    /// <summary>Each row of the page has its own grey, so a moved row shows.</summary>
    private static Raster Rows(int width, int height)
    {
        var page = new Raster(width, height, 3);
        for (var y = 0; y < height; y++)
        {
            page.Row(y).Fill((byte)(y * 7 % 200));
        }

        return page;
    }

    [Fact]
    public void A_page_is_decoded_at_the_size_asked_for_in_three_bands()
    {
        var page = new Raster(600, 900, new Rgba(200, 100, 50), 3);
        var alpha = new Raster(600, 900, new Rgba(200, 100, 50), 4);
        foreach (var bytes in new[] { page.EncodeJpeg(95), page.EncodeWebp(95), page.EncodePng(), alpha.EncodePng() })
        {
            foreach (var (w, h) in new[] { (768, 1152), (300, 451) })
            {
                using var scaled = Raster.DecodeScaledNative(bytes, w, h);
                Assert.Equal((w, h, 3), (scaled.Width, scaled.Height, scaled.Bands));
                var middle = scaled.Row(h / 2).Slice(w / 2 * 3, 3);
                Assert.InRange(middle[0], 194, 206);
                Assert.InRange(middle[1], 94, 106);
                Assert.InRange(middle[2], 44, 56);
            }
        }
    }

    [Fact]
    public void Only_the_edited_rows_of_a_tall_strip_change()
    {
        const int width = 64, height = 17000;
        var page = Rows(width, height);
        var tops = new List<(int Top, int Rows)>();
        var edited = Raster.EditBandsEncoded(page.EncodePng(compression: 1), [(9000, 9100), (-50, 40), (9080, 9200), (16990, 17500)], (rows, top) =>
        {
            tops.Add((top, rows.Height));
            Assert.Equal(top * 7 % 200, rows.Row(0)[0]);
            if (top != 9000)
            {
                return false;
            }

            rows.WritableSpan.Fill(255);
            return true;
        }, quality: 95);

        Assert.Equal([(0, 40), (9000, 200), (16990, 10)], tops);
        Assert.Equal("image/jpeg", edited!.Value.ContentType);
        var back = Raster.Decode(edited.Value.Bytes, 3);
        Assert.Equal((width, height), (back.Width, back.Height));
        Assert.InRange(back.Row(9100)[30], 250, 255);
        Assert.InRange(back.Row(10)[30], 60, 80);
        Assert.InRange(back.Row(8950)[30], 8950 * 7 % 200 - 12, 8950 * 7 % 200 + 12);
    }

    [Fact]
    public void A_page_nothing_changed_on_is_not_encoded_again()
    {
        Assert.Null(Raster.EditBandsEncoded(Rows(64, 100).EncodePng(), [(0, 20)], (_, _) => false, quality: 90));
        Assert.Null(Raster.EditBandsEncoded(Rows(64, 17000).EncodePng(compression: 1), [(0, 20)], (_, _) => false, quality: 90));
    }

    [Fact]
    public void Painted_pixels_take_the_tint_of_the_page_round_them_but_not_the_colour_of_a_line()
    {
        const int width = 60, height = 40;
        var (page, painted, on) = (new byte[3 * width * height], new float[3 * width * height], new bool[width * height]);
        for (var i = 0; i < on.Length; i++)
        {
            var (y, x) = Math.DivRem(i, width);
            on[i] = x is >= 10 and < 50 && y is >= 10 and < 30;
            for (var band = 0; band < 3; band++)
            {
                // A black line meets the hole on the left, and the painter carried on beside it.
                page[3 * i + band] = (byte)(x < 10 && y is >= 18 and < 22 ? 0 : 150 + 20 * band);
                painted[3 * i + band] = on[i] ? 150 + 20 * band + (band == 1 ? 9 : -6) : 0;
            }
        }

        WatermarkTint.Match(painted, page, on, width, height);

        for (var i = 0; i < painted.Length; i++)
        {
            Assert.InRange(painted[i], on[i / 3] ? 150 + 20 * (i % 3) - 1 : 0, on[i / 3] ? 150 + 20 * (i % 3) + 1 : 0);
        }
    }
}
