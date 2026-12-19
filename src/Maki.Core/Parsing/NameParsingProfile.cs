namespace Maki.Core.Parsing;

/// <summary>Language-specific volume and chapter marker rules loaded from <c>parsing.languages</c>.</summary>
public sealed class NameParsingProfile
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private const string WordStart = @"(?<![\p{L}\p{N}])";
    private const string LetterStart = @"(?<![\p{L}\p{N}'’])";
    private const string Integer = "((?>[0-9]+))";
    private const string Number = @"((?>[0-9]+(?:\.[0-9]+)?))";
    private const string NoLetterAfter = @"(?!\p{L})";

    // CJK character numerals only match straight after 第, 全 or 제 so title words do not false-match.
    private const string SuffixInteger = $@"((?>[0-9]+|(?<=[第全제]\s*)[{CjkNumeral.Characters}]+))";
    private const string SuffixNumber = $@"((?>[0-9]+(?:\.[0-9]+)?|(?<=[第全제]\s*)[{CjkNumeral.Characters}]+))";
    private const string SuffixEnd = $@"((?>[0-9]+|[{CjkNumeral.Characters}]+))";
    private const string SuffixNumberEnd = $@"((?>[0-9]+(?:\.[0-9]+)?|[{CjkNumeral.Characters}]+))";

    public static NameParsingProfile Default { get; } = new([]);
    public static NameParsingProfile AllLanguages { get; } = new(ReleaseMarkers.Languages);

    private static NameParsingProfile current = Default;
    public static NameParsingProfile Current
    {
        get => Volatile.Read(ref current);
        set => Volatile.Write(ref current, value);
    }

    private readonly Regex? volume, weakVolume, chapter, volumeSuffix, chapterSuffix, anchoredVolumeSuffix, anchoredChapterSuffix;

    public NameParsingProfile(IEnumerable<string> languages)
    {
        var wanted = languages.Select(ReleaseMarkers.Language).OfType<string>().ToHashSet();
        Languages = ReleaseMarkers.Languages.Where(wanted.Contains).ToList();
        Fingerprint = string.Join(',', Languages);

        var words = ReleaseMarkers.Words.Where(w => w.Languages.Any(wanted.Contains)).ToList();
        string? Alt(IEnumerable<MarkerWord> source, MarkerKind kind) =>
            source.Where(w => w.Kind == kind).Select(w => w.Pattern).ToList() is { Count: > 0 } found
                ? string.Join('|', found) : null;
        static Regex? Build(string? alt, Func<string, string> pattern) =>
            alt is null ? null : new Regex(pattern(alt), Options);

        volume = Build(Alt(words, MarkerKind.Volume), v =>
            $@"{WordStart}(?:{v})\.?[\s_]*{Integer}(?:(?:-|\s+-\s*(?=(?:{v})|[0-9]+\s*(?:$|[(\[+,]|(?:complete|end)\b)))(?:(?:{v})\.?[\s_]*)?{Integer})?{NoLetterAfter}");
        weakVolume = Build(Alt(words, MarkerKind.WeakVolume), weak =>
            $@"{LetterStart}(?:{weak})\.?{Integer}(?:-(?:(?:{weak})\.?)?{Integer})?{NoLetterAfter}");
        chapter = Build(Alt(words, MarkerKind.Chapter), c =>
            $@"{WordStart}(?:{c})\.?[\s_]*{Number}(?:-(?:(?:{c})\.?[\s_]*)?{Number})?{NoLetterAfter}");
        volumeSuffix = Build(Alt(words, MarkerKind.VolumeSuffix), vs =>
            $@"(?<!\p{{N}})(?<all>全)?(?:第|제)?\s*{SuffixInteger}(?:\s*[-~〜]\s*{SuffixEnd})?\s*(?:{vs})");
        chapterSuffix = Build(Alt(words, MarkerKind.ChapterSuffix), cs =>
            $@"(?<![\p{{N}}.])(?:第|제)?\s*{SuffixNumber}(?:\s*[-~〜]\s*{SuffixNumberEnd})?\s*(?:{cs})");

        // Anchored 第/全/제 CJK forms are unambiguous and always active regardless of enabled languages.
        var rest = ReleaseMarkers.Words.Where(w => !words.Contains(w));
        anchoredVolumeSuffix = Build(Alt(rest, MarkerKind.VolumeSuffix), avs =>
            $@"(?:(?<all>全)|第|제)\s*{SuffixInteger}(?:\s*[-~〜]\s*{SuffixEnd})?\s*(?:{avs})");
        anchoredChapterSuffix = Build(Alt(rest, MarkerKind.ChapterSuffix), acs =>
            $@"(?:第|제)\s*{SuffixNumber}(?:\s*[-~〜]\s*{SuffixNumberEnd})?\s*(?:{acs})");
    }

    public static NameParsingProfile FromSetting(string? csv) =>
        string.IsNullOrWhiteSpace(csv) ? Default : new NameParsingProfile(csv.Split(','));

    public IReadOnlyList<string> Languages { get; }
    public string Fingerprint { get; }

    // Weak single-letter markers only apply when no full volume marker is present ("Terminator T2 v05").
    internal IReadOnlyList<Match> VolumeMatches(string text)
    {
        var strong = InOrder(text, ReleaseNameParser.VolumePattern(), volume, volumeSuffix, anchoredVolumeSuffix);
        return strong.Count > 0 || weakVolume is null ? strong : weakVolume.Matches(text).ToList();
    }

    internal IReadOnlyList<Match> ChapterMatches(string text) =>
        InOrder(text, ReleaseNameParser.ChapterPattern(), chapter, chapterSuffix, anchoredChapterSuffix);

    private static List<Match> InOrder(string text, params Regex?[] patterns) =>
        patterns.OfType<Regex>().SelectMany(p => p.Matches(text)).OrderBy(m => m.Index).ToList();
}
