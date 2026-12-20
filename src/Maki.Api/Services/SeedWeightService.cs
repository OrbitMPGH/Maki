namespace Maki.Api.Services;

public record SeedWeights(IReadOnlyList<long> LibraryIds, IReadOnlyDictionary<long, double> Weights, IReadOnlyList<long> EligibleIds);

public record SeedSnapshot(
    SeedWeights Effective, SeedWeights Observed, IReadOnlyDictionary<long, SeriesReadSignal> Signals,
    IReadOnlyDictionary<long, double> Avoided) {
    public IReadOnlySet<long> WatchedAnime { get; init; } = new HashSet<long>();
    public IReadOnlyDictionary<long, SeriesReadSignal>? EffectiveSignals { get; init; }
    public IReadOnlySet<int>? EffectiveSeriesIds { get; init; }
    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{string.Join(',', Observed.LibraryIds)}|{string.Join(',', Observed.EligibleIds)}" + $"|{string.Join(',', Effective.EligibleIds)}" + $"|{string.Join(',', Effective.Weights.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:F4}"))}" + $"|{string.Join(',', Observed.Weights.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:F4}"))}" + $"|{string.Join(',', Signals.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value.Completed}/{x.Value.Seconds}/{x.Value.LastReadAt?.Ticks}/{(x.Value.StatusCompleted ? 1 : 0)}/{x.Value.KnownChapters}"))}" + $"|{string.Join(',', (EffectiveSignals ?? Signals).OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value.Completed}/{x.Value.Seconds}/{x.Value.LastReadAt?.Ticks}/{(x.Value.StatusCompleted ? 1 : 0)}/{x.Value.KnownChapters}"))}" + $"|{string.Join(',', Avoided.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:F4}"))}")))[..32];
}

public class SeedWeightService(BehavioralTasteService taste, TasteTuning tuning, IAppSettings settings,
    MangaBakaLocalStore? catalogue = null, IMemoryCache? cache = null) {
    static readonly TimeSpan SnapshotCacheFor = Secs(60);
    readonly object _inFlightLock = new();
    readonly Dictionary<object, Task<SeedSnapshot>> _inFlight = [];
    internal Action? OnWaiterJoinedForTest { get; set; }
    public async Task<SeedWeights> BuildAsync(MakiDbContext db, ICurrentUser scope, CancellationToken ct = default)
        => (await SnapshotAsync(db, scope, ct)).Effective;
    public async Task<SeedSnapshot> SnapshotAsync(MakiDbContext db, ICurrentUser scope, CancellationToken ct = default) {
        if (cache is null) return await BuildSnapshotAsync(db, scope, ct);
        var versions = await RecommendationFeedbackService.VersionsAsync(db, scope.UserId, ct);
        var multiUser = await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(db, ct) > 1;
        var library = await db.Series.Where(s => s.MangaBakaId != null).GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), MaxId = g.Max(s => s.Id) })
            .FirstOrDefaultAsync(ct);
        object key = (Kind: "seed-snapshot", scope.UserId, scope.AllRootFolders,
            Folders: string.Join(',', scope.RootFolderIds.Order()), scope.MaxContentRating,
            versions.FeedbackRevision, versions.SignalRevision, library?.Count, library?.MaxId,
            StatsEventService.VisibilityVersion, multiUser);
        while (true) {
            if (cache.TryGetValue(key, out SeedSnapshot? hit) && hit is not null) return hit;
            TaskCompletionSource<SeedSnapshot>? owned = null;
            Task<SeedSnapshot> inFlight;
            lock (_inFlightLock) {
                if (cache.TryGetValue(key, out hit) && hit is not null) return hit;
                if (!_inFlight.TryGetValue(key, out inFlight!)) {
                    owned = new TaskCompletionSource<SeedSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                    inFlight = owned.Task;
                    _inFlight[key] = inFlight;
                } else OnWaiterJoinedForTest?.Invoke();
            }
            if (owned is not null)
                try {
                    SeedSnapshot snapshot;
                    try {
                        snapshot = await BuildSnapshotAsync(db, scope, ct);
                        cache.Set(key, snapshot, SnapshotCacheFor);
                    } finally {

                        lock (_inFlightLock)
                            if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, inFlight))
                                _inFlight.Remove(key);
                    }
                    owned.TrySetResult(snapshot);
                    return snapshot;
                } catch (OperationCanceledException ex) {
                    owned.TrySetCanceled(ex.CancellationToken.IsCancellationRequested ? ex.CancellationToken : ct);
                    throw;
                } catch (Exception ex) {
                    owned.TrySetException(ex);
                    throw;
                }
            try { return await inFlight.WaitAsync(ct); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {

            }
        }
    }

    async Task<SeedSnapshot> BuildSnapshotAsync(MakiDbContext db, ICurrentUser scope, CancellationToken ct) {
        var multiUser = await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(db, ct) > 1;
        var rows = await db.Series.Where(s => s.MangaBakaId != null)
            .Select(
        s => new { SeriesId = s.Id, Id = (long)s.MangaBakaId!.Value, s.Incognito, s.ContentRating, UserState = db.UserSeriesStates.Where(u => u.SeriesId == s.Id).Select(u => new { u.Rating, u.ProvisionalRating, u.AddedToLibraryAtUtc, u.Status, u.StatusChangedAt, }).FirstOrDefault(), s.Status, s.TotalChapters})
            .OrderBy(r => r.Id)
            .ThenBy(r => r.SeriesId)
            .ToListAsync(ct);
        var libraryIds = rows.Select(r => r.Id).Distinct().ToList();
        var ignored = (await db.RecommendationSignalOverrides.AsNoTracking().Where(x => x.UserId == scope.UserId && x.IgnoreAsSeed)
            .Select(x => x.ProviderId).ToListAsync(ct)).ToHashSet();
        var allowed = ContentRating.Allowed(scope.MaxContentRating);

        var observedRows = rows
            .Where(r => r.Incognito != IncognitoMode.Full && (r.ContentRating is null || allowed.Contains(r.ContentRating)))
            .Select(
        r => new SeedRow(
            r.SeriesId, r.Id, r.UserState?.Rating, r.UserState?.AddedToLibraryAtUtc,
            r.UserState?.Rating is null ? r.UserState?.ProvisionalRating : null, r.Status == SeriesStatus.Completed,
            r.TotalChapters, r.UserState?.Status ?? ReadingStatus.PlanToRead,
            r.UserState is not null && (r.UserState.Status != ReadingStatus.PlanToRead || r.UserState.StatusChangedAt is not null)))
            .ToList();
        var effectiveRows = observedRows.Where(r => !ignored.Contains(r.Id)).ToList();
        var observedIds = observedRows.Select(r => r.Id).Distinct().ToList();

        var liked = await RecommendationFeedbackService.LikedAsync(db, scope.UserId, ct);
        liked.ExceptWith(ignored);

        var disliked = await RecommendationFeedbackService.DislikedAsync(db, scope.UserId, ct);

        var signalsBySeries = await taste.ReadSignalsBySeriesAsync(db, scope.UserId, [.. observedRows.Select(r => r.SeriesId)], ct);
        var observedSignals = BehavioralTasteService.CollapseByMangaBakaId(observedRows.Select(r => (r.SeriesId, r.Id)), signalsBySeries);
        Dictionary<long, double> avoided = [];
        foreach (var id in disliked.Except(ignored)) avoided[id] = 1.0;
        foreach (var r in effectiveRows) {
            var strength = r.Provisional is { } soFar
                ? ProvisionalRatingPolicy.AvoidStrength(soFar, ConfidenceOf(r, signalsBySeries))
                : RecommendationFeedbackPolicy.AvoidStrength(r.Rating ?? 0);

            if (strength > 0) avoided[r.Id] = Max(avoided.GetValueOrDefault(r.Id), strength);
        }

        var positiveRows = effectiveRows
            .Where(r => !avoided.ContainsKey(r.Id) && r.UserStatus != ReadingStatus.Dropped
                && (!multiUser || TouchedByReader(r, signalsBySeries)))
            .ToList();
        var positiveIdSet = positiveRows.Select(r => r.Id).ToHashSet();
        var droppedIds = effectiveRows.Where(r => r.UserStatus == ReadingStatus.Dropped && !positiveIdSet.Contains(r.Id))
            .Select(r => r.Id)
            .ToHashSet();
        var effectiveSignals = BehavioralTasteService.CollapseByMangaBakaId(positiveRows.Select(r => (r.SeriesId, r.Id)), signalsBySeries);
        var behavioural = await TasteWeightingEnabledAsync(ct);
        var addWeighting = await settings.GetAsync(RecommendationsPersonalAddWeighting, ct) != "false";
        var now = UtcNow;
        var effectiveWeights = Weigh(positiveRows, signalsBySeries, effectiveSignals, behavioural, addWeighting, now);
        if (tuning.UnreadSeedScale != 1.0)
            foreach (var group in positiveRows.GroupBy(r => r.Id))
                if (group.All(r => r.Rating is null && r.Provisional is null)
                    && (!effectiveSignals.TryGetValue(group.Key, out var signal) || !signal.HasReading))
                    effectiveWeights[group.Key] = effectiveWeights.GetValueOrDefault(group.Key, 1) * tuning.UnreadSeedScale;
        var shelfIds = libraryIds.ToHashSet();
        var offShelf = tuning.OffShelfSeedScale;

        foreach (var id in liked.Where(id => !avoided.ContainsKey(id) && !droppedIds.Contains(id))) {
            if (!shelfIds.Contains(id) && offShelf != 1.0) {
                if (offShelf > 0) effectiveWeights[id] = RecommendationFeedbackPolicy.LikedWeight * offShelf;
                continue;
            }

            effectiveWeights[id] = Max(effectiveWeights.GetValueOrDefault(id, 1), RecommendationFeedbackPolicy.LikedWeight);
        }

        Dictionary<long, double> animeSeeds = [];
        IReadOnlySet<long> watchedAnime = new HashSet<long>();
        if (await AnimeSignalsEnabledAsync(db, scope.UserId, ct)) {
            var strength = await AnimeSignalStrengthAsync(db, scope.UserId, ct);

            var precedence = new AnimeSignalPrecedence(libraryIds.ToHashSet(), liked.Concat(disliked).ToHashSet(), ignored);
            var animeRows = await db.AnimeSignals.AsNoTracking().Where(x => x.UserId == scope.UserId && x.MangaBakaId != null)
                .Select(
                x => new AnimeSignalRow(x.Service, x.AnimeId, x.MalAnimeId, x.Title, x.Score, x.Status, x.MangaBakaId, x.Format, x.StartDate, x.EndDate, x.Episodes, x.Progress))
                .ToListAsync(ct);

            var groups = AnimeSignalGrouping.Group(animeRows).ToList();
            watchedAnime = AnimeSignalGrouping.WatchedManga(animeRows);

            var withinCeiling = await WithinCeilingAsync(groups.Where(g => g.MangaBakaId is not null).Select(g => g.MangaBakaId!.Value).Distinct().ToList(), allowed, ct);
            foreach (var group in groups) {
                if (group.MangaBakaId is not { } id || precedence.Supersedes(id) ||
                    withinCeiling is not null && !withinCeiling.Contains(id))
                    continue;
                var avoid = AnimeSignalPolicy.AvoidStrengthOf(group.Status, group.Score, strength);
                if (avoid > 0) {
                    avoided[id] = Max(avoided.GetValueOrDefault(id), avoid);
                    animeSeeds.Remove(id);
                    continue;
                }
                var weight = AnimeSignalPolicy.SeedWeightOf(group.Status, group.Score, strength) * offShelf;
                if (weight > 0 && !avoided.ContainsKey(id)) animeSeeds[id] = weight;
            }
            foreach (var (id, weight) in animeSeeds)
                effectiveWeights[id] = Max(effectiveWeights.GetValueOrDefault(id, 0), weight);
        }
        var positiveIds = positiveRows.Select(r => r.Id).Distinct().ToList();
        return new SeedSnapshot(
            new SeedWeights(libraryIds, effectiveWeights,
                positiveIds
                    .Concat(liked.Where(id => !avoided.ContainsKey(id) && !droppedIds.Contains(id) && effectiveWeights.ContainsKey(id)))

                    .Concat(animeSeeds.Keys)
                    .Distinct().Order().ToList()),

            new SeedWeights(libraryIds, Weigh(observedRows, signalsBySeries, observedSignals, behavioural, addWeighting, now), observedIds),
            observedSignals,
            avoided) {
            WatchedAnime = watchedAnime,
            EffectiveSignals = effectiveSignals,
            EffectiveSeriesIds = positiveRows.Select(r => r.SeriesId).ToHashSet(),
        };
    }

    Dictionary<long, double> Weigh(
        IReadOnlyList<SeedRow> population, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries,
        IReadOnlyDictionary<long, SeriesReadSignal> collapsedSignals, bool behavioural, bool addWeighting, DateTime now) {
        var ids = population.Select(r => r.Id).ToHashSet();
        Dictionary<long, double> seedWeights = [];
        foreach (var r in population.Where(r => r.Rating is >= 1 and <= 10)) seedWeights[r.Id] = r.Rating!.Value / 5.0;

        if (behavioural)
            foreach (var (id, weight) in taste.Weights(collapsedSignals, ids))
                seedWeights[id] = seedWeights.TryGetValue(id, out var rated) ? TasteWeights.Blend(rated, weight, tuning) : weight;

        foreach (var r in population.Where(r => r.Provisional is >= 1 and <= 10))
            seedWeights[r.Id] = ProvisionalRatingPolicy.Weight(r.Provisional!.Value, ConfidenceOf(r, signalsBySeries), tuning);
        if (addWeighting) {

            var ratedIds = population.Where(r => r.Rating is >= 1 and <= 10 || r.Provisional is >= 1 and < 5).Select(r => r.Id).ToHashSet();
            foreach (var r in population.Where(r => !ratedIds.Contains(r.Id) && r.AddedAt is not null)) {
                var added = RecommendationFeedbackPolicy.AddedWeight(r.AddedAt!.Value, now);
                seedWeights[r.Id] = Max(seedWeights.GetValueOrDefault(r.Id, 1), added);
            }
        }
        return seedWeights;
    }

    static bool TouchedByReader(SeedRow r, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries) =>
        r.AddedAt is not null || r.Rating is not null || r.Provisional is not null || r.HasPersonalStatus
        || signalsBySeries.ContainsKey(r.SeriesId);
    static double ConfidenceOf(SeedRow r, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries) =>
        ProvisionalRatingPolicy.Confidence(signalsBySeries.TryGetValue(r.SeriesId, out var signal) ? signal.Completed : 0, r.TotalChapters, r.Completed);
    record SeedRow(
        int SeriesId, long Id, double? Rating, DateTime? AddedAt, double? Provisional = null, bool Completed = false,
        int? TotalChapters = null, ReadingStatus UserStatus = ReadingStatus.PlanToRead, bool HasPersonalStatus = false);
    async Task<HashSet<long>?> WithinCeilingAsync(IReadOnlyList<long> ids, IReadOnlyList<string> allowed, CancellationToken ct) {
        if (catalogue is null || ids.Count == 0 || !await catalogue.IsAvailableAsync(ct)) return null;
        return (await catalogue.GetByIdsAsync(ids, allowed, ct))
            .Select(hit => long.TryParse(hit.ProviderId, out var id) ? id : -1)
            .Where(id => id > 0)
            .ToHashSet();
    }

    async Task<bool> AnimeSignalsEnabledAsync(MakiDbContext db, int userId, CancellationToken ct) {
        if (await settings.GetAsync(RecommendationsAnimeSignals, ct) == "false") return false;
        return await db.UserSettings.AsNoTracking()
            .Where(x => x.UserId == userId && x.Key == RecommendationsAnimeSignalsEnabled)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(ct) == "true";
    }

    async Task<AnimeSignalStrength> AnimeSignalStrengthAsync(MakiDbContext db, int userId, CancellationToken ct) =>
        AnimeSignalPolicy.ParseStrength(
        await db.UserSettings.AsNoTracking().Where(x => x.UserId == userId && x.Key == RecommendationsAnimeSignalsStrength).Select(x => x.Value).FirstOrDefaultAsync(ct));
    async Task<bool> TasteWeightingEnabledAsync(CancellationToken ct) {
        if (tuning.IsUniform) return false;
        var value = await settings.GetAsync(RecommendationsTasteWeighting, ct);
        return !EqI(value, "false");
    }
}
