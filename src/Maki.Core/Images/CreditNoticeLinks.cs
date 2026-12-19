namespace Maki.Core.Images;

public sealed record CreditLinkText(int Id, string? Text, IReadOnlyCollection<string> Titles);
public sealed record CreditLinkNode(IReadOnlyList<int> Notices, string? Anchor, bool Named);

// Links credit notices belonging to the same release group by TF-IDF cosine similarity over filtered 5-grams.
public static partial class CreditNoticeLinks
{
    public const int GramLength = 5;
    public const double LinkAt = 0.35;
    public const double JoinMean = 0.1;
    public const double NamedJoinMean = 0.2;
    private const double Kept = 0.1;

    [GeneratedRegex(
        @"originalstory|storyby|artby|originalwork|leadart|scriptwrit|lineart|backgroundart|colou?rist|adaptation|original:|studio|publish|allrights|copyright|©|illustrat|author:|artist:|writer:|planning|production",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex Official();

    // Generic scanlation terms cut from text rather than relying on corpus-size-sensitive IDF down-weighting.
    private static readonly string[] Generic =
    [
        .. new[]
        {
            "discord", "support", "translator", "typesetter", "quality", "proofreader", "cleaner", "redrawer", "translators", "server",
            "recruiting", "original", "patreon", "website", "translation", "translations", "typesetters", "redrawers", "release",
            "releases", "official", "mangadex", "looking", "available", "contact", "editors", "translated", "korean", "checker",
            "faster", "credits", "really", "continue", "manhwa", "proofreaders", "updates", "reading", "joinour", "interested",
            "thanks", "supportus", "experience", "typesetting", "editor", "ourwebsite", "cleaners", "qualitychecker", "ourdiscord",
            "supporting", "chapter", "chapters", "series", "please", "author",
        }.OrderByDescending(w => w.Length).ThenBy(w => w, StringComparer.Ordinal),
    ];

    private static readonly Regex GenericWords = new(string.Join('|', Generic), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    public sealed class Similarities
    {
        private readonly Dictionary<int, Dictionary<int, double>> _near;
        internal Similarities(Dictionary<int, Dictionary<int, double>> near) => _near = near;

        public double Of(int a, int b) => _near.TryGetValue(a, out var row) && row.TryGetValue(b, out var s) ? s : 0;

        internal IEnumerable<(int A, int B, double Similarity)> Each() =>
            _near.SelectMany(r => r.Value.Where(p => r.Key < p.Key).Select(p => (A: r.Key, B: p.Key, Similarity: p.Value)));

        public IEnumerable<(int A, int B, double Similarity)> Pairs(double from = 0) =>
            Each().Where(p => p.Similarity >= from).OrderByDescending(p => p.Similarity).ThenBy(p => p.A).ThenBy(p => p.B);
    }

    public static Similarities Measure(IEnumerable<CreditLinkText> notices)
    {
        // Id order keeps floating-point accumulation deterministic regardless of query order.
        var grams = notices
            .Where(n => !string.IsNullOrWhiteSpace(n.Text))
            .OrderBy(n => n.Id)
            .DistinctBy(n => n.Id)
            .Select(n => (n.Id, Counts: GramCodes(n.Text!, n.Titles)))
            .Where(n => n.Counts.Count > 0)
            .ToList();

        var df = new Dictionary<int, int>();
        foreach (var (_, counts) in grams)
            foreach (var g in counts.Keys)
                df[g] = df.GetValueOrDefault(g) + 1;

        var total = (double)grams.Count;
        var postings = new Dictionary<int, List<(int Row, double Weight)>>();
        var rows = new List<(int Id, List<(List<(int Row, double Weight)> Posting, double Weight)> Pieces)>();
        foreach (var (id, counts) in grams)
        {
            var weights = counts.Where(c => df[c.Key] > 1).Select(c => (c.Key, W: c.Value * Math.Log(total / df[c.Key]))).ToList();
            var norm = Math.Sqrt(weights.Sum(w => w.W * w.W));
            if (norm <= 0) continue;

            var pieces = new List<(List<(int Row, double Weight)>, double)>(weights.Count);
            foreach (var (gram, w) in weights)
            {
                if (!postings.TryGetValue(gram, out var list)) postings[gram] = list = [];
                list.Add((rows.Count, w / norm));
                pieces.Add((list, w / norm));
            }
            rows.Add((id, pieces));
        }

        var near = new Dictionary<int, Dictionary<int, double>>();
        var sums = new double[rows.Count];
        var touched = new List<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            foreach (var (posting, w) in rows[i].Pieces)
            {
                // Postings are appended in ascending row order; walk backwards while Row > i.
                for (var k = posting.Count - 1; k >= 0 && posting[k].Row > i; k--)
                {
                    var j = posting[k].Row;
                    if (sums[j] == 0) touched.Add(j);
                    sums[j] += w * posting[k].Weight;
                }
            }

            foreach (var j in touched)
            {
                if (sums[j] >= Kept)
                {
                    Row(rows[i].Id)[rows[j].Id] = sums[j];
                    Row(rows[j].Id)[rows[i].Id] = sums[j];
                }
                sums[j] = 0;
            }
            touched.Clear();
        }

        return new Similarities(near);

        Dictionary<int, double> Row(int id) => near.TryGetValue(id, out var row) ? row : near[id] = [];
    }

    public static IReadOnlyList<IReadOnlyList<int>> Join(IReadOnlyList<CreditLinkNode> nodes, Similarities similarities)
    {
        var parent = Enumerable.Range(0, nodes.Count).ToArray();
        var anchor = nodes.Select(n => n.Anchor).ToArray();
        var named = nodes.Select(n => n.Named).ToArray();
        var nodeOf = new Dictionary<int, int>();
        for (var i = 0; i < nodes.Count; i++)
            foreach (var id in nodes[i].Notices) nodeOf.TryAdd(id, i);

        var size = Enumerable.Range(0, nodes.Count).Select(i => nodes[i].Notices.Count(id => nodeOf[id] == i)).ToArray();
        // Maintains summed cross-bucket cosine so mean checks are O(1).
        var cross = new Dictionary<int, Dictionary<int, double>>();
        foreach (var (a, b, s) in similarities.Each())
            if (nodeOf.TryGetValue(a, out var na) && nodeOf.TryGetValue(b, out var nb) && na != nb)
            {
                Add(na, nb, s);
                Add(nb, na, s);
            }

        foreach (var (a, b, _) in similarities.Pairs(LinkAt))
        {
            if (!nodeOf.TryGetValue(a, out var na) || !nodeOf.TryGetValue(b, out var nb)) continue;
            var (ra, rb) = (Find(na), Find(nb));
            if (ra == rb || (anchor[ra] is { } x && anchor[rb] is { } y && x != y)) continue;

            var between = cross.TryGetValue(ra, out var row) ? row.GetValueOrDefault(rb) : 0;
            if (between / ((double)size[ra] * size[rb]) < (named[ra] && named[rb] ? NamedJoinMean : JoinMean)) continue;

            var (small, large) = size[ra] <= size[rb] ? (ra, rb) : (rb, ra);
            parent[small] = large;
            anchor[large] ??= anchor[small];
            named[large] |= named[small];
            size[large] += size[small];
            if (cross.Remove(small, out var moved))
            {
                foreach (var (other, sum) in moved)
                {
                    cross[other].Remove(small);
                    if (other != large) { Add(large, other, sum); Add(other, large, sum); }
                }
            }
        }

        return Enumerable.Range(0, nodes.Count)
            .GroupBy(Find)
            .OrderBy(g => g.Min())
            .Select(g => (IReadOnlyList<int>)g.Order().ToList())
            .ToList();

        void Add(int from, int to, double s)
        {
            if (!cross.TryGetValue(from, out var row)) cross[from] = row = [];
            row[to] = row.GetValueOrDefault(to) + s;
        }

        int Find(int i)
        {
            while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; }
            return i;
        }
    }

    public static Dictionary<string, int> Grams(string text, IEnumerable<string> titles)
    {
        var skip = new HashSet<string>(StringComparer.Ordinal);
        foreach (var title in titles)
        {
            var key = CreditGroupName.Key(title);
            for (var i = 0; i + GramLength <= key.Length; i++) skip.Add(key.Substring(i, GramLength));
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in text.Split(" | "))
        {
            var key = CreditGroupName.Key(line);
            if (IsOfficial(line) || IsOfficial(key)) continue;
            foreach (var piece in Pieces(key))
                for (var i = 0; i + GramLength <= piece.Length; i++)
                {
                    var gram = piece.Substring(i, GramLength);
                    if (!skip.Contains(gram)) counts[gram] = counts.GetValueOrDefault(gram) + 1;
                }
        }
        return counts;
    }

    // CreditGroupName.Key emits only '0'..'9' and 'a'..'z' (36 symbols), packing 5 chars bijectively into 30 bits.
    private static int PackGram(string s, int start)
    {
        var code = 0;
        for (var k = 0; k < GramLength; k++)
        {
            var c = s[start + k];
            code = (code << 6) | (c >= 'a' ? c - 'a' + 10 : c - '0');
        }
        return code;
    }

    private static Dictionary<int, int> GramCodes(string text, IEnumerable<string> titles)
    {
        var skip = new HashSet<int>();
        foreach (var title in titles)
        {
            var key = CreditGroupName.Key(title);
            for (var i = 0; i + GramLength <= key.Length; i++) skip.Add(PackGram(key, i));
        }

        var counts = new Dictionary<int, int>();
        foreach (var line in text.Split(" | "))
        {
            var key = CreditGroupName.Key(line);
            if (IsOfficial(line) || IsOfficial(key)) continue;
            foreach (var piece in Pieces(key))
                for (var i = 0; i + GramLength <= piece.Length; i++)
                {
                    var gram = PackGram(piece, i);
                    if (!skip.Contains(gram)) counts[gram] = counts.GetValueOrDefault(gram) + 1;
                }
        }
        return counts;
    }

    private static string[] Pieces(string key)
    {
        try { return GenericWords.Split(key); }
        catch (RegexMatchTimeoutException) { return [key]; }
    }

    private static bool IsOfficial(string line)
    {
        try { return Official().IsMatch(line); }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
