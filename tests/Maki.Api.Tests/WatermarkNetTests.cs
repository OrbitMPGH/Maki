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
        }

        var marks = WatermarkCopies.Merge(kept, copies.Found()).OrderBy(m => m.Page).ToList();
        Assert.Equal([0, 1, 2, 3], marks.Select(m => m.Page));
        foreach (var (page, box) in marks)
        {
            var mark = Marks[page];
            Assert.InRange(box.X, mark.X - 12, mark.X + 12);
            Assert.InRange(box.Y, mark.Y - 12, mark.Y + 12);
            Assert.InRange(box.Right, mark.Right - 12, mark.Right + 12);
            Assert.InRange(box.Bottom, mark.Bottom - 12, mark.Bottom + 12);
        }
    }

    [Fact]
    public void Taking_a_mark_out_brings_the_page_close_to_the_one_without_it()
    {
        using var net = new WatermarkNet(NullLogger<WatermarkNet>.Instance);
        using var marked = Raster.DecodeNative(Page("2"));
        using var clean = Raster.DecodeNative(Page("2-clean"));
        var before = marked.WritableSpan.ToArray();
        var mark = Marks[1];
        Assert.True(net.Restore(marked.WritableSpan, W, H, [mark]));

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

    /// <summary>The mean difference of two pages inside a box, in levels.</summary>
    private static double Off(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, WatermarkBox box)
    {
        long sum = 0;
        for (var y = box.Y; y < box.Bottom; y++)
        {
            for (var i = (y * W + box.X) * 3; i < (y * W + box.Right) * 3; i++)
            {
                sum += Math.Abs(a[i] - b[i]);
            }
        }

        return sum / (3.0 * box.Width * box.Height);
    }
}
