using Microsoft.AspNetCore.Authorization;
namespace Maki.Api.Tests;
public class RootFolderControllerTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly List<string> _tempDirs = [];
    public void Dispose() {
        _db.Dispose();
        foreach (var dir in _tempDirs) {
            try { Directory.Delete(dir); } catch { /* best-effort */ }
        }
    }
    private string TempDir() { var dir = Combine(GetTempPath(), "maki-root-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir); _tempDirs.Add(dir); return dir; }
    private readonly UserSnapshotCache _snapshots = new(new MemoryCache(new MemoryCacheOptions()));
    private RootFolderController Controller(ICurrentUser? user = null) => new(Loc, _db.NewContext(), _snapshots, user ?? new TestCurrentUser(1));
    private int SeedFolder() {
        using var db = _db.NewContext();
        var folder = new RootFolder { Path = TempDir() };
        db.RootFolders.Add(folder);
        db.SaveChanges();
        return folder.Id;
    }
    private static int[] ListedIds(IActionResult result) => ((IEnumerable<object>)((OkObjectResult)result).Value!).Select(dto => (int)dto.GetType().GetProperty("Id")!.GetValue(dto)!).Order().ToArray();
    [Fact] public async Task List_shows_every_folder_to_an_admin_without_a_blanket_grant() {
        var first = SeedFolder();
        var second = SeedFolder();
        var admin = new TestCurrentUser(1, permissions: MakiPermission.Admin, allRootFolders: false);
        Equal(new[] { first, second }.Order().ToArray(), ListedIds(await Controller(admin).List(default)));
    }
    [Fact] public async Task List_shows_a_non_admin_only_the_folders_they_were_granted() {
        var granted = SeedFolder();
        SeedFolder();
        var user = new TestCurrentUser(2, permissions: MakiPermission.AddSeries, allRootFolders: false, rootFolderIds: new HashSet<int> { granted });
        Equal([granted], ListedIds(await Controller(user).List(default)));
    }
    [Fact] public async Task List_is_empty_for_a_non_admin_with_no_grants() { SeedFolder(); var user = new TestCurrentUser(2, permissions: MakiPermission.AddSeries, allRootFolders: false); var result = await Controller(user).List(default); Empty(ListedIds(result)); }
    [Fact] public void Only_the_list_is_open_to_AddSeries_and_the_writes_stay_admin() {
        static string? PolicyOf(string method) => typeof(RootFolderController).GetMethod(method)!.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false).Cast<AuthorizeAttribute>().Single().Policy;
        Null(typeof(RootFolderController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false).SingleOrDefault());
        Equal(Policies.AddSeries, PolicyOf(nameof(RootFolderController.List)));
        Equal(Policies.Admin, PolicyOf(nameof(RootFolderController.Add)));
        Equal(Policies.Admin, PolicyOf(nameof(RootFolderController.Delete)));
        Equal(Policies.Admin, PolicyOf(nameof(RootFolderController.Browse)));
    }
    [Fact] public void Browse_lists_subfolders_sorted_and_names_the_parent() {
        var dir = TempDir();
        var beta = Directory.CreateDirectory(Combine(dir, "beta")).FullName;
        var alpha = Directory.CreateDirectory(Combine(dir, "Alpha")).FullName;
        _tempDirs.Insert(0, beta);
        _tempDirs.Insert(0, alpha);
        File.WriteAllText(Combine(dir, "not-a-folder.txt"), "");
        var listing = (RootFolderController.FolderListing)((OkObjectResult)Controller().Browse(dir)).Value!;
        Equal(GetFullPath(dir), listing.Path);
        Equal(Directory.GetParent(dir)!.FullName, listing.Parent);
        Equal(["Alpha", "beta"], listing.Folders.Select(f => f.Name));
        Equal(alpha, listing.Folders[0].Path);
        File.Delete(Combine(dir, "not-a-folder.txt"));
    }
    [Fact] public void Browse_rejects_a_missing_folder() { var missing = Combine(GetTempPath(), "does-not-exist-" + Guid.NewGuid()); BadReq(Controller().Browse(missing)); }
    [Fact] public void Browse_without_a_path_starts_at_the_top() { var listing = (RootFolderController.FolderListing)((OkObjectResult)Controller().Browse(null)).Value!; NotEmpty(listing.Folders); Null(listing.Parent); }
    [Fact] public async Task Add_rejects_a_blank_path() {
        var result = await Controller().Add(new RootFolder { Path = "  " }, default);
        BadReq(result);
    }
    [Fact] public async Task Add_rejects_a_nonexistent_folder() {
        var result = await Controller().Add(new RootFolder { Path = Combine(GetTempPath(), "does-not-exist-" + Guid.NewGuid()) }, default);
        BadReq(result);
    }
    [Fact] public async Task Add_persists_a_valid_folder() {
        var dir = TempDir();
        var result = await Controller().Add(new RootFolder { Path = dir }, default);
        IsType<OkObjectResult>(result);
        using var db = _db.NewContext();
        Equal(1, db.RootFolders.Count(f => f.Path == dir));
    }
    [Fact] public async Task Add_rejects_a_duplicate() {
        var dir = TempDir();
        await Controller().Add(new RootFolder { Path = dir }, default);
        var result = await Controller().Add(new RootFolder { Path = dir }, default);
        IsType<ConflictObjectResult>(result);
    }
    [Fact] public async Task Delete_missing_returns_not_found() { NotFoundRes(await Controller().Delete(999, default)); }
    [Fact] public async Task Delete_names_archived_series_only_when_no_active_series_remain() {
        var folderId = SeedFolder();
        _db.Do(db =>
{
var archivedAt = DateTime.UtcNow;
            db.Series.Add(new Series { Title = "A", RootFolderId = folderId, ArchivedAt = archivedAt });
            db.Series.Add(new Series { Title = "B", RootFolderId = folderId, ArchivedAt = archivedAt });
});
        Equal("error.rootFolder.inUseArchived(count=2)", ConflictError(await Controller().Delete(folderId, default)));
        _db.Do(db =>
{
db.Series.Add(new Series { Title = "C", RootFolderId = folderId });
});
        Equal("error.rootFolder.inUse", ConflictError(await Controller().Delete(folderId, default)));
    }
    [Fact] public async Task Delete_retires_the_folders_health_rows_and_resolves_their_findings() {
        var folderId = SeedFolder();
        var keptId = SeedFolder();
        int goneId = 0, keptRowId = 0;
        _db.Do(db =>
{
var gone = new HealthFile { RootFolderId = folderId, RelativePath = "a.cbz", Status = "complete", ContentHash = "H" };
            var kept = new HealthFile { RootFolderId = keptId, RelativePath = "b.cbz", Status = "complete", ContentHash = "K" };
            db.HealthFiles.AddRange(gone, kept);
            db.SaveChanges();
            goneId = gone.Id;
            keptRowId = kept.Id;
            db.HealthFindings.Add(new HealthFinding { FileId = gone.Id, Version = gone.Version, Kind = "unlinked", MessageKey = "health.finding.unlinked" });
            db.HealthFindings.Add(new HealthFinding { FileId = kept.Id, Version = kept.Version, Kind = "unlinked", MessageKey = "health.finding.unlinked" });
});
        NoContentRes(await Controller().Delete(folderId, default));
        using var check = _db.NewContext();
        True(check.HealthFiles.Single(f => f.Id == goneId).Removed);
        Equal("resolved", check.HealthFindings.Single(f => f.FileId == goneId).State);
        False(check.HealthFiles.Single(f => f.Id == keptRowId).Removed);
        Equal("open", check.HealthFindings.Single(f => f.FileId == keptRowId).State);
        Empty(check.RootFolders.Where(f => f.Id == folderId));
    }
    [Fact] public async Task Delete_cancels_waiting_health_operations_and_scans_of_the_folder() {
        var folderId = SeedFolder();
        int waitingId, applyingId, scanId;
        using (var db = _db.NewContext()) {
            var file = new HealthFile { RootFolderId = folderId, RelativePath = "a.cbz" };
            db.HealthFiles.Add(file);
            db.SaveChanges();
            var waiting = new HealthOperation { FileId = file.Id, Status = "downloading" };
            var applying = new HealthOperation { FileId = file.Id, Status = "applying" };
            var scan = new HealthScan { RootFolderId = folderId };
            db.HealthOperations.AddRange(waiting, applying);
            db.HealthScans.Add(scan);
            db.SaveChanges();
            (waitingId, applyingId, scanId) = (waiting.Id, applying.Id, scan.Id);
        }
        NoContentRes(await Controller().Delete(folderId, default));
        using var check = _db.NewContext();
        Equal("cancelled", check.HealthOperations.Single(o => o.Id == waitingId).Status);
        Equal("applying", check.HealthOperations.Single(o => o.Id == applyingId).Status);
        Equal("cancelled", check.HealthScans.Single(s => s.Id == scanId).Status);
    }
    private static string ConflictError(IActionResult result) => (string)((ConflictObjectResult)result).Value!.GetType().GetProperty("error")!.GetValue(((ConflictObjectResult)result).Value)!;
    [Fact] public async Task Delete_rejects_a_folder_whose_series_are_outside_the_callers_scope() {
        var folderId = SeedFolder();
        int adminId;
        using (var db = _db.NewContext()) {
            db.Series.Add(new Series { Title = "X", RootFolderId = folderId });
            db.SaveChanges();
            adminId = _db.SeedUser("restricted-admin", MakiPermission.Admin);
        }
        var controller = new RootFolderController(Loc, _db.NewContext(adminId, allRootFolders: false), _snapshots, new TestCurrentUser(adminId, permissions: MakiPermission.Admin, allRootFolders: false));
        IsType<ConflictObjectResult>(await controller.Delete(folderId, default));
    }
    [Fact] public async Task Delete_evicts_the_snapshots_of_users_granted_the_folder() {
        var granted = _db.SeedUser("granted", MakiPermission.None, allRootFolders: false);
        var other = _db.SeedUser("other", MakiPermission.None, allRootFolders: false);
        int folderId = 0;
        _db.Do(db =>
{
var folder = new RootFolder { Path = TempDir() };
            db.RootFolders.Add(folder);
            db.SaveChanges();
            folderId = folder.Id;
            db.UserRootFolders.Add(new UserRootFolder { UserId = granted, RootFolderId = folderId });
});
        foreach (var userId in new[] { granted, other }) {
            _snapshots.Set(new UserSnapshot(userId, "u", MakiPermission.None, false, new HashSet<int> { folderId }, "safe"), _snapshots.Generation);
        }
        NoContentRes(await Controller().Delete(folderId, default));
        Null(_snapshots.Get(granted));
        NotNull(_snapshots.Get(other));
    }
}
