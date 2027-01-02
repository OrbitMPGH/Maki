using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Maki.Core.Parsing;

public record ParsedChapter(decimal? Number, int? Volume, bool IsOneShot, int? Part = null, int? SubPart = null)
{
    /// <summary>
    /// The number with its part folded in at the next decimal place ("9" part 2 is 9.2, "2.5" part 1
    /// is 2.51), so the parts of one chapter stay separate rows and never land on another chapter's
    /// number. A sub-part takes the place after that ("第60話後編②" is 60.32).
    /// </summary>
    public decimal? NumberWithPart => Number is { } number ? Append(Append(number, Part), SubPart) : null;

    private static decimal Append(decimal number, int? digit)
    {
        if (digit is not { } d)
        {
            return number;
        }

        // Dividing by 1.000... drops trailing zeros, so "9.0" counts as 9 and its part goes in the tenths.
        var trimmed = number / 1.0000000000000000000000000000m;
        var place = 0.1m;
        for (var i = 0; i < trimmed.Scale; i++)
        {
            place /= 10;
        }

        // Parts past nine go on behind the ninth (.91 to .99, then .991): a tenth part at .10 would be the
        // first one again, and a nineteenth at 1.0 the next chapter.
        return trimmed + (d <= 9 ? d : d <= 18 ? 9 + (d - 9) / 10m : 9.9m + (d - 18) / 100m) * place;
    }
}

/// <summary>
/// The single place chapter identifiers get parsed. Sources feed it whatever string
/// (and optional separate volume string) they have; nothing else in the app should
/// attempt its own chapter-number parsing.
/// </summary>
public static partial class ChapterNumberParser
{
    // "Episode 12" is how WeebCentral labels webtoons; read as a one-shot, every episode of a series
    // turned into its own unnumbered chapter.
    [GeneratedRegex(@"(?:\b(?:ch(?:apter)?|ep(?:isode)?)(?![a-z])[.・]?\s*)([0-9]+(?:\.[0-9]+|,[0-9]{1,2}(?![0-9]))?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChapterPattern();

    // "第12話", "【第14話(1)】", "第 13", "第5回" and "12話" as Japanese sources label them.
    [GeneratedRegex(@"第\s*([0-9]+(?:\.[0-9]+)?)\s*(?:[話回]|$|[:\s])|([0-9]+(?:\.[0-9]+)?)\s*話")]
    private static partial Regex JapaneseChapterPattern();

    // A label that is only a volume ("1巻", "第12巻"), not one that mentions one ("2巻発売記念").
    [GeneratedRegex(@"^(?:第\s*)?([0-9]+)\s*巻(?:\s|$)")]
    private static partial Regex JapaneseVolumePattern();

    // "(Volume) 隣のステラ(1)": a source that marks its volume rows with the word.
    [GeneratedRegex(@"^\s*\(volume\)[^0-9]*([0-9]+)\s*\)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeMarkedPattern();

    // "1【電子限定特典付き】", "スタジオカバナ9【電子限定特典付き】", "(1)【電子限定特典付】": an ebook volume edition, a number and a bonus note.
    // A bare 限定 is not enough: "12【期間限定無料】" is a limited-time free chapter.
    [GeneratedRegex(@"^\s*[^0-9【】]{0,40}([0-9]+)\s*\)?\s*【[^】]*(?:特典|電子|限定版)[^】]*】\s*$")]
    private static partial Regex VolumeEditionPattern();

    // A part written right after the chapter number: "第9話 -1", "第2話(2)", "【episode22(2)】title".
    // No space after the hyphen, or "Ch. 5 - 3 Little Pigs" would be part 3.
    [GeneratedRegex(@"^\s*(?:[-ー]([1-9])|\(\s*([1-9])\s*\))(?![0-9])")]
    private static partial Regex AdjacentPartPattern();

    // A part closing the label after the title: "episode4 制御不能な恋心(2)". One digit only, since a
    // chapter is never split ten ways and "Lv(10)" is part of a title.
    [GeneratedRegex(@"\(\s*([1-9])\s*\)\s*[】\]]?\s*$")]
    private static partial Regex TrailingPartPattern();

    // "前編", "中編", "後編": the first, middle and last part of a chapter.
    [GeneratedRegex("([前中後])編")]
    private static partial Regex PartWordPattern();

    // A circled digit after the number or a part word: "第2話②", "第60話後編②", and the dingbat
    // variant ComicWalker uses on some series ("第69話➁"). Read before NFKC, which folds it to a digit.
    [GeneratedRegex(@"(?<=[話回編0-9０-９]\s*)[①-⑨➀-➈]")]
    private static partial Regex CircledPartPattern();

    // "第二十九章　フィッシュフライ④", "第6章", "第一話"
    [GeneratedRegex(@"^\s*第\s*(?:([0-9]+)|([一二三四五六七八九十百]+))\s*[章話回]")]
    private static partial Regex SectionPattern();

    [GeneratedRegex(@"[①-⑳➀-➉](?=\s*$)")]
    private static partial Regex ClosingCircledPattern();

    [GeneratedRegex(@"^\s*#?([0-9]+(?:\.[0-9]+|,[0-9]{1,2}(?![0-9]))?)\s*(?:[-:–].*)?$")]
    private static partial Regex BareNumberPattern();

    [GeneratedRegex(@"^\s*#?([0-9]+)([a-e]|bis)\s*(?:[-:–].*)?$")]
    private static partial Regex LetteredNumberPattern();

    [GeneratedRegex(@"^([0-9]+),([0-9]{1,2})$")]
    private static partial Regex CommaDecimal();

    [GeneratedRegex(@"\bvol(?:ume)?\b\.?\s*([0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumePattern();

    // "S2 - Chapter 5", "[Season 3] Ep. 1": numbering starts over with every season.
    [GeneratedRegex(@"^\s*[\[(]?(?:season\s*|s\.?\s*)([0-9]{1,2})[\])]?[\s:.,–-]*(?=(?:ch(?:apter)?|ep(?:isode)?)[.\s]*[0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonPattern();

    [GeneratedRegex(@"\bone[\s-]?shot\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OneShotPattern();

    // "/chapter-225", "one-piece-chapter-1187", "chapter-12-5/" and "chapter-12.5" (12.5), MangaKatana's "/c1050.5"
    [GeneratedRegex(@"(?:(?:^|[/-])chapter-([0-9]+)(?:[-.]([0-9]+))?|/c([0-9]+)(?:\.([0-9]+))?)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    /// <summary>The season <see cref="Parse"/> took for the volume of this label, null when the label names a volume or no season.</summary>
    internal static int? Season(string? label) =>
        label is not null && !VolumePattern().IsMatch(label) && SeasonPattern().Match(label) is { Success: true } season
            ? int.Parse(season.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;

    public static ParsedChapter Parse(string? chapterRaw, string? volumeRaw = null)
    {
        int? volume = TryParseVolume(volumeRaw);
        if (string.IsNullOrWhiteSpace(chapterRaw))
        {
            return new ParsedChapter(null, volume, IsOneShot: volume is null);
        }

        // A circled part comes out first, or NFKC turns "第2話②" into "第2話2". Fullwidth digits and
        // letters fold to ASCII, as the GigaViewer source already does for its own labels; otherwise a
        // fullwidth number reads as a titled one-shot.
        var circled = CircledPartPattern().Match(chapterRaw);
        int? circledPart = circled.Success ? CircledValue(circled.Value[0]) : null;
        var text = ReleaseNameParser
            .DecimalFractions(circled.Success ? chapterRaw.Remove(circled.Index, circled.Length) : chapterRaw)
            .Normalize(NormalizationForm.FormKC).Trim();

        if (OneShotPattern().IsMatch(text))
        {
            return new ParsedChapter(null, volume, IsOneShot: true);
        }

        // Only an explicit "Vol." marker counts when scanning chapter text —
        // a bare number here is the chapter, not a volume.
        if (volume is null)
        {
            var embedded = VolumePattern().Match(text);
            if (embedded.Success && int.TryParse(embedded.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var embeddedVolume))
            {
                volume = embeddedVolume;
            }
            else if (JapaneseVolumePattern().Match(text) is { Success: true } tankobon &&
                int.TryParse(tankobon.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tankobonVolume))
            {
                volume = tankobonVolume;
            }
            else if (SeasonPattern().Match(text) is { Success: true } season)
            {
                // Without it the seasons' chapters 1 read as one chapter and all but one were dropped.
                volume = int.Parse(season.Groups[1].Value, CultureInfo.InvariantCulture);
            }
        }

        // Direct decimal ("10", "10.5", "10,5"): the common case for API-backed sources.
        if (TryParseNumber(text) is { } direct)
        {
            return new ParsedChapter(direct, volume, false);
        }

        var chapterMatch = ChapterPattern().Match(text);
        if (chapterMatch.Success && TryParseNumber(chapterMatch.Groups[1].Value) is { } marked)
        {
            return WithParts(marked, volume, text, chapterMatch, circledPart);
        }

        var japanese = JapaneseChapterPattern().Match(text);
        if (japanese.Success &&
            TryParseNumber(japanese.Groups[japanese.Groups[1].Success ? 1 : 2].Value) is { } japaneseNumber)
        {
            return WithParts(japaneseNumber, volume, text, japanese, circledPart);
        }

        // "100 - The Ending", "#12", "5.5: Extras"
        var bare = BareNumberPattern().Match(text);
        if (bare.Success && TryParseNumber(bare.Groups[1].Value) is { } bareNumber)
        {
            return new ParsedChapter(bareNumber, volume, false);
        }

        if (volume is null)
        {
            var edition = VolumeMarkedPattern().Match(text);
            if (!edition.Success)
            {
                edition = VolumeEditionPattern().Match(text);
            }

            if (edition.Success && int.TryParse(edition.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var editionVolume))
            {
                volume = editionVolume;
            }
        }

        // "12a" on its own, the first half of a chapter posted in two.
        if (LetteredNumberPattern().Match(text) is { Success: true } split && TryParseNumber(split.Groups[1].Value) is { } whole)
        {
            return new ParsedChapter(whole + ReleaseNameParser.LetteredPart(split.Groups[2].Value)!.Value, volume, false);
        }

        // Unparseable: treat as a one-shot/special so it is not lost. A volume-only row keeps its volume.
        return new ParsedChapter(null, volume, IsOneShot: volume is null);
    }

    /// <summary>
    /// A part word (前編/中編/後編) is the part and a numbered part under it the sub-part, as
    /// ComicWalker splits its long chapters; without a word the numbered part is the part.
    /// </summary>
    private static ParsedChapter WithParts(decimal number, int? volume, string text, Match marker, int? circledPart)
    {
        var rest = text[(marker.Index + marker.Length)..];
        if (number == decimal.Truncate(number) && ReleaseNameParser.LetteredPart(rest) is { } lettered)
        {
            return new ParsedChapter(number + lettered, volume, false);
        }

        var numbered = circledPart ?? NumberedPart(rest);
        var word = PartWordPattern().Match(text);
        return word.Success
            ? new ParsedChapter(number, volume, false, "前中後".IndexOf(word.Groups[1].Value[0]) + 1, numbered)
            : new ParsedChapter(number, volume, false, numbered);
    }

    private static int? NumberedPart(string afterMarker)
    {
        var match = AdjacentPartPattern().Match(afterMarker);
        if (!match.Success)
        {
            match = TrailingPartPattern().Match(afterMarker);
        }

        if (!match.Success)
        {
            return null;
        }

        var digit = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return digit[0] - '0';
    }

    /// <summary>
    /// Reads a label numbered by section or in kanji ("第二十九章　フィッシュフライ④" is 29.4). Kept out of
    /// <see cref="Parse"/> because on some sites a 章 holds several chapters: the caller has to make sure
    /// no two rows end up with the same number.
    /// </summary>
    public static ParsedChapter ParseSection(string? label)
    {
        var none = new ParsedChapter(null, null, IsOneShot: true);
        if (string.IsNullOrWhiteSpace(label))
        {
            return none;
        }

        var circled = ClosingCircledPattern().Match(label);
        var text = (circled.Success ? label.Remove(circled.Index, circled.Length) : label)
            .Normalize(NormalizationForm.FormKC).Trim();
        var section = SectionPattern().Match(text);
        if (!section.Success)
        {
            return none;
        }

        var number = section.Groups[1].Success ? TryParseNumber(section.Groups[1].Value) : KanjiNumber(section.Groups[2].Value);
        return number is { } value
            ? WithParts(value, null, text, section, circled.Success ? CircledValue(circled.Value[0]) : null)
            : none;
    }

    /// <summary>"二十九" is 29. Null for digits that do not read as one number ("二三").</summary>
    private static decimal? KanjiNumber(string kanji)
    {
        var total = 0;
        var digit = 0;
        foreach (var c in kanji)
        {
            if (c is '十' or '百')
            {
                total += Math.Max(digit, 1) * (c == '十' ? 10 : 100);
                digit = 0;
            }
            else if (digit > 0)
            {
                return null;
            }
            else
            {
                digit = "一二三四五六七八九".IndexOf(c) + 1;
            }
        }

        return total + digit;
    }

    private static int CircledValue(char circled) =>
        circled >= '➀' ? circled - '➀' + 1 : circled - '①' + 1;

    /// <summary>
    /// Falls back to the number in a chapter's URL or slug when its label has none. Some sites label
    /// a row with only the chapter's title ("Anna-chan Can't Study"), and without this it becomes an
    /// unnumbered special beside the real chapter.
    /// </summary>
    public static ParsedChapter OrSlugNumber(this ParsedChapter parsed, string? urlOrSlug) =>
        parsed.Number is null && FromSlug(urlOrSlug) is { } number
            ? parsed with { Number = number, IsOneShot = false }
            : parsed;

    public static decimal? FromSlug(string? urlOrSlug)
    {
        if (string.IsNullOrEmpty(urlOrSlug))
        {
            return null;
        }

        var match = SlugPattern().Match(urlOrSlug);
        if (!match.Success)
        {
            return null;
        }

        var (whole, fraction) = match.Groups[1].Success
            ? (match.Groups[1], match.Groups[2])
            : (match.Groups[3], match.Groups[4]);
        var text = fraction.Success ? $"{whole.Value}.{fraction.Value}" : whole.Value;
        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    // A comma is a decimal separator only with one or two digits after it; "1,000" stays unparsed.
    // A single digit is always a decimal ("4,5" is 4.5). Two digits that continue the number
    // ("9,10", "10,11") are two chapters in one row ("Ch.9,10") and take the first.
    private static decimal? TryParseNumber(string digits) =>
        decimal.TryParse(CommaDecimal().Replace(digits, CommaNumber), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static string CommaNumber(Match match)
    {
        var whole = match.Groups[1].Value;
        var after = match.Groups[2].Value;
        var consecutive = after.Length == 2 && after[0] != '0' &&
                          decimal.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out var first) &&
                          decimal.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var second) &&
                          second == first + 1;
        return consecutive ? whole : $"{whole}.{after}";
    }

    private static int? TryParseVolume(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Normalize(NormalizationForm.FormKC);
        if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var direct))
        {
            return direct;
        }

        var match = VolumePattern().Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
