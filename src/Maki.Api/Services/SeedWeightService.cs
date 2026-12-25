using Maki.Api.Auth;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;
using System.Text;

namespace Maki.Api.Services;

/// <summary>
/// A user's library in the recommender's seed space, and how much each entry should steer it.
/// </summary>
/// <param name="LibraryIds">
/// Every MangaBaka id the caller's library maps to, ordered by id. Ordered because callers fold it
/// into a cache key, where row order arriving from SQLite would otherwise produce a different key
/// for an unchanged library.
/// </param>
/// <param name="Weights">
/// MangaBaka id -> seed weight, for the entries that carry one. A series rated 5 or better gets
/// <c>rating / 5.0</c> (10 → 2.0, 5 → 1.0 neutral); an unrated one gets whatever its reading
/// history implies, or no entry at all when there is no history to read. Anything absent is neutral
/// 1.0 by convention, so this is deliberately sparse rather than dense. A rating of 4 or under is
/// not a weak positive seed at all: it leaves this population and joins
/// <see cref="SeedSnapshot.Avoided"/>.
/// </param>
/// <param name="EligibleIds">
/// The subset of <paramref name="LibraryIds"/> this population may actually seed from, ordered the
/// same way. Full-incognito and over-ceiling titles are always out; whether ignored sources are out
/// depends on which half of a <see cref="SeedSnapshot"/> this is. Never the whole library: owned
/// titles stay excluded as candidates through <paramref name="LibraryIds"/>, which is a different
/// question and keeps its own list.
/// </param>
public record SeedWeights(IReadOnlyList<long> LibraryIds, IReadOnlyDictionary<long, double> Weights,
    IReadOnlyList<long> EligibleIds)
{
    /// <summary>
    /// The weights a whole-shelf request steers by, with recent reading counting for far more
    /// (<see cref="TasteWeights.ForShelf"/>). Null when behavioural weighting is off or for the observed
    /// half; <see cref="Weights"/> applies then. Rails with their own seeds and the Taste page's groups
    /// and charts keep <see cref="Weights"/>; its steering card and side lanes read this.
    /// </summary>
    public IReadOnlyDictionary<long, double>? ShelfWeights { get; init; }
}

/// <summary>
/// Both answers a library read can give, off one pass.
/// </summary>
/// <param name="Effective">
/// What the recommender steers with: ignored sources removed. The seeds, and what the Lab means by
/// "what recommendations use".
/// </param>
/// <param name="Observed">
/// What the shelf actually holds, ignored sources included. What the profile charts describe, so
/// excluding a source from recommendations does not rewrite the reading history that explains it.
/// </param>
/// <param name="Signals">
/// Read signals over <see cref="Observed"/>. Both halves weigh from this one read, and callers that
/// need the raw read population rather than the weights take it from here instead of querying again.
/// </param>
/// <param name="Avoided">
/// MangaBaka id -> avoidance strength in (0, 1]. Titles the reader thumbed down or rated at or
/// below <see cref="RecommendationFeedbackPolicy.AvoidRatingCeiling"/>. These are not seeds with a
/// negative weight: a negative weight in the centroid drags it to a point on the sphere that means
/// nothing. They are a separate channel the recommender subtracts with, so it is deliberately not
/// part of either <see cref="SeedWeights"/> population.
/// </param>
public record SeedSnapshot(
    SeedWeights Effective,
    SeedWeights Observed,
    IReadOnlyDictionary<long, SeriesReadSignal> Signals,
    IReadOnlyDictionary<long, double> Avoided)
{
    /// <summary>
    /// Manga whose anime the reader has started, scored or not
    /// (<see cref="AnimeSignalGrouping.WatchedManga"/>). Exposure rather than taste: it never seeds
    /// or avoids, and <see cref="RecommendationService"/> reads it only when
    /// <see cref="KnownTitleTuning"/> asks. Empty unless anime signals are on for the reader.
    /// </summary>
    public IReadOnlySet<long> WatchedAnime { get; init; } = new HashSet<long>();

    /// <summary>
    /// Every title the reader's tracker lists say they have started, finished or dropped, on the shelf
    /// or not. Recommendation pages leave them out like owned titles. Wider than what seeds: a dropped,
    /// ignored or disliked title is in here too. Empty unless they opted a tracker in.
    /// </summary>
    public IReadOnlySet<long> ReadElsewhere { get; init; } = new HashSet<long>();

    /// <summary>The last read of any seed, tracker lists included. Shelf weights count ages back from it.</summary>
    public DateTime? NewestRead { get; init; }

    /// <summary>What the reader owns or has read elsewhere, ordered by id. No page recommends these.</summary>
    public IReadOnlyList<long> KnownIds => ReadElsewhere.Count == 0
        ? Effective.LibraryIds
        : Effective.LibraryIds.Union(ReadElsewhere).Order().ToList();

    /// <summary>
    /// Read signals collapsed strictly over positive effective copies (excluding dropped or untouched
    /// duplicates). Null on hand-constructed snapshots, in which case callers fall back to
    /// <see cref="Signals"/>.
    /// </summary>
    public IReadOnlyDictionary<long, SeriesReadSignal>? EffectiveSignals { get; init; }

    /// <summary>
    /// Local <c>Series.Id</c> rows that survived into the positive effective population (excluding
    /// dropped, avoided, ignored, or untouched copies). Null on hand-constructed snapshots.
    /// </summary>
    public IReadOnlySet<int>? EffectiveSeriesIds { get; init; }

    /// <summary>
    /// A digest of every input behind this snapshot, for callers that key a cache on it.
    /// <para>
    /// Hashed rather than spelled out because the inputs are the whole library, its weights and its
    /// read counts: a literal key is hundreds of kilobytes on a large shelf, and a dictionary
    /// compares it in full on every lookup.
    /// </para>
    /// </summary>
    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{string.Join(',', Observed.LibraryIds)}|{string.Join(',', Observed.EligibleIds)}" +
        $"|{string.Join(',', Effective.EligibleIds)}" +
        $"|{string.Join(',', Effective.Weights.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:F4}"))}" +
        $"|{string.Join(',', Observed.Weights.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:F4}"))}" +
        $"|{string.Join(',', Signals.OrderBy(x => x.Key)
            .Select(x => $"{x.Key}={x.Value.Completed}/{x.Value.Seconds}/{x.Value.LastReadAt?.Ticks}/{(x.Value.StatusCompleted ? 1 : 0)}/{x.Value.KnownChapters}"))}" +
        $"|{string.Join(',', (EffectiveSignals ?? Signals).OrderBy(x => x.Key)
            .Select(x => $"{x.Key}={x.Value.Completed}/{x.Value.Seconds}/{x.Value.LastReadAt?.Ticks}/{(x.Value.StatusCompleted ? 1 : 0)}/{x.Value.KnownChapters}"))}" +
        $"|{string.Join(',', Avoided.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:F4}"))}" +
        $"|{string.Join(',', (Effective.ShelfWeights ?? Effective.Weights).OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:F4}"))}" +
        (ReadElsewhere.Count == 0 ? "" : $"|{string.Join(',', ReadElsewhere.Order())}|{NewestRead?.Ticks}"))))[..32];
}

/// <summary>
/// Builds the per-user seed weights the recommender steers with.
/// <para>
/// Extracted from <see cref="RecommendationService"/> rather than left inline because a second
/// caller now needs the identical number: the taste profile exists to explain the recommender, and
/// a profile computed from its own copy of this arithmetic would explain something else the first
/// time either side was tuned.
/// </para>
/// </summary>
/// <param name="catalogue">
/// The dump, for the one population whose content rating is not already on a library row: a manga
/// matched from an anime signal is usually not on the shelf at all, so its rating has to be read
/// from the catalogue before the ceiling can be applied to it. Optional because the seed builder
/// runs in tests and on instances with no dump, where there is nothing to read and the anime rows
/// are left as they were.
/// </param>
public class SeedWeightService(BehavioralTasteService taste, TasteTuning tuning, IAppSettings settings,
    MangaBakaLocalStore? catalogue = null, IMemoryCache? cache = null)
{
    /// <summary>
    /// How long a built snapshot is reused. A Discover load asks for it from several rails at once,
    /// each a full library read. Feedback and ignore-as-seed writes are in the key through the
    /// revision counters, and adds and deletes through the library's count and highest id; a rating
    /// or a read waits out this window.
    /// </summary>
    private static readonly TimeSpan SnapshotCacheFor = TimeSpan.FromSeconds(60);

    private readonly object _inFlightLock = new();
    private readonly Dictionary<object, Task<SeedSnapshot>> _inFlight = [];

    /// <summary>Test hook: invoked when a concurrent caller joins an already in-flight snapshot build.</summary>
    internal Action? OnWaiterJoinedForTest { get; set; }

    /// <param name="db">
    /// The caller's context, already narrowed with <c>db.Scope.SetUser</c>. Passed in rather than
    /// resolved so the library is read once per request: both this and
    /// <see cref="BehavioralTasteService"/> read it, and a second context would read it twice.
    /// </param>
    public async Task<SeedWeights> BuildAsync(
        MakiDbContext db, ICurrentUser scope, CancellationToken ct = default)
        => (await SnapshotAsync(db, scope, ct)).Effective;

    /// <summary>
    /// Both populations and the reading behind them, off one library read.
    /// <para>
    /// The Taste page needs the observed shelf and the effective seeds side by side, and the cache
    /// key it stores them under needs the same numbers again. Building that from repeated
    /// <see cref="BuildAsync"/> calls reads the library, the overrides and the read counts once per
    /// call, on warm hits included, which costs more than the cache saves.
    /// </para>
    /// </summary>
    /// <param name="db">
    /// The caller's context, already narrowed with <c>db.Scope.SetUser</c>. Passed in rather than
    /// resolved so the library is read once per request: both this and
    /// <see cref="BehavioralTasteService"/> read it, and a second context would read it twice.
    /// </param>
    public async Task<SeedSnapshot> SnapshotAsync(
        MakiDbContext db, ICurrentUser scope, CancellationToken ct = default)
    {
        if (cache is null)
        {
            return await BuildSnapshotAsync(db, scope, ct);
        }

        var versions = await RecommendationFeedbackService.VersionsAsync(db, scope.UserId, ct);
        var multiUser = await SingleUserMode.EnabledAccountsAsync(db, ct) > 1;
        // With every folder allowed the visibility filter lets everything through, and without it the
        // (MangaBakaId) index answers; with it SQLite reads every series row, five times per Discover page.
        var library = await (db.Scope.AllRootFolders ? db.Series.IgnoreQueryFilters() : db.Series)
            .Where(s => s.MangaBakaId != null)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), MaxId = g.Max(s => s.Id) })
            .FirstOrDefaultAsync(ct);
        object key = (Kind: "seed-snapshot", scope.UserId, scope.AllRootFolders,
            Folders: string.Join(',', scope.RootFolderIds.Order()), scope.MaxContentRating,
            versions.FeedbackRevision, versions.SignalRevision, library?.Count, library?.MaxId,
            StatsEventService.VisibilityVersion, multiUser);

        while (true)
        {
            if (cache.TryGetValue(key, out SeedSnapshot? hit) && hit is not null)
            {
                return hit;
            }

            TaskCompletionSource<SeedSnapshot>? owned = null;
            Task<SeedSnapshot> inFlight;
            lock (_inFlightLock)
            {
                if (cache.TryGetValue(key, out hit) && hit is not null)
                {
                    return hit;
                }

                if (!_inFlight.TryGetValue(key, out inFlight!))
                {
                    owned = new TaskCompletionSource<SeedSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                    inFlight = owned.Task;
                    _inFlight[key] = inFlight;
                }
                else
                {
                    OnWaiterJoinedForTest?.Invoke();
                }
            }

            if (owned is not null)
            {
                try
                {
                    SeedSnapshot snapshot;
                    try
                    {
                        snapshot = await BuildSnapshotAsync(db, scope, ct);
                        cache.Set(key, snapshot, SnapshotCacheFor);
                    }
                    finally
                    {
                        // Removed before the waiters are released, so one that retries after a
                        // cancelled leader starts its own build instead of finding this entry again.
                        lock (_inFlightLock)
                        {
                            if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, inFlight))
                            {
                                _inFlight.Remove(key);
                            }
                        }
                    }

                    owned.TrySetResult(snapshot);
                    return snapshot;
                }
                catch (OperationCanceledException ex)
                {
                    owned.TrySetCanceled(ex.CancellationToken.IsCancellationRequested ? ex.CancellationToken : ct);
                    throw;
                }
                catch (Exception ex)
                {
                    owned.TrySetException(ex);
                    throw;
                }
            }

            try
            {
                return await inFlight.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Leader cancelled before finishing; retry on our own context.
            }
        }
    }

    private async Task<SeedSnapshot> BuildSnapshotAsync(
        MakiDbContext db, ICurrentUser scope, CancellationToken ct)
    {
        var multiUser = await SingleUserMode.EnabledAccountsAsync(db, ct) > 1;
        var rows = await db.Series
            .Where(s => s.MangaBakaId != null)
            .Select(s => new
            {
                SeriesId = s.Id,
                Id = (long)s.MangaBakaId!.Value,
                s.Incognito,
                s.ContentRating,
                s.Added,
                UserState = db.UserSeriesStates
                    .Where(u => u.SeriesId == s.Id)
                    .Select(u => new
                    {
                        u.Rating,
                        u.ProvisionalRating,
                        u.AddedToLibraryAtUtc,
                        u.Status,
                        u.StatusChangedAt,
                        u.StatusAuto,
                    })
                    .FirstOrDefault(),
                s.Status,
                s.TotalChapters,
                s.Year,
            })
            .OrderBy(r => r.Id)
            .ThenBy(r => r.SeriesId)
            .ToListAsync(ct);

        var libraryIds = rows.Select(r => r.Id).Distinct().ToList();
        var ignored = (await db.RecommendationSignalOverrides.AsNoTracking()
            .Where(x => x.UserId == scope.UserId && x.IgnoreAsSeed)
            .Select(x => x.ProviderId).ToListAsync(ct)).ToHashSet();
        var allowed = ContentRating.Allowed(scope.MaxContentRating);

        // Visibility first and ignoring second, because they answer different questions: an
        // over-ceiling or fully-incognito title is not the reader's evidence at all, while an
        // ignored one is evidence they asked the recommender to stop steering by. The profile
        // charts keep the second and drop the first.
        var observedRows = rows
            .Where(r => r.Incognito != IncognitoMode.Full &&
                (r.ContentRating is null || allowed.Contains(r.ContentRating)))
            .Select(r => new SeedRow(
                r.SeriesId,
                r.Id,
                r.UserState?.Rating,
                r.UserState?.AddedToLibraryAtUtc,
                r.Added,
                r.UserState?.Rating is null ? r.UserState?.ProvisionalRating : null,
                r.Status == SeriesStatus.Completed,
                r.TotalChapters,
                r.UserState?.Status ?? ReadingStatus.PlanToRead,
                r.UserState is not null &&
                    (r.UserState.Status != ReadingStatus.PlanToRead || r.UserState.StatusChangedAt is not null),
                r.Year,
                r.UserState is { StatusAuto: false } own ? own.StatusChangedAt : null))
            .ToList();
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

        var trackers = await TrackerEvidenceAsync(db, scope.UserId,
            rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.Min(r => r.Added)),
            rows.Where(r => r.UserState is { } state && (state.Rating is not null || state.ProvisionalRating is not null ||
                    state.Status != ReadingStatus.PlanToRead || state.StatusChangedAt is not null))
                .Select(r => r.Id).ToHashSet(), ct);

        // Keep signals keyed by local SeriesId until visibility, Dropped status, and multi-user
        // personal interaction have been checked per copy; collapse to MangaBakaId afterwards.
        var signalsBySeries = await taste.ReadSignalsBySeriesAsync(
            db, scope.UserId, [.. observedRows.Select(r => r.SeriesId)], ct);
        var observedSignals = BehavioralTasteService.CollapseByMangaBakaId(
            observedRows.Select(r => (r.SeriesId, r.Id)), signalsBySeries);

        // What the reader said in Maki comes first. Their list only fills in a score or a status they
        // never set here, and dates and chapters further down.
        var effectiveRows = observedRows.Where(r => !ignored.Contains(r.Id))
            .Select(r => trackers.Titles.TryGetValue(r.Id, out var title)
                ? WithTracker(r, title, liked.Contains(r.Id), signalsBySeries.ContainsKey(r.SeriesId))
                : r)
            .ToList();

        var avoided = new Dictionary<long, double>();
        foreach (var id in disliked.Except(ignored))
        {
            avoided[id] = 1.0;
        }

        foreach (var r in effectiveRows)
        {
            var strength = r.Provisional is { } soFar
                ? ProvisionalRatingPolicy.AvoidStrength(soFar, ConfidenceOf(r, signalsBySeries))
                : RecommendationFeedbackPolicy.AvoidStrength(r.Rating ?? 0);
            // Max, not overwrite. Both actions say the same thing, so a title that is both thumbed
            // down and rated 4 is pushed by the stronger of the two rather than by whichever the
            // reader happened to do second.
            if (strength > 0)
            {
                avoided[r.Id] = Math.Max(avoided.GetValueOrDefault(r.Id), strength);
            }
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
            .Where(r => !avoided.ContainsKey(r.Id)
                && r.UserStatus != ReadingStatus.Dropped
                && (!multiUser || TouchedByReader(r, signalsBySeries)
                    || (trackers.Titles.TryGetValue(r.Id, out var title) && title.Seeds)))
            .ToList();
        var positiveIdSet = positiveRows.Select(r => r.Id).ToHashSet();
        var droppedIds = effectiveRows
            .Where(r => r.UserStatus == ReadingStatus.Dropped && !positiveIdSet.Contains(r.Id))
            .Select(r => r.Id)
            .ToHashSet();
        var effectiveSignals = BehavioralTasteService.CollapseByMangaBakaId(
            positiveRows.Select(r => (r.SeriesId, r.Id)), signalsBySeries);
        foreach (var id in positiveIdSet)
        {
            if (trackers.Titles.TryGetValue(id, out var title) &&
                TrackerListPolicy.Merge(effectiveSignals.TryGetValue(id, out var own) ? own : null, title) is { } merged)
            {
                effectiveSignals[id] = merged;
            }
        }

        var behavioural = await TasteWeightingEnabledAsync(ct);
        var addWeighting =
            await settings.GetAsync(SettingKeys.RecommendationsPersonalAddWeighting, ct) != "false";
        var now = DateTime.UtcNow;

        var effectiveWeights = Weigh(positiveRows, signalsBySeries, effectiveSignals, behavioural, addWeighting, now);
        if (tuning.UnreadSeedScale != 1.0)
        {
            foreach (var group in positiveRows.GroupBy(r => r.Id))
            {
                if (group.All(r => r.Rating is null && r.Provisional is null)
                    && (!effectiveSignals.TryGetValue(group.Key, out var signal) || !signal.HasReading))
                {
                    effectiveWeights[group.Key] = effectiveWeights.GetValueOrDefault(group.Key, 1) * tuning.UnreadSeedScale;
                }
            }
        }

        var shelfIds = libraryIds.ToHashSet();
        var offShelf = tuning.OffShelfSeedScale;
        // A liked title the reader then rated 2 or marked Dropped is a contradiction they created,
        // and the shelf decision wins: it is the considered action, same argument as LikedWeight's own remarks.
        foreach (var id in liked.Where(id => !avoided.ContainsKey(id) && !droppedIds.Contains(id)))
        {
            if (!shelfIds.Contains(id) && offShelf != 1.0)
            {
                if (offShelf > 0)
                {
                    effectiveWeights[id] = RecommendationFeedbackPolicy.LikedWeight * offShelf;
                }

                continue;
            }

            // Max, not overwrite: a liked title the reader also rated 10 keeps the rating's 2.0.
            effectiveWeights[id] = Math.Max(
                effectiveWeights.GetValueOrDefault(id, 1), RecommendationFeedbackPolicy.LikedWeight);
        }

        var rated = positiveRows.Where(r => r.Rating is >= 1 and <= 10 || r.Provisional is >= 1 and <= 10)
            .Select(r => r.Id).ToHashSet();
        var released = positiveRows.Where(r => r.Year > 0).GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.Min(r => r.Year!.Value));
        var trackerSignals = await SeedFromTrackersAsync(
            trackers, shelfIds, liked, disliked, ignored, allowed, avoided, effectiveWeights, rated, released,
            effectiveSignals.Values.Count(s => s.LastReadAt is not null), now, ct);

        // Anime signals last, so every stronger kind of evidence is already in hand: a title on the
        // shelf, a thumbs up or down, and an ignored source all win over "the adaptation was good".
        var animeSeeds = new Dictionary<long, double>();
        IReadOnlySet<long> watchedAnime = new HashSet<long>();
        if (await AnimeSignalsEnabledAsync(db, scope.UserId, ct))
        {
            var strength = await AnimeSignalStrengthAsync(db, scope.UserId, ct);
            // The reader's own evidence, which replaces an anime signal rather than adding to it.
            // Built from what this pass already has in hand; AnimeSignalsController asks the same
            // question with its own queries, against the same type, so the panel cannot describe a
            // rule the recommender is not applying.
            var precedence = new AnimeSignalPrecedence(
                shelfIds, liked.Concat(disliked).ToHashSet(), ignored, trackers.Read);
            var animeRows = await db.AnimeSignals.AsNoTracking()
                .Where(x => x.UserId == scope.UserId && x.MangaBakaId != null)
                .Select(x => new AnimeSignalRow(
                    x.Service, x.AnimeId, x.MalAnimeId, x.Title, x.Score, x.Status, x.MangaBakaId,
                    x.Format, x.StartDate, x.EndDate, x.Episodes, x.Progress))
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
            var withinCeiling = await WithinCeilingAsync(
                groups.Where(g => g.MangaBakaId is not null).Select(g => g.MangaBakaId!.Value)
                    .Distinct().ToList(), allowed, ct);

            foreach (var group in groups)
            {
                if (group.MangaBakaId is not { } id || precedence.Supersedes(id) ||
                    withinCeiling is not null && !withinCeiling.ContainsKey(id))
                {
                    continue;
                }

                var avoid = AnimeSignalPolicy.AvoidStrengthOf(group.Status, group.Score, strength);
                if (avoid > 0)
                {
                    avoided[id] = Math.Max(avoided.GetValueOrDefault(id), avoid);
                    animeSeeds.Remove(id);
                    continue;
                }

                var weight = AnimeSignalPolicy.SeedWeightOf(group.Status, group.Score, strength) * offShelf;
                if (weight > 0 && !avoided.ContainsKey(id))
                {
                    animeSeeds[id] = weight;
                }
            }

            foreach (var (id, weight) in animeSeeds)
            {
                effectiveWeights[id] = Math.Max(effectiveWeights.GetValueOrDefault(id, 0), weight);
            }
        }

        // The last thing the reader did with each title they have not read a chapter of: added it (for an older or
        // shared one, the day anybody did), chose a status or got part of the way into a chapter. A rating or a
        // thumbs up is an opinion, so those titles do not fade.
        var unread = positiveRows
            .Where(r => !rated.Contains(r.Id) && !liked.Contains(r.Id)
                && !(effectiveSignals.TryGetValue(r.Id, out var signal) && signal.HasReading))
            .ToList();
        var opened = behavioural ? await OpenedAsync(db, scope.UserId, [.. unread.Select(r => r.SeriesId)], ct) : [];
        var waiting = unread.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.Max(r =>
        {
            // Read marks brought in all at once also set the series to Reading that day.
            var onlyBulk = opened.TryGetValue(r.SeriesId, out var at) && at is null;
            var chosen = onlyBulk && r.UserStatus == ReadingStatus.Reading ? null : r.StatusSetAt;
            return new[] { r.AddedAt ?? r.LibraryAdded, chosen, at }.Max()!.Value;
        }));

        Dictionary<long, double>? ShelfWeights(IReadOnlyDictionary<long, SeriesReadSignal> elsewhere)
        {
            if (!behavioural)
            {
                return null;
            }

            var newestRead = effectiveSignals.Values.Concat(elsewhere.Values).Max(s => s.LastReadAt);
            var today = DateOnly.FromDateTime(now);
            var weights = TasteWeights.FadeUnread(effectiveWeights, waiting, newestRead, today, tuning, released);
            return trackers.Titles.Count == 0
                ? TasteWeights.ForShelf(weights, effectiveSignals, today, tuning, rated, released: released)
                : WithTrackers(weights, effectiveSignals, elsewhere, positiveIdSet, rated, released, today);
        }

        var shelfWeights = ShelfWeights(trackerSignals);
        var trackerSeeds = TopTrackerSeeds(trackerSignals, shelfWeights ?? effectiveWeights, liked);
        if (trackerSeeds.Count < trackerSignals.Count)
        {
            foreach (var id in trackerSignals.Keys.Where(id => !trackerSeeds.ContainsKey(id)))
            {
                effectiveWeights.Remove(id);
            }

            // Again over the ones that stay, which share out the weight the rest would have taken.
            shelfWeights = ShelfWeights(trackerSeeds);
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
                    .Concat(trackerSeeds.Keys)
                    .Distinct().Order().ToList())
            {
                ShelfWeights = shelfWeights,
            },
            // The shelf half keeps its low-rated rows: it describes what the reader owns, and a
            // profile chart that dropped everything they disliked would describe a different shelf.
            new SeedWeights(libraryIds, Weigh(observedRows, signalsBySeries, observedSignals, behavioural, addWeighting, now), observedIds),
            observedSignals,
            avoided)
        {
            WatchedAnime = watchedAnime,
            ReadElsewhere = trackers.Read,
            NewestRead = effectiveSignals.Values.Concat(trackerSeeds.Values).Max(s => s.LastReadAt),
            EffectiveSignals = effectiveSignals,
            EffectiveSeriesIds = positiveRows.Select(r => r.SeriesId).ToHashSet(),
        };
    }

    /// <param name="Read">Every title on the lists, for keeping it off recommendation pages.</param>
    /// <param name="Titles">
    /// The part that is evidence: without the library titles whose entry only repeats what Maki sent.
    /// </param>
    private sealed record TrackerEvidence(IReadOnlySet<long> Read, IReadOnlyDictionary<long, TrackerTitle> Titles);

    /// <summary>
    /// The stored list of every tracker this reader opted in.
    /// <para>
    /// Maki writes to the same lists. An entry for a library title Maki has written to would come back dated
    /// the day Maki sent it, so marking an old series read would make it look like today's reading. Such
    /// an entry only counts when its day is before the series was added here, which Maki cannot have sent.
    /// </para>
    /// <para>
    /// A rating or a status sent on its own leaves no sync record, and moves the edit date an unfinished
    /// entry is dated by. So for a title rated or given a status here, that date does not count either.
    /// </para>
    /// </summary>
    /// <param name="judgedHere">Library titles the reader rated or gave a status in Maki.</param>
    private static async Task<TrackerEvidence> TrackerEvidenceAsync(
        MakiDbContext db, int userId, IReadOnlyDictionary<long, DateTime> libraryAdded, IReadOnlySet<long> judgedHere,
        CancellationToken ct)
    {
        var services = (await db.UserSettings.AsNoTracking()
                .Where(x => x.UserId == userId && x.Value == "true" &&
                    x.Key.StartsWith(SettingKeys.RecommendationsMangaListsSourcePrefix))
                .Select(x => x.Key).ToListAsync(ct))
            .Select(key => key[SettingKeys.RecommendationsMangaListsSourcePrefix.Length..]).ToList();
        var rows = services.Count == 0
            ? []
            : await db.MangaListSignals.AsNoTracking()
                .Where(x => x.UserId == userId && x.MangaBakaId != null && services.Contains(x.Service))
                .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return new TrackerEvidence(new HashSet<long>(), new Dictionary<long, TrackerTitle>());
        }

        var synced = (await db.SeriesScrobbleStates.AsNoTracking()
                .Where(x => x.UserId == userId && x.Pushed)
                .Join(db.Series.Where(s => s.MangaBakaId != null), x => x.SeriesId, s => s.Id,
                    (x, s) => new { x.Service, Id = (long)s.MangaBakaId!.Value })
                .ToListAsync(ct))
            .Select(x => (x.Service, x.Id)).ToHashSet();
        var syncedRemote = (await db.ScrobbleMappings.AsNoTracking()
                .Where(x => x.UserId == userId && x.RemoteId != "")
                .Join(db.ScrobbleSyncStates.Where(x => x.UserId == userId && x.Pushed),
                    x => new { x.KavitaSeriesId, x.Service }, x => new { x.KavitaSeriesId, x.Service },
                    (x, _) => new { x.Service, x.RemoteId })
                .ToListAsync(ct))
            .Select(x => (x.Service, x.RemoteId)).ToHashSet();

        var evidence = rows.Where(row =>
            !libraryAdded.TryGetValue(row.MangaBakaId!.Value, out var added) ||
            !(synced.Contains((row.Service, row.MangaBakaId.Value)) || syncedRemote.Contains((row.Service, row.RemoteId))) ||
            row.LastReadOn < DateOnly.FromDateTime(added)).ToList();
        foreach (var row in evidence.Where(row =>
                     row.Status is MangaListStatus.Reading or MangaListStatus.Paused &&
                     judgedHere.Contains(row.MangaBakaId!.Value) &&
                     row.LastReadOn >= DateOnly.FromDateTime(libraryAdded[row.MangaBakaId.Value])))
        {
            row.LastReadOn = null;
        }

        return new TrackerEvidence(rows.Select(r => r.MangaBakaId!.Value).ToHashSet(), TrackerListPolicy.Collapse(evidence));
    }

    private static SeedRow WithTracker(SeedRow row, TrackerTitle title, bool liked, bool readHere)
    {
        if (title.Dropped && !readHere && !row.HasPersonalStatus && !liked && row.Rating is null && row.Provisional is null)
        {
            row = row with { UserStatus = ReadingStatus.Dropped };
        }

        return row.Rating is null && row.Provisional is null && title.Score is { } score
               && !(liked && score <= RecommendationFeedbackPolicy.AvoidRatingCeiling)
            ? row with { Rating = score }
            : row;
    }

    /// <summary>
    /// Adds the titles only the tracker lists have: a low score to <paramref name="avoided"/>, the rest
    /// to <paramref name="weights"/> with its year to <paramref name="released"/>, and to <paramref name="rated"/>
    /// when a score or a thumbs up set it. Returns the read signal of each one that seeds.
    /// </summary>
    private async Task<Dictionary<long, SeriesReadSignal>> SeedFromTrackersAsync(
        TrackerEvidence trackers, IReadOnlySet<long> shelf, IReadOnlySet<long> liked, IReadOnlySet<long> disliked,
        IReadOnlySet<long> ignored, IReadOnlyList<string> allowed, Dictionary<long, double> avoided,
        Dictionary<long, double> weights, HashSet<long> rated, Dictionary<long, int> released, int datedOnShelf, DateTime now, CancellationToken ct)
    {
        var signals = new Dictionary<long, SeriesReadSignal>();
        var titles = trackers.Titles.Values
            .Where(t => !shelf.Contains(t.MangaBakaId) && !ignored.Contains(t.MangaBakaId) && !disliked.Contains(t.MangaBakaId))
            .ToList();
        if (titles.Count == 0 || tuning.OffShelfSeedScale <= 0)
        {
            return signals;
        }

        var withinCeiling = await WithinCeilingAsync(titles.Select(t => t.MangaBakaId).ToList(), allowed, ct);
        if (withinCeiling is not null)
        {
            titles.RemoveAll(t => !withinCeiling.ContainsKey(t.MangaBakaId));
            foreach (var (id, year) in withinCeiling.Where(x => x.Value > 0))
            {
                released[id] = year!.Value;
            }
        }

        var today = DateOnly.FromDateTime(now);
        var datedOnly = datedOnShelf + titles.Count(t => t.Seeds && t.LastReadOn is not null) >= TrackerListPolicy.EnoughDatedReads;
        foreach (var title in titles)
        {
            var id = title.MangaBakaId;
            var likedHere = liked.Contains(id);
            if (!likedHere && RecommendationFeedbackPolicy.AvoidStrength(title.Score ?? 0) is > 0 and var strength)
            {
                avoided[id] = strength;
            }
            else if ((likedHere || !datedOnly || title.LastReadOn is not null) &&
                     TrackerListPolicy.Merge(null, title) is { } signal)
            {
                var weight = tuning.OffShelfSeedScale * (title.Score is > RecommendationFeedbackPolicy.AvoidRatingCeiling and var score
                    ? score / 5.0
                    : TasteWeights.Weight(signal, today, tuning));
                weights[id] = likedHere ? Math.Max(weights.GetValueOrDefault(id), weight) : weight;
                signals[id] = signal;
                if (likedHere || title.Score is > RecommendationFeedbackPolicy.AvoidRatingCeiling)
                {
                    rated.Add(id);
                }
            }
        }

        return signals;
    }

    private Dictionary<long, double> WithTrackers(
        IReadOnlyDictionary<long, double> weights, IReadOnlyDictionary<long, SeriesReadSignal> shelfSignals,
        IReadOnlyDictionary<long, SeriesReadSignal> trackerSignals, IReadOnlySet<long> shelfSeeds,
        IReadOnlySet<long> rated, IReadOnlyDictionary<long, int> released, DateOnly today)
    {
        var signals = shelfSignals.Concat(trackerSignals).ToDictionary(x => x.Key, x => x.Value);
        double Total(IEnumerable<long> ids) => ids.Sum(id => weights.GetValueOrDefault(id, TasteWeights.Neutral));
        bool Read(long id) => signals.TryGetValue(id, out var signal) && signal.HasReading;
        var total = TasteWeights.ReadTotal(
            Total(shelfSignals.Keys.Where(Read)), Total(trackerSignals.Keys),
            Total(weights.Keys.Union(shelfSeeds).Where(id => !Read(id))), tuning);
        return TasteWeights.ForShelf(weights, signals, today, tuning, rated, total, tuning.ShelfMaxShare, released);
    }

    /// <summary>
    /// The tracker titles that steer the most, up to <see cref="TrackerListPolicy.MaxSeeds"/>. A thumbs up
    /// given in Maki always stays.
    /// </summary>
    private static Dictionary<long, SeriesReadSignal> TopTrackerSeeds(
        Dictionary<long, SeriesReadSignal> signals, IReadOnlyDictionary<long, double> weights, IReadOnlySet<long> liked) =>
        signals.Count <= TrackerListPolicy.MaxSeeds
            ? signals
            : signals.Where(x => liked.Contains(x.Key))
                .Concat(signals.Where(x => !liked.Contains(x.Key))
                    .OrderByDescending(x => weights.GetValueOrDefault(x.Key))
                    .ThenByDescending(x => x.Value.LastReadAt)
                    .ThenByDescending(x => x.Value.Completed)
                    .ThenBy(x => x.Key)
                    .Take(TrackerListPolicy.MaxSeeds))
                .ToDictionary(x => x.Key, x => x.Value);

    private Dictionary<long, double> Weigh(
        IReadOnlyList<SeedRow> population,
        IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries,
        IReadOnlyDictionary<long, SeriesReadSignal> collapsedSignals,
        bool behavioural,
        bool addWeighting,
        DateTime now)
    {
        var ids = population.Select(r => r.Id).ToHashSet();
        var seedWeights = new Dictionary<long, double>();
        foreach (var r in population.Where(r => r.Rating is >= 1 and <= 10))
        {
            seedWeights[r.Id] = r.Rating!.Value / 5.0;
        }

        // At the shipped RatingBlendAlpha of 1 a rated seed keeps its rating weight untouched, so
        // this only ever fills in seeds the user never rated.
        if (behavioural)
        {
            foreach (var (id, weight) in taste.Weights(collapsedSignals, ids))
            {
                seedWeights[id] = seedWeights.TryGetValue(id, out var rated)
                    ? TasteWeights.Blend(rated, weight, tuning)
                    : weight;
            }
        }

        // A "so far" rating replaces the behavioural weight the way a final one does, at the reduced
        // strength ProvisionalRatingPolicy gives it. After the behavioural pass, so it overwrites
        // rather than being blended.
        foreach (var r in population.Where(r => r.Provisional is >= 1 and <= 10))
        {
            seedWeights[r.Id] = ProvisionalRatingPolicy.Weight(r.Provisional!.Value, ConfidenceOf(r, signalsBySeries), tuning);
        }

        if (addWeighting)
        {
            // A provisional 5 or above still takes the add weight when that is higher, so rating
            // something just added never makes it steer less than leaving it unrated. A low one is
            // treated like a low final rating and keeps its own weight.
            var ratedIds = population
                .Where(r => r.Rating is >= 1 and <= 10 || r.Provisional is >= 1 and < 5)
                .Select(r => r.Id).ToHashSet();
            foreach (var r in population.Where(r => !ratedIds.Contains(r.Id) && r.AddedAt is not null))
            {
                var added = RecommendationFeedbackPolicy.AddedWeight(r.AddedAt!.Value, now);
                seedWeights[r.Id] = Math.Max(seedWeights.GetValueOrDefault(r.Id, 1), added);
            }
        }

        return seedWeights;
    }

    /// <summary>
    /// When the reader was last in each of <paramref name="seriesIds"/>, for the ones with progress that is no
    /// reading signal: a chapter left halfway, or one marked read without a file. Null where all of it was marked in
    /// bulk, as an import does, which says nothing about when.
    /// </summary>
    private static Task<Dictionary<int, DateTime?>> OpenedAsync(
        MakiDbContext db, int userId, IReadOnlyList<int> seriesIds, CancellationToken ct) =>
        db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UserId == userId && EF.Parameter(seriesIds).Contains(p.SeriesId) &&
                p.UnreadAt == null && !p.Watched && (p.Completed || p.PageIndex > 0))
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, At = g.Max(p => p.BulkMarked ? (DateTime?)null : p.UpdatedAt) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.At, ct);

    private static bool TouchedByReader(SeedRow r, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries) =>
        r.AddedAt is not null
        || r.Rating is not null
        || r.Provisional is not null
        || r.HasPersonalStatus
        || signalsBySeries.ContainsKey(r.SeriesId);

    private static double ConfidenceOf(SeedRow r, IReadOnlyDictionary<int, SeriesReadSignal> signalsBySeries) =>
        ProvisionalRatingPolicy.Confidence(
            signalsBySeries.TryGetValue(r.SeriesId, out var signal) ? signal.Completed : 0, r.TotalChapters, r.Completed);

    /// <param name="Provisional">The "so far" score, only when there is no final <paramref name="Rating"/>.</param>
    private sealed record SeedRow(
        int SeriesId, long Id, double? Rating, DateTime? AddedAt, DateTime LibraryAdded, double? Provisional = null, bool Completed = false,
        int? TotalChapters = null, ReadingStatus UserStatus = ReadingStatus.PlanToRead,
        bool HasPersonalStatus = false, int? Year = null, DateTime? StatusSetAt = null);

    /// <summary>
    /// The subset of <paramref name="ids"/> the dump rates at or below the reader's ceiling, with release years, or null
    /// when there is no dump to ask. Null rather than an empty set so a missing catalogue leaves the
    /// anime rows alone instead of silently dropping every one of them.
    /// </summary>
    private async Task<Dictionary<long, int?>?> WithinCeilingAsync(
        IReadOnlyList<long> ids, IReadOnlyList<string> allowed, CancellationToken ct)
    {
        if (catalogue is null || ids.Count == 0 || !await catalogue.IsAvailableAsync(ct))
        {
            return null;
        }

        return (await catalogue.GetByIdsAsync(ids, allowed, ct))
            .Select(hit => (Id: long.TryParse(hit.ProviderId, out var id) ? id : -1, hit.Year))
            .Where(hit => hit.Id > 0)
            .DistinctBy(hit => hit.Id)
            .ToDictionary(hit => hit.Id, hit => hit.Year);
    }

    /// <summary>
    /// Whether this user's watched anime may steer their recommendations: the instance switch and
    /// their own opt-in, which is off until they say otherwise.
    /// <para>
    /// Read off the caller's context rather than through <c>IUserSettingsStore</c> so this service
    /// keeps the constructor it has. Eight call sites build it by hand, and a new dependency for one
    /// boolean would be churn in all of them.
    /// </para>
    /// </summary>
    private async Task<bool> AnimeSignalsEnabledAsync(MakiDbContext db, int userId, CancellationToken ct)
    {
        if (await settings.GetAsync(SettingKeys.RecommendationsAnimeSignals, ct) == "false")
        {
            return false;
        }

        return await db.UserSettings.AsNoTracking()
            .Where(x => x.UserId == userId && x.Key == SettingKeys.RecommendationsAnimeSignalsEnabled)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(ct) == "true";
    }

    /// <summary>
    /// How much authority this reader lets their watch history carry. Read the same way and for the
    /// same reason as the opt-in above.
    /// <para>
    /// It reaches the pool cache without any help: the level changes the seed weights and the
    /// avoidance values, and both are already part of <see cref="SeedSnapshot.Fingerprint"/> and of
    /// the recommender's own cache key. Moving the dial invalidates the pool on the next request
    /// rather than sitting behind a twelve-hour hit.
    /// </para>
    /// </summary>
    private async Task<AnimeSignalStrength> AnimeSignalStrengthAsync(
        MakiDbContext db, int userId, CancellationToken ct) =>
        AnimeSignalPolicy.ParseStrength(await db.UserSettings.AsNoTracking()
            .Where(x => x.UserId == userId && x.Key == SettingKeys.RecommendationsAnimeSignalsStrength)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(ct));

    /// <summary>
    /// Whether behavioural seeding is on. Read per request rather than at startup so the switch takes
    /// effect on the next uncached pool instead of needing a restart; the read is one cached settings
    /// lookup, and the expensive part it guards is a full index scan.
    /// </summary>
    private async Task<bool> TasteWeightingEnabledAsync(CancellationToken ct)
    {
        if (tuning.IsUniform)
        {
            return false;
        }

        var value = await settings.GetAsync(SettingKeys.RecommendationsTasteWeighting, ct);
        return !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
