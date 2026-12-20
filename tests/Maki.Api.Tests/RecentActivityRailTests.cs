using Maki.Metadata.CoRead;
using Maki.Metadata.RecoGraph;
namespace Maki.Api.Tests;
public class RecentActivityRailTests : IDisposable {
    private static readonly DateTime Now = new(2026, 8, 28, 12, 0, 0, DateTimeKind.Utc);
    private readonly TestDb _db = new();
    public RecentActivityRailTests() => _db.SeedUser();
    public void Dispose() => _db.Dispose();
    private sealed class CapturingRecommender() : SemanticRecommender(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base), new MangaBakaDumpOptions("", ""), new EmbeddingStore(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base)), null!, null!, RecoGraphTuning.Default, null!, CoReadTuning.Default, NullLogger<SemanticRecommender>.Instance) {
        public readonly List<IReadOnlyCollection<long>> Seen = [];
        public Dictionary<long, int> Franchises { get; } = [];
        public override bool IsReady() => true;
        public override Task<IReadOnlyDictionary<long, int>> FranchisesAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<long, int>>(ids.Where(Franchises.ContainsKey).ToDictionary(id => id, id => Franchises[id]));
        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetSimilarAsync(IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, int limit, RecommendationFilters? filters = null, double obscurity = 0, IReadOnlyDictionary<long, double>? seedWeights = null, IReadOnlyDictionary<long, double>? avoidWeights = null, double diversity = 0,
            EmbeddingMath.Weights? weights = null, bool coGraph = true, bool coRead = true,
            bool taste = true, bool ease = true, ICollection<EmbeddingMath.CandidateFeatures>? features = null, double? graphWeight = null,
            IReadOnlyDictionary<long, double>? demote = null, bool common = false, bool lanes = false,
            bool? feel = null,
            CancellationToken ct = default) { Seen.Add(seedIds); IReadOnlyList<MangaBakaRecommendation> result = [.. Enumerable.Range(5001, 50).Select(i => Pick(i))]; return FromResult(result); }
    }
    private sealed class RelatingStore(int relations, string? relatedTo = null) : MangaBakaLocalStore(new MangaBakaDumpOptions("", ""), NullLogger<MangaBakaLocalStore>.Instance) {
        public override Task<bool> IsAvailableAsync(CancellationToken ct = default) => FromResult(true);
        public override Task<IReadOnlyList<MangaBakaRecommendation>> GetRelatedAsync(IReadOnlyCollection<long> seedIds, IReadOnlyCollection<long> excludeIds, IReadOnlyList<string>? contentRatings = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MangaBakaRecommendation>>([.. Enumerable.Range(9001, relations).Select(i => Pick(i, "Sequel", relatedTo: relatedTo))]);
    }
    private static MangaBakaRecommendation Pick(int id, string? relation = null, string? because = null, IReadOnlyList<string>? tags = null, IReadOnlyList<string>? genres = null, string? relatedTo = null) => new($"{id}", $"Pick {id}", null, null, null, SeriesStatus.Completed, 80, null, genres ?? [], tags ?? [], false, relation, relatedTo, because);
    private (RecentActivityRailService Rail, CapturingRecommender Recommender) Service(int relations = 0, string? relatedTo = null) {
        var recommender = new CapturingRecommender();
        var settings = new FakeAppSettings();
        var recommendations = new RecommendationService(_db.ScopeFactory(), new RelatingStore(relations, relatedTo), recommender, new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings), settings, NullLogger<RecommendationService>.Instance);
        var rail = new RecentActivityRailService(_db.ScopeFactory(), recommendations, new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings), NullLogger<RecentActivityRailService>.Instance);
        return (rail, recommender);
    }
    private int SeedRead(int mangaBakaId, DateTime readAt, Action<Series>? configure = null, int unread = 0, bool bulkMarked = false) {
        var seriesId = _db.SeedSeries($"Series {mangaBakaId}", configure: s => { s.MangaBakaId = mangaBakaId; configure?.Invoke(s); });
        using var db = _db.NewContext();
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = $"{seriesId}.cbz", DateAdded = readAt };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1, ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        for (var i = 0; i < unread; i++) {
            db.Chapters.Add(new Chapter { SeriesId = seriesId, Number = i + 2, ChapterFileId = file.Id });
        }
        if (unread > 0) { db.SaveChanges(); }
        db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = chapter.Id, PageCount = 20, Completed = true, BulkMarked = bulkMarked, ReadSeconds = 600, StartedAt = readAt, UpdatedAt = readAt, });
        db.SaveChanges();
        return seriesId;
    }
    [Fact] public async Task Nothing_read_means_no_rail() { _db.SeedSeries("Never opened", configure: s => s.MangaBakaId = 101); var (rail, recommender) = Service(); Null(await rail.GetAsync(new TestCurrentUser(1), refresh: false)); Empty(recommender.Seen); }
    [Fact] public async Task Seeds_are_the_most_recently_read_series_newest_first() {
        SeedRead(101, Now.AddDays(-30));
        SeedRead(202, Now.AddDays(-1));
        SeedRead(303, Now.AddDays(-10));
        var (rail, recommender) = Service();
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        NotNull(result);
        Equal([101, 202, 303], recommender.Seen.Single().Order());
        Equal("discover.rail.becauseYouRead", result.Subtitle);
        Equivalent(new { list = "{list}" }, result.SubtitleArgs);
        Equal(["Series 202", "Series 303", "Series 101"], result.SubtitleTitles);
        Equal(0, result.SubtitleMore);
    }
    [Fact] public async Task Ignored_disliked_and_low_rated_titles_do_not_seed_the_rail() {
        SeedRead(101, Now.AddDays(-30));
        SeedRead(202, Now.AddDays(-1));
        SeedRead(303, Now.AddDays(-2));
        var lowRated = SeedRead(404, Now.AddDays(-3));
        _db.Do(db =>
{
db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride { UserId = 1, ProviderId = 202, IgnoreAsSeed = true });
            db.RecommendationFeedback.Add(new RecommendationFeedback { UserId = 1, ProviderId = 303, Sentiment = RecommendationSentiment.Disliked, Revision = 1 });
            db.UserSeriesStates.Single(s => s.UserId == 1 && s.SeriesId == lowRated).Rating = 2;
});
        var (rail, recommender) = Service();
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        NotNull(result);
        Equal([101], recommender.Seen.Single());
        Equal(["Series 101"], result.SubtitleTitles);
    }
    [Fact] public async Task Only_the_latest_few_series_seed_the_rail() {
        var read = RecentActivityRailService.SeedCount * 2;
        for (var i = 0; i < read; i++) { SeedRead(100 + i, Now.AddDays(-i)); }
        var (rail, recommender) = Service();
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        Equal(Enumerable.Range(100, RecentActivityRailService.SeedCount).Select(id => (long)id), recommender.Seen.Single().Order());
        Equal("discover.rail.becauseYouRead", result!.Subtitle);
        NotNull(result.SubtitleTitles);
        NotEmpty(result.SubtitleTitles);
        Equal(Enumerable.Range(100, result.SubtitleTitles.Count).Select(id => $"Series {id}"), result.SubtitleTitles);
        Equal(RecentActivityRailService.SeedCount, result.SubtitleTitles.Count + result.SubtitleMore);
    }
    [Fact] public async Task A_fully_incognito_series_never_seeds_the_rail() {
        SeedRead(101, Now.AddDays(-1), s => s.Incognito = IncognitoMode.Full);
        SeedRead(202, Now.AddDays(-5));
        var (rail, recommender) = Service();
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        Equal([202], recommender.Seen.Single().Order());
        Equal("discover.rail.becauseYouRead", result!.Subtitle);
        Equal(["Series 202"], result.SubtitleTitles);
    }
    [Fact] public async Task A_series_the_catalogue_does_not_know_never_seeds_the_rail() {
        SeedRead(101, Now.AddDays(-5));
        var unmatched = _db.SeedSeries("Unmatched", configure: s => s.MangaBakaId = null);
        _db.Do(db =>
{
var file = new ChapterFile { SeriesId = unmatched, RelativePath = "u.cbz", DateAdded = Now };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var chapter = new Chapter { SeriesId = unmatched, Number = 1, ChapterFileId = file.Id };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = unmatched, ChapterId = chapter.Id, PageCount = 20, Completed = true, StartedAt = Now, UpdatedAt = Now, });
});
        var (rail, recommender) = Service();
        await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        Equal([101], recommender.Seen.Single().Order());
    }
    [Fact] public async Task Another_users_reading_does_not_seed_the_rail() { var other = _db.SeedUser("other"); SeedRead(101, Now.AddDays(-1)); var (rail, recommender) = Service(); Null(await rail.GetAsync(new TestCurrentUser(other), refresh: false)); Empty(recommender.Seen); }
    [Fact] public async Task Relations_lead_the_rail_but_cannot_take_it_over() {
        SeedRead(101, Now.AddDays(-1));
        var (rail, _) = Service(relations: 20);
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        NotNull(result);
        Equal(RecentActivityRailService.MaxRelated, result.Items.Count(i => i.RelationKind is not null));
        Equal(RecentActivityRailService.RailSize, result.Items.Count);
        All(result.Items.Take(RecentActivityRailService.MaxRelated), i => NotNull(i.RelationKind));
    }
    [Fact] public async Task One_seeds_relations_cannot_fill_the_lead_of_the_rail() {
        SeedRead(101, Now.AddDays(-1));
        var (rail, _) = Service(relations: 20, relatedTo: "Series 101");
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        NotNull(result);
        Equal(RecentActivityRailService.MaxRelatedPerFranchise, result.Items.Count(i => i.RelationKind is not null));
        All(result.Items.Skip(RecentActivityRailService.MaxRelatedPerFranchise), i => Null(i.RelationKind));
        Equal(RecentActivityRailService.RailSize, result.Items.Count);
    }
    [Fact] public async Task Relations_are_grouped_on_the_franchise_not_the_seed_title() {
        SeedRead(101, Now.AddDays(-1));
        var (rail, recommender) = Service(relations: 20);
        foreach (var id in Enumerable.Range(9001, 20)) { recommender.Franchises[id] = 7; }
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        NotNull(result);
        Equal(RecentActivityRailService.MaxRelatedPerFranchise, result.Items.Count(i => i.RelationKind is not null));
    }
    [Fact] public async Task One_franchise_cannot_own_a_run_of_the_similarity_picks() {
        SeedRead(101, Now.AddDays(-1));
        var (rail, recommender) = Service();
        foreach (var id in Enumerable.Range(5001, 10)) { recommender.Franchises[id] = 7; }
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        NotNull(result);
        Equal(2, result.Items.Take(9).Count(i => i.FranchiseId == 7));
        Equal(40, result.Items.Count);
        var positions = result.Items.Select((item, at) => (item.FranchiseId, At: at)).Where(x => x.FranchiseId == 7).Select(x => x.At).ToList();
        NotEmpty(positions);
        All(positions.Zip(positions.Skip(1)), pair => True(pair.Second - pair.First >= 8));
    }
    [Fact] public async Task The_rail_carries_its_seeds_for_the_expanded_view() {
        SeedRead(101, Now.AddDays(-1));
        var (rail, _) = Service();
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        Equal(RecentActivityRailService.RailKey, result!.Key);
        Equal(RecentActivityRailService.RailFeed, result.Feed);
        Equal([101], result.SeedIds!);
    }
    [Fact] public async Task Dropped_on_hold_and_bulk_marked_series_do_not_seed_the_rail() {
        SeedRead(101, Now.AddDays(-20));
        var dropped = SeedRead(202, Now.AddDays(-1));
        var onHold = SeedRead(303, Now.AddDays(-2));
        SeedRead(404, Now.AddHours(-1), bulkMarked: true);
        _db.Do(db =>
{
db.UserSeriesStates.Single(s => s.UserId == 1 && s.SeriesId == dropped).Status = ReadingStatus.Dropped; db.UserSeriesStates.Single(s => s.UserId == 1 && s.SeriesId == onHold).Status = ReadingStatus.OnHold;
});
        var (rail, recommender) = Service();
        var result = await rail.GetAsync(new TestCurrentUser(1), refresh: false);
        NotNull(result);
        Equal([101], recommender.Seen.Single());
        Equal(["Series 101"], result.SubtitleTitles);
    }
    [Fact] public async Task Changing_reading_status_invalidates_cached_recent_seeds() {
        SeedRead(101, Now.AddDays(-10));
        var latest = SeedRead(202, Now.AddDays(-1));
        var (rail, recommender) = Service();
        NotNull(await rail.GetAsync(new TestCurrentUser(1), refresh: false));
        Equal([101, 202], recommender.Seen[^1].Order());
        using (var db = _db.NewContext()) { var statuses = new ReadingStatusService(db); await statuses.SetAsync(1, [latest], ReadingStatus.Dropped, auto: false, default); }
        NotNull(await rail.GetAsync(new TestCurrentUser(1), refresh: false));
        Equal([101], recommender.Seen[^1].Order());
    }
    [Fact] public async Task More_than_24_dropped_or_on_hold_reads_do_not_hide_older_eligible_seeds() {
        SeedRead(101, Now.AddDays(-60));
        SeedRead(102, Now.AddDays(-59));
        var excludedIds = new List<int>();
        for (var i = 0; i < 26; i++) { excludedIds.Add(SeedRead(500 + i, Now.AddDays(-1 - i))); }
        _db.Do(db =>
{
for (var i = 0; i < excludedIds.Count; i++) { var sid = excludedIds[i]; db.UserSeriesStates.Single(s => s.UserId == 1 && s.SeriesId == sid).Status = i % 2 == 0 ? ReadingStatus.Dropped : ReadingStatus.OnHold; }
});
        var (rail, recommender) = Service();
        NotNull(await rail.GetAsync(new TestCurrentUser(1), refresh: false));
        Equal([101L, 102L], recommender.Seen.Single().Order());
    }
    [Fact] public async Task Over_ceiling_duplicate_copy_does_not_leak_subtitle_when_safe_duplicate_is_eligible() {
        _db.SeedSeries("Safe Copy", configure: s => { s.MangaBakaId = 101; s.ContentRating = "safe"; });
        var matureCopy = _db.SeedSeries("Mature Secret Title", configure: s => { s.MangaBakaId = 101; s.ContentRating = "pornographic"; });
        _db.Do(db =>
{
var file = new ChapterFile { SeriesId = matureCopy, RelativePath = "mat-1.cbz", DateAdded = Now };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var ch = new Chapter { SeriesId = matureCopy, Number = 1, ChapterFileId = file.Id };
            db.Chapters.Add(ch);
            db.SaveChanges();
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = matureCopy, ChapterId = ch.Id, PageCount = 20, Completed = true, StartedAt = Now, UpdatedAt = Now, });
});
        SeedRead(202, Now.AddDays(-5));
        var (rail, recommender) = Service();
        var restricted = new TestCurrentUser(1, maxContentRating: "safe");
        var result = await rail.GetAsync(restricted, refresh: false);
        NotNull(result);
        Equal([202L], recommender.Seen.Single());
        DoesNotContain("Mature Secret Title", result.SubtitleTitles!);
    }
    [Fact] public async Task Toggling_full_incognito_immediately_invalidates_warm_recent_seeds_cache() {
        SeedRead(101, Now.AddDays(-5));
        var hidden = SeedRead(202, Now.AddDays(-1));
        var (rail, recommender) = Service();
        NotNull(await rail.GetAsync(new TestCurrentUser(1), refresh: false));
        Equal([101L, 202L], recommender.Seen[^1].Order());
        _db.Do(db => db.Series.Single(s => s.Id == hidden).Incognito = IncognitoMode.Full);
        StatsEventService.InvalidateVisibility();
        NotNull(await rail.GetAsync(new TestCurrentUser(1), refresh: false));
        Equal([101L], recommender.Seen[^1].Order());
    }
}
