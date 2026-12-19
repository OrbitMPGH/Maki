using System.Text;
using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public class ChapterFileDeletion(MakiDbContext db, ReaderArchiveCache archives, TimeProvider time,
    RecycleBinService bin, ILogger<ChapterFileDeletion> logger)
{
    public RecycleBinService Bin => bin;

    public sealed record Result(int Deleted, int Kept, int Failed, int ChaptersRemoved);

    public async Task<HashSet<string>> ClaimedAsync(
        IReadOnlyCollection<string> absolutePaths, IReadOnlySet<int> leaving, CancellationToken ct)
    {
        var claimed = new HashSet<string>(LibraryPaths.FolderComparer);
        if (absolutePaths.Count == 0) return claimed;

        var wanted = absolutePaths.ToHashSet(LibraryPaths.FolderComparer);
        var names = absolutePaths.Select(Path.GetFileName).OfType<string>().ToHashSet(LibraryPaths.FolderComparer);
        var roots = await db.RootFolders.IgnoreQueryFilters().AsNoTracking()
            .ToDictionaryAsync(r => r.Id, r => r.Path, ct);
        var files = db.ChapterFiles.IgnoreQueryFilters();
        if (names.Count <= NamePrefilterLimit)
        {
            var patterns = names.Select(NamePattern).Distinct().ToList();
            files = files.Where(f => patterns.Any(p => EF.Functions.Like(f.RelativePath, p, @"\")));
        }

        var rows = await (from f in files
                          join s in db.Series.IgnoreQueryFilters() on f.SeriesId equals s.Id
                          select new { f.Id, f.RelativePath, s.RootFolderId })
            .AsNoTracking().ToListAsync(ct);

        foreach (var row in rows)
        {
            if (leaving.Contains(row.Id) ||
                !names.Contains(Path.GetFileName(LibraryPaths.ComparisonKey(row.RelativePath))) ||
                !roots.TryGetValue(row.RootFolderId, out var rootPath) ||
                LibraryPaths.Resolve(rootPath, row.RelativePath) is not { } absolute)
                continue;

            if (wanted.Contains(absolute)) claimed.Add(absolute);
        }

        return claimed;
    }

    internal const int NamePrefilterLimit = 16;

    private static string NamePattern(string name)
    {
        var pattern = new StringBuilder("%");
        foreach (var rune in name.EnumerateRunes())
        {
            if (!rune.IsAscii)
            {
                pattern.Append('_');
                continue;
            }

            if (rune.Value is '%' or '_' or '\\') pattern.Append('\\');

            pattern.Append((char)rune.Value);
        }

        return pattern.ToString();
    }

    public sealed record DiskTarget(string RelativePath, string? AbsolutePath, bool Claimed)
    {
        public bool Deletable => AbsolutePath is not null && !Claimed;
    }

    public async Task<List<DiskTarget>> TargetsAsync(
        string rootPath, IEnumerable<string> relativePaths, IReadOnlySet<int> leaving, CancellationToken ct)
    {
        var resolved = relativePaths
            .Select(p => (Relative: p, Absolute: LibraryPaths.ResolveForDelete(rootPath, p))).ToList();
        var claimed = await ClaimedAsync(resolved.Select(r => r.Absolute).OfType<string>().ToList(), leaving, ct);
        return resolved
            .Select(r => new DiskTarget(r.Relative, r.Absolute, r.Absolute is not null && claimed.Contains(r.Absolute)))
            .ToList();
    }

    public bool DeleteFromDisk(string absolutePath)
    {
        try { File.Delete(absolutePath); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {File}", absolutePath);
            return false;
        }

        return true;
    }

    public async Task<Result> DeleteAsync(
        Series series, IReadOnlyList<ChapterFile> files, CancellationToken ct, RecycleReason? binReason = null,
        bool automatic = false)
    {
        if (files.Count == 0) return new Result(0, 0, 0, 0);

        // An unmounted share reads as every file already deleted, which would let go of the rows and
        // mark the chapters removed while the files are still there.
        if (series.RootFolder is null || !LibraryPaths.RootListable(series.RootFolder.Path))
        {
            if (series.RootFolder is not null)
            {
                logger.LogWarning("Not deleting {Count} files of '{Title}': root folder {Root} is not reachable",
                    files.Count, series.Title, series.RootFolder.Path);
            }

            return new Result(0, 0, files.Count, 0);
        }

        var fileIds = files.Select(f => f.Id).ToList();
        var linked = (await db.Chapters
                .Where(c => c.ChapterFileId != null && fileIds.Contains(c.ChapterFileId.Value))
                .ToListAsync(ct))
            .ToLookup(c => c.ChapterFileId!.Value);

        var resolved = files.ToDictionary(f => f.Id, f => LibraryPaths.ResolveForDelete(series.RootFolder.Path, f.RelativePath));
        var claimed = await ClaimedAsync( resolved.Values.OfType<string>().ToList(), fileIds.ToHashSet(), ct);

        var now = time.GetUtcNow().UtcDateTime;
        int deleted = 0, kept = 0, failed = 0, chaptersRemoved = 0;

        void Let(ChapterFile file)
        {
            foreach (var chapter in linked[file.Id])
            {
                chapter.ChapterFileId = null;
                chapter.FileRemovedAt = now;
                chapter.FileAutoRemoved = automatic;
                if (automatic) chapter.Wanted = false;

                chaptersRemoved++;
            }

            archives.Invalidate(file.Id);
            db.ChapterFiles.Remove(file);
        }

        var binning = new List<(ChapterFile File, RecycleBinEntry Entry)>();
        foreach (var file in files)
        {
            // Resolve, never a bare Combine: RelativePath is stored data, and a row that escapes the
            // root would have this delete an arbitrary file.
            if (resolved[file.Id] is not { } absolute)
            {
                logger.LogWarning("Refusing to delete {File}: resolves outside {Root} or through a linked folder",
                    file.RelativePath, series.RootFolder.Path);
                failed++;
                continue;
            }

            var onDisk = !claimed.Contains(absolute) &&
                (File.Exists(absolute) || new FileInfo(absolute).LinkTarget is not null);
            if (claimed.Contains(absolute))
            {
                logger.LogInformation("Kept {File} on disk: another series' record still points at it", absolute);
                kept++;
            }
            else if (!onDisk && !Directory.Exists(Path.GetDirectoryName(absolute)))
            {
                // Its folder is gone too, which a share that dropped mid-pass looks like, so the
                // file may well still exist. A rescan settles a folder that really went.
                logger.LogWarning("Not letting go of {File}: its folder is not there", absolute);
                failed++;
                continue;
            }
            else if (binReason is { } reason)
            {
                if (onDisk)
                {
                    binning.Add((file, bin.Record(series, series.RootFolder.Path, file.RelativePath, absolute, file,
                        linked[file.Id], reason)));
                    continue;
                }

                // Already gone from disk: nothing to keep, so the row just goes.
                deleted++;
            }
            else if (DeleteFromDisk(absolute)) deleted++;
            else
            {
                failed++;
                continue;
            }

            Let(file);
        }

        if (binning.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            var stuck = new List<RecycleBinEntry>();
            foreach (var (file, entry) in binning)
            {
                if (await bin.MoveInAsync(entry, CancellationToken.None))
                {
                    deleted++;
                    Let(file);
                }
                else
                {
                    failed++;
                    stuck.Add(entry);
                }
            }

            await bin.ForgetAsync(stuck);
        }

        // The disk has already changed, so an aborted request or a shutdown must not leave rows pointing at deleted files.
        await db.SaveChangesAsync(CancellationToken.None);
        return new Result(deleted, kept, failed, chaptersRemoved);
    }
}

public static class ChapterNoteCleanup
{
    public static async Task ForgetAuthorAsync(MakiDbContext db, int userId, CancellationToken ct)
    {
        var own = await db.ChapterNotes.IgnoreQueryFilters().Where(n => n.AuthorId == userId).ToListAsync(ct);
        if (own.Count == 0) return;

        var rootIds = own.Where(n => n.ParentId == null).Select(n => n.Id).ToList();
        var answered = (await db.ChapterNotes.IgnoreQueryFilters()
                .Where(n => n.ParentId != null && rootIds.Contains(n.ParentId.Value) && n.AuthorId != userId)
                .Select(n => n.ParentId!.Value)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        foreach (var note in own)
        {
            if (note.ParentId is null && answered.Contains(note.Id))
            {
                note.Body = string.Empty;
                note.DeletedAt ??= DateTime.UtcNow;
            }
            else db.ChapterNotes.Remove(note);
        }

        var ownReplyIds = own.Where(n => n.ParentId != null).Select(n => n.Id).ToList();
        var foreignParents = own
            .Where(n => n.ParentId is { } p && !rootIds.Contains(p))
            .Select(n => n.ParentId!.Value).Distinct().ToList();
        var emptied = await db.ChapterNotes.IgnoreQueryFilters()
            .Where(r => foreignParents.Contains(r.Id) && r.DeletedAt != null &&
                        !db.ChapterNotes.IgnoreQueryFilters().Any(c => c.ParentId == r.Id && !ownReplyIds.Contains(c.Id)))
            .ToListAsync(ct);
        db.ChapterNotes.RemoveRange(emptied);
    }
}
