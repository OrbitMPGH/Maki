namespace Maki.Api.Tests;
public sealed class ProvisionalRatingTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private static ScrobbleService Scrobbler(TestDb db) => new(db.ScopeFactory(), settings: null!, userSettings: null!, kavitaUser: null!, kavita: null!, volumeBoundaries: null!, anilist: null!, mal: null!, mangaBaka: null!, kitsu: null!, mangaUpdates: null!, logger: NullLogger<ScrobbleService>.Instance);
    private SeriesController Controller(MakiDbContext db, int userId) => new(Loc, db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, Scrobbler(_db), null!, null!, null!, null!, null!, null!, null!, new TestCurrentUser(userId), null!, null!, null!, null!);
    private int SeedSeries(int mangaBakaId = 9100) => _db.SeedSeries("Vinland Saga", configure: s => { s.MangaBakaId = mangaBakaId; s.Incognito = IncognitoMode.ScrobbleOnly; });
    private void SeedState(int userId, int seriesId, int? rating, int? provisional, DateTime? addedAt = null) {
        using var db = _db.NewContext();
        db.UserSeriesStates.Add(new UserSeriesState { UserId = userId, SeriesId = seriesId, Rating = rating, ProvisionalRating = provisional, AddedToLibraryAtUtc = addedAt, });
        db.SaveChanges();
    }
    private UserSeriesState State(int userId, int seriesId) { return _db.Query(db => db.UserSeriesStates.AsNoTracking().Single(s => s.UserId == userId && s.SeriesId == seriesId));}
    private async Task<SeedSnapshot> Snapshot(int userId) { using var db = _db.NewContext(userId); var tuning = TasteTuning.Default; return await new SeedWeightService(new BehavioralTasteService(tuning), tuning, new FakeAppSettings()).SnapshotAsync(db, new TestCurrentUser(userId)); }
    [Fact] public async Task Setting_a_provisional_rating_stores_it_for_the_caller_only() {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        var seriesId = SeedSeries();
        using (var db = _db.NewContext(alice)) { IsType<OkObjectResult>(await Controller(db, alice).SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(7), default)); }
        var state = State(alice, seriesId);
        Equal(7, state.ProvisionalRating);
        Null(state.Rating);
        NotNull(state.ProvisionalRatedAt);
        using var check = _db.NewContext();
        False(await check.UserSeriesStates.AnyAsync(s => s.UserId == bob));
    }
    [Fact] public async Task A_provisional_rating_is_refused_quietly_while_a_final_one_exists() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        SeedState(alice, seriesId, rating: 9, provisional: null);
        using (var db = _db.NewContext(alice)) { await Controller(db, alice).SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(3), default); }
        var state = State(alice, seriesId);
        Equal(9, state.Rating);
        Null(state.ProvisionalRating);
    }
    [Fact] public async Task A_provisional_rating_on_a_finished_series_is_refused() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        _db.Do(seed =>
{
seed.ReadingStates.Add(new ReadingState { UserId = alice, SeriesId = seriesId, Title = "Vinland Saga", Finished = true, LastProgressAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, });
});
        using (var db = _db.NewContext(alice)) { BadReq(await Controller(db, alice).SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(7), default)); }
        using var check = _db.NewContext();
        False(await check.UserSeriesStates.AnyAsync(s => s.UserId == alice && s.ProvisionalRating != null));
    }
    [Fact] public async Task An_out_of_range_provisional_rating_is_rejected() { var alice = _db.SeedUser("alice"); var seriesId = SeedSeries(); using var db = _db.NewContext(alice); BadReq(await Controller(db, alice).SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(11), default)); }
    [Fact] public async Task A_final_rating_clears_the_provisional_one() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        SeedState(alice, seriesId, rating: null, provisional: 6);
        using (var db = _db.NewContext(alice)) { await Controller(db, alice).SetRating(seriesId, new SeriesController.SetRatingRequest(8), default); }
        var state = State(alice, seriesId);
        Equal(8, state.Rating);
        Null(state.ProvisionalRating);
        Null(state.ProvisionalRatedAt);
    }
    [Fact] public async Task Finalizing_makes_the_provisional_score_the_rating() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        SeedState(alice, seriesId, rating: null, provisional: 8);
        using (var db = _db.NewContext(alice)) { IsType<OkObjectResult>(await Controller(db, alice).FinalizeRating(seriesId, default)); }
        var state = State(alice, seriesId);
        Equal(8, state.Rating);
        Null(state.ProvisionalRating);
    }
    [Fact] public async Task Finalizing_with_nothing_to_keep_is_rejected() { var alice = _db.SeedUser("alice"); var seriesId = SeedSeries(); using var db = _db.NewContext(alice); BadReq(await Controller(db, alice).FinalizeRating(seriesId, default)); }
    private List<RatingSnapshot> History(int userId, int seriesId) { return _db.Query(db => db.RatingSnapshots.AsNoTracking().Where(s => s.UserId == userId && s.SeriesId == seriesId).OrderBy(s => s.Id).ToList());}
    [Fact] public async Task A_change_at_the_same_chapter_replaces_the_last_entry_of_its_kind() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        using (var db = _db.NewContext(alice)) {
            var controller = Controller(db, alice);
            await controller.SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(7), default);
            await controller.SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(7), default);
            await controller.SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(8), default);
            await controller.FinalizeRating(seriesId, default);
        }
        var history = History(alice, seriesId);
        Equal([8, 8], history.Select(s => s.Rating));
        Equal([false, true], history.Select(s => s.Final));
        Equal(RatingSnapshotOrigin.Finish, history[^1].Origin);
    }
    [Fact] public async Task A_score_at_a_later_chapter_is_a_new_entry_and_a_correction_keeps_its_origin() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        using (var db = _db.NewContext(alice)) {
            await RatingSnapshotService.RecordAsync(db, alice, seriesId, 7, false, 5, RatingSnapshotOrigin.Manual, default);
            await RatingSnapshotService.RecordAsync(db, alice, seriesId, 3, false, 12, RatingSnapshotOrigin.Checkpoint, default);
            await RatingSnapshotService.RecordAsync(db, alice, seriesId, 8, false, 12, RatingSnapshotOrigin.Manual, default);
            await RatingSnapshotService.RecordAsync(db, alice, seriesId, 8, false, 30, RatingSnapshotOrigin.Manual, default);
        }
        var history = History(alice, seriesId);
        Equal([7, 8, 8], history.Select(s => s.Rating));
        Equal([5.0, 12.0, 30.0], history.Select(s => s.AtChapter!.Value));
        Equal(RatingSnapshotOrigin.Checkpoint, history[1].Origin);
    }
    [Fact] public async Task A_correction_after_the_window_is_a_new_entry() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        using (var db = _db.NewContext(alice)) {
            await RatingSnapshotService.RecordAsync(db, alice, seriesId, 7, false, 5, RatingSnapshotOrigin.Manual, default);
            var first = db.RatingSnapshots.Single();
            first.CreatedAt = DateTime.UtcNow - RatingSnapshotService.CorrectionWindow - Mins(1);
            await db.SaveChangesAsync();
            await RatingSnapshotService.RecordAsync(db, alice, seriesId, 8, false, 5, RatingSnapshotOrigin.Manual, default);
        }
        Equal([7, 8], History(alice, seriesId).Select(s => s.Rating));
    }
    [Fact] public async Task Answering_a_prompt_is_recorded_as_a_checkpoint() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries();
        _db.Do(seed =>
{
seed.UserSeriesStates.Add(new UserSeriesState { UserId = alice, SeriesId = seriesId, PendingRatingCheckpoint = RatingCheckpoints.CaughtUp, });
});
        using (var db = _db.NewContext(alice)) { await Controller(db, alice).SetProvisionalRating(seriesId, new SeriesController.SetRatingRequest(6), default); }
        Equal(RatingSnapshotOrigin.Checkpoint, Single(History(alice, seriesId)).Origin);
    }
    [Fact] public async Task A_provisional_rating_steers_less_than_the_same_rating_finalised() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries(9101);
        SeedState(alice, seriesId, rating: null, provisional: 10);
        var snapshot = await Snapshot(alice);
        Equal(1.35, snapshot.Effective.Weights[9101]);
        Contains(9101L, snapshot.Effective.EligibleIds);
        False(snapshot.Avoided.ContainsKey(9101));
    }
    [Fact] public async Task A_low_provisional_rating_avoids_at_reduced_strength_and_leaves_the_seeds() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries(9102);
        SeedState(alice, seriesId, rating: null, provisional: 2);
        var snapshot = await Snapshot(alice);
        Equal(RecommendationFeedbackPolicy.AvoidStrength(2) * ProvisionalRatingPolicy.MinConfidence, snapshot.Avoided[9102], 6);
        DoesNotContain(9102L, snapshot.Effective.EligibleIds);
        Contains(9102L, snapshot.Observed.EligibleIds);
    }
    [Fact] public async Task A_provisional_rating_on_a_fresh_add_keeps_the_add_weight() {
        var alice = _db.SeedUser("alice");
        var seriesId = SeedSeries(9103);
        SeedState(alice, seriesId, rating: null, provisional: 8, addedAt: DateTime.UtcNow);
        var snapshot = await Snapshot(alice);
        Equal(RecommendationFeedbackPolicy.AddedWeight(DateTime.UtcNow, DateTime.UtcNow), snapshot.Effective.Weights[9103], 2);
    }
    [Fact] public async Task A_final_rating_outranks_a_stray_provisional_one() { var alice = _db.SeedUser("alice"); var seriesId = SeedSeries(9104); SeedState(alice, seriesId, rating: 8, provisional: 2); var snapshot = await Snapshot(alice); Equal(8 / 5.0, snapshot.Effective.Weights[9104]); False(snapshot.Avoided.ContainsKey(9104)); }
}
