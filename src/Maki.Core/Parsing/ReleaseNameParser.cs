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
    // Words that follow a hyphen in a title ("My_Series_Ch.001-Special") rather than naming a group.
    private static readonly HashSet<string> NotAGroup = new(StringComparer.OrdinalIgnoreCase) { "Special", "Extra", "Extras", "Omake", "Bonus", "Final", "Oneshot" };
    // A volume range takes a bare hyphen, or a spaced one when the end carries its own v/vol marker
    // or is a number that closes the name or runs into a tag, "+", "," or "Complete"/"END":
    // "Vol. 1 - 41 (Digital)" is a range, "Title Vol. 3 - 10 Years After" is volume 3. VolumeRange
    // then drops an end that reads as a year or sits implausibly far past the start.
    // The lookbehind is "\b that also breaks on an underscore": older scanlation sets name every
    // file "Narutaru_vol.03", and _ is a word character, so \b found no boundary in front of the
    // marker and not one of them parsed. Any other letter or digit in front still blocks the
    // match, which is what keeps "Revolution" out of the volume pattern.
    [GeneratedRegex(@"(?<![a-z0-9])v(?:ol(?:ume)?)?\.?[\s_]*([0-9]+)(?:(?:-|\s+-\s*(?=v|[0-9]+\s*(?:$|[(\[+,]|(?:complete|end)\b)))(?:v(?:ol)?\.?[\s_]*)?([0-9]+))?", RegexOptions.IgnoreCase)]
    internal static partial Regex VolumePattern();
    // The "h" is optional because a bare "c049" is the scanlation convention, and this has to accept
    // the markers VolumeChapterScanner reads off the page names inside an archive: when the two
    // disagreed, an archive whose own name said c001 parsed as nothing at all while its pages parsed
    // fine. The scanner is stricter (it also refuses digits running into a hex letter, for hashed
    // page names), which a file name has no need for. The lookbehind is what keeps "Comic" and
    // "Arc049" out. A range takes a bare
    // hyphen only: Maki's own names put " - " between the number and the chapter title, and
    // "Ch.10 - 15 Years Later" is chapter 10, not 10 to 15.
    [GeneratedRegex(@"(?<![a-z0-9])c(?:h(?:apter)?)?\.?[\s_]*([0-9]+(?:\.[0-9]+)?)(?:-(?:c(?:h(?:apter)?)?\.?)?([0-9]+(?:\.[0-9]+)?))?", RegexOptions.IgnoreCase)]
    internal static partial Regex ChapterPattern();
    [GeneratedRegex(@"(?:^|[\s_])#?([0-9]+(?:\.[0-9]+)?)\s*$")]
    private static partial Regex TrailingNumberPattern();
    private static readonly string[] ArchiveExtensions =
        [".cbz", ".cbr", ".cb7", ".cbt", ".zip", ".rar", ".7z", ".tar", ".pdf", ".epub"];
    public static string CleanFolderTitle(string folderName) {
        var cleaned = TagGroups().Replace(folderName, string.Empty).Trim();
        return cleaned.Length > 0 ? cleaned : folderName.Trim();
    }

    public static ParsedReleaseFile ParseFileName(string fileName, NameParsingProfile? profile = null) {
        profile ??= NameParsingProfile.Current;
        var name = Normalize(Path.GetFileName(fileName));
        var extension = Path.GetExtension(name);
        if (ArchiveExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) name = name[..^extension.Length];
        // Strip release tags first so "(2024)" and "(f)" never read as numbers. A name that says
        // nothing without them is then retried whole, because the only marker it carries may be
        // inside a bracket — "My Series (v01).cbz" had its volume stripped off and was dropped as
        // unrecognized. The retry is deliberately the fallback rather than the first attempt: "(v2)"
        // marks a second scan of a chapter file, and a name that already parses must not pick up a
        // volume from one.
        var tags = ExtractTags(name);
        var stripped = TagGroups().Replace(name, string.Empty).Trim();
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
        var bare = TagGroups().Replace(name, string.Empty).Trim();
        return bare.Length > 0 && !bare.Any(char.IsWhiteSpace) && bare.IndexOfAny(['.', '_']) >= 0;
    }

    private static string? SceneGroup(string name) {
        if (!IsSceneStyle(name)) return null;
        var suffix = SceneSuffix().Match(TagGroups().Replace(name, string.Empty).Trim());
        if (!suffix.Success) return null;
        // The group is the last run of segments that could be part of a name: "v01-02-Danke-Empire" gives
        // "Danke-Empire", while "v01-Part-2-GROUP" gives "GROUP", since a number, marker or noise word
        // ends whatever title words came before it. A single letter counts as a name part ("A-Team").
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

    private const int MinYearLikeVolume = 1900;
    private const int MaxVolumeSpan = 300;
    internal static decimal? TryDecimal(string digits) =>
        decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static int? TryInt(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static int? MarkerInt(string text) => TryInt(text) ?? CjkNumeral.Parse(text);
    private static decimal? MarkerDecimal(string text) => TryDecimal(text) ?? CjkNumeral.Parse(text);
    private static ParsedReleaseFile ParseCleanedName(string stripped, NameParsingProfile profile) {
        // Explicit chapter marker wins ("Chapter 0001", "Ch. 10.5").
        var chapter = profile.ChapterMatches(stripped).FirstOrDefault();
        if (chapter is not null && ChapterRange(chapter) is var (number, _)) {
            var volumeForChapter = profile.VolumeMatches(stripped).FirstOrDefault();
            return new ParsedReleaseFile(number, volumeForChapter is not null ? MarkerInt(volumeForChapter.Groups[1].Value) : null, null);
        }
        // Volume marker ("v01", "v01-02", "Vol. 3").
        var volume = profile.VolumeMatches(stripped).FirstOrDefault();
        if (volume is not null && VolumeRange(volume) is var (start, end)) return new ParsedReleaseFile(null, start, end);
        // Bare trailing number after the title ("Dandadan 148", "Title 049.1").
        var trailing = TrailingNumberPattern().Match(stripped);
        if (trailing.Success && TryDecimal(trailing.Groups[1].Value) is { } trailingNumber)
            return new ParsedReleaseFile(trailingNumber, null, null);
        return new ParsedReleaseFile(null, null, null);
    }
}
