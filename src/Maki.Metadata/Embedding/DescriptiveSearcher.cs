using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.SearchProfiles;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Embedding;

/// <summary>A specific trope/theme tag inferred from one of the query's clauses.</summary>
public sealed record InferredTrope(int TagId, string Name, long SeriesCount);

/// <summary>
/// Result of a long-form descriptive search: ranked series, inferred tropes the user can include
/// or exclude as chips, and explicit negations detected in the prompt.
/// </summary>
public sealed record DescriptiveSearchOutcome(
    IReadOnlyList<MangaBakaRecommendation> Items,
    IReadOnlyList<InferredTrope> Tropes,
    IReadOnlyList<string> ExcludedTerms,
    bool UsedProfiles,
    bool UsedReranker = false)
{
    public static readonly DescriptiveSearchOutcome Empty = new([], [], [], false, false);

    public bool Unavailable { get; init; }

    /// <summary>The query named a series or a creator, so this is a name search's answer.</summary>
    public bool Named { get; init; }

    /// <summary>The reranker has not read this answer and could.</summary>
    public bool CanRefine { get; init; }

    public string? CorrectedQuery { get; init; }

    public IReadOnlyList<ResolvedCredit> Credits { get; init; } = [];

    public static readonly DescriptiveSearchOutcome NotAvailable = new([], [], [], false, false) { Unavailable = true };
}

/// <summary>
/// Long-form natural-language catalogue search for conversational, multi-clause, and negated
/// prompts (e.g. "an ordinary guy who trains hard and surprises everyone when he returns, no magic").
///
/// <para>
/// Decomposes the prompt into positive clauses and explicit negations, matches each clause across
/// calibrated synopsis + v10 profile vectors and peaked trope tags (letting specific tropes introduce
/// candidates), fuses fielded BM25 over profile text, scores candidates on multi-clause coverage
/// (including the weakest clause), and penalizes explicit contradictions. Keyword matches in the
/// synopses (<see cref="SynopsisIndex"/>) catch remembered details the vectors blur. Smart's ranking of the same
/// text (exclusions removed) joins the pool as a prior, so the obvious answer is not buried under
/// literal tag matches, and sequels, spin-offs and anthologies collapse onto one entry per work.
/// </para>
/// </summary>
public partial class DescriptiveSearcher(
    EmbeddingOptions options,
    EmbeddingStore store,
    VectorIndexCache cache,
    TextEmbedder embedder,
    SemanticSearcher semanticSearcher,
    SearchProfileCache searchProfiles,
    ILogger<DescriptiveSearcher> logger,
    CrossEncoderReranker? reranker = null,
    SynopsisIndex? synopses = null,
    ISimilarSeries? similar = null)
{
    /// <summary>One reranked candidate's signals, for <c>distribution/eval-describe.cs --trace</c>.</summary>
    internal sealed record TraceRow(long Id, float Fd, float[] Clause, float Bm, float Pop, float Smart, float Neg, float Total, float? Logit, string Doc);

    internal Action<string, List<TraceRow>>? Trace { get; set; }

    /// <summary>Replaces the shipped matrix, so distribution/eval-describe.cs can score one that never saw its questions.</summary>
    internal QueryCorrection? Correction { get; set; }

    /// <summary>Every candidate's first-stage signals, for the weight fit in distribution/eval-describe.cs (--pool).</summary>
    internal Action<string, List<(long Id, float[] Signals)>>? TracePool { get; set; }

    private const int MinIndexed = 1000;
    private const int PopularityFloorRank = 200_000;
    private const int MaxClauses = 6;
    private const int MaxReturnedTropes = 6;

    /// <summary>How many of Smart's answers to the same text join the pool and lend their rank.</summary>
    private const int SmartBlendDepth = 60;

    private const int MaxNameWords = 2;

    private const int MaxKeywords = 20;

    /// <summary>
    /// Exclusions are embedded in one batch, each padded to the longest, so without both limits one query could
    /// take gigabytes. The word limit alone does not bound a term: "a-a-a-a" counts as one word.
    /// </summary>
    private const int MaxNegations = 12, MaxNegationLength = 60;

    /// <summary>How many of each signal's best matches are always read by the reranker.</summary>
    private const int LeadersPerChannel = 4;

    /// <summary>Weakest trope match that can lead its signal.</summary>
    private const float MinTropeLeader = 0.25f;

    /// <summary>An excluded series does not get a reserved place.</summary>
    private const float MaxLeaderPenalty = 0.3f;

    /// <summary>How many synopsis keyword matches join the pool.</summary>
    private const int SynopsisDepth = 100;

    /// <summary>Extra rows past the limit, so collapsing a franchise still fills the page.</summary>
    private const int CollapseHeadroom = 40;

    private const int CardSynopsisChars = 900;

    /// <summary>What an excluded word in a series' own title costs it.</summary>
    private const float TitleExclusionPenalty = 0.5f;

    [GeneratedRegex(@"\b(?:video\s*games?|game\s+(?:menus?|elements?|mechanics|systems?|worlds?)|status\s+(?:screens?|windows?)|level(?:l?ing)?\s*(?:ups?|systems?)|litrpg)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GameMechanicsRegex();

    [GeneratedRegex(@"\bcheat(?:s|\s+(?:powers?|skills?|abilit(?:y|ies)))?$", RegexOptions.IgnoreCase)]
    private static partial Regex CheatPowerRegex();

    private static readonly HashSet<string> GameMechanicsTags = new(StringComparer.Ordinal)
    {
        "Game Elements", "Level System", "System", "Game World", "Video Games", "Trapped in a Video Game",
        "Transported to a Game World", "Reincarnated in a Game World", "Transmigrated into a Game",
    };

    private static readonly HashSet<string> ExcludedNoiseCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Work Info", "Audience Demographics", "Locations",
    };

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "of", "in", "on", "at", "to", "for", "with", "about", "from", "by", "as",
        "is", "are", "was", "were", "be", "been", "being", "that", "this", "these", "those", "who",
        "whom", "whose", "which", "what", "where", "when", "while", "into", "onto", "out", "up", "down",
        "over", "under", "through", "after", "before", "and", "or", "but", "so", "if", "then", "than",
        "just", "very", "really", "super", "totally", "actually", "basically", "kind", "sort", "some",
        "someone", "something", "series", "manga", "manhwa", "story", "like", "know", "you", "his",
        "her", "their", "they", "them", "he", "she", "him", "it", "its", "one", "two", "more", "most",
        "gets", "get", "has", "have", "had", "does", "do", "did", "can", "could", "would", "should",
        "tries", "trying", "starts", "starting", "decides", "keep", "keeps", "always", "never",
    };

    private static readonly string[] KnownGenres =
    [
        "Fantasy", "Supernatural", "Isekai", "Harem", "Romance", "Action", "Horror", "Sci-Fi",
        "Magic", "School Life", "Comedy", "Drama", "Sports", "Mystery",
    ];

    internal sealed record ParsedDescriptiveQuery(
        string PositiveText,
        IReadOnlyList<string> Clauses,
        IReadOnlyList<string> NegatedTerms,
        IReadOnlyList<string> Keywords);

    // "has no friends" or "was not popular" describe a character, so a negation right after a
    // being or having verb is left in the description. Idioms ("no one", "not only") never exclude.
    // "a boy with no magic" and "without telling her" are plot too. "not" only excludes at the start of
    // a phrase (", not zombies"), and never before a verb: "I'm not sure", ", not remembering who he is".
    [GeneratedRegex(@"(?:^|,\s*|\s+)(?:with\s+)?(?<!\b(?:has|have|had|having|is|are|was|were|be|being)\s+)(?<!\b" + PersonWords + @"\s+(?:born\s+)?(?:with\s+|(?=without\b)))(?:no|(?<=(?:^|[,;(]\s*|\b(?:but|and)\s+))not(?!\s+\w+ing\b)|without|zero|rather\s+than|instead\s+of)\s+(?!(?:any\s+|much\s+)?(?:sure|surprise|trouble|problems?|warning|luck|reason|explanation|wonder|need|one|longer|matter|only|just|even|idea|end|less|more|doubt|way|time|sooner|chance|anyone|anybody|everyone|knowing|realising|realizing)\b|\w+ing\s+(?:her|him|it|them|they|the|a|an|his|their|that)\b)([^,;.!?]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NegationRegex();

    private const string PersonWords = "(?:boys?|girls?|m[ae]n|wom[ae]n|guys?|kids?|child|children|teen(?:ager)?s?|students?|heir(?:ess)?|son|daughter|brother|sister|father|mother|character|loner|noble|lord|king|queen|knight|mage|warrior|soldier|adventurer|assassin|detective|hero(?:ine)?|protagonist|person|people|someone|prince|princess|orphan|lead|mc)";

    /// <summary>
    /// "not someone who gets handed cheat powers", "not another one where every guy falls for her":
    /// the clause describes what the reader is tired of, so all of it leaves the description.
    /// </summary>
    [GeneratedRegex(@"(?<!\b(?:is|are|was|were|be|being)\s+)\bnot\s+(?:(?:just\s+)?another\b|(?:someone|somebody|something|one\s+of\s+(?:those|these))\b(?=[^,;.!?]*\b(?:who|where|that|about|with)\b))[^,;.!?]*", RegexOptions.IgnoreCase)]
    private static partial Regex UnwantedClauseRegex();

    /// <summary>Where an excluded phrase stops and the description carries on.</summary>
    [GeneratedRegex(@"\s+(?:who|that|which|where|when|while|because|until|so|but|then|as|at|after|before|since|to)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex NegationEndRegex();

    /// <summary>Explicit wording that lets sexual-content tags count as inferred tropes.</summary>
    [GeneratedRegex(@"\b(?:sex|sexual|smut|smutty|explicit|nsfw|erotic|erotica|lewd|porn|hentai|steamy|spicy|r-?18|18\+|ecchi)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AdultIntentRegex();

    [GeneratedRegex(@"\b(?:girls?|female|women|woman|wife|sisters?|mother|daughter|girlfriend|lady|heroine|she|her)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FemaleWordRegex();

    [GeneratedRegex(@"\b(?:boys?|male|men|man|guys?|husband|brothers?|father|son|boyfriend|he|him|his)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MaleWordRegex();

    /// <summary>Longest excluded phrase, in words. Anything longer is description, not an exclusion.</summary>
    private const int MaxNegationWords = 3;

    [GeneratedRegex(@"\s+(?:or|and)\s+(?:no\s+|not\s+)?", RegexOptions.IgnoreCase)]
    private static partial Regex CompoundNegSplitRegex();

    /// <summary>Words that carry no meaning of their own in an excluded phrase.</summary>
    [GeneratedRegex(@"\b(?:stuff|elements?|themes?|scenes?|content|settings?|aspects?|bits?|parts?|vibes?|fluff|plots?|subplots?|tropes?|things?|focus|explanations?|heavy|cheap|cringe|forced|too|though|please)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NegationNoiseRegex();

    [GeneratedRegex(@"^(?:any|heavy|much|real)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex NegLeadingModifierRegex();

    /// <summary>"instead of him", "not the lead", "not his fault": about someone in the story, not something to leave out.</summary>
    [GeneratedRegex(@"^(?:a|an|the|this|that|him|her|his|hers|them|their|theirs|it|its|me|my|you|your|be|been|being|is|was|were|have|has|had|really|quite|supposed|able)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NarrativeRegex();

    [GeneratedRegex(@"\s+(?:(?:popping|showing|turning|coming)\s+up|appearing|happening|everywhere|involved)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingActionRegex();

    /// <summary>What comes before the noun in an unwanted clause: "not someone who just gets handed".</summary>
    [GeneratedRegex(@"^not\s+(?:just\s+)?(?:another|someone|somebody|something|one\s+of\s+(?:those|these))\s+(?:one\s+)?(?:(?:who|where|that|about|with)\s+)?(?:just\s+)?(?:(?:gets?|is|has)\s+)?(?:(?:handed|given|full\s+of)\s+)?", RegexOptions.IgnoreCase)]
    private static partial Regex UnwantedClausePrefixRegex();

    private const string WorkWords = @"(?:mangas?|manwha|manhwas?|manhuas?|web\s?toons?|web\s?comics?|comics?|animes?|series|stor(?:y|ies)|novels?|titles?|ones?|something|anything)";

    // "Help me find an old isekai manga in which": the genre stays, the rest says nothing about the story and
    // pulls the match towards series about manga.
    [GeneratedRegex(
        @"^\W*(?:(?:hi|hello|hey|so|ok|please|pls|can\s+(?:any|some)(?:one|body)(?:\s+please)?\s+help\s+me(?:\s+find|\s+identify)?|(?:need\s+)?help(?:\s+me)?(?:\s+find(?:ing)?|\s+identify(?:ing)?)?"
        + @"|(?:i(?:'|’)?m\s+|i\s+am\s+|i\s+was\s+)?(?:currently\s+|still\s+)?(?:looking|searching|trying)(?:\s+for|\s+to\s+(?:find|remember|identify|recall))|does\s+any(?:one|body)\s+(?:know|remember)"
        + @"|what(?:(?:'|’)?s|\s+is|\s+was)?(?:\s+the)?(?:\s+name|\s+title)?(?:\s+of)?|which|find(?:\s+me)?|show\s+me|i\s+want|identify|name\s+of|i\s+(?:read|remember|recall|saw)(?:\s+reading)?)\W+)*"
        + @"(?:(?:a|an|the|this|that|some|any|old|older|specific|certain|particular|japanese|korean|chinese)\W+)*"
        + @"(?<genre>(?:(?:isekai|romance|romantic|fantasy|horror|yuri|yaoi|bl|gl|shoujo|shounen|seinen|josei|action|comedy|cultivation|martial\s+arts|murim|historical|reincarnation|regression|time\s+travel|sci-?fi|school|harem|ecchi|psychological|system)\W+)*)"
        + WorkWords + @"(?:\s*(?:/|or|,|and)+\s*" + WorkWords + @")*"
        + @"\s*(?:(?:that(?:(?:'|’)s|\s+is)?|which\s+is)?\s*\b(?:about|where(?:in)?|in\s+which|with|that|which|whose|featuring|involving|when|based\s+on|set\s+in)\b|,|\.|:)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex FillerPrefixRegex();

    [GeneratedRegex(@"\b(?:you\s+know|blah\s+blah(?:\s+blah)?|kind\s+of|sort\s+of)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ConversationalFillerRegex();

    [GeneratedRegex(@"(?:,|;|\.\s+|(?<=[^\s,;.]+\s+[^\s,;.]+)\s+and\s+(?=[^\s,;.]+\s+[^\s,;.]+)|\s+(?:and\s+then|but|while|where|when|who|whose|that\s+secretly|that|then)\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseSplitRegex();

    [GeneratedRegex(@"[a-zA-Z0-9'-]+")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"[a-zA-Z0-9]+")]
    private static partial Regex FtsTokenRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    internal static ParsedDescriptiveQuery ParseQuery(string raw)
    {
        var negTerms = new List<string>();
        var seenNeg = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Exclude(string term)
        {
            if (term.Length is >= 3 and <= MaxNegationLength && negTerms.Count < MaxNegations && seenNeg.Add(term))
            {
                negTerms.Add(term);
            }
        }

        var wanted = UnwantedClauseRegex().Replace(raw, match =>
        {
            // "not someone who gets handed cheat powers" names what to leave out. "not another one where
            // every guy falls for her" does not, in a form a tag could match.
            var named = CleanExclusion(UnwantedClausePrefixRegex().Replace(match.Value.Trim(), string.Empty));
            if (WordRegex().Matches(named).Count <= MaxNegationWords && !NarrativeRegex().IsMatch(named))
            {
                Exclude(named);
            }

            return " ";
        });

        var posText = NegationRegex().Replace(wanted, match =>
        {
            var span = match.Groups[1].Value.Trim();
            var rest = string.Empty;
            var end = NegationEndRegex().Match(span);
            if (end.Success)
            {
                rest = span[end.Index..];
                span = span[..end.Index];
            }

            var parts = new List<string>();
            foreach (var part in CompoundNegSplitRegex().Split(span))
            {
                var cleaned = CleanExclusion(part);
                if (cleaned.Length == 0)
                {
                    continue;
                }

                if (WordRegex().Matches(cleaned).Count > MaxNegationWords || NarrativeRegex().IsMatch(cleaned))
                {
                    // "a man with a lizard head and no memory hunts sorcerers" is a description: a long
                    // phrase right after "no" means the sentence carried on, so nothing is excluded.
                    if (parts.Count == 0)
                    {
                        return match.Value;
                    }

                    // "no harem and no video game menus popping up" still excludes the harem.
                    continue;
                }

                parts.Add(cleaned);
            }

            foreach (var cleaned in parts)
            {
                Exclude(cleaned);
            }

            return " " + rest;
        });

        posText = ConversationalFillerRegex().Replace(posText, " ");
        posText = FillerPrefixRegex().Replace(WhitespaceRegex().Replace(posText, " ").Trim(), "${genre}");
        posText = WhitespaceRegex().Replace(posText, " ").Trim(' ', ',', ';', '.');
        if (posText.Length == 0)
        {
            posText = raw.Trim();
        }

        var clauses = new List<string>(MaxClauses);
        var seenClause = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawClause in ClauseSplitRegex().Split(posText))
        {
            var c = rawClause.Trim(' ', ',', ';', '.');
            if (c.Length == 0)
            {
                continue;
            }

            var contentWords = new List<string>();
            foreach (Match m in WordRegex().Matches(c))
            {
                var w = m.Value;
                if (!Stopwords.Contains(w))
                {
                    contentWords.Add(w);
                }
            }

            if ((contentWords.Count >= 2 || (contentWords.Count == 1 && contentWords[0].Length >= 3))
                && seenClause.Add(c))
            {
                clauses.Add(c);
                if (clauses.Count >= MaxClauses)
                {
                    break;
                }
            }
        }

        if (clauses.Count == 0)
        {
            clauses.Add(posText);
        }

        var keywords = new List<string>();
        var seenKw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in FtsTokenRegex().Matches(posText))
        {
            var tok = m.Value;
            if (tok.Length >= 3 && !Stopwords.Contains(tok) && seenKw.Add(tok))
            {
                keywords.Add(tok);
                if (keywords.Count >= MaxKeywords)
                {
                    break;
                }
            }
        }

        return new ParsedDescriptiveQuery(posText, clauses, negTerms, keywords);
    }

    private static string CleanExclusion(string phrase)
    {
        var trimmed = NegLeadingModifierRegex().Replace(phrase.Trim(), string.Empty).Trim(' ', ',', ';', '.', '(', ')');
        trimmed = TrailingActionRegex().Replace(trimmed, string.Empty);
        var cleaned = WhitespaceRegex().Replace(NegationNoiseRegex().Replace(trimmed, " "), " ").Trim();
        return cleaned.Length > 0 ? cleaned : trimmed;
    }

    /// <summary>"not zombies" against "Dumbass Zombies!!!": the title settles it, whatever the tags say.</summary>
    internal static bool TitleNamesExclusion(string? title, IReadOnlyList<string> excluded)
    {
        if (string.IsNullOrEmpty(title) || excluded.Count == 0)
        {
            return false;
        }

        static string Stem(string word) => word.Length > 4 && word.EndsWith('s') ? word[..^1] : word;
        var words = string.Join(' ', WordRegex().Matches(title.ToLowerInvariant()).Select(m => Stem(m.Value)));
        return excluded.Any(term =>
        {
            var stem = string.Join(' ', WordRegex().Matches(term.ToLowerInvariant()).Select(m => Stem(m.Value)));
            return stem.Length >= 4 && $" {words} ".Contains($" {stem} ", StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// The one search behind the box: a query that names a series or a creator is answered by
    /// <see cref="SemanticSearcher"/>, anything else as a description. Measured, each loses badly on the
    /// other's queries, so the split is on what the title and credit indexes recognised, not on length.
    /// </summary>
    /// <param name="refine">
    /// Reads the best candidates with the reranker, which takes seconds. Without it the answer is quick
    /// enough to type against, and <see cref="DescriptiveSearchOutcome.CanRefine"/> says whether asking again would improve it.
    /// </param>
    public virtual async Task<DescriptiveSearchOutcome> SearchAnyAsync(
        string query, RecommendationFilters? filters = null, int limit = 60, bool refine = false, CancellationToken ct = default)
    {
        query = query?.Trim() ?? string.Empty;
        // The refined request follows the quick one with the same text, which was not a name then either.
        if (await RecallAsync(query, filters, ct) is { } remembered)
        {
            return await FinishAsync(remembered, query, Math.Clamp(limit, 1, 200), refine, ct);
        }

        var request = SearchRequest.Parse(query, DateTime.UtcNow.Year);
        var asked = new AskedTitles();
        if (await AnswerRequestAsync(query, request, filters, Math.Clamp(limit, 1, 200), asked, ct) is { } answered)
        {
            return answered;
        }

        // Always the depth the description blends in, so the next page of a description ranks like the first.
        var blendable = string.Equals(ParseQuery(query).PositiveText, query, StringComparison.Ordinal);
        var smart = await semanticSearcher.SearchAsync(
            query, filters, SmartBlendDepth, found => IsName(query, found), rankOthers: blendable, ct, asked.Exact);
        if (!smart.Unavailable && !IsName(query, smart))
        {
            var described = await DescribeAsync(query, filters, limit, refine, blendable ? smart.RankedIds : null, ct);
            if (!described.Unavailable)
            {
                return described;
            }

            smart = await semanticSearcher.SearchAsync(query, filters, SmartBlendDepth, ct);
        }

        if (!smart.Unavailable && limit > SmartBlendDepth && smart.Items.Count >= SmartBlendDepth)
        {
            smart = await semanticSearcher.SearchAsync(query, filters, limit, ct);
        }

        return new DescriptiveSearchOutcome([.. smart.Items.Take(limit)], [], [], false)
        {
            Unavailable = smart.Unavailable,
            Named = true,
            CorrectedQuery = smart.CorrectedQuery,
            Credits = smart.Credits,
        };
    }

    /// <summary>
    /// A title, a stated creator, one or two words, or a creator's name with little else. A long description
    /// often contains some obscure creator's name by accident ("big", "winter"), so there it does not count.
    /// </summary>
    internal static bool IsName(string query, SemanticSearchOutcome smart)
    {
        if (smart.Named)
        {
            return true;
        }

        var words = CatalogueText.Tokenize(query).Length;
        return words <= MaxNameWords || smart.Credits.Any(c => words <= CatalogueText.Tokenize(c.Name).Length + MaxNameWords);
    }

    public virtual Task<DescriptiveSearchOutcome> SearchAsync(
        string query, RecommendationFilters? filters = null, int limit = 60, CancellationToken ct = default) =>
        SearchAsync(query, filters, limit, refine: true, smart: null, hint: null, remember: null, ct);

    /// <param name="remember">What was asked and with which filters, when <see cref="RecallAsync"/> may answer it again.</param>
    private async Task<DescriptiveSearchOutcome> SearchAsync(
        string query, RecommendationFilters? filters, int limit, bool refine, IReadOnlyList<long>? smart, SearchRequest? hint,
        (string Query, RecommendationFilters? Filters)? remember, CancellationToken ct)
    {
        query = query?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return DescriptiveSearchOutcome.Empty;
        }

        limit = Math.Clamp(limit, 1, 200);

        var indexTask = cache.GetAsync(ct);
        var embedderTask = embedder.EnsureReadyAsync(ct);
        var profileGeneration = searchProfiles.Generation;
        var profileTask = searchProfiles.GetAsync(ct);

        var index = await indexTask;
        if (index is null || index.Count < MinIndexed)
        {
            return DescriptiveSearchOutcome.NotAvailable;
        }

        if (!await embedderTask)
        {
            return DescriptiveSearchOutcome.NotAvailable;
        }

        var plan = index.Plan(filters);
        if (plan.Impossible)
        {
            return DescriptiveSearchOutcome.Empty;
        }

        var started = DateTime.UtcNow;
        var parsed = ParseQuery(query);
        // Sexual-content tags only count as tropes when the account allows them AND the prompt asks:
        // otherwise a phrase like "swallows a cursed finger" surfaces an explicit tag as a chip.
        var adultTropes = AllowsAdult(filters) && AdultIntentRegex().IsMatch(query);
        var profileIndex = await profileTask;
        var ftsTask = searchProfiles.SearchFtsAsync(parsed.Keywords, 120, ct);

        // Over-fetched because the filters are applied afterwards.
        var synopsisTask = synopses?.SearchAsync(parsed.Keywords, SynopsisDepth * 4, id => index.TryGetRow(id, out _), index.Count, ct)
            ?? Task.FromResult<IReadOnlyList<(long Id, double Score)>>([]);

        // Smart's answer to the same text (exclusions removed) is a strong prior for the obvious
        // match: it knows titles, authors and fame, which a clause-by-clause match does not.
        var smartTask = smart is not null
            ? Task.FromResult(smart)
            : SearchSmartAsync(parsed.PositiveText, filters, ct);

        // Embed full clean positive query + all clauses in one batch. The model pads and scales by the whole
        // batch, so only an exact repeat (a query that is one clause) can be left out without moving a vector.
        var queryPrefix = options.Model.QueryPrefix;
        var prefixedTexts = new List<string>(1 + parsed.Clauses.Count)
        {
            queryPrefix + parsed.PositiveText,
        };
        foreach (var c in parsed.Clauses)
        {
            prefixedTexts.Add(queryPrefix + c);
        }

        var distinctTexts = prefixedTexts.Distinct().ToList();
        var embeddings = await Task.Run(() => embedder.EmbedQueries(distinctTexts), ct);
        var fullQueryVec = embeddings[0];
        var clauseQueryVecs = prefixedTexts.Skip(1).Select(t => embeddings[distinctTexts.IndexOf(t)]).ToList();

        float[][]? negVecs = null;
        if (parsed.NegatedTerms.Count > 0)
        {
            negVecs = await Task.Run(() => embedder.EmbedQueries(parsed.NegatedTerms.ToList()), ct);
        }

        var (tagVectors, seriesCounts) = semanticSearcher.GetTagCache(index);
        var vocab = semanticSearcher.GetVocab(index);
        var corpus = Math.Max(1, store.Count());

        var clauseTagSets = new ClauseTags?[parsed.Clauses.Count];
        var clauseWeights = new float[parsed.Clauses.Count];
        var inferredTropes = new Dictionary<int, (string Name, long SeriesCount, double Score)>();

        for (var ci = 0; ci < parsed.Clauses.Count; ci++)
        {
            var matched = tagVectors.Count > 0
                ? SelectPeakedClauseTags(clauseQueryVecs[ci], tagVectors, vocab, adultTropes, parsed.Clauses[ci], maxTags: 4)
                : [];

            if (matched.Count > 0)
            {
                var minSeriesCount = matched.Min(m => m.SeriesCount);
                clauseWeights[ci] = minSeriesCount < 1000 ? 1.8f : 1.4f;

                var entries = new List<(int Id, double Wanted, double Idf)>(matched.Count);
                var normSq = 0.0;
                foreach (var m in matched)
                {
                    var idf = seriesCounts.TryGetSeriesCount(m.Id, out var sc) && sc > 0
                        ? Math.Log((double)corpus / sc)
                        : 1.0;
                    var w = m.Similarity * idf;
                    normSq += w * w;
                    entries.Add((m.Id, w, idf));

                    if (!inferredTropes.TryGetValue(m.Id, out var existing) || m.Similarity > existing.Score)
                    {
                        inferredTropes[m.Id] = (m.Name, m.SeriesCount, m.Similarity);
                    }
                }

                if (normSq > 0)
                {
                    clauseTagSets[ci] = new ClauseTags([.. entries], normSq);
                }
            }
            else
            {
                clauseWeights[ci] = 0.75f;
            }
        }

        // The full query and every clause in one pass over the index (calibrated max(synopsis, profile)
        // when profiles are installed), then the clause tags in another. Only the full query is corrected:
        // correcting the clauses too lost 0.013 MRR on real questions.
        var scored = new List<float[]> { (Correction ?? QueryCorrection.For(options.Model))?.Apply(fullQueryVec) ?? fullQueryVec };
        scored.AddRange(clauseQueryVecs.Except(scored));
        var dense = ComputeDense(scored, index, plan, profileIndex, ct);
        var fullDense = dense[0];
        var clauseDense = clauseQueryVecs.Select(v => dense[scored.IndexOf(v)]).ToArray();
        var clauseTags = ScoreRowsAgainstTags(index, plan, clauseTagSets, ct);

        // The order rows join the pool in settles ties later, so it is the full query, then clause by clause.
        var poolSet = new HashSet<int>(1024);
        AddTopK(fullDense, 250, poolSet);
        var hints = FactHints.Of(index, hint);
        if (hints is not null)
        {
            AddTopK(hints.Keep(fullDense), HintedDepth, poolSet);
        }

        for (var ci = 0; ci < parsed.Clauses.Count; ci++)
        {
            AddTopK(clauseDense[ci], 120, poolSet);
            if (clauseTags[ci] is { } tagScores)
            {
                AddTopKPositive(tagScores, 80, poolSet);
            }
        }

        // Fielded BM25 over v10 profile text
        var bm25Ids = await ftsTask;
        var bm25Scores = new Dictionary<int, float>(bm25Ids.Count);
        var bmRank = 0;
        foreach (var id in bm25Ids)
        {
            if (index.TryGetRow(id, out var row) && index.Matches(row, plan))
            {
                if (bm25Scores.TryAdd(row, 1f / (60f + bmRank + 1)))
                {
                    poolSet.Add(row);
                    bmRank++;
                }
            }
        }

        var synopsisScores = new Dictionary<int, float>(SynopsisDepth);
        var bestSynopsis = 0.0;
        foreach (var (id, strength) in await synopsisTask)
        {
            if (synopsisScores.Count >= SynopsisDepth)
            {
                break;
            }

            if (index.TryGetRow(id, out var row) && index.Matches(row, plan))
            {
                bestSynopsis = Math.Max(bestSynopsis, strength);
                synopsisScores.TryAdd(row, bestSynopsis > 0 ? (float)(strength / bestSynopsis) : 0f);
                poolSet.Add(row);
            }
        }

        var smartIds = await smartTask;
        var smartScores = new Dictionary<int, float>(smartIds.Count);
        for (var r = 0; r < smartIds.Count; r++)
        {
            if (index.TryGetRow(smartIds[r], out var row) && index.Matches(row, plan) && smartScores.TryAdd(row, 1f - ((float)r / SmartBlendDepth)))
            {
                poolSet.Add(row);
            }
        }

        if (poolSet.Count == 0)
        {
            return new DescriptiveSearchOutcome([], [], parsed.NegatedTerms, profileIndex is not null);
        }

        // Resolve explicit negations to tag ids and genre ids
        var (badTags, badGenres) = ResolveNegations(parsed.NegatedTerms, negVecs, tagVectors, vocab, index);

        // Score every pooled candidate on calibrated multi-clause coverage
        var pool = poolSet.ToArray();
        var poolLen = pool.Length;

        var fdNorm = NormalizeOverPool(fullDense, pool, lowPercentile: 0.10);
        var clauseNorms = new float[parsed.Clauses.Count][];
        var tropeHits = new float[poolLen];
        var tropeClauseCount = 0;

        for (var ci = 0; ci < parsed.Clauses.Count; ci++)
        {
            var cdNorm = NormalizeOverPool(clauseDense[ci], pool, lowPercentile: 0.15);
            var ctArr = clauseTags[ci];
            if (ctArr is not null)
            {
                tropeClauseCount++;
                var combined = new float[poolLen];
                for (var i = 0; i < poolLen; i++)
                {
                    var ctN = (float)Math.Clamp(ctArr[pool[i]] / 0.50, 0.0, 1.0);
                    if (ctN >= 0.45f)
                    {
                        tropeHits[i] += 1f;
                    }

                    // A tag alone counts a little under a full text match, so a series that only
                    // shares a surface word with the clause cannot top it.
                    var c = cdNorm[i];
                    combined[i] = MathF.Max(c, 0.85f * ctN) + (0.25f * MathF.Min(c, ctN));
                }

                clauseNorms[ci] = combined;
            }
            else
            {
                clauseNorms[ci] = cdNorm;
            }
        }

        var weightSum = clauseWeights.Sum();
        if (weightSum <= 0f)
        {
            weightSum = 1f;
        }

        var maxBm25 = bm25Scores.Count > 0 ? bm25Scores.Values.Max() : 0f;
        var totals = new float[poolLen];
        var popPriors = new float[poolLen];
        var smartPriors = new float[poolLen];
        var negPenalties = new float[poolLen];

        var traceTerms = Trace is null && TracePool is null ? null : new float[poolLen][];
        for (var i = 0; i < poolLen; i++)
        {
            var row = pool[i];
            var wMean = 0f;
            var minClause = float.MaxValue;
            var wCov = 0f;

            for (var ci = 0; ci < clauseNorms.Length; ci++)
            {
                var v = clauseNorms[ci][i];
                var w = clauseWeights[ci] / weightSum;
                wMean += v * w;
                if (v < minClause)
                {
                    minClause = v;
                }

                if (v >= 0.45f)
                {
                    wCov += w;
                }
            }

            if (minClause == float.MaxValue)
            {
                minClause = 0f;
            }

            var tropeBonus = tropeClauseCount > 0 ? tropeHits[i] / tropeClauseCount : 0f;
            var bmNorm = maxBm25 > 0f && bm25Scores.TryGetValue(row, out var bm) ? bm / maxBm25 : 0f;
            var syn = synopsisScores.GetValueOrDefault(row);
            var pop = (float)PopularityPrior(index.PopularityAt(row));
            popPriors[i] = pop;
            var smartPrior = smartScores.GetValueOrDefault(row);
            smartPriors[i] = smartPrior;

            var score = (0.34f * fdNorm[i])
                + (0.30f * wMean)
                + (0.14f * minClause)
                + (0.12f * wCov)
                + (0.10f * tropeBonus)
                + (0.12f * bmNorm)
                + (0.20f * syn)
                + (0.28f * pop)
                + (0.30f * smartPrior)
                + (hints?.BonusAt(row) ?? 0f);

            if (badTags.Count > 0 || badGenres.Count > 0)
            {
                var pen = ComputeNegationPenalty(index, row, badTags, badGenres, seriesCounts, corpus);
                negPenalties[i] = pen;
                score -= pen;
            }

            totals[i] = score;
            if (traceTerms is not null)
            {
                traceTerms[i] = [wMean, minClause, wCov, tropeBonus, syn];
            }
        }

        var orderedPoolIndices = Enumerable.Range(0, poolLen)
            .OrderByDescending(i => totals[i])
            .ThenByDescending(i => index.RatingAt(pool[i]))
            .ToArray();

        TracePool?.Invoke(query, [.. Enumerable.Range(0, poolLen).Select(i => (index.IdAt(pool[i]), (float[])[
            fdNorm[i], .. traceTerms![i], maxBm25 > 0f && bm25Scores.TryGetValue(pool[i], out var kw) ? kw / maxBm25 : 0f, popPriors[i], smartPriors[i],
            hints?.BonusAt(pool[i]) ?? 0f, negPenalties[i], totals[i], fullDense[pool[i]], (float)index.RatingAt(pool[i]), index.PopularityAt(pool[i])]))]);

        // The strongest tag match per candidate, for the places the reranker's slice keeps for single signals.
        var tropeStrength = new float[poolLen];
        foreach (var tags in clauseTags)
        {
            for (var i = 0; tags is not null && i < poolLen; i++)
            {
                var hit = (float)tags[pool[i]];
                if (hit >= MinTropeLeader)
                {
                    tropeStrength[i] = MathF.Max(tropeStrength[i], MathF.Min(hit, 1f) * (0.5f + popPriors[i]));
                }
            }
        }

        var tropes = inferredTropes
            .OrderByDescending(kv => kv.Value.Score)
            .Take(MaxReturnedTropes)
            .Select(kv => new InferredTrope(kv.Key, kv.Value.Name, kv.Value.SeriesCount))
            .ToList();

        var stage1 = new Stage1(
            parsed, pool, orderedPoolIndices, totals, fdNorm, popPriors, smartPriors, negPenalties, tropeStrength,
            [.. pool.Select(row => synopsisScores.GetValueOrDefault(row))],
            [.. pool.Select(row => maxBm25 > 0f && bm25Scores.TryGetValue(row, out var bm) ? bm / maxBm25 : 0f)],
            traceTerms, tropes, hints is null ? null : [.. pool.Select(row => hints.BonusAt(row) * HintRerankShare)],
            new WeakReference<VectorIndex>(index), profileIndex is not null);
        // Not while the synopses are still being indexed: asking again after that should find more.
        if (remember is { } asked && synopses?.Building.IsCompleted != false)
        {
            _remembered = new Remembered(asked.Query, FilterKey(asked.Filters), Environment.TickCount64, profileGeneration, stage1);
        }

        logger.LogDebug(
            "Descriptive stage 1 for {Length}-char query ({Clauses} clauses, {Negs} negations) pooled {Pool} candidates in {Elapsed:F0}ms",
            query.Length, parsed.Clauses.Count, parsed.NegatedTerms.Count, poolLen, (DateTime.UtcNow - started).TotalMilliseconds);
        return await FinishAsync((stage1, index), query, limit, refine, ct);
    }

    /// <summary>Every candidate's signals before the reranker, indexed by place in <see cref="Pool"/>.</summary>
    private sealed record Stage1(
        ParsedDescriptiveQuery Parsed, int[] Pool, int[] Order, float[] Totals, float[] FdNorm, float[] PopPriors,
        float[] SmartPriors, float[] NegPenalties, float[] TropeStrength, float[] Synopsis, float[] Keywords,
        float[][]? TraceTerms, IReadOnlyList<InferredTrope> Tropes, float[]? Bonuses, WeakReference<VectorIndex> Index, bool UsedProfiles);

    private sealed record Remembered(string Query, string Filters, long At, int Profiles, Stage1 Stage1);

    private const long RememberMilliseconds = 120_000;

    private volatile Remembered? _remembered;

    private static string FilterKey(RecommendationFilters? filters) => JsonSerializer.Serialize(filters);

    /// <summary>
    /// The last description's first stage, about 50 KB, when this is the same question over the same index:
    /// the refined answer and the next page then only pay for what the quick one had not done.
    /// </summary>
    private async Task<(Stage1 Stage1, VectorIndex Index)?> RecallAsync(
        string query, RecommendationFilters? filters, CancellationToken ct)
    {
        if (_remembered is not { } last || last.Query != query || last.Filters != FilterKey(filters)
            || last.Profiles != searchProfiles.Generation
            || Environment.TickCount64 - last.At > RememberMilliseconds)
        {
            return null;
        }

        return await cache.GetAsync(ct) is { } index && last.Stage1.Index.TryGetTarget(out var scored) && ReferenceEquals(index, scored)
            ? (last.Stage1, index)
            : null;
    }

    private async Task<DescriptiveSearchOutcome> FinishAsync(
        (Stage1 Stage1, VectorIndex Index) found, string query, int limit, bool refine, CancellationToken ct)
    {
        var (stage1, index) = found;
        var (parsed, pool, _, totals, fdNorm, popPriors, smartPriors, _, tropeStrength, synopsis, keywords, traceTerms, tropes, bonuses, _, usedProfiles) = stage1;

        // Reranking reorders and penalises, and the stage may be asked for again.
        int[] orderedPoolIndices = [.. stage1.Order];
        float[] negPenalties = [.. stage1.NegPenalties];
        var usedReranker = false;
        var rerankCount = refine && reranker is { IsEnabled: true }
            ? Math.Min(reranker.RerankDepth, orderedPoolIndices.Length)
            : 0;
        if (rerankCount >= 2 && !reranker!.CanRerank)
        {
            reranker.Warm();
            rerankCount = 0;
        }

        if (rerankCount >= 2 && await reranker!.EnsureReadyAsync(ct))
        {
            int[] reserved = [.. orderedPoolIndices];
            ReserveChannelLeaders(
                reserved, rerankCount, negPenalties, tropeStrength, synopsis, smartPriors, fdNorm);
            var topSlice = reserved[..rerankCount];
            var rerankIds = new long[rerankCount];
            for (var i = 0; i < rerankCount; i++)
            {
                rerankIds[i] = index.IdAt(pool[topSlice[i]]);
            }

            var profileIndex = await searchProfiles.GetAsync(ct);
            var (_, seriesCounts) = semanticSearcher.GetTagCache(index);
            var vocab = semanticSearcher.GetVocab(index);
            var corpus = Math.Max(1, store.Count());
            var profileTextsTask = searchProfiles.GetProfileTextsAsync(rerankIds, ct);
            var cardFieldsTask = semanticSearcher.LoadCardFieldsAsync(rerankIds, ct);
            var profileTexts = await profileTextsTask;
            var cardFields = await cardFieldsTask;

            var docs = new string[rerankCount];
            for (var i = 0; i < rerankCount; i++)
            {
                var poolIdx = topSlice[i];
                var row = pool[poolIdx];
                var id = rerankIds[i];
                cardFields.TryGetValue(id, out var fields);
                profileTexts.TryGetValue(id, out var profile);
                var isThin = profileIndex is not null
                    && profileIndex.TryGetSlot(id, out var slot)
                    && profileIndex.IsThinAt(slot);
                var topTags = ExtractTopTagNames(index, row, vocab, seriesCounts, corpus, maxTags: 8);
                docs[i] = BuildCandidateCardText(
                    fields?.Title,
                    fields?.Genres,
                    topTags,
                    profile,
                    fields?.Description,
                    isThin);
                if (TitleNamesExclusion(fields?.Title, parsed.NegatedTerms))
                {
                    negPenalties[poolIdx] += TitleExclusionPenalty;
                }
            }

            var logits = await ScoreCardsAsync(reranker, parsed.PositiveText, docs, ct);
            Trace?.Invoke(query, [.. topSlice.Select((p, i) => new TraceRow(
                index.IdAt(pool[p]), fdNorm[p], traceTerms![p], keywords[p],
                popPriors[p], smartPriors[p], negPenalties[p], totals[p], logits?[i], docs[i]))]);
            if (logits is not null && logits.Length == rerankCount)
            {
                var reranked = RerankTopSlice(
                    topSlice,
                    logits,
                    totals,
                    popPriors,
                    negPenalties,
                    poolIdx => index.RatingAt(pool[poolIdx]),
                    smartPriors,
                    poolIdx => synopsis[poolIdx],
                    bonuses is null ? null : poolIdx => bonuses[poolIdx]);
                Array.Copy(reranked, 0, reserved, 0, rerankCount);
                orderedPoolIndices = reserved;
                usedReranker = true;
            }
        }

        var winnerIds = orderedPoolIndices
            .Take(limit + CollapseHeadroom)
            .Select(i => index.IdAt(pool[i]))
            .ToList();

        var hydrated = await semanticSearcher.HydrateAsync(winnerIds, ct);
        var items = CollapseSameWork(hydrated, index).Take(limit).ToList();

        if (!refine && items.Count > 1)
        {
            reranker?.Warm();
        }

        var canRefine = !refine && reranker is { CanRerank: true } && items.Count > 1;

        return new DescriptiveSearchOutcome(
            items, tropes, parsed.NegatedTerms, usedProfiles, usedReranker)
        {
            CanRefine = canRefine,
        };
    }

    private const int BlockRows = 512;

    private static float[][] ComputeDense(
        IReadOnlyList<float[]> queries, VectorIndex index, FilterPlan plan, SearchProfileIndex? profileIndex, CancellationToken ct)
    {
        var count = index.Count;
        var dim = index.Dimensions;
        if (queries.Any(q => q.Length != dim))
        {
            return [.. queries.Select(_ => Enumerable.Repeat(float.NegativeInfinity, count).ToArray())];
        }

        if (profileIndex is not null && profileIndex.Dimensions == dim)
        {
            return profileIndex.ComputeAlignedDenseScores(index, plan, queries, ct: ct);
        }

        var dots = new PackedDots(queries, dim);
        var scores = queries.Select(_ => new float[count]).ToArray();
        Parallel.For(0, (count + BlockRows - 1) / BlockRows, new ParallelOptions { CancellationToken = ct }, b =>
        {
            Span<sbyte> scratch = dim <= 1024 ? stackalloc sbyte[dim] : new sbyte[dim];
            Span<int> sums = stackalloc int[dots.Count];
            for (var row = b * BlockRows; row < Math.Min(count, (b + 1) * BlockRows); row++)
            {
                var matches = index.Matches(row, plan);
                if (matches)
                {
                    dots.Dot(index.PackedRow(row), scratch, sums);
                }

                for (var q = 0; q < dots.Count; q++)
                {
                    scores[q][row] = matches ? sums[q] * dots.Scales[q] * index.ScaleAt(row) : float.NegativeInfinity;
                }
            }
        });

        return scores;
    }

    private static List<(int Id, double Similarity, string Name, long SeriesCount)> SelectPeakedClauseTags(
        float[] clauseVector,
        CompactTagVectors tagVectors,
        Dictionary<int, TagInfo> vocab,
        bool allowAdult,
        string clause,
        int maxTags)
    {
        var clauseFemale = FemaleWordRegex().IsMatch(clause);
        var clauseMale = MaleWordRegex().IsMatch(clause);
        var count = tagVectors.Count;
        var sims = new (int Id, double Sim)[count];
        for (var i = 0; i < count; i++)
        {
            sims[i] = (
                tagVectors.IdAt(i),
                EmbeddingMath.DotFloatSbyte(clauseVector, tagVectors.VectorAt(i), tagVectors.ScaleAt(i)));
        }

        Array.Sort(sims, (a, b) => b.Sim.CompareTo(a.Sim));
        var median = sims[count / 2].Sim;

        var chosen = new List<(int Id, double Similarity, string Name, long SeriesCount)>(maxTags);
        double? bestValid = null;
        var scanCap = Math.Min(count, 60);
        for (var i = 0; i < scanCap; i++)
        {
            var (tid, sim) = sims[i];
            if (!vocab.TryGetValue(tid, out var info))
            {
                continue;
            }

            if (info.IsSpoiler || info.SeriesCount < 15 || info.SeriesCount > 30_000)
            {
                continue;
            }

            if (ExcludedNoiseCategories.Contains(info.Category))
            {
                continue;
            }

            if (!allowAdult && info.Category.Equals("Sexual Content", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // "Lizard Girl" for "a man with a lizard head": a tag about the other sex than the one
            // the clause names is a surface-word match, not the story.
            if (GenderConflicts(info.Name, clauseFemale, clauseMale))
            {
                continue;
            }

            if (bestValid is null)
            {
                bestValid = sim;
                if (bestValid.Value < 0.425 || (bestValid.Value - median) < 0.12)
                {
                    return [];
                }
            }

            var floor = Math.Max(bestValid.Value * 0.90, median + 0.11);
            if (sim < floor)
            {
                break;
            }

            chosen.Add((tid, sim, info.Name, info.SeriesCount));
            if (chosen.Count >= maxTags)
            {
                break;
            }
        }

        return chosen;
    }

    /// <summary>One clause's tags with the squared norm of their weights, or null when it named none.</summary>
    private sealed record ClauseTags((int Id, double Wanted, double Idf)[] Entries, double NormSq);

    /// <summary>Every row's tag score for each clause that named tags, reading each row's tags once.</summary>
    private static double[]?[] ScoreRowsAgainstTags(
        VectorIndex index, FilterPlan plan, ClauseTags?[] clauses, CancellationToken ct)
    {
        var count = index.Count;
        var scores = clauses.Select(c => c is null ? null : new double[count]).ToArray();
        var maxId = clauses.Max(c => c?.Entries.Max(e => e.Id)) ?? -1;
        if (maxId < 0)
        {
            return scores;
        }

        // Tag id to the clauses that want it. A row carries up to 200 tags and a query names a few.
        var wantedBy = new (int Clause, double Wanted, double Idf)[]?[maxId + 1];
        for (var c = 0; c < clauses.Length; c++)
        {
            foreach (var (id, wanted, idf) in clauses[c]?.Entries ?? [])
            {
                wantedBy[id] = [.. wantedBy[id] ?? [], (c, wanted, idf)];
            }
        }

        Parallel.For(0, (count + BlockRows - 1) / BlockRows, new ParallelOptions { CancellationToken = ct }, b =>
        {
            Span<double> dots = stackalloc double[clauses.Length];
            for (var row = b * BlockRows; row < Math.Min(count, (b + 1) * BlockRows); row++)
            {
                if (!index.Matches(row, plan))
                {
                    continue;
                }

                dots.Clear();
                var hit = false;
                var tags = index.TagsAt(row);
                for (var t = 0; t < tags.Count; t++)
                {
                    var (id, cls) = tags[t];
                    if ((uint)id >= (uint)wantedBy.Length || wantedBy[id] is not { } wants)
                    {
                        continue;
                    }

                    hit = true;
                    foreach (var (clause, wanted, idf) in wants)
                    {
                        dots[clause] += wanted * TagMath.ClassWeight(cls) * idf;
                    }
                }

                for (var c = 0; hit && c < dots.Length; c++)
                {
                    if (dots[c] > 0)
                    {
                        scores[c]![row] = dots[c] / clauses[c]!.NormSq;
                    }
                }
            }
        });

        return scores;
    }

    private static (Dictionary<int, float> BadTags, HashSet<int> BadGenres) ResolveNegations(
        IReadOnlyList<string> negTerms,
        float[][]? negVecs,
        CompactTagVectors tagVectors,
        Dictionary<int, TagInfo> vocab,
        VectorIndex index)
    {
        var badTags = new Dictionary<int, float>();
        var badGenres = new HashSet<int>();
        if (negTerms.Count == 0)
        {
            return (badTags, badGenres);
        }

        void TryAddGenre(string name)
        {
            if (index.TryGetGenreId(name, out var gid))
            {
                badGenres.Add(gid);
            }
        }

        for (var i = 0; i < negTerms.Count; i++)
        {
            // "no romance stuff" excludes the genre. "no love triangle drama" does not exclude every
            // Drama: a genre word inside a longer phrase is left to the tag match below.
            var tl = negTerms[i].Trim().ToLowerInvariant();
            foreach (var g in KnownGenres)
            {
                if (tl.Equals(g, StringComparison.OrdinalIgnoreCase))
                {
                    TryAddGenre(g);
                }
            }

            if (tl.Contains("magic", StringComparison.Ordinal) || tl.Contains("monster", StringComparison.Ordinal))
            {
                TryAddGenre("Fantasy");
            }

            if (tl.Contains("superpower", StringComparison.Ordinal))
            {
                TryAddGenre("Supernatural");
                TryAddGenre("Fantasy");
            }

            if (tl.Contains("school", StringComparison.Ordinal))
            {
                TryAddGenre("School Life");
            }

            if (tl is "fighting" or "fights" or "combat" or "battles")
            {
                TryAddGenre("Action");
                TryAddGenre("Martial Arts");
            }

            if (tl.Contains("fanservice", StringComparison.Ordinal) || tl.Contains("fan service", StringComparison.Ordinal))
            {
                TryAddGenre("Ecchi");
            }

            // People name what they see on the page; the tags name the device behind it.
            var gameTerm = GameMechanicsRegex().IsMatch(tl);
            var cheatTerm = CheatPowerRegex().IsMatch(tl);
            foreach (var (tid, info) in gameTerm || cheatTerm ? vocab : [])
            {
                if ((gameTerm && GameMechanicsTags.Contains(info.Name)) || (cheatTerm && info.Name == "Cheat Skills"))
                {
                    badTags[tid] = 1f;
                }
            }

            if (negVecs is null || i >= negVecs.Length || tagVectors.Count == 0)
            {
                continue;
            }

            var nv = negVecs[i];
            var count = tagVectors.Count;
            var sims = new (int Id, double Sim)[count];
            for (var t = 0; t < count; t++)
            {
                sims[t] = (
                    tagVectors.IdAt(t),
                    EmbeddingMath.DotFloatSbyte(nv, tagVectors.VectorAt(t), tagVectors.ScaleAt(t)));
            }

            Array.Sort(sims, (a, b) => b.Sim.CompareTo(a.Sim));
            var best = sims[0].Sim;
            var median = sims[count / 2].Sim;
            var scanCap = Math.Min(count, 15);
            for (var k = 0; k < scanCap; k++)
            {
                var (tid, sim) = sims[k];
                if (!vocab.TryGetValue(tid, out var info) || info.SeriesCount < 20)
                {
                    continue;
                }

                // "love triangle drama" names Love Triangles, not everything tagged Drama.
                var nl = info.Name.ToLowerInvariant();
                var exactish = nl.Length >= 4
                    && (nl.Contains(tl, StringComparison.Ordinal) || (nl.Contains(' ') && tl.Contains(nl, StringComparison.Ordinal)));
                var floor = Math.Max(Math.Max(best * 0.88, median + 0.22), 0.55);
                if (exactish || sim >= floor)
                {
                    var w = exactish ? 1f : (float)sim;
                    if (!badTags.TryGetValue(tid, out var prev) || w > prev)
                    {
                        badTags[tid] = w;
                    }
                }
            }
        }

        return (badTags, badGenres);
    }

    private static float ComputeNegationPenalty(
        VectorIndex index,
        int row,
        Dictionary<int, float> badTags,
        HashSet<int> badGenres,
        TagSeriesCounts seriesCounts,
        int corpus)
    {
        var pen = 0f;
        if (badTags.Count > 0)
        {
            var tags = index.TagsAt(row);
            if (tags.Count > 0)
            {
                var negScore = 0.0;
                var centrality = 0.0;
                for (var t = 0; t < tags.Count; t++)
                {
                    var (tid, cls) = tags[t];
                    if (badTags.TryGetValue(tid, out var w))
                    {
                        var idf = seriesCounts.TryGetSeriesCount(tid, out var sc) && sc > 0
                            ? Math.Log((double)corpus / sc)
                            : 1.0;
                        var weight = TagMath.ClassWeight(cls);
                        negScore += w * weight * idf;
                        centrality = Math.Max(centrality, w * weight);
                    }
                }

                if (negScore > 0)
                {
                    // A tag that only grazes the story costs little: "no love triangle drama" must not
                    // bury a series whose readers once ticked Love Triangles.
                    pen += MathF.Min(0.65f, 0.25f + (0.15f * (float)negScore)) * (float)Math.Min(1.0, centrality);
                }
            }
        }

        if (badGenres.Count > 0)
        {
            var genres = index.GenresAt(row);
            for (var g = 0; g < genres.Length; g++)
            {
                if (badGenres.Contains(genres[g]))
                {
                    pen += 0.40f;
                    break;
                }
            }
        }

        return pen;
    }

    private static void AddTopK(float[] scores, int k, HashSet<int> dest)
    {
        var heap = new TopRowHeap<float>(Math.Min(k, scores.Length));
        for (var i = 0; i < scores.Length; i++)
        {
            if (!float.IsNegativeInfinity(scores[i]))
            {
                heap.Offer(scores[i], i);
            }
        }

        foreach (var (row, _) in heap.DrainPairsDescending())
        {
            dest.Add(row);
        }
    }

    private static void AddTopKPositive(double[] scores, int k, HashSet<int> dest)
    {
        var heap = new TopRowHeap<double>(Math.Min(k, scores.Length));
        for (var i = 0; i < scores.Length; i++)
        {
            if (scores[i] > 0)
            {
                heap.Offer(scores[i], i);
            }
        }

        foreach (var (row, _) in heap.DrainPairsDescending())
        {
            dest.Add(row);
        }
    }

    private static float[] NormalizeOverPool(float[] scores, int[] pool, double lowPercentile)
    {
        var vals = new float[pool.Length];
        var finite = new List<float>(pool.Length);
        var max = float.NegativeInfinity;
        for (var i = 0; i < pool.Length; i++)
        {
            var v = scores[pool[i]];
            vals[i] = v;
            if (!float.IsNegativeInfinity(v))
            {
                finite.Add(v);
                if (v > max)
                {
                    max = v;
                }
            }
        }

        if (finite.Count == 0)
        {
            return new float[pool.Length];
        }

        finite.Sort();
        var loIdx = Math.Clamp((int)(finite.Count * lowPercentile), 0, finite.Count - 1);
        var lo = finite[loIdx];
        var span = MathF.Max(max - lo, 1e-5f);

        var norm = new float[pool.Length];
        for (var i = 0; i < pool.Length; i++)
        {
            var v = vals[i];
            norm[i] = float.IsNegativeInfinity(v) ? 0f : Math.Clamp((v - lo) / span, 0f, 1f);
        }

        return norm;
    }

    private static bool AllowsAdult(RecommendationFilters? filters)
    {
        if (filters?.ContentRatings is not { Count: > 0 } allowed)
        {
            return false;
        }

        foreach (var r in allowed)
        {
            if (r.Equals(ContentRating.Erotica, StringComparison.OrdinalIgnoreCase)
                || r.Equals(ContentRating.Pornographic, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static double PopularityPrior(int rank)
    {
        var clamped = rank == VectorIndex.Unknown ? PopularityFloorRank : Math.Clamp(rank, 1, PopularityFloorRank);
        return 1.0 - (Math.Log(clamped) / Math.Log(PopularityFloorRank));
    }

    /// <summary>
    /// Moves the leaders of each single signal into the last places of the slice the reranker reads.
    /// A series only one signal recognises ("sits next to strangers on the bus" is in one synopsis)
    /// scores low on the combined first stage and would never be read otherwise.
    /// </summary>
    internal static void ReserveChannelLeaders(int[] order, int sliceLength, float[] negPenalties, params float[][] channels)
    {
        var inSlice = order.Take(sliceLength).ToHashSet();
        var leaders = new List<int>();
        foreach (var channel in channels)
        {
            leaders.AddRange(Enumerable.Range(0, channel.Length)
                .Where(i => channel[i] > 0f && negPenalties[i] < MaxLeaderPenalty)
                .OrderByDescending(i => channel[i])
                .Take(LeadersPerChannel)
                .Where(inSlice.Add));
        }

        if (leaders.Count == 0 || leaders.Count >= sliceLength)
        {
            return;
        }

        var reserved = leaders.ToHashSet();
        var reordered = new List<int>(order.Length);
        reordered.AddRange(order.Take(sliceLength - leaders.Count));
        reordered.AddRange(leaders);
        reordered.AddRange(order.Skip(sliceLength - leaders.Count).Where(i => !reserved.Contains(i)));
        reordered.CopyTo(order);
    }

    internal static int[] RerankTopSlice(
        int[] topIndices,
        float[] logits,
        float[] stage1Totals,
        float[] popPriors,
        float[] negPenalties,
        Func<int, double> ratingOf,
        float[]? smartPriors = null,
        Func<int, float>? synopsisOf = null,
        Func<int, float>? bonusOf = null)
    {
        var n = topIndices.Length;
        if (n <= 1 || logits.Length != n)
        {
            return [.. topIndices];
        }

        var minLogit = float.PositiveInfinity;
        var maxLogit = float.NegativeInfinity;
        var minStage1 = float.PositiveInfinity;
        var maxStage1 = float.NegativeInfinity;

        for (var i = 0; i < n; i++)
        {
            var l = logits[i];
            if (l < minLogit) minLogit = l;
            if (l > maxLogit) maxLogit = l;

            var s = stage1Totals[topIndices[i]];
            if (s < minStage1) minStage1 = s;
            if (s > maxStage1) maxStage1 = s;
        }

        var logitSpan = maxLogit - minLogit;
        var stage1Span = maxStage1 - minStage1;
        var blended = new (int PoolIdx, float Score, double Rating)[n];

        for (var i = 0; i < n; i++)
        {
            var poolIdx = topIndices[i];
            var normLogit = logitSpan > 1e-5f ? (logits[i] - minLogit) / logitSpan : 0.5f;
            var normStage1 = stage1Span > 1e-5f ? (stage1Totals[poolIdx] - minStage1) / stage1Span : 0.5f;
            // Fitted on 1,036 known-answer queries by cross-validation (research/descriptive-search/2026-12-23-smart-push/ft).
            var score = smartPriors is null
                ? (0.58f * normLogit) + (0.24f * normStage1) + (0.18f * popPriors[poolIdx])
                : (0.45f * normLogit) + (0.25f * normStage1) + (0.18f * popPriors[poolIdx])
                    + (0.06f * smartPriors[poolIdx]) + (0.06f * (synopsisOf?.Invoke(poolIdx) ?? 0f));
            score += (bonusOf?.Invoke(poolIdx) ?? 0f) - negPenalties[poolIdx];
            blended[i] = (poolIdx, score, ratingOf(poolIdx));
        }

        Array.Sort(blended, (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : b.Rating.CompareTo(a.Rating);
        });

        var result = new int[n];
        for (var i = 0; i < n; i++)
        {
            result[i] = blended[i].PoolIdx;
        }

        return result;
    }

    internal static string BuildCandidateCardText(
        string? title,
        string? genres,
        IReadOnlyList<string> topTags,
        ProfileText? profile,
        string? description,
        bool isThinProfile)
    {
        var parts = new List<string>(7);
        if (!string.IsNullOrWhiteSpace(title))
        {
            parts.Add(title.Trim() + ".");
        }

        if (!string.IsNullOrWhiteSpace(genres))
        {
            parts.Add("Genres: " + genres.Trim() + ".");
        }

        if (topTags.Count > 0)
        {
            parts.Add("Tags: " + string.Join(", ", topTags) + ".");
        }

        var cleanDesc = string.IsNullOrWhiteSpace(description)
            ? string.Empty
            : WhitespaceRegex().Replace(description.Trim(), " ");

        void Add(string label, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                parts.Add(label + text);
            }
        }

        // What happens comes first: the model stops reading at its token budget. A thin profile was
        // written from very little, so the synopsis goes ahead of it.
        var synopsis = TruncateAtBoundary(cleanDesc, CardSynopsisChars);
        Add(isThinProfile ? "Synopsis: " : "Premise: ", isThinProfile ? synopsis : profile?.Premise);
        Add(isThinProfile ? "Premise: " : "Synopsis: ", isThinProfile ? profile?.Premise : synopsis);
        Add("Tone: ", profile?.Tone);
        Add("Characters: ", profile?.Characters);
        return string.Join(" ", parts);
    }

    private static string TruncateAtBoundary(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', maxChars);
        if (cut < maxChars / 2)
        {
            cut = maxChars;
        }

        return text[..cut];
    }

    private static List<string> ExtractTopTagNames(
        VectorIndex index,
        int row,
        Dictionary<int, TagInfo> vocab,
        TagSeriesCounts seriesCounts,
        int corpus,
        int maxTags)
    {
        var tags = index.TagsAt(row);
        if (tags.Count == 0)
        {
            return [];
        }

        var ranked = new List<(string Name, double Weight)>(tags.Count);
        for (var t = 0; t < tags.Count; t++)
        {
            var (tid, cls) = tags[t];
            var clsWeight = TagMath.ClassWeight(cls);
            if (clsWeight < 0.4)
            {
                continue;
            }

            if (!vocab.TryGetValue(tid, out var info)
                || info.IsSpoiler
                || ExcludedNoiseCategories.Contains(info.Category))
            {
                continue;
            }

            var idf = seriesCounts.TryGetSeriesCount(tid, out var sc) && sc > 0
                ? Math.Log((double)corpus / sc)
                : 1.0;
            ranked.Add((info.Name, clsWeight * idf));
        }

        if (ranked.Count == 0)
        {
            return [];
        }

        ranked.Sort((a, b) => b.Weight.CompareTo(a.Weight));
        var names = new List<string>(Math.Min(maxTags, ranked.Count));
        for (var i = 0; i < ranked.Count && names.Count < maxTags; i++)
        {
            names.Add(ranked[i].Name);
        }

        return names;
    }

    private static bool GenderConflicts(string tagName, bool clauseFemale, bool clauseMale)
    {
        var tagFemale = FemaleWordRegex().IsMatch(tagName);
        var tagMale = MaleWordRegex().IsMatch(tagName);
        return (tagFemale && !tagMale && clauseMale && !clauseFemale)
            || (tagMale && !tagFemale && clauseFemale && !clauseMale);
    }

    private const int MaxRememberedCards = 160;

    private sealed record RememberedScores(string Query, Dictionary<string, float> Scores);

    private volatile RememberedScores _lastScores = new(string.Empty, []);

    /// <summary>
    /// Keeps the last query's scores, so the next page or a changed filter only pays for cards it has not read.
    /// </summary>
    private async Task<float[]?> ScoreCardsAsync(
        CrossEncoderReranker model, string query, string[] docs, CancellationToken ct)
    {
        var last = _lastScores;
        var known = last.Query == query ? last.Scores : [];
        var missing = docs.Where(d => !known.ContainsKey(d)).Distinct().ToList();
        if (missing.Count > 0)
        {
            if (await model.ScoreAsync(query, missing, ct) is not { } fresh || fresh.Length != missing.Count)
            {
                return null;
            }

            known = known.Count + missing.Count > MaxRememberedCards ? [] : new Dictionary<string, float>(known);
            for (var i = 0; i < missing.Count; i++)
            {
                known[missing[i]] = fresh[i];
            }

            foreach (var doc in docs)
            {
                if (last.Query == query && last.Scores.TryGetValue(doc, out var score))
                {
                    known[doc] = score;
                }
            }

            _lastScores = new RememberedScores(query, known);
        }

        return [.. docs.Select(d => known[d])];
    }

    private async Task<IReadOnlyList<long>> SearchSmartAsync(string text, RecommendationFilters? filters, CancellationToken ct)
    {
        try
        {
            return (await semanticSearcher.SearchAsync(text, filters, SmartBlendDepth, _ => false, rankOthers: true, ct)).RankedIds;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Smart prior for a descriptive search failed; ranking without it");
            return [];
        }
    }

    [GeneratedRegex(@"(?:\b(?:official\s+)?anthology\b|\bdj\s+-|\(pre-serialization\)|\bfan\s?book\b|\bofficial\s+guide\b|\b4-koma\s+anthology\b)", RegexOptions.IgnoreCase)]
    private static partial Regex DerivativeTitleRegex();

    [GeneratedRegex(@"(?:\s*[:\(\[△]|\s+-\s+|\s+dj\b).*$", RegexOptions.IgnoreCase)]
    private static partial Regex TitleTailRegex();

    [GeneratedRegex(@"(?:\s+(?:\d+|0|i{1,3}|iv|v|vi{0,3}|ix|x))+$", RegexOptions.IgnoreCase)]
    private static partial Regex TitleNumberRegex();

    /// <summary>
    /// One entry per work at the top of the page: sequels, prototypes, spin-offs and same-titled
    /// rows collapse onto the most popular member, which takes the group's best position. The
    /// rest, and anthologies or doujinshi, move below every other result rather than vanishing.
    /// </summary>
    internal static List<MangaBakaRecommendation> CollapseSameWork(IReadOnlyList<MangaBakaRecommendation> items, VectorIndex index)
    {
        var n = items.Count;
        var groupOf = new int[n];
        var keyToGroup = new Dictionary<string, int>(StringComparer.Ordinal);
        var parent = new List<int>();
        int Find(int g)
        {
            while (parent[g] != g)
            {
                parent[g] = parent[parent[g]];
                g = parent[g];
            }

            return g;
        }

        int GroupFor(string key, int fallback)
        {
            if (keyToGroup.TryGetValue(key, out var g))
            {
                return g;
            }

            keyToGroup[key] = fallback;
            return fallback;
        }

        var rows = new int[n];
        for (var i = 0; i < n; i++)
        {
            parent.Add(i);
            groupOf[i] = i;
            rows[i] = long.TryParse(items[i].ProviderId, out var id) && index.TryGetRow(id, out var row) ? row : -1;

            var keys = new List<string>(2);
            if (rows[i] >= 0 && index.FranchiseAt(rows[i]) is var f && f != VectorIndex.Unknown)
            {
                keys.Add("f:" + f.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            var root = TitleNumberRegex().Replace(TitleTailRegex().Replace(items[i].Title ?? string.Empty, string.Empty), string.Empty).Trim().ToLowerInvariant();
            if (root.Length >= 4)
            {
                keys.Add("t:" + root);
            }

            foreach (var key in keys)
            {
                var g = Find(GroupFor(key, i));
                var mine = Find(i);
                if (g != mine)
                {
                    parent[Math.Max(g, mine)] = Math.Min(g, mine);
                }
            }
        }

        // The representative is the best-known member; ties keep the higher-ranked one.
        var best = new Dictionary<int, int>();
        for (var i = 0; i < n; i++)
        {
            if (DerivativeTitleRegex().IsMatch(items[i].Title ?? string.Empty))
            {
                continue;
            }

            var g = Find(i);
            if (!best.TryGetValue(g, out var cur) || PopularityKey(index, rows[i]) < PopularityKey(index, rows[cur]))
            {
                best[g] = i;
            }
        }

        var head = new List<MangaBakaRecommendation>(n);
        var tail = new List<MangaBakaRecommendation>();
        var placed = new HashSet<int>();
        for (var i = 0; i < n; i++)
        {
            var g = Find(i);
            if (best.TryGetValue(g, out var rep))
            {
                if (placed.Add(g))
                {
                    head.Add(items[rep]);
                }

                if (i != rep)
                {
                    tail.Add(items[i]);
                }
            }
            else
            {
                tail.Add(items[i]);
            }
        }

        head.AddRange(tail);
        return head;
    }

    private static int PopularityKey(VectorIndex index, int row)
    {
        if (row < 0)
        {
            return int.MaxValue;
        }

        var p = index.PopularityAt(row);
        return p == VectorIndex.Unknown ? int.MaxValue : p;
    }
}
