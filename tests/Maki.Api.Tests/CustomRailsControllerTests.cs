namespace Maki.Api.Tests;
public sealed class CustomRailsControllerTests : IDisposable {
    private readonly TestDb _db = new();
    public void Dispose() => _db.Dispose();
    private CustomRailsController Controller(int userId) { var db = _db.NewContext(userId); var service = new CustomRailService(db, new TestCurrentUser(userId), null!, null!, null!, null!, null!); return new CustomRailsController(Loc, db, service); }
    private static T Body<T>(IActionResult result) => (T)((OkObjectResult)result).Value!;
    private static SaveCustomRailRequest Request(string name = "My rail", string placement = CustomRailPlacements.Home, CustomRailSpec? spec = null) => new(name, placement, spec ?? new CustomRailSpec(Source: CustomRailSources.Catalogue));
    [Fact] public async Task Create_rejects_a_blank_name() { var alice = _db.SeedUser("alice"); var result = await Controller(alice).Create(Request(name: "   "), default); BadReq(result); }
    [Fact] public async Task Create_rejects_an_unknown_placement() { var alice = _db.SeedUser("alice"); var result = await Controller(alice).Create(Request(placement: "nowhere"), default); BadReq(result); }
    [Fact] public async Task Create_round_trips_the_name_placement_and_spec() {
        var alice = _db.SeedUser("alice");
        var spec = new CustomRailSpec(Source: CustomRailSources.Catalogue, ExcludeOwned: false);
        var created = Body<CustomRailDto>(await Controller(alice).Create(Request("Ongoing action", CustomRailPlacements.Discover, spec), default));
        Equal("Ongoing action", created.Name);
        Equal(CustomRailPlacements.Discover, created.Placement);
        Equal(CustomRailSources.Catalogue, created.Spec.Source);
        False(created.Spec.ExcludeOwned);
    }
    [Fact] public async Task Create_rejects_a_library_source_on_a_discover_placement() {
        var alice = _db.SeedUser("alice");
        var spec = new CustomRailSpec(Source: CustomRailSources.Library);
        BadReq(await Controller(alice).Create(Request(placement: CustomRailPlacements.Discover, spec: spec), default));
    }
    [Fact] public async Task Create_allows_a_library_source_on_a_home_placement() {
        var alice = _db.SeedUser("alice");
        var spec = new CustomRailSpec(Source: CustomRailSources.Library);
        var created = Body<CustomRailDto>(await Controller(alice).Create(Request(placement: CustomRailPlacements.Home, spec: spec), default));
        Equal(CustomRailSources.Library, created.Spec.Source);
    }
    [Fact] public async Task Update_rejects_moving_a_library_rail_to_discover() {
        var alice = _db.SeedUser("alice");
        var created = Body<CustomRailDto>(await Controller(alice).Create(Request(placement: CustomRailPlacements.Home, spec: new CustomRailSpec(Source: CustomRailSources.Library)), default));
        BadReq(await Controller(alice).Update(created.Id, new SaveCustomRailRequest(null, CustomRailPlacements.Discover, null), default));
    }
    [Fact] public async Task Update_moves_a_rail_between_placements_and_resets_its_sort_order() {
        var alice = _db.SeedUser("alice");
        var first = Body<CustomRailDto>(await Controller(alice).Create(Request(placement: CustomRailPlacements.Discover), default));
        await Controller(alice).Create(Request(placement: CustomRailPlacements.Discover), default);
        var moved = Body<CustomRailDto>(await Controller(alice).Update(first.Id, new SaveCustomRailRequest(null, CustomRailPlacements.Home, null), default));
        Equal(CustomRailPlacements.Home, moved.Placement);
        Equal(0, moved.SortOrder);
    }
    [Fact] public async Task Delete_removes_the_rail() {
        var alice = _db.SeedUser("alice");
        var created = Body<CustomRailDto>(await Controller(alice).Create(Request(), default));
        await Controller(alice).Delete(created.Id, default);
        Empty(Body<IEnumerable<CustomRailDto>>(await Controller(alice).List(null, default)));
    }
    [Fact] public async Task Create_is_capped_at_thirty_rails() {
        var alice = _db.SeedUser("alice");
        var controller = Controller(alice);
        for (var i = 0; i < 30; i++) {
            IsType<OkObjectResult>(await controller.Create(Request($"Rail {i}"), default));
        }
        BadReq(await controller.Create(Request("One too many"), default));
    }
    [Fact] public async Task List_filters_by_placement() {
        var alice = _db.SeedUser("alice");
        var controller = Controller(alice);
        await controller.Create(Request("Home rail", CustomRailPlacements.Home), default);
        await controller.Create(Request("Discover rail", CustomRailPlacements.Discover), default);
        Equal("Home rail", Single(Body<IEnumerable<CustomRailDto>>(await controller.List(CustomRailPlacements.Home, default))).Name);
    }
    [Fact] public async Task A_users_rails_are_invisible_to_and_unreachable_by_another_user() {
        var alice = _db.SeedUser("alice");
        var bob = _db.SeedUser("bob");
        var created = Body<CustomRailDto>(await Controller(alice).Create(Request(), default));
        Empty(Body<IEnumerable<CustomRailDto>>(await Controller(bob).List(null, default)));
        NotFoundRes(await Controller(bob).Update(created.Id, new SaveCustomRailRequest("Hijacked", null, null), default));
        NotFoundRes(await Controller(bob).Delete(created.Id, default));
        Equal("My rail", Single(Body<IEnumerable<CustomRailDto>>(await Controller(alice).List(null, default))).Name);
    }
    [Fact] public async Task Custom_rails_do_not_appear_in_the_library_or_discover_preset_lists_and_vice_versa() {
        var alice = _db.SeedUser("alice");
        await Controller(alice).Create(Request("A home rail", CustomRailPlacements.Home), default);
        await Controller(alice).Create(Request("A discover rail", CustomRailPlacements.Discover), default);
        using var db = _db.NewContext(alice);
        var libraryController = new LibraryFiltersController(Loc, db, NullLogger<LibraryFiltersController>.Instance);
        var discoverController = new DiscoverFiltersController(Loc, db);
        await libraryController.Create(new SaveFilterRequest("A library preset", new LibraryFilterSpec()), default);
        await discoverController.Create(new SaveDiscoverFilterRequest("A discover preset", null), default);
        var libraryPresets = Body<IEnumerable<SavedFilterDto>>(await libraryController.List(default));
        var discoverPresets = Body<IEnumerable<DiscoverFilterDto>>(await discoverController.List(default));
        var rails = Body<IEnumerable<CustomRailDto>>(await Controller(alice).List(null, default));
        Equal("A library preset", Single(libraryPresets).Name);
        Equal("A discover preset", Single(discoverPresets).Name);
        Equal(2, rails.Count());
    }
}
