using Maki.Api.Services.Watermarks;
using Maki.Core.Images;
using Maki.Core.Images.Watermarks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// The shipped networks on an invented chapter (<c>Fixtures/watermarks</c>): pages 1 to 4 carry the mark of
/// a site that does not exist, page 4 only its upper half, page 5 none.
/// </summary>
public class WatermarkNetTests
{
    private const int W = 720, H = 1040;
    private static readonly WatermarkBox[] Marks = [new(30, 210, 230, 50), new(452, 560, 230, 50), new(260, 820, 230, 50), new(410, 1014, 230, 26)];

    private static byte[] Page(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "watermarks", name + ".webp"));

    [Fact]
    public async Task A_mark_no_network_was_trained_on_is_found_on_every_page_that_has_it()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        var pages = Enumerable.Range(1, 5).Select(i => Page(i.ToString())).ToList();
        var seen = new List<WatermarkSeen>();
        for (var i = 0; i < pages.Count; i++)
        {
            seen.AddRange((await net.FindAsync(pages[i], W, H, default)).Select(f => new WatermarkSeen(i, W, H, f)));
        }

        Assert.True(net.Available);
        var kept = WatermarkFilter.Keep(seen);
        var copies = WatermarkCopies.Learn(seen, kept);
        Assert.True(copies.Any);
        for (var i = 0; i < pages.Count; i++)
        {
            await net.LookAgainAsync(copies, i, pages[i], W, H, default);
            if (i == 1)
            {
                // What a search keeps between pages can go at any time.
                Assert.True(net.ReleaseIfIdle(TimeSpan.Zero));
                Assert.False(net.ReleaseIfIdle(TimeSpan.Zero));
            }
        }

        var marks = WatermarkCopies.Merge(kept, copies.Found()).OrderBy(m => m.Page).ToList();
        Assert.Equal([0, 1, 2, 3], marks.Select(m => m.Page));
        foreach (var (page, box) in marks.Select(m => (m.Page, m.Box)))
        {
            var mark = Marks[page];
            Assert.InRange(box.X, mark.X - 12, mark.X + 12);
            Assert.InRange(box.Y, mark.Y - 12, mark.Y + 12);
            Assert.InRange(box.Right, mark.Right - 12, mark.Right + 12);
            Assert.InRange(box.Bottom, mark.Bottom - 12, mark.Bottom + 12);
        }
    }

    [Fact]
    public void The_judge_tells_a_mark_from_the_art_that_is_there_without_it()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        using var marked = Raster.DecodeNative(Page("2"));
        using var clean = Raster.DecodeNative(Page("2-clean"));
        Assert.True(net.Sure(marked, Marks[1]) > WatermarkFilter.Sure);
        Assert.True(net.Sure(clean, Marks[1]) < WatermarkFilter.Sure);
    }

    [Fact]
    public void Taking_a_mark_out_brings_the_page_close_to_the_one_without_it()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        using var marked = Raster.DecodeNative(Page("2"));
        using var clean = Raster.DecodeNative(Page("2-clean"));
        var before = marked.WritableSpan.ToArray();
        var mark = Marks[1];
        Assert.True(net.Restore(marked.WritableSpan, W, H, [new WatermarkSpot(mark)]));

        Assert.InRange(Off(marked.WritableSpan, clean.WritableSpan, mark), 0, Off(before, clean.WritableSpan, mark) * 0.3);

        // Nothing past the box and its margin may change.
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                if (x < mark.X - 11 || x >= mark.Right + 11 || y < mark.Y - 11 || y >= mark.Bottom + 11)
                {
                    Assert.Equal(before[(y * W + x) * 3], marked.WritableSpan[(y * W + x) * 3]);
                }
            }
        }
    }

    /// <summary>What the filler sees has the hole's shape, is moved to stay on the page, and is shrunk past its largest side.</summary>
    [Theory]
    [InlineData(720, 700, 0, 640, 240, 60)]
    [InlineData(720, 700, 300, 320, 60, 60)]
    [InlineData(720, 700, 20, 300, 640, 60)]
    [InlineData(300, 90, 60, 14, 180, 60)]
    public void A_solid_badge_is_painted_wherever_it_lies(int width, int height, int x, int y, int w, int h)
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        var clean = new byte[width * height * 3];
        for (var i = 0; i < clean.Length; i++)
        {
            clean[i] = (byte)(190 + 20 * (i / 3 % width) / width);
        }

        var page = clean.ToArray();
        for (var row = y; row < y + h; row++)
        {
            for (var column = x; column < x + w; column++)
            {
                var light = row > y + 18 && row < y + h - 18 && column > x + 12 && column < x + w - 12 && new Random(column / 7).Next(2) == 0;
                page.AsSpan((row * width + column) * 3, 3).Fill(light ? (byte)255 : (byte)30);
            }
        }

        var box = new WatermarkBox(x, y, w, h);
        var before = Off(page, clean, box, width);
        Assert.True(net.Restore(page, width, height, [new WatermarkSpot(box)]));
        Assert.InRange(Off(page, clean, box, width), 0, before * 0.1);
    }

    /// <summary>A mark too large for the restorer to see at once goes to it in parts, which must meet without a seam.</summary>
    [Fact]
    public void A_mark_the_size_of_the_page_is_taken_off_in_parts()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        const int width = 1300, height = 1200;
        var clean = new byte[width * height * 3];
        var (colour, opacity) = (new byte[clean.Length], new byte[width * height]);
        for (var i = 0; i < opacity.Length; i++)
        {
            var (y, x) = Math.DivRem(i, width);
            var line = (x + 2 * y) % 97 < 3 || (3 * x - y + height) % 151 < 3;
            clean.AsSpan(3 * i, 3).Fill(line ? (byte)30 : (byte)(150 + 60 * y / height));
            if ((x / 60 + y / 40) % 3 == 0 && y % 40 < 26)
            {
                opacity[i] = 77;
                colour.AsSpan(3 * i, 3).Fill(70);
            }
        }

        var page = clean.ToArray();
        for (var i = 0; i < page.Length; i++)
        {
            page[i] = (byte)Math.Round(page[i] * (1 - opacity[i / 3] / 255f) + colour[i]);
        }

        var box = new WatermarkBox(0, 0, width, height);
        var before = Off(page, clean, box, width);
        Assert.True(net.Restore(page, width, height, [new WatermarkSpot(box, new WatermarkInk(width, height, colour, opacity), 0, 0)]));

        // A part put back a pixel off would move the lines and be further from the page than the mark was.
        var after = Off(page, clean, box, width);
        Assert.InRange(after, 0, before * 0.9);
        Assert.InRange(Off(page, clean, new WatermarkBox(828, 0, 8, height), width), 0, after * 1.3);
        Assert.InRange(Off(page, clean, new WatermarkBox(0, 828, width, 8), width), 0, after * 1.3);
    }

    [Fact]
    public void A_mark_learned_from_its_copies_gives_back_more_of_the_page()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        var cutouts = new WatermarkCutouts(new WatermarkRepeat(0, W, Marks[0].Width, Marks[0].Height, [.. Marks.Select((m, i) => new WatermarkCopy(i, m.X + 2, m.Y - 1))]));
        for (var i = 0; i < Marks.Length; i++)
        {
            using var page = Raster.DecodeNative(Page((i + 1).ToString()));
            cutouts.Add(i, page);
        }

        var known = net.Learn(cutouts, default);
        Assert.NotNull(known);
        var mark = Marks[1];
        using var clean = Raster.DecodeNative(Page("2-clean"));
        double Cleaned(params WatermarkSpot[] spots)
        {
            using var page = Raster.DecodeNative(Page("2"));
            Assert.True(net.Restore(page.WritableSpan, W, H, spots));
            return Off(page.WritableSpan, clean.WritableSpan, mark);
        }

        var (ink, x, y) = known.Value;
        var spot = new WatermarkSpot(mark, ink, mark.X + 2 + x, mark.Y - 1 + y);
        var with = Cleaned(spot);
        var without = Cleaned(new WatermarkSpot(mark));
        Assert.True(with < 0.8 * without, $"{with:F2} with the mark known, {without:F2} without");

        // Two estimates of one mark at one place: taken off twice, it would leave its opposite.
        Assert.Equal(with, Cleaned(spot, spot with { X = spot.X + 1 }), 1);
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(20, false)]
    public void A_small_gap_in_a_badge_is_painted_and_art_inside_a_frame_is_not(int gap, bool filled)
    {
        const int side = 30;
        var from = (side - gap) / 2;
        var on = new bool[side * side];
        for (var i = 0; i < on.Length; i++)
        {
            var (y, x) = Math.DivRem(i, side);
            on[i] = x > 0 && y > 0 && (x < from || y < from || x >= from + gap || y >= from + gap);
        }

        WatermarkNet.FillGaps(on, side, side);
        Assert.Equal(filled, on[side / 2 * side + side / 2]);
        Assert.False(on[side / 2]);
    }

    [Fact]
    public void The_judge_sees_a_find_in_the_middle_and_grey_past_the_page()
    {
        const int width = 320, height = 224;
        using var page = Raster.DecodeNative(Page("2-clean"));
        page.WritableSpan.Fill(200);
        var planes = new byte[4 * width * height];
        WatermarkNet.View(page, new WatermarkBox(W - 100, H - 40, 100, 40), 1, planes);
        byte At(int plane, int x, int y) => planes[(plane * height + y) * width + x];

        // 160 pixels of the page across 320: the find is twice its size, and its right and lower edges are the page's.
        Assert.Equal((200, 255), (At(0, 160, 112), At(3, 160, 112)));
        Assert.Equal((200, 0), (At(2, 40, 112), At(3, 40, 112)));
        Assert.Equal((127, 0), (At(1, 290, 112), At(3, 290, 112)));
        Assert.Equal((127, 0), (At(1, 160, 170), At(3, 160, 170)));
        Assert.Equal(200 * 80, planes.AsSpan(3 * width * height).Count((byte)255));
    }

    /// <summary>The mean difference of two pages inside a box, in levels.</summary>
    private static double Off(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, WatermarkBox box, int width = W)
    {
        long sum = 0;
        for (var y = box.Y; y < box.Bottom; y++)
        {
            for (var i = (y * width + box.X) * 3; i < (y * width + box.Right) * 3; i++)
            {
                sum += Math.Abs(a[i] - b[i]);
            }
        }

        return sum / (3.0 * box.Width * box.Height);
    }

    /// <summary>Without the filler a solid badge comes out half done, which must not be served as cleaned.</summary>
    [Fact]
    public void A_badge_that_cannot_be_painted_is_no_cleaned_page()
    {
        var folder = Directory.CreateTempSubdirectory("maki-marks-").FullName;
        try
        {
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, WatermarkNet.FolderName)))
            {
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            File.WriteAllBytes(Path.Combine(folder, WatermarkNet.FillerFile), []);
            using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance, folder);
            var page = new byte[720 * 700 * 3];
            page.AsSpan().Fill(200);
            for (var y = 320; y < 380; y++)
            {
                page.AsSpan((y * 720 + 300) * 3, 180 * 3).Fill(30);
            }

            Assert.False(net.Restore(page, 720, 700, [new WatermarkSpot(new WatermarkBox(300, 320, 180, 60))]));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AddFlat_marks_changed_pixels_on_flat_ground_and_skips_textured_ground()
    {
        // Dirty the current thread's stack first to ensure stackalloc spans are zeroed before accumulation.
        static void DirtyStack()
        {
            Span<long> junk = stackalloc long[512];
            junk.Fill(0x5555_5555_5555_5555L);
            if (junk[0] == 0)
            {
                throw new InvalidOperationException();
            }
        }

        static void Verify(int width, int height)
        {
            var rgb = new byte[width * height * 3];
            var splitX = width / 2;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    // Left half is flat grey (200); right half is high-contrast checkerboard (20 vs 235).
                    var value = x < splitX ? (byte)200 : ((x + y) & 1) == 0 ? (byte)20 : (byte)235;
                    var i = (y * width + x) * 3;
                    rgb[i] = value;
                    rgb[i + 1] = value;
                    rgb[i + 2] = value;
                }
            }

            var region = new WatermarkNet.Region(0, 0, width, height, [new WatermarkSpot(new WatermarkBox(0, 0, width, height))]);
            var changed = new bool[width * height];
            var hidden = new bool[width * height];

            // Mark interior pixels well away from the flat/textured boundary as changed, plus leave one flat pixel unchanged.
            var flatChanged = (height / 2) * width + Math.Min(20, splitX / 2);
            var flatUnchanged = (height / 2) * width + Math.Min(24, splitX / 2 + 2);
            var texturedChanged = (height / 2) * width + splitX + Math.Min(20, (width - splitX) / 2);
            changed[flatChanged] = true;
            changed[texturedChanged] = true;

            DirtyStack();
            WatermarkNet.AddFlat(rgb, width, region, changed, hidden);

            Assert.True(hidden[flatChanged], $"Expected flat changed pixel to be marked hidden for {width}x{height}");
            Assert.False(hidden[flatUnchanged], $"Expected unchanged flat pixel to stay false for {width}x{height}");
            Assert.False(hidden[texturedChanged], $"Expected textured changed pixel to stay false for {width}x{height}");
        }

        // Cover both the stackalloc path (w <= 512) and the heap path (w > 512).
        Verify(width: 96, height: 64);
        Verify(width: 600, height: 64);
    }

    [Fact]
    public void Pooled_restore_scratch_buffers_keep_output_bit_identical_and_reduce_allocations()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        var mark = Marks[1];

        // Warm the ONNX sessions first so session load allocations do not distort the pool comparison.
        byte[] expectedOutput;
        using (var warmup = Raster.DecodeNative(Page("2")))
        {
            Assert.True(net.Restore(warmup.WritableSpan, W, H, [new WatermarkSpot(mark)]));
            expectedOutput = warmup.WritableSpan.ToArray();
        }

        // Drop only the scratch pools while keeping ONNX sessions warm, then measure cold-pool vs warm-pool restore.
        net.ClearScratchForTest();
        using var coldPage = Raster.DecodeNative(Page("2"));
        var coldBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(net.Restore(coldPage.WritableSpan, W, H, [new WatermarkSpot(mark)]));
        var coldPoolAlloc = GC.GetAllocatedBytesForCurrentThread() - coldBefore;
        Assert.Equal(expectedOutput, coldPage.WritableSpan.ToArray());

        using var warmPage = Raster.DecodeNative(Page("2"));
        var warmBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(net.Restore(warmPage.WritableSpan, W, H, [new WatermarkSpot(mark)]));
        var warmPoolAlloc = GC.GetAllocatedBytesForCurrentThread() - warmBefore;
        Assert.Equal(expectedOutput, warmPage.WritableSpan.ToArray());
        Assert.True(warmPoolAlloc < coldPoolAlloc, $"Expected warm pooled allocations ({warmPoolAlloc}) < cold-pool ({coldPoolAlloc})");

        Assert.True(net.ReleaseIfIdle(TimeSpan.Zero));
    }

    [Fact]
    public void Pooled_restore_isolates_dirty_buffers_across_known_ink_large_and_tiled_restores()
    {
        // Build a synthetic > 1 MP page with a known-ink mark (exercises RestoreInParts and known-ink paths).
        const int bigW = 1300, bigH = 1200;
        var bigPage = new byte[bigW * bigH * 3];
        var bigColour = new byte[bigPage.Length];
        var bigOpacity = new byte[bigW * bigH];
        for (var i = 0; i < bigOpacity.Length; i++)
        {
            var (y, x) = Math.DivRem(i, bigW);
            var bg = (byte)(150 + 60 * y / bigH);
            bigPage.AsSpan(3 * i, 3).Fill(bg);
            if ((x / 60 + y / 40) % 3 == 0 && y % 40 < 26)
            {
                bigOpacity[i] = 90;
                bigColour.AsSpan(3 * i, 3).Fill(70);
                for (var c = 0; c < 3; c++)
                {
                    bigPage[3 * i + c] = (byte)Math.Round(bigPage[3 * i + c] * (1 - bigOpacity[i] / 255f) + bigColour[3 * i + c]);
                }
            }
        }

        var bigInk = new WatermarkInk(bigW, bigH, bigColour, bigOpacity);
        var bigSpot = new WatermarkSpot(new WatermarkBox(0, 0, bigW, bigH), bigInk, 0, 0);

        // Fresh reference outputs for both the >1 MP tiled known-ink page and the smaller target page.
        var bigExpected = bigPage.ToArray();
        using (var freshBig = new WatermarkNet(NullLogger<WatermarkNet>.Instance))
        {
            Assert.True(freshBig.Restore(bigExpected, bigW, bigH, [bigSpot]));
        }

        byte[] smallExpected;
        using (var freshSmall = new WatermarkNet(NullLogger<WatermarkNet>.Instance))
        using (var freshTarget = Raster.DecodeNative(Page("2")))
        {
            Assert.True(freshSmall.Restore(freshTarget.WritableSpan, W, H, [new WatermarkSpot(Marks[1])]));
            smallExpected = freshTarget.WritableSpan.ToArray();
        }

        // Dirty one pooled instance with the >1 MP known-ink RestoreInParts pass, then run both the smaller
        // target page and a second >1 MP RestoreInParts pass on the same instance; every pixel must match.
        using var pooled = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        var bigPass1 = bigPage.ToArray();
        Assert.True(pooled.Restore(bigPass1, bigW, bigH, [bigSpot]));
        Assert.Equal(bigExpected, bigPass1);

        using (var smallAfterBig = Raster.DecodeNative(Page("2")))
        {
            Assert.True(pooled.Restore(smallAfterBig.WritableSpan, W, H, [new WatermarkSpot(Marks[1])]));
            Assert.Equal(smallExpected, smallAfterBig.WritableSpan.ToArray());
        }

        var bigPass2 = bigPage.ToArray();
        Assert.True(pooled.Restore(bigPass2, bigW, bigH, [bigSpot]));
        Assert.Equal(bigExpected, bigPass2);
    }

    [Fact]
    public async Task Concurrent_restore_sure_and_release_if_idle_never_race_or_corrupt_output()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        var page2Bytes = Page("2");
        var mark = Marks[1];

        byte[] expectedRestore;
        using (var baseline = Raster.DecodeNative(page2Bytes))
        {
            Assert.True(net.Restore(baseline.WritableSpan, W, H, [new WatermarkSpot(mark)]));
            expectedRestore = baseline.WritableSpan.ToArray();
        }

        using var cts = new CancellationTokenSource();
        var releaser = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                net.ReleaseIfIdle(TimeSpan.Zero);
                Thread.Yield();
            }
        });

        var workers = new Task[]
        {
            Task.Run(() =>
            {
                for (var i = 0; i < 4; i++)
                {
                    using var p = Raster.DecodeNative(page2Bytes);
                    Assert.True(net.Restore(p.WritableSpan, W, H, [new WatermarkSpot(mark)]));
                    Assert.Equal(expectedRestore, p.WritableSpan.ToArray());
                }
            }),
            Task.Run(() =>
            {
                for (var i = 0; i < 8; i++)
                {
                    using var p = Raster.DecodeNative(page2Bytes);
                    Assert.True(net.Sure(p, mark) > WatermarkFilter.Sure);
                }
            })
        };

        await Task.WhenAll(workers);
        await cts.CancelAsync();
        await releaser;

        // After all active users exit, idle release drops the scratch pool cleanly.
        net.ReleaseIfIdle(TimeSpan.Zero);
        Assert.False(net.ReleaseIfIdle(TimeSpan.Zero));
    }
}
