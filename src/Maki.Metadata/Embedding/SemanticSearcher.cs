using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.SearchProfiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Embedding;

/// <summary>What a catalogue search found, what it corrected, and whose name it recognised.</summary>
/// <param name="CorrectedQuery">Non-null when a respelling was needed to find anything.</param>
/// <param name="Credits">Creators the query resolved to, whether stated with a prefix or recognised.</param>
public sealed record SemanticSearchOutcome(
    IReadOnlyList<MangaBakaRecommendation> Items,
    string? CorrectedQuery,
    IReadOnlyList<ResolvedCredit> Credits)
{
    public static readonly SemanticSearchOutcome Empty = new([], null, []);

    /// <summary>Empty because the index or the query model could not be used, not because nothing matched.</summary>
    public bool Unavailable { get; init; }

    /// <summary>The query is a series title (whole, partly typed or misspelled) or states a creator with a prefix.</summary>
    public bool Named { get; init; }

    /// <summary>The ranked ids of a search that was not a name, which is why <see cref="Items"/> is empty.</summary>
    internal IReadOnlyList<long> RankedIds { get; init; } = [];

    public static readonly SemanticSearchOutcome NotAvailable = new([], null, []) { Unavailable = true };
}

/// <summary>
/// Natural-language catalogue search: "a quiet manga about cooking in a fantasy village" is
/// embedded with the same model that indexed every series' description, then cosined against the
/// whole in-memory index (<see cref="VectorIndex"/>).
///
/// Four channels are fused by reciprocal rank fusion — ranks add, so scores never have to be
/// calibrated against each other:
///   1. dense, the query embedding against every series vector;
///   2. lexical, the FTS5 title index, because dense search is bad at titles that are ordinary
///      words ("berserk" is a word, not a plot);
///   3. tags, the query matched against the tag vocabulary and every series scored on its own
///      tags — the only channel that can see a theme the description never states;
///   4. credits, when the query looks like it names a person, because nothing else here knows who
///      wrote what and "junji ito" is not a description of anything.
/// The tag and credit channels carry a fraction of the weight of the other two, and a small
/// popularity prior breaks ties among comparable matches — see <see cref="SearchTuning"/> for every
/// weight and the measurement behind it.
///
/// <para>
/// <c>author:</c>, <c>artist:</c> and <c>studio:</c> terms are handled separately from the credit
/// channel and earlier: they resolve to a row mask on the <see cref="FilterPlan"/>, so they narrow
/// what every channel is allowed to return rather than adding votes. A stated name is a filter; a
/// guessed one is only evidence.
/// </para>
/// </summary>
public class SemanticSearcher(
    EmbeddingOptions options,
    MangaBakaDumpOptions dumpOptions,
    EmbeddingStore store,
    VectorIndexCache cache,
    TextEmbedder embedder,
    MangaBakaLocalStore localStore,
    SearchTuning tuning,
    CatalogueIndexCache catalogueIndexes,
    ILogger<SemanticSearcher> logger,
    SearchProfileCache? searchProfiles = null)
{
    /// <summary>
    /// bge is an asymmetric retrieval model: passages are embedded bare (as the indexer does) and
    /// queries carry this instruction. Without it, short queries land in the wrong region of the
    /// space and recall drops noticeably.
    /// <para>
    /// Read from the model rather than fixed here, because it is a property of the weights, not
    /// of the search: e5 wants "query: " and gte wants nothing at all, and the bge default
    /// keeps this identical for every model shipped so far.
    /// </para>
    /// </summary>
    private string QueryInstruction => options.Model.QueryPrefix;

    /// <summary>Enough vectors for the index to be worth searching at all.</summary>
    private const int MinIndexed = 1000;

    private readonly object _tagCacheGate = new();

    // Keyed by the index they were read for, so they are collected with it after an idle unload.
    // A plain field held about 20 MB of float vectors for the life of the process.
    private readonly ConditionalWeakTable<VectorIndex, TagCache> _tagCaches = new();

    private readonly QueryEmbeddingCache _queryEmbeddings = CreateQueryCache(embedder);

    private static QueryEmbeddingCache CreateQueryCache(TextEmbedder? embedder)
    {
        var queryCache = new QueryEmbeddingCache();
        if (embedder is not null)
        {
            embedder.Unloaded += queryCache.Clear;
        }

        return queryCache;
    }

    private sealed record TagCache(CompactTagVectors Vectors, TagSeriesCounts SeriesCounts, int Stamp)
    {
        public Dictionary<string, int>? Names { get; set; }

        /// <summary>Every tag without its path, which search does not read: about 1 MB against 7 ms a query.</summary>
        public Dictionary<int, TagInfo>? Vocab { get; set; }
    }

    private int _embedderWarming;
    private int _dataWarming;

    /// <summary>
    /// True once embeddings are on, the index holds enough vectors to search, and the in-memory
    /// index and query model are loaded. Either one cold after an idle unload would hold this
    /// request for 10 to 20 s, so instead it starts loading in the background and answers false,
    /// and the caller serves this query from the title index.
    /// </summary>
    public virtual bool IsReady()
    {
        if (!IsAvailable())
        {
            return false;
        }

        var warm = true;
        if (!cache.IsCurrent)
        {
            cache.WarmInBackground();
            warm = false;
        }

        if (!embedder.IsReady)
        {
            WarmEmbedder();
            warm = false;
        }

        return warm;
    }

    /// <summary>
    /// <see cref="IsReady"/>, waiting up to <paramref name="budget"/> when the index and the query
    /// model are unloaded rather than missing. Both come back in a fraction of a second from the
    /// snapshot and the model file (about 0.1 s each), so a query that arrives after an idle unload
    /// is answered by meaning instead of by titles and a poll two seconds later. An index that has
    /// to be built from scratch (no snapshot, or one whose key no longer matches) is not waited
    /// on: the wait ends as soon as the cache starts reading every vector.
    /// </summary>
    public virtual async Task<bool> IsReadyWithinAsync(TimeSpan budget, CancellationToken ct = default)
    {
        if (!IsAvailable())
        {
            return false;
        }

        if (IsReady())
        {
            return true;
        }

        if (budget <= TimeSpan.Zero || !embedder.CanLoad || !(cache.IsCurrent || cache.HasSnapshot)
            || cache.IsBuildingFromScratch)
        {
            return false;
        }

        // IsReady has started both loads; this only watches them, and starts what the search reads next.
        WarmSearchData();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < budget)
        {
            await Task.Delay(20, ct);
            if (cache.IsCurrent && embedder.IsReady)
            {
                return true;
            }

            if (cache.IsBuildingFromScratch)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Loads the written profiles, the title catalogue and the tag vectors beside the query model, which
    /// the first search after an idle unload otherwise reads one after another once the model is up.
    /// </summary>
    private void WarmSearchData()
    {
        if (Interlocked.CompareExchange(ref _dataWarming, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(
                    Task.Run(() => searchProfiles?.GetAsync() ?? Task.FromResult<SearchProfileIndex?>(null)),
                    Task.Run(() => File.Exists(catalogueIndexes.SnapshotPath) ? catalogueIndexes.GetAsync() : Task.FromResult<CatalogueIndexes?>(null)),
                    Task.Run(async () =>
                    {
                        if (await cache.GetAsync() is { } index)
                        {
                            GetVocab(index);
                        }
                    }));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Background load of the search data failed");
            }
            finally
            {
                Volatile.Write(ref _dataWarming, 0);
            }
        });
    }

    /// <summary>
    /// True when embeddings are on and the index holds enough vectors, loaded or not. A caller that
    /// cannot accept the title fallback searches anyway and waits out the warm-up.
    /// </summary>
    public virtual bool IsAvailable() => options.Enabled && store.Count() >= MinIndexed;

    /// <summary>
    /// False while the query model is known not to load (embeddings off, or a failed load still in
    /// its backoff). Waiting on the semantic path then only buys an empty answer.
    /// </summary>
    public virtual bool CanEmbed() => embedder.CanLoad;

    private void WarmEmbedder()
    {
        if (Interlocked.CompareExchange(ref _embedderWarming, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await embedder.EnsureReadyAsync();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Background load of the text embedder failed");
            }
            finally
            {
                Volatile.Write(ref _embedderWarming, 0);
            }
        });
    }

    /// <summary>
    /// Ranked matches for a free-text query. When the index isn't built or the query model won't
    /// load the outcome is <see cref="SemanticSearchOutcome.Unavailable"/>, and the caller answers
    /// from the title index instead. An empty outcome without that flag is a real "no matches".
    /// </summary>
    public virtual Task<SemanticSearchOutcome> SearchAsync(
        string query, RecommendationFilters? filters = null, int limit = 60, CancellationToken ct = default) =>
        SearchAsync(query, filters, limit, isName: null, rankOthers: true, ct);

    /// <summary>
    /// The same search for a caller that only shows names. When <paramref name="isName"/> turns down what the
    /// titles and credits recognised, the answer carries <see cref="SemanticSearchOutcome.RankedIds"/> without
    /// their cards, or nothing at all when <paramref name="rankOthers"/> is false.
    /// </summary>
    /// <param name="knownExact">The series titled exactly like <paramref name="query"/>, when the caller has looked them up.</param>
    internal async Task<SemanticSearchOutcome> SearchAsync(
        string query, RecommendationFilters? filters, int limit,
        Func<SemanticSearchOutcome, bool>? isName, bool rankOthers, CancellationToken ct,
        IReadOnlySet<long>? knownExact = null)
    {
        query = query?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return SemanticSearchOutcome.Empty;
        }

        limit = Math.Clamp(limit, 1, 200);

        var parsed = CatalogueQuery.Parse(query);
        if (parsed.FreeText != query)
        {
            knownExact = null;
        }

        // Start independent cold loads concurrently when the vector index is already loaded or has
        // an on-disk snapshot ready to reload. When no index exists or a from-scratch build is in
        // flight, avoid eagerly loading the ONNX embedder and running FTS before confirming availability.
        var indexReadyOrSnapshotted = cache.IsLoaded || (cache.HasSnapshot && !cache.IsBuildingFromScratch);
        var indexTask = cache.GetAsync(ct);
        Task<bool>? embedderTask = indexReadyOrSnapshotted && !parsed.HasCredits && parsed.FreeText.Length > 0
            ? embedder.EnsureReadyAsync(ct)
            : null;
        Task<CatalogueIndexes?>? catalogueTask = parsed.HasCredits
            ? catalogueIndexes.GetAsync(ct)
            : null;
        Task<(IReadOnlyList<(long Id, int Rank)> Ranks, string? Corrected,
            IReadOnlySet<long> ExactTitles, IReadOnlyDictionary<long, int> NearTitles, bool PartOfTitle)>? lexicalTask =
            indexReadyOrSnapshotted && !parsed.HasCredits && parsed.FreeText.Length > 0
                // On its own thread: SQLite answers synchronously, so calling it here would finish the
                // title lookup before the query model starts.
                ? Task.Run(() => GetLexicalRanksAsync(parsed.FreeText, filters, null, knownExact, ct), ct)
                : null;

        var index = await indexTask;
        if (index is null || index.Count < MinIndexed)
        {
            ObserveFault(embedderTask);
            ObserveFault(catalogueTask);
            ObserveFault(lexicalTask);
            return SemanticSearchOutcome.NotAvailable;
        }

        // Stated credits cannot resolve without the indexes. Otherwise they only feed the credit
        // channel, which is not worth a cold build of several seconds on this request.
        var catalogue = catalogueTask is not null ? await catalogueTask : catalogueIndexes.GetIfReady();
        var credits = catalogue is null
            ? CreditResolution.None
            : CreditResolver.Resolve(parsed, catalogue.Credits, tuning.Catalogue);

        var plan = index.Plan(filters);
        if (credits.SeriesIds is { } restricted)
        {
            plan = plan.RestrictTo(index.BuildRowMask(restricted));
        }

        // An impossible catalogue filter still gets as far as exact-title detection below: exact
        // titles deliberately bypass those preference filters. Credit resolution is part of the
        // query itself, so an impossible credit remains a real empty answer.
        if (credits.Impossible)
        {
            ObserveFault(embedderTask);
            ObserveFault(lexicalTask);
            return SemanticSearchOutcome.Empty with { Credits = credits.Credits, Named = true };
        }

        // Words an unquoted credit value turned out not to need are still part of the query.
        var text = credits.ExtraFreeText.Length == 0
            ? parsed.FreeText
            : string.Join(' ', new[] { parsed.FreeText, credits.ExtraFreeText }.Where(t => t.Length > 0));

        // A bare author:"..." has no description to match on, so ranking it by meaning would be
        // ranking it by noise. Popularity order over the masked rows, and no model call at all.
        //
        // Only when a credit actually resolved, though: `author:` with nothing after it parses to
        // no credit term *and* no free text, and without this test that fell through to a
        // popularity ranking over the whole unmasked index — so pausing mid-type after the colon
        // answered with the most popular series in the catalogue as if they were results.
        if (text.Length == 0)
        {
            ObserveFault(embedderTask);
            ObserveFault(lexicalTask);
            if (!credits.Restricts)
            {
                return SemanticSearchOutcome.Empty with { Credits = credits.Credits };
            }

            var works = RankByPopularity(index, plan, limit);
            works = await WithUnindexedWorksAsync(index, works, credits.SeriesIds, filters, limit, ct);
            return new SemanticSearchOutcome(await HydrateAsync(works, ct), null, credits.Credits) { Named = true };
        }

        var embedReady = embedderTask is not null
            ? await embedderTask
            : await embedder.EnsureReadyAsync(ct);
        if (!embedReady)
        {
            ObserveFault(lexicalTask);
            logger.LogWarning("Semantic search skipped, the embedding model isn't available");
            return SemanticSearchOutcome.NotAvailable with { Credits = credits.Credits };
        }

        // How deep each channel ranks before the fusion. This is what a series has to reach to be
        // *considered* at all, so it is not merely a performance dial — see SearchTuning.PoolMin.
        var pool = Math.Clamp(limit * tuning.PoolMultiplier, tuning.PoolMin, tuning.PoolMax);

        var started = DateTime.UtcNow;
        lexicalTask ??= Task.Run(() => GetLexicalRanksAsync(text, filters, credits.SeriesIds, text == query ? knownExact : null, ct), ct);
        var tokens = CatalogueText.Tokenize(text);

        // Only when no explicit credit term was given, since one of those has already narrowed everything.
        var named = parsed.HasCredits || catalogue is null
            ? null
            : CreditChannel.Select(
                tokens,
                catalogue.Credits,
                tuning.CreditChannelMaxWorks,
                tuning.CreditChannelMinRunChars,
                tuning.CreditChannelMinRunTokens);
        var chips = named is { } found
            ? [new ResolvedCredit(
                catalogue!.Credits.NameAt(found.NameId), catalogue.Credits.RoleLabelsAt(found.NameId), found.WorkCount)]
            : credits.Credits;

        async Task<bool> IsWantedAsync()
        {
            var titles = await lexicalTask;
            return isName is null || isName(new SemanticSearchOutcome([], titles.Corrected, chips)
            {
                Named = parsed.HasCredits || titles.PartOfTitle || titles.ExactTitles.Count > 0 || titles.NearTitles.Count > 0,
            });
        }

        // Known before the model runs, so a description somebody else ranks costs only the title lookups.
        if (!rankOthers && !await IsWantedAsync())
        {
            return new SemanticSearchOutcome([], null, chips);
        }

        var profileIndex = searchProfiles is null ? null : await searchProfiles.GetAsync(ct);
        if (!_queryEmbeddings.TryGet(text, options.Model, out var queryVector))
        {
            queryVector = await Task.Run(() => embedder.Embed(QueryInstruction + text), ct);
            _queryEmbeddings.Set(text, options.Model, queryVector);
        }

        var namedTag = parsed.HasCredits ? null : FindTag(index, text);
        var (dense, tagRanks) = SearchDenseAndTags(queryVector, index, plan, pool, profileIndex, namedTag, ct);
        var (lexical, corrected, exactTitles, nearTitles, partOfTitle) = await lexicalTask;

        // Reciprocal rank fusion over the two rankings. A title hit that the dense pass missed
        // entirely still gets in (as long as it's indexed and passes the filters), which is what
        // makes an exact-title query work.
        var fused = new Dictionary<int, double>(dense.Count + lexical.Count);
        for (var rank = 0; rank < dense.Count; rank++)
        {
            fused[dense[rank].Row] = 1.0 / (tuning.RrfK + rank + 1);
        }

        foreach (var (id, rank) in lexical)
        {
            if (!index.TryGetRow(id, out var row) || !index.Matches(row, plan))
            {
                continue;
            }

            fused[row] = fused.GetValueOrDefault(row) + (1.0 / (tuning.RrfK + rank + 1));
        }

        // Third channel: the query is matched against the tag vocabulary, and every series in the
        // catalogue is scored on how well its own tags line up. Scored in the same pass as dense above.
        var tagWeight = namedTag is null ? tuning.TagChannelWeight : tuning.NamedTagWeight;
        foreach (var (row, rank) in tagRanks)
        {
            fused[row] = fused.GetValueOrDefault(row) + (tagWeight / (tuning.TagRrfK + rank + 1));
        }

        // Fourth channel: the query may simply be somebody's name.
        var unindexedCreditWorks = new List<long>();
        if (catalogue is not null)
        {
            if (named is { } creator)
            {
                // Nothing but a creator's name asks for their works, so those lead in the same popularity order author: gives.
                // One word is too often an ordinary one: "jojo" is also a creator.
                var words = tokens;
                var nameWords = CatalogueText.Tokenize(catalogue.Credits.NameAt(creator.NameId));
                var nameOnly = exactTitles.Count == 0 && nameWords.Length > 1 && words.Length == nameWords.Length;

                // "monster naoki urasawa": what is left beside the name may be one of their titles.
                var rest = words.Where(w => w != "by" && !nameWords.Contains(w)).ToArray();
                var titled = rest.Length is > 0 and <= 8
                    ? await localStore.GetExactTitleIdsAsync(string.Join(' ', rest), ct)
                    : new HashSet<long>();
                var rank = 0;
                foreach (var id in catalogue.Credits.WorksOf(creator.NameId, CreditRole.Creator))
                {
                    if (!index.TryGetRow(id, out var row))
                    {
                        unindexedCreditWorks.Add(id);
                        continue;
                    }

                    if (!index.Matches(row, plan))
                    {
                        continue;
                    }

                    fused[row] = nameOnly
                        ? 1.0 + (1.0 / (rank + 1))
                        : fused.GetValueOrDefault(row) + (titled.Contains(id) ? 1.0 : 0) + (tuning.CreditChannelWeight / (tuning.CreditChannelRrfK + rank + 1));
                    rank++;
                }
            }
        }

        // Popularity prior, added after the channels rather than folded into one of them: it is
        // not evidence that the query means this series, it is what settles an order among rows
        // the channels already found comparable.
        if (tuning.PopularityWeight != 0)
        {
            foreach (var row in fused.Keys.ToList())
            {
                fused[row] += tuning.PopularityWeight * PopularityPrior(index.PopularityAt(row));
            }
        }

        var winners = RankCandidates(index, plan, fused, exactTitles, limit, nearTitles);
        var unindexed = await UnindexedCandidatesAsync(
            index, filters, credits.SeriesIds, exactTitles, nearTitles, lexical, unindexedCreditWorks, ct);
        if (unindexed.Count > 0)
        {
            winners = MergeUnindexed(index, winners, fused, exactTitles, nearTitles, unindexed, limit);
        }

        if (isName is not null && !await IsWantedAsync())
        {
            return new SemanticSearchOutcome([], corrected, chips) { RankedIds = winners };
        }

        var results = await HydrateAsync(winners, ct);
        logger.LogDebug(
            "Semantic search for {Length}-char query returned {Count} of {Pool} candidates in {Elapsed:F0}ms",
            text.Length, results.Count, fused.Count, (DateTime.UtcNow - started).TotalMilliseconds);
        return new SemanticSearchOutcome(results, corrected, chips)
        {
            Named = parsed.HasCredits || partOfTitle || exactTitles.Count > 0 || nearTitles.Count > 0,
        };
    }

    /// <summary>How many series the index does not hold may join one answer.</summary>
    private const int MaxUnindexed = 10;

    /// <summary>A search hit scored for <see cref="MergeUnindexed"/>.</summary>
    /// <param name="TitleDistance">0 for an exact title, the edit distance of a near one, else null.</param>
    internal sealed record UnindexedCandidate(long Id, int? TitleDistance, double Score);

    /// <summary>
    /// Series the query names that the index does not hold (see <see cref="UnindexedHits"/>): an
    /// exact or near title, a title the lexical channel found, or a work of the creator the query
    /// names. Exact titles are offered whatever the preference filters say, as for indexed series;
    /// the rest only when none is set. Each is scored on the lexical and credit channels plus the
    /// popularity prior, the same terms an indexed row gets from those channels.
    /// </summary>
    private async Task<IReadOnlyList<UnindexedCandidate>> UnindexedCandidatesAsync(
        VectorIndex index, RecommendationFilters? filters, IReadOnlyCollection<long>? creditScope,
        IReadOnlySet<long> exactTitles, IReadOnlyDictionary<long, int> nearTitles,
        IReadOnlyList<(long Id, int Rank)> lexical, IReadOnlyList<long> creditWorks, CancellationToken ct)
    {
        bool Unindexed(long id) => !index.TryGetRow(id, out _);

        var distances = new Dictionary<long, int>();
        var scores = new Dictionary<long, double>();
        var order = new List<long>();
        void Offer(long id)
        {
            if (scores.TryAdd(id, 0))
            {
                order.Add(id);
            }
        }

        foreach (var id in exactTitles.Where(Unindexed))
        {
            distances[id] = 0;
            Offer(id);
        }

        if (!UnindexedHits.NarrowsByPreference(filters))
        {
            foreach (var (id, distance) in nearTitles.Where(kv => Unindexed(kv.Key)).OrderBy(kv => kv.Value))
            {
                distances.TryAdd(id, distance);
                Offer(id);
            }

            foreach (var (id, rank) in lexical.Where(hit => Unindexed(hit.Id)))
            {
                Offer(id);
                scores[id] += 1.0 / (tuning.RrfK + rank + 1);
            }

            for (var rank = 0; rank < creditWorks.Count; rank++)
            {
                Offer(creditWorks[rank]);
                scores[creditWorks[rank]] += tuning.CreditChannelWeight / (tuning.CreditChannelRrfK + rank + 1);
            }
        }

        if (creditScope is not null)
        {
            var scope = creditScope.ToHashSet();
            order.RemoveAll(id => !scope.Contains(id));
        }

        if (order.Count == 0)
        {
            return [];
        }

        IReadOnlyList<UnindexedHits.Hit> visible;
        try
        {
            visible = await UnindexedHits.VisibleAsync(dumpOptions.DatabasePath, index, order, filters, ct);
        }
        catch (SqliteException ex)
        {
            logger.LogDebug(ex, "Could not look up search hits the vector index does not hold");
            return [];
        }

        return visible
            .Take(MaxUnindexed)
            .Select(hit => new UnindexedCandidate(
                hit.Id,
                distances.TryGetValue(hit.Id, out var distance) ? distance : null,
                scores[hit.Id] + (tuning.PopularityWeight * PopularityPrior(hit.Popularity))))
            .ToList();
    }

    /// <summary>
    /// Folds series the index does not hold into the ranked winners: by title distance first, as
    /// <see cref="RankCandidates"/> orders, then by score. An indexed series stays ahead of an
    /// unindexed one it ties with.
    /// </summary>
    internal static IReadOnlyList<long> MergeUnindexed(
        VectorIndex index, IReadOnlyList<long> winners, IReadOnlyDictionary<int, double> fused,
        IReadOnlySet<long> exactTitles, IReadOnlyDictionary<long, int> nearTitles,
        IReadOnlyList<UnindexedCandidate> unindexed, int limit)
    {
        var indexed = winners.Select(id => new UnindexedCandidate(
            id,
            exactTitles.Contains(id) ? 0 : nearTitles.TryGetValue(id, out var distance) ? distance : null,
            index.TryGetRow(id, out var row) ? fused.GetValueOrDefault(row) : 0));

        var seen = winners.ToHashSet();
        return indexed
            .Concat(unindexed.Where(u => seen.Add(u.Id)))
            .OrderBy(c => c.TitleDistance ?? int.MaxValue)
            .ThenByDescending(c => c.Score)
            .Take(limit)
            .Select(c => c.Id)
            .ToList();
    }

    /// <summary>
    /// A creator-only query ranks the indexed works by popularity; the creator's works the index
    /// does not hold join them in the same order, unless a preference filter is set.
    /// </summary>
    private async Task<IReadOnlyList<long>> WithUnindexedWorksAsync(
        VectorIndex index, IReadOnlyList<long> indexedWorks, IReadOnlyCollection<long>? creatorWorks,
        RecommendationFilters? filters, int limit, CancellationToken ct)
    {
        if (creatorWorks is not { Count: > 0 } || UnindexedHits.NarrowsByPreference(filters))
        {
            return indexedWorks;
        }

        var unindexed = creatorWorks.Where(id => !index.TryGetRow(id, out _)).ToList();
        if (unindexed.Count == 0)
        {
            return indexedWorks;
        }

        IReadOnlyList<UnindexedHits.Hit> visible;
        try
        {
            visible = await UnindexedHits.VisibleAsync(dumpOptions.DatabasePath, index, unindexed, filters, ct);
        }
        catch (SqliteException ex)
        {
            logger.LogDebug(ex, "Could not look up a creator's works the vector index does not hold");
            return indexedWorks;
        }

        return MergeByPopularity(index, indexedWorks, visible, limit);
    }

    /// <summary>
    /// Indexed works (already in popularity order) and unindexed ones in one popularity order,
    /// unknown ranks last. An indexed work stays ahead of an unindexed one it ties with.
    /// </summary>
    internal static IReadOnlyList<long> MergeByPopularity(
        VectorIndex index, IReadOnlyList<long> indexedWorks, IReadOnlyList<UnindexedHits.Hit> unindexed, int limit)
    {
        static int RankOf(int popularity) => popularity == VectorIndex.Unknown ? int.MaxValue : popularity;

        return indexedWorks
            .Select(id => (Id: id, Rank: RankOf(index.TryGetRow(id, out var row) ? index.PopularityAt(row) : VectorIndex.Unknown)))
            .Concat(unindexed.Select(hit => (hit.Id, Rank: RankOf(hit.Popularity))))
            .OrderBy(x => x.Rank)
            .Take(limit)
            .Select(x => x.Id)
            .ToList();
    }

    /// <summary>
    /// Exact titles lead and bypass catalogue preference filters. Content-rating, the viewer's
    /// never-show list and explicit credit scopes still apply; other candidates retain their fused score and rating order.
    /// </summary>
    internal static IReadOnlyList<long> RankCandidates(
        VectorIndex index, FilterPlan plan, Dictionary<int, double> fused,
        IReadOnlySet<long> exactTitles, int limit, IReadOnlyDictionary<long, int>? nearTitles = null)
    {
        var exactTitlePlan = plan with
        {
            YearMin = null,
            YearMax = null,
            MinRating = null,
            MinChapters = null,
            MaxChapters = null,
            Types = null,
            Statuses = null,
            Genres = null,
            Tags = null,
            Rules = null,
            Impossible = false,
        };
        var titleDistances = new Dictionary<int, int>();
        foreach (var (id, distance) in nearTitles ?? new Dictionary<long, int>())
        {
            if (index.TryGetRow(id, out var row) && index.Matches(row, plan))
            {
                titleDistances[row] = distance;
                fused.TryAdd(row, 0);
            }
        }

        foreach (var id in exactTitles)
        {
            if (index.TryGetRow(id, out var row) && index.Matches(row, exactTitlePlan))
            {
                titleDistances[row] = 0;
                // An exact title must not disappear because it missed a channel's candidate cap or
                // an optional catalogue filter. Safety and explicit credit scopes remain above.
                fused.TryAdd(row, 0);
            }
        }

        return fused
            .OrderBy(kv => titleDistances.GetValueOrDefault(kv.Key, int.MaxValue))
            .ThenByDescending(kv => kv.Value)
            .ThenByDescending(kv => index.RatingAt(kv.Key))
            .Take(limit)
            .Select(kv => index.IdAt(kv.Key))
            .ToList();
    }

    /// <summary>
    /// The rows a plan allows, most popular first. Used when the query is nothing but a credit
    /// term, where there is no text to rank against and popularity is the only honest order.
    /// </summary>
    private static IReadOnlyList<long> RankByPopularity(VectorIndex index, FilterPlan plan, int limit)
    {
        var rows = new List<int>(Math.Min(index.Count, 4096));
        for (var row = 0; row < index.Count; row++)
        {
            if (index.Matches(row, plan))
            {
                rows.Add(row);
            }
        }

        rows.Sort((a, b) =>
        {
            // An unknown rank sorts last rather than first, which a plain ascending compare on the
            // Unknown sentinel would get backwards.
            var rankA = index.PopularityAt(a) == VectorIndex.Unknown ? int.MaxValue : index.PopularityAt(a);
            var rankB = index.PopularityAt(b) == VectorIndex.Unknown ? int.MaxValue : index.PopularityAt(b);
            var byPopularity = rankA.CompareTo(rankB);
            return byPopularity != 0 ? byPopularity : index.RatingAt(b).CompareTo(index.RatingAt(a));
        });

        return rows.Take(limit).Select(index.IdAt).ToList();
    }

    /// <summary>
    /// A popularity rank turned into a [0,1] prior, 1 being the most popular. Log-scaled because
    /// the ranks are a long tail: the difference between rank 100 and rank 1,000 is the whole
    /// question, the difference between 60,000 and 70,000 is nothing. An unknown rank is treated
    /// as the bottom rather than the middle — the dump knows the rank of everything anyone reads.
    /// </summary>
    private double PopularityPrior(int rank)
    {
        var floor = Math.Max(2, tuning.PopularityFloorRank);
        var clamped = rank == VectorIndex.Unknown ? floor : Math.Clamp(rank, 1, floor);
        return 1.0 - (Math.Log(clamped) / Math.Log(floor));
    }

    /// <summary>
    /// Fused single-pass scan over the index computing both dense cosine ranking and tag-profile
    /// ranking in one parallel sweep, evaluating <see cref="VectorIndex.Matches"/> once per row.
    /// </summary>
    private (IReadOnlyList<(int Row, float Cosine)> Dense, IReadOnlyList<(int Row, int Rank)> Tags)
        SearchDenseAndTags(
            float[] queryVector, VectorIndex index, FilterPlan plan, int take, SearchProfileIndex? profileIndex,
            int? namedTag, CancellationToken ct)
    {
        if (index.Count == 0 || take <= 0 || plan.Impossible)
        {
            return ([], []);
        }

        var dim = index.Dimensions;
        var canDense = queryVector.Length == dim;
        var packedQuery = EmbeddingMath.QuantizeQuery(queryVector, out var queryScale);
        var wideQuery = new short[packedQuery.Length];
        EmbeddingMath.WidenSbytesToShorts(packedQuery, wideQuery);

        var (tagVectors, seriesCounts) = GetTagCache(index);
        List<(int Id, double Similarity)> matched = namedTag is { } tag
            ? [(tag, 1.0)]
            : tagVectors.Count > 0 ? SelectQueryTags(queryVector, tagVectors) : [];

        (int Id, double Wanted, double Idf)[] tagEntries = [];
        var tagNorm = 0.0;
        if (matched.Count > 0)
        {
            var corpus = Math.Max(1, store.Count());
            var entries = new List<(int Id, double Wanted, double Idf)>(matched.Count);
            var seenTagIds = new HashSet<int>(matched.Count);
            var tagNormSq = 0.0;
            foreach (var (id, similarity) in matched)
            {
                if (!seenTagIds.Add(id))
                {
                    continue;
                }

                var idfVal = seriesCounts.TryGetSeriesCount(id, out var seriesCount) && seriesCount > 0
                    ? Math.Log((double)corpus / seriesCount)
                    : 1.0;
                var weight = similarity * idfVal;
                tagNormSq += weight * weight;
                entries.Add((id, weight, idfVal));
            }

            if (tagNormSq > 0)
            {
                tagNorm = Math.Sqrt(tagNormSq);
                tagEntries = [.. entries];
            }
        }

        var hasTags = tagEntries.Length > 0;
        var heapCap = Math.Min(take, index.Count);
        var denseHeap = canDense ? new TopRowHeap<float>(heapCap) : null;
        var tagHeap = hasTags ? new TopRowHeap<double>(heapCap) : null;

        var alignedDense = canDense && profileIndex is not null && profileIndex.Dimensions == dim
            ? profileIndex.ComputeAlignedDenseScores(index, plan, [queryVector], ct: ct)[0]
            : null;
        if (alignedDense is not null)
        {
            for (var row = 0; row < alignedDense.Length; row++)
            {
                var score = alignedDense[row];
                if (!float.IsNegativeInfinity(score))
                {
                    denseHeap!.Offer(score, row);
                }
            }
        }

        var computeDenseInSweep = canDense && alignedDense is null;

        var tagMaskLen = 0;
        var maxTagId = 0;
        if (hasTags)
        {
            foreach (var entry in tagEntries)
            {
                if (entry.Id > maxTagId)
                {
                    maxTagId = entry.Id;
                }
            }

            if (maxTagId is >= 0 and < 4096)
            {
                tagMaskLen = (maxTagId >> 6) + 1;
            }
        }

        ulong[]? tagMask = tagMaskLen > 0 ? new ulong[tagMaskLen] : null;
        if (tagMask is not null)
        {
            foreach (var entry in tagEntries)
            {
                tagMask[entry.Id >> 6] |= 1UL << (entry.Id & 63);
            }
        }

        const int chunkRows = 4096;
        var denseChunk = computeDenseInSweep ? SohPools.Floats.Rent(chunkRows) : null;
        var tagChunk = hasTags ? SohPools.Doubles.Rent(chunkRows) : null;
        var scoredCount = 0;
        var parallelOpts = new ParallelOptions { CancellationToken = ct };

        try
        {
            if (computeDenseInSweep || hasTags)
            {
                for (var chunkStart = 0; chunkStart < index.Count; chunkStart += chunkRows)
                {
                    var chunkLen = Math.Min(chunkRows, index.Count - chunkStart);
                    var blockCount = (chunkLen + 63) >> 6;
                    Parallel.For(0, blockCount, parallelOpts, b =>
                    {
                        var localStart = b << 6;
                        var blockLen = Math.Min(64, chunkLen - localStart);
                        Span<sbyte> unpacked = computeDenseInSweep
                            ? (dim <= 1024 ? stackalloc sbyte[dim] : new sbyte[dim])
                            : default;
                        var wideSpan = wideQuery.AsSpan();
                        var tagMaskSpan = tagMask is not null ? tagMask.AsSpan() : default;
                        for (var i = 0; i < blockLen; i++)
                        {
                            var localRow = localStart + i;
                            var row = chunkStart + localRow;
                            if (index.Matches(row, plan))
                            {
                                if (denseChunk is not null)
                                {
                                    index.UnpackRow(row, unpacked);
                                    denseChunk[localRow] = EmbeddingMath.QuantizedDotShortSbyte(
                                        wideSpan, queryScale, unpacked, index.ScaleAt(row));
                                }

                                if (tagChunk is not null)
                                {
                                    tagChunk[localRow] = ScoreAgainstQueryTagsFast(index.TagsAt(row), tagEntries, tagNorm, tagMaskSpan);
                                }
                            }
                            else
                            {
                                if (denseChunk is not null)
                                {
                                    denseChunk[localRow] = float.NegativeInfinity;
                                }

                                if (tagChunk is not null)
                                {
                                    tagChunk[localRow] = 0;
                                }
                            }
                        }
                    });

                    if (denseChunk is not null)
                    {
                        for (var localRow = 0; localRow < chunkLen; localRow++)
                        {
                            var score = denseChunk[localRow];
                            if (!float.IsNegativeInfinity(score))
                            {
                                denseHeap!.Offer(score, chunkStart + localRow);
                            }
                        }
                    }

                    if (tagChunk is not null)
                    {
                        for (var localRow = 0; localRow < chunkLen; localRow++)
                        {
                            var score = tagChunk[localRow];
                            if (score > 0)
                            {
                                scoredCount++;
                                if (namedTag is not null)
                                {
                                    // Thousands carry a common tag equally, so its best known series lead.
                                    score *= 1 - tuning.NamedTagFame +
                                        (tuning.NamedTagFame * PopularityPrior(index.PopularityAt(chunkStart + localRow)));
                                }

                                tagHeap!.Offer(score, chunkStart + localRow);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            if (denseChunk is not null)
            {
                SohPools.Floats.Return(denseChunk);
            }

            if (tagChunk is not null)
            {
                SohPools.Doubles.Return(tagChunk);
            }
        }

        if (hasTags && logger.IsEnabled(LogLevel.Debug))
        {
            var names = store.GetTagNames(matched.Select(m => m.Id));
            logger.LogDebug(
                "Tag channel matched {Tags} tag(s) ({Names}); {Scored} series carry them",
                matched.Count,
                string.Join(", ", matched.Select(m => names.TryGetValue(m.Id, out var name) ? name : "?")),
                scoredCount);
        }

        return (
            denseHeap is not null ? denseHeap.DrainPairsDescending() : [],
            tagHeap is not null ? tagHeap.DrainRankedDescending() : []);
    }

    private static double ScoreAgainstQueryTagsFast(
        TagSlice candidateTags,
        (int Id, double Wanted, double Idf)[] entries,
        double profileNorm,
        ReadOnlySpan<ulong> tagMask)
    {
        if (candidateTags.IsEmpty)
        {
            return 0;
        }

        var dot = 0.0;
        var hasMask = !tagMask.IsEmpty;
        if (candidateTags.IsNarrow)
        {
            var narrow = candidateTags.NarrowSpan;
            for (var i = 0; i < narrow.Length; i++)
            {
                var packed = narrow[i];
                var id = packed / TagMath.ClassCount;
                if (hasMask)
                {
                    var wordIdx = id >> 6;
                    if ((uint)wordIdx >= (uint)tagMask.Length || (tagMask[wordIdx] & (1UL << (id & 63))) == 0)
                    {
                        continue;
                    }
                }

                var cls = (byte)(packed - (id * TagMath.ClassCount));
                for (var j = 0; j < entries.Length; j++)
                {
                    if (entries[j].Id == id)
                    {
                        dot += entries[j].Wanted * TagMath.ClassWeight(cls) * entries[j].Idf;
                        break;
                    }
                }
            }

            return dot <= 0 ? 0 : dot / (profileNorm * profileNorm);
        }

        var candidateBlob = candidateTags.WideSpan;
        if (candidateBlob.Length % TagMath.EntrySize != 0)
        {
            return 0;
        }

        for (var i = 0; i < candidateBlob.Length; i += TagMath.EntrySize)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);
            if (hasMask)
            {
                var wordIdx = id >> 6;
                if ((uint)wordIdx >= (uint)tagMask.Length || (tagMask[wordIdx] & (1UL << (id & 63))) == 0)
                {
                    continue;
                }
            }

            for (var j = 0; j < entries.Length; j++)
            {
                if (entries[j].Id == id)
                {
                    dot += entries[j].Wanted * TagMath.ClassWeight(candidateBlob[i + 4]) * entries[j].Idf;
                    break;
                }
            }
        }

        return dot <= 0 ? 0 : dot / (profileNorm * profileNorm);
    }

    private static void ObserveFault(Task? task)
    {
        if (task is not null)
        {
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    /// <summary>
    /// The tags a query is asking for: cosined against every tag name, then cut *relative to this
    /// query's own distribution* rather than at a fixed similarity.
    ///
    /// The absolute floor this replaced never fired. Query and tag name are embedded in different
    /// regimes — the query carries bge's instruction prefix and is a sentence, a tag name is two
    /// bare words — so the scale of the cosines is a property of the query's shape, not of how
    /// good the match is. Against the shipped index an instruction-prefixed query peaks near 0.42
    /// with a median of 0.19, so a 0.55 floor admitted nothing, ever; the same query embedded bare
    /// peaks at 0.97 with a median of 0.81, where 0.55 admits all 2,476 tags. What is stable
    /// across both is the *ordering* and the shape of the head: for "camping" the best tag is
    /// Camping and the next is 21% behind it, whatever the absolute numbers are. So the cut is a
    /// fraction of the best score, and separately a margin over the median so a query with no tag
    /// meaning at all doesn't admit its eight nearest neighbours off a flat distribution.
    /// </summary>
    private List<(int Id, double Similarity)> SelectQueryTags(
        float[] queryVector, CompactTagVectors tagVectors)
    {
        var count = tagVectors.Count;
        var sims = new List<(int Id, double Similarity)>(count);
        for (var i = 0; i < count; i++)
        {
            sims.Add((
                tagVectors.IdAt(i),
                EmbeddingMath.DotFloatSbyte(queryVector, tagVectors.VectorAt(i), tagVectors.ScaleAt(i))));
        }

        sims.Sort((a, b) => b.Similarity.CompareTo(a.Similarity));
        var best = sims[0].Similarity;
        var median = sims[sims.Count / 2].Similarity;

        // A negative best would make the relative test invert (a fraction of a negative number is
        // larger than it), and means no tag resembles the query at all.
        if (best <= 0)
        {
            return [];
        }

        var floor = Math.Max(
            tuning.TagFloorAbsolute,
            Math.Max(best * tuning.TagFloorRelative, median + tuning.TagFloorMedianGap));

        var matched = new List<(int Id, double Similarity)>(tuning.MaxQueryTags);
        foreach (var candidate in sims)
        {
            if (candidate.Similarity < floor || matched.Count >= tuning.MaxQueryTags)
            {
                break;
            }

            matched.Add(candidate);
        }

        return matched;
    }

    /// <summary>
    /// How well a candidate's tags satisfy the query's tag profile, in [0,1].
    /// <see cref="TagMath.Score"/> is a true cosine and divides by the candidate's own tag-vector
    /// norm, which is right when comparing two series but wrong here: it means a series carrying
    /// 200 tags scores far below one carrying five, even when both match every tag the query
    /// asked for. That systematically buries exactly the well-documented classics a search is
    /// most often looking for (Berserk has 203 tags, Attack on Titan 191). So this normalizes by
    /// the profile alone — "how much of what the query wanted is present", not "how much of this
    /// series is what the query wanted".
    /// </summary>
    internal static double ScoreAgainstQueryTags(ReadOnlySpan<byte> candidateBlob, TagMath.Profile profile, Func<int, double> idf)
    {
        if (candidateBlob.Length % TagMath.EntrySize != 0 || profile.IsEmpty)
        {
            return 0;
        }

        // Walked in place: this runs once per catalogue row per query, and Unpack builds a list each call.
        var dot = 0.0;
        for (var i = 0; i < candidateBlob.Length; i += TagMath.EntrySize)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(candidateBlob[i..]);
            if (profile.IdfWeight.TryGetValue(id, out var wanted))
            {
                dot += wanted * TagMath.ClassWeight(candidateBlob[i + 4]) * idf(id);
            }
        }

        return dot <= 0 ? 0 : dot / (profile.Norm * profile.Norm);
    }

    /// <summary>The tag whose name is the whole query, allowing a plural either way.</summary>
    private int? FindTag(VectorIndex index, string text)
    {
        static string Key(string name)
        {
            var words = CatalogueText.Normalize(name);
            return words.Length > 4 && words.EndsWith('s') && !words.EndsWith("ss", StringComparison.Ordinal) ? words[..^1] : words;
        }

        GetTagCache(index);
        lock (_tagCacheGate)
        {
            if (!_tagCaches.TryGetValue(index, out var cached))
            {
                return null;
            }

            if (cached.Names is null)
            {
                cached.Names = [];
                foreach (var (id, tag) in GetVocab(index))
                {
                    // Two tags can share a name under different parents; the one more series carry is meant.
                    var key = Key(tag.Name);
                    if (!cached.Names.TryGetValue(key, out var other) || Count(id) > Count(other))
                    {
                        cached.Names[key] = id;
                    }
                }

                long Count(int id) => cached.SeriesCounts.TryGetSeriesCount(id, out var series) ? (long)series : 0;
            }

            return cached.Names.TryGetValue(Key(text), out var match) ? match : null;
        }
    }

    /// <summary>The tag vocabulary without <see cref="TagInfo.NamePath"/>, cached with <see cref="GetTagCache"/>.</summary>
    internal Dictionary<int, TagInfo> GetVocab(VectorIndex index)
    {
        GetTagCache(index);
        lock (_tagCacheGate)
        {
            if (!_tagCaches.TryGetValue(index, out var cached))
            {
                return store.GetVocab();
            }

            if (cached.Vocab is null)
            {
                var categories = new Dictionary<string, string>(StringComparer.Ordinal);
                cached.Vocab = store.GetVocab().ToDictionary(kv => kv.Key, kv =>
                {
                    categories.TryAdd(kv.Value.Category, kv.Value.Category);
                    return kv.Value with { Category = categories[kv.Value.Category], NamePath = string.Empty };
                });
            }

            return cached.Vocab;
        }
    }

    /// <summary>
    /// Tag vectors and vocabulary, cached for as long as <paramref name="index"/> lives. Both are
    /// rewritten only by an indexing pass, so the stored row count is enough of a stamp to notice a
    /// rebuild or a downloaded index landing underneath us.
    /// </summary>
    internal (CompactTagVectors Vectors, TagSeriesCounts SeriesCounts) GetTagCache(VectorIndex index)
    {
        var stamp = store.Count();
        lock (_tagCacheGate)
        {
            if (!_tagCaches.TryGetValue(index, out var cached) || cached.Stamp != stamp)
            {
                cached = new TagCache(store.GetTagVectorsCompact(index.Dimensions), store.GetTagSeriesCounts(), stamp);
                _tagCaches.AddOrUpdate(index, cached);
            }

            return (cached.Vectors, cached.SeriesCounts);
        }
    }

    /// <summary>
    /// MangaBaka id → its 0-based rank in the FTS5 title index (empty when nothing matches), plus
    /// the spelling the store fell back on if the query as typed found next to nothing.
    /// </summary>
    private async Task<(IReadOnlyList<(long Id, int Rank)> Ranks, string? Corrected,
        IReadOnlySet<long> ExactTitles, IReadOnlyDictionary<long, int> NearTitles, bool PartOfTitle)> GetLexicalRanksAsync(
        string query, RecommendationFilters? filters, IReadOnlyCollection<long>? restrictToIds, IReadOnlySet<long>? exactTitles,
        CancellationToken ct)
    {
        try
        {
            // This only over-fetches lexical candidates for the fusion below, which re-checks every
            // one against the real FilterPlan (index.Matches) before it can win — but a candidate
            // this call never returns can't be recovered there, so it still needs the true ceiling
            // rather than a fixed one, or a caller allowed Pornographic could never find it by title.
            var maxAllowed = filters?.ContentRatings is { Count: > 0 } allowedRatings
                ? ContentRating.All.LastOrDefault(allowedRatings.Contains) ?? ContentRating.Default
                : ContentRating.Default;
            // Depth stays at the store's default rather than the fusion pool: every weight in
            // SearchTuning was measured against a 20-deep lexical channel, and widening it here
            // would quietly re-tune all of them.
            var context = await localStore.GetLexicalContextAsync(query, maxAllowed, restrictToIds, exactTitles: exactTitles, ct: ct);
            return (context.Ranks, context.CorrectedQuery, context.ExactTitles, context.NearTitles, context.PartOfTitle);
        }
        catch (SqliteException ex)
        {
            // A long natural-language query is mostly noise to FTS5 and can fail to parse; the
            // dense ranking alone is still a good answer.
            logger.LogDebug(ex, "Lexical side of the search failed; using the dense ranking alone");
            return ([], null, new HashSet<long>(), new Dictionary<long, int>(), false);
        }
    }

    /// <summary>Series titled exactly like any of these texts.</summary>
    internal async Task<IReadOnlySet<long>> ExactTitlesAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var ids = new HashSet<long>();
        foreach (var text in texts)
        {
            ids.UnionWith(await localStore.GetExactTitleIdsAsync(text, ct));
        }

        return ids;
    }

    /// <summary>Series whose title is a small misspelling of the text, or else starts with it.</summary>
    internal async Task<IReadOnlyCollection<long>> CloseTitlesAsync(string text, CancellationToken ct)
    {
        var near = await localStore.GetNearTitleIdsAsync(text, ct);
        return near.Count > 0 ? [.. near.Keys] : await localStore.GetTitleStartIdsAsync(text, ct);
    }

    internal Task<IReadOnlyDictionary<long, int>> NearTitlesAsync(string text, CancellationToken ct) => localStore.GetNearTitleIdsAsync(text, ct);

    internal Task<IReadOnlyCollection<long>> TitlesStartingAsync(string text, CancellationToken ct) => localStore.GetTitleStartIdsAsync(text, ct);

    internal Task<IReadOnlyList<(long Id, string Title)>> TitlesOfAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        localStore.GetTitlesAsync(ids, ct);

    internal Task<bool> IsPartOfTitleAsync(string text, CancellationToken ct) => localStore.IsPartOfTitleAsync(text, ct);

    internal bool IsCreator(string text) => catalogueIndexes.GetIfReady()?.Credits.TryResolve(text, CreditRole.Creator, out _) == true;

    /// <summary>A word many titles hold is that word, not somebody's abbreviation.</summary>
    internal bool IsCommonWord(string word) =>
        catalogueIndexes.GetIfReady()?.Terms.DocFrequency(word) >= tuning.Catalogue.Fuzzy.CommonWordTitles;

    /// <summary>Reads the display columns for the winners, preserving the ranked order.</summary>
    internal async Task<IReadOnlyList<MangaBakaRecommendation>> HydrateAsync(
        IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        using var conn = await MangaBakaLocalStore.OpenStampedAsync(dumpOptions.DatabasePath, ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, {MangaBakaLocalStore.DisplayTitleSql("series")}, cover_raw_url, year, status,
                   rating, total_chapters, genres, description, cover_x250_x1, cover_x250_x2, {MangaBakaLocalStore.ThumbHashSql(conn)}
            FROM series
            WHERE id IN ({string.Join(",", ids)})
            """;

        var byId = new Dictionary<long, MangaBakaRecommendation>(ids.Count);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            byId[id] = new MangaBakaRecommendation(
                id.ToString(CultureInfo.InvariantCulture),
                GetString(reader, 1) ?? string.Empty,
                GetString(reader, 2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                GetString(reader, 8),
                MangaBakaProvider.MapStatus(GetString(reader, 4)),
                reader.IsDBNull(5) ? null : reader.GetDouble(5),
                ParseCount(GetString(reader, 6)),
                // No seed profile to match against in a search, so the card just shows what the
                // series is; the query itself is the "why".
                ParseStringArray(GetString(reader, 7)).Take(3).ToList(),
                [],
                false,
                null,
                null,
                ThumbUrl: GetString(reader, 9),
                ThumbUrlHiDpi: GetString(reader, 10),
                ThumbHash: GetString(reader, 11));
        }

        return ids.Select(byId.GetValueOrDefault).OfType<MangaBakaRecommendation>().ToList();
    }

    internal sealed record CandidateCardFields(string Title, string Genres, string Description);

    /// <summary>
    /// Reads compact text fields (title, genres, description) for a small candidate batch so
    /// <see cref="DescriptiveSearcher"/> can build Stage-2 cross-encoder input cards.
    /// </summary>
    internal async Task<Dictionary<long, CandidateCardFields>> LoadCardFieldsAsync(
        IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        try
        {
            using var conn = await MangaBakaLocalStore.OpenStampedAsync(dumpOptions.DatabasePath, ct);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, {MangaBakaLocalStore.DisplayTitleSql("series")}, genres, description
                FROM series
                WHERE id IN ({string.Join(",", ids)})
                """;

            var byId = new Dictionary<long, CandidateCardFields>(ids.Count);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                var title = GetString(reader, 1) ?? string.Empty;
                var genres = string.Join(", ", ParseStringArray(GetString(reader, 2)));
                var description = GetString(reader, 3) ?? string.Empty;
                byId[id] = new CandidateCardFields(title, genres, description);
            }

            return byId;
        }
        catch (SqliteException ex)
        {
            logger.LogDebug(ex, "Candidate card lookup skipped");
            return [];
        }
    }

    private static IReadOnlyList<string> ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        var span = json.AsSpan().Trim();
        if (span.Length == 2 && span[0] == '[' && span[1] == ']')
        {
            return [];
        }

        if (span.IndexOf('\\') < 0 && span.Length >= 2 && span[0] == '[' && span[^1] == ']')
        {
            var list = new List<string>(4);
            var i = 1;
            while (i < span.Length - 1)
            {
                while (i < span.Length - 1 && (span[i] == ' ' || span[i] == ',' || span[i] == '\t' || span[i] == '\r' || span[i] == '\n'))
                {
                    i++;
                }

                if (i >= span.Length - 1 || span[i] != '"')
                {
                    list = null;
                    break;
                }

                var start = ++i;
                var endOffset = span[start..].IndexOf('"');
                if (endOffset < 0)
                {
                    list = null;
                    break;
                }

                list.Add(span.Slice(start, endOffset).ToString());
                i = start + endOffset + 1;
            }

            if (list is not null)
            {
                return list;
            }
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static int? ParseCount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
        {
            return whole;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var frac)
            ? (int)frac
            : null;
    }

    private static string? GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
