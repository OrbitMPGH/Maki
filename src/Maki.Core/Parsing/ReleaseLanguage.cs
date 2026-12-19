using Maki.Core.Quality;

namespace Maki.Core.Parsing;

/// <summary>Infers torrent release language from tags (taking priority over script) or kana/Hangul.</summary>
public static partial class ReleaseLanguage
{
    public const string Japanese = "ja";
    public const string English = "en";
    public const string Korean = "ko";
    public const string Chinese = "zh";

    // Excludes middle dot and long vowel mark, which Chinese titles borrow.
    [GeneratedRegex(@"[ぁ-ゖァ-ヺｦ-ﾝ]")]
    private static partial Regex Kana();

    [GeneratedRegex(@"[가-힯ᄀ-ᇿ]")]
    private static partial Regex Hangul();

    [GeneratedRegex(@"[\[(][^\[\]()]*\b(?:japanese|jpn|jp|raws?)\b[^\[\]()]*[\])]|[\[(]\s*ja\s*[\])]|日本語", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JapaneseTag();

    [GeneratedRegex(@"[\[(][^\[\]()]*\b(?:english|eng)\b[^\[\]()]*[\])]|[\[(]\s*en\s*[\])]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishTag();

    [GeneratedRegex(@"中文|中国語|中國語|汉化|漢化|繁体|繁體|简体|簡體|[\[(][^\[\]()]*\b(?:chinese|chs|cht|zh|cn)\b[^\[\]()]*[\])]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChineseTag();

    [GeneratedRegex(@"[\[(][^\[\]()]*\b(?:japanese|jpn|jp|ja)\b[^\[\]()]*\b(?:english|eng|en)\b[^\[\]()]*[\])]|[\[(][^\[\]()]*\b(?:english|eng|en)\b[^\[\]()]*\b(?:japanese|jpn|jp|ja)\b[^\[\]()]*[\])]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BilingualTag();

    public static string? Detect(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (ChineseTag().IsMatch(title)) return Chinese;
        if (BilingualTag().IsMatch(title)) return null;

        var japanese = JapaneseTag().IsMatch(title);
        var english = EnglishTag().IsMatch(title);
        if (japanese || english)
            return japanese == english ? null : japanese ? Japanese : English;

        var kana = Kana().IsMatch(title);
        var hangul = Hangul().IsMatch(title);
        return kana == hangul ? null : kana ? Japanese : Korean;
    }

    public static (bool Ignore, string Reason)? Judge(IEnumerable<string?> fileLanguages, string? releaseTitle)
    {
        var marked = fileLanguages.Select(Base).Distinct().ToList();
        var kinds = marked.Select(l => l ?? English).Distinct().ToList();
        var release = Detect(releaseTitle);
        if (kinds.Count == 1 && marked.All(l => l is Japanese or English) && release is not null && release != kinds[0])
            return (true, SpanVerdictReasons.LanguageMismatch);

        if (!marked.Contains(Japanese)) return null;
        if (kinds.Count > 1) return (false, SpanVerdictReasons.LanguageMixed);
        return release == Japanese ? null : (false, SpanVerdictReasons.LanguageUnknown);
    }

    private static string? Base(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : code.Split('-', '_')[0].ToLowerInvariant();
}
