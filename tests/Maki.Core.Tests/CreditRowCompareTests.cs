using Maki.Core.Images;

namespace Maki.Core.Tests;

/// <summary>
/// <see cref="CreditDetector.Close"/> rejects by bounds and sums with vectors; it has to agree with the
/// plain loop on every pair. Rows are built the way strip rows are: sixteenths of a grey level below 256.
/// </summary>
public class CreditRowCompareTests
{
    private const int W = CreditDetector.Width;
    private const int Limit = 12 * W * CreditDetector.Unit;

    private static bool Reference(ushort[] a, ushort[] b)
    {
        var sum = 0;
        for (var x = 0; x < W; x++)
        {
            sum += Math.Abs(a[x] - b[x]);
        }

        return sum < Limit;
    }

    private static bool Fast(ushort[] a, ushort[] b)
    {
        var (blocksA, blocksB) = (new ushort[CreditDetector.Blocks], new ushort[CreditDetector.Blocks]);
        Assert.Equal(a.Sum(v => v), CreditDetector.RowSums(a, blocksA));
        Assert.Equal(b.Sum(v => v), CreditDetector.RowSums(b, blocksB));
        return CreditDetector.Close(a, blocksA, b, blocksB);
    }

    private static ushort Clamped(int value) => (ushort)Math.Clamp(value, 0, 255 * 16);

    private static ushort[] Row(Random random) => [.. Enumerable.Range(0, W).Select(_ => (ushort)random.Next(0, 255 * 16 + 1))];

    /// <summary>A copy of <paramref name="row"/> moved so its summed difference lands near the limit.</summary>
    private static ushort[] Near(Random random, ushort[] row)
    {
        var left = Limit + random.Next(-64, 65);
        var other = (ushort[])row.Clone();
        foreach (var x in Enumerable.Range(0, W).OrderBy(_ => random.Next()))
        {
            var step = Math.Min(left, random.Next(0, 40 * 16));
            other[x] = (ushort)(row[x] + step <= 255 * 16 ? row[x] + step : row[x] - step);
            left -= step;
        }

        return other;
    }

    [Fact]
    public void Matches_the_scalar_loop_on_random_rows()
    {
        var random = new Random(7);
        for (var n = 0; n < 20_000; n++)
        {
            var a = Row(random);
            var b = random.Next(3) == 0 ? Row(random) : a.Select(v => Clamped(v + random.Next(-300, 301))).ToArray();
            Assert.Equal(Reference(a, b), Fast(a, b));
        }
    }

    [Fact]
    public void Matches_the_scalar_loop_near_the_limit()
    {
        var random = new Random(11);
        var (accepted, rejected) = (0, 0);
        for (var n = 0; n < 20_000; n++)
        {
            var a = Row(random);
            var b = Near(random, a);
            var expected = Reference(a, b);
            Assert.Equal(expected, Fast(a, b));
            if (expected)
            {
                accepted++;
            }
            else
            {
                rejected++;
            }
        }

        Assert.True(accepted > 1000 && rejected > 1000, $"{accepted} accepted, {rejected} rejected");
    }

    [Fact]
    public void Matches_the_scalar_loop_on_flat_rows_that_differ_in_level()
    {
        for (var level = 0; level < 40 * 16; level++)
        {
            var a = Enumerable.Repeat((ushort)1600, W).ToArray();
            var b = Enumerable.Repeat((ushort)(1600 + level), W).ToArray();
            Assert.Equal(Reference(a, b), Fast(a, b));
        }
    }

    [Fact]
    public void A_row_informs_exactly_when_the_float_test_says_so()
    {
        var random = new Random(3);
        var (yes, no) = (0, 0);
        for (var n = 0; n < 40_000; n++)
        {
            // Half the columns on each side of a level, apart by about twice the threshold's 8 grey levels.
            var level = random.Next(400, 3600);
            var apart = 128 + random.Next(-3, 4);
            var row = Enumerable.Range(0, W).Select(x => Clamped(level + (x % 2 == 0 ? apart : -apart) + random.Next(-1, 2))).ToArray();
            var expected = CreditDetector.InformsInFloats(row);
            Assert.Equal(expected, CreditDetector.Informs(row, row.Sum(v => v), (uint)row.Sum(v => (long)v * v)));
            (yes, no) = expected ? (yes + 1, no) : (yes, no + 1);
        }

        Assert.True(yes > 1000 && no > 1000, $"{yes} inform, {no} do not");
    }

    // The digest is what the comparison in floats, one pair at a time, printed for the same made-up chapters.
    [Fact]
    public void Finds_what_the_float_comparison_found() =>
        Assert.Equal("105B85DC84E40A51AE046554", CreditFuzz.Digest(300));
}
