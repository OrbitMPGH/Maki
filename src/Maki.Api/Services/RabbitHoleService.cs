using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Maki.Core.Configuration;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.PageShare;
using Maki.Metadata.RecoGraph;

namespace Maki.Api.Services;

/// <summary>The sources a "Where next" pick can come from. Wire values, append only.</summary>
public static class RabbitHoleLens
{
    public const string Feel = "feel";
    public const string Votes = "votes";
    public const string Finished = "finished";
    public const string Deeper = "deeper";
    public const string Author = "author";

    /// <summary>The order the lens chips are shown in.</summary>
    public static readonly IReadOnlyList<string> All = [Feel, Votes, Finished, Deeper, Author];
}

public sealed record RabbitHoleLane(string Lens, IReadOnlyList<MangaBakaRecommendation> Items);

public sealed record RabbitHolePick(string Lens, MangaBakaRecommendation Item);

/// <param name="Author">The credit "More by" names, when the author lane has anything.</param>
public sealed record RabbitHoleResult(
    IReadOnlyList<RabbitHoleLane> Lanes, IReadOnlyList<RabbitHolePick> Mixed, string? Author)
{
    public static readonly RabbitHoleResult Empty = new([], [], null);
}

/// <summary>
/// "Where next" in the Discover series modal: series to hop to from one stop, in five lanes that
/// each say why they are there, and a mixed row drawn from all of them.
///
/// <para>
/// <b>Same feel</b> is the single-seed semantic ranking with the vote graph off, so it does not
/// repeat <b>Readers recommend</b>, which is the vote graph itself. <b>Deeper cuts</b> is the same
/// ranking with every title in the top <see cref="DeepRank"/> of popularity excluded inside the
/// scan, so a famous seed still gets a full lane. <b>Readers also finished</b> is the co-read graph
/// damped by the page-share table (a title on a large share of all pages is the same card for
/// everybody); raw strength gave the same handful of ongoing hits for most seeds. <b>More by</b> is
/// the seed's first credited creator from <see cref="CreditIndex"/>.
/// </para>
///
/// <para>
/// The lanes per seed are cached instance-wide like <see cref="SimilarSeriesService"/>'s pool,
/// because they are about the seed. What is per person (the library, dismissed and hidden titles,
/// the stops already visited, the franchises of those stops) is removed when a request is answered.
/// </para>
/// </summary>
public class RabbitHoleService(
    SemanticRecommender semantic,
    VectorIndexCache vectors,
    RecoGraphCache votes,
    CoReadCache coRead,
    PageShareCache pageShare,
    FeelPageShare feelPageShare,
    CatalogueIndexCache catalogue,
    MangaBakaLocalStore store,
    IAppSettings settings,
    ILogger<RabbitHoleService> logger)
{
    /// <summary>A title in the top this-many of popularity is not a deeper cut.</summary>
    internal const int DeepRank = 5000;

    /// <summary>A deeper cut still has to be well rated: obscure and liked, not obscure and weak.</summary>
    internal const double DeepMinRating = 70;

    /// <summary>Candidates kept per lane in the cache, enough to survive a long trail of exclusions.</summary>
    internal const int PoolPerLane = 48;

    /// <summary>Picks per lane in an answer.</summary>
    internal const int LaneSize = 12;

    /// <summary>Slots in the mixed row.</summary>
    internal const int MixedSize = 7;

    /// <summary>
    /// Which lane fills each slot of the mixed row. A lane with nothing left gives its slot to the
    /// next lane in <see cref="Fallback"/> that still has picks.
    /// </summary>
    internal static readonly string[] MixedPattern =
    [
        RabbitHoleLens.Votes, RabbitHoleLens.Feel, RabbitHoleLens.Finished, RabbitHoleLens.Feel,
        RabbitHoleLens.Deeper, RabbitHoleLens.Votes, RabbitHoleLens.Author,
    ];

    internal static readonly string[] Fallback =
    [
        RabbitHoleLens.Feel, RabbitHoleLens.Votes, RabbitHoleLens.Deeper, RabbitHoleLens.Finished, RabbitHoleLens.Author,
    ];

    /// <summary>Same as <see cref="SimilarSeriesService"/>'s nudge against near-copies.</summary>
    private const double Diversity = 0.15;

    /// <summary>How much of a title's page share at the table's maximum is taken off its co-read strength.</summary>
    private const double FinishedDampCap = 0.9;

    private static readonly TimeSpan Ttl = TimeSpan.FromHours(12);
    private const int MaxEntries = 256;
    private const int MaxConcurrentScans = 2;

    /// <param name="Franchises">
    /// The franchise component of the seed and of every candidate, as the index had it when the lanes
    /// were built (<see cref="VectorIndex.Unknown"/> for none), so answering a request never reads
    /// the index.
    /// </param>
    internal sealed record Candidates(
        IReadOnlyDictionary<string, IReadOnlyList<long>> Lanes, string? Author, IReadOnlyDictionary<long, int> Franchises)
    {
        public static readonly Candidates None = new(
            new Dictionary<string, IReadOnlyList<long>>(), null, new Dictionary<long, int>());
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Candidates? Value;
        public DateTime ComputedAt = DateTime.MinValue;
        public string? Stamp;
        public long Generation;
        public int VoteGraph;
        public int CoRead;
        public int PageShare;
        public int FeelPageShare;
        public long LastUsedTicks;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly SemaphoreSlim _scans = new(MaxConcurrentScans, MaxConcurrentScans);

    /// <summary>The popularity top <see cref="DeepRank"/> of one loaded index, built once per index.</summary>
    private static readonly ConditionalWeakTable<VectorIndex, HashSet<long>> Famous = new();

    /// <param name="visited">Stops on the trail so far, the current one included or not.</param>
    /// <param name="excludedFor">
    /// Of a set of candidate ids, the ones in the caller's library or dismissed by them.
    /// </param>
    /// <param name="hiddenFor">The caller's never-show predicate for a set of candidate ids.</param>
    public async Task<RabbitHoleResult> GetAsync(
        long mangaBakaId,
        IReadOnlyCollection<long> visited,
        IReadOnlyList<string> allowedRatings,
        Func<IReadOnlyCollection<long>, CancellationToken, Task<IReadOnlySet<long>>> excludedFor,
        Func<IEnumerable<long>, CancellationToken, Task<Func<long, bool>?>> hiddenFor,
        CancellationToken ct = default)
    {
        if (!semantic.IsReady() || !await store.IsAvailableAsync(ct))
        {
            return RabbitHoleResult.Empty;
        }

        var candidates = await CandidatesAsync(mangaBakaId, allowedRatings, ct);
        if (candidates.Lanes.Count == 0)
        {
            return RabbitHoleResult.Empty;
        }

        var stops = visited.Append(mangaBakaId).ToHashSet();
        var blockedFranchises = new HashSet<int>();
        foreach (var stop in stops)
        {
            if (StopFranchise(stop, candidates) is { } franchise)
            {
                blockedFranchises.Add(franchise);
            }
        }

        int? FranchiseOf(long id) =>
            candidates.Franchises.TryGetValue(id, out var f) && f != VectorIndex.Unknown ? f : null;

        var all = candidates.Lanes.Values.SelectMany(ids => ids).Distinct().ToList();
        var excluded = await excludedFor(all, ct);
        var hidden = await hiddenFor(all, ct);
        bool Allowed(long id) =>
            !stops.Contains(id) && !excluded.Contains(id) && hidden?.Invoke(id) != true &&
            !(FranchiseOf(id) is { } f && blockedFranchises.Contains(f));

        // Facts for the seed, the visited stops and every candidate still allowed, in one read.
        var allowed = all.Where(Allowed).ToList();
        var facts = await store.GetHopFactsAsync([.. allowed, .. stops], ct);
        var stopFacts = stops.Select(s => facts.GetValueOrDefault(s)).OfType<HopFacts>().ToList();

        var lanes = new Dictionary<string, List<long>>();
        foreach (var lens in RabbitHoleLens.All)
        {
            if (!candidates.Lanes.TryGetValue(lens, out var ids))
            {
                continue;
            }

            lanes[lens] = Distinct(ids.Where(Allowed), facts, stopFacts, FranchiseOf).Take(LaneSize).ToList();
        }

        var hydrated = (await store.GetByIdsAsync(
                lanes.Values.SelectMany(ids => ids).Distinct().ToList(), allowedRatings, ct))
            .ToDictionary(r => r.ProviderId);
        var seedTags = facts.GetValueOrDefault(mangaBakaId)?.Tags ?? [];
        MangaBakaRecommendation? Card(long id)
        {
            if (!hydrated.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var item))
            {
                return null;
            }

            var chip = SharedChip(seedTags, facts.GetValueOrDefault(id)?.Tags ?? []);
            return item with { MatchedGenres = [], MatchedTags = chip is null ? [] : [chip] };
        }

        var answer = RabbitHoleLens.All
            .Where(lanes.ContainsKey)
            .Select(lens => new RabbitHoleLane(lens, lanes[lens].Select(Card).OfType<MangaBakaRecommendation>().ToList()))
            .Where(lane => lane.Items.Count > 0)
            .ToList();
        var mixed = Mix(
            answer.ToDictionary(l => l.Lens, l => (IReadOnlyList<long>)l.Items.Select(i => long.Parse(i.ProviderId, CultureInfo.InvariantCulture)).ToList()),
            FranchiseOf,
            facts);
        var byId = answer.SelectMany(l => l.Items).DistinctBy(i => i.ProviderId).ToDictionary(i => i.ProviderId);
        return new RabbitHoleResult(
            answer,
            mixed.Select(p => new RabbitHolePick(p.Lens, byId[p.Id.ToString(CultureInfo.InvariantCulture)])).ToList(),
            answer.Any(l => l.Lens == RabbitHoleLens.Author) ? candidates.Author : null);
    }

    /// <summary>
    /// A stop's franchise without reading the index: from this seed's entry, else from any fresh
    /// entry that knows it (a visited stop was the seed of an earlier request), else from the index
    /// only when it is already loaded. Null when none of them knows or the stop has no franchise.
    /// </summary>
    private int? StopFranchise(long stop, Candidates current)
    {
        if (current.Franchises.TryGetValue(stop, out var known))
        {
            return known == VectorIndex.Unknown ? null : known;
        }

        var now = DateTime.UtcNow;
        foreach (var entry in _entries.Values)
        {
            if (IsFresh(entry, now) && entry.Value!.Franchises.TryGetValue(stop, out var found))
            {
                return found == VectorIndex.Unknown ? null : found;
            }
        }

        return vectors.TryGetLoaded() is { } index && index.TryGetRow(stop, out var row) &&
            index.FranchiseAt(row) is var franchise and not VectorIndex.Unknown
            ? franchise
            : null;
    }

    /// <summary>
    /// What one work has already claimed: franchises, native titles and titles. A candidate is
    /// another form of something kept when it shares a franchise or a native title with it, or its
    /// title is the other's plus whole words. Nothing is claimed until a candidate passes every check,
    /// so a rejected pick never blocks a later one.
    /// </summary>
    private sealed class Claimed(IEnumerable<HopFacts> stops)
    {
        private readonly HashSet<int> _franchises = [];
        private readonly HashSet<string> _natives = new(
            stops.Select(s => NormalizeTitle(s.NativeTitle)).Where(t => t.Length > 0), StringComparer.Ordinal);
        private readonly List<string> _titles = stops.Select(s => NormalizeTitle(s.Title)).Where(t => t.Length > 0).ToList();

        public bool TryClaim(int? franchise, HopFacts? fact)
        {
            if (franchise is { } f && _franchises.Contains(f))
            {
                return false;
            }

            var native = NormalizeTitle(fact?.NativeTitle);
            if (native.Length > 0 && _natives.Contains(native))
            {
                return false;
            }

            var title = NormalizeTitle(fact?.Title);
            if (title.Length > 0 && _titles.Any(t => ExtendsTitle(t, title)))
            {
                return false;
            }

            if (franchise is { } kept)
            {
                _franchises.Add(kept);
            }

            if (native.Length > 0)
            {
                _natives.Add(native);
            }

            if (title.Length > 0)
            {
                _titles.Add(title);
            }

            return true;
        }
    }

    /// <summary>
    /// Fills <see cref="MixedPattern"/> from the lanes, each lane in its own order. A title already
    /// placed, or another form of one placed (<see cref="Claimed"/>), is skipped, so one work never
    /// takes two slots.
    /// </summary>
    internal static IReadOnlyList<(string Lens, long Id)> Mix(
        IReadOnlyDictionary<string, IReadOnlyList<long>> lanes, Func<long, int?> franchiseOf,
        IReadOnlyDictionary<long, HopFacts>? facts = null, int size = MixedSize)
    {
        var cursors = lanes.Keys.ToDictionary(k => k, _ => 0);
        var placed = new HashSet<long>();
        var claimed = new Claimed([]);
        var mixed = new List<(string, long)>();

        long? Next(string lens)
        {
            if (!lanes.TryGetValue(lens, out var ids))
            {
                return null;
            }

            while (cursors[lens] < ids.Count)
            {
                var id = ids[cursors[lens]++];
                if (placed.Contains(id) || !claimed.TryClaim(franchiseOf(id), facts?.GetValueOrDefault(id)))
                {
                    continue;
                }

                placed.Add(id);
                return id;
            }

            return null;
        }

        for (var slot = 0; mixed.Count < size; slot++)
        {
            var wanted = MixedPattern[slot % MixedPattern.Length];
            var lens = wanted;
            var id = Next(wanted);
            foreach (var other in Fallback)
            {
                if (id is not null)
                {
                    break;
                }

                lens = other;
                id = Next(other);
            }

            if (id is null)
            {
                break;
            }

            mixed.Add((lens, id.Value));
        }

        return mixed;
    }

    /// <summary>
    /// Drops what is another form of a stop or of a pick already kept: the same franchise, the same
    /// native title (editions of one work), or a title that is another's title plus more words
    /// ("Nude Model" and "Nude Model and Other Stories").
    /// </summary>
    internal static IEnumerable<long> Distinct(
        IEnumerable<long> ids, IReadOnlyDictionary<long, HopFacts> facts, IReadOnlyList<HopFacts> stops,
        Func<long, int?> franchiseOf)
    {
        var claimed = new Claimed(stops);
        foreach (var id in ids)
        {
            if (claimed.TryClaim(franchiseOf(id), facts.GetValueOrDefault(id)))
            {
                yield return id;
            }
        }
    }

    /// <summary>
    /// Whether one title is the other, or the other plus whole words after it. The shorter title
    /// needs two words to be extended: "Monster" would otherwise claim "Monster Musume".
    /// </summary>
    internal static bool ExtendsTitle(string a, string b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        if (longer.Length == shorter.Length)
        {
            return string.Equals(longer, shorter, StringComparison.Ordinal);
        }

        return shorter.Contains(' ', StringComparison.Ordinal) &&
            longer.StartsWith(shorter, StringComparison.Ordinal) && longer[shorter.Length] == ' ';
    }

    internal static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var chars = title.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : ' ')
            .ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The one tag a card shows: a story tag (<see cref="TagMath.IsStoryCategory"/>) both series mark
    /// at <see cref="TagMath.Defining"/> or above and neither marks as a spoiler, the one they weight
    /// highest together, the rarer on a tie. Null when there is none, and then the card shows no chip.
    /// </summary>
    internal static string? SharedChip(IReadOnlyList<HopTag> stop, IReadOnlyList<HopTag> pick)
    {
        var stopClass = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in stop)
        {
            if (tag.IsSpoiler)
            {
                stopClass[tag.Name] = 0;
            }
            else if (tag.Class >= TagMath.Defining && TagMath.IsStoryCategory(tag.Category) &&
                     !stopClass.ContainsKey(tag.Name))
            {
                stopClass[tag.Name] = tag.Class;
            }
        }

        // Weight first: the tag both series are most about. Rarity only breaks ties, because the
        // rarest shared tag alone is often a detail ("Smoking") rather than what either story is.
        return pick
            .Where(t => t.Class >= TagMath.Defining && !t.IsSpoiler && TagMath.IsStoryCategory(t.Category)
                && stopClass.GetValueOrDefault(t.Name) >= TagMath.Defining)
            .OrderByDescending(t => t.Class + stopClass[t.Name])
            .ThenBy(t => t.SeriesCount)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.Name)
            .FirstOrDefault();
    }

    /// <summary>
    /// Ranks one series' co-read partners by strength, less the share of all pages each partner is
    /// already on, relative to the table's largest share.
    /// </summary>
    internal static IReadOnlyList<long> RankFinished(
        IEnumerable<(long Id, double Strength)> partners, Func<long, double> shareOf, double maxShare) =>
        partners
            .Select(p => (p.Id, Score: p.Strength * (1 - (maxShare > 0 ? Math.Min(FinishedDampCap, shareOf(p.Id) / maxShare) : 0))))
            .OrderByDescending(p => p.Score)
            .ThenBy(p => p.Id)
            .Select(p => p.Id)
            .ToList();

    /// <summary>
    /// Ranks one series' vote partners by <c>log1p(votes) / (degree + smoothing)^penalty</c>, the
    /// single-seed form of <see cref="RecoGraphScorer"/>: a title recommended beside everything says
    /// little about any one of them.
    /// </summary>
    internal static IReadOnlyList<long> RankVotes(
        IEnumerable<(long Id, double Votes, int Degree)> partners, RecoGraphTuning tuning) =>
        partners
            .Where(p => p.Votes >= tuning.MinVotes)
            .Select(p => (p.Id, Score: Math.Log(1 + p.Votes) /
                Math.Pow(Math.Max(1, p.Degree) + tuning.DegreeSmoothing, tuning.DegreePenalty)))
            .OrderByDescending(p => p.Score)
            .ThenBy(p => p.Id)
            .Select(p => p.Id)
            .ToList();

    private async Task<Candidates> CandidatesAsync(long seed, IReadOnlyList<string> allowedRatings, CancellationToken ct)
    {
        var taste = await SwitchAsync(SettingKeys.RecommendationsTasteVectors, ct);
        var feel = await SwitchAsync(SettingKeys.RecommendationsFeelVectors, ct);
        var useVotes = await SwitchAsync(SettingKeys.RecommendationsCoGraph, ct);
        var useCoRead = await SwitchAsync(SettingKeys.RecommendationsCoRead, ct);
        var key = $"{seed}|{string.Join(',', allowedRatings)}|t:{B(taste)}|f:{B(feel)}|g:{B(useVotes)}|c:{B(useCoRead)}";
        var entry = _entries.GetOrAdd(key, static _ => new Entry { LastUsedTicks = DateTime.UtcNow.Ticks });
        Volatile.Write(ref entry.LastUsedTicks, DateTime.UtcNow.Ticks);
        if (IsFresh(entry, DateTime.UtcNow))
        {
            return entry.Value!;
        }

        await entry.Gate.WaitAsync(ct);
        try
        {
            if (IsFresh(entry, DateTime.UtcNow))
            {
                return entry.Value!;
            }

            // Read before the build, so an install that lands while it runs leaves the entry stale.
            var generation = semantic.IndexGeneration;
            var stampBefore = semantic.IndexStamp;
            var voteGraph = semantic.VoteGraphGeneration;
            var coReadGeneration = coRead.Generation;
            var pageShareGeneration = pageShare.Generation;
            var feelPageShareGeneration = feelPageShare.Cache.Generation;
            Candidates value;
            await _scans.WaitAsync(ct);
            try
            {
                value = await BuildAsync(seed, allowedRatings, taste, feel, useVotes, useCoRead, ct);
            }
            finally
            {
                _scans.Release();
            }

            entry.Value = value;
            entry.Stamp = stampBefore ?? semantic.IndexStamp;
            entry.Generation = generation;
            entry.VoteGraph = voteGraph;
            entry.CoRead = coReadGeneration;
            entry.PageShare = pageShareGeneration;
            entry.FeelPageShare = feelPageShareGeneration;
            entry.ComputedAt = DateTime.UtcNow;
            Trim();
            return value;
        }
        finally
        {
            entry.Gate.Release();
        }

        static int B(bool on) => on ? 1 : 0;
    }

    /// <summary>
    /// Lanes go stale with their age and with every artifact they read: the vector index (its
    /// generation, and its stamp while loaded, since a dump swap rebuilds it without moving the
    /// generation), the vote graph, the co-read graph and both page-share tables.
    /// </summary>
    private bool IsFresh(Entry entry, DateTime now)
    {
        var stamp = semantic.IndexStamp;
        return entry.Value is not null && now - entry.ComputedAt < Ttl &&
            (stamp is null || entry.Stamp is null || entry.Stamp == stamp) &&
            entry.Generation == semantic.IndexGeneration &&
            entry.VoteGraph == semantic.VoteGraphGeneration &&
            entry.CoRead == coRead.Generation &&
            entry.PageShare == pageShare.Generation &&
            entry.FeelPageShare == feelPageShare.Cache.Generation;
    }

    private async Task<bool> SwitchAsync(string key, CancellationToken ct) =>
        !string.Equals(await settings.GetAsync(key, ct), "false", StringComparison.OrdinalIgnoreCase);

    private async Task<Candidates> BuildAsync(
        long seed, IReadOnlyList<string> allowedRatings, bool taste, bool feel, bool useVotes, bool useCoRead,
        CancellationToken ct)
    {
        var index = await vectors.GetAsync(ct);
        if (index is null || index.Count == 0)
        {
            return Candidates.None;
        }

        var filters = RecommendationFilters.None with { ContentRatings = allowedRatings };
        var plan = index.Plan(filters);
        if (plan.Impossible)
        {
            return Candidates.None;
        }

        // A seed above the caller's ceiling gets no lanes: its author and its tags are not theirs to see.
        var seedFacts = (await store.GetHopFactsAsync([seed], ct)).GetValueOrDefault(seed);
        if (seedFacts is null ||
            !(ContentRating.CoversAll(allowedRatings) ||
              (seedFacts.ContentRating is { } rating && allowedRatings.Contains(rating, StringComparer.OrdinalIgnoreCase))))
        {
            return Candidates.None;
        }

        bool Eligible(long id) => id != seed && index.TryGetRow(id, out var row) && index.Matches(row, plan);
        var started = DateTime.UtcNow;
        var lanes = new Dictionary<string, IReadOnlyList<long>>();

        var sameFeel = await semantic.GetSimilarPoolAsync(
            [seed], [], PoolPerLane, PoolPerLane, filters, diversity: Diversity,
            weights: EmbeddingMath.Weights.SeriesRail,
            coGraph: false, coRead: false, taste: taste, ease: false, stampFranchises: false, feel: feel, ct: ct);
        lanes[RabbitHoleLens.Feel] = sameFeel.Picks.Select(p => p.SeriesId).ToList();

        var famous = Famous.GetValue(index, FamousIn);
        var deeper = await semantic.GetSimilarPoolAsync(
            [seed], famous, PoolPerLane, PoolPerLane, filters with { MinRating = DeepMinRating }, diversity: Diversity,
            weights: EmbeddingMath.Weights.SeriesRail,
            coGraph: false, coRead: false, taste: taste, ease: false, stampFranchises: false, feel: feel, ct: ct);
        lanes[RabbitHoleLens.Deeper] = deeper.Picks.Select(p => p.SeriesId).ToList();

        if (useVotes && await votes.GetAsync(ct) is { } voteGraph && voteGraph.TryGetNode(seed, out var voteNode))
        {
            lanes[RabbitHoleLens.Votes] = RankVotes(VotePartners(voteGraph, voteNode), RecoGraphTuning.Default)
                .Where(Eligible).Take(PoolPerLane).ToList();
        }

        if (useCoRead && await coRead.GetAsync(ct) is { } coReadGraph && coReadGraph.TryGetNode(seed, out var coReadNode))
        {
            var table = (feel ? await feelPageShare.Cache.GetAsync(ct) : null) ?? await pageShare.GetAsync(ct);
            lanes[RabbitHoleLens.Finished] = RankFinished(
                    CoReadPartners(coReadGraph, coReadNode), id => table?.ShareOf(id) ?? 0, table?.MaxShare ?? 0)
                .Where(Eligible).Take(PoolPerLane).ToList();
        }

        string? author = null;
        if (await catalogue.GetAsync(ct) is { Credits: { IsEmpty: false } credits })
        {
            // Story credits first: an artist credit also lists the anthologies and covers they drew.
            var names = seedFacts.Authors.Select(n => (Name: n, Role: CreditRole.Author))
                .Concat(seedFacts.Artists.Select(n => (Name: n, Role: CreditRole.Creator)))
                .Where(c => CreditNames.IsPerson(c.Name));
            foreach (var (name, role) in names)
            {
                if (!credits.TryResolve(name, role, out var nameId))
                {
                    continue;
                }

                var works = credits.WorksOf(nameId, role).Where(Eligible).Take(PoolPerLane).ToList();
                if (works.Count == 0)
                {
                    continue;
                }

                author = credits.NameAt(nameId);
                lanes[RabbitHoleLens.Author] = works;
                break;
            }
        }

        logger.LogInformation(
            "Computed rabbit hole lanes for MangaBaka {Id} in {Elapsed} ms: {Lanes}",
            seed, (int)(DateTime.UtcNow - started).TotalMilliseconds,
            string.Join(", ", lanes.Select(l => $"{l.Key} {l.Value.Count}")));
        var kept = lanes.Where(l => l.Value.Count > 0).ToDictionary();
        var franchises = new Dictionary<long, int>();
        foreach (var id in kept.Values.SelectMany(ids => ids).Append(seed))
        {
            if (index.TryGetRow(id, out var row))
            {
                franchises[id] = index.FranchiseAt(row);
            }
        }

        return new Candidates(kept, author, franchises);
    }

    private static HashSet<long> FamousIn(VectorIndex index)
    {
        var famous = new HashSet<long>();
        for (var row = 0; row < index.Count; row++)
        {
            var rank = index.PopularityAt(row);
            if (rank > 0 && rank <= DeepRank)
            {
                famous.Add(index.IdAt(row));
            }
        }

        return famous;
    }

    private static List<(long Id, double Votes, int Degree)> VotePartners(PairGraphIndex graph, int node)
    {
        var edges = graph.EdgesAt(node);
        var partners = new List<(long, double, int)>(edges.Length);
        for (var i = 0; i < edges.Length; i++)
        {
            var other = edges.Neighbour(i);
            partners.Add((graph.IdAt(other), edges.Weight(i), graph.DegreeAt(other)));
        }

        return partners;
    }

    private static List<(long Id, double Strength)> CoReadPartners(PairGraphIndex graph, int node)
    {
        var edges = graph.EdgesAt(node);
        var partners = new List<(long, double)>(edges.Length);
        for (var i = 0; i < edges.Length; i++)
        {
            partners.Add((graph.IdAt(edges.Neighbour(i)), edges.Weight(i)));
        }

        return partners;
    }

    private void Trim()
    {
        if (_entries.Count <= MaxEntries)
        {
            return;
        }

        foreach (var oldest in _entries
                     .OrderBy(kv => Volatile.Read(ref kv.Value.LastUsedTicks))
                     .Take(_entries.Count - MaxEntries)
                     .ToList())
        {
            _entries.TryRemove(oldest);
        }
    }

    /// <summary>Drops entries nobody has asked for within <paramref name="idleFor"/>, and expired ones.</summary>
    public int ReleaseIdle(TimeSpan idleFor)
    {
        var now = DateTime.UtcNow;
        var cutoff = (now - idleFor).Ticks;
        var removed = 0;
        bool Stale(Entry entry) =>
            entry.Gate.CurrentCount != 0
            && ((entry.Value is not null && now - entry.ComputedAt >= Ttl) || Volatile.Read(ref entry.LastUsedTicks) <= cutoff);

        foreach (var (key, entry) in _entries)
        {
            if (!Stale(entry) || !_entries.TryRemove(new KeyValuePair<string, Entry>(key, entry)))
            {
                continue;
            }

            // A caller that found the entry just before it went keeps it cached.
            if (Stale(entry) || !_entries.TryAdd(key, entry))
            {
                removed++;
            }
        }

        return removed;
    }
}
