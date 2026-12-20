namespace Maki.Core.Parsing;

public static partial class ReleaseTags {
    [GeneratedRegex(@"^([0-9]{4})(?:-[0-9]{4})?$")]
    private static partial Regex YearPattern();
    [GeneratedRegex(@"^[0-9]+x[0-9]+$", IgnoreCase)]
    private static partial Regex ResolutionPattern();
    [GeneratedRegex(@"^(?:v|vol\.?|volumes?|c|ch\.?|chapters?)\s*[0-9]+(?:[.-](?:v|c|ch\.?)?[0-9]+)?$", IgnoreCase)]
    private static partial Regex VersionMarkerPattern();

    [GeneratedRegex(@"^[a-z]{2}(?:-(?:[a-z]{2,4}|[A-Z]{2}|[A-Z][a-z]{3}))?$")]
    private static partial Regex LanguageTagPattern();

    static readonly HashSet<string> CaseSensitiveNoiseTokens = new(Ord) { "END", "Fin", "DE", "FR", "ES", "PT", "PT-BR", "BR", "PL", "RU", "TR", "JP", "KR", "CN" };

    static readonly HashSet<string> NoiseTokens = new(OrdIgnoreCase) {
        "CBZ", "CBR", "CB7", "PDF", "EPUB", "German", "Deutsch", "French", "Français", "Francais", "VF", "VOSTFR", "Spanish",
        "Español", "Espanol", "Portuguese", "Português", "Portugues", "Polish", "Polski", "Russian", "Русский", "Turkish",
        "Türkçe", "Turkce", "Japanese", "日本語", "Korean", "한국어", "Chinese", "中文", "简体", "BW", "c2c", "Censored", "Chapter",
        "Chapters", "Color", "Colored", "Colour", "Coloured", "Compilation", "compilation", "Complete", "Completed", "Digital",
        "Digital-HD", "Digital-Compilation", "English", "Fan", "Fanmade", "Fixed", "HD", "Manga", "Manhua", "Manhwa", "Official",
        "Omnibus", "One-shot", "Oneshot", "Ongoing", "Raw", "Raws", "rip", "Remastered", "Scan", "scanned", "Scanlation",
        "Tankobon", "Tankoubon", "Uncensored", "Volume", "Volumes", "web", "web-dl", "webdl", "webrip", "Webtoon", "ara", "chi",
        "deu", "eng", "fra", "fre", "ger", "ind", "ita", "jp", "jpn", "kor", "pol", "por", "rus", "spa", "tha", "tur", "vie",
        "zh", "zho"};
    public static bool IsDigital(IReadOnlyList<string> tags) =>
        tags.Any(
        t => EqI(t, "Digital") || t.StartsWith("Digital-", OrdinalIgnoreCase) || t.StartsWith("Digital ", OrdinalIgnoreCase));
    public static int? Year(IReadOnlyList<string> tags) {
        foreach (var tag in tags) {
            var match = YearPattern().Match(tag);
            if (match.Success) return int.Parse(match.Groups[1].Value, Inv);
        }
        return null;
    }

    public static string? Group(IReadOnlyList<string> tags) {
        foreach (var tag in tags) {
            if (Blank(tag)) continue;
            if (YearPattern().IsMatch(tag)) continue;
            if (ResolutionPattern().IsMatch(tag)) continue;
            if (tag.Length == 1 && char.IsLetter(tag[0])) continue;
            if (VersionMarkerPattern().IsMatch(tag)) continue;
            if (IsMarker(tag)) continue;
            if (tag.StartsWith("Digital", OrdinalIgnoreCase)) continue;
            if (LanguageTagPattern().IsMatch(tag)) continue;
            if (NoiseTokens.Contains(tag) || CaseSensitiveNoiseTokens.Contains(tag)) continue;
            return tag;
        }
        return null;
    }

    static bool IsMarker(string tag) =>
        NameParsingProfile.AllLanguages.VolumeMatches(tag).Concat(NameParsingProfile.AllLanguages.ChapterMatches(tag))
            .Any(m => m.Index == 0 && m.Length == tag.Length);
}
