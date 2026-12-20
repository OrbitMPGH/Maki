namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/rootfolder")]

public class RootFolderController(ILocalizer localizer, MakiDbContext db, IUserSnapshotCache snapshots, ICurrentUser currentUser)
    : MakiControllerBase(localizer) {
    [Authorize(AddSeries), HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) {
        var folders = currentUser.AllRootFolders || currentUser.Has(MakiPermission.Admin)
            ? await db.RootFolders.ToListAsync(ct)
            : await db.RootFolders.Where(f => currentUser.RootFolderIds.Contains(f.Id)).ToListAsync(ct);
        return Ok(folders.Select(ToDto));
    }

    [AdminOnly, HttpPost]
    public async Task<IActionResult> Add(RootFolder folder, CancellationToken ct) {
        if (Blank(folder.Path)) return Fail("error.rootFolder.pathRequired");
        if (!Directory.Exists(folder.Path))
            return Fail("error.rootFolder.doesNotExist", new { path = folder.Path });

        var normalized = RootFolderPathService.Normalize(folder.Path);
        if ((await db.RootFolders.Select(f => f.Path).ToListAsync(ct))
            .Any(p => p == folder.Path || (normalized is not null && RootFolderPathService.Normalize(p) is { } existing &&
                                           RootFolderPathService.Under(existing, normalized) && RootFolderPathService.Under(normalized, existing))))
            return ConflictMsg("error.rootFolder.alreadyExists");
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(folder));
    }

    [AdminOnly, HttpGet("browse")]
    public IActionResult Browse(string? path) {
        if (Blank(path)) {
            if (OperatingSystem.IsWindows()) {
                var drives = DriveInfo.GetDrives().Where(d => d.IsReady)
                    .Select(d => new FolderEntry(d.Name.TrimEnd('\\'), d.RootDirectory.FullName))
                    .ToList();
                return Ok(new FolderListing("", null, drives));
            }
            path = "/";
        }
        string full;
        try { full = Path.GetFullPath(path); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
            return Fail("error.rootFolder.doesNotExist", new { path });
        }
        if (!Directory.Exists(full)) return Fail("error.rootFolder.doesNotExist", new { path });
        List<FolderEntry> entries;
        try {
            entries = new DirectoryInfo(full)
                .EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, })
                .Select(d => new FolderEntry(d.Name, d.FullName))
                .OrderBy(e => e.Name, OrdIgnoreCase)
                .ToList();
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return Fail("error.rootFolder.notReadable", new { path = full });
        }
        var parent = Directory.GetParent(full)?.FullName ?? (OperatingSystem.IsWindows() ? "" : null);
        return Ok(new FolderListing(full, parent, entries));
    }

    public record FolderEntry(string Name, string Path);
    public record FolderListing(string Path, string? Parent, List<FolderEntry> Folders);
    public record ChangePathRequest(string? Path);
    [AdminOnly, HttpPost("{id:int}/path/check")]
    public async Task<IActionResult> CheckPath(int id, ChangePathRequest request, [FromServices] RootFolderPathService paths, CancellationToken ct) =>
        Answer(await paths.CheckAsync(id, request.Path, ct), check => Ok(check));
    [AdminOnly, HttpPut("{id:int}/path")]
    public async Task<IActionResult> ChangePath(int id, ChangePathRequest request, [FromServices] RootFolderPathService paths, CancellationToken ct) =>
        Answer(await paths.ApplyAsync(id, request.Path, ct), check => check.Busy.Count > 0
            ? Conflict(new { busy = check.Busy })
            : Ok(ToDto(new RootFolder { Id = check.Id, Path = check.Path })));
    IActionResult Answer(RootFolderPathOutcome outcome, Func<RootFolderPathCheck, IActionResult> checkedResult) =>
        outcome switch {
            { NotFound: true } => NotFound(),
            { Refusal: { Conflict: true } refusal } => ConflictMsg(refusal.Key, refusal.Args),
            { Refusal: { } refusal } => Fail(refusal.Key, refusal.Args),
            _ => checkedResult(outcome.Check!),
        };
    public record MinFreeRequest(long? MinFreeBytes);
    [AdminOnly, HttpPut("{id:int}/minfree")]
    public async Task<IActionResult> SetMinFree(int id, MinFreeRequest request, [FromServices] DownloadDiskHold? diskHold, CancellationToken ct) {
        if (request.MinFreeBytes < 0) return Fail("error.rootFolder.minFreeNegative");
        var folder = await db.RootFolders.FindAsync([id], ct);
        if (folder is null) return NotFound();
        folder.MinFreeBytes = request.MinFreeBytes;
        await db.SaveChangesAsync(ct);
        diskHold?.Expire();
        return Ok(ToDto(folder));
    }

    [AdminOnly, HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) {
        var folder = await db.RootFolders.FindAsync([id], ct);
        if (folder is null) return NotFound();

        var users = db.Series.IgnoreQueryFilters().Where(s => s.RootFolderId == id);
        if (await users.Active().AnyAsync(ct)) return ConflictMsg("error.rootFolder.inUse");
        if (await users.CountAsync(ct) is > 0 and var archived)
            return ConflictMsg("error.rootFolder.inUseArchived", new { count = archived });

        var grantees = await db.UserRootFolders.Where(g => g.RootFolderId == id).Select(g => g.UserId).ToListAsync(ct);

        await HealthOperationService.MutationGate.WaitAsync(ct);
        try {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var files = db.HealthFiles.Where(f => f.RootFolderId == id);
            await db.HealthOperations
                .Where(o => o.Status != "completed" && o.Status != "failed" && o.Status != "cancelled" && o.Status != "applying" && o.Status != "deleting" && files.Any(f => f.Id == o.FileId))
                .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "cancelled").SetProperty(o => o.FinishedAt, UtcNow), ct);
            await db.HealthScans.Where(s => s.RootFolderId == id && (s.Status == "pending" || s.Status == "running"))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "cancelled"), ct);
            await HealthInventory.RetireAsync(db, files, ct);
            db.RootFolders.Remove(folder);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        } finally { HealthOperationService.MutationGate.Release(); }
        foreach (var userId in grantees) snapshots.Evict(userId);
        return NoContent();
    }

    static object ToDto(RootFolder folder) => new {
        folder.Id, folder.Path, FreeSpace = DiskSpace.AvailableFor(folder.Path), Accessible = Directory.Exists(folder.Path),
        folder.MinFreeBytes, DefaultMinFreeBytes = RootFolder.DefaultMinFreeBytes};
}
