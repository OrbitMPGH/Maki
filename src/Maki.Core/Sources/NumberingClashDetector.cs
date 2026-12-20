namespace Maki.Core.Sources;

public static class NumberingClashDetector {
    const int MinSubChapters = 3;
    const int MinParts = 2;
    public record Clash(string SubChapterSource, string WholeChapterSource);
    public static IReadOnlyList<Clash> Detect(IReadOnlyDictionary<string, IReadOnlyCollection<decimal?>> numbersBySource) {
        List<Clash> clashes = [];
        foreach (var (subSource, subNumbers) in numbersBySource) {

            var wholes = Wholes(subNumbers);
            var subOnly = subNumbers.Where(n => n is { } d && d % 1 is > 0 and < 0.5m).Select(n => n!.Value)
                .Where(n => !wholes.Contains(decimal.Floor(n)))
                .ToList();
            if (subOnly.Count < MinSubChapters) continue;
            foreach (var (wholeSource, wholeNumbers) in numbersBySource) {
                if (wholeSource == subSource) continue;
                var otherWholes = Wholes(wholeNumbers);
                var colliding = subOnly.Where(n => otherWholes.Contains(decimal.Floor(n))).ToList();
                if (colliding.Count >= MinSubChapters && colliding.Select(decimal.Floor).Distinct().Count() >= MinParts)
                    clashes.Add(new Clash(subSource, wholeSource));
            }
        }
        return [.. clashes.OrderBy(c => c.SubChapterSource, Ord)
            .ThenBy(c => c.WholeChapterSource, Ord)];
    }

    public static string? Format(IReadOnlyList<Clash> clashes) =>
        clashes.Count == 0 ? null : string.Join(';', clashes.Select(c => $"{c.SubChapterSource}|{c.WholeChapterSource}"));
    public static string? WithoutSource(string? value, string sourceName) {
        if (Empty(value)) return null;
        var kept = value.Split(';', RemoveEmptyEntries)
            .Where(
            pair => pair.IndexOf('|') is var sep && sep > 0 && sep < pair.Length - 1 && !EqI(pair[..sep], sourceName) && !string.Equals(pair[(sep + 1)..], sourceName, OrdinalIgnoreCase))
            .ToList();
        return kept.Count == 0 ? null : string.Join(';', kept);
    }

    static HashSet<decimal> Wholes(IReadOnlyCollection<decimal?> numbers) =>
        numbers.Where(n => n is { } d && d % 1 == 0).Select(n => n!.Value).ToHashSet();
}
