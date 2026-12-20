namespace Maki.Api.Tests;
public sealed class CustomRailServiceTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private CustomRailService Service(int userId) { var db = _db.NewContext(userId); return new CustomRailService(db, new TestCurrentUser(userId), null!, null!, null!, null!, null!); }
    [Fact] public async Task CountAsync_returns_null_for_a_recommendations_spec() { var alice = _db.SeedUser("alice"); var spec = new CustomRailSpec(Source: CustomRailSources.Recommendations); var count = await Service(alice).CountAsync(spec, default); Null(count); }
    [Fact] public async Task Excluding_interacted_titles_also_drops_owned_liked_and_disliked_ones() {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        _db.SeedSeries("Owned", configure: s => s.MangaBakaId = 1);
        _db.Do(db =>
{
db.RecommendationFeedback.AddRange(new RecommendationFeedback { UserId = alice, ProviderId = 2, Sentiment = RecommendationSentiment.Liked }, new RecommendationFeedback { UserId = alice, ProviderId = 3, Sentiment = RecommendationSentiment.Disliked }, new RecommendationFeedback { UserId = alice, ProviderId = 4, Exposure = RecommendationExposure.Manga },
                new RecommendationFeedback { UserId = bob, ProviderId = 5, Sentiment = RecommendationSentiment.Liked });
});
        var plain = await Service(alice).ExclusionsAsync(excludeOwned: false, excludeInteracted: false);
        var owned = await Service(alice).ExclusionsAsync(excludeOwned: true, excludeInteracted: false);
        var interacted = await Service(alice).ExclusionsAsync(excludeOwned: false, excludeInteracted: true);
        Equal([4], plain.Order());
        Equal([1, 4], owned.Order());
        Equal([1, 2, 3, 4], interacted.Order());
    }
    [Fact] public async Task Library_rows_are_reused_within_the_window_and_not_across_users() {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        _db.SeedSeries("First");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var spec = new CustomRailSpec(Source: CustomRailSources.Library);
        CustomRailService WithCache(int userId) => new(_db.NewContext(userId), new TestCurrentUser(userId), null!, null!, null!, null!, null!, cache);
        var first = await WithCache(alice).CountAsync(spec, default);
        _db.SeedSeries("Second");
        var reused = await WithCache(alice).CountAsync(spec, default);
        var other = await WithCache(bob).CountAsync(spec, default);
        Equal(1, first);
        Equal(1, reused);
        Equal(2, other);
    }
    private CustomRailService SavedFilterService(int userId, bool allRootFolders = true) {
        var settings = new FakeAppSettings();
        return new CustomRailService(_db.NewContext(userId, allRootFolders), new TestCurrentUser(userId, allRootFolders: allRootFolders), null!, null!, null!, null!, null!, null, new SourceAvailability(settings, new SourceRegistry([])), settings);
    }
    private int SaveLibraryFilter(int userId, string spec) {
        using var db = _db.NewContext();
        var filter = new SavedFilter { UserId = userId, Name = "Filter", Scope = SavedFilter.LibraryScope, Spec = spec, Created = DateTime.UtcNow, };
        db.SavedFilters.Add(filter);
        db.SaveChanges();
        return filter.Id;
    }
    private static CustomRailSpec FromFilter(int id) => new(Source: CustomRailSources.Library, LibraryFilterId: id);
    [Fact] public async Task A_saved_library_filter_rail_shows_what_the_filter_shows_in_its_sort() {
        var alice = _db.SeedUser("alice");
        var berserk = _db.SeedSeries("Berserk", configure: s => s.Genres = ["Action"]);
        _db.SeedSeries("Yotsuba", configure: s => s.Genres = ["Comedy"]);
        var claymore = _db.SeedSeries("Claymore", configure: s => s.Genres = ["Action"]);
        var filter = SaveLibraryFilter(alice, """{"genres":["Action"],"sort":"title","status":"all"}""");
        var items = await SavedFilterService(alice).ItemsAsync(FromFilter(filter), 20);
        Equal([berserk, claymore], items.SeriesIds);
        Null(items.Unavailable);
        Equal(2, await SavedFilterService(alice).CountAsync(FromFilter(filter)));
    }
    [Fact] public async Task A_deleted_or_someone_elses_filter_says_so_instead_of_showing_everything() {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        _db.SeedSeries("Berserk");
        var bobs = SaveLibraryFilter(bob, """{"status":"all"}""");
        var foreign = await SavedFilterService(alice).ItemsAsync(FromFilter(bobs), 20);
        var missing = await SavedFilterService(alice).ItemsAsync(FromFilter(bobs + 100), 20);
        Equal(CustomRailService.FilterDeleted, foreign.Unavailable);
        Empty(foreign.SeriesIds);
        Equal(CustomRailService.FilterDeleted, missing.Unavailable);
        Null(await SavedFilterService(alice).CountAsync(FromFilter(bobs)));
    }
    [Fact] public async Task A_saved_filter_rail_only_lists_root_folders_the_caller_can_see() {
        var reader = _db.SeedUser("reader", MakiPermission.None, allRootFolders: false);
        var granted = _db.SeedSeries("Granted");
        _db.SeedSeries("Hidden");
        var archived = _db.SeedSeries("Archived", configure: s => s.ArchivedAt = DateTime.UtcNow);
        _db.Do(db =>
{
foreach (var id in new[] { granted, archived }) {
                db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = db.Series.Single(s => s.Id == id).RootFolderId });
            }
});
        var filter = SaveLibraryFilter(reader, "{}");
        var items = await SavedFilterService(reader, allRootFolders: false).ItemsAsync(FromFilter(filter), 20);
        Equal([granted], items.SeriesIds);
    }
    [Fact] public void Only_a_library_rail_keeps_a_saved_filter_reference() {
        Equal(5, new CustomRailSpec(Source: CustomRailSources.Library, LibraryFilterId: 5).Normalize().LibraryFilterId);
        Null(new CustomRailSpec(Source: CustomRailSources.Catalogue, LibraryFilterId: 5).Normalize().LibraryFilterId);
        Null(new CustomRailSpec(Source: CustomRailSources.Library, LibraryFilterId: 0).Normalize().LibraryFilterId);
        var parsed = CustomRailSpec.Parse(CustomRailSpec.Serialize(new CustomRailSpec(Source: CustomRailSources.Library, LibraryFilterId: 9)));
        Equal(9, parsed.LibraryFilterId);
    }
}
