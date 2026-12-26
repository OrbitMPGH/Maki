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

    private static List<(int Page, WatermarkBox Box)> Search(List<byte[]> pages, List<WatermarkSeen> seen)
    {
        var copies = WatermarkCopies.Learn(seen, seen);
        Assert.True(copies.Any);
        for (var i = 0; i < pages.Count; i++)
        {
            copies.Look(i, pages[i], W, H, W, H);
        }

        return copies.Found();
    }

    [Fact]
    public void Copies_the_detector_missed_are_found_from_the_ones_it_saw()
    {
        (int X, int Y)[] at = [(60, 100), (400, 300), (210, 640), (500, 80), (333, 501), (120, H - 24)];
        List<byte[]> pages = [.. at.Select((p, i) => Page(i + 10, p)), Page(99)];
        var found = Search(pages, [.. at.Take(4).Select((p, i) => Seen(i, pages[i], p.X, p.Y))]);

        // Page 4 was never seen, page 5 shows the upper half at its bottom edge, page 6 has none.
        Assert.Equal([0, 1, 2, 3, 4, 5], found.Select(f => f.Page).Order());
        foreach (var (page, box) in found)
        {
            Assert.InRange(box.X, at[page].X - 4, at[page].X + 8);
            Assert.InRange(box.Y, at[page].Y - 4, at[page].Y + 8);
            Assert.InRange(box.Right, at[page].X + MarkWidth - 30, at[page].X + MarkWidth + 4);
            Assert.InRange(box.Bottom, Math.Min(H, at[page].Y + 30), Math.Min(H, at[page].Y + MarkHeight + 4));
        }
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

    [Fact]
    public void A_copy_replaces_the_looser_find_on_it_and_leaves_the_rest()
    {
        var copy = new WatermarkBox(100, 100, 100, 40);
        WatermarkSeen Kept(int page, WatermarkBox box, WatermarkBox whole, float score = 0.9f) =>
            new(page, W, H, new WatermarkFind(box with { Score = score }, whole, []));
        var loose = new WatermarkBox(0, 0, 300, 200);
        var other = new WatermarkBox(500, 100, 100, 40);
        var merged = WatermarkCopies.Merge(
            [Kept(0, copy, copy), Kept(0, loose, loose), Kept(0, other, other), Kept(1, copy, copy), Kept(1, other, other, 0.4f)], [(0, copy)]);
        Assert.Equal([(0, copy), (0, other), (1, copy)], merged);

        Assert.Single(WatermarkCopies.Merge([Kept(1, other, other, 0.4f)], []));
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
}
