using Maki.Api.Localization;
namespace Maki.Api.Tests;
public sealed class SeriesBulkOperationsTests : IDisposable {
    private readonly TestDb _db = new TestDb().WithDistinctSeriesIds();
    public void Dispose() => _db.Dispose();
    private static SeriesController Controller(MakiDbContext db, ICurrentUser user) =>
        new(localizer: Loc, db: db, coverService: null!, chapterSyncService: null!, cbzLinkService: null!, relinkPlanner: null!, seriesCreation: null!, seriesRename: null!, metadataRefresh: null!, downloadQueue: null!, downloadBatches: null!, appSettings: null!, kavitaScans: null!, scrobbler: null!, stats: null!, mangaBakaStore: null!, similarSeries: null!,
            recommendationFeedback: null!, readingProfiles: null!, readingTimeEstimates: null!,
            sourceAvailability: null!, currentUser: user, userSettings: null!, notifications: null!,
            locales: null!, logger: NullLogger<SeriesController>.Instance);
    private sealed class FixedLocale : IRequestLocale { public string Locale => "en"; }
    private int RootOf(int seriesId) { return _db.Query(db => db.Series.Single(s => s.Id == seriesId).RootFolderId);}
    private void Grant(int userId, int rootFolderId) {
        using var db = _db.NewContext();
        db.UserRootFolders.Add(new UserRootFolder { UserId = userId, RootFolderId = rootFolderId });
        db.SaveChanges();
    }
    private static DataScope Scope(int userId, bool allRootFolders) { var scope = new DataScope(); scope.SetUser(userId, allRootFolders); return scope; }
    [Fact] public async Task Ids_outside_the_callers_root_folders_are_skipped_not_queued() {
        var alice = _db.SeedUser("alice", MakiPermission.EditMetadata, allRootFolders: false);
        var mine = _db.SeedSeries("Mine");
        var theirs = _db.SeedSeries("Theirs");
        Grant(alice, RootOf(mine));
        var user = new TestCurrentUser(alice, permissions: MakiPermission.EditMetadata, allRootFolders: false, rootFolderIds: new HashSet<int> { RootOf(mine) });
        var operations = new SeriesBulkOperations();
        using var db = _db.NewContext(alice, allRootFolders: false);
        var result = await Controller(db, user).RefreshBulk(new SeriesController.BulkSeriesRequest([mine, theirs, 999_999_999]), operations, Scope(alice, false), new FixedLocale(), default);
        var accepted = IsType<AcceptedResult>(result);
        var body = JsonSerializer.SerializeToElement(accepted.Value);
        Equal(1, body.GetProperty("total").GetInt32());
        Equal([theirs, 999_999_999], body.GetProperty("skipped").EnumerateArray().Select(e => e.GetInt32()).ToArray());
        var operation = operations.Get(body.GetProperty("operationId").GetGuid(), alice);
        NotNull(operation);
        Equal([mine], operation.SeriesIds);
        Null(operations.Get(operation.Id, alice + 1));
    }
    [Fact] public async Task Monitor_mode_bulk_writes_only_the_series_the_caller_can_see() {
        var alice = _db.SeedUser("alice", MakiPermission.EditMetadata, allRootFolders: false);
        var mine = _db.SeedSeries("Mine", NewChapterMonitorMode.All);
        var theirs = _db.SeedSeries("Theirs", NewChapterMonitorMode.All);
        Grant(alice, RootOf(mine));
        var user = new TestCurrentUser(alice, permissions: MakiPermission.EditMetadata, allRootFolders: false, rootFolderIds: new HashSet<int> { RootOf(mine) });
        using (var db = _db.NewContext(alice, allRootFolders: false)) { var result = await Controller(db, user).SetMonitorModeBulk(new SeriesController.BulkMonitorModeRequest([mine, theirs], "None"), default); IsType<OkObjectResult>(result); }
        using var check = _db.NewContext();
        Equal(NewChapterMonitorMode.None, check.Series.Single(s => s.Id == mine).MonitorNewItems);
        Equal(NewChapterMonitorMode.All, check.Series.Single(s => s.Id == theirs).MonitorNewItems);
    }
    [Fact] public async Task Move_bulk_refuses_a_destination_outside_the_callers_root_folders() {
        var alice = _db.SeedUser("alice", MakiPermission.EditMetadata, allRootFolders: false);
        var mine = _db.SeedSeries("Mine");
        var other = _db.SeedSeries("Other");
        Grant(alice, RootOf(mine));
        var user = new TestCurrentUser(alice, permissions: MakiPermission.EditMetadata, allRootFolders: false, rootFolderIds: new HashSet<int> { RootOf(mine) });
        var operations = new SeriesBulkOperations();
        using var db = _db.NewContext(alice, allRootFolders: false);
        BadReq(await Controller(db, user).MoveBulk(new SeriesController.BulkMoveSeriesRequest([mine], RootOf(other)), operations, Scope(alice, false), new FixedLocale(), default));
    }
    [Fact] public async Task A_failing_series_is_recorded_and_the_rest_still_run() {
        var alice = _db.SeedUser("alice", MakiPermission.EditMetadata, allRootFolders: false);
        var active = _db.SeedSeries("Active");
        var archived = _db.SeedSeries("Archived", configure: s => s.ArchivedAt = DateTime.UtcNow);
        var hidden = _db.SeedSeries("Hidden");
        Grant(alice, RootOf(active));
        Grant(alice, RootOf(archived));
        using var services = SeriesBulkTestKit.Services(_db);
        var operations = new SeriesBulkOperations();
        var operation = operations.Enqueue(SeriesBulkAction.Refresh, [active, hidden, archived], SeriesBulkTestKit.Caller(alice, false, RootOf(active), RootOf(archived)));
        await SeriesBulkTestKit.Worker(services, operations).RunAsync(operation, default);
        var status = operation.Snapshot();
        Equal("finished", status.State);
        Equal(3, status.Done);
        Equal(0, status.Succeeded);
        Equal([(active, "error.server.unexpected"), (hidden, "error.seriesRename.notFound"), (archived, "error.series.archived")], status.Failures.Select(f => (f.SeriesId, f.Error)).ToArray());
    }
    [Fact] public async Task Losing_the_permission_or_the_account_stops_the_job_at_the_next_series() {
        foreach (var revoke in new Action<MakiUser>[] { u => u.Permissions = MakiPermission.None, u => u.Disabled = true }) {
            var alice = _db.SeedUser("alice" + Guid.NewGuid().ToString("N")[..6], MakiPermission.EditMetadata);
            var first = _db.SeedSeries("First", configure: s => s.ArchivedAt = DateTime.UtcNow);
            var second = _db.SeedSeries("Second", configure: s => s.ArchivedAt = DateTime.UtcNow);
            _db.Do(db => revoke(db.Users.Single(u => u.Id == alice)));
            using var services = SeriesBulkTestKit.Services(_db);
            var operations = new SeriesBulkOperations();
            var operation = operations.Enqueue(SeriesBulkAction.Refresh, [first, second], SeriesBulkTestKit.Caller(alice, true));
            await SeriesBulkTestKit.Worker(services, operations).RunAsync(operation, default);
            var status = operation.Snapshot();
            Equal("finished", status.State);
            Equal(1, status.Done);
            Equal([(first, "error.seriesBulk.accessRevoked")], status.Failures.Select(f => (f.SeriesId, f.Error)).ToArray());
        }
    }
    [Fact] public async Task A_root_folder_taken_away_after_queueing_hides_its_series() {
        var alice = _db.SeedUser("alice", MakiPermission.EditMetadata, allRootFolders: false);
        var kept = _db.SeedSeries("Kept", configure: s => s.ArchivedAt = DateTime.UtcNow);
        var taken = _db.SeedSeries("Taken", configure: s => s.ArchivedAt = DateTime.UtcNow);
        Grant(alice, RootOf(kept));
        using var services = SeriesBulkTestKit.Services(_db);
        var operations = new SeriesBulkOperations();
        var operation = operations.Enqueue(SeriesBulkAction.Refresh, [kept, taken], SeriesBulkTestKit.Caller(alice, false, RootOf(kept), RootOf(taken)));
        await SeriesBulkTestKit.Worker(services, operations).RunAsync(operation, default);
        Equal([(kept, "error.series.archived"), (taken, "error.seriesRename.notFound")], operation.Snapshot().Failures.Select(f => (f.SeriesId, f.Error)).ToArray());
    }
    [Fact] public async Task A_series_already_in_the_destination_counts_as_moved() {
        var alice = _db.SeedUser("alice");
        var series = _db.SeedSeries("Here");
        using var services = SeriesBulkTestKit.Services(_db);
        var operations = new SeriesBulkOperations();
        var operation = operations.Enqueue(SeriesBulkAction.Move, [series], SeriesBulkTestKit.Caller(alice, true), rootFolderId: RootOf(series), moveFiles: true);
        await SeriesBulkTestKit.Worker(services, operations).RunAsync(operation, default);
        Equal(1, operation.Snapshot().Succeeded);
    }
    [Fact] public async Task A_cancelled_operation_stops_before_the_next_series() {
        var alice = _db.SeedUser("alice");
        var series = _db.SeedSeries("One");
        using var services = SeriesBulkTestKit.Services(_db);
        var operations = new SeriesBulkOperations();
        var operation = operations.Enqueue(SeriesBulkAction.Refresh, [series], SeriesBulkTestKit.Caller(alice, true));
        True(operations.TryCancel(operation.Id, alice));
        False(operations.TryCancel(operation.Id, alice + 1));
        await SeriesBulkTestKit.Worker(services, operations).RunAsync(operation, default);
        var status = operation.Snapshot();
        Equal("cancelled", status.State);
        Equal(0, status.Done);
    }
}
internal static class SeriesBulkTestKit {
    public static ServiceProvider Services(TestDb db) {
        var services = new ServiceCollection();
        services.AddScoped<DataScope>();
        services.AddScoped(sp => new MakiDbContext(db.Options, sp.GetRequiredService<DataScope>()));
        services.AddScoped<CurrentUserContext>();
        services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<CurrentUserContext>());
        services.AddScoped<IUserSettings, NoUserSettings>();
        services.AddSingleton<IUserLocaleResolver>(LocaleRes);
        services.AddScoped<RequestLocaleContext>();
        services.AddSingleton<ILocalizer>(Loc);
        return services.BuildServiceProvider();
    }
    private sealed class NoUserSettings : IUserSettings {
        public int UserId => 1;
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => FromResult(new Dictionary<string, string>());
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask;
    }
    public static SeriesBulkWorker Worker(ServiceProvider services, SeriesBulkOperations operations) => new(operations, services.GetRequiredService<IServiceScopeFactory>(), new EventBroadcaster(new NoopHubContext(), services.GetRequiredService<IServiceScopeFactory>()), NullLogger<SeriesBulkWorker>.Instance);
    public static SeriesBulkCaller Caller(int userId, bool allRootFolders, params int[] roots) => new(userId, "alice", MakiPermission.EditMetadata, allRootFolders, roots.ToHashSet(), "erotica", ScopeUnrestricted: false, userId, allRootFolders, "en");
}
