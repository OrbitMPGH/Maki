namespace Maki.Core.Parsing;

public sealed record ReleaseTitleMatch(bool Matched, string? Rival);

public static class ReleaseTitleMatcher {
    public const double Threshold = 0.6;
    public static bool Matches(ParsedReleaseTitle release, string seriesTitle, string? originalTitle, IReadOnlyList<LocalizedTitle> altTitles) =>
        Match(release, Titles(seriesTitle, originalTitle, altTitles), []).Matched;
    public static ReleaseTitleMatch Match(ParsedReleaseTitle release, IReadOnlyList<string> ourTitles, IReadOnlyList<string> rivalTitles) {
        string? beatenBy = null;
        foreach (var candidate in release.TitleCandidates) {
            var ours = ScrobbleMatching.MatchScore(ourTitles, candidate, Threshold);
            if (ours < Threshold) continue;
            var (rival, rivalScore) = rivalTitles.Select(r => (Title: r, Score: ScrobbleMatching.MatchScore([r], candidate, Threshold)))
                .DefaultIfEmpty((Title: "", Score: 0))
                .MaxBy(r => r.Score);
            if (rivalScore <= ours) return new ReleaseTitleMatch(true, null);
            beatenBy ??= rival;
        }
        return new ReleaseTitleMatch(false, beatenBy);
    }

    public static IReadOnlyList<string> Rivals(IReadOnlyList<string> ourTitles, IEnumerable<string> candidates) {
        var own = ourTitles.Select(ScrobbleMatching.NormalizeTitle).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        return candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal)
            .Select(c => (Title: c, Normalized: ScrobbleMatching.NormalizeTitle(c)))
            .Where(c => !own.Contains(c.Normalized) && own.Any(o => ScrobbleMatching.NormalizedExtendsOrIsExtendedBy(c.Normalized, o)))
            .Select(c => c.Title)
            .ToList();
    }

    public static IReadOnlyList<string> Titles(string seriesTitle, string? originalTitle, IReadOnlyList<LocalizedTitle> altTitles) =>
        new[] { seriesTitle, originalTitle }.Concat(altTitles.Select(a => a.Title))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
}
