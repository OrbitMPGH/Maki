namespace Maki.Core.Parsing;

public record ParsedReleaseFile(decimal? Number, int? Volume, int? VolumeEnd) {
    public bool IsChapter => Number is not null;
    public bool IsVolume => Number is null && Volume is not null;
    public bool IsRecognized => Number is not null || Volume is not null;
    public IReadOnlyList<string> Tags { get; init; } = [];
}

public static partial class ReleaseNameParser {
    [GeneratedRegex(@"\s*[\(\[【][^\)\]】]*[\)\]】]")]
    internal static partial Regex TagGroups();
    [GeneratedRegex(@"-([\p{L}\p{N}]+(?:-[\p{L}\p{N}]+)*)$")]
    private static partial Regex SceneSuffix();

    static readonly HashSet<string> NotAGroup = new(OrdIgnoreCase) { "Special", "Extra", "Extras", "Omake", "Bonus", "Final", "Oneshot" };

    [GeneratedRegex(@"(?<![a-z0-9])v(?:ol(?:ume)?)?\.?[\s_]*([0-9]+)(?:(?:-|\s+-\s*(?=v|[0-9]+\s*(?:$|[(\[+,]|(?:complete|end)\b)))(?:v(?:ol)?\.?[\s_]*)?([0-9]+))?", IgnoreCase)]
    internal static partial Regex VolumePattern();

    [GeneratedRegex(@"(?<![a-z0-9])c(?:h(?:apter)?)?\.?[\s_]*([0-9]+(?:\.[0-9]+)?)(?:-(?:c(?:h(?:apter)?)?\.?)?([0-9]+(?:\.[0-9]+)?))?", IgnoreCase)]
    internal static partial Regex ChapterPattern();
    [GeneratedRegex(@"(?:^|[\s_])#?([0-9]+(?:\.[0-9]+)?)\s*$")]
    private static partial Regex TrailingNumberPattern();
    static readonly string[] ArchiveExtensions =
        [".cbz", ".cbr", ".cb7", ".cbt", ".zip", ".rar", ".7z", ".tar", ".pdf", ".epub"];
    public static string CleanFolderTitle(string folderName) {
        var cleaned = TagGroups().Replace(folderName, "").Trim();
        return cleaned.Length > 0 ? cleaned : folderName.Trim();
    }

    public static ParsedReleaseFile ParseFileName(string fileName, NameParsingProfile? profile = null) {
        profile ??= NameParsingProfile.Current;
        var name = Normalize(Path.GetFileName(fileName));
        var extension = Path.GetExtension(name);
        if (ArchiveExtensions.Contains(extension, OrdIgnoreCase)) name = name[..^extension.Length];

        var tags = ExtractTags(name);
        var stripped = TagGroups().Replace(name, "").Trim();
        var parsed = ParseCleanedName(stripped, profile);
        if (!parsed.IsRecognized) parsed = ParseCleanedName(name, profile);
        return parsed with { Tags = tags };
    }

    internal static string Normalize(string name) {
        try { return name.IsNormalized(NormalizationForm.FormKC) ? name : name.Normalize(NormalizationForm.FormKC); } catch (ArgumentException) { return name; }
    }

    internal static IReadOnlyList<string> ExtractTags(string name) {
        var tags = TagGroups().Matches(name).Select(m => m.Value.Trim()).Select(v => v.Length >= 2 ? v[1..^1].Trim() : v)
            .ToList();
        if (SceneGroup(name) is { } group) tags.Add(group);
        return tags;
    }

    internal static bool IsSceneStyle(string name) {
        var bare = TagGroups().Replace(name, "").Trim();
        return bare.Length > 0 && !bare.Any(char.IsWhiteSpace) && bare.IndexOfAny(['.', '_']) >= 0;
    }

    static string? SceneGroup(string name) {
        if (!IsSceneStyle(name)) return null;
        var suffix = SceneSuffix().Match(TagGroups().Replace(name, "").Trim());
        if (!suffix.Success) return null;

        var segments = suffix.Groups[1].Value.Split('-');
        static bool Noise(string seg) =>
            !seg.Any(char.IsLetter) || NotAGroup.Contains(seg) || (seg.Length > 1 && ReleaseTags.Group([seg]) is null);
        var end = segments.Length;
        while (end > 0 && Noise(segments[end - 1])) end--;
        var start = end;
        while (start > 0 && !Noise(segments[start - 1])) start--;
        if (start >= end) return null;
        var candidate = string.Join('-', segments[start..end]);
        if (!candidate.Any(char.IsLetter) || NotAGroup.Contains(candidate)) return null;
        return ReleaseTags.Group([candidate]);
    }

    internal static (decimal Start, decimal? End)? ChapterRange(Match match) {
        if (MarkerDecimal(match.Groups[1].Value) is not { } start) return null;
        if (!match.Groups[2].Success) return (start, null);
        var end = MarkerDecimal(match.Groups[2].Value);
        return end > start ? (start, end) : (start, null);
    }

    internal static (int Start, int? End)? VolumeRange(Match match) {
        if (MarkerInt(match.Groups[1].Value) is not { } start) return null;
        var end = match.Groups[2].Success ? MarkerInt(match.Groups[2].Value) : null;
        if (end > start && end < MinYearLikeVolume && end - start <= MaxVolumeSpan) return (start, end);
        if (match.Groups["all"].Success && !match.Groups[2].Success && start > 1 && start - 1 <= MaxVolumeSpan) return (1, start);
        return (start, null);
    }

    const int MinYearLikeVolume = 1900;
    const int MaxVolumeSpan = 300;
    internal static decimal? TryDecimal(string digits) =>
        decimal.TryParse(digits, AllowDecimalPoint, Inv, out var value) ? value : null;
    static int? TryInt(string digits) =>
        int.TryParse(digits, NumberStyles.None, Inv, out var value) ? value : null;
    static int? MarkerInt(string text) => TryInt(text) ?? CjkNumeral.Parse(text);
    static decimal? MarkerDecimal(string text) => TryDecimal(text) ?? CjkNumeral.Parse(text);
    static ParsedReleaseFile ParseCleanedName(string stripped, NameParsingProfile profile) {

        var chapter = profile.ChapterMatches(stripped).FirstOrDefault();
        if (chapter is not null && ChapterRange(chapter) is var (number, _)) {
            var volumeForChapter = profile.VolumeMatches(stripped).FirstOrDefault();
            return new ParsedReleaseFile(number, volumeForChapter is not null ? MarkerInt(volumeForChapter.Groups[1].Value) : null, null);
        }

        var volume = profile.VolumeMatches(stripped).FirstOrDefault();
        if (volume is not null && VolumeRange(volume) is var (start, end)) return new ParsedReleaseFile(null, start, end);

        var trailing = TrailingNumberPattern().Match(stripped);
        if (trailing.Success && TryDecimal(trailing.Groups[1].Value) is { } trailingNumber)
            return new ParsedReleaseFile(trailingNumber, null, null);
        return new ParsedReleaseFile(null, null, null);
    }
}
