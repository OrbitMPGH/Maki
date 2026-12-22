using System.Text.RegularExpressions;
using Maki.Core.Entities;

namespace Maki.Core.Reading;

/// <summary>
/// Distinguishes a chapter's real title from a release-group or edition tag that a source or
/// volume-pack parser left in the title field (e.g. <c>"(1r0n)"</c>, <c>"(lfp-DCP)"</c>,
/// <c>"(Digital) (1r0n)"</c>).
/// <para>
/// A manually edited chapter (<see cref="Chapter.EditedAt"/> set) is never filtered: if an owner
/// typed a bracketed title by hand, it stays verbatim everywhere.
/// </para>
/// </summary>
public static partial class ChapterTitles
{
    /// <summary>One or more ASCII bracketed tags with nothing else around them.</summary>
    [GeneratedRegex(@"^\s*(?:[\(\[][^()\[\]]+[\)\]]\s*)+\z")]
    private static partial Regex BareBracketTagsPattern();

    /// <summary>Each individual bracketed tag inside a string.</summary>
    [GeneratedRegex(@"[\(\[]([^()\[\]]+)[\)\]]")]
    private static partial Regex BracketTagPattern();

    /// <summary>
    /// Common editorial or structural chapter labels that legitimately appear alone in brackets
    /// (e.g. <c>"(Interlude)"</c>, <c>"(Side Story)"</c>, <c>"[Extra]"</c>, <c>"(Part 2)"</c>,
    /// <c>"[END]"</c>) and must not be mistaken for uncorroborated release-group tags.
    /// </summary>
    [GeneratedRegex(
        @"^(?:interlude|prologue|epilogue|extras?|omake|bonus(?:\s+chapter)?|special(?:\s+chapter)?|side[- ]?story|gaiden|afterword|preview|pilot|intermission|one[- ]?shot|short|notes?|announcement|notice|hiatus|break|(?:the\s+)?end|final(?:e)?|(?:part|pt\.?|act|chapter|ch\.?|volume|vol\.?)\s*\d+(?:\.\d+)?)\z",
        RegexOptions.IgnoreCase)]
    private static partial Regex EditorialBracketTitlePattern();

    /// <summary>
    /// True when <paramref name="title"/> is a single bracketed editorial descriptor like
    /// <c>"(Interlude)"</c> or <c>"[Extra]"</c>.
    /// </summary>
    private static bool IsEditorialBracketTitle(string title)
    {
        var matches = BracketTagPattern().Matches(title);
        return matches.Count == 1 && EditorialBracketTitlePattern().IsMatch(matches[0].Groups[1].Value.Trim());
    }

    /// <summary>
    /// True when <paramref name="title"/> consists solely of one or more non-empty ASCII
    /// <c>(...)</c> / <c>[...]</c> tags, such as <c>"(1r0n)"</c> or <c>"(Digital) (1r0n)"</c>.
    /// </summary>
    public static bool IsBareBracketTag(string? title)
    {
        if (string.IsNullOrWhiteSpace(title) || !BareBracketTagsPattern().IsMatch(title))
        {
            return false;
        }

        var matches = BracketTagPattern().Matches(title);
        return matches.Count > 0 && matches.All(m => !string.IsNullOrWhiteSpace(m.Groups[1].Value));
    }

    /// <summary>
    /// True when <paramref name="title"/> is bare bracketed tag(s) and every tag inside it also
    /// appears as the chapter's scanlation group or as a bracketed tag in its release or file name.
    /// </summary>
    public static bool IsCorroboratedBracketTag(
        string? title, string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (!IsBareBracketTag(title))
        {
            return false;
        }

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(group))
        {
            known.Add(group.Trim());
        }

        AddTags(known, releaseName);
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            AddTags(known, Path.GetFileName(filePath));
        }

        if (known.Count == 0)
        {
            return false;
        }

        foreach (Match match in BracketTagPattern().Matches(title!))
        {
            if (!known.Contains(match.Groups[1].Value.Trim()))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="title"/> is release-group noise rather than a real chapter title.
    /// Manual edits (<paramref name="editedAt"/> set) are never junk. For unedited chapters:
    /// <list type="bullet">
    ///   <item>Any bare bracket tag(s) corroborated by group, release name, or file name is junk.</item>
    ///   <item>Any bare bracket tag(s) on a numbered chapter (not a one-shot) is junk, matching how
    ///   sources like MangaFire place bare group tags such as <c>"(1r0n)"</c> or <c>"(lfp-DCP)"</c>
    ///   in the chapter name field.</item>
    /// </list>
    /// </summary>
    public static bool IsJunk(
        decimal? number, bool isOneShot, string? title, DateTime? editedAt = null,
        string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(title) || editedAt is not null)
        {
            return false;
        }

        if (IsCorroboratedBracketTag(title, group, releaseName, filePath))
        {
            return true;
        }

        return !isOneShot && number is not null && IsBareBracketTag(title) && !IsEditorialBracketTitle(title);
    }

    /// <summary>
    /// The chapter's meaningful title, trimmed, or null when blank or release-group noise.
    /// </summary>
    public static string? Meaningful(
        decimal? number, bool isOneShot, string? title, DateTime? editedAt = null,
        string? group = null, string? releaseName = null, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return IsJunk(number, isOneShot, title, editedAt, group, releaseName, filePath)
            ? null
            : title.Trim();
    }

    public static string? Meaningful(
        Chapter chapter, string? group = null, string? releaseName = null, string? filePath = null) =>
        Meaningful(chapter.Number, chapter.IsOneShot, chapter.Title, chapter.EditedAt, group, releaseName, filePath);

    /// <summary>
    /// Cleans a title arriving from a source before storing it on a chapter. Unnumbered chapters
    /// keep bracketed text because their title is their identity; numbered chapters drop bare
    /// bracket-only group tags.
    /// </summary>
    public static string? CleanSourceTitle(decimal? number, string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var trimmed = title.Trim();
        return number is not null && IsBareBracketTag(trimmed) && !IsEditorialBracketTitle(trimmed)
            ? null
            : trimmed;
    }

    private static void AddTags(HashSet<string> target, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        foreach (Match match in BracketTagPattern().Matches(text))
        {
            var tag = match.Groups[1].Value.Trim();
            if (tag.Length > 0)
            {
                target.Add(tag);
            }
        }
    }
}
