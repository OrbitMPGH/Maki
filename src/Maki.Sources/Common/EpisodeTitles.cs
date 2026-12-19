namespace Maki.Sources.Common;

internal static partial class EpisodeTitles
{
    [GeneratedRegex(@"(?<![a-z])(?:season\s*|s)(\d{1,2})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonPattern();

    public static int? Season(string title) =>
        SeasonPattern().Match(title) is { Success: true } m
            ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;

    public static List<(decimal? Number, int? Season)> Numbers(IReadOnlyList<string> titles)
    {
        var seen = new HashSet<(decimal, int?)>();
        var result = new List<(decimal? Number, int? Season)>(titles.Count);
        foreach (var title in titles)
        {
            var season = Season(title);
            var number = ChapterNumberParser.Parse(title).NumberWithPart;
            result.Add(number is { } value && seen.Add((value, season)) ? (value, season) : (null, season));
        }
        return result;
    }

    public static List<string> DistinctUnnumbered(IReadOnlyList<(decimal? Number, int? Volume, string Title)> rows)
    {
        var used = new Dictionary<(int?, string), int>();
        var titles = new List<string>(rows.Count);
        foreach (var (number, volume, title) in rows)
        {
            if (number is not null) { titles.Add(title); continue; }
            var key = (volume, title.ToUpperInvariant());
            var count = used[key] = used.GetValueOrDefault(key) + 1;
            titles.Add(count == 1 ? title : $"{title} ({count})");
        }
        return titles;
    }
}
