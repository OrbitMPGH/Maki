namespace Maki.Api.Services;

public class ReaderCohortService(
    IServiceScopeFactory scopeFactory, SeedWeightService seedWeights, ReaderCohortCache cohorts, ReaderCohortTuning tuning,
    IAppSettings settings, ILogger<ReaderCohortService> logger) {
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(30);
    private const int CacheSlots = 40;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<int, (Placement Placement, string InputKey, DateTime At)> _placements = [];
    private sealed record Placement(IReadOnlyDictionary<int, double> Weights, IReadOnlyCollection<long> ReadIds);
    public async Task<ReaderCohortHint?> GetHintAsync(ICurrentUser scope, long mangaBakaId, CancellationToken ct = default) {
        if (!await EnabledAsync(ct)) return null;
        var index = await cohorts.GetAsync(ct);
        if (index is null || !index.TryGetSlot(mangaBakaId, out var slot)) return null;
        // The comparison is against the SAME population, not against the catalogue rating shown
        // beside it. MangaBaka's aggregate averages several metadata providers; these readers are
        // one crowd on one site. A gap between those two says something about the two sources, not
        // about this reader, and would fire the hint constantly for the wrong reason.
        if (index.GlobalMeanAt(slot) is not { } baseline) return null;
        var weights = (await PlaceAsync(scope, index, ct)).Weights;
        if (weights.Count == 0) return null;
        double numerator = 0, denominator = 0;
        var raters = 0;
        foreach (var entry in index.EntriesAt(slot)) {
            if (entry.Mean is not { } mean || entry.Raters <= 0 || !weights.TryGetValue(entry.Cohort, out var weight)) continue;
            // Weighted by how many of that cohort actually rated it as well as by how well the
            // reader matches it, so a cohort that barely scored the series cannot outvote one that
            // did.
            numerator += weight * entry.Raters * mean;
            denominator += weight * entry.Raters;
            raters += entry.Raters;
        }
        if (denominator <= 0 || raters < tuning.MinRaters) return null;
        var score = numerator / denominator;
        return Math.Abs(score - baseline) < tuning.MinDivergence
            ? null
            : new ReaderCohortHint(Math.Round(score, 1), Math.Round(baseline, 1), raters);
    }

    public virtual async Task<IReadOnlyList<long>> GetCandidatesAsync(ICurrentUser scope, IReadOnlySet<long> owned, Func<long, bool>? accept, int limit, CancellationToken ct = default) =>
        (await GetDrawAsync(scope, owned, accept, limit, onlyCohort: null, ct))?.Picks.Select(p => p.Id).ToList() ?? [];
    public virtual async Task<CohortDraw?> GetDrawAsync(
        ICurrentUser scope, IReadOnlySet<long> owned, Func<long, bool>? accept, int limit, int? onlyCohort,
        CancellationToken ct = default) {
        if (!await EnabledAsync(ct)) return null;
        var index = await cohorts.GetAsync(ct);
        if (index is null) return null;
        var placement = await PlaceAsync(scope, index, ct);
        if (placement.Weights.Count == 0) return null;
        var groups = Groups(index, placement.ReadIds, placement.Weights);
        IReadOnlyDictionary<int, double> weights = placement.Weights;
        if (onlyCohort is { } only) {
            if (!weights.ContainsKey(only)) return null;
            weights = new Dictionary<int, double> { [only] = 1.0 };
        }
        var picks = RankPicks(index, weights, owned, accept, Math.Min(limit, tuning.MaxCandidates), tuning.PopularityDamping);
        return new CohortDraw(picks, groups);
    }

    internal static IReadOnlyList<CohortGroup> Groups(ReaderCohortIndex index, IReadOnlyCollection<long> readIds, IReadOnlyDictionary<int, double> weights) {
        var shared = weights.Keys.ToDictionary(c => c, _ => new List<(long Id, double Score)>());
        var total = Math.Max(1, index.TotalReaders);
        foreach (var id in readIds) {
            if (!index.TryGetSlot(id, out var slot)) continue;
            var completions = index.GlobalCompletionsAt(slot);
            if (completions <= 0) continue;
            var idf = Math.Log(Math.Max(1.0, total / (double)(1 + completions)));
            var best = -1;
            var bestScore = 0.0;
            foreach (var entry in index.EntriesAt(slot)) {
                var readers = index.CohortReaders[entry.Cohort];
                if (readers <= 0 || !weights.ContainsKey(entry.Cohort)) continue;
                var score = idf * (entry.Completions / (double)readers);
                if (score > bestScore || (score == bestScore && score > 0 && entry.Cohort < best)) {
                    best = entry.Cohort;
                    bestScore = score;
                }
            }
            if (best >= 0 && bestScore > 0) shared[best].Add((id, bestScore));
        }
        return weights.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
            .Select(kv => new CohortGroup(kv.Key, kv.Value, shared[kv.Key].OrderByDescending(x => x.Score).ThenBy(x => x.Id).Select(x => x.Id).ToList()))
            .ToList();
    }

    internal static IReadOnlyList<long> Rank(
        ReaderCohortIndex index, IReadOnlyDictionary<int, double> weights, IReadOnlySet<long> owned, Func<long, bool>? accept,
        int limit, double damping) =>
        RankPicks(index, weights, owned, accept, limit, damping).Select(p => p.Id).ToList();
    internal static IReadOnlyList<CohortPick> RankPicks(
        ReaderCohortIndex index, IReadOnlyDictionary<int, double> weights, IReadOnlySet<long> owned, Func<long, bool>? accept,
        int limit, double damping) {
        if (limit <= 0 || weights.Count == 0) return [];
        var lists = new Dictionary<int, List<(long Id, double Value, double Share)>>(weights.Count);
        foreach (var cohort in weights.Keys) lists[cohort] = [];
        // One pass over the whole structure rather than a lookup per candidate per cohort: the
        // index is item-major, so this walks it in slot order and touches each row once.
        index.ForEachEntry((slot, entry) => {
            if (!lists.TryGetValue(entry.Cohort, out var list) || entry.Completions <= 0) return;
            var id = index.IdAt(slot);
            if (owned.Contains(id)) return;
            var globalRate = index.GlobalRateAt(slot);
            if (globalRate <= 0) {
                // No all-readers row means no denominator, and a lift with no denominator is just
                // the cohort's own popularity again.
                return;
            }
            var readers = index.CohortReaders[entry.Cohort];
            if (readers <= 0) return;
            var rate = entry.Completions / (double)readers;
            list.Add((id, damping <= 0 ? rate : rate / Math.Pow(globalRate, damping), rate));
        });
        // Ordered by cohort id so the draw below breaks ties the same way on every request.
        var draw = new List<(int Cohort, List<(long Id, double Value, double Share)> Items, double Weight)>(lists.Count);
        foreach (var (cohort, list) in lists.OrderBy(kv => kv.Key)) {
            if (list.Count == 0) continue;
            list.Sort(static (a, b) => a.Value == b.Value ? a.Id.CompareTo(b.Id) : b.Value.CompareTo(a.Value));
            draw.Add((cohort, list, weights[cohort]));
        }
        return Draw(draw, accept, limit);
    }

    private static List<CohortPick> Draw(
        List<(int Cohort, List<(long Id, double Value, double Share)> Items, double Weight)> draw, Func<long, bool>? accept,
        int limit) {
        var picked = new List<CohortPick>(limit);
        if (draw.Count == 0) return picked;
        var cursors = new int[draw.Count];
        var credit = new double[draw.Count];
        var seen = new HashSet<long>(limit);
        while (picked.Count < limit) {
            var best = -1;
            for (var i = 0; i < draw.Count; i++) {
                if (cursors[i] >= draw[i].Items.Count) continue;
                credit[i] += draw[i].Weight;
                if (best < 0 || credit[i] > credit[best]) best = i;
            }
            if (best < 0) break; // every cohort is out of candidates
            credit[best] -= 1.0;
            var items = draw[best].Items;
            while (cursors[best] < items.Count) {
                var item = items[cursors[best]++];
                if (!seen.Add(item.Id) || !(accept?.Invoke(item.Id) ?? true)) continue;
                picked.Add(new CohortPick(item.Id, draw[best].Cohort, item.Share));
                break;
            }
        }
        return picked;
    }

    private async Task<bool> EnabledAsync(CancellationToken ct) =>
        !string.Equals(await settings.GetAsync(SettingKeys.RecommendationsReaderCohorts, ct), "false", StringComparison.OrdinalIgnoreCase);
    private async Task<Placement> PlaceAsync(ICurrentUser scope, ReaderCohortIndex index, CancellationToken ct) {
        var readIds = await ReadPopulationAsync(scope, ct);
        var inputKey = PlacementKey(scope.AllRootFolders, scope.RootFolderIds, index.GeneratedAt, readIds);
        await _lock.WaitAsync(ct);
        try {
            // Keyed on the read set and on the artifact's stamp as well as on age, so finishing
            // something, or installing a new cohort file, places again rather than waiting out the
            // half hour.
            if (_placements.TryGetValue(scope.UserId, out var cached) && cached.InputKey == inputKey
                && DateTime.UtcNow - cached.At < CacheFor)
                return cached.Placement;
            var weights = Place(index, readIds, tuning.TopCohorts);
            var placement = new Placement(weights, readIds);
            _placements[scope.UserId] = (placement, inputKey, DateTime.UtcNow);
            while (_placements.Count > CacheSlots) _placements.Remove(_placements.MinBy(kv => kv.Value.At).Key);
            logger.LogDebug(
                "Placed user {User} across {Cohorts} cohorts from {Read} finished series",
                scope.UserId, weights.Count, readIds.Count);
            return placement;
        } finally { _lock.Release(); }
    }

    internal static string PlacementKey(bool allRootFolders, IEnumerable<int> rootFolderIds, DateTime? artifactStamp, IEnumerable<long> readIds) =>
        $"{artifactStamp?.Ticks}:{allRootFolders}:{string.Join(',', rootFolderIds.Order())}:{string.Join(',', readIds.Order())}";
    private async Task<IReadOnlyCollection<long>> ReadPopulationAsync(ICurrentUser scope, CancellationToken ct) {
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        // A singleton opening its own scope gets an unrestricted DataScope, which would place the
        // reader using root folders they were never granted.
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var snapshot = await seedWeights.SnapshotAsync(db, scope, ct);
        if (snapshot.Effective.LibraryIds.Count == 0) return [];
        // The raw read set, not the weights: a series whose reading implies a neutral weight was
        // still read, and it still says which cohorts this reader belongs with. Ignored sources are
        // dropped here rather than in the snapshot's own read: placement is automatic seeding, and
        // a source the reader excluded should not decide which cohorts they belong with.
        var eligible = snapshot.Effective.EligibleIds.ToHashSet();
        var effectiveSignals = snapshot.EffectiveSignals ?? snapshot.Signals;
        return effectiveSignals.Keys.Where(eligible.Contains).ToList();
    }

    internal static IReadOnlyDictionary<int, double> Place(ReaderCohortIndex index, IReadOnlyCollection<long> readIds, int topCohorts) {
        var scores = new double[index.CohortCount];
        var total = Math.Max(1, index.TotalReaders);
        foreach (var id in readIds) {
            if (!index.TryGetSlot(id, out var slot)) continue;
            var completions = index.GlobalCompletionsAt(slot);
            if (completions <= 0) continue;
            var idf = Math.Log(Math.Max(1.0, total / (double)(1 + completions)));
            foreach (var entry in index.EntriesAt(slot)) {
                var readers = index.CohortReaders[entry.Cohort];
                if (readers > 0) scores[entry.Cohort] += idf * (entry.Completions / (double)readers);
            }
        }
        var order = Enumerable.Range(0, scores.Length).Where(c => scores[c] > 0).OrderByDescending(c => scores[c]).ThenBy(c => c)
            .Take(topCohorts)
            .ToArray();
        if (order.Length == 0) return new Dictionary<int, double>();
        // Plain proportions. This used to subtract the weakest cohort kept, on the theory that a
        // flat mix is the all-readers average under a different name, but the subtraction is a
        // distortion rather than a safeguard: it drives the fifth cohort to exactly zero and
        // sharpens whatever lead the first already had. Measured on a mixed reader it turned a
        // 1.8:1 affinity into a 2.5:1 mix. The cap at topCohorts is what keeps the mix from
        // flattening; nothing here needs to do it a second time.
        var affinity = order.Sum(c => scores[c]);
        var weights = new Dictionary<int, double>(order.Length);
        foreach (var c in order) weights[c] = affinity > 0 ? scores[c] / affinity : 1.0 / order.Length;
        return weights;
    }
}

public record CohortPick(long Id, int Cohort, double Share);
public record CohortGroup(int Cohort, double Weight, IReadOnlyList<long> Shared);
public record CohortDraw(IReadOnlyList<CohortPick> Picks, IReadOnlyList<CohortGroup> Groups);
