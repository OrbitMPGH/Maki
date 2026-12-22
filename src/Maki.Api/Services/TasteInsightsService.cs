using System.Globalization;
using System.Text.Json.Serialization;
using Maki.Api.Dtos;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>One of the reader's own series, as a group shows it.</summary>
/// <param name="MangaBakaId">So the page can recommend from this one series.</param>
public record TasteMember(int SeriesId, string Title, string? CoverUrl, long MangaBakaId);

/// <summary>
/// One of the specific, recurring things a reader reads.
///
/// <para>
/// Groups overlap: a book can be in "Fake Relationship" and in "Romance + Comedy" at once, which is
/// the whole reason these are mined rather than clustered. Nothing about a reader's library is a
/// partition of it.
/// </para>
/// </summary>
/// <param name="Label">The facets joined, which is the name the card shows.</param>
/// <param name="Tags">The same facets unjoined, for a caller that needs them apart.</param>
/// <param name="Coherence">Mean cosine of the group's members to its own centre. Tight vs sprawling.</param>
/// <param name="SeedIds">The group's MangaBaka ids, so it can be recommended from on its own.</param>
/// <param name="Picks">What the catalogue has in this group that the reader does not own.</param>
public record TasteGroup(
    string Label,
    IReadOnlyList<string> Tags,
    int Size,
    double Share,
    double Coherence,
    IReadOnlyList<TasteMember> Examples,
    IReadOnlyList<long> SeedIds,
    IReadOnlyList<MangaBakaRecommendation> Picks);

/// <summary>Where the reader's centre of gravity sat during one stretch of time.</summary>
/// <param name="SimilarityToStart">
/// Cosine of this bucket's centre against the earliest bucket's. Falling means they have moved.
/// </param>
public record TasteDriftPoint(
    string Bucket,
    int SeriesCount,
    double SimilarityToStart,
    double SimilarityToPrevious,
    IReadOnlyList<string> DistinctiveTags,
    TasteMember? Example,
    IReadOnlyList<TasteMember> Examples);

/// <summary>An unread or paused series the reader already owns, and how well it fits what they read.</summary>
/// <param name="Fit">
/// Closeness to the centre of what the reader has read, rescaled over every candidate on the shelf
/// so the best is 1 and the furthest 0. A cosine is not a percentage, so the page draws a bar, not a
/// number.
/// </param>
/// <param name="Reason">
/// The tag or genre on this series that the most of the reader's read series also carry, when at
/// least three do; <paramref name="ReasonCount"/> is how many.
/// </param>
/// <param name="ResumeAt">For a paused series, the highest chapter number read.</param>
/// <param name="Ready">A chapter is on disk, so the series can be opened now.</param>
/// <param name="NextChapterId">The chapter "Start reading" opens, from <see cref="ContinueReadingService"/>.</param>
public record TasteShelfPick(
    int SeriesId,
    string Title,
    string? CoverUrl,
    long MangaBakaId,
    double Fit,
    string? Reason,
    int ReasonCount,
    bool FromRecommendation,
    bool OnHold,
    double? ResumeAt,
    bool Ready,
    int? NextChapterId = null);

/// <summary>
/// A side taste: read series of one type and one of Action, Romance or neither, outside the
/// heaviest such group. The recommender tops these up on the page (<see cref="ShelfLanes"/>), and the
/// recurring themes, which rank by how common a facet is, rarely name them.
/// </summary>
/// <param name="Bucket"><c>action</c>, <c>romance</c> or <c>other</c>.</param>
public record TasteSideLane(
    string? Type,
    string Bucket,
    int Read,
    int Owned,
    IReadOnlyList<TasteMember> Examples,
    IReadOnlyList<long> SeedIds);

/// <summary>
/// What the vectors say about a reader, as opposed to what counting their genres says.
/// </summary>
/// <param name="Unavailable">
/// Why there is nothing to show, when there is nothing to show. Null on success. Separate from an
/// error because every one of these is an ordinary state: no index yet, too few series, no history.
/// <para>
/// A server message catalogue key, not display text; same for <see cref="GroupsUnavailable"/> and
/// <see cref="DriftUnavailable"/>. <see cref="TasteInsightsService"/> is a singleton whose result is
/// cached per user for up to thirty minutes (<see cref="TasteInsightsService.CacheFor"/>), so it
/// cannot render prose without freezing whichever locale built that entry for everyone who hits it
/// before it expires. The controller renders these with the caller's own <c>ILocalizer</c>.
/// </para>
/// </param>
/// <param name="UnavailableArgs">
/// ICU placeholder values for <see cref="Unavailable"/>. Not sent to the client.
/// </param>
public record TasteInsights(
    IReadOnlyList<TasteGroup> Groups,
    string? GroupsUnavailable,
    TasteMember? OddOneOut,
    double? OddOneOutSimilarity,
    IReadOnlyList<TasteDriftPoint> Drift,
    string? DriftUnavailable,
    int Covered,
    int Total,
    string? Unavailable,
    DateTime GeneratedAt,
    [property: JsonIgnore] object? UnavailableArgs = null,
    IReadOnlyList<TasteShelfPick>? ShelfPicks = null,
    IReadOnlyList<TasteSideLane>? SideLanes = null);

/// <summary>
/// The reader in the embedding space rather than in a tally.
///
/// <para>
/// Everything here needs the vectors and could not be produced by counting: which specific things
/// somebody reads, how tightly, which of their series is the odd one out, where their taste has
/// moved, and what sits next to them that they have never touched. The genre and tag composition
/// lives in <see cref="TasteProfileService"/> and on the Stats page, and is a different question.
/// </para>
/// </summary>
public class TasteInsightsService(
    IServiceScopeFactory scopeFactory,
    SeedWeightService seedWeights,
    MangaBakaLocalStore store,
    VectorIndexCache vectorIndex,
    EmbeddingStore embeddings,
    ILogger<TasteInsightsService> logger)
{
    /// <summary>
    /// Series the mining will look at, most-engaged first. A cap because the vectors are
    /// materialized as floats and a very large library would otherwise hold the whole index's worth
    /// of them at once; well above any library this has been seen on.
    /// </summary>
    private const int MaxPoints = 1500;

    /// <summary>Members named per group. The medoid first, so the group has a face.</summary>
    private const int ExamplesPerGroup = 10;

    /// <summary>Members named per drift quarter, nearest its centre first.</summary>
    private const int ExamplesPerQuarter = 5;

    /// <summary>Shelf picks returned: one to lead with, and as many beside it as a wide screen fits.</summary>
    private const int ShelfPicksShown = 12;

    /// <summary>
    /// Shelf picks the cached build ranks, a few past <see cref="ShelfPicksShown"/>, so a pick the
    /// reader has since dropped or finished leaves the row without leaving it short.
    /// </summary>
    private const int ShelfPicksRanked = 16;

    /// <summary>Read and unread series the shelf picks need before a fit means anything.</summary>
    private const int MinShelfSide = 3;

    /// <summary>Read series that must share a facet before it is offered as a pick's reason.</summary>
    private const int MinReasonCount = 3;

    /// <summary>Covers shown per side lane.</summary>
    private const int LaneExamples = 3;

    /// <summary>Tags used to label a drift bucket or a blind spot.</summary>
    private const int LabelTags = 3;

    /// <summary>
    /// Which weight classes of a tag can name a group. A tag the dump marked incidental is a thing
    /// that happened in one chapter, and a group built on those is a group about nothing.
    /// </summary>
    internal const byte MinTagClass = TagMath.Defining;

    /// <summary>
    /// The <c>name_path</c> roots a tag may name a group from.
    ///
    /// <para>
    /// Deliberately wider than <see cref="TagMath.IsStoryCategory"/>, which this used to call and
    /// which covers only 2471 of the vocabulary's 6427 tags. That set is tuned for a different job -
    /// constraining a recommendation scan in <c>SideInterestRailService</c>, where a creature tag
    /// drags in noise - and borrowing it here dropped "Monsters" (<c>Species &amp; Creatures</c>)
    /// and "Magic" (<c>World Building</c>) before the mining could see them. Naming a habit is the
    /// opposite problem from seeding a scan: those are exactly the words a reader recognises their
    /// own shelf by, and without them a progression-fantasy library could not even form "Monsters +
    /// Skills". A romance library never showed it, which is why it survived review.
    /// </para>
    ///
    /// <para>
    /// Still out, and for the same reason as before: <c>Character Types</c>, <c>Character Traits</c>
    /// and <c>Character Archetype</c> describe a cast, <c>Work Info</c> and
    /// <c>Audience Demographics</c> describe a print run, and <c>Sexual Content</c> is a content
    /// warning the rating filter already owns.
    /// </para>
    ///
    /// <para>
    /// <c>Locations</c> and <c>Narrative Tropes</c> were tried here and taken back out, which is
    /// worth recording because the case for them is good and the measurement is not. Locations holds
    /// "Dungeon" (df 820) and every reason to want it, but its head is "School" (40037), "High
    /// School" (6130) and "Japan" (5154): real-world backdrops whose catalogue rarity is an artifact
    /// of nobody bothering to tag them, not of the trait being rare. So they clear every specificity
    /// floor an IDF can express, and the shelf came back naming "Japan" and "High School + School
    /// Life" - the exact label this surface was built to stop printing. The premise tags a dungeon
    /// library actually needs are in <c>Settings &gt; Game Elements</c> and <c>Themes</c> already.
    /// </para>
    /// </summary>
    internal static readonly HashSet<string> GroupCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Themes", "Settings", "Relationship", "Activities", "Occupations",
        "Species & Creatures", "World Building",
    };

    /// <summary>
    /// Genres that say who a series was drawn for rather than what it is.
    ///
    /// <para>
    /// The tag side of this cut is <see cref="GroupCategories"/>, which leaves out the
    /// "Audience Demographics" root. Genres carry no category at all, so the same five names have to
    /// be listed here: half a manga shelf is shounen, and a card reading "Shounen" over forty-eight
    /// series is the broad, useless label this whole surface exists to replace.
    /// </para>
    /// </summary>
    internal static readonly HashSet<string> DemographicGenres = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shounen", "Shoujo", "Seinen", "Josei", "Kodomo",
    };

    /// <summary>
    /// Rows the per-group scan ranks before the owned ones are dropped. Comfortably above
    /// <see cref="PicksPerGroup"/> because a group's own members match its filter and rank near its
    /// centre by construction, so they take the head of the list.
    /// </summary>
    private const int GroupScan = 240;

    /// <summary>Picks on a group's rail.</summary>
    private const int PicksPerGroup = 15;

    /// <summary>
    /// Unowned rows kept per group before the cross-rail de-duplication picks from them.
    ///
    /// <para>
    /// Deeper than <see cref="PicksPerGroup"/> because a later rail gives up every title an earlier
    /// one already showed, and on a library whose groups genuinely sit near each other that is most
    /// of its head. Exhausting the pool is what makes a rail come back short, so this is sized to
    /// survive every earlier rail taking its best.
    /// </para>
    /// </summary>
    private const int PickPool = 60;

    /// <summary>Series a time bucket needs before its centre means anything.</summary>
    private const int MinBucketSeries = 3;

    private const int CacheSlots = 40;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(30);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, (TasteInsights Insights, DateTime GeneratedAt)> _cache = [];

    /// <summary>One of the reader's series, joined up across the three places its parts live.</summary>
    private sealed record Point(
        int SeriesId,
        string Title,
        string? CoverUrl,
        long MangaBakaId,
        int Row,
        float[] Vector,
        DateTime? FirstReadAt,
        IReadOnlyList<string> Genres);

    /// <summary>
    /// A tag or a genre the reader's library carries, and how much of the catalogue does.
    /// </summary>
    /// <param name="Key">
    /// Case-folded and kind-prefixed, so "Isekai" the genre and "Isekai" the tag stay two facets:
    /// they filter through different columns and are not interchangeable.
    /// </param>
    private sealed record Facet(string Key, string Name, bool IsTag, double Specificity);

    /// <param name="hidden">
    /// The caller's never-show list. Passed in because it is a per-user setting this singleton cannot
    /// read, and folded into each group's scan so a rail stays full rather than being cut short.
    /// </param>
    public async Task<TasteInsights> GetAsync(
        ICurrentUser scope, TasteView view, bool refresh, IReadOnlyList<CatalogueTerm>? hidden = null,
        CancellationToken ct = default)
    {
        // One library read for both the key and the build behind a miss. Keying on a snapshot this
        // then throws away would read the library, the overrides and the read counts twice over on
        // every call, warm hits included, which is more work than the cache saves.
        SeedSnapshot snapshot;
        HashSet<long> suppressed;
        long feedbackRevision;
        long signalRevision;
        long nextDismissalExpiry;
        bool multiUser;
        using (var inputScope = scopeFactory.CreateScope())
        {
            var inputDb = inputScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            inputDb.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            var versions = await RecommendationFeedbackService.VersionsAsync(inputDb, scope.UserId, ct);
            feedbackRevision = versions.FeedbackRevision;
            signalRevision = versions.SignalRevision;
            var now = DateTime.UtcNow;
            nextDismissalExpiry = (await inputDb.RecommendationFeedback.AsNoTracking()
                .Where(x => x.UserId == scope.UserId &&
                    x.Suppression == RecommendationSuppression.Dismissed && x.DismissedUntilUtc > now)
                .OrderBy(x => x.DismissedUntilUtc)
                .Select(x => x.DismissedUntilUtc).FirstOrDefaultAsync(ct))?.Ticks ?? 0;
            snapshot = await seedWeights.SnapshotAsync(inputDb, scope, ct);
            suppressed = await RecommendationFeedbackService.SuppressedAsync(inputDb, scope.UserId, ct);
            multiUser = await Maki.Api.Auth.SingleUserMode.EnabledAccountsAsync(inputDb, ct) > 1;
        }
        var key = $"{scope.UserId}:{view}:{feedbackRevision}:{signalRevision}:{nextDismissalExpiry}:{scope.MaxContentRating}:" +
            $"{scope.AllRootFolders}:{string.Join(',', scope.RootFolderIds.Order())}:{multiUser}:{snapshot.Fingerprint()}:" +
            CatalogueRules.TermsKey(hidden);
        TasteInsights insights;
        await _lock.WaitAsync(ct);
        try
        {
            if (!refresh &&
                _cache.TryGetValue(key, out var hit) &&
                DateTime.UtcNow - hit.GeneratedAt < CacheFor)
            {
                insights = hit.Insights;
            }
            else
            {
                insights = await BuildAsync(scope, snapshot, suppressed, view, hidden, ct);
                _cache[key] = (insights, DateTime.UtcNow);

                foreach (var stale in _cache
                             .Where(kv => DateTime.UtcNow - kv.Value.GeneratedAt >= CacheFor)
                             .Select(kv => kv.Key)
                             .ToList())
                {
                    _cache.Remove(stale);
                }

                while (_cache.Count > CacheSlots)
                {
                    _cache.Remove(_cache.MinBy(kv => kv.Value.GeneratedAt).Key);
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        // A pick's status, whether it has a chapter on disk and where it opens all change without
        // touching the cache key, so they are read fresh for the few picks on every call.
        return await WithShelfStateAsync(scope, insights, ct);
    }

    /// <summary>Nothing at all: no index, or nothing of this reader's the index knows about.</summary>
    private static TasteInsights Nothing(string why, object? args = null, int covered = 0, int total = 0) =>
        new([], null, null, null, [], null, covered, total, why, DateTime.UtcNow, args);

    private async Task<TasteInsights> BuildAsync(
        ICurrentUser scope, SeedSnapshot snapshot, HashSet<long> suppressed, TasteView view,
        IReadOnlyList<CatalogueTerm>? hidden, CancellationToken ct)
    {
        var index = await vectorIndex.GetAsync(ct);
        if (index is null || index.Count == 0)
        {
            return Nothing("discover.tasteInsights.indexNotBuilt");
        }

        var seeded = snapshot.Effective;
        var readIds = snapshot.Signals.Keys.ToHashSet();
        var effectiveReadIds = (snapshot.EffectiveSignals ?? snapshot.Signals).Keys.ToHashSet();
        List<LibraryRow> library;
        Dictionary<int, DateTime> firstReadAt;
        ShelfState shelfState;
        using (var dbScope = scopeFactory.CreateScope())
        {
            var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
            library = await LibraryRowsAsync(db, ct);
            firstReadAt = await FirstReadAtAsync(db, scope.UserId, ct);
            shelfState = await ShelfStateAsync(db, scope.UserId, ct);
        }

        // The groups and the drift chart describe the shelf, so they keep ignored sources and drop
        // only what the reader cannot see. A set, not the list: this runs over the whole library.
        var observedIds = snapshot.Observed.EligibleIds.ToHashSet();
        library = library.Where(r => observedIds.Contains(r.MangaBakaId)).ToList();

        var wanted = view == TasteView.Read
            ? library.Where(r => readIds.Contains(r.MangaBakaId)).ToList()
            : library;

        var points = new List<Point>(wanted.Count);
        var seen = new HashSet<long>();
        foreach (var row in wanted
                     .OrderByDescending(r => seeded.Weights.GetValueOrDefault(r.MangaBakaId, 1.0))
                     .ThenBy(r => r.SeriesId))
        {
            if (points.Count >= MaxPoints || !seen.Add(row.MangaBakaId))
            {
                continue;
            }

            if (!index.TryGetRow(row.MangaBakaId, out var indexRow))
            {
                continue; // owned, but outside the index's candidate set - nothing to place it by
            }

            points.Add(new Point(
                row.SeriesId, row.Title, SeriesDto.CoverUrlFor(row.SeriesId, row.CoverPath, row.LastMetadataRefresh),
                row.MangaBakaId, indexRow, index.VectorAt(indexRow),
                firstReadAt.TryGetValue(row.SeriesId, out var at) ? at : null,
                row.Genres));
        }

        var total = wanted.Count;
        var vocab = embeddings.GetVocab();

        // Both views get the same picks and lanes: they set the shelf against what was read, which the
        // view switch does not change. Intersect positive recommendation inputs with effective seeds
        // and effective (non-dropped) read signals so Dropped, avoided, ignored, or untouched copies
        // never steer picks or lanes, even when a duplicate local copy shares the MangaBaka id.
        var effectiveIds = seeded.EligibleIds.ToHashSet();
        var shelfPicks = ShelfPicks(index, vocab, library, readIds, effectiveReadIds, effectiveIds, shelfState);
        var sideLanes = SideLanes(library, effectiveReadIds, effectiveIds, seeded.ShelfWeights ?? seeded.Weights);

        if (points.Count < TasteGroupMining.MinPoints)
        {
            return Nothing(
                "discover.tasteInsights.notEnoughSeries",
                new { min = TasteGroupMining.MinPoints, count = points.Count },
                points.Count, total) with { ShelfPicks = shelfPicks, SideLanes = sideLanes };
        }

        var started = DateTime.UtcNow;

        // Plain tag names per series, for the drift labels and the blind-spot ones. Same extraction
        // the facets use, minus the weight and category cuts: a label wants everything the series is
        // known for, where a group has to be built on something the series is actually about.
        var tagsById = points.ToDictionary(
            p => p.MangaBakaId,
            p => LabelTagsOf(index, vocab, p.Row));

        // Drift is computed whatever the mining does. They answer different questions off the same
        // points, and a library with no recurring facet can still have moved over time.
        var (drift, driftUnavailable) = Drift(points, tagsById);

        var facets = FacetsOf(index, vocab, points);
        var mined = TasteGroupMining.Mine(
            [.. points.Select((_, i) => (IReadOnlyList<TasteGroupMining.Facet>)
                [.. facets.PerPoint[i].Select(f => new TasteGroupMining.Facet(facets.KeyIds[f.Key], f.Specificity))])]);

        if (mined.Count == 0)
        {
            return new TasteInsights(
                [], "discover.tasteInsights.noRecurringGroups", null, null,
                drift, driftUnavailable, points.Count, total, null, DateTime.UtcNow,
                ShelfPicks: shelfPicks, SideLanes: sideLanes);
        }

        var groupEffectiveIds = view == TasteView.Read
            ? effectiveIds.Where(effectiveReadIds.Contains).ToHashSet()
            : effectiveIds;
        var groups = await GroupsAsync(index, points, facets, mined, scope.MaxContentRating,
            seeded.LibraryIds, groupEffectiveIds, suppressed, hidden, ct);
        var (oddOneOut, oddSimilarity) = OddOneOut(points, mined, groups.Centroids);

        logger.LogInformation(
            "Built taste insights over {Points} series into {Groups} group(s) in {Elapsed:F1}s",
            points.Count, groups.Groups.Count, (DateTime.UtcNow - started).TotalSeconds);

        return new TasteInsights(
            groups.Groups,
            null,
            oddOneOut,
            oddSimilarity,
            drift,
            driftUnavailable,
            points.Count,
            total,
            null,
            DateTime.UtcNow,
            ShelfPicks: shelfPicks,
            SideLanes: sideLanes);
    }

    /// <summary>
    /// The unread and paused series on the reader's own shelf, closest to the centre of what they
    /// have read first, each with the facet it shares with the most of their read series.
    /// <para>
    /// Built from <see cref="Point"/>s like the groups, so a reason is a facet the themes could also
    /// have named (story tags at defining weight and up, plus genres). Dropped and completed series
    /// are not candidates: the reader already decided about those.
    /// </para>
    /// </summary>
    private static IReadOnlyList<TasteShelfPick> ShelfPicks(
        VectorIndex index, IReadOnlyDictionary<int, TagInfo> vocab, List<LibraryRow> library,
        HashSet<long> readIds, HashSet<long> effectiveReadIds, HashSet<long> effectiveIds, ShelfState state)
    {
        var read = new List<Point>();
        var candidates = new List<(Point Point, bool OnHold)>();
        var seen = new HashSet<long>();
        foreach (var row in library.OrderBy(r => r.SeriesId))
        {
            if (!seen.Add(row.MangaBakaId) || !index.TryGetRow(row.MangaBakaId, out var indexRow))
            {
                continue;
            }

            var point = new Point(
                row.SeriesId, row.Title, SeriesDto.CoverUrlFor(row.SeriesId, row.CoverPath, row.LastMetadataRefresh),
                row.MangaBakaId, indexRow, index.VectorAt(indexRow), null, row.Genres);
            var status = state.Status.GetValueOrDefault(row.SeriesId);
            // A series the reader read and dropped, ignored, rated low or thumbed down is read, so
            // it is no candidate, and it does not pull the centre or name a reason even if another
            // untouched or unread duplicate copy is eligible.
            var wasRead = readIds.Contains(row.MangaBakaId);
            if (effectiveReadIds.Contains(row.MangaBakaId) && effectiveIds.Contains(row.MangaBakaId))
            {
                read.Add(point);
            }

            if (status == ReadingStatus.OnHold)
            {
                candidates.Add((point, true));
            }
            else if (!wasRead && status is ReadingStatus.PlanToRead or ReadingStatus.Reading)
            {
                candidates.Add((point, false));
            }
        }

        if (read.Count < MinShelfSide || candidates.Count < MinShelfSide)
        {
            return [];
        }

        var centre = TasteClustering.Centroid([.. read.Select(p => p.Vector)]);
        if (centre is null)
        {
            return [];
        }

        var all = read.Concat(candidates.Select(c => c.Point)).ToList();
        var facets = FacetsOf(index, vocab, all);
        var readCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < read.Count; i++)
        {
            foreach (var facet in facets.PerPoint[i])
            {
                readCounts[facet.Key] = readCounts.GetValueOrDefault(facet.Key) + 1;
            }
        }

        var scored = candidates
            .Select((c, i) => (c.Point, c.OnHold, Cosine: TasteClustering.Dot(c.Point.Vector, centre),
                Facets: facets.PerPoint[read.Count + i]))
            .ToList();
        var top = scored.Max(x => x.Cosine);
        var bottom = scored.Min(x => x.Cosine);
        var span = top - bottom;

        return scored
            .OrderByDescending(x => x.Cosine)
            .ThenBy(x => x.Point.SeriesId)
            .Take(ShelfPicksRanked)
            .Select(x =>
            {
                // A tag before a genre, and among them how many read series share it weighed by how
                // specific it is: "Drama, like 25 you've read" is true of most of a shelf and says
                // nothing about this series.
                var reason = x.Facets
                    .Select(f => (Facet: f, Count: readCounts.GetValueOrDefault(f.Key)))
                    .Where(f => f.Count >= MinReasonCount)
                    .OrderByDescending(f => f.Facet.IsTag)
                    .ThenByDescending(f => f.Count * f.Facet.Specificity)
                    .ThenBy(f => f.Facet.Key, StringComparer.Ordinal)
                    .FirstOrDefault();
                return new TasteShelfPick(
                    x.Point.SeriesId,
                    x.Point.Title,
                    x.Point.CoverUrl,
                    x.Point.MangaBakaId,
                    span > 0 ? (x.Cosine - bottom) / span : 1,
                    reason.Facet?.Name,
                    reason.Count,
                    state.FromRecommendation.Contains(x.Point.SeriesId),
                    x.OnHold,
                    ResumeAt: null,
                    Ready: false);
            })
            .ToList();
    }

    /// <summary>
    /// The shelf picks as they stand now: a pick the reader has since finished or dropped leaves,
    /// the rest get their current hold state, whether a chapter is on disk, where an on-hold pick
    /// stopped, and the chapter it opens at through the one "what's next" resolver. Small queries
    /// over at most <see cref="ShelfPicksRanked"/> series, never the whole library.
    /// </summary>
    private async Task<TasteInsights> WithShelfStateAsync(
        ICurrentUser scope, TasteInsights insights, CancellationToken ct)
    {
        if (insights.ShelfPicks is not { Count: > 0 } picks)
        {
            return insights;
        }

        var ids = picks.Select(p => p.SeriesId).ToList();
        using var dbScope = scopeFactory.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(scope.UserId, scope.AllRootFolders);
        var status = (await db.UserSeriesStates.IgnoreQueryFilters()
                .Where(s => s.UserId == scope.UserId && ids.Contains(s.SeriesId))
                .Select(s => new { s.SeriesId, s.Status })
                .ToListAsync(ct))
            .GroupBy(s => s.SeriesId)
            .ToDictionary(g => g.Key, g => g.First().Status);
        var withFiles = (await db.Chapters
                .Where(c => ids.Contains(c.SeriesId) && c.ChapterFileId != null)
                .Select(c => c.SeriesId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        var readTo = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UserId == scope.UserId && p.Completed && ids.Contains(p.SeriesId))
            .Join(db.Chapters.IgnoreQueryFilters().Where(c => c.Number != null),
                p => p.ChapterId, c => c.Id, (p, c) => new { c.SeriesId, c.Number })
            .GroupBy(x => x.SeriesId)
            .Select(g => new { SeriesId = g.Key, Max = g.Max(x => x.Number) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.Max, ct);
        var next = await new ContinueReadingService(db).NextForAsync(ids, ct);

        var fresh = new List<TasteShelfPick>(ShelfPicksShown);
        foreach (var pick in picks)
        {
            // The rule the build ranked by: on hold, or planned or reading and not started. A pick
            // that left those since, or came off hold, was decided about and leaves the row.
            var now = status.GetValueOrDefault(pick.SeriesId);
            if (now is not (ReadingStatus.OnHold or ReadingStatus.PlanToRead or ReadingStatus.Reading) ||
                (pick.OnHold && now != ReadingStatus.OnHold))
            {
                continue;
            }

            var onHold = now == ReadingStatus.OnHold;
            fresh.Add(pick with
            {
                OnHold = onHold,
                ResumeAt = onHold && readTo.GetValueOrDefault(pick.SeriesId) is { } to ? (double)to : null,
                Ready = withFiles.Contains(pick.SeriesId),
                NextChapterId = next.TryGetValue(pick.SeriesId, out var n) ? n.ChapterId : null,
            });
            if (fresh.Count == ShelfPicksShown)
            {
                break;
            }
        }

        return insights with { ShelfPicks = fresh };
    }

    /// <summary>
    /// The reader's side tastes, by the grouping the recommender tops up (<see cref="ShelfLanes"/>):
    /// read series by type and by Action, Romance or neither, every group but the heaviest. Keyed off
    /// the library's own type and genres, so it needs no index.
    /// </summary>
    private static IReadOnlyList<TasteSideLane> SideLanes(
        List<LibraryRow> library, HashSet<long> readIds, HashSet<long> effectiveIds, IReadOnlyDictionary<long, double> weights)
    {
        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keyOf = new Dictionary<long, ShelfLanes.Key>();
        foreach (var row in library)
        {
            var type = (row.Type ?? "").Trim();
            if (!types.TryGetValue(type, out var typeId))
            {
                typeId = types[type] = types.Count;
            }

            keyOf.TryAdd(row.MangaBakaId, new ShelfLanes.Key(typeId, BucketOf(row.Genres)));
        }

        var tuning = RecommenderTuning.Default;
        var sides = ShelfLanes.Sides(
            readIds.Where(id => effectiveIds.Contains(id) && keyOf.ContainsKey(id))
                .Order()
                .Select(id => (id, (ShelfLanes.Key?)keyOf[id], weights.GetValueOrDefault(id, 1.0))),
            tuning.LanesMinShare,
            tuning.LanesMaxSides);

        var typeNames = types.ToDictionary(kv => kv.Value, kv => kv.Key);
        var byId = library.GroupBy(r => r.MangaBakaId).ToDictionary(g => g.Key, g => g.First());
        return sides
            .Select(side =>
            {
                var owned = keyOf.Count(kv => kv.Value == side.Key);
                var examples = side.Ids
                    .OrderByDescending(id => weights.GetValueOrDefault(id, 1.0))
                    .ThenBy(id => id)
                    .Take(LaneExamples)
                    .Select(id => byId[id])
                    .Select(r => new TasteMember(r.SeriesId, r.Title,
                        SeriesDto.CoverUrlFor(r.SeriesId, r.CoverPath, r.LastMetadataRefresh), r.MangaBakaId))
                    .ToList();
                var type = typeNames[side.Key.Type];
                return new TasteSideLane(
                    type.Length == 0 ? null : type.ToLowerInvariant(),
                    side.Key.Bucket switch { 1 => "action", 2 => "romance", _ => "other" },
                    side.Ids.Count,
                    owned,
                    examples,
                    side.Ids);
            })
            .ToList();

        static int BucketOf(List<string> genres) =>
            genres.Contains("Action", StringComparer.OrdinalIgnoreCase) ? 1
            : genres.Contains("Romance", StringComparer.OrdinalIgnoreCase) ? 2
            : 0;
    }

    /// <summary>Every facet the mining can see, and the integer keys it wants them under.</summary>
    private sealed record FacetSet(
        IReadOnlyList<IReadOnlyList<Facet>> PerPoint,
        IReadOnlyDictionary<int, Facet> ById,
        IReadOnlyDictionary<string, int> KeyIds);

    /// <summary>
    /// What each of the reader's series can be grouped by, and how much of the catalogue shares it.
    ///
    /// <para>
    /// Tags come from the index's packed blobs rather than from the dump's flat list because the
    /// two cuts that make a group namable only exist there: the weight class, and the category. Only
    /// story categories qualify (<see cref="TagMath.IsStoryCategory"/>), which is what keeps a group
    /// from being called "Primarily Teen Cast" or "Full Colour" - those describe a cast and a print
    /// run, and a reader does not have a habit of them.
    /// </para>
    ///
    /// <para>
    /// Genres come from the library's own rows and are counted across the index for their document
    /// frequency, since nothing precomputes one. They are kept despite being far broader than any
    /// tag: "Romance + Comedy" is a real group and no single tag expresses it.
    /// </para>
    /// </summary>
    private static FacetSet FacetsOf(
        VectorIndex index, IReadOnlyDictionary<int, TagInfo> vocab, List<Point> points)
    {
        var names = new Dictionary<string, (string Name, bool IsTag, long Df)>(StringComparer.Ordinal);
        var perPointNames = new List<List<string>>(points.Count);

        var genreIds = GenreIdsOf(index, points.SelectMany(p => p.Genres));
        var genreDf = GenreDocumentFrequencies(index, genreIds);

        foreach (var point in points)
        {
            var keys = new List<string>();
            foreach (var (id, cls) in TagMath.Unpack(index.TagsAt(point.Row)))
            {
                if (cls < MinTagClass ||
                    !vocab.TryGetValue(id, out var info) ||
                    info.IsSpoiler ||
                    !GroupCategories.Contains(info.Category) ||
                    string.IsNullOrWhiteSpace(info.Name))
                {
                    continue;
                }

                var key = "#" + info.Name.ToLowerInvariant();
                // Casing variants are interned as separate vocabulary ids carrying separate counts.
                // The largest is the one that saw the whole catalogue.
                names[key] = names.TryGetValue(key, out var seenTag)
                    ? seenTag with { Df = Math.Max(seenTag.Df, info.SeriesCount) }
                    : (info.Name, true, info.SeriesCount);
                keys.Add(key);
            }

            perPointNames.Add(keys);
        }

        // Genres second, and only the names no tag already claimed. The two vocabularies overlap -
        // "School Life" is both - and keying them separately is right (they filter through different
        // columns) but naming them separately is not: it mined a pair reading "School Life + School
        // Life", which is one facet wearing two hats.
        var tagNames = names.Values.Where(v => v.IsTag).Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < points.Count; i++)
        {
            foreach (var genre in points[i].Genres)
            {
                var trimmed = genre.Trim();
                if (trimmed.Length == 0 ||
                    tagNames.Contains(trimmed) ||
                    DemographicGenres.Contains(trimmed) ||
                    !genreIds.TryGetValue(trimmed, out var genreId) ||
                    !genreDf.TryGetValue(genreId, out var df))
                {
                    continue; // not in the index's vocabulary, so nothing could be filtered by it
                }

                var key = "@" + trimmed.ToLowerInvariant();
                names.TryAdd(key, (trimmed, false, df));
                perPointNames[i].Add(key);
            }
        }

        // The corpus is whichever is larger. A tag's SeriesCount comes from the dump and the index
        // is a filtered subset of it, so taking the index's row count alone would drive the commonest
        // tags to a negative IDF.
        var corpus = Math.Max(index.Count, names.Values.Select(v => v.Df).DefaultIfEmpty(0).Max() + 1);

        // Keys numbered in sorted order, not first-seen order: the mining breaks its ties on them, so
        // the same library has to produce the same numbering on every rebuild.
        var keyIds = names.Keys
            .Order(StringComparer.Ordinal)
            .Select((key, i) => (key, i))
            .ToDictionary(x => x.key, x => x.i);

        var facets = names.ToDictionary(
            kv => kv.Key,
            kv => new Facet(
                kv.Key,
                kv.Value.Name,
                kv.Value.IsTag,
                Math.Log((double)corpus / Math.Clamp(kv.Value.Df, 1, corpus - 1))));

        return new FacetSet(
            [.. perPointNames.Select(keys => (IReadOnlyList<Facet>)[.. keys.Distinct(StringComparer.Ordinal).Select(k => facets[k])])],
            facets.Values.ToDictionary(f => keyIds[f.Key]),
            keyIds);
    }

    /// <summary>The library's genre names resolved against the index's vocabulary, once.</summary>
    internal static Dictionary<string, int> GenreIdsOf(VectorIndex index, IEnumerable<string> genres)
    {
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in genres.Select(g => g.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length > 0 && index.TryGetGenreId(name, out var id))
            {
                ids[name] = id;
            }
        }

        return ids;
    }

    /// <summary>
    /// How much of the catalogue carries each genre the reader has. One pass over the index's genre
    /// column, which nothing precomputes - unlike a tag, whose count the vocabulary already carries.
    /// </summary>
    internal static Dictionary<int, long> GenreDocumentFrequencies(
        VectorIndex index, Dictionary<string, int> genreIds)
    {
        var counts = genreIds.Values.Distinct().ToDictionary(id => id, _ => 0L);
        if (counts.Count == 0)
        {
            return counts;
        }

        for (var row = 0; row < index.Count; row++)
        {
            foreach (var id in index.GenresAt(row))
            {
                if (counts.ContainsKey(id))
                {
                    counts[id]++;
                }
            }
        }

        return counts;
    }

    private sealed record BuiltGroups(IReadOnlyList<TasteGroup> Groups, IReadOnlyList<float[]> Centroids);

    /// <summary>
    /// Turns mined member sets into cards: a centre, a face, and a rail of what the catalogue has in
    /// the group that the reader does not.
    ///
    /// <para>
    /// One index scan per group, filtered to the group's own facets, so a pick has to actually be in
    /// the group rather than merely near it - the centroid alone would drift a "Fake Relationship"
    /// rail into general romance within a few slots.
    /// </para>
    /// </summary>
    private async Task<BuiltGroups> GroupsAsync(
        VectorIndex index,
        List<Point> points,
        FacetSet facets,
        IReadOnlyList<TasteGroupMining.Group> mined,
        string? maxContentRating,
        IReadOnlyList<long> libraryIds,
        IReadOnlySet<long> effectiveIds,
        HashSet<long> suppressed,
        IReadOnlyList<CatalogueTerm>? hidden,
        CancellationToken ct)
    {
        var owned = points.Select(p => p.Row).ToHashSet();
        foreach (var id in libraryIds)
            if (index.TryGetRow(id, out var row)) owned.Add(row);
        var allowed = ContentRating.Allowed(maxContentRating);

        var scans = new List<(TasteGroupMining.Group Mined, float[] Centroid, List<int> Picks)>();
        foreach (var group in mined)
        {
            var members = group.Members.Select(i => points[i]).ToList();
            var observedCentroid = TasteClustering.Centroid([.. members.Select(m => m.Vector)]);
            if (observedCentroid is null)
            {
                continue;
            }

            var effectiveCentroid = TasteClustering.Centroid(
                [.. members.Where(m => effectiveIds.Contains(m.MangaBakaId)).Select(m => m.Vector)]);

            var names = group.Keys.Select(k => facets.ById[k]).ToList();
            var plan = index.Plan(new RecommendationFilters(
                Genres: names.Where(f => !f.IsTag).Select(f => f.Name).ToList() is { Count: > 0 } genres ? genres : null,
                Tags: names.Where(f => f.IsTag).Select(f => f.Name).ToList() is { Count: > 0 } tags ? tags : null,
                ContentRatings: allowed,
                MinChapters: 5,
                Hidden: hidden));

            scans.Add((group, observedCentroid, plan.Impossible || effectiveCentroid is null
                ? [] : Scan(index, effectiveCentroid, plan, owned, suppressed, ct)));
        }

        // Every card's cards in one dump read. Hydration is the expensive half of this and the
        // groups overlap, so a read per group would fetch the same rows a dozen times.
        var hydrated = (await store.GetByIdsAsync(
                [.. scans.SelectMany(s => s.Picks).Select(index.IdAt).Distinct()],
                allowed, ct))
            .Where(item => long.TryParse(item.ProviderId, out _) && !string.IsNullOrWhiteSpace(item.Title))
            .ToDictionary(item => long.Parse(item.ProviderId, CultureInfo.InvariantCulture));

        // One title, one rail. Groups that sit near each other draw the same catalogue rows, and the
        // page then reads as twelve versions of one recommendation however different the member sets
        // are. Claimed in group order, so the strongest group gets first call on a title it shares -
        // the same rule SideInterestRailService's rows follow for the same reason.
        var claimed = new HashSet<long>();

        var groups = new List<TasteGroup>(scans.Count);
        var centroids = new List<float[]>(scans.Count);
        foreach (var (group, centroid, picks) in scans)
        {
            var members = group.Members.Select(i => points[i]).ToList();
            var ranked = members
                .Select(m => (Member: m, Similarity: TasteClustering.Dot(m.Vector, centroid)))
                .OrderByDescending(x => x.Similarity)
                .ThenBy(x => x.Member.SeriesId)
                .ToList();

            var names = group.Keys.Select(k => facets.ById[k].Name).ToList();
            groups.Add(new TasteGroup(
                Label: string.Join(" + ", names),
                Tags: names,
                Size: members.Count,
                Share: (double)members.Count / points.Count,
                Coherence: ranked.Average(x => x.Similarity),
                Examples: [.. ranked.Take(ExamplesPerGroup)
                    .Select(x => new TasteMember(x.Member.SeriesId, x.Member.Title, x.Member.CoverUrl, x.Member.MangaBakaId))],
                SeedIds: [.. members.Where(m => effectiveIds.Contains(m.MangaBakaId)).Select(m => m.MangaBakaId)],
                Picks: Claim(picks, index, hydrated, claimed)));
            centroids.Add(centroid);
        }

        return new BuiltGroups(groups, centroids);
    }

    /// <summary>
    /// A rail's titles, skipping anything an earlier rail already showed and stopping at
    /// <see cref="PicksPerGroup"/>. Mutates <paramref name="claimed"/>, which is the point: it is
    /// the running set of what the page has spent.
    /// </summary>
    private static List<MangaBakaRecommendation> Claim(
        List<int> picks,
        VectorIndex index,
        IReadOnlyDictionary<long, MangaBakaRecommendation> hydrated,
        HashSet<long> claimed)
    {
        var rail = new List<MangaBakaRecommendation>(PicksPerGroup);
        foreach (var row in picks)
        {
            var id = index.IdAt(row);
            if (claimed.Contains(id) || !hydrated.TryGetValue(id, out var item))
            {
                continue;
            }

            claimed.Add(id);
            rail.Add(item);
            if (rail.Count == PicksPerGroup)
            {
                break;
            }
        }

        return rail;
    }

    /// <summary>
    /// The nearest rows to a group's centre that the reader does not already own, deepest-first up
    /// to <see cref="PickPool"/>. Hits arrive nearest-first, so this keeps the closest of them.
    /// </summary>
    private static List<int> Scan(
        VectorIndex index, float[] centroid, FilterPlan plan, HashSet<int> owned,
        HashSet<long> suppressed, CancellationToken ct)
    {
        var picks = new List<int>();
        foreach (var (row, _) in index.Search(centroid, plan, GroupScan, ct))
        {
            if (!owned.Contains(row) && !suppressed.Contains(index.IdAt(row)))
            {
                picks.Add(row);
                if (picks.Count == PickPool)
                {
                    break;
                }
            }
        }

        return picks;
    }

    /// <summary>
    /// The series least like the rest of the library. Drawn from what no group claimed, because with
    /// overlapping groups that set is the answer to the question the card asks; when every series
    /// landed in a group it falls back to the one furthest from all of their centres.
    /// </summary>
    private static (TasteMember?, double?) OddOneOut(
        List<Point> points,
        IReadOnlyList<TasteGroupMining.Group> mined,
        IReadOnlyList<float[]> centroids)
    {
        if (centroids.Count == 0)
        {
            return (null, null);
        }

        var claimed = mined.SelectMany(g => g.Members).ToHashSet();
        var pool = Enumerable.Range(0, points.Count).Where(i => !claimed.Contains(i)).ToList();
        if (pool.Count == 0)
        {
            pool = [.. Enumerable.Range(0, points.Count)];
        }

        var worst = pool
            .Select(i => (Index: i, Similarity: centroids.Max(c => TasteClustering.Dot(points[i].Vector, c))))
            .OrderBy(x => x.Similarity)
            .ThenBy(x => points[x.Index].SeriesId)
            .First();

        var point = points[worst.Index];
        return (new TasteMember(point.SeriesId, point.Title, point.CoverUrl, point.MangaBakaId), worst.Similarity);
    }

    /// <summary>
    /// Every non-spoiler tag name on a row, whatever its weight or category. Labels want the whole
    /// list; <see cref="FacetsOf"/> is the one that has to be picky.
    /// </summary>
    private static string[] LabelTagsOf(
        VectorIndex index, IReadOnlyDictionary<int, TagInfo> vocab, int row) =>
        [.. TagMath.Unpack(index.TagsAt(row))
            .Select(t => vocab.TryGetValue(t.Id, out var info) ? info : null)
            .Where(info => info is { IsSpoiler: false, Name.Length: > 0 })
            .Select(info => info!.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Where the reader's centre sat, quarter by quarter.
    ///
    /// <para>
    /// Dated by when each series was first read, not by its release year. Kavita-imported rows are
    /// excluded upstream by <see cref="FirstReadAtAsync"/>: an import stamps a whole back catalogue
    /// with one date, which would show as a reader who discovered everything they own on a Tuesday.
    /// </para>
    /// </summary>
    private static (IReadOnlyList<TasteDriftPoint>, string?) Drift(
        List<Point> points,
        Dictionary<long, string[]> tagsById)
    {
        var dated = points.Where(p => p.FirstReadAt is not null).ToList();
        if (dated.Count < MinBucketSeries * 2)
        {
            return ([], "discover.tasteInsights.driftNeedsHistory");
        }

        var buckets = dated
            .GroupBy(p => Quarter(p.FirstReadAt!.Value))
            .Where(g => g.Count() >= MinBucketSeries)
            .OrderBy(g => g.Key)
            .ToList();

        if (buckets.Count < 2)
        {
            return ([], "discover.tasteInsights.driftNeedsSpread");
        }

        var centres = buckets
            .Select(b => (Bucket: b.Key, Members: b.ToList(), Centre: TasteClustering.Centroid([.. b.Select(p => p.Vector)])))
            .Where(x => x.Centre is not null)
            .ToList();

        if (centres.Count < 2)
        {
            return ([], "discover.tasteInsights.driftNeedsSpread");
        }

        var drift = new List<TasteDriftPoint>(centres.Count);
        for (var i = 0; i < centres.Count; i++)
        {
            var (bucket, members, centre) = centres[i];
            var nearest = members
                .OrderByDescending(m => TasteClustering.Dot(m.Vector, centre!))
                .ThenBy(m => m.SeriesId)
                .Take(ExamplesPerQuarter)
                .Select(m => new TasteMember(m.SeriesId, m.Title, m.CoverUrl, m.MangaBakaId))
                .ToList();

            drift.Add(new TasteDriftPoint(
                Bucket: bucket,
                SeriesCount: members.Count,
                SimilarityToStart: TasteClustering.Dot(centre!, centres[0].Centre!),
                SimilarityToPrevious: i == 0 ? 1 : TasteClustering.Dot(centre!, centres[i - 1].Centre!),
                // Against the other quarters: what changed is the question, not what is common
                // throughout.
                DistinctiveTags: Distinctive(
                    TagShares([.. members.Select(m => tagsById[m.MangaBakaId])]),
                    TagShares([.. centres
                        .Where((_, other) => other != i)
                        .SelectMany(x => x.Members)
                        .Select(p => tagsById[p.MangaBakaId])])),
                Example: nearest[0],
                Examples: nearest));
        }

        return (drift, null);
    }

    private static string Quarter(DateTime at) =>
        $"{at.Year} Q{(at.Month - 1) / 3 + 1}";

    /// <summary>Share of a set of series carrying each tag.</summary>
    private static Dictionary<string, double> TagShares(IReadOnlyList<string[]> perSeries)
    {
        var counts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (perSeries.Count == 0)
        {
            return counts;
        }

        foreach (var tags in perSeries)
        {
            foreach (var tag in tags.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                counts[tag] = counts.GetValueOrDefault(tag) + 1;
            }
        }

        foreach (var tag in counts.Keys.ToList())
        {
            counts[tag] /= perSeries.Count;
        }

        return counts;
    }

    /// <summary>
    /// The tags that separate one set from the rest. Ranked by lift over the comparison set rather
    /// than by frequency, which is the entire difference between "what this stretch was" and "what
    /// this reader likes": a reader whose every series is romance gets quarters labelled by whatever
    /// is <em>not</em> romance.
    /// <para>
    /// <paramref name="rest"/> must exclude the subset itself. Comparing a set against a baseline it
    /// makes up most of drives every lift to 1 and returns nothing.
    /// </para>
    /// </summary>
    private static IReadOnlyList<string> Distinctive(
        Dictionary<string, double> subset, Dictionary<string, double> rest)
    {
        return [.. subset
            .Where(kv => kv.Value >= 0.34) // present in a third of the set, or it labels nothing
            .Select(kv => (kv.Key, Lift: kv.Value / Math.Max(rest.GetValueOrDefault(kv.Key), 0.02)))
            .Where(x => x.Lift > 1.15)
            .OrderByDescending(x => x.Lift)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Take(LabelTags)
            .Select(x => x.Key)];
    }

    private sealed record LibraryRow(
        int SeriesId,
        string Title,
        long MangaBakaId,
        string? CoverPath,
        DateTime? LastMetadataRefresh,
        List<string> Genres,
        string? Type);

    private static async Task<List<LibraryRow>> LibraryRowsAsync(MakiDbContext db, CancellationToken ct) =>
        await db.Series
            .Where(s => s.MangaBakaId != null && s.Incognito != IncognitoMode.Full)
            .Select(s => new LibraryRow(
                s.Id, s.Title, (long)s.MangaBakaId!.Value, s.CoverPath, s.LastMetadataRefresh, s.Genres, s.Type))
            .ToListAsync(ct);

    /// <summary>What the shelf picks need to know about each series beyond its vector.</summary>
    private sealed record ShelfState(
        Dictionary<int, ReadingStatus> Status,
        HashSet<int> FromRecommendation);

    private static async Task<ShelfState> ShelfStateAsync(MakiDbContext db, int userId, CancellationToken ct)
    {
        var states = await db.UserSeriesStates.IgnoreQueryFilters()
            .Where(s => s.UserId == userId)
            .Select(s => new { s.SeriesId, s.Status, s.AddedFrom })
            .ToListAsync(ct);

        return new ShelfState(
            states.GroupBy(s => s.SeriesId).ToDictionary(g => g.Key, g => g.First().Status),
            [.. states.Where(s => s.AddedFrom == "recommendation").Select(s => s.SeriesId)]);
    }

    /// <summary>
    /// When each series was first read, for the drift buckets.
    ///
    /// <para>
    /// Kavita-imported rows are excluded on the marker they carry (<c>Completed</c> with a zero
    /// <c>PageCount</c>): the import knows what was read but not when, so it dates a whole back
    /// catalogue to the day of the import. Left in, a reader who imported once would appear to have
    /// formed their entire taste in a single quarter.
    /// </para>
    /// </summary>
    private static async Task<Dictionary<int, DateTime>> FirstReadAtAsync(
        MakiDbContext db, int userId, CancellationToken ct) =>
        await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UserId == userId && p.Completed && !p.Watched && p.PageCount > 0)
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, At = g.Min(p => p.UpdatedAt) })
            .ToDictionaryAsync(x => x.SeriesId, x => x.At, ct);
}
