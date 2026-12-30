using System.Globalization;
using System.Text.RegularExpressions;

namespace Maki.Core.Parsing;

/// <summary>
/// The page number each file of an archive carries in its name, which in a volume release is the number
/// printed on the page. The covers and double pages in front mean it is rarely the file's position.
/// </summary>
public static partial class PageLabels
{
    [GeneratedRegex(@"(?<![a-z0-9])p\.?([0-9]{1,4})(?:-p?([0-9]{1,4}))?(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Marked();

    [GeneratedRegex(@"(?:^|[^0-9])([0-9]{1,4})(?:-([0-9]{1,4}))?[a-z]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Trailing();

    /// <summary>First and last printed page of each file, or null when the names do not count through the file.</summary>
    public static IReadOnlyList<(int First, int Last)>? Of(IReadOnlyList<string> pageNames) =>
        Rising(pageNames, Marked()) ?? Rising(pageNames, Trailing());

    private static List<(int, int)>? Rising(IReadOnlyList<string> pageNames, Regex pattern)
    {
        var labels = new List<(int First, int Last)>(pageNames.Count);
        var last = -1;
        foreach (var name in pageNames)
        {
            var match = pattern.Match(Path.GetFileNameWithoutExtension(name));
            if (!match.Success)
            {
                return null;
            }

            var from = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var to = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : from;
            // Two halves of a page or a cover's versions share a number ("0000a", "0000b"); going back means
            // the count starts over in each folder.
            if (from < last || to < from)
            {
                return null;
            }

            last = to;
            labels.Add((from, to));
        }

        return labels;
    }

    /// <summary>The file that is printed page <paramref name="page"/>, or null.</summary>
    public static int? IndexOf(IReadOnlyList<(int First, int Last)> labels, int page)
    {
        for (var i = 0; i < labels.Count; i++)
        {
            if (page >= labels[i].First && page <= labels[i].Last)
            {
                return i;
            }
        }

        return null;
    }
}
