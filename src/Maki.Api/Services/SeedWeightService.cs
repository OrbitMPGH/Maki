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
    private static readonly TimeSpan SnapshotCacheFor = TimeSpan.FromSeconds(60);
    private readonly object _inFlightLock = new();
    private readonly Dictionary<object, Task<SeedSnapshot>> _inFlight = [];
    internal Action? OnWaiterJoinedForTest { get; set; }
    public async Task<SeedWeights> BuildAsync(MakiDbContext db, ICurrentUser scope, CancellationToken ct = default)
        => (await SnapshotAsync(db, scope, ct)).Effective;
    public async Task<SeedSnapshot> SnapshotAsync(MakiDbContext db, ICurrentUser scope, CancellationToken ct = default) {
        if (cache is null) return await BuildSnapshotAsync(db, scope, ct);
        var versions = await RecommendationFeedbackService.VersionsAsync(db, scope.UserId, ct);
        var multiUser = await SingleUserMode.EnabledAccountsAsync(db, ct) > 1;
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
                        // Removed before the waiters are released, so one that retries after a
                        // cancelled leader starts its own build instead of finding this entry again.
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
                // Leader cancelled before finishing; retry on our own context.
            }
        }
    }

    private async Task<SeedSnapshot> BuildSnapshotAsync(MakiDbContext db, ICurrentUser scope, CancellationToken ct) {
        var multiUser = await SingleUserMode.EnabledAccountsAsync(db, ct) > 1;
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
        // Visibility first and ignoring second, because they answer different questions: an
        // over-ceiling or fully-incognito title is not the reader's evidence at all, while an
        // ignored one is evidence they asked the recommender to stop steering by. The profile
        // charts keep the second and drop the first.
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
        // Liked titles are mostly NOT library rows, which is the point of them: a rating can only
        // describe something already on the shelf. They join the effective seeds and nothing else —
        // not LibraryIds, which is the owned-candidate list, and not the observed population, which
        // describes the shelf. Ignoring a source still wins, so a reader can take one back.
        var liked = await RecommendationFeedbackService.LikedAsync(db, scope.UserId, ct);
        liked.ExceptWith(ignored);
        // The same argument, pulling the other way. A dislike is a whole-catalogue statement, so
        // most of these are not shelf rows either; a low rating can only ever be one.
        var disliked = await RecommendationFeedbackService.DislikedAsync(db, scope.UserId, ct);
        // Keep signals keyed by local SeriesId until visibility, Dropped status, and multi-user
        // personal interaction have been checked per copy; collapse to MangaBakaId afterwards.
        var signalsBySeries = await taste.ReadSignalsBySeriesAsync(db, scope.UserId, [.. observedRows.Select(r => r.SeriesId)], ct);
        var observedSignals = BehavioralTasteService.CollapseByMangaBakaId(observedRows.Select(r => (r.SeriesId, r.Id)), signalsBySeries);
        var avoided = new Dictionary<long, double>();
        foreach (var id in disliked.Except(ignored)) avoided[id] = 1.0;
        foreach (var r in effectiveRows) {
            var strength = r.Provisional is { } soFar
                ? ProvisionalRatingPolicy.AvoidStrength(soFar, ConfidenceOf(r, signalsBySeries))
                : RecommendationFeedbackPolicy.AvoidStrength(r.Rating ?? 0);
            // Max, not overwrite. Both actions say the same thing, so a title that is both thumbed
            // down and rated 4 is pushed by the stronger of the two rather than by whichever the
            // reader happened to do second.
            if (strength > 0) avoided[r.Id] = Math.Max(avoided.GetValueOrDefault(r.Id), strength);
        }
        // A low rating leaves the positive population entirely rather than being filtered out of
        // the weights afterwards. Behavioural and personal-add weighting both fill in rows that
        // carry no rating, so a row still present here would come back as a positive seed on read
        // depth alone, which is the opposite of what the reader said. A thumbs down on a shelf title
        // says exactly the same thing, so it leaves the same way rather than steering and being
        // subtracted at once.
        // A series marked Dropped also leaves the positive population (it only enters Avoided when
        // also rated <= 4 or thumbed down), beating a high rating, read depth, or a prior thumbs up.
        // On multi-user instances, a series another user added stays out of positive seeds until this
        // reader touches that copy (adds, reads, rates, or sets a reading status); single-user
        // instances stay unchanged. The observed half keeps all visible shelf rows because it
        // describes the shelf.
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
        var addWeighting = await settings.GetAsync(SettingKeys.RecommendationsPersonalAddWeighting, ct) != "false";
        var now = DateTime.UtcNow;
        var effectiveWeights = Weigh(positiveRows, signalsBySeries, effectiveSignals, behavioural, addWeighting, now);
        if (tuning.UnreadSeedScale != 1.0)
            foreach (var group in positiveRows.GroupBy(r => r.Id))
                if (group.All(r => r.Rating is null && r.Provisional is null)
                    && (!effectiveSignals.TryGetValue(group.Key, out var signal) || !signal.HasReading))
                    effectiveWeights[group.Key] = effectiveWeights.GetValueOrDefault(group.Key, 1) * tuning.UnreadSeedScale;
        var shelfIds = libraryIds.ToHashSet();
        var offShelf = tuning.OffShelfSeedScale;
        // A liked title the reader then rated 2 or marked Dropped is a contradiction they created,
        // and the shelf decision wins: it is the considered action, same argument as LikedWeight's own remarks.
        foreach (var id in liked.Where(id => !avoided.ContainsKey(id) && !droppedIds.Contains(id))) {
            if (!shelfIds.Contains(id) && offShelf != 1.0) {
                if (offShelf > 0) effectiveWeights[id] = RecommendationFeedbackPolicy.LikedWeight * offShelf;
                continue;
            }
            // Max, not overwrite: a liked title the reader also rated 10 keeps the rating's 2.0.
            effectiveWeights[id] = Math.Max(effectiveWeights.GetValueOrDefault(id, 1), RecommendationFeedbackPolicy.LikedWeight);
        }
        // Anime signals last, so every stronger kind of evidence is already in hand: a title on the
        // shelf, a thumbs up or down, and an ignored source all win over "the adaptation was good".
        var animeSeeds = new Dictionary<long, double>();
        IReadOnlySet<long> watchedAnime = new HashSet<long>();
        if (await AnimeSignalsEnabledAsync(db, scope.UserId, ct)) {
            var strength = await AnimeSignalStrengthAsync(db, scope.UserId, ct);
            // The reader's own evidence, which replaces an anime signal rather than adding to it.
            // Built from what this pass already has in hand; AnimeSignalsController asks the same
            // question with its own queries, against the same type, so the panel cannot describe a
            // rule the recommender is not applying.
            var precedence = new AnimeSignalPrecedence(libraryIds.ToHashSet(), liked.Concat(disliked).ToHashSet(), ignored);
            var animeRows = await db.AnimeSignals.AsNoTracking().Where(x => x.UserId == scope.UserId && x.MangaBakaId != null)
                .Select(
                x => new AnimeSignalRow(x.Service, x.AnimeId, x.MalAnimeId, x.Title, x.Score, x.Status, x.MangaBakaId, x.Format, x.StartDate, x.EndDate, x.Episodes, x.Progress))
                .ToListAsync(ct);
            // Grouped, never row by row. The raw rows hold one show once per tracker the reader
            // scrobbles to and one franchise once per season, so a per-row loop would read a single
            // opinion as several and let the best-liked season speak for a work the reader was
            // lukewarm on overall. One group is one manga, with the seasons' scores averaged.
            var groups = AnimeSignalGrouping.Group(animeRows).ToList();
            watchedAnime = AnimeSignalGrouping.WatchedManga(animeRows);
            // The ceiling applies to a matched manga exactly as it applies to a shelf row, and the
            // only place a matched row's rating lives is the dump: nothing here is on the shelf, so
            // there is no ContentRating column to read it off. One batched read for every matched
            // id rather than a point query per group.
            var withinCeiling = await WithinCeilingAsync(groups.Where(g => g.MangaBakaId is not null).Select(g => g.MangaBakaId!.Value).Distinct().ToList(), allowed, ct);
            foreach (var group in groups) {
                if (group.MangaBakaId is not { } id || precedence.Supersedes(id) ||
                    withinCeiling is not null && !withinCeiling.Contains(id))
                    continue;
                var avoid = AnimeSignalPolicy.AvoidStrengthOf(group.Status, group.Score, strength);
                if (avoid > 0) {
                    avoided[id] = Math.Max(avoided.GetValueOrDefault(id), avoid);
                    animeSeeds.Remove(id);
                    continue;
                }
                var weight = AnimeSignalPolicy.SeedWeightOf(group.Status, group.Score, strength) * offShelf;
                if (weight > 0 && !avoided.ContainsKey(id)) animeSeeds[id] = weight;
            }
            foreach (var (id, weight) in animeSeeds)
                effectiveWeights[id] = Math.Max(effectiveWeights.GetValueOrDefault(id, 0), weight);
        }
        var positiveIds = positiveRows.Select(r => r.Id).Distinct().ToList();
        return new SeedSnapshot(
            new SeedWeights(libraryIds, effectiveWeights,
                positiveIds
                    .Concat(liked.Where(id => !avoided.ContainsKey(id) && !droppedIds.Contains(id) && effectiveWeights.ContainsKey(id)))
                    // Seeds and nothing else, exactly like a liked title: not LibraryIds, which is
                    // the owned-candidate list, and not the observed population, which describes a
                    // shelf these are not on. Being a seed is also what keeps a matched title out of
                    // the recommender's own output, since it excludes everything it steered by.
                    .Concat(animeSeeds.Keys)
                    .Distinct().Order().ToList()),
            // The shelf half keeps its low-rated rows: it describes what the reader owns, and a
            // profile chart that dropped everything they disliked would describe a different shelf.
            new SeedWeights(libraryIds, Weigh(observedRows, signalsBySeries, observedSignals, behavioural, addWeighting, now), observedIds),
            observedSignals,
            avoided) {
            WatchedAnime = watchedAnime,
            EffectiveSignals = effectiveSignals,
            EffectiveSeriesIds = positiveRows.Select(r => r.SeriesId).ToHashSet(),
        };
    }

    private Dictionary<long, double> Weigh(
        IReadOnlyList<SeedRow> population, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries,
        IReadOnlyDictionary<long, SeriesReadSignal> collapsedSignals, bool behavioural, bool addWeighting, DateTime now) {
        var ids = population.Select(r => r.Id).ToHashSet();
        var seedWeights = new Dictionary<long, double>();
        foreach (var r in population.Where(r => r.Rating is >= 1 and <= 10)) seedWeights[r.Id] = r.Rating!.Value / 5.0;
        // At the shipped RatingBlendAlpha of 1 a rated seed keeps its rating weight untouched, so
        // this only ever fills in seeds the user never rated.
        if (behavioural)
            foreach (var (id, weight) in taste.Weights(collapsedSignals, ids))
                seedWeights[id] = seedWeights.TryGetValue(id, out var rated) ? TasteWeights.Blend(rated, weight, tuning) : weight;
        // A "so far" rating replaces the behavioural weight the way a final one does, at the reduced
        // strength ProvisionalRatingPolicy gives it. After the behavioural pass, so it overwrites
        // rather than being blended.
        foreach (var r in population.Where(r => r.Provisional is >= 1 and <= 10))
            seedWeights[r.Id] = ProvisionalRatingPolicy.Weight(r.Provisional!.Value, ConfidenceOf(r, signalsBySeries), tuning);
        if (addWeighting) {
            // A provisional 5 or above still takes the add weight when that is higher, so rating
            // something just added never makes it steer less than leaving it unrated. A low one is
            // treated like a low final rating and keeps its own weight.
            var ratedIds = population.Where(r => r.Rating is >= 1 and <= 10 || r.Provisional is >= 1 and < 5).Select(r => r.Id).ToHashSet();
            foreach (var r in population.Where(r => !ratedIds.Contains(r.Id) && r.AddedAt is not null)) {
                var added = RecommendationFeedbackPolicy.AddedWeight(r.AddedAt!.Value, now);
                seedWeights[r.Id] = Math.Max(seedWeights.GetValueOrDefault(r.Id, 1), added);
            }
        }
        return seedWeights;
    }

    private static bool TouchedByReader(SeedRow r, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries) =>
        r.AddedAt is not null || r.Rating is not null || r.Provisional is not null || r.HasPersonalStatus
        || signalsBySeries.ContainsKey(r.SeriesId);
    private static double ConfidenceOf(SeedRow r, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries) =>
        ProvisionalRatingPolicy.Confidence(signalsBySeries.TryGetValue(r.SeriesId, out var signal) ? signal.Completed : 0, r.TotalChapters, r.Completed);
    private sealed record SeedRow(
        int SeriesId, long Id, double? Rating, DateTime? AddedAt, double? Provisional = null, bool Completed = false,
        int? TotalChapters = null, ReadingStatus UserStatus = ReadingStatus.PlanToRead, bool HasPersonalStatus = false);
    private async Task<HashSet<long>?> WithinCeilingAsync(IReadOnlyList<long> ids, IReadOnlyList<string> allowed, CancellationToken ct) {
        if (catalogue is null || ids.Count == 0 || !await catalogue.IsAvailableAsync(ct)) return null;
        return (await catalogue.GetByIdsAsync(ids, allowed, ct))
            .Select(hit => long.TryParse(hit.ProviderId, out var id) ? id : -1)
            .Where(id => id > 0)
            .ToHashSet();
    }

    private async Task<bool> AnimeSignalsEnabledAsync(MakiDbContext db, int userId, CancellationToken ct) {
        if (await settings.GetAsync(SettingKeys.RecommendationsAnimeSignals, ct) == "false") return false;
        return await db.UserSettings.AsNoTracking()
            .Where(x => x.UserId == userId && x.Key == SettingKeys.RecommendationsAnimeSignalsEnabled)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(ct) == "true";
    }

    private async Task<AnimeSignalStrength> AnimeSignalStrengthAsync(MakiDbContext db, int userId, CancellationToken ct) =>
        AnimeSignalPolicy.ParseStrength(
        await db.UserSettings.AsNoTracking().Where(x => x.UserId == userId && x.Key == SettingKeys.RecommendationsAnimeSignalsStrength).Select(x => x.Value).FirstOrDefaultAsync(ct));
    private async Task<bool> TasteWeightingEnabledAsync(CancellationToken ct) {
        if (tuning.IsUniform) return false;
        var value = await settings.GetAsync(SettingKeys.RecommendationsTasteWeighting, ct);
        return !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
