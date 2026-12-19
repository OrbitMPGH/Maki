namespace Maki.Core.Naming;

public sealed record NamingValidationError(string Key, object? Args = null);

public static class NamingFormatter
{
    private static readonly Regex TokenPattern = new(@"\{([^{}]*)\}", RegexOptions.Compiled);
    // Single-pass match so rendered values containing "{Foo}" are never re-scanned as tokens.
    private static readonly Regex PartPattern = new(@"<([^<>]*)>|\{([^{}]*)\}", RegexOptions.Compiled);
    private static readonly Regex OptionalBlock = new(@"<[^<>]*>", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex EmptyBrackets = new(@"\(\s*\)|\[\s*\]", RegexOptions.Compiled);

    private static readonly char[] JoiningChars = [' ', '-', '_', ','];
    private static readonly char[] DisplayJoiningChars = [' ', '-', '_', ',', ':', '\u2014', '\u2013', '|'];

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
        var rendered = PartPattern.Replace(template, m => m.Groups[2].Success
            ? RenderToken(m.Groups[2].Value, context, displayOnly: false, out _) ?? string.Empty
            : RenderBlock(m.Groups[1].Value, context));
        return FileNameSanitizer.Sanitize(Cleanup(rendered, JoiningChars));
    }

    public static bool TryFormatDisplay(string template, NamingContext context, out string result) =>
        TryFormatDisplay(template, context, out result, out _, out _);

    public static bool TryFormatDisplay(
        string template, NamingContext context,
        out string result, out bool renderedLanguage, out bool renderedSeriesTitle)
    {
        renderedLanguage = false;
        renderedSeriesTitle = false;
        if (string.IsNullOrWhiteSpace(template) || context.Chapter is not { IsOneShot: false, Number: not null })
        {
            result = string.Empty;
            return false;
        }

        var displayContext = context.ForDisplay ? context : context with { ForDisplay = true };
        var (resolvedId, hasLang, hasSeries) = (false, false, false);
        var rendered = PartPattern.Replace(template, m =>
        {
            if (m.Groups[2].Success)
            {
                var value = RenderToken(m.Groups[2].Value, displayContext, displayOnly: true, out var token);
                if (value is not null && token is not null)
                    TrackDisplayToken(token, ref resolvedId, ref hasLang, ref hasSeries);
                return value ?? string.Empty;
            }
            return RenderDisplayBlock(m.Groups[1].Value, displayContext, ref resolvedId, ref hasLang, ref hasSeries);
        });

        var cleaned = Cleanup(rendered, DisplayJoiningChars);
        if (!resolvedId || cleaned.Length == 0)
        {
            result = string.Empty;
            return false;
        }

        result = cleaned;
        renderedLanguage = hasLang;
        renderedSeriesTitle = hasSeries;
        return true;
    }

    private static void TrackDisplayToken(NamingToken token, ref bool hasId, ref bool hasLang, ref bool hasSeries)
    {
        if (token.IsChapterIdentifier) hasId = true;
        if (token.Key == LanguageTokenKey) hasLang = true;
        if (SeriesTitleTokenKeys.Contains(token.Key)) hasSeries = true;
    }

    private static string RenderBlock(string body, NamingContext context)
    {
        var tokens = TokenPattern.Matches(body);
        var values = new string[tokens.Count];
        for (var i = 0; i < tokens.Count; i++)
        {
            if (RenderToken(tokens[i].Groups[1].Value, context, displayOnly: false, out _) is not { } value)
                return string.Empty;
            values[i] = value;
        }
        var next = 0;
        return TokenPattern.Replace(body, _ => values[next++]);
    }

    private static string RenderDisplayBlock(
        string body, NamingContext context,
        ref bool resolvedId, ref bool renderedLang, ref bool renderedSeries)
    {
        foreach (var branch in SplitBranches(body))
        {
            var tokens = TokenPattern.Matches(branch);
            var values = new string[tokens.Count];
            var (bId, bLang, bSeries, allResolved) = (false, false, false, true);
            for (var i = 0; i < tokens.Count; i++)
            {
                if (RenderToken(tokens[i].Groups[1].Value, context, displayOnly: true, out var token) is not { } value)
                {
                    allResolved = false;
                    break;
                }
                if (token is not null)
                    TrackDisplayToken(token, ref bId, ref bLang, ref bSeries);
                values[i] = value;
            }
            if (!allResolved)
                continue;

            resolvedId |= bId;
            renderedLang |= bLang;
            renderedSeries |= bSeries;
            var next = 0;
            return TokenPattern.Replace(branch, _ => values[next++]);
        }
        return string.Empty;
    }

    private static string? RenderToken(string body, NamingContext context, bool displayOnly, out NamingToken? resolvedToken)
    {
        resolvedToken = null;
        var (name, padding) = SplitPadding(body);
        var token = NamingTokens.Find(name);
        if (token is null || (displayOnly && !token.AllowInDisplay))
            return null;

        var value = token.Resolve(context, token.SupportsPadding ? padding : null);
        if (string.IsNullOrWhiteSpace(value))
            return null;

        resolvedToken = token;
        return ApplySpelling(value, name);
    }

    public static bool UsesToken(string template, string token)
    {
        var key = NamingTokens.NormalizeKey(token.Trim('{', '}'));
        return TokenPattern.Matches(template)
            .Any(m => NamingTokens.Find(SplitPadding(m.Groups[1].Value).Name)?.Key == key);
    }

    public static bool UsesSeriesTitleToken(string template) =>
        TokenPattern.Matches(template)
            .Any(m => NamingTokens.Find(SplitPadding(m.Groups[1].Value).Name) is { } token
                      && SeriesTitleTokenKeys.Contains(token.Key));

    public static IReadOnlyList<NamingValidationError> Validate(string? template)
    {
        var errors = new List<NamingValidationError>();
        if (string.IsNullOrWhiteSpace(template))
        {
            errors.Add(new("error.naming.formatEmpty"));
            return errors;
        }

        if (template.Contains('/') || template.Contains('\\'))
            errors.Add(new("error.naming.pathSeparators"));
        if (template.Contains(".."))
            errors.Add(new("error.naming.doubleDot"));

        errors.AddRange(BraceErrors(template));
        var blockErrors = BlockErrors(template, allowAlternation: false).ToList();
        errors.AddRange(blockErrors);

        var matches = TokenPattern.Matches(template);
        if (matches.Count == 0)
            errors.Add(new("error.naming.noTokens"));
        else if (blockErrors.Count == 0 && !TokenPattern.IsMatch(OptionalBlock.Replace(template, string.Empty)))
            errors.Add(new("error.naming.allTokensOptional"));

        ValidateTokens(matches, displayOnly: false, errors, out _);
        return errors;
    }

    public static IReadOnlyList<NamingValidationError> ValidateDisplay(string? template)
    {
        var errors = new List<NamingValidationError>();
        if (string.IsNullOrWhiteSpace(template))
            return errors;

        if (template.Length > MaxDisplayFormatLength)
            errors.Add(new("error.naming.formatTooLong", new { max = MaxDisplayFormatLength }));
        if (template.Any(char.IsControl))
            errors.Add(new("error.naming.controlCharacters"));

        errors.AddRange(BraceErrors(template));
        errors.AddRange(BlockErrors(template, allowAlternation: true));

        var matches = TokenPattern.Matches(template);
        if (matches.Count == 0)
        {
            errors.Add(new("error.naming.noTokens"));
            return errors;
        }

        ValidateTokens(matches, displayOnly: true, errors, out var hasChapterId);
        if (!hasChapterId)
            errors.Add(new("error.naming.needsChapterToken"));
        return errors;
    }

    private static void ValidateTokens(
        MatchCollection matches, bool displayOnly, List<NamingValidationError> errors, out bool hasChapterId)
    {
        hasChapterId = false;
        foreach (Match match in matches)
        {
            var (name, padding) = SplitPadding(match.Groups[1].Value);
            var token = NamingTokens.Find(name);
            if (token is null)
            {
                errors.Add(new("error.naming.unknownToken", new { token = $"{{{match.Groups[1].Value}}}" }));
                continue;
            }
            if (displayOnly && !token.AllowInDisplay)
            {
                errors.Add(new("error.naming.tokenNotAllowedInDisplay", new { token = token.Display }));
                continue;
            }
            if (token.IsChapterIdentifier)
                hasChapterId = true;
            if (padding is null)
                continue;

            if (!token.SupportsPadding)
                errors.Add(new("error.naming.noPadding", new { token = token.Display }));
            else if (padding.Length == 0 || padding.Any(c => c != '0'))
                errors.Add(new("error.naming.paddingNotZero", new { token = token.Display, example = $"{{{name}:000}}" }));
        }
    }

    private static (string Name, string? Padding) SplitPadding(string body)
    {
        var colon = body.IndexOf(':');
        return colon < 0 ? (body.Trim(), null) : (body[..colon].Trim(), body[(colon + 1)..].Trim());
    }

    private static string ApplySpelling(string value, string tokenName)
    {
        var sep = tokenName.FirstOrDefault(c => NamingTokens.Separators.Contains(c) && c != ' ');
        if (sep != default)
            value = value.Replace(' ', sep);

        var letters = tokenName.Where(char.IsLetter).ToArray();
        if (letters.Length == 0) return value;
        if (letters.All(char.IsLower)) return value.ToLowerInvariant();
        return letters.All(char.IsUpper) ? value.ToUpperInvariant() : value;
    }

    private static IEnumerable<NamingValidationError> BraceErrors(string template)
    {
        var open = false;
        foreach (var c in template)
        {
            switch (c)
            {
                case '{' when open: yield return new("error.naming.braceInsideToken"); yield break;
                case '{': open = true; break;
                case '}' when !open: yield return new("error.naming.unmatchedCloseBrace"); yield break;
                case '}': open = false; break;
            }
        }
        if (open) yield return new("error.naming.unmatchedOpenBrace");
    }

    private static IEnumerable<NamingValidationError> BlockErrors(string template, bool allowAlternation)
    {
        var inToken = false;
        var blockStart = -1;
        for (var i = 0; i < template.Length; i++)
        {
            switch (template[i])
            {
                case '{': inToken = true; break;
                case '}': inToken = false; break;
                case '<' or '>' when inToken: yield return new("error.naming.angleInsideToken"); yield break;
                case '<' when blockStart >= 0: yield return new("error.naming.nestedOptional"); yield break;
                case '<': blockStart = i; break;
                case '>' when blockStart < 0: yield return new("error.naming.unmatchedCloseAngle"); yield break;
                case '>':
                    var body = template[(blockStart + 1)..i];
                    var block = template[blockStart..(i + 1)];
                    var branches = SplitBranches(body);
                    if (!allowAlternation || branches.Count == 1)
                    {
                        if (!TokenPattern.IsMatch(body))
                        {
                            yield return new("error.naming.optionalWithoutToken", new { block });
                            yield break;
                        }
                    }
                    else
                    {
                        for (var b = 0; b < branches.Count; b++)
                        {
                            if (string.IsNullOrWhiteSpace(branches[b]))
                            {
                                yield return new("error.naming.emptyAlternative", new { block });
                                yield break;
                            }
                            if (b < branches.Count - 1 && !TokenPattern.IsMatch(branches[b]))
                            {
                                yield return new("error.naming.optionalWithoutToken", new { block });
                                yield break;
                            }
                        }
                    }
                    blockStart = -1;
                    break;
            }
        }
        if (blockStart >= 0) yield return new("error.naming.unmatchedOpenAngle");
    }

    public static string ExampleFor(NamingToken token, NamingContext context) =>
        token.Resolve(context, null) is { } v && !string.IsNullOrWhiteSpace(v)
            ? FileNameSanitizer.Sanitize(Cleanup(v, JoiningChars))
            : string.Empty;

    public static string ExampleForDisplay(NamingToken token, NamingContext context) =>
        token.Resolve(context.ForDisplay ? context : context with { ForDisplay = true }, null) is { } v
        && !string.IsNullOrWhiteSpace(v)
            ? Cleanup(v, DisplayJoiningChars)
            : string.Empty;

    private static string Cleanup(string rendered, char[] joiningChars) =>
        Whitespace.Replace(EmptyBrackets.Replace(rendered, string.Empty), " ").Trim().Trim(joiningChars);

    private static List<string> SplitBranches(string body)
    {
        var branches = new List<string>();
        var inToken = false;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            switch (body[i])
            {
                case '{': inToken = true; break;
                case '}': inToken = false; break;
                case '|' when !inToken:
                    branches.Add(body[start..i]);
                    start = i + 1;
                    break;
            }
        }
        branches.Add(body[start..]);
        return branches;
    }
}
