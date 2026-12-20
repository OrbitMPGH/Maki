namespace Maki.Api.Services;

public static class HealthDuplicates {
    public sealed record Copy(int Id, string Version, int RootFolderId, string RelativePath, long Size,
        int? ChapterFileId, string ContentHash, bool Kept, bool KeptOnDisk) {
        public bool Missing => Size < 0;
        public bool Spare => !Kept && !Missing && KeptOnDisk;
    }

    public static async Task<Dictionary<string, List<Copy>>> GroupsAsync(MakiDbContext db, IQueryable<string> hashes, CancellationToken ct) {
        var rows = await db.HealthFiles.AsNoTracking()
            .Where(f => !f.Removed && f.ContentHash != null && hashes.Contains(f.ContentHash))
            .Select(f => new { f.Id, f.Version, f.RootFolderId, f.RelativePath, f.Size, f.ChapterFileId, ContentHash = f.ContentHash! })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.ContentHash).ToDictionary(g => g.Key, g => {
            var linked = g.Any(r => r.ChapterFileId != null);
            var keep = linked ? (int?)null : g.Where(r => r.Size >= 0).Select(r => (int?)r.Id).Min();
            var keptOnDisk = linked ? g.Any(r => r.ChapterFileId != null && r.Size >= 0) : keep != null;
            return g
                .Select(r => new Copy(r.Id, r.Version, r.RootFolderId, r.RelativePath, r.Size, r.ChapterFileId, r.ContentHash,
                    linked ? r.ChapterFileId != null : r.Id == keep, keptOnDisk))
                .OrderByDescending(c => c.Kept)
                .ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        });
    }

    public static async Task<HealthFile?> RelinkTargetAsync(MakiDbContext db, HealthFile file, CancellationToken ct, Func<string, string, FileSameness>? sameFile = null) {
        if (file.ContentHash == null || LibraryPaths.TopFolder(file.RelativePath) is not { } folder) return null;
        var rootPath = await db.RootFolders.Where(r => r.Id == file.RootFolderId).Select(r => r.Path).FirstOrDefaultAsync(ct);
        if (rootPath == null || LibraryPaths.Resolve(rootPath, file.RelativePath) is not { } path) return null;
        var candidates = await db.HealthFiles
            .Where(f => f.Id != file.Id && !f.Removed && f.Size >= 0 && f.Status != "pending" && f.ChapterFileId == null
                && f.RootFolderId == file.RootFolderId && f.ContentHash == file.ContentHash)
            .OrderBy(f => f.Id)
            .ToListAsync(ct);
        foreach (var candidate in candidates) {
            if (!LibraryPaths.FolderComparer.Equals(LibraryPaths.TopFolder(candidate.RelativePath), folder)) continue;
            if ((await HealthInventory.RecordsAtAsync(db, file.RootFolderId, candidate.RelativePath, ct)).Count > 0) continue;
            if (LibraryPaths.Resolve(rootPath, candidate.RelativePath) is { } candidatePath
                && (sameFile ?? FileIdentity.Compare)(path, candidatePath) == FileSameness.Different) return candidate;
        }
        return null;
    }

    public static Task<int> ResolveLonelyAsync(MakiDbContext db, IReadOnlyCollection<string>? hashes, CancellationToken ct) {
        var files = db.HealthFiles.Where(f => !f.Removed && f.ContentHash != null);
        if (hashes != null) files = files.Where(f => hashes.Contains(f.ContentHash!));
        var lonely = files.Where(f => !db.HealthFiles.Any(o => o.Id != f.Id && !o.Removed && o.ContentHash == f.ContentHash));
        return db.HealthFindings
            .Where(x => x.Kind == "duplicate" && x.State != "resolved" && lonely.Any(f => f.Id == x.FileId))
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, "resolved"), ct);
    }
}
