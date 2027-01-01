using System.Net;
using System.Text.RegularExpressions;

namespace Maki.Core.Text;

/// <summary>
/// A catalogue synopsis as one plain line of limited length, for lists. The catalogue stores Markdown with
/// the odd HTML tag. The rules for Markdown are those of <c>frontend/src/lib/synopsis.ts</c>.
/// </summary>
public static partial class PlainSynopsis
{
    /// <summary>Escaped punctuation waits here, so the emphasis passes never see it.</summary>
    private const char EscapeBase = '\ue000';

    /// <summary>At most <paramref name="max"/> characters, cut after a whole word. Null when nothing is left.</summary>
    public static string? Of(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var plain = Escaped().Replace(text, m => ((char)(EscapeBase + m.Value[1])).ToString());
        plain = Link().Replace(plain, "$1");
        plain = Bold().Replace(plain, "$1");
        plain = Underlined().Replace(plain, "$1");
        plain = Star().Replace(plain, "$1");
        plain = Underscore().Replace(plain, "$1");
        plain = WebUtility.HtmlDecode(Tag().Replace(plain, " "));
        plain = Waiting().Replace(plain, m => ((char)(m.Value[0] - EscapeBase)).ToString());
        plain = Space().Replace(plain, " ").Trim();
        if (plain.Length <= max)
        {
            return plain.Length == 0 ? null : plain;
        }

        var end = plain.LastIndexOf(' ', max - 1);
        // One word longer than the limit, or a language written without spaces.
        if (end < max / 2)
        {
            end = max - 1;
            if (char.IsHighSurrogate(plain[end - 1]))
            {
                end--;
            }
        }

        return plain[..end].TrimEnd(' ', ',', ';', ':', '.') + "…";
    }

    [GeneratedRegex(@"\\[\\`*_{}\[\]()#+\-.!~>]")]
    private static partial Regex Escaped();

    [GeneratedRegex("[\ue000-\ue0ff]")]
    private static partial Regex Waiting();

    [GeneratedRegex(@"\[([^\]]+)\]\((?:[^()]|\([^()]*\))+\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"\*\*([\s\S]+?)\*\*")]
    private static partial Regex Bold();

    [GeneratedRegex(@"__([^_\n]+)__")]
    private static partial Regex Underlined();

    [GeneratedRegex(@"(?<![\w*])\*(?!\s)([^*]+?)(?<!\s)\*(?![\w*])")]
    private static partial Regex Star();

    // No slash before it either: an address keeps its underscores.
    [GeneratedRegex(@"(?<![\w/])_(?!\s)([^_\n]+?)(?<!\s)_(?!\w)")]
    private static partial Regex Underscore();

    [GeneratedRegex(@"</?[a-zA-Z][^<>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
