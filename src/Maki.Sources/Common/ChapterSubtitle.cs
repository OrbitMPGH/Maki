using System.Text.RegularExpressions;
using Maki.Core.Parsing;

namespace Maki.Sources.Common;

/// <summary>The chapter's own title in a label that puts it after the number ("Chapter 31: Curse").</summary>
internal static partial class ChapterSubtitle
{
    // The space after the separator keeps "Chapter 12-13" and "Chapter 12:2" from reading as titles.
    [GeneratedRegex(@"\b(?:ch(?:apter)?|ep(?:isode)?)\.?\s*[0-9]+(?:\.[0-9]+)?\s*[:\-\u2013]\s+(\S.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AfterNumberPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>Null when nothing follows the number, or only another number ("Chapter 12 - Chapter 12").</summary>
    public static string? Of(string label)
    {
        var match = AfterNumberPattern().Match(label);
        if (!match.Success)
        {
            return null;
        }

        var title = Whitespace().Replace(match.Groups[1].Value, " ").Trim();
        return title.Any(char.IsLetter) && ChapterNumberParser.Parse(title).Number is null ? title : null;
    }
}
