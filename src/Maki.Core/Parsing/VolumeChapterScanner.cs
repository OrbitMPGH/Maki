using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Maki.Core.Io;
using Maki.Core.Reading;

namespace Maki.Core.Parsing;

/// <summary>
/// Reads the chapter numbers a volume/compilation CBZ actually contains by looking
/// at the names of the image files inside it. Scanlation compilations name their
/// pages with the source chapter, e.g.
/// "Boyish Girlfriend - c049 (v05) - p113 [web] [Manga UP!] [Oak].png" is a page of
/// chapter 49. When a volume CBZ carries no volume metadata to range-match the chapter
/// rows against, these embedded markers are the ground truth for which chapters are present.
/// </summary>
public static partial class VolumeChapterScanner
{
    // A chapter marker in a page name: "c049", "c049.5", "ch049", "chapter 49", "c. 49".
    // The page ("p113") and volume ("v05") markers start with other letters. The lookbehind is
    // ReleaseNameParser's, keeping "Arc049" and the "9c5" of a hashed page name out; the lookahead
    // is extra because page names carry hex hashes ("x1-c3f0...") and tags like "[c2c]", where the
    // digits run straight into a hex letter. "c049p113" still reads as chapter 49. Only a page's
    // first marker counts, so a title token like "C3 - c001 - p001.png" reads as chapter 3.
    [GeneratedRegex(@"(?<![a-z0-9])c(?:h(?:apter)?)?\.?[\s_]*((?>[0-9]+(?:\.[0-9]+)?))(?![a-f])", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterMarker();

    /// <summary>
    /// Distinct chapter numbers found in the image-file names of a CBZ, ascending.
    /// Never throws — an unreadable or markerless archive yields an empty list.
    /// </summary>
    public static IReadOnlyList<decimal> ScanCbz(string cbzPath)
    {
        // A PDF has no page filenames to read markers out of.
        if (ComicFile.IsPdf(cbzPath)) return [];
        try
        {
            using var archive = LegacyText.OpenZip(cbzPath);
            return ChaptersInNames(CbzReader.PageNames(archive));
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Whether a volume's markers list everything it holds, so a chapter they leave out (a source's
    /// 2.1 split, a special) is not in it. Only when they name at least one of the chapters that
    /// should be there: markers that restart per volume ("v02 c01") follow a different numbering
    /// and say nothing about the series' chapter rows.
    /// </summary>
    public static bool ListsContents(IReadOnlySet<decimal> markers, IEnumerable<decimal?> expectedNumbers) =>
        markers.Count > 0 && expectedNumbers.Any(n => n is { } number && markers.Contains(number));

    /// <summary>
    /// The same, for markers that name none of the volume's own chapters but others of the series: an
    /// edition cut into other volumes than the provider's (an omnibus whose volume 3 is chapters 31-44
    /// where the provider's is 16-22). A per-volume numbering starts at 0 or 1, so markers that start
    /// later count through the series. One marker alone may be a number out of the title.
    /// </summary>
    /// <param name="seriesNumbers">Every chapter of the series the file could hold, whatever backs it today.</param>
    public static bool ListsContents(
        IReadOnlySet<decimal> markers, IEnumerable<decimal?> expectedNumbers, IEnumerable<decimal?> seriesNumbers) =>
        ListsContents(markers, expectedNumbers) ||
        (markers.Count > 1 && markers.Min() > 1 && ListsContents(markers, seriesNumbers));

    /// <summary>Pure extraction used by <see cref="ScanCbz"/>; testable without a real archive.</summary>
    public static IReadOnlyList<decimal> ChaptersInNames(IEnumerable<string> imageNames)
    {
        var found = new SortedSet<decimal>();
        foreach (var name in imageNames)
        {
            // One page belongs to one chapter, so only its first marker counts, as in BoundariesInNames.
            var match = ChapterMarker().Match(name);
            if (match.Success && decimal.TryParse(
                    match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
            {
                found.Add(number);
            }
        }

        return found.ToList();
    }

    /// <summary>
    /// Total page count plus, in reading order, the zero-based page index at which each
    /// embedded chapter marker first appears. Used to translate a page-read count for the
    /// whole archive into "which chapter within it has been fully read". Never throws — an
    /// unreadable archive yields (0, []).
    /// </summary>
    public static (int TotalPages, IReadOnlyList<(decimal Chapter, int PageIndex)> Boundaries) ScanCbzBoundaries(
        string cbzPath)
    {
        if (ComicFile.IsPdf(cbzPath)) return (CbzReader.PageNames(cbzPath).Count, []);
        try
        {
            using var archive = LegacyText.OpenZip(cbzPath);
            // Same page order the reader serves — see CbzReader.PageNames.
            var names = CbzReader.PageNames(archive);
            return (names.Count, BoundariesInNames(names));
        }
        catch
        {
            return (0, []);
        }
    }

    /// <summary>Pure extraction used by <see cref="ScanCbzBoundaries"/>; names must already be in page/reading order.</summary>
    public static IReadOnlyList<(decimal Chapter, int PageIndex)> BoundariesInNames(IReadOnlyList<string> orderedImageNames)
    {
        var boundaries = new List<(decimal Chapter, int PageIndex)>();
        decimal? last = null;
        for (var i = 0; i < orderedImageNames.Count; i++)
        {
            var match = ChapterMarker().Match(orderedImageNames[i]);
            if (!match.Success ||
                !decimal.TryParse(
                    match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            if (number != last)
            {
                boundaries.Add((number, i));
                last = number;
            }
        }

        return boundaries;
    }
}
