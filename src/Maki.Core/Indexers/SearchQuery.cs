namespace Maki.Core.Indexers;

public static class SearchQuery {
    const int MinFallbackLength = 3;
    static readonly string[] SubtitleSeparators = [":", " - ", "~"];
    public static IEnumerable<string> Candidates(string title) {
        var normalized = NormalizePunctuation(title);
        yield return normalized;
        var cut = SubtitleSeparators.Select(s => normalized.IndexOf(s, Ordinal)).Where(i => i > 0)
            .DefaultIfEmpty(-1)
            .Min();
        if (cut > 0) {
            var main = normalized[..cut].Trim();
            if (main.Length >= 2 && !main.Equals(normalized, OrdinalIgnoreCase)) yield return main;
        }
    }

    public static IReadOnlyList<string> WithFallbacks(string title, string? originalTitle, IEnumerable<LocalizedTitle> altTitles, int maxExtra = 3) {
        var queries = Candidates(title).ToList();
        var seen = new HashSet<string>(queries, OrdIgnoreCase);
        List<LocalizedTitle> pool = Blank(originalTitle) ? [.. altTitles] : [new(originalTitle, null), .. altTitles];
        queries.AddRange(
        pool.Where(t => !Blank(t.Title)).Select(t => (Query: NormalizePunctuation(t.Title), Rank: Rank(t))).Where(t => t.Query.Length >= MinFallbackLength).OrderBy(t => t.Rank).Select(t => t.Query).Where(seen.Add).Take(maxExtra));

        if (!Blank(originalTitle)) {
            var original = NormalizePunctuation(originalTitle);
            if (original.Length >= MinFallbackLength && seen.Add(original)) queries.Add(original);
        }
        return queries;
    }

    static int Rank(LocalizedTitle t) =>
        LocalizedTitle.Matches(t.Language, "en") ? 0
        : t.Language?.EndsWith("-Latn", OrdinalIgnoreCase) == true ? 1
        : t.Title.All(c => c < 'ɐ') ? 2 : 3;
    static string NormalizePunctuation(string title) => string.Join(
        ' ',
        title.Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u2013', '-').Replace('\u2014', '-').Split(' ', RemoveEmptyEntries | TrimEntries));
}
