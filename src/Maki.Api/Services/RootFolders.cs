using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>Asked before anything is created in a root folder.</summary>
public static class RootFolders
{
    /// <summary>
    /// Whether the root folder is there to write to. A share that is not mounted is often still a directory (an empty
    /// mount point), and a folder made under it lands on the local disk instead. So beyond existing, a root folder the
    /// library already has files in must not be empty. A new, empty root with no files on record is fine.
    /// </summary>
    public static async Task<bool> IsOnlineAsync(MakiDbContext db, RootFolder root, CancellationToken ct) =>
        await RootAvailability.IsOnlineAsync(root.Path, await db.ChapterFiles.IgnoreQueryFilters().AnyAsync(
            f => db.Series.IgnoreQueryFilters().Any(s => s.Id == f.SeriesId && s.RootFolderId == root.Id), ct), ct);
}
