using System.Globalization;
using System.Text.RegularExpressions;

namespace Maki.Core.Parsing;

public sealed record NumberRange(decimal Start, decimal End);

public sealed record ReleaseSpan(NumberRange? Volumes, IReadOnlyList<NumberRange> ChapterSegments)
{
    public bool IsEmpty => Volumes is null && ChapterSegments.Count == 0;
}

public sealed record ParsedReleaseTitle(
    IReadOnlyList<string> TitleCandidates,
    ReleaseSpan Span,
    IReadOnlyList<string> Tags,
    bool IsDigital,
    string? Group,
    int? Year)
{
    /// <summary>
    /// A lone number ending an otherwise spanless title ("Ayakashi Triangle 133"). The parser can't tell
    /// a chapter from a title that ends in a number ("Mob Psycho 100"), so the caller decides.
    /// </summary>
    public decimal? TrailingNumber { get; init; }

    /// <summary>The title candidate that carried <see cref="TrailingNumber"/>, with the number removed.</summary>
    public string? TitleWithoutTrailingNumber { get; init; }
}

/// <summary>
/// Parses a whole-torrent title such as
/// "Aishiteru Game wo Owarasetai | I Want to End This Love Game v01-06 + 049.1-057 (2023-2025) (Digital) (1r0n)"
/// into its title candidates, the volumes and chapters it spans, and its tags. Per-file names inside
/// a torrent go through <see cref="ReleaseNameParser"/> instead.
/// </summary>
public static partial class ReleaseTitleParser
{
    [GeneratedRegex(@"\s*\|\s*|\s+/\s+|\s+aka\s+", RegexOptions.IgnoreCase)]
    private static partial Regex TitleSeparators();

    // A number or range with no marker. Only a span when it follows "+" or a volume span; the
    // lookarounds keep it off the digits of a resolution ("1920x1080") or a longer word.
    [GeneratedRegex(@"(?<![\w.])([0-9]+(?:\.[0-9]+)?)(?:-([0-9]+(?:\.[0-9]+)?))?(?![\w.])")]
    private static partial Regex BareNumber();

    [GeneratedRegex(@"^(?:19|20)[0-9]{2}$")]
    private static partial Regex YearLike();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static readonly char[] EdgePunctuation =
        [' ', '-', (char)0x2013, (char)0x2014, '_', '.', ',', ':', ';', '+', '~', '|', '/', '「', '」', '『', '』', '、', '。'];

    private enum TokenKind { Volume, Chapter }

    private sealed record Token(int Start, int End, TokenKind Kind, NumberRange Range);

    /// <param name="profile">The marker languages to read; null means <see cref="NameParsingProfile.Current"/>.</param>
    public static ParsedReleaseTitle Parse(string title, NameParsingProfile? profile = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return new ParsedReleaseTitle([], new ReleaseSpan(null, []), [], false, null, null);
        }

        profile ??= NameParsingProfile.Current;
        title = ReleaseNameParser.Normalize(title);
        var scene = ReleaseNameParser.IsSceneStyle(title);
        var tags = ReleaseNameParser.ExtractTags(title);
        var remainder = ReleaseNameParser.StripTags(title, " ").Replace('_', ' ');

        var candidates = new List<string>();
        var volumes = new List<NumberRange>();
        var chapters = new List<NumberRange>();
        var halves = TitleSeparators().Split(remainder);
        decimal? trailingNumber = null;
        string? withoutTrailing = null;
        for (var i = 0; i < halves.Length; i++)
        {
            var half = halves[i];
            var tokens = SpanTokens(half, profile);
            if (i == halves.Length - 1 && TrailingBareNumber(half, tokens) is { } trailing)
            {
                // A trailing range is a chapter span only when the title names no other span: after
                // "v01-10", "Extras 1-3" counts something else.
                if (trailing.Groups[2].Success)
                {
                    if (tokens.Count == 0 && volumes.Count == 0 && chapters.Count == 0 &&
                        TrailingRange(trailing) is { } range)
                    {
                        tokens.Add(new Token(trailing.Index, trailing.Index + trailing.Length, TokenKind.Chapter, range));
                    }
                }
                else if (tokens.Count == 0 && IsChapterLike(trailing.Groups[1].Value))
                {
                    var stripped = Clean(half[..trailing.Index] + " " + half[(trailing.Index + trailing.Length)..]);
                    if (stripped.Length > 0)
                    {
                        trailingNumber = decimal.Parse(trailing.Groups[1].Value, CultureInfo.InvariantCulture);
                        withoutTrailing = stripped;
                    }
                }
            }

            volumes.AddRange(tokens.Where(t => t.Kind == TokenKind.Volume).Select(t => t.Range));
            chapters.AddRange(tokens.Where(t => t.Kind == TokenKind.Chapter).Select(t => t.Range));

            var candidate = Clean(RemoveTokens(half, tokens));
            if (candidate.Length > 0 && !candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(candidate);
            }

            // A scene name carries the author, language and group after the volume, and they drag the
            // whole candidate under the match threshold. The title is what comes before the volume.
            if (scene && tokens.Count > 0)
            {
                var leading = Clean(half[..tokens[0].Start].Replace('.', ' '));
                if (leading.Length > 0 && !candidates.Contains(leading, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(leading);
                }
            }
        }

        if (volumes.Count > 0 || chapters.Count > 0)
        {
            trailingNumber = null;
            withoutTrailing = null;
        }

        // "[Oshi no Ko] 001": what stands behind the bracket is a number, so the bracket is the title.
        if (candidates is [var only] && ReleaseNameParser.NumbersOnly().Match(only) is { Success: true } bare &&
            ReleaseNameParser.LeadingBracket(title) is { } named)
        {
            candidates = [Clean(named.Replace('_', ' '))];
            tags = tags.Where(t => t != named).ToList();
            if (ReleaseNameParser.TryDecimal(bare.Groups[1].Value) is { } number)
            {
                (trailingNumber, withoutTrailing) = (number, candidates[0]);
            }
        }

        if (candidates.Count == 0)
        {
            if (ReleaseNameParser.LeadingBracket(title) is { } bracketed)
            {
                candidates.Add(Clean(bracketed.Replace('_', ' ')));
                tags = tags.Where(t => t != bracketed).ToList();
            }
            else
            {
                candidates.Add(Clean(title.Replace('_', ' ')));
            }
        }

        var span = new ReleaseSpan(
            volumes.Count == 0 ? null : new NumberRange(volumes.Min(v => v.Start), volumes.Max(v => v.End)),
            chapters);

        return new ParsedReleaseTitle(candidates, span, tags, ReleaseTags.IsDigital(tags),
            ReleaseTags.Group(tags), ReleaseTags.Year(tags))
        {
            TrailingNumber = trailingNumber,
            TitleWithoutTrailingNumber = withoutTrailing
        };
    }

    /// <summary>
    /// The bare number or range that ends the half, right before the tags. Null when it is part of a
    /// span token already, directly follows one, or is all the half has.
    /// </summary>
    private static Match? TrailingBareNumber(string half, List<Token> tokens)
    {
        var last = BareNumber().Matches(half).LastOrDefault();
        if (last is null) return null;

        var start = last.Index;
        var end = last.Index + last.Length;
        if (half[end..].Trim(EdgePunctuation).Length > 0) return null;
        if (tokens.Any(t => start < t.End && end > t.Start)) return null;
        if (tokens.LastOrDefault(t => t.End <= start) is { } previous && half[previous.End..start].Trim().Length == 0) return null;
        if (Clean(RemoveTokens(half[..start], tokens.Where(t => t.End <= start).ToList())).Length == 0) return null;

        return last;
    }

    private static NumberRange? TrailingRange(Match bare)
    {
        var first = bare.Groups[1].Value;
        var last = bare.Groups[2].Value;
        if (YearLike().IsMatch(first) || YearLike().IsMatch(last)) return null;

        if (ReleaseNameParser.TryDecimal(first) is not { } start ||
            ReleaseNameParser.TryDecimal(last) is not { } end) return null;
        return end >= start ? new NumberRange(start, end) : null;
    }

    private static bool IsChapterLike(string number) =>
        number.Split('.')[0].Length <= 4 && !YearLike().IsMatch(number);

    private static List<Token> SpanTokens(string half, NameParsingProfile profile)
    {
        var marked = profile.VolumeMatches(half)
            .Select(m => ReleaseNameParser.VolumeRange(m) is var (start, end)
                ? new Token(m.Index, m.Index + m.Length, TokenKind.Volume,
                    new NumberRange(start, end is { } e && e > start ? e : start))
                : null)
            .Concat(profile.ChapterMatches(half).Select(m =>
                ReleaseNameParser.ChapterRange(m) is var (start, end)
                    ? new Token(m.Index, m.Index + m.Length, TokenKind.Chapter, new NumberRange(start, end ?? start))
                    : null))
            .Concat(profile.DecimalVolumes(half).Select(m =>
                ReleaseNameParser.TryDecimal(m.Groups[1].Value) is { } number
                    ? new Token(m.Index, m.Index + m.Length, TokenKind.Volume, new NumberRange(number, number))
                    : null))
            .OfType<Token>()
            .OrderBy(t => t.Start);

        var tokens = new List<Token>();
        foreach (var token in marked)
        {
            if (tokens.Count == 0 || token.Start >= tokens[^1].End) tokens.Add(token);
        }

        foreach (Match bare in BareNumber().Matches(half))
        {
            var start = bare.Index;
            var end = bare.Index + bare.Length;
            if (tokens.Any(t => start < t.End && end > t.Start) || IsYear(bare)) continue;

            var previous = tokens.LastOrDefault(t => t.End <= start);
            if (previous is null) continue;

            var gap = half[previous.End..start].Trim();
            if (gap != "+" && !(gap.Length == 0 && previous.Kind == TokenKind.Volume)) continue;

            if (ReleaseNameParser.TryDecimal(bare.Groups[1].Value) is not { } first) continue;
            var last = bare.Groups[2].Success
                ? ReleaseNameParser.TryDecimal(bare.Groups[2].Value) ?? first
                : first;
            tokens.Add(new Token(start, end, TokenKind.Chapter, new NumberRange(first, last > first ? last : first)));
            tokens.Sort((a, b) => a.Start.CompareTo(b.Start));
        }

        return tokens;
    }

    private static bool IsYear(Match bare) =>
        YearLike().IsMatch(bare.Groups[1].Value) &&
        (!bare.Groups[2].Success || YearLike().IsMatch(bare.Groups[2].Value));

    /// <summary>The half with every span token and the "+" joining two of them blanked out.</summary>
    private static string RemoveTokens(string half, List<Token> tokens)
    {
        if (tokens.Count == 0) return half;

        var chars = half.ToCharArray();
        for (var i = 0; i < tokens.Count; i++)
        {
            var from = tokens[i].Start;
            if (i > 0 && half[tokens[i - 1].End..from].Trim() is "+" or "")
            {
                from = tokens[i - 1].End;
            }

            for (var c = from; c < tokens[i].End; c++) chars[c] = ' ';
        }

        return new string(chars);
    }

    private static string Clean(string text)
    {
        var spaced = Whitespace().Replace(text, " ");
        var clean = spaced.Trim(EdgePunctuation);
        // The "+" of "Citrus+" is the title's; one with a space before it joined two spans.
        return clean.Length > 0 && SignedEnd().Match(spaced) is { Success: true } && spaced.Contains(clean + "+", StringComparison.Ordinal)
            ? clean + "+"
            : clean;
    }

    [GeneratedRegex(@"\w\+[\s\-_.,]*$")]
    private static partial Regex SignedEnd();
}
