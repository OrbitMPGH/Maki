using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Maki.Core.Text;

namespace Maki.Core.Scrobbling;

/// <summary>
/// Title/URL matching helpers for scrobbling: weblink id extraction and the strict
/// title-similarity check used to auto-accept search results.
/// </summary>
public static partial class ScrobbleMatching
{
    /// <summary>Minimum similarity (0-1) for a search result to be accepted without review.</summary>
    public const double MatchThreshold = 0.93;

    [GeneratedRegex(@"^/manga/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex AniListPath();

    [GeneratedRegex(@"^/manga/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MalPath();

    [GeneratedRegex(@"^/(?:series/|manga/)?(\d+)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MangaBakaPath();

    // The base36 slug form, which may be all digits. Legacy "/series.html?id=" links never match.
    [GeneratedRegex(@"^/series/([0-9a-z]+)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MangaUpdatesPath();

    private static readonly (string Service, string[] Hosts, Regex PathPattern)[] LinkPatterns =
    [
        ("anilist", ["anilist.co", "www.anilist.co"], AniListPath()),
        ("mal", ["myanimelist.net", "www.myanimelist.net"], MalPath()),
        ("mangabaka", ["mangabaka.org", "www.mangabaka.org", "mangabaka.dev", "www.mangabaka.dev"], MangaBakaPath()),
        ("mangaupdates", ["mangaupdates.com", "www.mangaupdates.com"], MangaUpdatesPath()),
    ];

    /// <summary>
    /// Extracts {service: id} from a list of URLs (first mention per service wins). These are Kavita
    /// web links (admin-edited, or ComicInfo's <c>Web</c> field in an imported archive) rather than
    /// remote input, but still not trustworthy enough to regex-match anywhere in the string: the host
    /// is checked exactly (with/without "www.") and the id only extracted from the expected path shape,
    /// so "anilist.co.evil.example/manga/1" or a mangadex link mentioning "mangabaka.org" in passing
    /// never yields an id for the wrong service.
    /// </summary>
    public static Dictionary<string, string> ParseWebLinks(IEnumerable<string> links)
    {
        var found = new Dictionary<string, string>();
        foreach (var url in links)
        {
            if (!TryParseHttpUri(url, out var uri))
            {
                continue;
            }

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

    /// <summary>
    /// Absolute http(s) parse, retrying with "https://" prepended when the text has no scheme at
    /// all - a user pasting "anilist.co/manga/123" into the match box is a bare host, not a
    /// relative URI, and should not be refused just because Kavita weblinks are always absolute.
    /// </summary>
    private static bool TryParseHttpUri(string url, out Uri uri)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out uri!) && uri.Scheme is "http" or "https")
        {
            return true;
        }

        if (!url.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate("https://" + url, UriKind.Absolute, out uri!) && uri.Scheme is "http" or "https")
        {
            return true;
        }

        uri = null!;
        return false;
    }

    [GeneratedRegex(@"[^\w\s]")]
    private static partial Regex NonWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>A sign that ends a title and makes it another work: "Citrus+", 不安の種＊, 呪術廻戦≡.</summary>
    [GeneratedRegex(@"[\w!?.)\]]\s*([+*≡])[\s!?.]*$")]
    private static partial Regex SequelSign();

    private const string PlusWord = "plus";

    /// <summary>
    /// Casefolds, strips Latin accents and punctuation, and writes Chinese in its Simplified form, so
    /// 名偵探柯南 compares equal to 名侦探柯南. A closing "+", "*" or "≡" stays as a word: "Citrus+" is
    /// not "Citrus". A closing "!!" does go, because sites leave it out of the same title all the time.
    /// </summary>
    public static string NormalizeTitle(string title)
    {
        var t = ChineseScript.ToSimplified(StripLatinAccents(title).Normalize(NormalizationForm.FormKC)).ToLowerInvariant();
        var sign = SequelSign().Match(t) is { Success: true } m ? m.Groups[1].Value : null;
        t = Whitespace().Replace(NonWord().Replace(t, " "), " ").Trim();
        return sign is null || t.Length == 0 ? t : $"{t} {(sign == "+" ? PlusWord : sign)}";
    }

    /// <summary>Whether one normalized title is the other plus the sign that names its sequel.</summary>
    private static bool DifferBySequelSign(string na, string nb)
    {
        var (shorter, longer) = na.Length < nb.Length ? (na, nb) : (nb, na);
        return longer.StartsWith(shorter, StringComparison.Ordinal) &&
               longer[shorter.Length..] is " " + PlusWord or " *" or " ≡";
    }

    /// <summary>
    /// The title as written, apart from case, width and spacing: what tells "Doubt!!" from "Doubt" when both
    /// turn up and <see cref="NormalizeTitle"/> reads them as one.
    /// </summary>
    public static bool SameAsWritten(string a, string b)
    {
        return string.Equals(Fold(a), Fold(b), StringComparison.OrdinalIgnoreCase);

        static string Fold(string title) => Whitespace().Replace(title.Normalize(NormalizationForm.FormKC), " ").Trim();
    }

    /// <summary>
    /// Drops accents and macrons from Latin letters so a macron title meets its plain romanization.
    /// Marks on other scripts stay: the kana voicing marks are what tell the voiced from the unvoiced.
    /// </summary>
    private static string StripLatinAccents(string title)
    {
        var decomposed = title.Normalize(NormalizationForm.FormD);
        var kept = new StringBuilder(decomposed.Length);
        var afterLatin = false;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                if (afterLatin)
                {
                    continue;
                }
            }
            else
            {
                afterLatin = IsLatinLetter(ch);
            }

            kept.Append(ch);
        }

        return kept.ToString();
    }

    private static bool IsLatinLetter(char ch) =>
        char.IsLetter(ch) && (ch < '\u0250' || ch is >= '\u1E00' and <= '\u1EFF');

    /// <summary>Normalized-title similarity in [0, 1] (Ratcliff/Obershelp, like Python's difflib).</summary>
    public static double TitleSimilarity(string a, string b)
    {
        var na = NormalizeTitle(a);
        var nb = NormalizeTitle(b);
        if (na.Length == 0 || nb.Length == 0)
        {
            return 0;
        }

        if (na == nb)
        {
            return 1;
        }

        return 2.0 * MatchingCharacters(na, 0, na.Length, nb, 0, nb.Length) / (na.Length + nb.Length);
    }

    /// <summary>
    /// Minimum fraction of the shorter title's words that must also appear in the longer
    /// title. Char-level similarity alone scores a shared prefix with a swapped last word
    /// ("Boy Meets Maria" vs "Boy Meets Girl") almost as high as a real subtitle variant
    /// ("Hajime no Ippo" vs "...: Fighting Spirit!") - the word set must actually be a
    /// subset (allowing for appended words), not just a substring match.
    /// </summary>
    private const double WordCoverageThreshold = 0.9;

    /// <summary>
    /// The score at which a title stands on its own. Below it (but still above the caller's
    /// threshold) a pair is only accepted when one title is the other plus a tail - see
    /// <see cref="ExtendsOrIsExtendedBy"/>.
    /// <para>
    /// The caller's threshold has to be low enough for subtitle variants ("Hajime no Ippo" against
    /// "Hajime no Ippo: Fighting Spirit!" scores 0.64), and everything that title covers a *fragment*
    /// of scores higher than that: "High School Boy" scores 0.65 against "She's Adopted a High School
    /// Boy!" and 0.71 against "Magic, High School, and a Boy", and word coverage cannot see the
    /// difference either, since it divides by the shorter title's word count and a short title
    /// contained in a longer one always covers itself completely. No threshold separates them because
    /// the wrong answers genuinely score higher than the right one. What separates them is shape.
    /// </para>
    /// </summary>
    private const double StandaloneThreshold = 0.85;

    /// <summary>
    /// Whether one normalized title is the other followed by more words - the shape a subtitle,
    /// edition or season suffix takes ("Hajime no Ippo" / "Hajime no Ippo Fighting Spirit").
    /// <para>
    /// Both directions count: our title is whichever of the two MangaBaka happens to hold, so the
    /// source is as likely to be listing the shorter form as the longer one. How far apart they may
    /// be is left to the score - "Naruto" extends to "Naruto Gaiden The Seventh Hokage" as well, and
    /// what rules that out is that it only scores 0.32.
    /// </para>
    /// <para>
    /// The boundary check is what makes this a rule about words rather than characters: without it
    /// "Blue Lock" would extend to "Blue Locker".
    /// </para>
    /// </summary>
    private static bool ExtendsOrIsExtendedBy(string a, string b) =>
        NormalizedExtendsOrIsExtendedBy(NormalizeTitle(a), NormalizeTitle(b));

    /// <summary><see cref="ExtendsOrIsExtendedBy"/> over titles already through <see cref="NormalizeTitle"/>.</summary>
    internal static bool NormalizedExtendsOrIsExtendedBy(string na, string nb)
    {
        if (na.Length == 0 || nb.Length == 0)
        {
            return false;
        }

        if (na == nb)
        {
            return true;
        }

        var (shorter, longer) = na.Length < nb.Length ? (na, nb) : (nb, na);
        return longer.StartsWith(shorter, StringComparison.Ordinal) && longer[shorter.Length] == ' ';
    }

    private static HashSet<string> Words(string title) =>
        [.. NormalizeTitle(title).Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    private static double WordCoverage(string a, string b)
    {
        var wa = Words(a);
        var wb = Words(b);
        if (wa.Count == 0 || wb.Count == 0)
        {
            return 0;
        }

        return (double)wa.Intersect(wb).Count() / Math.Min(wa.Count, wb.Count);
    }

    /// <summary>
    /// Picks the best-scoring candidate (max similarity over query titles × candidate
    /// titles), or null when nothing gets past the threshold, word-coverage and shape checks.
    /// </summary>
    public static ScrobbleCandidate? BestCandidate(
        string title, string? altTitle, IReadOnlyList<ScrobbleCandidate> candidates,
        double threshold = MatchThreshold) =>
        BestCandidate(altTitle is null ? new[] { title } : [title, altTitle], candidates, threshold);

    /// <summary>The same pick against any number of query titles, for a caller holding more than two.</summary>
    public static ScrobbleCandidate? BestCandidate(
        IReadOnlyList<string> queries, IReadOnlyList<ScrobbleCandidate> candidates,
        double threshold = MatchThreshold)
    {
        ScrobbleCandidate? best = null;
        var bestScore = 0.0;
        var bestWritten = false;
        foreach (var candidate in candidates)
        {
            var names = new[] { candidate.Title }.Concat(candidate.AltTitles).ToList();
            var score = names.Select(n => MatchScore(queries, n, threshold)).Max();
            if (score < bestScore || score == 0)
            {
                continue;
            }

            var written = score == 1 && names.Any(n => queries.Any(q => SameAsWritten(q, n)));
            if (score > bestScore || (best is { Novel: true } && !candidate.Novel) ||
                (written && !bestWritten && best?.Novel == candidate.Novel))
            {
                (best, bestScore, bestWritten) = (candidate, score, written);
            }
        }

        return bestScore >= threshold ? best : null;
    }

    /// <summary>
    /// The best similarity of <paramref name="name"/> to any of the queries that passes the threshold,
    /// word-coverage and shape checks, or 0 when none does. <see cref="BestCandidate(IReadOnlyList{string}, IReadOnlyList{ScrobbleCandidate}, double)"/>
    /// is the maximum of this over a candidate's names.
    /// </summary>
    public static double MatchScore(IReadOnlyList<string> queries, string name, double threshold = MatchThreshold)
    {
        // Never below what the caller asked for: a caller stricter than StandaloneThreshold (the
        // scrobbler is, at 0.93) gets its own threshold on both branches, so the relaxation is
        // invisible to it.
        var standalone = Math.Max(threshold, StandaloneThreshold);
        return queries
            .Select(q => Score(q, name))
            .DefaultIfEmpty(0)
            .Max();

        double Score(string query, string title)
        {
            var similarity = TitleSimilarity(query, title);
            if (similarity < 1 && DifferBySequelSign(NormalizeTitle(query), NormalizeTitle(title)))
            {
                return 0;
            }

            if (similarity < 1 && SameLettersSpacedDifferently(query, title))
            {
                return RespacedScore;
            }

            return similarity == 1 ||
                (similarity >= threshold && WordCoverage(query, title) >= WordCoverageThreshold &&
                 (similarity >= standalone || ExtendsOrIsExtendedBy(query, title)))
                ? similarity
                : 0;
        }
    }

    /// <summary>What a title spaced differently scores: just under the exact title, which wins when both turn up.</summary>
    private const double RespacedScore = 0.99;

    /// <summary>
    /// Whether two titles differ only in where their words break, as romaji often does from one site
    /// to the next ("Maji de Tsukiau 15-fun Mae" / "Maji de Tsukiau 15-funmae"). Word coverage would
    /// count "funmae" as a word the other title lacks.
    /// </summary>
    private static bool SameLettersSpacedDifferently(string a, string b)
    {
        var ca = NormalizeTitle(a).Replace(" ", "", StringComparison.Ordinal);
        return ca.Length > 0 && ca == NormalizeTitle(b).Replace(" ", "", StringComparison.Ordinal);
    }

    /// <summary>Ratcliff/Obershelp: longest common substring, then recurse on both flanks.</summary>
    private static int MatchingCharacters(string a, int aLo, int aHi, string b, int bLo, int bHi)
    {
        if (aLo >= aHi || bLo >= bHi)
        {
            return 0;
        }

        // Longest common substring within the ranges (DP over one row).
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
                    if (size > bestSize)
                    {
                        (bestI, bestJ, bestSize) = (i - size + 1, j - size + 1, size);
                    }
                }
                else
                {
                    row[j - bLo + 1] = 0;
                }

                prevDiag = current;
            }
        }

        if (bestSize == 0)
        {
            return 0;
        }

        return bestSize
               + MatchingCharacters(a, aLo, bestI, b, bLo, bestJ)
               + MatchingCharacters(a, bestI + bestSize, aHi, b, bestJ + bestSize, bHi);
    }
}
