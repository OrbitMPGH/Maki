using Maki.Metadata.Tests;
namespace Maki.Api.Tests;
public class AnimeSignalSeedTests : IDisposable {
    private readonly TestDb _fixture = new();
    private DumpDbBuilder? _dump;
    public void Dispose() { _dump?.Dispose(); _fixture.Dispose(); }
    private SeedWeightService Catalogued(Action<DumpDbBuilder> seed) {
        _dump = new DumpDbBuilder();
        seed(_dump);
        return new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, new FakeAppSettings(), new MangaBakaLocalStore(new MangaBakaDumpOptions(_dump.Path, GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance));
    }
    private static SeedWeightService Service(IAppSettings? settings = null) => new(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, settings ?? new FakeAppSettings());
    private void OptIn(int userId = 1, bool enabled = true) {
        using var db = _fixture.NewContext();
        db.UserSettings.Add(new UserSetting { UserId = userId, Key = SettingKeys.RecommendationsAnimeSignalsEnabled, Value = enabled ? "true" : "false", });
        db.SaveChanges();
    }
    private void SetStrength(AnimeSignalStrength strength, int userId = 1) {
        using var db = _fixture.NewContext();
        db.UserSettings.Add(new UserSetting { UserId = userId, Key = SettingKeys.RecommendationsAnimeSignalsStrength, Value = AnimeSignalPolicy.NameOf(strength), });
        db.SaveChanges();
    }
    private void Signal(long mangaBakaId, AnimeWatchStatus status, int? score, long animeId = 1, string service = "anilist", int userId = 1, long? malAnimeId = null) {
        using var db = _fixture.NewContext();
        db.AnimeSignals.Add(new AnimeSignal { UserId = userId, Service = service, AnimeId = animeId, MalAnimeId = malAnimeId, Title = $"Anime {animeId}", Score = score, Status = status, MangaBakaId = mangaBakaId, });
        db.SaveChanges();
    }
    [Fact] public async Task A_loved_anime_becomes_a_positive_seed_at_the_discounted_weight() {
        OptIn();
        Signal(500, AnimeWatchStatus.Completed, 9);
        using var db = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1));
        Contains(500L, snapshot.Effective.EligibleIds);
        Equal(0.9 * AnimeSignalPolicy.SeedScaleOf(AnimeSignalPolicy.DefaultStrength), snapshot.Effective.Weights[500], 8);
        DoesNotContain(500L, snapshot.Avoided.Keys);
        DoesNotContain(500L, snapshot.Observed.EligibleIds);
        DoesNotContain(500L, snapshot.Effective.LibraryIds);
    }
    [Fact] public async Task The_off_shelf_seed_scale_weighs_an_anime_seed_down_or_leaves_it_out() {
        OptIn();
        Signal(500, AnimeWatchStatus.Completed, 9);
        SeedWeightService Scaled(double scale) {
            var tuning = TasteTuning.Default with { OffShelfSeedScale = scale };
            return new SeedWeightService(new BehavioralTasteService(tuning), tuning, new FakeAppSettings());
        }
        using var db = _fixture.NewContext(1);
        var full = (await Service().SnapshotAsync(db, new TestCurrentUser(1))).Effective.Weights[500];
        var half = await Scaled(0.5).SnapshotAsync(db, new TestCurrentUser(1));
        var none = await Scaled(0).SnapshotAsync(db, new TestCurrentUser(1));
        Equal(full / 2, half.Effective.Weights[500], 8);
        DoesNotContain(500L, none.Effective.EligibleIds);
        DoesNotContain(500L, none.Effective.Weights.Keys);
    }
    [Fact] public async Task A_dropped_or_low_scored_anime_joins_the_avoided_set_instead() {
        OptIn();
        Signal(600, AnimeWatchStatus.Dropped, 6, animeId: 1);
        Signal(601, AnimeWatchStatus.Completed, 2, animeId: 2);
        using var db = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1));
        var share = AnimeSignalPolicy.RatingShareOf(AnimeSignalPolicy.DefaultStrength);
        Equal(AnimeSignalPolicy.DroppedStrength * share, snapshot.Avoided[600], 8);
        Equal(AnimeSignalPolicy.AvoidStrengthOfScore(2) * share, snapshot.Avoided[601], 8);
        DoesNotContain(600L, snapshot.Effective.EligibleIds);
        DoesNotContain(601L, snapshot.Effective.EligibleIds);
    }
    [Fact] public async Task One_show_listed_on_two_trackers_seeds_once() {
        OptIn();
        Signal(550, AnimeWatchStatus.Completed, 9, animeId: 101, service: "anilist", malAnimeId: 55);
        Signal(550, AnimeWatchStatus.Completed, 9, animeId: 55, service: "mal", malAnimeId: 55);
        Signal(550, AnimeWatchStatus.Completed, 5, animeId: 102, service: "anilist", malAnimeId: 56);
        using var db = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1));
        Equal(0.7 * AnimeSignalPolicy.SeedScaleOf(AnimeSignalPolicy.DefaultStrength), snapshot.Effective.Weights[550], 8);
        Single(snapshot.Effective.EligibleIds, 550L);
    }
    [Fact] public async Task Seasons_of_one_franchise_seed_at_their_average() {
        OptIn();
        Signal(560, AnimeWatchStatus.Completed, 10, animeId: 1);
        Signal(560, AnimeWatchStatus.Completed, 8, animeId: 2);
        using var db = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1));
        Equal(0.9 * AnimeSignalPolicy.SeedScaleOf(AnimeSignalPolicy.DefaultStrength), snapshot.Effective.Weights[560], 8);
    }
    [Fact] public async Task A_franchise_the_reader_cooled_on_seeds_nothing_either_way() {
        OptIn();
        Signal(570, AnimeWatchStatus.Completed, 9, animeId: 1);
        Signal(570, AnimeWatchStatus.Completed, 4, animeId: 2);
        using var db = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1));
        DoesNotContain(570L, snapshot.Effective.EligibleIds);
        DoesNotContain(570L, snapshot.Avoided.Keys);
    }
    private static readonly AnimeSignalStrength[] Levels =
        [AnimeSignalStrength.Subtle, AnimeSignalStrength.Balanced, AnimeSignalStrength.Full];
    private async Task<Dictionary<AnimeSignalStrength, SeedSnapshot>> SnapshotPerLevelAsync(long mangaBakaId, int score) {
        var snapshots = new Dictionary<AnimeSignalStrength, SeedSnapshot>();
        foreach (var level in Levels) {
            var userId = _fixture.SeedUser($"dial-{level}");
            OptIn(userId);
            SetStrength(level, userId);
            Signal(mangaBakaId, AnimeWatchStatus.Completed, score, userId: userId);
            using var db = _fixture.NewContext(userId);
            snapshots[level] = await Service().SnapshotAsync(db, new TestCurrentUser(userId));
        }
        return snapshots;
    }
    [Fact] public async Task The_strength_dial_scales_what_a_loved_anime_seeds_at() {
        var snapshots = await SnapshotPerLevelAsync(580, 9);
        var subtle = snapshots[AnimeSignalStrength.Subtle].Effective.Weights[580];
        var balanced = snapshots[AnimeSignalStrength.Balanced].Effective.Weights[580];
        var full = snapshots[AnimeSignalStrength.Full].Effective.Weights[580];
        True(subtle > 0);
        True(subtle < balanced);
        True(balanced < full);
        Equal(9 / 5.0, full, 8);
    }
    [Fact] public async Task The_strength_dial_scales_a_complaint_too() {
        var snapshots = await SnapshotPerLevelAsync(590, 1);
        var subtle = snapshots[AnimeSignalStrength.Subtle].Avoided[590];
        var balanced = snapshots[AnimeSignalStrength.Balanced].Avoided[590];
        var full = snapshots[AnimeSignalStrength.Full].Avoided[590];
        True(subtle > 0);
        True(subtle < balanced);
        True(balanced < full);
        True(snapshots[AnimeSignalPolicy.DefaultStrength].Avoided[590] < RecommendationFeedbackPolicy.AvoidStrength(1));
        Equal(AnimeSignalPolicy.AvoidStrengthOfScore(1), full, 8);
        foreach (var level in Levels) { DoesNotContain(590L, snapshots[level].Effective.EligibleIds); }
    }
    [Fact] public async Task Moving_the_dial_changes_the_fingerprint() {
        OptIn();
        Signal(595, AnimeWatchStatus.Completed, 9);
        async Task<string> FingerprintAsync() { using var db = _fixture.NewContext(1); return (await Service().SnapshotAsync(db, new TestCurrentUser(1))).Fingerprint(); }
        var atDefault = await FingerprintAsync();
        SetStrength(AnimeSignalStrength.Full);
        NotEqual(atDefault, await FingerprintAsync());
    }
    [Fact] public async Task An_unscored_completed_or_dropped_row_reaches_nothing() {
        OptIn();
        Signal(710, AnimeWatchStatus.Completed, null, animeId: 1);
        Signal(711, AnimeWatchStatus.Watching, null, animeId: 2);
        Signal(712, AnimeWatchStatus.Dropped, null, animeId: 3);
        using var db = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1));
        DoesNotContain(710L, snapshot.Effective.EligibleIds);
        DoesNotContain(711L, snapshot.Effective.EligibleIds);
        Empty(snapshot.Avoided);
    }
    [Fact] public async Task Planning_and_a_lukewarm_score_reach_nothing() {
        OptIn();
        Signal(700, AnimeWatchStatus.Planning, 10, animeId: 1);
        Signal(701, AnimeWatchStatus.Completed, 6, animeId: 2);
        using var db = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1));
        DoesNotContain(700L, snapshot.Effective.EligibleIds);
        DoesNotContain(701L, snapshot.Effective.EligibleIds);
        Empty(snapshot.Avoided);
    }
    [Fact] public async Task A_matched_manga_above_the_ceiling_never_becomes_a_seed() {
        OptIn();
        Signal(1000, AnimeWatchStatus.Completed, 9, animeId: 1);
        Signal(1001, AnimeWatchStatus.Completed, 9, animeId: 2);
        Signal(1002, AnimeWatchStatus.Completed, 1, animeId: 3);
        var service = Catalogued(dump => dump.AddSeries(1000, "Allowed", contentRating: "safe").AddSeries(1001, "Over the ceiling", contentRating: "pornographic").AddSeries(1002, "Also over it", contentRating: "pornographic"));
        using var db = _fixture.NewContext(1);
        var snapshot = await service.SnapshotAsync(db, new TestCurrentUser(1));
        Contains(1000L, snapshot.Effective.EligibleIds);
        DoesNotContain(1001L, snapshot.Effective.EligibleIds);
        DoesNotContain(1002L, snapshot.Avoided.Keys);
    }
    [Fact] public async Task Nothing_loads_until_the_reader_opts_in() { Signal(800, AnimeWatchStatus.Completed, 10); using var db = _fixture.NewContext(1); var snapshot = await Service().SnapshotAsync(db, new TestCurrentUser(1)); DoesNotContain(800L, snapshot.Effective.EligibleIds); Empty(snapshot.Effective.Weights); }
    [Fact] public async Task The_instance_switch_overrides_the_opt_in() {
        OptIn();
        Signal(810, AnimeWatchStatus.Completed, 10);
        var settings = new FakeAppSettings().Set(SettingKeys.RecommendationsAnimeSignals, "false");
        using var db = _fixture.NewContext(1);
        var snapshot = await Service(settings).SnapshotAsync(db, new TestCurrentUser(1));
        DoesNotContain(810L, snapshot.Effective.EligibleIds);
    }
    [Fact] public async Task A_library_row_wins_over_the_anime_it_was_adapted_into() {
        var seriesId = _fixture.SeedSeries("Owned", configure: s => s.MangaBakaId = 900);
        OptIn();
        Signal(900, AnimeWatchStatus.Completed, 10);
        using (var db = _fixture.NewContext(1)) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = 1, SeriesId = seriesId, Rating = 2 });
            await db.SaveChangesAsync();
        }
        using var read = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(read, new TestCurrentUser(1));
        DoesNotContain(900L, snapshot.Effective.EligibleIds);
        False(snapshot.Effective.Weights.ContainsKey(900));
        Equal(RecommendationFeedbackPolicy.AvoidStrength(2), snapshot.Avoided[900], 8);
    }
    [Theory] [InlineData(AnimeSignalStrength.Full)]
    public async Task A_rated_manga_takes_nothing_from_its_own_adaptation(AnimeSignalStrength level) {
        var seriesId = _fixture.SeedSeries("Rated", configure: s => s.MangaBakaId = 930);
        OptIn();
        SetStrength(level);
        Signal(930, AnimeWatchStatus.Completed, 10);
        using (var db = _fixture.NewContext(1)) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = 1, SeriesId = seriesId, Rating = 9 });
            await db.SaveChangesAsync();
        }
        using var read = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(read, new TestCurrentUser(1));
        Equal(1.8, snapshot.Effective.Weights[930], 8);
        DoesNotContain(930L, snapshot.Avoided.Keys);
        Single(snapshot.Effective.EligibleIds, id => id == 930);
    }
    [Fact] public async Task An_unrated_shelf_row_also_shuts_its_adaptation_out() {
        _fixture.SeedSeries("Owned", configure: s => s.MangaBakaId = 940);
        OptIn();
        Signal(940, AnimeWatchStatus.Completed, 10);
        using var read = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(read, new TestCurrentUser(1));
        False(snapshot.Effective.Weights.ContainsKey(940));
        DoesNotContain(940L, snapshot.Avoided.Keys);
    }
    [Fact] public async Task A_dropped_adaptation_cannot_push_down_a_manga_the_reader_rated_highly() {
        var seriesId = _fixture.SeedSeries("Loved book", configure: s => s.MangaBakaId = 950);
        OptIn();
        Signal(950, AnimeWatchStatus.Dropped, 2);
        using (var db = _fixture.NewContext(1)) {
            db.UserSeriesStates.Add(new UserSeriesState { UserId = 1, SeriesId = seriesId, Rating = 9 });
            await db.SaveChangesAsync();
        }
        using var read = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(read, new TestCurrentUser(1));
        DoesNotContain(950L, snapshot.Avoided.Keys);
        Equal(1.8, snapshot.Effective.Weights[950], 8);
    }
    [Fact] public async Task An_explicit_thumbs_down_wins_over_a_loved_adaptation() {
        OptIn();
        Signal(910, AnimeWatchStatus.Completed, 10);
        using (var db = _fixture.NewContext(1)) {
            db.RecommendationFeedback.Add(new RecommendationFeedback { UserId = 1, ProviderId = 910, Sentiment = RecommendationSentiment.Disliked, Revision = 1 });
            await db.SaveChangesAsync();
        }
        using var read = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(read, new TestCurrentUser(1));
        DoesNotContain(910L, snapshot.Effective.EligibleIds);
        Equal(1.0, snapshot.Avoided[910], 8);
    }
    [Fact] public async Task Ignoring_a_title_as_a_seed_also_silences_its_adaptation() {
        OptIn();
        Signal(920, AnimeWatchStatus.Completed, 10, animeId: 1);
        Signal(921, AnimeWatchStatus.Dropped, 6, animeId: 2);
        using (var db = _fixture.NewContext(1)) {
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride { UserId = 1, ProviderId = 920, IgnoreAsSeed = true });
            db.RecommendationSignalOverrides.Add(new RecommendationSignalOverride { UserId = 1, ProviderId = 921, IgnoreAsSeed = true });
            await db.SaveChangesAsync();
        }
        using var read = _fixture.NewContext(1);
        var snapshot = await Service().SnapshotAsync(read, new TestCurrentUser(1));
        DoesNotContain(920L, snapshot.Effective.EligibleIds);
        Empty(snapshot.Avoided);
    }
    [Fact] public async Task The_fingerprint_moves_when_a_signal_appears_and_when_its_score_changes() {
        OptIn();
        using var db = _fixture.NewContext(1);
        var service = Service();
        var before = (await service.SnapshotAsync(db, new TestCurrentUser(1))).Fingerprint();
        Signal(930, AnimeWatchStatus.Completed, 9);
        using var afterDb = _fixture.NewContext(1);
        var added = (await service.SnapshotAsync(afterDb, new TestCurrentUser(1))).Fingerprint();
        NotEqual(before, added);
        using (var edit = _fixture.NewContext(1)) { var row = edit.AnimeSignals.Single(); row.Score = 2; await edit.SaveChangesAsync(); }
        using var rescoredDb = _fixture.NewContext(1);
        var rescored = (await service.SnapshotAsync(rescoredDb, new TestCurrentUser(1))).Fingerprint();
        NotEqual(added, rescored);
        NotEqual(before, rescored);
    }
}
