namespace Maki.Api.Tests;
public sealed class LibraryImportDuplicateScopeTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _root = new();
    public void Dispose() {
        _db.Dispose();
        _root.Dispose();}
    private sealed class Provider : IMetadataProvider {
        public string Name => "stub";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) => Task.FromResult<SeriesMetadata?>(new SeriesMetadata { ProviderId = providerId, Title = "Berserk", MangaBakaId = int.Parse(providerId), });
    }
    private sealed class SilentBroadcaster() : EventBroadcaster(null!, null!) { public override Task ImportProgress(string folderName, string stage, int? current = null, int? total = null, bool done = false, bool success = false, string? error = null, string? operationId = null) => CompletedTask; }
    [Fact] public async Task A_caller_without_the_existing_copys_folder_cannot_import_a_second_copy() {
        var user = _db.SeedUser("restricted", MakiPermission.ImportLibrary, allRootFolders: false);
        int grantedRoot = 0;
        Directory.CreateDirectory(Combine(_root, "Berserk"));
        _db.Do(db =>
{
var granted = new RootFolder { Path = _root };
            db.RootFolders.Add(granted);
            db.SaveChanges();
            grantedRoot = granted.Id;
            db.UserRootFolders.Add(new UserRootFolder { UserId = user, RootFolderId = granted.Id });
});
        var existing = _db.SeedSeries("Berserk", configure: s => s.MangaBakaId = 42);
        int existingRoot;
        using (var db = _db.NewContext()) { existingRoot = db.Series.Single(s => s.Id == existing).RootFolderId; }
        using var scoped = _db.NewContext(user, allRootFolders: false);
        var service = new LibraryImportService(scoped, [new Provider()], null!, null!, new SourceMatchQueue(), new SilentBroadcaster(), new FakeAppSettings(), new NamingService(new FakeAppSettings()), null!, null!, Loc, new TestCurrentUser(user, permissions: MakiPermission.ImportLibrary, allRootFolders: false, rootFolderIds: new HashSet<int> { grantedRoot }),
            null!, NullLogger<LibraryImportService>.Instance);
        var result = await service.ImportAsync(grantedRoot, new ImportRequestItem("Berserk", "42"));
        False(result.Success);
        Contains("alreadyInLibrary", result.Error);
        using var verify = _db.NewContext();
        var rows = await verify.Series.Where(s => s.MangaBakaId == 42).ToListAsync();
        Equal(existingRoot, Single(rows).RootFolderId);
    }
}
