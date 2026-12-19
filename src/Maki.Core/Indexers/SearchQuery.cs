namespace Maki.Core.Indexers;

public static class SearchQuery
{
    private const int MinFallbackLength = 3;
    private static readonly string[] SubtitleSeparators = [":", " - ", "~"];

    public static IEnumerable<string> Candidates(string title)
    {
        var normalized = NormalizePunctuation(title);
        yield return normalized;

        var cut = SubtitleSeparators
            .Select(s => normalized.IndexOf(s, StringComparison.Ordinal))
            .Where(i => i > 0)
            .DefaultIfEmpty(-1)
            .Min();
        if (cut > 0)
        {
            var main = normalized[..cut].Trim();
            if (main.Length >= 2 && !main.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                yield return main;
        }
    }

    public static IReadOnlyList<string> WithFallbacks(
        string title, string? originalTitle, IEnumerable<LocalizedTitle> altTitles, int maxExtra = 3)
    {
        var queries = Candidates(title).ToList();
        var seen = new HashSet<string>(queries, StringComparer.OrdinalIgnoreCase);

        List<LocalizedTitle> pool = string.IsNullOrWhiteSpace(originalTitle)
            ? [.. altTitles]
            : [new(originalTitle, null), .. altTitles];

        queries.AddRange(pool
            .Where(t => !string.IsNullOrWhiteSpace(t.Title))
            .Select(t => (Query: NormalizePunctuation(t.Title), Rank: Rank(t)))
            .Where(t => t.Query.Length >= MinFallbackLength)
            .OrderBy(t => t.Rank)
            .Select(t => t.Query)
            .Where(seen.Add)
            .Take(maxExtra));

        // Original title always gets a dedicated fallback after extras since native-language releases use it.
        if (!string.IsNullOrWhiteSpace(originalTitle))
        {
            var original = NormalizePunctuation(originalTitle);
            if (original.Length >= MinFallbackLength && seen.Add(original))
                queries.Add(original);
        }
        return queries;
    }

    private static int Rank(LocalizedTitle t) =>
        LocalizedTitle.Matches(t.Language, "en") ? 0
        : t.Language?.EndsWith("-Latn", StringComparison.OrdinalIgnoreCase) == true ? 1
        : t.Title.All(c => c < 'ɐ') ? 2 : 3;

    private static string NormalizePunctuation(string title) => string.Join(' ',
        title
            .Replace('\u2018', '\'').Replace('\u2019', '\'')
            .Replace('\u201C', '"').Replace('\u201D', '"')
            .Replace('\u2013', '-').Replace('\u2014', '-')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
