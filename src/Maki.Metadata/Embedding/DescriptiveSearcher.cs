using System.Buffers.Binary;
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
/// (including the weakest clause), and penalizes explicit contradictions.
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
    CrossEncoderReranker? reranker = null)
{
    private const int MinIndexed = 1000;
    private const int PopularityFloorRank = 200_000;
    private const int MaxClauses = 6;
    private const int MaxReturnedTropes = 6;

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

    [GeneratedRegex(@"(?:,\s*|\s+)(?:with\s+)?(?:no|not|without|zero|rather\s+than|instead\s+of)\s+([^,;.!?]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NegationRegex();

    [GeneratedRegex(@"\s+(?:or|and)\s+(?:no\s+|not\s+)?", RegexOptions.IgnoreCase)]
    private static partial Regex CompoundNegSplitRegex();

    [GeneratedRegex(@"^(?:any|heavy|much|real)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex NegLeadingModifierRegex();

    [GeneratedRegex(@"^(?:a\s+series\s+about|a\s+manga\s+about|something\s+about|this\s+|some\s+)", RegexOptions.IgnoreCase)]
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

        var posText = NegationRegex().Replace(raw, match =>
        {
            var span = match.Groups[1].Value.Trim();
            foreach (var part in CompoundNegSplitRegex().Split(span))
            {
                var cleaned = NegLeadingModifierRegex().Replace(part.Trim(), string.Empty).Trim(' ', ',', ';', '.');
                if (cleaned.Length >= 3 && seenNeg.Add(cleaned))
                {
                    negTerms.Add(cleaned);
                }
            }

            return " ";
        });

        posText = FillerPrefixRegex().Replace(posText.Trim(), string.Empty);
        posText = ConversationalFillerRegex().Replace(posText, " ");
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
                if (keywords.Count >= 14)
                {
                    break;
                }
            }
        }

        return new ParsedDescriptiveQuery(posText, clauses, negTerms, keywords);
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
        var allowAdult = AllowsAdult(filters);
        var profileIndex = await profileTask;
        var ftsTask = searchProfiles.SearchFtsAsync(parsed.Keywords, 120, ct);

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
                ? SelectPeakedClauseTags(cqv, tagVectors, vocab, allowAdult, maxTags: 4)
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
                    AddTopKPositive(tScores, 200, poolSet);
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

                    var c = cdNorm[i];
                    combined[i] = MathF.Max(c, ctN) + (0.25f * MathF.Min(c, ctN));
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
        var negPenalties = new float[poolLen];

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
            var pop = (float)PopularityPrior(index.PopularityAt(row));
            popPriors[i] = pop;

            var score = (0.34f * fdNorm[i])
                + (0.30f * wMean)
                + (0.14f * minClause)
                + (0.12f * wCov)
                + (0.10f * tropeBonus)
                + (0.12f * bmNorm)
                + (0.28f * pop);

            if (badTags.Count > 0 || badGenres.Count > 0)
            {
                var pen = ComputeNegationPenalty(index, row, badTags, badGenres, seriesCounts, corpus);
                negPenalties[i] = pen;
                score -= pen;
            }

            totals[i] = score;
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
                profileTexts.TryGetValue(id, out var profileText);
                var isThin = profileIndex is not null
                    && profileIndex.TryGetSlot(id, out var slot)
                    && profileIndex.IsThinAt(slot);
                var topTags = ExtractTopTagNames(index, row, vocab, seriesCounts, corpus, maxTags: 8);
                docs[i] = BuildCandidateCardText(
                    fields?.Title,
                    fields?.Genres,
                    topTags,
                    profileText,
                    fields?.Description,
                    isThin);
            }

            var logits = await reranker.ScoreAsync(query, docs, ct);
            if (logits is not null && logits.Length == rerankCount)
            {
                var reranked = RerankTopSlice(
                    topSlice,
                    logits,
                    totals,
                    popPriors,
                    negPenalties,
                    poolIdx => index.RatingAt(pool[poolIdx]));
                Array.Copy(reranked, 0, orderedPoolIndices, 0, rerankCount);
                usedReranker = true;
            }
        }

        var winnerIds = orderedPoolIndices
            .Take(limit)
            .Select(i => index.IdAt(pool[i]))
            .ToList();

        var items = await semanticSearcher.HydrateAsync(winnerIds, ct);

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
        int maxTags)
    {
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

                var blob = index.TagsAt(row);
                if (blob.Length == 0 || blob.Length % TagMath.EntrySize != 0)
                {
                    continue;
                }

                var dot = 0.0;
                for (var off = 0; off < blob.Length; off += TagMath.EntrySize)
                {
                    var id = BinaryPrimitives.ReadInt32LittleEndian(blob[off..]);
                    for (var j = 0; j < entries.Length; j++)
                    {
                        if (entries[j].Id == id)
                        {
                            dot += entries[j].Wanted * TagMath.ClassWeight(blob[off + 4]) * entries[j].Idf;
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
            var tl = negTerms[i].Trim().ToLowerInvariant();
            foreach (var g in KnownGenres)
            {
                var gl = g.ToLowerInvariant();
                if (tl.Contains(gl, StringComparison.Ordinal))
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
                if (!vocab.TryGetValue(tid, out var info) || info.IsSpoiler || info.SeriesCount < 20)
                {
                    continue;
                }

                var nl = info.Name.ToLowerInvariant();
                var exactish = nl.Length >= 4 && (tl.Contains(nl, StringComparison.Ordinal) || nl.Contains(tl, StringComparison.Ordinal));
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
            var blob = index.TagsAt(row);
            if (blob.Length > 0 && blob.Length % TagMath.EntrySize == 0)
            {
                var negScore = 0.0;
                for (var off = 0; off < blob.Length; off += TagMath.EntrySize)
                {
                    var tid = BinaryPrimitives.ReadInt32LittleEndian(blob[off..]);
                    if (badTags.TryGetValue(tid, out var w))
                    {
                        var idf = seriesCounts.TryGetSeriesCount(tid, out var sc) && sc > 0
                            ? Math.Log((double)corpus / sc)
                            : 1.0;
                        negScore += w * TagMath.ClassWeight(blob[off + 4]) * idf;
                    }
                }

                if (negScore > 0)
                {
                    pen += MathF.Min(0.65f, 0.25f + (0.15f * (float)negScore));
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

    internal static int[] RerankTopSlice(
        int[] topIndices,
        float[] logits,
        float[] stage1Totals,
        float[] popPriors,
        float[] negPenalties,
        Func<int, double> ratingOf)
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
            var score = (0.58f * normLogit)
                + (0.24f * normStage1)
                + (0.18f * popPriors[poolIdx])
                - negPenalties[poolIdx];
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
        string? profileText,
        string? description,
        bool isThinProfile)
    {
        var parts = new List<string>(5);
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

        if (!string.IsNullOrWhiteSpace(profileText) && !isThinProfile)
        {
            parts.Add(profileText.Trim());
            if (cleanDesc.Length > 0)
            {
                parts.Add("Synopsis: " + TruncateAtBoundary(cleanDesc, 300));
            }
        }
        else
        {
            if (cleanDesc.Length > 0)
            {
                parts.Add("Synopsis: " + TruncateAtBoundary(cleanDesc, 700));
            }

            if (!string.IsNullOrWhiteSpace(profileText))
            {
                parts.Add(profileText.Trim());
            }
        }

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
        var blob = index.TagsAt(row);
        if (blob.Length == 0 || blob.Length % TagMath.EntrySize != 0)
        {
            return [];
        }

        var ranked = new List<(string Name, double Weight)>(blob.Length / TagMath.EntrySize);
        for (var off = 0; off < blob.Length; off += TagMath.EntrySize)
        {
            var clsWeight = TagMath.ClassWeight(blob[off + 4]);
            if (clsWeight < 0.4)
            {
                continue;
            }

            var tid = BinaryPrimitives.ReadInt32LittleEndian(blob[off..]);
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
}
