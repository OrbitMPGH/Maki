using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Recommendations;
using Maki.Data.Identity;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.CoRead;
using Maki.Metadata.RecoGraph;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// How behavioural seed weights reach the recommender, and what they do to the pool cache. The scan
/// itself belongs to <c>SemanticRecommender</c>; what is under test here is the dictionary handed to
/// it and the cache key derived from the same numbers.
/// </summary>
public class RecommendationServiceTasteTests : IDisposable
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>Records the seed weights each scan was given, so a test can assert on them.</summary>
    private sealed class CapturingRecommender() : SemanticRecommender(
        new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base),
        new MangaBakaDumpOptions("", ""),
        new EmbeddingStore(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base)),
        null!,
        null!,
        RecoGraphTuning.Default,
        null!,
        CoReadTuning.Default,
        NullLogger<SemanticRecommender>.Instance)
    {
        public readonly List<IReadOnlyDictionary<long, double>?> Seen = [];
        public readonly List<IReadOnlyDictionary<long, double>?> SeenAvoid = [];
        public readonly List<IReadOnlyList<long>> SeenSeeds = [];

        public override bool IsReady() => true;

        /// <summary>The real one reads the vector index, which these tests hand in as null.</summary>
        public override Task<IReadOnlyDictionary<long, int>> FranchisesAsync(
            IReadOnlyCollection<long> ids, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<long, int>>(new Dictionary<long, int>());

        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            int limit, RecommendationFilters? filters = null, double obscurity = 0,
            IReadOnlyDictionary<long, double>? seedWeights = null,
            IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
            IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
            bool? feel = null,
            CancellationToken ct = default,
            bool useRanker = false, bool rankerOnLanes = false)
        {
            Seen.Add(seedWeights);
            SeenAvoid.Add(avoidWeights);
            SeenSeeds.Add([.. seedIds]);
            IReadOnlyList<MangaBakaRecommendation> result =
            [
                new("77", "Title", null, null, null, SeriesStatus.Completed, 80, null, [], [], false, null, null)
            ];
            return Task.FromResult(result);
        }
    }

    /// <summary>A store that reports the dump present and contributes no relations of its own.</summary>
    private sealed class EmptyStore() : MangaBakaLocalStore(
        new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance)
    {
        /// <summary>Content rating per catalogue id, for the ceiling check on chosen seeds.</summary>
        public Dictionary<long, string> Ratings { get; } = [];

        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetByIdsAsync(
            IReadOnlyList<long> ids, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>(ids
                .Where(id => Ratings.TryGetValue(id, out var rating) &&
                             (contentRatings is null || contentRatings.Contains(rating)))
                .Select(id => new MangaBakaRecommendation(
                    id.ToString(System.Globalization.CultureInfo.InvariantCulture), "Title", null, null, null,
                    SeriesStatus.Completed, 80, null, [], [], false, null, null))
                .ToList());

        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetRelatedAsync(
            IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds,
            IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>([]);
    }

    private (RecommendationService Service, CapturingRecommender Recommender) Service(
        FakeAppSettings? settings = null, TasteTuning? tuning = null, EmptyStore? store = null)
    {
        var recommender = new CapturingRecommender();
        var effectiveTuning = tuning ?? TasteTuning.Default;
        var effectiveSettings = settings ?? new FakeAppSettings();
        var service = new RecommendationService(
            _db.ScopeFactory(),
            store ?? new EmptyStore(),
            recommender,
            new SeedWeightService(
                new BehavioralTasteService(effectiveTuning), effectiveTuning, effectiveSettings),
            effectiveSettings,
            NullLogger<RecommendationService>.Instance);
        return (service, recommender);
    }

    private int SeedSeries(int mangaBakaId) =>
        _db.SeedSeries($"Series {mangaBakaId}", configure: s => s.MangaBakaId = mangaBakaId);

    private void SeedFinished(int seriesId, int chapters = 40, DateTime? readAt = null)
    {
        using var db = _db.NewContext();
        var files = new ChapterFile[chapters];
        for (var i = 0; i < chapters; i++)
        {
            files[i] = new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}-{i + 1}.cbz", DateAdded = Now };
        }

        db.ChapterFiles.AddRange(files);
        db.SaveChanges();

        var chapterRows = new Chapter[chapters];
        for (var i = 0; i < chapters; i++)
        {
            chapterRows[i] = new Chapter { SeriesId = seriesId, Number = i + 1, ChapterFileId = files[i].Id };
        }

        db.Chapters.AddRange(chapterRows);
        db.SaveChanges();

        var progress = new ChapterProgress[chapters];
        for (var i = 0; i < chapters; i++)
        {
            progress[i] = new ChapterProgress
            {
                UserId = 1,
                SeriesId = seriesId,
                ChapterId = chapterRows[i].Id,
                PageCount = 20,
                Completed = true,
                ReadSeconds = 600,
                StartedAt = readAt ?? Now,
                UpdatedAt = readAt ?? Now
            };
        }

        db.ChapterProgress.AddRange(progress);
        db.SaveChanges();
    }

    private void SeedRating(int seriesId, int rating)
    {
        using var db = _db.NewContext();
        var state = db.UserSeriesStates.FirstOrDefault(s => s.UserId == 1 && s.SeriesId == seriesId);
        if (state is null)
        {
            state = new Maki.Data.Identity.UserSeriesState { UserId = 1, SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }

        state.Rating = rating;
        db.SaveChanges();
    }

    [Fact]
    public async Task Reading_history_weights_an_unrated_seed()
    {
        SeedFinished(SeedSeries(101));
        SeedSeries(202);

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        var weights = Assert.Single(recommender.Seen);
        Assert.NotNull(weights);
        Assert.True(weights[101] > TasteWeights.Neutral);
        Assert.False(weights.ContainsKey(202));
    }

    [Fact]
    public async Task Old_reading_fades_on_the_whole_shelf_and_not_on_chosen_seeds()
    {
        SeedFinished(SeedSeries(101));
        var old = SeedSeries(202);
        SeedFinished(old, readAt: Now.AddDays(-360));
        SeedRating(old, 10);
        SeedSeries(303);

        var (service, recommender) = Service(tuning: TasteTuning.Default with { ShelfHalfLifeDays = 180 });
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));
        await service.GetAsync(new RecommendationRequest(SeedIds: [101, 202]), new TestCurrentUser(1));

        var shelf = recommender.Seen[0]!;
        var chosen = recommender.Seen[1]!;
        Assert.InRange(shelf[202] / shelf[101], 0.2, 0.4);
        Assert.Equal(2.0, chosen[202]);
        Assert.Equal(chosen[101] + chosen[202], shelf[101] + shelf[202], 1);
        Assert.False(shelf.ContainsKey(303));
    }

    [Fact]
    public async Task A_rating_survives_the_reading_history_untouched()
    {
        var seriesId = SeedSeries(101);
        SeedFinished(seriesId);
        SeedRating(seriesId, 7);

        // Seven and not three: a rating at or below AvoidRatingCeiling leaves the positive
        // population altogether, so it could not show this even if the blend were wrong.
        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        // RatingBlendAlpha ships at 1, so behaviour fills gaps and never argues with an explicit score.
        var weights = Assert.Single(recommender.Seen);
        Assert.Equal(7 / 5.0, weights![101]);
    }

    [Fact]
    public async Task A_low_rating_leaves_the_seeds_and_joins_the_avoided_set()
    {
        var seriesId = SeedSeries(101);
        // Read to the end, which is what would otherwise weight it back up: the row has to leave the
        // positive population before it is weighed, not have its weight removed afterwards.
        SeedFinished(seriesId);
        SeedRating(seriesId, 4);
        SeedRating(SeedSeries(202), 8);

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        var weights = Assert.Single(recommender.Seen);
        Assert.False(weights!.ContainsKey(101));
        Assert.DoesNotContain(101L, recommender.SeenSeeds[0]);
        Assert.Equal(RecommendationFeedbackPolicy.AvoidStrength(4), Assert.Single(recommender.SeenAvoid)![101]);
    }

    [Fact]
    public async Task A_neutral_rating_stays_a_positive_seed()
    {
        var seriesId = SeedSeries(101);
        SeedRating(seriesId, 5);

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        Assert.Equal(TasteWeights.Neutral, Assert.Single(recommender.Seen)![101]);
        // Nothing to avoid, so the service hands in null rather than an empty dictionary.
        Assert.Null(Assert.Single(recommender.SeenAvoid));
    }

    [Fact]
    public async Task A_thumbs_down_avoids_a_title_that_is_not_in_the_library()
    {
        SeedRating(SeedSeries(101), 8);
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = 777, Sentiment = RecommendationSentiment.Disliked
            });
            db.SaveChanges();
        }

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        Assert.Equal(1.0, Assert.Single(recommender.SeenAvoid)![777]);
        Assert.DoesNotContain(777L, recommender.SeenSeeds[0]);
        Assert.False(Assert.Single(recommender.Seen)!.ContainsKey(777));
    }

    [Fact]
    public async Task Ignoring_a_source_takes_it_out_of_the_avoided_set_too()
    {
        var seriesId = SeedSeries(101);
        SeedRating(seriesId, 2);
        using (var db = _db.NewContext())
        {
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride
            {
                UserId = 1, ProviderId = 101, IgnoreAsSeed = true
            });
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = 888, Sentiment = RecommendationSentiment.Disliked
            });
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride
            {
                UserId = 1, ProviderId = 888, IgnoreAsSeed = true
            });
            db.SaveChanges();
        }

        SeedRating(SeedSeries(202), 8);
        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        // "Stop steering by this" is one answer, not two: it has to remove the title from the
        // avoided set as well, or excluding a badly-rated title would leave its penalty behind.
        Assert.Null(Assert.Single(recommender.SeenAvoid));
    }

    [Fact]
    public async Task A_thumbs_down_invalidates_the_cached_pool()
    {
        SeedRating(SeedSeries(101), 8);

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = 777, Sentiment = RecommendationSentiment.Disliked
            });
            db.SaveChanges();
        }

        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        // Without the avoided set in the cache key a dislike would sit invisible for twelve hours.
        Assert.Equal(2, recommender.Seen.Count);
    }

    [Fact]
    public async Task The_kill_switch_restores_rating_only_weighting()
    {
        var rated = SeedSeries(101);
        SeedRating(rated, 8);
        SeedFinished(SeedSeries(202));

        var settings = new FakeAppSettings();
        await settings.SetAsync(SettingKeys.RecommendationsTasteWeighting, "false");

        var (service, recommender) = Service(settings);
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        var weights = Assert.Single(recommender.Seen);
        Assert.Equal(new Dictionary<long, double> { [101] = 8 / 5.0 }, weights);
    }

    [Fact]
    public async Task A_second_call_on_the_same_day_is_served_from_the_cached_pool()
    {
        // The weights are part of the cache key. Quantizing them is what stops a day's reading from
        // invalidating a 12-hour pool and turning every request into a fresh index scan.
        SeedFinished(SeedSeries(101));

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        Assert.Single(recommender.Seen);
    }

    [Fact]
    public async Task Ignoring_a_source_drops_it_from_automatic_seeds_but_not_from_more_like_this()
    {
        SeedSeries(101);
        SeedSeries(202);
        using (var db = _db.NewContext())
        {
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride
            {
                UserId = 1, ProviderId = 101, IgnoreAsSeed = true
            });
            db.SaveChanges();
        }

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));
        // Asking "more like this" about a title is a deliberate one-off. Excluding it from the
        // inferred profile is not a reason to refuse the question.
        await service.GetAsync(new RecommendationRequest(SeedIds: [101]), new TestCurrentUser(1));

        Assert.Equal(2, recommender.Seen.Count);
        var automatic = Assert.IsAssignableFrom<IReadOnlyList<long>>(recommender.SeenSeeds[0]);
        Assert.Equal([202L], automatic);
        Assert.Equal([101L], recommender.SeenSeeds[1]);
    }

    [Fact]
    public async Task More_like_this_accepts_a_catalogue_seed_that_is_not_in_the_library()
    {
        // The Discover hero asks "more like this" about a recommendation, which is by definition
        // not owned. Filtering chosen seeds down to shelf titles left the request with none.
        SeedSeries(101);

        var (service, recommender) = Service(store: new EmptyStore { Ratings = { [909] = "safe" } });
        await service.GetAsync(new RecommendationRequest(SeedIds: [909]), new TestCurrentUser(1));

        Assert.Equal([909L], Assert.Single(recommender.SeenSeeds));
    }

    [Fact]
    public async Task A_thumbs_up_seeds_a_title_that_is_not_in_the_library()
    {
        // The point of the action: a rating can only describe something already on the shelf, so
        // without this there is no way to say "more like that" about a recommendation.
        SeedSeries(101);
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = 777, Sentiment = RecommendationSentiment.Liked
            });
            db.SaveChanges();
        }

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        Assert.Equal([101L, 777L], recommender.SeenSeeds[0]);
        var weights = Assert.Single(recommender.Seen);
        Assert.Equal(RecommendationFeedbackPolicy.LikedWeight, weights![777]);
    }

    [Fact]
    public async Task A_thumbs_up_is_never_recommended_back_under_chosen_seeds()
    {
        // The recent-activity rail passes its own seeds, so the liked title is not a seed there and
        // the seed exclusion that keeps it out of the Recommended tab never applies.
        SeedSeries(101);
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = 77, Sentiment = RecommendationSentiment.Liked
            });
            db.SaveChanges();
        }

        var (service, _) = Service();
        var result = await service.GetAsync(new RecommendationRequest(SeedIds: [101]), new TestCurrentUser(1));

        Assert.Empty(result.Similar);
    }

    [Fact]
    public async Task A_thumbs_up_loses_to_an_explicit_top_rating_on_the_same_work()
    {
        var seriesId = SeedSeries(101);
        SeedRating(seriesId, 10);
        using (var db = _db.NewContext())
        {
            db.RecommendationFeedback.Add(new RecommendationFeedback
            {
                UserId = 1, ProviderId = 101, Sentiment = RecommendationSentiment.Liked
            });
            db.SaveChanges();
        }

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        var weights = Assert.Single(recommender.Seen);
        Assert.Equal(10 / 5.0, weights![101]);
    }

    [Fact]
    public async Task Two_users_with_the_same_inputs_share_one_pool()
    {
        // The pool is keyed on the seeds, not on who asked. Naming the user in the key would give
        // every reader with identical seeds a private copy of the same 200 rows and thrash
        // CacheSlots, so this is the case that has to stay a single scan.
        var other = _db.SeedUser("other");
        var seriesId = SeedSeries(101);
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.AddRange(
                new UserSeriesState { UserId = 1, SeriesId = seriesId, Rating = 5, UpdatedAt = Now },
                new UserSeriesState { UserId = other, SeriesId = seriesId, Rating = 5, UpdatedAt = Now });
            db.SaveChanges();
        }

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(other));

        Assert.Single(recommender.Seen);
    }

    [Fact]
    public async Task Two_users_do_not_evict_each_others_pools()
    {
        // Behavioural weights make every user's cache key distinct, so a single cache slot would
        // recompute on every alternating request.
        var other = _db.SeedUser("other");
        var seriesId = SeedSeries(101);
        SeedFinished(seriesId);
        using (var db = _db.NewContext())
        {
            db.UserSeriesStates.Add(
                new UserSeriesState { UserId = other, SeriesId = seriesId, Rating = 5, UpdatedAt = Now });
            db.SaveChanges();
        }

        var (service, recommender) = Service();
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(other));
        await service.GetAsync(new RecommendationRequest(), new TestCurrentUser(1));

        Assert.Equal(2, recommender.Seen.Count);
    }

    // A chosen seed comes from the request body, and its title and cover are copied onto every pick it
    // explains; one over the caller's content ceiling leaked both (bug hunt L21-01).
    [Fact]
    public async Task A_chosen_seed_over_the_callers_content_ceiling_is_dropped()
    {
        var store = new EmptyStore { Ratings = { [500] = "pornographic", [501] = "safe" } };
        var (service, recommender) = Service(store: store);

        await service.GetAsync(new RecommendationRequest(SeedIds: [500, 501]),
            new TestCurrentUser(1, maxContentRating: "safe"));

        Assert.Equal([501L], Assert.Single(recommender.SeenSeeds));
    }
}
