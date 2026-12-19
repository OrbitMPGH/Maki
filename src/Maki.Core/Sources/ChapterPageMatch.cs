using System.Buffers.Binary;
using System.Numerics;

namespace Maki.Core.Sources;

public enum PageMatchVerdict { Match, Differ, Unsure }

public sealed record PageMatchResult(PageMatchVerdict Verdict, IReadOnlyList<double> Shares, double Cover);

// Aligns part uploads against a whole upload using perceptual page hashes or strip hashes in reading order.
public static class ChapterPageMatch
{
    public const int MaxDistance = 10;
    public const double MinShare = 0.5;
    public const double MinCover = 0.5;
    public const int MinPages = 3;
    public const int StripMaxDistance = 12;
    public const int MinWindows = 12;

    private const int FlatBits = 10;
    private const int MaxGap = 4;
    private const double MaxGapShare = 0.25;
    private const int HexDigits = 16;
    private const int MaxWindowGap = 92;
    // Cap sparse alignment pairs so repetitive screentone strips return Unsure rather than OOMing.
    private const int MaxSparseNodes = 4_000_000;
    private const int StripVerdictsKept = 4096;

    private sealed record Rules(int MaxDistance, int MinUnits, int MaxGap, bool Sparse);
    private static readonly Rules PageRules = new(MaxDistance, MinPages, MaxGap, Sparse: false);
    private static readonly Rules StripRules = new(StripMaxDistance, MinWindows, MaxWindowGap, Sparse: true);
    private static readonly ConcurrentDictionary<string, PageMatchResult> StripVerdicts = new(StringComparer.Ordinal);

    public static PageMatchResult Compare(IReadOnlyList<ulong> whole, IReadOnlyList<IReadOnlyList<ulong>> parts) =>
        Compare(whole, parts, PageRules);

    public static PageMatchResult CompareStrips(IReadOnlyList<ulong> whole, IReadOnlyList<IReadOnlyList<ulong>> parts)
    {
        var key = StripKey(whole, parts);
        if (StripVerdicts.TryGetValue(key, out var known)) return known;

        var result = Compare(whole, parts, StripRules);
        if (StripVerdicts.Count >= StripVerdictsKept) StripVerdicts.Clear();
        StripVerdicts[key] = result;
        return result;
    }

    private static string StripKey(IReadOnlyList<ulong> whole, IReadOnlyList<IReadOnlyList<ulong>> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var strip in parts.Prepend(whole))
        {
            hash.AppendData(BitConverter.GetBytes(strip.Count));
            hash.AppendData(MemoryMarshal.AsBytes<ulong>([.. strip]));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static PageMatchResult Compare(IReadOnlyList<ulong> whole, IReadOnlyList<IReadOnlyList<ulong>> parts, Rules rules)
    {
        var sequence = new List<(int Part, ulong Hash)>();
        var counts = new int[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            foreach (var hash in parts[i].Where(Detailed))
            {
                sequence.Add((i, hash));
                counts[i]++;
            }
        }

        var wholePages = whole.Where(Detailed).ToArray();
        if (parts.Count == 0 || counts.Min() < rules.MinUnits || wholePages.Length < rules.MinUnits)
            return new PageMatchResult(PageMatchVerdict.Unsure, [], 0);

        var hashes = sequence.Select(s => s.Hash).ToArray();
        var matched = rules.Sparse
            ? AlignSparse(hashes, wholePages, rules.MaxDistance)
            : Align(hashes, wholePages, rules.MaxDistance);
        if (matched is null) return new PageMatchResult(PageMatchVerdict.Unsure, [], 0);

        var hits = new int[parts.Count];
        var gaps = new int[parts.Count];
        var run = new int[parts.Count];
        for (var i = 0; i < sequence.Count; i++)
        {
            var part = sequence[i].Part;
            if (matched[i]) { hits[part]++; run[part] = 0; }
            else gaps[part] = Math.Max(gaps[part], ++run[part]);
        }

        var shares = hits.Select((h, i) => (double)h / counts[i]).ToList();
        var cover = (double)hits.Sum() / wholePages.Length;
        var match = cover >= MinCover && shares.All(s => s >= MinShare) &&
                    gaps.Select((g, i) => g <= Math.Max(rules.MaxGap, MaxGapShare * counts[i])).All(ok => ok);
        return new PageMatchResult(match ? PageMatchVerdict.Match : PageMatchVerdict.Differ, shares, cover);
    }

    private static bool[] Align(ulong[] parts, ulong[] whole, int maxDistance)
    {
        int n = parts.Length, m = whole.Length;
        var best = new int[n + 1, m + 1];
        for (var a = n - 1; a >= 0; a--)
        {
            for (var b = m - 1; b >= 0; b--)
            {
                var value = Math.Max(best[a + 1, b], best[a, b + 1]);
                if (Same(parts[a], whole[b], maxDistance)) value = Math.Max(value, best[a + 1, b + 1] + 1);
                best[a, b] = value;
            }
        }

        var matched = new bool[n];
        for (int i = 0, j = 0; i < n && j < m;)
        {
            if (Same(parts[i], whole[j], maxDistance) && best[i, j] == best[i + 1, j + 1] + 1)
            {
                matched[i++] = true;
                j++;
            }
            else if (best[i + 1, j] >= best[i, j + 1]) i++;
            else j++;
        }

        return matched;
    }

    // Hunt-Szymanski sparse LCS for long webtoon strips where a dense N*M DP table would not fit.
    private static bool[]? AlignSparse(ulong[] parts, ulong[] whole, int maxDistance)
    {
        var ends = new List<int>();
        var tails = new List<int>();
        var nodes = new List<(int A, int Parent)>();
        var matches = new List<int>();
        for (var a = 0; a < parts.Length; a++)
        {
            matches.Clear();
            for (var b = 0; b < whole.Length; b++)
                if (Same(parts[a], whole[b], maxDistance)) matches.Add(b);

            for (var k = matches.Count - 1; k >= 0; k--)
            {
                var b = matches[k];
                var at = ends.BinarySearch(b);
                if (at >= 0) continue;

                at = ~at;
                if (nodes.Count >= MaxSparseNodes) return null;

                nodes.Add((a, at > 0 ? tails[at - 1] : -1));
                if (at == ends.Count) { ends.Add(b); tails.Add(nodes.Count - 1); }
                else { ends[at] = b; tails[at] = nodes.Count - 1; }
            }
        }

        var matched = new bool[parts.Length];
        for (var node = tails.Count > 0 ? tails[^1] : -1; node >= 0; node = nodes[node].Parent)
            matched[nodes[node].A] = true;
        return matched;
    }

    private static bool Same(ulong a, ulong b, int maxDistance) => BitOperations.PopCount(a ^ b) <= maxDistance;
    private static bool Detailed(ulong hash) => BitOperations.PopCount(hash) is >= FlatBits and <= 64 - FlatBits;

    public static string FormatStrip(IReadOnlyCollection<ulong> windows)
    {
        var bytes = new byte[windows.Count * sizeof(ulong)];
        var i = 0;
        foreach (var window in windows)
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i++ * sizeof(ulong)), window);
        return Convert.ToBase64String(bytes);
    }

    public static IReadOnlyList<ulong>? ParseStrip(string? stored)
    {
        if (stored is null) return null;
        if (stored.Length == 0) return [];

        byte[] bytes;
        try { bytes = Convert.FromBase64String(stored); }
        catch (FormatException) { return null; }

        if (bytes.Length % sizeof(ulong) != 0) return null;
        var windows = new ulong[bytes.Length / sizeof(ulong)];
        for (var i = 0; i < windows.Length; i++)
            windows[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong)));
        return windows;
    }

    public static string Format(IEnumerable<ulong> hashes) =>
        string.Concat(hashes.Select(h => h.ToString("x16", CultureInfo.InvariantCulture)));

    public static IReadOnlyList<ulong>? Parse(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || stored.Length % HexDigits != 0) return null;
        var hashes = new ulong[stored.Length / HexDigits];
        for (var i = 0; i < hashes.Length; i++)
            if (!ulong.TryParse(stored.AsSpan(i * HexDigits, HexDigits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out hashes[i]))
                return null;
        return hashes;
    }
}
