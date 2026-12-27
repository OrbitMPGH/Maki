using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Core.Parsing;

namespace Maki.Sources.Common;

/// <summary>
/// Chapter numbers read from webcomic episode titles ("Episode 12", "S2 Episode 3", "Episode 12 (2)"),
/// for sites whose listings carry no number of their own (Tapas, Voyce.me).
/// </summary>
internal static partial class EpisodeTitles
{
    /// <summary>A season marker: "Season 2" or "S2", not the s of a word ("Episodes 12").</summary>
    [GeneratedRegex(@"(?<![a-z])(?:season\s*|s)(\d{1,2})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonPattern();

    public static int? Season(string title)
    {
        var match = SeasonPattern().Match(title);
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// Each title's number, parts folded in (<see cref="ParsedChapter.NumberWithPart"/>), and its season
    /// as the volume, in list order (oldest first). A number its season already used is null, so a
    /// "Special Episode 3" after "Episode 3", or a season that restarts without saying so, never takes
    /// an earlier episode's place; such an episode is listed unnumbered under its title.
    /// Episodes before the first marked season are season 1 when that one is a later season: with no
    /// season of their own, "S2 Episode 1" was taken for the same chapter as "Episode 1".
    /// </summary>
    public static List<(decimal? Number, int? Season)> Numbers(IReadOnlyList<string> titles)
    {
        var seen = new HashSet<(decimal, int?)>();
        var firstMarked = -1;
        for (var i = 0; i < titles.Count && firstMarked < 0; i++)
        {
            firstMarked = Season(titles[i]) is not null ? i : -1;
        }

        var unmarkedFirst = firstMarked > 0 && Season(titles[firstMarked]) == 2;
        var result = new List<(decimal? Number, int? Season)>(titles.Count);
        for (var i = 0; i < titles.Count; i++)
        {
            var title = titles[i];
            var number = ChapterNumberParser.Parse(title).NumberWithPart;
            var season = Season(title) ?? (unmarkedFirst && i < firstMarked && number is not null ? 1 : null);
            result.Add(number is { } value && seen.Add((value, season)) ? (value, season) : (null, season));
        }

        return result;
    }

    /// <summary>
    /// Titles for the rows that end up unnumbered, made distinct in list order ("Special", then
    /// "Special (2)"), since <c>SourceChapterList.Normalize</c> keys an unnumbered chapter by its
    /// volume and title and would keep only the first. Numbered rows keep their title.
    /// </summary>
    public static List<string> DistinctUnnumbered(IReadOnlyList<(decimal? Number, int? Volume, string Title)> rows)
    {
        var used = new Dictionary<(int?, string), int>();
        var titles = new List<string>(rows.Count);
        foreach (var (number, volume, title) in rows)
        {
            if (number is not null)
            {
                titles.Add(title);
                continue;
            }

            var key = (volume, title.ToUpperInvariant());
            var count = used.TryGetValue(key, out var seen) ? seen + 1 : 1;
            used[key] = count;
            titles.Add(count == 1 ? title : $"{title} ({count})");
        }

        return titles;
    }
}
