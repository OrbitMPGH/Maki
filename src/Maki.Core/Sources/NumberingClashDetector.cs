namespace Maki.Core.Sources;

// Detects cross-source numbering clashes where one source lists sub-chapters (1.1, 1.2) and another lists wholes (1, 2).
public static class NumberingClashDetector
{
    private const int MinSubChapters = 3;
    private const int MinParts = 2;

    public record Clash(string SubChapterSource, string WholeChapterSource);

    public static IReadOnlyList<Clash> Detect(IReadOnlyDictionary<string, IReadOnlyCollection<decimal?>> numbersBySource)
    {
        var clashes = new List<Clash>();
        foreach (var (subSource, subNumbers) in numbersBySource)
        {
            // Exclude .5+ (usually omake/specials) and decimals whose own whole this source carries.
            var wholes = Wholes(subNumbers);
            var subOnly = subNumbers
                .Where(n => n is { } d && d % 1 is > 0 and < 0.5m)
                .Select(n => n!.Value)
                .Where(n => !wholes.Contains(decimal.Floor(n)))
                .ToList();
            if (subOnly.Count < MinSubChapters) continue;

            foreach (var (wholeSource, wholeNumbers) in numbersBySource)
            {
                if (wholeSource == subSource) continue;
                var otherWholes = Wholes(wholeNumbers);
                var colliding = subOnly.Where(n => otherWholes.Contains(decimal.Floor(n))).ToList();
                if (colliding.Count >= MinSubChapters && colliding.Select(decimal.Floor).Distinct().Count() >= MinParts)
                    clashes.Add(new Clash(subSource, wholeSource));
            }
        }

        return [.. clashes
            .OrderBy(c => c.SubChapterSource, StringComparer.Ordinal)
            .ThenBy(c => c.WholeChapterSource, StringComparer.Ordinal)];
    }

    public static string? Format(IReadOnlyList<Clash> clashes) =>
        clashes.Count == 0 ? null : string.Join(';', clashes.Select(c => $"{c.SubChapterSource}|{c.WholeChapterSource}"));

    public static string? WithoutSource(string? value, string sourceName)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var kept = value.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => pair.IndexOf('|') is var sep && sep > 0 && sep < pair.Length - 1 &&
                           !string.Equals(pair[..sep], sourceName, StringComparison.OrdinalIgnoreCase) &&
                           !string.Equals(pair[(sep + 1)..], sourceName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return kept.Count == 0 ? null : string.Join(';', kept);
    }

    private static HashSet<decimal> Wholes(IReadOnlyCollection<decimal?> numbers) =>
        numbers.Where(n => n is { } d && d % 1 == 0).Select(n => n!.Value).ToHashSet();
}
