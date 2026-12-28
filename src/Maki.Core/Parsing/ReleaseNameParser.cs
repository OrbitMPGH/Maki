using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Maki.Core.Parsing;

/// <summary>
/// What a library CBZ file name parsed into. A file is either a chapter file
/// (Number set), a volume compilation (Volume set, optionally VolumeEnd for
/// ranges like "v01-02"), or unrecognized (nothing set).
/// </summary>
public record ParsedReleaseFile(decimal? Number, int? Volume, int? VolumeEnd)
{
    public bool IsChapter => Number is not null;
    public bool IsVolume => Number is null && Volume is not null;
    public bool IsRecognized => Number is not null || Volume is not null;

    /// <summary>Last chapter of a file named for a range ("c006-014"); null when it names one chapter.</summary>
    public decimal? NumberEnd { get; init; }

    /// <summary>
    /// First and last chapter of a name that gives a range of them, for a volume ("c006-014 (v02)") as well as
    /// for a chapter file ("c001-010"). Null for a single chapter and its split ("c049-049.5").
    /// </summary>
    public (decimal First, decimal Last)? Chapters { get; init; }

    /// <summary>"c006-014.5" names 6, 7 … 14 and 14.5: the whole numbers, and the ends as written.</summary>
    public IReadOnlyList<decimal> NamedChapters
    {
        get
        {
            if (Chapters is not var (first, last))
            {
                return [];
            }

            var numbers = new SortedSet<decimal> { first, last };
            for (var n = decimal.Ceiling(first); n <= last; n++)
            {
                numbers.Add(n);
            }

            return [.. numbers];
        }
    }

    /// <summary>
    /// The chapters the file holds: what its page names mark, else the <paramref name="known"/> ones inside the
    /// range its name gives. A chapter file never holds more than that range, whatever its pages are called.
    /// </summary>
    public IReadOnlyList<decimal> Contents(IReadOnlyList<decimal> markers, IEnumerable<decimal?> known)
    {
        if (Chapters is not var (first, last) || (IsVolume && markers.Count > 0))
        {
            return markers;
        }

        bool Inside(decimal n) => n >= first && n <= last;
        var marked = markers.Where(Inside).ToList();
        return marked.Count > 0 ? marked : [.. known.OfType<decimal>().Where(Inside).Distinct().Order()];
    }

    /// <summary>Whether the name covers a chapter with this number and volume: its range when it gives one.</summary>
    public bool Names(decimal? number, int? volume) =>
        Chapters is var (first, last) ? number >= first && number <= last
        : IsChapter ? number == Number
        : IsVolume && volume >= Volume && volume <= (VolumeEnd ?? Volume);

    /// <summary>"Ch.12", "Ch.1-5", "Vol.2", "Vol.1-2" or "Vol.2 Ch.6-10"; null for an unrecognized name.</summary>
    public string? Label
    {
        get
        {
            static string Text(decimal n) => n.ToString("0.###", CultureInfo.InvariantCulture);
            var chapters = Chapters is var (first, last) ? $"Ch.{Text(first)}-{Text(last)}"
                : Number is { } number ? $"Ch.{Text(number)}" : null;
            if (!IsVolume)
            {
                return chapters;
            }

            var volume = VolumeEnd is { } end && end != Volume ? $"Vol.{Volume}-{end}" : $"Vol.{Volume}";
            return chapters is null ? volume : $"{volume} {chapters}";
        }
    }

    /// <summary>
    /// Trimmed contents of every parenthesised or bracketed group in the file name, in order of
    /// appearance: "(2024) (Digital) (1r0n)" becomes ["2024", "Digital", "1r0n"]. Read by
    /// <c>ReleaseTags</c> to tell a release's year, group and digital flag apart. Defaults to
    /// empty so the positional constructor keeps working for callers that don't care about tags.
    /// </summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}

/// <summary>
/// Parses release-style names found in existing libraries:
///   folders: "Dandadan (Digital) (1r0n)", "Title [J-Novel Club] [Group]", "Title (2023-2026) (...)"
///   files:   "Title Chapter 0001.cbz", "Dandadan 148 (2024) (Digital) (1r0n).cbz",
///            "Title 049.1 (...).cbz", "Title v01 (Digital-Compilation) (Oak).cbz",
///            "Title v01-02 (2022) (Digital) (1r0n) (f).cbz", "Title_vol.03.rar",
///            "Title (v01).cbz", "Title vol.1" (no extension)
/// </summary>
public static partial class ReleaseNameParser
{
    [GeneratedRegex(@"\s*[\(\[【][^\)\]】]*[\)\]】]")]
    internal static partial Regex TagGroups();

    [GeneratedRegex(@"-([\p{L}\p{N}]+(?:-[\p{L}\p{N}]+)*)$")]
    private static partial Regex SceneSuffix();

    // Words that follow a hyphen in a title ("My_Series_Ch.001-Special") rather than naming a group.
    private static readonly HashSet<string> NotAGroup = new(StringComparer.OrdinalIgnoreCase)
    {
        "Special", "Extra", "Extras", "Omake", "Bonus", "Final", "Oneshot"
    };

    // A volume range takes a bare hyphen, or a spaced one when the end carries its own v/vol marker
    // or is a number that closes the name or runs into a tag, "+", "," or "Complete"/"END":
    // "Vol. 1 - 41 (Digital)" is a range, "Title Vol. 3 - 10 Years After" is volume 3. VolumeRange
    // then drops an end that reads as a year or sits implausibly far past the start.
    // The lookbehind is "\b that also breaks on an underscore": older scanlation sets name every
    // file "Narutaru_vol.03", and _ is a word character, so \b found no boundary in front of the
    // marker and not one of them parsed. Any other letter or digit in front still blocks the
    // match, which is what keeps "Revolution" out of the volume pattern.
    // A capital V with a space after it is a numeral in the title ("World War V 001"), and a decimal
    // ("v04.5") is a volume of its own that must not stand in for volume 4 (see DecimalVolume).
    [GeneratedRegex(@"(?<![a-z0-9])(?:vol(?:ume)?\.?[\s_]*#?|v\.[\s_]*|(?-i:v)[\s_]*|v)((?>[0-9]+))(?!\.[0-9]{1,2}(?![\p{L}\p{N}]))(?:(?:-|\s+-\s*(?=v|[0-9]+\s*(?:$|[(\[+,]|(?:complete|end)\b)))(?:v(?:ol)?\.?[\s_]*)?([0-9]+))?", RegexOptions.IgnoreCase)]
    internal static partial Regex VolumePattern();

    // The "h" is optional because a bare "c049" is the scanlation convention, and this has to accept
    // the markers VolumeChapterScanner reads off the page names inside an archive: when the two
    // disagreed, an archive whose own name said c001 parsed as nothing at all while its pages parsed
    // fine. The scanner is stricter (it also refuses digits running into a hex letter, for hashed
    // page names), which a file name has no need for. The lookbehind is what keeps "Comic" and
    // "Arc049" out. A range takes a bare
    // hyphen only: Maki's own names put " - " between the number and the chapter title, and
    // "Ch.10 - 15 Years Later" is chapter 10, not 10 to 15.
    // Digits running into a hexadecimal rest ("_c48a1b") are the hash a downloader put behind the name.
    [GeneratedRegex(@"(?<![a-z0-9])(?:c(?:h(?:apter)?)?|ep(?:isode)?)(?:\.?[\s_]*#?|(?<=chapter|episode)-)((?>[0-9]+(?:\.[0-9]+)?))(?![a-f][0-9a-f]*[0-9])(?:-(?:(?:c(?:h(?:apter)?)?|ep(?:isode)?)\.?)?([0-9]+(?:\.[0-9]+)?))?", RegexOptions.IgnoreCase)]
    internal static partial Regex ChapterPattern();

    /// <summary>"v04.5", "Vol. 2.10": a half volume or a split one. Chapter files hold decimals, volumes do not.</summary>
    [GeneratedRegex(@"(?<![a-z0-9])v(?:ol(?:ume)?)?\.?[\s_]*([0-9]+\.[0-9]{1,2})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    internal static partial Regex DecimalVolume();

    // Western numbering: "Batgirls - #007 - One Way Or Another, Part 1 of 2", "v02 - Issue 001 - Chapter 9 Redemption".
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:issue[\s_]*#?|#)([0-9]+(?:\.[0-9]+)?)(?![\p{L}\p{N}.])", RegexOptions.IgnoreCase)]
    private static partial Regex IssuePattern();

    // "My #1 Fan v05", "My #1 Fan - v05": words on both sides and no other dash, so the number belongs to the
    // title in front of the volume or the padded chapter number.
    [GeneratedRegex(@"^[^#]*[\p{L}\p{N}][\s_]+#[1-9][0-9]*[\s_]+\p{L}[^-]*(?:-[\s_]*)?$")]
    private static partial Regex TitleIssue();

    // "My #1 Fan 012". Padded only: "Batman #7 Part 2" is issue 7.
    [GeneratedRegex(@"[\s_]0[0-9]+(?:\.[0-9]+)?[a-c]?\s*$")]
    private static partial Regex PaddedEnd();

    // The letter of a split chapter: "10a", "Ch. 153b", "397bis". Never the "x1" of "c006-014x1".
    [GeneratedRegex(@"^(?:([a-eA-E])|(bis))(?![\p{L}\p{N}])")]
    private static partial Regex LetterPart();

    [GeneratedRegex(@"(?:^|[\s_])#?([0-9]+)([a-c])$")]
    private static partial Regex TrailingLetteredNumber();

    // A number the name says belongs to something beside the chapters. "Special" and "Extra" are left
    // out: they end real titles ("Pokémon Special 12", "Fate/Extra 5").
    [GeneratedRegex(@"(?:^|[\s_-])(?:one[\s_-]?shot|annual|omake|artbook|SP)[\s_]*#?[0-9]+$", RegexOptions.IgnoreCase)]
    private static partial Regex SideNumber();

    [GeneratedRegex(@"(?:^|[\s_-])omnibus[\s_]*#?([0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex OmnibusNumber();

    // "001 Title", "289 - The Light At The End": only a padded number or one set off by a dash, since
    // titles start with numbers too ("7 Seeds", "100 Bullets").
    [GeneratedRegex(@"^#?(?:(0[0-9]+(?:\.[0-9]+)?)[\s_]+(?:-[\s_]*)?|([0-9]+(?:\.[0-9]+)?)[\s_]+-[\s_]+)(?=\S*\p{L})")]
    private static partial Regex LeadingNumber();

    // "Soulmate - 01. Time Travel!", "Title - 012 - The Fall"
    [GeneratedRegex(@"\s-\s+([0-9]{2,4}(?:\.[0-9]+)?)(?:\.\s+|\s+-\s+)\S")]
    private static partial Regex MiddleNumber();

    [GeneratedRegex(@"^(?:19|20)[0-9]{2}$")]
    private static partial Regex YearLike();

    // The six hexadecimal digits Mihon puts behind a file name. All digits only count as one behind another number.
    [GeneratedRegex(@"_(?:(?!c[0-9]{5}$)(?=[0-9]*[a-f])(?=[a-f]*[0-9])[0-9a-f]{6}|(?<=[0-9]_)[0-9]{6})$")]
    private static partial Regex HashSuffix();

    // "Ch. 12 v2", "c012-015 v2", "012 v2": a second scan of those chapters, not volume 2.
    [GeneratedRegex(@"(?<=(?<![a-z0-9])(?:(?:c(?:h(?:apter)?)?|ep(?:isode)?)\.?[\s_]*[0-9]+(?:\.[0-9]+)?(?:-[0-9]+(?:\.[0-9]+)?)?|0[0-9]+(?:\.[0-9]+)?))[\s_]*v[2-9]$", RegexOptions.IgnoreCase)]
    private static partial Regex ScanVersion();

    // Comiket's own numbering, "(C90) [Circle] Title": the event a book was sold at.
    [GeneratedRegex(@"^C[1-9][0-9]{1,2}$")]
    private static partial Regex ComiketTag();

    [GeneratedRegex(@"(?<=(?:(?<![a-z])(?:ch|ep)\.?|chapter|episode|\#|[0-9])[\s_]*)[¼½¾]", RegexOptions.IgnoreCase)]
    private static partial Regex Fraction();

    [GeneratedRegex(@"(?:^|[\s_])#?([0-9]+(?:\.[0-9]+)?)\s*$")]
    private static partial Regex TrailingNumberPattern();

    /// <summary>
    /// The extensions a trailing <c>.something</c> is allowed to be. <c>GetFileNameWithoutExtension</c>
    /// treats any of them as one, so "My Series vol.1" with no extension at all came back as
    /// "My Series vol" and lost the only number it had.
    /// </summary>
    private static readonly string[] ArchiveExtensions =
        [".cbz", ".cbr", ".cb7", ".cbt", ".zip", ".rar", ".7z", ".tar", ".pdf", ".epub"];

    /// <summary>Strips release tags from a folder name, leaving a searchable series title.</summary>
    public static string CleanFolderTitle(string folderName)
    {
        var cleaned = StripTags(folderName, string.Empty).Trim();
        if (HasTitle(cleaned, NameParsingProfile.Current))
        {
            return cleaned;
        }

        return LeadingBracket(folderName) is { } title ? $"[{title}]" : cleaned.Length > 0 ? cleaned : folderName.Trim();
    }

    /// <summary>
    /// The name without its release tags. A "(...)" with more of the title after it belongs to the title
    /// ("Rent-A-(Really Shy!)-Girlfriend v01"), and without it the name is another series'.
    /// </summary>
    internal static string StripTags(string name, string with) =>
        TagGroups().Replace(name, m => IsPartOfTitle(name, m) ? m.Value : with);

    private static bool IsPartOfTitle(string name, Match group)
    {
        var bracket = group.Value.TrimStart();
        if (bracket[0] != '(' || bracket.Length < 3 || !IsWord(bracket[1..^1].Trim()) ||
            !TagGroups().Replace(name[..group.Index], string.Empty).Any(char.IsLetter))
        {
            return false;
        }

        var rest = name[(group.Index + group.Length)..].TrimStart(' ', '-', '_');
        var word = new string(rest.TakeWhile(c => char.IsLetterOrDigit(c) || c is '\'' or '’').ToArray());
        return word.Length > 0 && char.IsLetter(word[0]) && (word.Length == 1 || IsWord(word)) &&
               !NameParsingProfile.AllLanguages.VolumeMatches(rest)
                   .Concat(NameParsingProfile.AllLanguages.ChapterMatches(rest)).Any(m => m.Index == 0);

        // Not a year, a language, "Digital" or anything else that describes the release.
        static bool IsWord(string text) => text.Any(char.IsLetter) &&
            (ReleaseTags.Group([text]) is not null || text.Length == 1 && !char.IsAsciiLetter(text[0]));
    }

    // "001", "01-16". Not "86", which is a title.
    [GeneratedRegex(@"^\s*#?(0[0-9]+(?:\.[0-9]+)?|[0-9]+\s*-\s*[0-9]+)\s*$")]
    internal static partial Regex NumbersOnly();

    /// <summary>Whether anything is left of a tag-stripped name besides volume and chapter numbers.</summary>
    private static bool HasTitle(string stripped, NameParsingProfile profile)
    {
        var chars = stripped.ToCharArray();
        foreach (var marker in profile.VolumeMatches(stripped).Concat(profile.ChapterMatches(stripped)))
        {
            Array.Fill(chars, ' ', marker.Index, marker.Length);
        }

        return chars.Any(char.IsLetterOrDigit) && !NumbersOnly().IsMatch(stripped);
    }

    /// <summary>The title of a name whose title is itself in brackets: "[Oshi no Ko] v01 (2023) (Digital)".</summary>
    internal static string? LeadingBracket(string name)
    {
        var first = TagGroups().Match(name);
        if (!first.Success || name[..first.Index].Trim().Length > 0)
        {
            return null;
        }

        var inner = first.Value.Trim()[1..^1].Trim();
        return ReleaseTags.Group([inner]) is null ? null : inner;
    }

    /// <summary>Parses a CBZ file name (with or without extension) into chapter/volume info.</summary>
    /// <param name="profile">The marker languages to read; null means <see cref="NameParsingProfile.Current"/>.</param>
    public static ParsedReleaseFile ParseFileName(string fileName, NameParsingProfile? profile = null)
    {
        profile ??= NameParsingProfile.Current;
        var name = Normalize(DecimalFractions(Path.GetFileName(fileName)));
        var extension = Path.GetExtension(name);
        if (ArchiveExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            name = name[..^extension.Length];
        }

        // Strip release tags first so "(2024)" and "(f)" never read as numbers. A name that says
        // nothing without them is then retried whole, because the only marker it carries may be
        // inside a bracket — "My Series (v01).cbz" had its volume stripped off and was dropped as
        // unrecognized. The retry is deliberately the fallback rather than the first attempt: "(v2)"
        // marks a second scan of a chapter file, and a name that already parses must not pick up a
        // volume from one.
        var tags = ExtractTags(name);
        name = HashSuffix().Replace(name, string.Empty);
        var stripped = TagGroups().Replace(name, string.Empty).Trim();
        var parsed = ParseCleanedName(stripped, profile);
        if (!parsed.IsRecognized && tags.Count > 0)
        {
            parsed = ParseCleanedName(
                TagGroups().Replace(name, m => NamesNoContents(m.Value.Trim()[1..^1].Trim(), profile) ? string.Empty : m.Value).Trim(),
                profile);
        }

        if (!parsed.IsRecognized && profile.DecimalVolumes(name).Count == 0)
        {
            parsed = UnmarkedNumber(stripped) is { } unmarked ? new ParsedReleaseFile(unmarked, null, null) : parsed;
        }

        return AsRange(parsed with { Tags = tags });
    }

    /// <summary>
    /// A bracket whose digits are not what the file holds: an event ("C90"), a group whose name starts like
    /// a marker ("c1fi7"), or a place between two chapters ("between chapter 083 and ch084").
    /// </summary>
    private static bool NamesNoContents(string tag, NameParsingProfile profile)
    {
        if (ComiketTag().IsMatch(tag)) return true;
        var chapters = profile.ChapterMatches(tag);
        if (chapters.Count > 1) return true;
        return chapters is [var only] && only.Index + only.Length is var end && end < tag.Length && char.IsLetterOrDigit(tag[end]) &&
               LetteredPart(tag[end..]) is null;
    }

    /// <summary>A number in a place that only means one when nothing else in the name does.</summary>
    private static decimal? UnmarkedNumber(string name)
    {
        if (SideNumber().IsMatch(name)) return null;
        var leading = LeadingNumber().Match(name);
        var match = leading.Success ? leading.Groups[leading.Groups[1].Success ? 1 : 2] : MiddleNumber().Match(name).Groups[1];
        return match.Success && !YearLike().IsMatch(match.Value) ? TryDecimal(match.Value) : null;
    }

    /// <summary>"Ch. ½" is 0.5 and "Ch. 1½" is 1.5. Left alone elsewhere, for "Ranma ½".</summary>
    internal static string DecimalFractions(string text) =>
        text.AsSpan().IndexOfAny('¼', '½', '¾') < 0
            ? text
            : Fraction().Replace(text, m =>
                (m.Index > 0 && char.IsAsciiDigit(text[m.Index - 1]) ? "" : "0") +
                m.Value switch { "¼" => ".25", "½" => ".5", _ => ".75" });

    /// <summary>
    /// What a letter behind a chapter's number adds to it: "10a" is 10.1 and "10b" 10.2, the way Maki
    /// numbers the parts of a split chapter, and "397bis" 397.2. Null without one.
    /// </summary>
    internal static decimal? LetteredPart(string afterNumber)
    {
        var match = LetterPart().Match(afterNumber);
        return !match.Success ? null : match.Groups[2].Success ? 0.2m : (char.ToLowerInvariant(match.Groups[1].Value[0]) - 'a' + 1) * 0.1m;
    }

    /// <summary>Past this a range is a year or a typo rather than contents.</summary>
    private const int MaxRange = 1500;

    // Two digits at least: "(v2)" marks a second scan of the same chapters, not volume 2.
    [GeneratedRegex(@"^v(?:ol\.?\s*)?([0-9]{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeTag();

    /// <summary>
    /// "Title - c006-014x1 (v02) [dig].zip" is volume 2 under its chapter numbers. Read as a chapter file it
    /// would back chapter 6 alone.
    /// </summary>
    private static ParsedReleaseFile AsRange(ParsedReleaseFile parsed)
    {
        if (parsed is not { Number: { } first, NumberEnd: { } last } || last - first is < 1 or > MaxRange)
        {
            return parsed;
        }

        parsed = parsed with { Chapters = (first, last) };
        var volume = parsed.Volume ?? parsed.Tags
            .Select(t => VolumeTag().Match(t))
            .Where(m => m.Success)
            .Select(m => (int?)int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .FirstOrDefault();
        return volume is null ? parsed : parsed with { Number = null, NumberEnd = null, Volume = volume };
    }

    /// <summary>
    /// Folds fullwidth digits, letters and brackets to ASCII, which Japanese and Chinese names use
    /// freely. Done once on the way in, never on a copy: the title parser cuts the name by match
    /// positions, and NFKC can change a string's length.
    /// </summary>
    internal static string Normalize(string name)
    {
        try
        {
            return name.IsNormalized(NormalizationForm.FormKC) ? name : name.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }

    /// <summary>
    /// The trimmed inner text of every "(...)"/"[...]" group <see cref="TagGroups"/> matches, in order,
    /// then the <see cref="SceneGroup"/> if there is one, so a bracketed group still wins.
    /// </summary>
    internal static IReadOnlyList<string> ExtractTags(string name)
    {
        var tags = TagGroups().Matches(name)
            .Where(m => !IsPartOfTitle(name, m))
            .Select(m => m.Value.Trim())
            .Select(v => v.Length >= 2 ? v[1..^1].Trim() : v)
            .ToList();
        if (SceneGroup(name) is { } group)
        {
            tags.Add(group);
        }

        return tags;
    }

    /// <summary>
    /// A scene release joins its words with dots or underscores and no spaces:
    /// "Series.Name.T29.Author.FR.[CBZ]-GROUP". A plain hyphenated title like "Chainsaw-Man" is not one.
    /// </summary>
    internal static bool IsSceneStyle(string name)
    {
        var bare = TagGroups().Replace(name, string.Empty).Trim();
        return bare.Length > 0 && !bare.Any(char.IsWhiteSpace) && bare.IndexOfAny(['.', '_']) >= 0;
    }

    /// <summary>
    /// The "-GROUP" a scene release ends in. Without it the only tag such a name has is often "[CBZ]",
    /// which used to be read as the group. A suffix with no letter ("T01-02") or one that is a
    /// marker or a noise word is not a group.
    /// </summary>
    private static string? SceneGroup(string name)
    {
        if (!IsSceneStyle(name)) return null;

        var suffix = SceneSuffix().Match(TagGroups().Replace(name, string.Empty).Trim());
        if (!suffix.Success)
        {
            return null;
        }

        // The group is the last run of segments that could be part of a name: "v01-02-Danke-Empire" gives
        // "Danke-Empire", while "v01-Part-2-GROUP" gives "GROUP", since a number, marker or noise word
        // ends whatever title words came before it. A single letter counts as a name part ("A-Team").
        var segments = suffix.Groups[1].Value.Split('-');
        static bool Noise(string seg) =>
            !seg.Any(char.IsLetter) || NotAGroup.Contains(seg) || (seg.Length > 1 && ReleaseTags.Group([seg]) is null);
        var end = segments.Length;
        while (end > 0 && Noise(segments[end - 1]))
        {
            end--;
        }

        var start = end;
        while (start > 0 && !Noise(segments[start - 1]))
        {
            start--;
        }

        if (start >= end)
        {
            return null;
        }

        var candidate = string.Join('-', segments[start..end]);
        if (!candidate.Any(char.IsLetter) || NotAGroup.Contains(candidate))
        {
            return null;
        }

        return ReleaseTags.Group([candidate]);
    }

    /// <summary>First and last number of a <see cref="ChapterPattern"/> match; End is null unless it is a real, ascending range.</summary>
    /// <remarks>Null when the digits overflow, so a nonsense run reads as no marker rather than throwing.</remarks>
    internal static (decimal Start, decimal? End)? ChapterRange(Match match)
    {
        if (MarkerDecimal(match.Groups[1].Value) is not { } start) return null;
        if (!match.Groups[2].Success) return (start, null);
        var end = MarkerDecimal(match.Groups[2].Value);
        return end > start ? (start, end) : (start, null);
    }

    /// <summary>First and last volume of a <see cref="VolumePattern"/> match; End is null for a single volume.</summary>
    /// <remarks>Null when the digits overflow, so a nonsense run reads as no marker rather than throwing.</remarks>
    internal static (int Start, int? End)? VolumeRange(Match match)
    {
        if (MarkerInt(match.Groups[1].Value) is not { } start) return null;
        var end = match.Groups[2].Success ? MarkerInt(match.Groups[2].Value) : null;
        if (end > start && end < MinYearLikeVolume && end - start <= MaxVolumeSpan) return (start, end);
        if (match.Groups["all"].Success && !match.Groups[2].Success && start > 1 && start - 1 <= MaxVolumeSpan)
        {
            return (1, start);
        }

        return (start, null);
    }

    private const int MinYearLikeVolume = 1900;
    private const int MaxVolumeSpan = 300;

    internal static decimal? TryDecimal(string digits) =>
        decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static int? TryInt(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>A marker's number: digits, or a CJK numeral the suffix patterns let through.</summary>
    private static int? MarkerInt(string text) => TryInt(text) ?? CjkNumeral.Parse(text);

    private static decimal? MarkerDecimal(string text) => TryDecimal(text) ?? CjkNumeral.Parse(text);

    [GeneratedRegex(@"^[\s_]+-[\s_]")]
    private static partial Regex DashNext();

    [GeneratedRegex(@"^[\s_]*v[2-9][\s_]*$", RegexOptions.IgnoreCase)]
    private static partial Regex BareVersion();

    [GeneratedRegex(@"^(?:chapter|(episode))", RegexOptions.IgnoreCase)]
    private static partial Regex SpelledOut();

    [GeneratedRegex(@"\p{L}[\p{L}'’]*")]
    private static partial Regex Word();

    /// <summary>
    /// The first chapter marker, unless it is part of the title: "Re:ZERO, Chapter 4 The Sanctuary and the
    /// Witch of Greed Ch.10" is chapter 10, and with "Vol.1" at the end it is a volume. Told by the word
    /// spelled out, then at least three words, then another marker. With a dash behind the number the words
    /// are the chapter's own title: "Berserk Chapter 12 - The Black Swordsman v2". An episode with any
    /// words between it and a volume belongs to the title, dash or not: "Umineko Episode 1 - Legend of the Golden Witch v01".
    /// Only an unpadded "v2" is a corrected scan of the episode, under the same rule as for a chapter: "Episode 110 Finale v2".
    /// </summary>
    /// <param name="titleOnly">The name's only chapter marker belongs to the title.</param>
    private static Match? ChapterMarker(string text, NameParsingProfile profile, out bool titleOnly)
    {
        titleOnly = false;
        var chapters = profile.ChapterMatches(text);
        if (chapters.Count == 0) return null;
        var first = chapters[0];
        var spelled = SpelledOut().Match(first.Value);
        if (!spelled.Success) return first;

        var after = first.Index + first.Length;
        bool InTitle(Match next, int words = 3) => next.Index > after && Word().Count(text[after..next.Index]) >= words;
        var ownTitle = DashNext().IsMatch(text[after..]);
        if (chapters.Skip(1).FirstOrDefault(m => InTitle(m) && !(ownTitle && SpelledOut().IsMatch(m.Value))) is { } own) return own;
        titleOnly = chapters.Count == 1 && profile.VolumeMatches(text) is [.., var volume] &&
                    (spelled.Groups[1].Success && !BareVersion().IsMatch(volume.Value)
                        ? InTitle(volume, words: 1)
                        : !ownTitle && InTitle(volume));
        return titleOnly ? null : first;
    }

    private static ParsedReleaseFile ParseCleanedName(string stripped, NameParsingProfile profile)
    {
        stripped = ScanVersion().Replace(stripped, string.Empty);

        // Explicit chapter marker wins ("Chapter 0001", "Ch. 10.5").
        var chapter = ChapterMarker(stripped, profile, out var titleOnly);
        if (chapter is not null && ChapterRange(chapter) is var (number, numberEnd))
        {
            if (numberEnd is null && number == decimal.Truncate(number) &&
                LetteredPart(stripped[(chapter.Index + chapter.Length)..]) is { } part)
            {
                number += part;
            }

            var volumeForChapter = profile.VolumeMatches(stripped).FirstOrDefault();
            return new ParsedReleaseFile(
                number,
                volumeForChapter is not null ? MarkerInt(volumeForChapter.Groups[1].Value) : null,
                null) { NumberEnd = numberEnd };
        }

        // Volume marker ("v01", "v01-02", "Vol. 3").
        var volume = profile.VolumeMatches(stripped).FirstOrDefault();
        if (volume is null && OmnibusNumber().Match(stripped) is { Success: true } omnibus && TryInt(omnibus.Groups[1].Value) is { } book)
        {
            return new ParsedReleaseFile(null, book, null);
        }

        if (!titleOnly && IssuePattern().Match(stripped) is { Success: true } issue && !SideNumber().IsMatch(stripped) &&
            !((volume ?? PaddedEnd().Match(stripped)) is { Success: true } own && TitleIssue().IsMatch(stripped[..own.Index])) &&
            (volume is null || issue.Index >= volume.Index + volume.Length || issue.Index + issue.Length <= volume.Index) &&
            TryDecimal(issue.Groups[1].Value) is { } issueNumber)
        {
            return new ParsedReleaseFile(issueNumber, volume is null ? null : MarkerInt(volume.Groups[1].Value), null);
        }

        if (volume is not null && VolumeRange(volume) is var (start, end))
        {
            return new ParsedReleaseFile(null, start, end);
        }

        if (profile.DecimalVolumes(stripped).Count > 0 || SideNumber().IsMatch(stripped))
        {
            return new ParsedReleaseFile(null, null, null);
        }

        if (TrailingLetteredNumber().Match(stripped) is { Success: true } lettered &&
            TryDecimal(lettered.Groups[1].Value) is { } letteredNumber)
        {
            return new ParsedReleaseFile(letteredNumber + LetteredPart(lettered.Groups[2].Value)!.Value, null, null);
        }

        // Bare trailing number after the title ("Dandadan 148", "Title 049.1").
        var trailing = TrailingNumberPattern().Match(stripped);
        if (trailing.Success && TryDecimal(trailing.Groups[1].Value) is { } trailingNumber)
        {
            return new ParsedReleaseFile(trailingNumber, null, null);
        }

        return new ParsedReleaseFile(null, null, null);
    }
}
