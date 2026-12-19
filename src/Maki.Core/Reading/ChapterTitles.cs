namespace Maki.Core.Reading;

/// <summary>Filters bare release-group bracket tags out of unedited chapter titles while keeping editorial labels.</summary>
public static partial class ChapterTitles
{
    [GeneratedRegex(@"^\s*(?:[\(\[][^()\[\]]+[\)\]]\s*)+\z")]
    private static partial Regex BareBracketTagsPattern();

    [GeneratedRegex(@"[\(\[]([^()\[\]]+)[\)\]]")]
    private static partial Regex BracketTagPattern();

    [GeneratedRegex(
        @"^(?:interlude|prologue|epilogue|extras?|omake|bonus(?:\s+chapter)?|special(?:\s+chapter)?|side[- ]?story|gaiden|afterword|preview|pilot|intermission|one[- ]?shot|short|notes?|announcement|notice|hiatus|break|(?:the\s+)?end|final(?:e)?|(?:part|pt\.?|act|chapter|ch\.?|volume|vol\.?)\s*\d+(?:\.\d+)?)\z",
        RegexOptions.IgnoreCase)]
    private static partial Regex EditorialBracketTitlePattern();

    private static bool IsEditorialBracketTitle(string title) =>
        BracketTagPattern().Matches(title) is { Count: 1 } matches &&
        EditorialBracketTitlePattern().IsMatch(matches[0].Groups[1].Value.Trim());

    public static bool IsBareBracketTag(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        BareBracketTagsPattern().IsMatch(title) &&
        BracketTagPattern().Matches(title) is { Count: > 0 } matches &&
        matches.All(m => !string.IsNullOrWhiteSpace(m.Groups[1].Value));

    public static bool IsCorroboratedBracketTag(
        string? title, string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (!IsBareBracketTag(title)) return false;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(group)) known.Add(group.Trim());
        AddTags(known, releaseName);
        if (!string.IsNullOrWhiteSpace(filePath)) AddTags(known, Path.GetFileName(filePath));

        return known.Count > 0 &&
               BracketTagPattern().Matches(title!).All(m => known.Contains(m.Groups[1].Value.Trim()));
    }

    public static bool IsJunk(
        decimal? number, bool isOneShot, string? title, DateTime? editedAt = null,
        string? group = null, string? releaseName = null, string? filePath = null) =>
        !string.IsNullOrWhiteSpace(title) &&
        editedAt is null &&
        (IsCorroboratedBracketTag(title, group, releaseName, filePath) ||
         (!isOneShot && number is not null && IsBareBracketTag(title) && !IsEditorialBracketTitle(title)));

    public static string? Meaningful(
        decimal? number, bool isOneShot, string? title, DateTime? editedAt = null,
        string? group = null, string? releaseName = null, string? filePath = null) =>
        string.IsNullOrWhiteSpace(title) || IsJunk(number, isOneShot, title, editedAt, group, releaseName, filePath)
            ? null
            : title.Trim();

    public static string? Meaningful(
        Chapter chapter, string? group = null, string? releaseName = null, string? filePath = null) =>
        Meaningful(chapter.Number, chapter.IsOneShot, chapter.Title, chapter.EditedAt, group, releaseName, filePath);

    public static string? CleanSourceTitle(decimal? number, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var trimmed = title.Trim();
        return number is not null && IsBareBracketTag(trimmed) && !IsEditorialBracketTitle(trimmed) ? null : trimmed;
    }

    private static void AddTags(HashSet<string> target, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (Match match in BracketTagPattern().Matches(text))
        {
            var tag = match.Groups[1].Value.Trim();
            if (tag.Length > 0) target.Add(tag);
        }
    }
}
