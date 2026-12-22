using System.Text.RegularExpressions;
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
    SynopsisIndex? synopses = null)
{
    /// <summary>One reranked candidate's signals, for <c>distribution/eval-describe.cs --trace</c>.</summary>
    internal sealed record TraceRow(long Id, float Fd, float[] Clause, float Bm, float Pop, float Smart, float Neg, float Total, float? Logit, string Doc);

    internal Action<string, List<TraceRow>>? Trace { get; set; }

    private const int MinIndexed = 1000;
    private const int PopularityFloorRank = 200_000;
    private const int MaxClauses = 6;
    private const int MaxReturnedTropes = 6;

    /// <summary>How many of Smart's answers to the same text join the pool and lend their rank.</summary>
    private const int SmartBlendDepth = 60;

    private const int MaxKeywords = 20;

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

    [GeneratedRegex(@"^(?:(?:i'?m\s+)?looking\s+for\s+|find\s+me\s+|show\s+me\s+|i\s+want\s+)?(?:(?:that|the|this|a)\s+(?:one|manga|manhwa|manhua|series|story|webtoon|comic)\s+(?:where|about|with|in\s+which)\s+|something\s+about\s+|this\s+|some\s+)", RegexOptions.IgnoreCase)]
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

        var wanted = UnwantedClauseRegex().Replace(raw, match =>
        {
            // "not someone who gets handed cheat powers" names what to leave out. "not another one where
            // every guy falls for her" does not, in a form a tag could match.
            var named = CleanExclusion(UnwantedClausePrefixRegex().Replace(match.Value.Trim(), string.Empty));
            if (named.Length >= 3 && WordRegex().Matches(named).Count <= MaxNegationWords
                && !NarrativeRegex().IsMatch(named) && seenNeg.Add(named))
            {
                negTerms.Add(named);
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
                if (cleaned.Length >= 3 && seenNeg.Add(cleaned))
                {
                    negTerms.Add(cleaned);
                }
            }

            return " " + rest;
        });

        posText = ConversationalFillerRegex().Replace(posText, " ");
        posText = FillerPrefixRegex().Replace(WhitespaceRegex().Replace(posText, " ").Trim(), string.Empty);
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

    public virtual async Task<DescriptiveSearchOutcome> SearchAsync(
        string query, RecommendationFilters? filters = null, int limit = 60, CancellationToken ct = default)
    {
        query = query?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return DescriptiveSearchOutcome.Empty;
        }

        limit = Math.Clamp(limit, 1, 200);

        var indexTask = cache.GetAsync(ct);
        var embedderTask = embedder.EnsureReadyAsync(ct);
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
        var synopsisTask = synopses?.SearchAsync(parsed.Keywords, SynopsisDepth * 4, id => index.TryGetRow(id, out _), ct)
            ?? Task.FromResult<IReadOnlyList<(long Id, double Score)>>([]);

        // Smart's answer to the same text (exclusions removed) is a strong prior for the obvious
        // match: it knows titles, authors and fame, which a clause-by-clause match does not.
        var smartTask = SearchSmartAsync(parsed.PositiveText, filters, ct);

        // Embed full clean positive query + all clauses in one batch
        var queryPrefix = options.Model.QueryPrefix;
        var prefixedTexts = new List<string>(1 + parsed.Clauses.Count)
        {
            queryPrefix + parsed.PositiveText,
        };
        foreach (var c in parsed.Clauses)
        {
            prefixedTexts.Add(queryPrefix + c);
        }

        var embeddings = await Task.Run(() => embedder.EmbedBatch(prefixedTexts), ct);
        var fullQueryVec = embeddings[0];
        var clauseQueryVecs = embeddings.Skip(1).ToList();

        float[][]? negVecs = null;
        if (parsed.NegatedTerms.Count > 0)
        {
            negVecs = await Task.Run(() => embedder.EmbedBatch(parsed.NegatedTerms.ToList()), ct);
        }

        var dim = index.Dimensions;
        var poolSet = new HashSet<int>(1024);

        // Full-query dense scan (calibrated max(synopsis, profile) when profiles are installed)
        var fullDense = ComputeDense(fullQueryVec, index, plan, profileIndex, ct);
        AddTopK(fullDense, 250, poolSet);

        var (tagVectors, seriesCounts) = semanticSearcher.GetTagCache(index);
        var vocab = store.GetVocab();
        var corpus = Math.Max(1, store.Count());

        var clauseDense = new float[parsed.Clauses.Count][];
        var clauseTags = new double[]?[parsed.Clauses.Count];
        var clauseWeights = new float[parsed.Clauses.Count];
        var inferredTropes = new Dictionary<int, (string Name, long SeriesCount, double Score)>();

        for (var ci = 0; ci < parsed.Clauses.Count; ci++)
        {
            var cqv = clauseQueryVecs[ci];
            var cd = ComputeDense(cqv, index, plan, profileIndex, ct);
            clauseDense[ci] = cd;
            AddTopK(cd, 120, poolSet);

            var matched = tagVectors.Count > 0
                ? SelectPeakedClauseTags(cqv, tagVectors, vocab, adultTropes, parsed.Clauses[ci], maxTags: 4)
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
                    var tScores = ScoreAllRowsAgainstTags(index, plan, [.. entries], normSq, ct);
                    clauseTags[ci] = tScores;
                    AddTopKPositive(tScores, 80, poolSet);
                }
            }
            else
            {
                clauseWeights[ci] = 0.75f;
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

        var traceTerms = Trace is null ? null : new float[poolLen][];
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
            var smart = smartScores.TryGetValue(row, out var sm) ? sm : 0f;
            smartPriors[i] = smart;

            var score = (0.34f * fdNorm[i])
                + (0.30f * wMean)
                + (0.14f * minClause)
                + (0.12f * wCov)
                + (0.10f * tropeBonus)
                + (0.12f * bmNorm)
                + (0.20f * syn)
                + (0.28f * pop)
                + (0.30f * smart);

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

        var usedReranker = false;
        var rerankCount = reranker is { IsEnabled: true }
            ? Math.Min(reranker.RerankDepth, orderedPoolIndices.Length)
            : 0;
        if (rerankCount >= 2 && await reranker!.EnsureReadyAsync(ct))
        {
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

            ReserveChannelLeaders(
                orderedPoolIndices, rerankCount, negPenalties, tropeStrength,
                [.. Enumerable.Range(0, poolLen).Select(i => synopsisScores.GetValueOrDefault(pool[i]))], smartPriors, fdNorm);
            var topSlice = orderedPoolIndices[..rerankCount];
            var rerankIds = new long[rerankCount];
            for (var i = 0; i < rerankCount; i++)
            {
                rerankIds[i] = index.IdAt(pool[topSlice[i]]);
            }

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

            var logits = await reranker.ScoreAsync(parsed.PositiveText, docs, ct);
            Trace?.Invoke(query, [.. topSlice.Select((p, i) => new TraceRow(
                index.IdAt(pool[p]), fdNorm[p], traceTerms![p],
                maxBm25 > 0f && bm25Scores.TryGetValue(pool[p], out var keyword) ? keyword / maxBm25 : 0f,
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
                    poolIdx => synopsisScores.GetValueOrDefault(pool[poolIdx]));
                Array.Copy(reranked, 0, orderedPoolIndices, 0, rerankCount);
                usedReranker = true;
            }
        }

        var winnerIds = orderedPoolIndices
            .Take(limit + CollapseHeadroom)
            .Select(i => index.IdAt(pool[i]))
            .ToList();

        var hydrated = await semanticSearcher.HydrateAsync(winnerIds, ct);
        var items = CollapseSameWork(hydrated, index).Take(limit).ToList();

        var tropes = inferredTropes
            .OrderByDescending(kv => kv.Value.Score)
            .Take(MaxReturnedTropes)
            .Select(kv => new InferredTrope(kv.Key, kv.Value.Name, kv.Value.SeriesCount))
            .ToList();

        logger.LogDebug(
            "Descriptive search for {Length}-char query ({Clauses} clauses, {Negs} negations, profiles={Profiles}, reranker={Reranker}) returned {Count} of {Pool} candidates in {Elapsed:F0}ms",
            query.Length, parsed.Clauses.Count, parsed.NegatedTerms.Count, profileIndex is not null, usedReranker,
            items.Count, poolLen, (DateTime.UtcNow - started).TotalMilliseconds);

        return new DescriptiveSearchOutcome(
            items, tropes, parsed.NegatedTerms, profileIndex is not null, usedReranker);
    }

    private static float[] ComputeDense(
        float[] queryVector, VectorIndex index, FilterPlan plan, SearchProfileIndex? profileIndex, CancellationToken ct)
    {
        var count = index.Count;
        var dim = index.Dimensions;
        if (queryVector.Length != dim)
        {
            var empty = new float[count];
            Array.Fill(empty, float.NegativeInfinity);
            return empty;
        }

        var packedQuery = EmbeddingMath.QuantizeQuery(queryVector, out var queryScale);
        var wideQuery = new short[packedQuery.Length];
        EmbeddingMath.WidenSbytesToShorts(packedQuery, wideQuery);

        if (profileIndex is not null && profileIndex.Dimensions == dim)
        {
            return profileIndex.ComputeAlignedDenseScores(index, plan, wideQuery, queryScale, ct: ct);
        }

        var scores = new float[count];
        var parallelOpts = new ParallelOptions { CancellationToken = ct };
        var blockCount = (count + 63) >> 6;
        Parallel.For(0, blockCount, parallelOpts, b =>
        {
            var start = b << 6;
            var len = Math.Min(64, count - start);
            Span<sbyte> unpacked = dim <= 1024 ? stackalloc sbyte[dim] : new sbyte[dim];
            var wideSpan = wideQuery.AsSpan();
            for (var i = 0; i < len; i++)
            {
                var row = start + i;
                if (!index.Matches(row, plan))
                {
                    scores[row] = float.NegativeInfinity;
                    continue;
                }

                index.UnpackRow(row, unpacked);
                scores[row] = EmbeddingMath.QuantizedDotShortSbyte(
                    wideSpan, queryScale, unpacked, index.ScaleAt(row));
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

    private static double[] ScoreAllRowsAgainstTags(
        VectorIndex index,
        FilterPlan plan,
        (int Id, double Wanted, double Idf)[] entries,
        double normSq,
        CancellationToken ct)
    {
        var count = index.Count;
        var scores = new double[count];
        var parallelOpts = new ParallelOptions { CancellationToken = ct };
        var blockCount = (count + 63) >> 6;
        Parallel.For(0, blockCount, parallelOpts, b =>
        {
            var start = b << 6;
            var len = Math.Min(64, count - start);
            for (var i = 0; i < len; i++)
            {
                var row = start + i;
                if (!index.Matches(row, plan))
                {
                    continue;
                }

                var tags = index.TagsAt(row);
                var dot = 0.0;
                for (var t = 0; t < tags.Count; t++)
                {
                    var (id, cls) = tags[t];
                    for (var j = 0; j < entries.Length; j++)
                    {
                        if (entries[j].Id == id)
                        {
                            dot += entries[j].Wanted * TagMath.ClassWeight(cls) * entries[j].Idf;
                            break;
                        }
                    }
                }

                if (dot > 0)
                {
                    scores[row] = dot / normSq;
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
        Func<int, float>? synopsisOf = null)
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
            // Weights fitted on 233 known-answer queries (research/descriptive-search/2026-12-22-round3).
            // The fit wanted more fame than this; it is held down so lesser-known series still surface.
            var score = smartPriors is null
                ? (0.58f * normLogit) + (0.24f * normStage1) + (0.18f * popPriors[poolIdx])
                : (0.30f * normLogit) + (0.30f * normStage1) + (0.20f * popPriors[poolIdx])
                    + (0.10f * smartPriors[poolIdx]) + (0.10f * (synopsisOf?.Invoke(poolIdx) ?? 0f));
            score -= negPenalties[poolIdx];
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

    private async Task<IReadOnlyList<long>> SearchSmartAsync(string text, RecommendationFilters? filters, CancellationToken ct)
    {
        try
        {
            var outcome = await semanticSearcher.SearchAsync(text, filters, SmartBlendDepth, ct);
            var ids = new List<long>(outcome.Items.Count);
            foreach (var item in outcome.Items)
            {
                if (long.TryParse(item.ProviderId, out var id))
                {
                    ids.Add(id);
                }
            }

            return ids;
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
