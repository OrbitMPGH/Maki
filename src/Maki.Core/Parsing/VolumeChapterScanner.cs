namespace Maki.Core.Parsing;

public static partial class VolumeChapterScanner {
    // A chapter marker in a page name: "c049", "c049.5", "ch049", "chapter 49", "c. 49".
    // The page ("p113") and volume ("v05") markers start with other letters. The lookbehind is
    // ReleaseNameParser's, keeping "Arc049" and the "9c5" of a hashed page name out; the lookahead
    // is extra because page names carry hex hashes ("x1-c3f0...") and tags like "[c2c]", where the
    // digits run straight into a hex letter. "c049p113" still reads as chapter 49. Only a page's
    // first marker counts, so a title token like "C3 - c001 - p001.png" reads as chapter 3.
    [GeneratedRegex(@"(?<![a-z0-9])c(?:h(?:apter)?)?\.?[\s_]*((?>[0-9]+(?:\.[0-9]+)?))(?![a-f])", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterMarker();
    public static IReadOnlyList<decimal> ScanCbz(string cbzPath) {
        // A PDF has no page filenames to read markers out of.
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
            // One page belongs to one chapter, so only its first marker counts, as in BoundariesInNames.
            var match = ChapterMarker().Match(name);
            if (match.Success && decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                found.Add(number);
        }
        return found.ToList();
    }

    public static (int TotalPages, IReadOnlyList<(decimal Chapter, int PageIndex)> Boundaries) ScanCbzBoundaries(string cbzPath) {
        if (ComicFile.IsPdf(cbzPath)) return (CbzReader.PageNames(cbzPath).Count, []);
        try {
            using var archive = ZipFile.OpenRead(cbzPath);
            // Same page order the reader serves — see CbzReader.PageNames.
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
                !decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                continue;
            if (number != last) {
                boundaries.Add((number, i));
                last = number;
            }
        }
        return boundaries;
    }
}
