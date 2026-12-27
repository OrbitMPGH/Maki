using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Maki.Core.Images;

namespace Maki.Core.Tests;

/// <summary>
/// Made-up chapters for <see cref="CreditDetector.Candidates"/>: story art, blank bands, and notices pasted
/// at one edge of several chapters a few pixels off, blurred, cut or under noise, copies of the whole chapter,
/// and edges too short to pair.
/// </summary>
internal static class CreditFuzz
{
    private const int W = CreditDetector.Width;

    public static string Digest(int cases)
    {
        var chapters = ParallelEnumerable.Range(0, cases).AsOrdered().WithDegreeOfParallelism(2).Select(Describe);
        var text = new StringBuilder();
        foreach (var chapter in chapters)
        {
            text.Append(chapter).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..24];
    }

    public static string Describe(int seed)
    {
        var random = new Random(seed);
        var notices = Enumerable.Range(0, 2).Select(_ => Art(random, random.Next(16, 260), random.Next(4) == 0 ? 6 : 40)).ToArray();
        var chapters = Enumerable.Range(0, random.Next(3, 8)).Select(_ => new CreditDetector.Edges(
            Side(random, notices[0], tail: false), Side(random, notices[1], tail: true))).ToList();
        if (random.Next(4) == 0)
        {
            chapters[^1] = chapters[0];
        }

        var found = CreditDetector.Candidates(random.Next(5, 40), chapters[0], chapters[1..]);
        var bank = CreditDetector.BankCandidates(20, chapters[0], chapters[1].Tail, tail: true);
        return $"{seed} {List(found.Head)} {List(found.Tail)} {List(bank)}";
    }

    private static string List(IReadOnlyList<CreditCandidate> edge) =>
        edge.Count == 0 ? "-" : string.Join(',', edge.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Page}:{c.Share:R}:{c.Colour}")));

    private static CreditDetector.Edge Side(Random random, byte[] notice, bool tail)
    {
        var pages = new List<CreditPage?>();
        var count = random.Next(1, 5);
        for (var p = 0; p < count; p++)
        {
            pages.Add(random.Next(30) == 0 ? null : Page(p == 0 && random.Next(5) > 0 ? Joined(random, notice, tail) : Art(random, random.Next(3, 400), 40), random));
        }

        return CreditDetector.Edge.Of(pages, tail);
    }

    private static byte[] Joined(Random random, byte[] notice, bool tail)
    {
        var rows = notice.Length / W;
        var skip = random.Next(3) == 0 ? random.Next(0, Math.Min(4, rows)) : 0;
        var across = random.Next(-1, 2);
        var noise = random.Next(0, 3) * 7;
        var moved = new byte[(rows - skip) * W];
        for (var i = 0; i < moved.Length; i++)
        {
            var x = Math.Clamp(i % W + across, 0, W - 1);
            moved[i] = (byte)Math.Clamp(notice[(i / W + skip) * W + x] + random.Next(-noise, noise + 1), 0, 255);
        }

        var story = random.Next(3) == 0 ? [] : Art(random, random.Next(2, 300), 40);
        return tail ? [.. story, .. moved] : [.. moved, .. story];
    }

    /// <summary>Rows of a few wandering levels, with blank bands between them.</summary>
    private static byte[] Art(Random random, int rows, int contrast)
    {
        var pixels = new byte[rows * W];
        for (var y = 0; y < rows;)
        {
            var band = Math.Min(rows - y, random.Next(1, 24));
            var level = random.Next(0, 256);
            var blank = random.Next(4) == 0;
            var steps = Enumerable.Range(0, 9).Select(_ => random.Next(-contrast * 2, contrast * 2 + 1)).ToArray();
            for (var end = y + band; y < end; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    pixels[y * W + x] = (byte)Math.Clamp(blank ? level : level + steps[x / 8] + (y * 7 + x * 3) % (contrast / 2 + 1), 0, 255);
                }
            }
        }

        return pixels;
    }

    private static CreditPage Page(byte[] pixels, Random random)
    {
        var height = pixels.Length / W;
        var (colour, white) = (new byte[height], new byte[height]);
        random.NextBytes(colour);
        for (var y = 0; y < height; y++)
        {
            colour[y] = (byte)(colour[y] % 5);
            var row = pixels.AsSpan(y * W, W);
            var w = 0;
            for (var x = 0; x < W; x++)
            {
                if (row[x] > 235)
                {
                    w++;
                }
            }

            white[y] = (byte)w;
        }

        return new CreditPage(new GreyPage(pixels, height), colour, white);
    }
}
