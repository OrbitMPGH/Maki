using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

public record RecapEnd(int Page, double Offset);
public sealed record GreyPage(byte[] Pixels, int Height);

// Finds webtoon recaps by chaining matching paired rows across stacked 64-column greyscale strips via DP.
public static class RecapDetector
{
    public const int Width = 64;
    public const int HeadPages = 15;
    public const int TailPages = 20;

    private const int StartPages = 3;
    private const float MatchTolerance = 12f;
    private const float InfoSpread = 8f;
    private const int MaxHits = 8;
    private const int GapHere = 160;
    private const int GapThere = 320;
    private const int SkipInfo = 10;
    private const int Backtrack = 4;
    private const int IslandGap = 16;
    private const int IslandMin = 10;
    private const int LeadMin = 5;
    private const int MinScore = 20;

    public static GreyPage Shrink(byte[] image)
    {
        using var thumb = ImageCodec.Thumbnail(image, Width, 10_000_000, Enums.Size.Both);
        return ShrinkThumb(thumb);
    }

    public static GreyPage Shrink(Stream image)
    {
        using var thumb = ImageCodec.ThumbnailLoaded(image, Width, 10_000_000, Enums.Size.Both);
        try
        {
            var result = ShrinkThumb(thumb.Image);
            thumb.ThrowIfReadFailed();
            return result;
        }
        catch { thumb.ThrowIfReadFailed(); throw; }
    }

    private static GreyPage ShrinkThumb(VipsImage thumb)
    {
        using var srgb = thumb.Colourspace(Enums.Interpretation.Srgb);
        using var grey = srgb.Colourspace(Enums.Interpretation.Bw);
        using var flat = grey.HasAlpha() ? grey.Flatten(background: [255]) : grey.Copy();
        using var exact = flat.Width == Width ? flat.Copy() : flat.Resize((double)Width / flat.Width, vscale: 1.0);
        using var band = exact.Bands > 1 ? exact.ExtractBand(0) : exact.Copy();
        using var bytes = band.Cast(Enums.BandFormat.Uchar);
        return new GreyPage(bytes.WriteToMemory<byte>(), bytes.Height);
    }

    public static RecapEnd? Find(IReadOnlyList<GreyPage?> head, IReadOnlyList<GreyPage?> tail)
    {
        var a = Strip.Of(head);
        var b = Strip.Of(tail);
        if (a.Count == 0 || b.Count == 0) return null;

        var anchors = Anchors(a, b, out var okBefore);
        var startLimit = a.PageStart(Math.Min(StartPages, head.Count)) / 2;
        if (LongestChain(anchors, okBefore, startLimit) is not int last) return null;

        var row = last * 2 + 2;
        if (row >= a.FullRows) return null;

        var page = a.PageOf(row);
        return new RecapEnd(page, Math.Round((double)(row - a.PageStart(page)) / a.PageRows(page), 4));
    }

    private static List<(int I, int J)> Anchors(Strip a, Strip b, out int[] okBefore)
    {
        var anchors = new List<(int, int)>();
        okBefore = new int[a.Count + 1];
        var hits = new List<int>(MaxHits + 1);
        const float limit = MatchTolerance * Width;

        for (var i = 0; i < a.Count; i++)
        {
            okBefore[i + 1] = okBefore[i];
            if (a.Spread(i) <= InfoSpread) continue;

            hits.Clear();
            var row = a.Row(i);
            for (var j = 0; j < b.Count && hits.Count <= MaxHits; j++)
            {
                var other = b.Row(j);
                var sum = 0f;
                for (var x = 0; x < Width && sum < limit; x++) sum += MathF.Abs(row[x] - other[x]);
                if (sum < limit) hits.Add(j);
            }

            if (hits.Count is 0 or > MaxHits) continue;
            okBefore[i + 1]++;
            foreach (var j in hits) anchors.Add((i, j));
        }
        return anchors;
    }

    private static int? LongestChain(List<(int I, int J)> anchors, int[] okBefore, int startLimit)
    {
        var score = new int[anchors.Count];
        var previous = new int[anchors.Count];
        var best = -1;

        for (var n = 0; n < anchors.Count; n++)
        {
            var (i, j) = anchors[n];
            var current = i <= startLimit ? 1 : int.MinValue / 2;
            var from = -1;
            for (var m = n - 1; m >= 0; m--)
            {
                var (pi, pj) = anchors[m];
                if (i - pi > GapHere) break;
                if (pi >= i || pj >= j || j - pj > GapThere) continue;
                if (j - i - (pj - pi) < -Backtrack || okBefore[i] - okBefore[pi + 1] > SkipInfo) continue;
                if (score[m] + 1 > current) { current = score[m] + 1; from = m; }
            }

            score[n] = current;
            previous[n] = from;
            if (best < 0 || current > score[best] || (current == score[best] && i > anchors[best].I)) best = n;
        }

        if (best < 0 || score[best] < MinScore) return null;

        var path = new List<int>();
        for (var n = best; n >= 0; n = previous[n]) path.Add(anchors[n].I);
        path.Reverse();

        var islands = new List<List<int>> { new() { path[0] } };
        foreach (var i in path.Skip(1))
        {
            if (i - islands[^1][^1] > IslandGap) islands.Add([i]);
            else islands[^1].Add(i);
        }

        while (islands.Count > 1 && islands[^1].Count < IslandMin) islands.RemoveAt(islands.Count - 1);
        while (islands.Count > 1 && islands[0].Count < LeadMin) islands.RemoveAt(0);
        return islands[0][0] > startLimit || islands.Sum(island => island.Count) < MinScore ? null : islands[^1][^1];
    }

    // Stacked strip with rows averaged in pairs to blur away 1-row re-slicing offsets.
    private sealed class Strip(float[] rows, float[] spread, int[] pageOfRow, int[] pageStart, int fullRows)
    {
        public int Count => spread.Length;
        public int FullRows => fullRows;
        public ReadOnlySpan<float> Row(int i) => rows.AsSpan(i * Width, Width);
        public float Spread(int i) => spread[i];
        public int PageOf(int fullRow) => pageOfRow[fullRow];
        public int PageStart(int page) => pageStart[page];
        public int PageRows(int page) => pageStart[page + 1] - pageStart[page];

        public static Strip Of(IReadOnlyList<GreyPage?> pages)
        {
            var pageStart = new int[pages.Count + 1];
            for (var p = 0; p < pages.Count; p++) pageStart[p + 1] = pageStart[p] + (pages[p]?.Height ?? 0);

            var fullRows = pageStart[^1];
            var pageOfRow = new int[fullRows];
            var full = new byte[fullRows * Width];
            for (var p = 0; p < pages.Count; p++)
            {
                if (pages[p] is not { } page) continue;
                Array.Fill(pageOfRow, p, pageStart[p], page.Height);
                page.Pixels.AsSpan(0, page.Height * Width).CopyTo(full.AsSpan(pageStart[p] * Width));
            }

            var count = fullRows / 2;
            var rows = new float[count * Width];
            var spread = new float[count];
            for (var i = 0; i < count; i++)
            {
                var top = 2 * i * Width;
                float sum = 0f, squares = 0f;
                for (var x = 0; x < Width; x++)
                {
                    var value = (full[top + x] + full[top + Width + x]) / 2f;
                    rows[i * Width + x] = value;
                    sum += value;
                    squares += value * value;
                }
                var mean = sum / Width;
                spread[i] = MathF.Sqrt(MathF.Max(0, squares / Width - mean * mean));
            }
            return new Strip(rows, spread, pageOfRow, pageStart, fullRows);
        }
    }
}
