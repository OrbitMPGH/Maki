namespace Maki.Core.Parsing;

public static partial class VolumeChapterScanner {

    [GeneratedRegex(@"(?<![a-z0-9])c(?:h(?:apter)?)?\.?[\s_]*((?>[0-9]+(?:\.[0-9]+)?))(?![a-f])", IgnoreCase)]
    private static partial Regex ChapterMarker();
    public static IReadOnlyList<decimal> ScanCbz(string cbzPath) {

        if (ComicFile.IsPdf(cbzPath)) return [];
        try {
            using var archive = ZipFile.OpenRead(cbzPath);
            return ChaptersInNames(CbzReader.PageNames(archive));
        } catch { return []; }
    }

    public static bool ListsContents(IReadOnlySet<decimal> markers, IEnumerable<decimal?> expectedNumbers) =>
        markers.Count > 0 && expectedNumbers.Any(n => n is { } number && markers.Contains(number));
    public static IReadOnlyList<decimal> ChaptersInNames(IEnumerable<string> imageNames) {
        var found = new SortedSet<decimal>();
        foreach (var name in imageNames) {

            var match = ChapterMarker().Match(name);
            if (match.Success && decimal.TryParse(match.Groups[1].Value, AllowDecimalPoint, Inv, out var number))
                found.Add(number);
        }
        return found.ToList();
    }

    public static (int TotalPages, IReadOnlyList<(decimal Chapter, int PageIndex)> Boundaries) ScanCbzBoundaries(string cbzPath) {
        if (ComicFile.IsPdf(cbzPath)) return (CbzReader.PageNames(cbzPath).Count, []);
        try {
            using var archive = ZipFile.OpenRead(cbzPath);

            var names = CbzReader.PageNames(archive);
            return (names.Count, BoundariesInNames(names));
        } catch { return (0, []); }
    }

    public static IReadOnlyList<(decimal Chapter, int PageIndex)> BoundariesInNames(IReadOnlyList<string> orderedImageNames) {
        var boundaries = new List<(decimal Chapter, int PageIndex)>();
        decimal? last = null;
        for (var i = 0; i < orderedImageNames.Count; i++) {
            var match = ChapterMarker().Match(orderedImageNames[i]);
            if (!match.Success ||
                !decimal.TryParse(match.Groups[1].Value, AllowDecimalPoint, Inv, out var number))
                continue;
            if (number != last) {
                boundaries.Add((number, i));
                last = number;
            }
        }
        return boundaries;
    }
}
