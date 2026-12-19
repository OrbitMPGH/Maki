using Maki.Core.Text;

namespace Maki.Core.Scrobbling;

public static partial class ScrobbleMatching
{
    public const double MatchThreshold = 0.93;
    private const double WordCoverageThreshold = 0.9;
    private const double StandaloneThreshold = 0.85;

    [GeneratedRegex(@"^/manga/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex AniListPath();

    [GeneratedRegex(@"^/manga/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MalPath();

    [GeneratedRegex(@"^/(?:series/|manga/)?(\d+)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MangaBakaPath();

    // Base36 slug only; legacy "/series.html?id=" links never match.
    [GeneratedRegex(@"^/series/([0-9a-z]+)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MangaUpdatesPath();

    [GeneratedRegex(@"[^\w\s]")]
    private static partial Regex NonWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static readonly (string Service, string[] Hosts, Regex PathPattern)[] LinkPatterns =
    [
        ("anilist", ["anilist.co", "www.anilist.co"], AniListPath()),
        ("mal", ["myanimelist.net", "www.myanimelist.net"], MalPath()),
        ("mangabaka", ["mangabaka.org", "www.mangabaka.org", "mangabaka.dev", "www.mangabaka.dev"], MangaBakaPath()),
        ("mangaupdates", ["mangaupdates.com", "www.mangaupdates.com"], MangaUpdatesPath()),
    ];

    public static Dictionary<string, string> ParseWebLinks(IEnumerable<string> links)
    {
        var found = new Dictionary<string, string>();
        foreach (var url in links)
        {
            if (!TryParseHttpUri(url, out var uri)) continue;
            foreach (var (service, hosts, pathPattern) in LinkPatterns)
            {
                if (!found.ContainsKey(service) &&
                    hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase) &&
                    pathPattern.Match(uri.AbsolutePath) is { Success: true } m)
                {
                    found[service] = m.Groups[1].Value.ToLowerInvariant();
                }
            }
        }

        return found;
    }

    private static bool TryParseHttpUri(string url, out Uri uri)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out uri!) && uri.Scheme is "http" or "https") return true;
        if (!url.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate("https://" + url, UriKind.Absolute, out uri!) && uri.Scheme is "http" or "https")
            return true;
        uri = null!;
        return false;
    }

    public static string NormalizeTitle(string title)
    {
        var t = ChineseScript.ToSimplified(StripLatinAccents(title).Normalize(NormalizationForm.FormKC)).ToLowerInvariant();
        return Whitespace().Replace(NonWord().Replace(t, " "), " ").Trim();
    }

    // Strip accents/macrons on Latin letters only; keep kana voicing marks intact.
    private static string StripLatinAccents(string title)
    {
        var decomposed = title.Normalize(NormalizationForm.FormD);
        var kept = new StringBuilder(decomposed.Length);
        var afterLatin = false;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                if (afterLatin) continue;
            }
            else
            {
                afterLatin = char.IsLetter(ch) && (ch < '\u0250' || ch is >= '\u1E00' and <= '\u1EFF');
            }

            kept.Append(ch);
        }

        return kept.ToString();
    }

    public static double TitleSimilarity(string a, string b)
    {
        var na = NormalizeTitle(a);
        var nb = NormalizeTitle(b);
        if (na.Length == 0 || nb.Length == 0) return 0;
        if (na == nb) return 1;
        return 2.0 * MatchingCharacters(na, 0, na.Length, nb, 0, nb.Length) / (na.Length + nb.Length);
    }

    private static bool ExtendsOrIsExtendedBy(string a, string b) =>
        NormalizedExtendsOrIsExtendedBy(NormalizeTitle(a), NormalizeTitle(b));

    internal static bool NormalizedExtendsOrIsExtendedBy(string na, string nb)
    {
        if (na.Length == 0 || nb.Length == 0) return false;
        if (na == nb) return true;
        var (shorter, longer) = na.Length < nb.Length ? (na, nb) : (nb, na);
        return longer.StartsWith(shorter, StringComparison.Ordinal) && longer[shorter.Length] == ' ';
    }

    private static HashSet<string> Words(string title) =>
        [.. NormalizeTitle(title).Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    private static double WordCoverage(string a, string b)
    {
        var wa = Words(a);
        var wb = Words(b);
        return wa.Count == 0 || wb.Count == 0
            ? 0
            : (double)wa.Intersect(wb).Count() / Math.Min(wa.Count, wb.Count);
    }

    public static ScrobbleCandidate? BestCandidate(
        string title, string? altTitle, IReadOnlyList<ScrobbleCandidate> candidates,
        double threshold = MatchThreshold) =>
        BestCandidate(altTitle is null ? new[] { title } : [title, altTitle], candidates, threshold);

    public static ScrobbleCandidate? BestCandidate(
        IReadOnlyList<string> queries, IReadOnlyList<ScrobbleCandidate> candidates,
        double threshold = MatchThreshold)
    {
        ScrobbleCandidate? best = null;
        var bestScore = 0.0;
        foreach (var candidate in candidates)
        {
            var score = new[] { candidate.Title }.Concat(candidate.AltTitles)
                .Select(n => MatchScore(queries, n, threshold))
                .Max();
            if (score > bestScore || (score == bestScore && best is { Novel: true } && !candidate.Novel))
                (best, bestScore) = (candidate, score);
        }

        return bestScore >= threshold ? best : null;
    }

    public static double MatchScore(IReadOnlyList<string> queries, string name, double threshold = MatchThreshold)
    {
        var standalone = Math.Max(threshold, StandaloneThreshold);
        return queries
            .Select(q => (Score: TitleSimilarity(q, name), Q: q))
            .Where(pair => pair.Score >= threshold && WordCoverage(pair.Q, name) >= WordCoverageThreshold)
            .Where(pair => pair.Score >= standalone || ExtendsOrIsExtendedBy(pair.Q, name))
            .Select(pair => pair.Score)
            .DefaultIfEmpty(0)
            .Max();
    }

    // Ratcliff/Obershelp: longest common substring, then recurse on both flanks.
    private static int MatchingCharacters(string a, int aLo, int aHi, string b, int bLo, int bHi)
    {
        if (aLo >= aHi || bLo >= bHi) return 0;

        int bestI = aLo, bestJ = bLo, bestSize = 0;
        var row = new int[bHi - bLo + 1];
        for (var i = aLo; i < aHi; i++)
        {
            var prevDiag = 0;
            for (var j = bLo; j < bHi; j++)
            {
                var current = row[j - bLo + 1];
                if (a[i] == b[j])
                {
                    var size = prevDiag + 1;
                    row[j - bLo + 1] = size;
                    if (size > bestSize) (bestI, bestJ, bestSize) = (i - size + 1, j - size + 1, size);
                }
                else
                {
                    row[j - bLo + 1] = 0;
                }
                prevDiag = current;
            }
        }

        return bestSize == 0
            ? 0
            : bestSize
              + MatchingCharacters(a, aLo, bestI, b, bLo, bestJ)
              + MatchingCharacters(a, bestI + bestSize, aHi, b, bestJ + bestSize, bHi);
    }
}
