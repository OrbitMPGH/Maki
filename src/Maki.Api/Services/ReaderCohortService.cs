using Maki.Core.Configuration;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.ReaderCohorts;

namespace Maki.Api.Services;

/// <summary>
/// What readers with this reader's habits made of a series, when that differs from what readers
/// made of it in general.
///
/// <para>
/// <b>Placed by what they have READ, never by what they own.</b> Somebody with two hundred unread
/// action titles on the shelf and forty finished romcoms is a romcom reader, and the same
/// distinction the taste page draws as <see cref="TasteView.Read"/> against
/// <see cref="TasteView.Shelf"/> decides it here. The read population comes from
/// <see cref="BehavioralTasteService.ReadSignalsAsync"/> so the two surfaces cannot drift on
/// incognito or root-folder visibility.
/// </para>
///
/// <para>
/// <b>Strictly personal, like the taste page.</b> No user parameter anywhere on this path: "readers
/// like you rated this higher" is not a fact about anybody but the caller.
/// </para>
/// </summary>
public class ReaderCohortService(
    IServiceScopeFactory scopeFactory,
    SeedWeightService seedWeights,
    ReaderCohortCache cohorts,
    ReaderCohortTuning tuning,
    IAppSettings settings,
    ILogger<ReaderCohortService> logger)
{
    /// <summary>
    /// Same thirty minutes the taste profile uses, and for the same reason: placement is a fact
    /// about what somebody has been reading, and one that ignores this afternoon reads as broken.
    /// The work behind a miss is one library query, not an index scan.
    /// </summary>
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(30);

    private const int CacheSlots = 40;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<int, (Placement Placement, string InputKey, DateTime At)>
        _placements = [];

    /// <summary>Where a reader sits, and the finished series that put them there.</summary>
    private sealed record Placement(IReadOnlyDictionary<int, double> Weights, IReadOnlyCollection<long> ReadIds);

    /// <summary>
    /// The hint for one series, or null when there is nothing worth saying: the artifact is absent
    /// or switched off, the reader cannot be placed, too few of their cohorts' readers scored it, or
    /// the cohorts agree with everybody else closely enough that a reader could not see the
    /// difference.
    /// </summary>
    public async Task<ReaderCohortHint?> GetHintAsync(
        ICurrentUser scope, long mangaBakaId, CancellationToken ct = default)
    {
        if (!await EnabledAsync(ct))
        {
            return null;
        }

        var index = await cohorts.GetAsync(ct);
        if (index is null || !index.TryGetSlot(mangaBakaId, out var slot))
        {
            return null;
        }

        // The comparison is against the SAME population, not against the catalogue rating shown
        // beside it. MangaBaka's aggregate averages several metadata providers; these readers are
        // one crowd on one site. A gap between those two says something about the two sources, not
        // about this reader, and would fire the hint constantly for the wrong reason.
        if (index.GlobalMeanAt(slot) is not { } baseline)
        {
            return null;
        }

        var weights = (await PlaceAsync(scope, index, ct)).Weights;
        if (weights.Count == 0)
        {
            return null;
        }

        double numerator = 0, denominator = 0;
        var raters = 0;
        foreach (var entry in index.EntriesAt(slot))
        {
            if (entry.Mean is not { } mean || entry.Raters <= 0
                || !weights.TryGetValue(entry.Cohort, out var weight))
            {
                continue;
            }

            // Weighted by how many of that cohort actually rated it as well as by how well the
            // reader matches it, so a cohort that barely scored the series cannot outvote one that
            // did.
            numerator += weight * entry.Raters * mean;
            denominator += weight * entry.Raters;
            raters += entry.Raters;
        }

        if (denominator <= 0 || raters < tuning.MinRaters)
        {
            return null;
        }

        var score = numerator / denominator;
        return Math.Abs(score - baseline) < tuning.MinDivergence
            ? null
            : new ReaderCohortHint(Math.Round(score, 1), Math.Round(baseline, 1), raters);
    }

    /// <summary>
    /// What the reader's own cohorts finished that this reader has not, best first. Null when the
    /// artifact is absent or switched off and empty when the reader cannot be placed; both are
    /// ordinary states rather than errors.
    /// </summary>
    /// <param name="owned">
    /// Series to leave out, as MangaBaka ids. The caller's whole library, not just what they read:
    /// a rail that recommends something already on the shelf is noise whether or not it was opened.
    /// </param>
    /// <param name="accept">
    /// Applied per candidate before it takes a slot, so filters narrow the ranking rather than
    /// deleting rows from an already-cut page. Null accepts everything.
    /// </param>
    public virtual async Task<IReadOnlyList<long>> GetCandidatesAsync(
        ICurrentUser scope, IReadOnlySet<long> owned, Func<long, bool>? accept, int limit,
        CancellationToken ct = default) =>
        (await GetDrawAsync(scope, owned, accept, limit, onlyCohort: null, ct))?.Picks.Select(p => p.Id).ToList() ?? [];

    /// <summary>
    /// The rail's picks with the cohort each one was drawn from, plus each matched cohort's share
    /// of the mix and the reader's own finished series that tie them to it. Null in the same cases
    /// <see cref="GetCandidatesAsync"/> answers empty.
    /// </summary>
    /// <param name="onlyCohort">
    /// Draw from this one cohort alone, for a "See all" on one group. A cohort the reader was not
    /// placed in answers null rather than reaching into a group they do not belong to.
    /// </param>
    public virtual async Task<CohortDraw?> GetDrawAsync(
        ICurrentUser scope, IReadOnlySet<long> owned, Func<long, bool>? accept, int limit, int? onlyCohort,
        CancellationToken ct = default)
    {
        if (!await EnabledAsync(ct))
        {
            return null;
        }

        var index = await cohorts.GetAsync(ct);
        if (index is null)
        {
            return null;
        }

        var placement = await PlaceAsync(scope, index, ct);
        if (placement.Weights.Count == 0)
        {
            return null;
        }

        var groups = Groups(index, placement.ReadIds, placement.Weights);
        IReadOnlyDictionary<int, double> weights = placement.Weights;
        if (onlyCohort is { } only)
        {
            if (!weights.ContainsKey(only))
            {
                return null;
            }

            weights = new Dictionary<int, double> { [only] = 1.0 };
        }

        var picks = RankPicks(
            index, weights, owned, accept, Math.Min(limit, tuning.MaxCandidates),
            tuning.PopularityDamping);
        return new CohortDraw(picks, groups);
    }

    /// <summary>
    /// Each matched cohort with the reader's finished series that count most towards it, strongest
    /// first. A series goes to the one cohort it adds most to under <see cref="Place"/>'s own score,
    /// so the lists never overlap and together they are the reader's whole placement.
    /// </summary>
    internal static IReadOnlyList<CohortGroup> Groups(
        ReaderCohortIndex index, IReadOnlyCollection<long> readIds, IReadOnlyDictionary<int, double> weights)
    {
        var shared = weights.Keys.ToDictionary(c => c, _ => new List<(long Id, double Score)>());
        var total = Math.Max(1, index.TotalReaders);
        foreach (var id in readIds)
        {
            if (!index.TryGetSlot(id, out var slot))
            {
                continue;
            }

            var completions = index.GlobalCompletionsAt(slot);
            if (completions <= 0)
            {
                continue;
            }

            var idf = Math.Log(Math.Max(1.0, total / (double)(1 + completions)));
            var best = -1;
            var bestScore = 0.0;
            foreach (var entry in index.EntriesAt(slot))
            {
                var readers = index.CohortReaders[entry.Cohort];
                if (readers <= 0 || !weights.ContainsKey(entry.Cohort))
                {
                    continue;
                }

                var score = idf * (entry.Completions / (double)readers);
                if (score > bestScore || (score == bestScore && score > 0 && entry.Cohort < best))
                {
                    best = entry.Cohort;
                    bestScore = score;
                }
            }

            if (best >= 0 && bestScore > 0)
            {
                shared[best].Add((id, bestScore));
            }
        }

        return weights
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key)
            .Select(kv => new CohortGroup(
                kv.Key,
                kv.Value,
                shared[kv.Key].OrderByDescending(x => x.Score).ThenBy(x => x.Id).Select(x => x.Id).ToList()))
            .ToList();
    }

    /// <summary>
    /// Ranks what the matched cohorts finished, by completion rate with the series' overall rate
    /// divided back out to the power <paramref name="damping"/>.
    /// <para>
    /// The division is the anti-popularity mechanism. A title most people finish has a high rate in
    /// <em>every</em> cohort, so without it the rail returns the same famous list to everybody.
    /// Taken all the way it overshoots into titles almost nobody finishes, which is why this is an
    /// exponent rather than a switch.
    /// </para>
    /// <para>
    /// <b>Each cohort fills its own share of the rail, rather than every cohort's lift being summed
    /// into one list.</b> Summing looks reasonable and is not: lift is not comparable across
    /// cohorts, because a tight cohort of 871 readers who mostly finish the same 3,000 titles
    /// produces rates several times higher than a broad one spread over 15,000. Add the weights on
    /// top and the strongest cohort wins at <em>every</em> rank, so a reader who finished fifteen
    /// romances and three action manhwa got a rail of nothing but action manhwa. Rescaling does not
    /// fix it — cohort-mass normalisation, per-series vote normalisation, per-cohort max
    /// normalisation and reciprocal rank fusion at k=10 and k=60 all returned the same twenty
    /// titles, because they all still sum. Drawing in proportion to the mix is what lets a cohort
    /// holding a quarter of the weight put anything on screen at all.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<long> Rank(
        ReaderCohortIndex index,
        IReadOnlyDictionary<int, double> weights,
        IReadOnlySet<long> owned,
        Func<long, bool>? accept,
        int limit,
        double damping) =>
        RankPicks(index, weights, owned, accept, limit, damping).Select(p => p.Id).ToList();

    /// <summary><see cref="Rank"/>, keeping the cohort each pick came from and its completion rate there.</summary>
    internal static IReadOnlyList<CohortPick> RankPicks(
        ReaderCohortIndex index,
        IReadOnlyDictionary<int, double> weights,
        IReadOnlySet<long> owned,
        Func<long, bool>? accept,
        int limit,
        double damping)
    {
        if (limit <= 0 || weights.Count == 0)
        {
            return [];
        }

        // Every item the draw takes from a cohort is either picked or already picked for another one,
        // so no cohort is asked for more than `limit` accepted candidates and only those are kept.
        var best = new PriorityQueue<(int Slot, double Share), (double Value, int Slot)>?[index.CohortCount];
        var filteredOut = new (double Value, int Slot)?[index.CohortCount];
        foreach (var cohort in weights.Keys)
        {
            best[cohort] = new PriorityQueue<(int, double), (double, int)>(WeakestFirst);
        }

        // One pass over the whole structure rather than a lookup per candidate per cohort: the
        // index is item-major, so this walks it in slot order and touches each row once.
        for (var slot = 0; slot < index.Count; slot++)
        {
            var id = index.IdAt(slot);
            var divisor = 0.0;
            bool? accepted = null;
            for (var e = index.FirstEntryAt(slot); e < index.FirstEntryAt(slot + 1); e++)
            {
                var cohort = index.EntryCohortAt(e);
                var completions = index.EntryCompletionsAt(e);
                if (completions <= 0 || (uint)cohort >= (uint)best.Length || best[cohort] is not { } queue)
                {
                    continue;
                }

                if (divisor == 0)
                {
                    // No all-readers row means no denominator, and a lift with no denominator is just
                    // the cohort's own popularity again.
                    var globalRate = index.GlobalRateAt(slot);
                    if (globalRate <= 0 || owned.Contains(id))
                    {
                        break;
                    }

                    divisor = damping <= 0 ? 1 : Math.Pow(globalRate, damping);
                }

                var readers = index.CohortReaders[cohort];
                if (readers <= 0)
                {
                    continue;
                }

                var rate = completions / (double)readers;
                var rank = (Value: rate / divisor, Slot: slot);
                var full = queue.Count >= limit;
                if (full && queue.TryPeek(out _, out var weakest) && WeakestFirst.Compare(rank, weakest) <= 0)
                {
                    continue;
                }

                if (!(accepted ??= accept?.Invoke(id) ?? true))
                {
                    if (filteredOut[cohort] is not { } lowest || WeakestFirst.Compare(rank, lowest) < 0)
                    {
                        filteredOut[cohort] = rank;
                    }

                    continue;
                }

                if (full)
                {
                    queue.DequeueEnqueue((slot, rate), rank);
                }
                else
                {
                    queue.Enqueue((slot, rate), rank);
                }
            }
        }

        // Ordered by cohort id so the draw below breaks ties the same way on every request.
        var draw = new List<(int Cohort, List<(long Id, double Share)> Items, double Weight)>(weights.Count);
        for (var cohort = 0; cohort < best.Length; cohort++)
        {
            if (best[cohort] is not { } queue || (queue.Count == 0 && filteredOut[cohort] is null))
            {
                continue;
            }

            var items = new List<(long Id, double Share)>(queue.Count + 1);
            if (filteredOut[cohort] is { } last && (!queue.TryPeek(out _, out var kept) || WeakestFirst.Compare(last, kept) < 0))
            {
                items.Add((FilteredOut, 0));
            }

            while (queue.TryDequeue(out var item, out _))
            {
                items.Add((index.IdAt(item.Slot), item.Share));
            }

            items.Reverse();
            draw.Add((cohort, items, weights[cohort]));
        }

        return Draw(draw, limit);
    }

    /// <summary>
    /// Stands for the filtered candidates below a cohort's last accepted one. Running into them costs
    /// the cohort a turn, which decides who draws next.
    /// </summary>
    private const long FilteredOut = long.MinValue;

    /// <summary>Lowest value first, and of two equal ones the higher id: slots are in id order.</summary>
    private static readonly Comparer<(double Value, int Slot)> WeakestFirst = Comparer<(double Value, int Slot)>.Create(
        static (a, b) => a.Value == b.Value ? b.Slot.CompareTo(a.Slot) : a.Value.CompareTo(b.Value));

    /// <summary>
    /// Smooth weighted round-robin over the per-cohort lists: every live cohort banks its weight
    /// each round and whichever has banked most takes the next slot. Over a rail of forty a cohort
    /// holding a quarter of the mix gets ten picks, and it gets them interleaved rather than in a
    /// block at the end where nobody scrolls.
    /// <para>
    /// The caller filtered the candidates before the draw, so a genre filter makes a cohort reach
    /// further down its own candidates instead of leaving a hole in the rail. A cohort whose
    /// remaining candidates are all taken drops out of the draw and the rest fill the space.
    /// </para>
    /// </summary>
    private static List<CohortPick> Draw(
        List<(int Cohort, List<(long Id, double Share)> Items, double Weight)> draw,
        int limit)
    {
        var picked = new List<CohortPick>(limit);
        if (draw.Count == 0)
        {
            return picked;
        }

        var cursors = new int[draw.Count];
        var credit = new double[draw.Count];
        var seen = new HashSet<long>(limit);

        while (picked.Count < limit)
        {
            var best = -1;
            for (var i = 0; i < draw.Count; i++)
            {
                if (cursors[i] >= draw[i].Items.Count)
                {
                    continue;
                }

                credit[i] += draw[i].Weight;
                if (best < 0 || credit[i] > credit[best])
                {
                    best = i;
                }
            }

            if (best < 0)
            {
                break; // every cohort is out of candidates
            }

            credit[best] -= 1.0;

            var items = draw[best].Items;
            while (cursors[best] < items.Count)
            {
                var item = items[cursors[best]++];
                if (item.Id == FilteredOut || !seen.Add(item.Id))
                {
                    continue;
                }

                picked.Add(new CohortPick(item.Id, draw[best].Cohort, item.Share));
                break;
            }
        }

        return picked;
    }

    private async Task<bool> EnabledAsync(CancellationToken ct) =>
        !string.Equals(
            await settings.GetAsync(SettingKeys.RecommendationsReaderCohorts, ct),
            "false",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Where this reader sits against the shipped cohorts, from their own finished series alone.
    /// The whole feature turns on this being computable from group aggregates: nothing read here
    /// describes a person other than the caller, and nothing about the caller leaves the instance.
    /// </summary>
    private async Task<Placement> PlaceAsync(
        ICurrentUser scope, ReaderCohortIndex index, CancellationToken ct)
    {
        var readIds = await ReadPopulationAsync(scope, ct);
        var inputKey = PlacementKey(scope.AllRootFolders, scope.RootFolderIds, index.GeneratedAt, readIds);

        await _lock.WaitAsync(ct);
        try
        {
            // Keyed on the read set and on the artifact's stamp as well as on age, so finishing
            // something, or installing a new cohort file, places again rather than waiting out the
            // half hour.
            if (_placements.TryGetValue(scope.UserId, out var cached)
                && cached.InputKey == inputKey
                && DateTime.UtcNow - cached.At < CacheFor)
            {
                return cached.Placement;
            }

            var weights = Place(index, readIds, tuning.TopCohorts);
            var placement = new Placement(weights, readIds);
            _placements[scope.UserId] = (placement, inputKey, DateTime.UtcNow);

            while (_placements.Count > CacheSlots)
            {
                _placements.Remove(_placements.MinBy(kv => kv.Value.At).Key);
            }

            logger.LogDebug(
                "Placed user {User} across {Cohorts} cohorts from {Read} finished series",
                scope.UserId, weights.Count, readIds.Count);
            return placement;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static string PlacementKey(
        bool allRootFolders, IEnumerable<int> rootFolderIds, DateTime? artifactStamp, IEnumerable<long> readIds) =>
        $"{artifactStamp?.Ticks}:{allRootFolders}:{string.Join(',', rootFolderIds.Order())}:{string.Join(',', readIds.Order())}";

    private async Task<IReadOnlyCollection<long>> ReadPopulationAsync(ICurrentUser scope, CancellationToken ct)
    {
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        // A singleton opening its own scope gets an unrestricted DataScope, which would place the
        // reader using root folders they were never granted.
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);

        var snapshot = await seedWeights.SnapshotAsync(db, scope, ct);
        if (snapshot.Effective.LibraryIds.Count == 0)
        {
            return [];
        }

        // The raw read set, not the weights: a series whose reading implies a neutral weight was
        // still read, and it still says which cohorts this reader belongs with. Ignored sources are
        // dropped here rather than in the snapshot's own read: placement is automatic seeding, and
        // a source the reader excluded should not decide which cohorts they belong with.
        var eligible = snapshot.Effective.EligibleIds.ToHashSet();
        var effectiveSignals = snapshot.EffectiveSignals ?? snapshot.Signals;
        return effectiveSignals.Keys.Where(eligible.Contains).ToList();
    }

    /// <summary>
    /// Cohort affinity from the overlap between what the reader finished and what each cohort
    /// finished, weighted so a rare title counts for more than one everybody has read.
    /// <para>
    /// The inverse-frequency term measures as very nearly inert (divergence 11.0% against 11.3%,
    /// MAE 11.674 against 11.678) because the cohort rates are already popularity-normalised by
    /// construction. It is kept because it is the term that expresses the intent — a reader is
    /// defined by what is distinctive about their reading, not by the famous titles everybody
    /// finished — and removing it would leave nothing saying so.
    /// </para>
    /// </summary>
    internal static IReadOnlyDictionary<int, double> Place(
        ReaderCohortIndex index, IReadOnlyCollection<long> readIds, int topCohorts)
    {
        var scores = new double[index.CohortCount];
        var total = Math.Max(1, index.TotalReaders);

        foreach (var id in readIds)
        {
            if (!index.TryGetSlot(id, out var slot))
            {
                continue;
            }

            var completions = index.GlobalCompletionsAt(slot);
            if (completions <= 0)
            {
                continue;
            }

            var idf = Math.Log(Math.Max(1.0, total / (double)(1 + completions)));
            foreach (var entry in index.EntriesAt(slot))
            {
                var readers = index.CohortReaders[entry.Cohort];
                if (readers > 0)
                {
                    scores[entry.Cohort] += idf * (entry.Completions / (double)readers);
                }
            }
        }

        var order = Enumerable.Range(0, scores.Length)
            .Where(c => scores[c] > 0)
            .OrderByDescending(c => scores[c])
            .ThenBy(c => c)
            .Take(topCohorts)
            .ToArray();

        if (order.Length == 0)
        {
            return new Dictionary<int, double>();
        }

        // Plain proportions. This used to subtract the weakest cohort kept, on the theory that a
        // flat mix is the all-readers average under a different name, but the subtraction is a
        // distortion rather than a safeguard: it drives the fifth cohort to exactly zero and
        // sharpens whatever lead the first already had. Measured on a mixed reader it turned a
        // 1.8:1 affinity into a 2.5:1 mix. The cap at topCohorts is what keeps the mix from
        // flattening; nothing here needs to do it a second time.
        var affinity = order.Sum(c => scores[c]);
        var weights = new Dictionary<int, double>(order.Length);
        foreach (var c in order)
        {
            weights[c] = affinity > 0 ? scores[c] / affinity : 1.0 / order.Length;
        }

        return weights;
    }
}

/// <summary>One pick of the reader-cohort rail: the cohort it was drawn from and that cohort's completion rate for it.</summary>
public record CohortPick(long Id, int Cohort, double Share);

/// <summary>
/// One cohort the reader was placed in: its share of the mix, and the reader's finished series that
/// tie them to it, strongest first (MangaBaka ids).
/// </summary>
public record CohortGroup(int Cohort, double Weight, IReadOnlyList<long> Shared);

/// <summary>The rail's picks in draw order, with the cohorts they came from.</summary>
public record CohortDraw(IReadOnlyList<CohortPick> Picks, IReadOnlyList<CohortGroup> Groups);
