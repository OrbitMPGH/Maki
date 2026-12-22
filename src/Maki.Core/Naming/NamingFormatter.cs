using System.Text.RegularExpressions;

namespace Maki.Core.Naming;

/// <summary>
/// One reason a format failed <see cref="NamingFormatter.Validate"/>. Core has no <c>ILocalizer</c>
/// <see cref="Key"/> is a server message catalogue key and <see cref="Args"/> fills its ICU
/// placeholders; the caller in Maki.Api renders both with the request's own localizer.
/// </summary>
public sealed record NamingValidationError(string Key, object? Args = null);

/// <summary>
/// Renders a user-configured naming format. Pure: everything it needs arrives in the
/// <see cref="NamingContext"/>, so the same code runs for the settings preview and for the real
/// file on disk.
///
/// <para>
/// A token is <c>{Series Title}</c>. Lookup ignores the separators between the words and the
/// casing, so <c>{Series.Title}</c>, <c>{series_title}</c> and <c>{SERIESTITLE}</c> all resolve —
/// but the spelling is not thrown away: the separator used inside the token replaces the spaces in
/// the rendered value, and an all-lower or all-upper token lowercases or uppercases it. That is
/// what the Separator and Case pickers in the token modal produce; the formatter needs no state
/// of its own for them.
/// </para>
///
/// <para>
/// Absent values render empty and the cleanup pass below (collapse whitespace, trim stray joining
/// punctuation, drop empty brackets) keeps the result tidy. For anything else, an optional block
/// <c>&lt;({Chapter Group})&gt;</c> keeps its text only when every token inside it has a value and
/// drops whole otherwise. <c>&lt;</c> and <c>&gt;</c> can't appear in a file name, so they need no
/// escaping. Blocks don't nest.
/// </para>
/// </summary>
public static class NamingFormatter
{
    private static readonly Regex TokenPattern = new(@"\{([^{}]*)\}", RegexOptions.Compiled);

    /// <summary>
    /// An optional block or a bare token, matched in one pass so a rendered value is never scanned
    /// again: a series titled "{Foo}" must not be read back as a token.
    /// </summary>
    private static readonly Regex PartPattern = new(@"<([^<>]*)>|\{([^{}]*)\}", RegexOptions.Compiled);

    private static readonly Regex OptionalBlock = new(@"<[^<>]*>", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex EmptyBrackets = new(@"\(\s*\)|\[\s*\]", RegexOptions.Compiled);

    /// <summary>Characters that only ever join two parts together, so they're meaningless at an edge.</summary>
    private static readonly char[] JoiningChars = [' ', '-', '_', ','];

    /// <summary>Additional display separators trimmed off edges when an adjacent token resolved empty.</summary>
    private static readonly char[] DisplayJoiningChars = [' ', '-', '_', ',', ':', '\u2014', '\u2013', '|'];

    /// <summary>Maximum length of a chapter display title format string.</summary>
    public const int MaxDisplayFormatLength = 200;

    private static readonly string LanguageTokenKey = NamingTokens.NormalizeKey("Chapter Language");

    private static readonly HashSet<string> SeriesTitleTokenKeys = new(StringComparer.Ordinal)
    {
        NamingTokens.NormalizeKey("Series Title"),
        NamingTokens.NormalizeKey("Series TitleYear"),
        NamingTokens.NormalizeKey("Series CleanTitle"),
        NamingTokens.NormalizeKey("Series SortTitle"),
        NamingTokens.NormalizeKey("Series OriginalTitle"),
    };

    public static string Format(string template, NamingContext context)
    {
        var rendered = PartPattern.Replace(template, match => match.Groups[2].Success
            ? RenderToken(match.Groups[2].Value, context, displayOnly: false, out _) ?? string.Empty
            : RenderBlock(match.Groups[1].Value, context));

        return FileNameSanitizer.Sanitize(Cleanup(rendered));
    }

    /// <summary>
    /// Renders a display title format (for Komga, OPDS, and ComicInfo.xml) without filename
    /// sanitization, preserving punctuation such as <c>:</c>, <c>?</c>, <c>/</c>, and dashes.
    /// Supports <c>&lt;A|B&gt;</c> alternation inside optional blocks. Returns false when no
    /// chapter-identifying token resolved (or for one-shots/unnumbered rows), signalling the caller
    /// to use its Automatic fallback.
    /// </summary>
    public static bool TryFormatDisplay(string template, NamingContext context, out string result) =>
        TryFormatDisplay(template, context, out result, out _, out _);

    /// <summary>
    /// Same as <see cref="TryFormatDisplay(string, NamingContext, out string)"/>, also reporting
    /// whether <c>{Chapter Language}</c> or a series-title token actually resolved into the output
    /// (rather than sitting in an unrendered optional block or unchosen alternative).
    /// </summary>
    public static bool TryFormatDisplay(
        string template, NamingContext context,
        out string result, out bool renderedLanguage, out bool renderedSeriesTitle)
    {
        renderedLanguage = false;
        renderedSeriesTitle = false;
        if (string.IsNullOrWhiteSpace(template) ||
            context.Chapter is null ||
            context.Chapter.IsOneShot ||
            context.Chapter.Number is null)
        {
            result = string.Empty;
            return false;
        }

        var displayContext = context.ForDisplay ? context : context with { ForDisplay = true };
        var resolvedIdentifier = false;
        var hasLanguage = false;
        var hasSeriesTitle = false;
        var rendered = PartPattern.Replace(template, match =>
        {
            if (match.Groups[2].Success)
            {
                var value = RenderToken(match.Groups[2].Value, displayContext, displayOnly: true, out var token);
                if (value is not null && token is not null)
                {
                    if (token.IsChapterIdentifier) resolvedIdentifier = true;
                    if (token.Key == LanguageTokenKey) hasLanguage = true;
                    if (SeriesTitleTokenKeys.Contains(token.Key)) hasSeriesTitle = true;
                }

                return value ?? string.Empty;
            }

            return RenderDisplayBlock(match.Groups[1].Value, displayContext,
                ref resolvedIdentifier, ref hasLanguage, ref hasSeriesTitle);
        });

        var cleaned = CleanupDisplay(rendered);
        if (!resolvedIdentifier || cleaned.Length == 0)
        {
            result = string.Empty;
            return false;
        }

        result = cleaned;
        renderedLanguage = hasLanguage;
        renderedSeriesTitle = hasSeriesTitle;
        return true;
    }

    private static string RenderBlock(string body, NamingContext context)
    {
        var tokens = TokenPattern.Matches(body);
        var values = new string[tokens.Count];
        for (var i = 0; i < tokens.Count; i++)
        {
            if (RenderToken(tokens[i].Groups[1].Value, context, displayOnly: false, out _) is not { } value)
            {
                return string.Empty;
            }

            values[i] = value;
        }

        var next = 0;
        return TokenPattern.Replace(body, _ => values[next++]);
    }

    private static string RenderDisplayBlock(
        string body, NamingContext context,
        ref bool resolvedIdentifier, ref bool renderedLanguage, ref bool renderedSeriesTitle)
    {
        foreach (var branch in SplitBranches(body))
        {
            var tokens = TokenPattern.Matches(branch);
            var values = new string[tokens.Count];
            var branchHasIdentifier = false;
            var branchHasLanguage = false;
            var branchHasSeriesTitle = false;
            var allResolved = true;
            for (var i = 0; i < tokens.Count; i++)
            {
                if (RenderToken(tokens[i].Groups[1].Value, context, displayOnly: true, out var token) is not { } value)
                {
                    allResolved = false;
                    break;
                }

                if (token is not null)
                {
                    if (token.IsChapterIdentifier) branchHasIdentifier = true;
                    if (token.Key == LanguageTokenKey) branchHasLanguage = true;
                    if (SeriesTitleTokenKeys.Contains(token.Key)) branchHasSeriesTitle = true;
                }

                values[i] = value;
            }

            if (!allResolved)
            {
                continue;
            }

            if (branchHasIdentifier) resolvedIdentifier = true;
            if (branchHasLanguage) renderedLanguage = true;
            if (branchHasSeriesTitle) renderedSeriesTitle = true;

            var next = 0;
            return TokenPattern.Replace(branch, _ => values[next++]);
        }

        return string.Empty;
    }

    /// <summary>The token's value in the spelling it was written with, or null when it has none.</summary>
    private static string? RenderToken(string body, NamingContext context, bool displayOnly, out NamingToken? resolvedToken)
    {
        resolvedToken = null;
        var (name, padding) = SplitPadding(body);

        // Validation refuses unknown tokens at save time, so reaching here means a format that
        // predates a token being removed. Emitting the raw token text into a filename would be
        // worse than dropping it.
        var token = NamingTokens.Find(name);
        if (token is null || (displayOnly && !token.AllowInDisplay))
        {
            return null;
        }

        var value = token.Resolve(context, token.SupportsPadding ? padding : null);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        resolvedToken = token;
        return ApplySpelling(value, name);
    }

    /// <summary>Whether the template names <paramref name="token"/> in any spelling, e.g. <c>{Chapter.Language}</c>.</summary>
    public static bool UsesToken(string template, string token)
    {
        var key = NamingTokens.NormalizeKey(token.Trim('{', '}'));
        return TokenPattern.Matches(template)
            .Any(m => NamingTokens.Find(SplitPadding(m.Groups[1].Value).Name)?.Key == key);
    }

    /// <summary>Whether the template already includes any series title token.</summary>
    public static bool UsesSeriesTitleToken(string template) =>
        TokenPattern.Matches(template)
            .Any(m => NamingTokens.Find(SplitPadding(m.Groups[1].Value).Name) is { } token &&
                      SeriesTitleTokenKeys.Contains(token.Key));

    /// <summary>
    /// Every reason this format can't be saved, in the order they were found. Empty means good.
    /// </summary>
    public static IReadOnlyList<NamingValidationError> Validate(string? template)
    {
        var errors = new List<NamingValidationError>();
        if (string.IsNullOrWhiteSpace(template))
        {
            errors.Add(new NamingValidationError("error.naming.formatEmpty"));
            return errors;
        }

        if (template.Contains('/') || template.Contains('\\'))
        {
            errors.Add(new NamingValidationError("error.naming.pathSeparators"));
        }

        if (template.Contains(".."))
        {
            errors.Add(new NamingValidationError("error.naming.doubleDot"));
        }

        errors.AddRange(BraceErrors(template));
        var blockErrors = BlockErrors(template, allowAlternation: false).ToList();
        errors.AddRange(blockErrors);

        var matches = TokenPattern.Matches(template);
        if (matches.Count == 0)
        {
            errors.Add(new NamingValidationError("error.naming.noTokens"));
        }
        else if (blockErrors.Count == 0 && !TokenPattern.IsMatch(OptionalBlock.Replace(template, string.Empty)))
        {
            errors.Add(new NamingValidationError("error.naming.allTokensOptional"));
        }

        foreach (Match match in matches)
        {
            var (name, padding) = SplitPadding(match.Groups[1].Value);
            var token = NamingTokens.Find(name);
            if (token is null)
            {
                errors.Add(new NamingValidationError(
                    "error.naming.unknownToken", new { token = $"{{{match.Groups[1].Value}}}" }));
                continue;
            }

            if (padding is null)
            {
                continue;
            }

            if (!token.SupportsPadding)
            {
                errors.Add(new NamingValidationError("error.naming.noPadding", new { token = token.Display }));
            }
            else if (padding.Length == 0 || padding.Any(c => c != '0'))
            {
                errors.Add(new NamingValidationError(
                    "error.naming.paddingNotZero", new { token = token.Display, example = $"{{{name}:000}}" }));
            }
        }

        return errors;
    }

    /// <summary>
    /// Validates a chapter display title format. Blank is valid (Automatic mode). Allows punctuation
    /// like <c>:</c>, <c>?</c>, <c>/</c>, dashes and <c>&lt;A|B&gt;</c> alternation, requires at
    /// least one chapter-identifying token, and restricts tokens to those allowed in display mode.
    /// </summary>
    public static IReadOnlyList<NamingValidationError> ValidateDisplay(string? template)
    {
        var errors = new List<NamingValidationError>();
        if (string.IsNullOrWhiteSpace(template))
        {
            return errors;
        }

        if (template.Length > MaxDisplayFormatLength)
        {
            errors.Add(new NamingValidationError("error.naming.formatTooLong", new { max = MaxDisplayFormatLength }));
        }

        if (template.Any(char.IsControl))
        {
            errors.Add(new NamingValidationError("error.naming.controlCharacters"));
        }

        errors.AddRange(BraceErrors(template));
        errors.AddRange(BlockErrors(template, allowAlternation: true));

        var matches = TokenPattern.Matches(template);
        if (matches.Count == 0)
        {
            errors.Add(new NamingValidationError("error.naming.noTokens"));
            return errors;
        }

        var hasChapterIdentifier = false;
        foreach (Match match in matches)
        {
            var (name, padding) = SplitPadding(match.Groups[1].Value);
            var token = NamingTokens.Find(name);
            if (token is null)
            {
                errors.Add(new NamingValidationError(
                    "error.naming.unknownToken", new { token = $"{{{match.Groups[1].Value}}}" }));
                continue;
            }

            if (!token.AllowInDisplay)
            {
                errors.Add(new NamingValidationError(
                    "error.naming.tokenNotAllowedInDisplay", new { token = token.Display }));
                continue;
            }

            if (token.IsChapterIdentifier)
            {
                hasChapterIdentifier = true;
            }

            if (padding is null)
            {
                continue;
            }

            if (!token.SupportsPadding)
            {
                errors.Add(new NamingValidationError("error.naming.noPadding", new { token = token.Display }));
            }
            else if (padding.Length == 0 || padding.Any(c => c != '0'))
            {
                errors.Add(new NamingValidationError(
                    "error.naming.paddingNotZero", new { token = token.Display, example = $"{{{name}:000}}" }));
            }
        }

        if (!hasChapterIdentifier)
        {
            errors.Add(new NamingValidationError("error.naming.needsChapterToken"));
        }

        return errors;
    }

    /// <summary>Splits <c>Chapter Number:000</c> into its name and its padding pattern.</summary>
    private static (string Name, string? Padding) SplitPadding(string body)
    {
        var colon = body.IndexOf(':');
        return colon < 0
            ? (body.Trim(), null)
            : (body[..colon].Trim(), body[(colon + 1)..].Trim());
    }

    /// <summary>Applies the separator and casing the token was spelled with to its value.</summary>
    private static string ApplySpelling(string value, string tokenName)
    {
        var separator = tokenName.FirstOrDefault(c => NamingTokens.Separators.Contains(c) && c != ' ');
        if (separator != default)
        {
            value = value.Replace(' ', separator);
        }

        var letters = tokenName.Where(char.IsLetter).ToArray();
        if (letters.Length == 0)
        {
            return value;
        }

        if (letters.All(char.IsLower))
        {
            return value.ToLowerInvariant();
        }

        return letters.All(char.IsUpper) ? value.ToUpperInvariant() : value;
    }

    private static IEnumerable<NamingValidationError> BraceErrors(string template)
    {
        var open = false;
        foreach (var c in template)
        {
            switch (c)
            {
                case '{' when open:
                    yield return new NamingValidationError("error.naming.braceInsideToken");
                    yield break;
                case '{':
                    open = true;
                    break;
                case '}' when !open:
                    yield return new NamingValidationError("error.naming.unmatchedCloseBrace");
                    yield break;
                case '}':
                    open = false;
                    break;
            }
        }

        if (open)
        {
            yield return new NamingValidationError("error.naming.unmatchedOpenBrace");
        }
    }

    private static IEnumerable<NamingValidationError> BlockErrors(string template, bool allowAlternation)
    {
        var inToken = false;
        var blockStart = -1;
        for (var i = 0; i < template.Length; i++)
        {
            switch (template[i])
            {
                case '{':
                    inToken = true;
                    break;
                case '}':
                    inToken = false;
                    break;
                case '<' or '>' when inToken:
                    yield return new NamingValidationError("error.naming.angleInsideToken");
                    yield break;
                case '<' when blockStart >= 0:
                    yield return new NamingValidationError("error.naming.nestedOptional");
                    yield break;
                case '<':
                    blockStart = i;
                    break;
                case '>' when blockStart < 0:
                    yield return new NamingValidationError("error.naming.unmatchedCloseAngle");
                    yield break;
                case '>':
                    var body = template[(blockStart + 1)..i];
                    var block = template[blockStart..(i + 1)];
                    var branches = SplitBranches(body);
                    if (!allowAlternation || branches.Count == 1)
                    {
                        if (!TokenPattern.IsMatch(body))
                        {
                            yield return new NamingValidationError(
                                "error.naming.optionalWithoutToken", new { block });
                            yield break;
                        }
                    }
                    else
                    {
                        for (var b = 0; b < branches.Count; b++)
                        {
                            if (string.IsNullOrWhiteSpace(branches[b]))
                            {
                                yield return new NamingValidationError(
                                    "error.naming.emptyAlternative", new { block });
                                yield break;
                            }

                            if (b < branches.Count - 1 && !TokenPattern.IsMatch(branches[b]))
                            {
                                yield return new NamingValidationError(
                                    "error.naming.optionalWithoutToken", new { block });
                                yield break;
                            }
                        }
                    }

                    blockStart = -1;
                    break;
            }
        }

        if (blockStart >= 0)
        {
            yield return new NamingValidationError("error.naming.unmatchedOpenAngle");
        }
    }

    /// <summary>
    /// Renders a single token on its own, for the token picker's example column. Blank stays blank
    /// here rather than becoming Sanitize's "_" placeholder: a token with no value for the sample
    /// series is exactly what the column needs to show.
    /// </summary>
    public static string ExampleFor(NamingToken token, NamingContext context)
    {
        var value = token.Resolve(context, null);
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : FileNameSanitizer.Sanitize(Cleanup(value));
    }

    /// <summary>Renders a single token for the display-title token picker without filename sanitization.</summary>
    public static string ExampleForDisplay(NamingToken token, NamingContext context)
    {
        var value = token.Resolve(context.ForDisplay ? context : context with { ForDisplay = true }, null);
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : CleanupDisplay(value);
    }

    /// <summary>
    /// Tidies up after the values that came out empty. Brackets are handled here because they're
    /// the one bit of punctuation that can't be trimmed off an edge, and wrapping an id or a year
    /// in them is the obvious thing to write — so an empty pair goes rather than leaving
    /// "Berserk []".
    /// </summary>
    private static string Cleanup(string rendered)
    {
        rendered = EmptyBrackets.Replace(rendered, string.Empty);
        return Whitespace.Replace(rendered, " ").Trim().Trim(JoiningChars);
    }

    private static List<string> SplitBranches(string body)
    {
        var branches = new List<string>();
        var inToken = false;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            switch (body[i])
            {
                case '{':
                    inToken = true;
                    break;
                case '}':
                    inToken = false;
                    break;
                case '|' when !inToken:
                    branches.Add(body[start..i]);
                    start = i + 1;
                    break;
            }
        }

        branches.Add(body[start..]);
        return branches;
    }

    private static string CleanupDisplay(string rendered)
    {
        rendered = EmptyBrackets.Replace(rendered, string.Empty);
        return Whitespace.Replace(rendered, " ").Trim().Trim(DisplayJoiningChars);
    }
}
