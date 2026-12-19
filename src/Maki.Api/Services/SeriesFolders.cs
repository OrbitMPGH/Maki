using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class SeriesFolders
{
    public static async Task<List<string>> ForAsync(MakiDbContext db, Series series, CancellationToken ct)
    {
        var paths = await db.ChapterFiles
            .Where(f => f.SeriesId == series.Id).Select(f => f.RelativePath).ToListAsync(ct);
        var others = (await db.Series
                .Where(s => s.RootFolderId == series.RootFolderId && s.Id != series.Id).Select(s => s.FolderName)
                .ToListAsync(ct))
            .ToHashSet(LibraryPaths.FolderComparer);

        var folders = new List<string> { series.FolderName };
        var seen = new HashSet<string>(folders, LibraryPaths.FolderComparer);
        foreach (var path in paths)
        {
            if (LibraryPaths.TopFolder(path) is { } folder && folder is not ("" or "." or "..") &&
                !others.Contains(folder) && seen.Add(folder))
                folders.Add(folder);
        }

        return folders;
    }

    public static async Task<bool> SharedAsync(MakiDbContext db, Series series, CancellationToken ct)
    {
        if ((await SeriesCreationService.SeriesFoldersInRootAsync(db, series.RootFolderId, series.Id, ct))
            .Contains(series.FolderName))
        {
            return true;
        }

        var pattern = series.FolderName.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
        return (await db.ChapterFiles
                .Where(f => f.SeriesId != series.Id &&
                            db.Series.Any(s => s.Id == f.SeriesId && s.RootFolderId == series.RootFolderId) &&
                            EF.Functions.Like(f.RelativePath, pattern, @"\"))
                .Select(f => f.RelativePath)
                .ToListAsync(ct))
            .Any(p => LibraryPaths.FolderComparer.Equals(LibraryPaths.TopFolder(p), series.FolderName));
    }

    public static int PruneTree(string folder, string? makiCover)
    {
        foreach (var dir in LibraryPaths.EnumerateDirectoriesNoLinks(folder).OrderByDescending(d => d.Length).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir, recursive: false);
        }

        var left = Directory.EnumerateFileSystemEntries(folder).ToList();
        if (left.Any(p => makiCover is null || !LibraryPaths.FolderComparer.Equals(p, makiCover) || Directory.Exists(p)))
            return left.Count;

        foreach (var cover in left)
            File.Delete(cover);

        Directory.Delete(folder, recursive: false);
        return 0;
    }

    public static void RemoveIfEmpty(string dir)
    {
        if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            Directory.Delete(dir, recursive: false);
    }
}
