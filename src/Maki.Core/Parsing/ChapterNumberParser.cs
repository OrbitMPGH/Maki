namespace Maki.Core.Parsing;

public record ParsedChapter(decimal? Number, int? Volume, bool IsOneShot, int? Part = null, int? SubPart = null) {

    public decimal? NumberWithPart => Number is { } number ? Append(Append(number, Part), SubPart) : null;
    static decimal Append(decimal number, int? digit) {
        if (digit is not { } d) return number;

        var trimmed = number / 1.0000000000000000000000000000m;
        var place = 0.1m;
        for (var i = 0; i < trimmed.Scale; i++) place /= 10;
        return trimmed + d * place;
    }
}

public static partial class ChapterNumberParser {
    [GeneratedRegex(@"(?:\b(?:ch(?:apter)?|ep(?:isode)?)(?![a-z])[.・]?\s*)([0-9]+(?:\.[0-9]+|,[0-9]{1,2}(?![0-9]))?)", IgnoreCase | CultureInvariant)]
    private static partial Regex ChapterPattern();
    [GeneratedRegex(@"第\s*([0-9]+(?:\.[0-9]+)?)\s*(?:[話回]|$|[:\s])|([0-9]+(?:\.[0-9]+)?)\s*話")]
    private static partial Regex JapaneseChapterPattern();
    [GeneratedRegex(@"^(?:第\s*)?([0-9]+)\s*巻(?:\s|$)")]
    private static partial Regex JapaneseVolumePattern();
    [GeneratedRegex(@"^\s*\(volume\)[^0-9]*([0-9]+)\s*\)?\s*$", IgnoreCase | CultureInvariant)]
    private static partial Regex VolumeMarkedPattern();

    [GeneratedRegex(@"^\s*[^0-9【】]{0,40}([0-9]+)\s*\)?\s*【[^】]*(?:特典|電子|限定版)[^】]*】\s*$")]
    private static partial Regex VolumeEditionPattern();

    [GeneratedRegex(@"^\s*(?:[-ー]([1-9])|\(\s*([1-9])\s*\))(?![0-9])")]
    private static partial Regex AdjacentPartPattern();
    [GeneratedRegex(@"\(\s*([1-9])\s*\)\s*[】\]]?\s*$")]
    private static partial Regex TrailingPartPattern();
    [GeneratedRegex("([前中後])編")]
    private static partial Regex PartWordPattern();

    [GeneratedRegex(@"(?<=[話回編0-9０-９]\s*)[①-⑨➀-➈]")]
    private static partial Regex CircledPartPattern();
    [GeneratedRegex(@"^\s*#?([0-9]+(?:\.[0-9]+|,[0-9]{1,2}(?![0-9]))?)\s*(?:[-:–].*)?$")]
    private static partial Regex BareNumberPattern();
    [GeneratedRegex(@"^([0-9]+),([0-9]{1,2})$")]
    private static partial Regex CommaDecimal();
    [GeneratedRegex(@"\bvol(?:ume)?\b\.?\s*([0-9]+)", IgnoreCase | CultureInvariant)]
    private static partial Regex VolumePattern();
    [GeneratedRegex(@"\bone[\s-]?shot\b", IgnoreCase | CultureInvariant)]
    private static partial Regex OneShotPattern();
    [GeneratedRegex(@"(?:(?:^|[/-])chapter-([0-9]+)(?:-([0-9]+))?|/c([0-9]+)(?:\.([0-9]+))?)/?$", IgnoreCase | CultureInvariant)]
    private static partial Regex SlugPattern();
    public static ParsedChapter Parse(string? chapterRaw, string? volumeRaw = null) {
        var volume = TryParseVolume(volumeRaw);
        if (Blank(chapterRaw)) return new ParsedChapter(null, volume, IsOneShot: volume is null);
        var circled = CircledPartPattern().Match(chapterRaw);
        int? circledPart = circled.Success ? CircledValue(circled.Value[0]) : null;
        var text = (circled.Success ? chapterRaw.Remove(circled.Index, circled.Length) : chapterRaw)
            .Normalize(NormalizationForm.FormKC).Trim();
        if (OneShotPattern().IsMatch(text)) return new ParsedChapter(null, volume, IsOneShot: true);
        if (volume is null) volume = MatchInt(VolumePattern(), text) ?? MatchInt(JapaneseVolumePattern(), text);
        if (TryParseNumber(text) is { } direct) return new ParsedChapter(direct, volume, false);
        if (ChapterPattern().Match(text) is { Success: true } chapterMatch &&
            TryParseNumber(chapterMatch.Groups[1].Value) is { } marked)
            return WithParts(marked, volume, text, chapterMatch, circledPart);
        if (JapaneseChapterPattern().Match(text) is { Success: true } japanese &&
            TryParseNumber(japanese.Groups[japanese.Groups[1].Success ? 1 : 2].Value) is { } japaneseNumber)
            return WithParts(japaneseNumber, volume, text, japanese, circledPart);
        if (BareNumberPattern().Match(text) is { Success: true } bare && TryParseNumber(bare.Groups[1].Value) is { } bareNumber)
            return new ParsedChapter(bareNumber, volume, false);
        volume ??= MatchInt(VolumeMarkedPattern(), text) ?? MatchInt(VolumeEditionPattern(), text);
        return new ParsedChapter(null, volume, IsOneShot: volume is null);
    }

    static ParsedChapter WithParts(decimal number, int? volume, string text, Match marker, int? circledPart) {
        var numbered = circledPart ?? NumberedPart(text[(marker.Index + marker.Length)..]);
        var word = PartWordPattern().Match(text);
        return word.Success
            ? new ParsedChapter(number, volume, false, "前中後".IndexOf(word.Groups[1].Value[0]) + 1, numbered)
            : new ParsedChapter(number, volume, false, numbered);
    }

    static int? NumberedPart(string afterMarker) {
        var match = AdjacentPartPattern().Match(afterMarker);
        if (!match.Success) match = TrailingPartPattern().Match(afterMarker);
        if (!match.Success) return null;
        var digit = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return digit[0] - '0';
    }

    static int CircledValue(char circled) => circled >= '➀' ? circled - '➀' + 1 : circled - '①' + 1;
    public static ParsedChapter OrSlugNumber(this ParsedChapter parsed, string? urlOrSlug) =>
        parsed.Number is null && FromSlug(urlOrSlug) is { } number
            ? parsed with { Number = number, IsOneShot = false }
            : parsed;
    public static decimal? FromSlug(string? urlOrSlug) {
        if (Empty(urlOrSlug) || SlugPattern().Match(urlOrSlug) is not { Success: true } match) return null;
        var (whole, fraction) = match.Groups[1].Success ? (match.Groups[1], match.Groups[2]) : (match.Groups[3], match.Groups[4]);
        var text = fraction.Success ? $"{whole.Value}.{fraction.Value}" : whole.Value;
        return decimal.TryParse(text, AllowDecimalPoint, Inv, out var number)
            ? number : null;
    }

    static decimal? TryParseNumber(string digits) =>
        decimal.TryParse(CommaDecimal().Replace(digits, CommaNumber), AllowDecimalPoint, Inv, out var number)
            ? number : null;
    static string CommaNumber(Match match) {
        var whole = match.Groups[1].Value;
        var after = match.Groups[2].Value;
        var consecutive = after.Length == 2 && after[0] != '0' &&
                          decimal.TryParse(whole, NumberStyles.None, Inv, out var first) &&
                          decimal.TryParse(after, NumberStyles.None, Inv, out var second) &&
                          second == first + 1;
        return consecutive ? whole : $"{whole}.{after}";
    }

    static int? TryParseVolume(string? text) {
        if (Blank(text)) return null;
        text = text.Normalize(NormalizationForm.FormKC);
        return TryInt(text.Trim()) ?? MatchInt(VolumePattern(), text);
    }

    static int? MatchInt(Regex pattern, string text) =>
        pattern.Match(text) is { Success: true } m ? TryInt(m.Groups[1].Value) : null;
    static int? TryInt(string text) =>
        int.TryParse(text, Integer, Inv, out var value) ? value : null;
}
