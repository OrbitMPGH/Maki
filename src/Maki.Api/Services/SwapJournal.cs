using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Core.Paths;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// A note on disk about a library file being replaced, written before the original goes into
/// <c>.maki-trash</c> and removed once the rows are saved or the original is back. When the process ends in
/// between, or anything throws there, nothing else says that the trash holds the only copy of the original: no history row names it, and
/// a hardlinked copy keeps its old write time, so the purge would take it for expired trash.
/// <see cref="RecoverAsync"/> puts such an original back. Kept in the config folder, so a start with nothing to
/// recover never touches a library share.
/// </summary>
public static class SwapJournal
{
    /// <param name="Root">The root folder's path.</param>
    /// <param name="Library">The replaced file, relative to the root.</param>
    /// <param name="Trash">The original's place in the trash, relative to the root.</param>
    /// <param name="ChapterFileId">The replaced file's row, or null when no row named it.</param>
    /// <param name="ReplacedAt">That row's <c>ReplacedAtUtc</c> before the swap, which a committed replacement changes.</param>
    /// <param name="DropOriginal">Whether the original is only kept until the rows are saved, as on a plain download.</param>
    internal sealed record Entry(string Root, int SeriesId, string Library, string Trash, int? ChapterFileId,
        DateTime? ReplacedAt, bool DropOriginal, Stamp Original, Stamp Packaged);

    /// <summary>A file's length and write time, which a rename keeps.</summary>
    internal sealed record Stamp(long Length, long WrittenTicks)
    {
        public static Stamp? Of(string path) =>
            UpgradeTrash.StampOf(path) is { } stamp ? new Stamp(stamp.Length, stamp.Written.Ticks) : null;
    }

    private static string Folder(AppPaths paths) => Path.Combine(paths.ConfigDir, "swaps");

    /// <summary>
    /// Records the swap and holds its trash path against a purge (<see cref="UpgradeTrash.KeepWhileSwapping"/>) until
    /// the returned swap is disposed, which keeps the note unless <see cref="Swap.Settled"/> was called. Null when either file cannot be read, which the swap then reports itself.
    /// Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the note cannot be written;
    /// the swap must not start then.
    /// </summary>
    /// <param name="packaged">The file about to take the original's place.</param>
    public static Swap? Begin(AppPaths paths, string root, int seriesId, string library, string trash, string packaged,
        int? chapterFileId, DateTime? replacedAt, bool dropOriginal, ILogger logger)
    {
        if (LibraryPaths.Resolve(root, library) is not { } libraryPath || Stamp.Of(libraryPath) is not { } original ||
            LibraryPaths.Resolve(root, trash) is not { } trashPath || Stamp.Of(packaged) is not { } replacement)
        {
            return null;
        }

        var folder = Folder(paths);
        Directory.CreateDirectory(folder);
        var note = Path.Combine(folder, $"{Guid.NewGuid():N}.json");
        var held = UpgradeTrash.KeepWhileSwapping(trashPath);
        try
        {
            using var stream = new FileStream(note, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(stream, new Entry(root, seriesId, library, trash, chapterFileId, replacedAt,
                dropOriginal, original, replacement));
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            held.Dispose();
            TryDelete(note, logger);
            throw;
        }

        return new Swap(note, held, logger);
    }

    public sealed class Swap(string note, IDisposable held, ILogger logger) : IDisposable
    {
        private bool _settled;

        /// <summary>The rows are saved, or the library holds the original again: nothing is left to recover.</summary>
        public void Settled() => _settled = true;

        public void Dispose()
        {
            // The note goes first: while the path is held no recovery looks at it.
            if (_settled)
            {
                TryDelete(note, logger);
            }

            held.Dispose();
        }
    }

    /// <summary>
    /// Settles every swap the process ended in the middle of. An original whose replacement was never saved goes back
    /// to the library, so the file matches its row again. A root folder that does not answer keeps its notes for the
    /// next run. Returns the trash paths still waiting, which a purge must leave alone.
    /// </summary>
    public static async Task<IReadOnlySet<string>> RecoverAsync(MakiDbContext db, AppPaths paths, ILogger logger, CancellationToken ct)
    {
        var waiting = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var folder = Folder(paths);
        if (!Directory.Exists(folder))
        {
            return waiting;
        }

        foreach (var note in Directory.GetFiles(folder, "*.json"))
        {
            Entry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllTextAsync(note, ct));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not read {Path}", note);
                continue;
            }
            catch (JsonException)
            {
                // Cut off while it was written, so the swap it was for never began.
                entry = null;
            }

            if (entry is null || LibraryPaths.Resolve(entry.Root, entry.Library) is not { } library ||
                LibraryPaths.Resolve(entry.Root, entry.Trash) is not { } trash)
            {
                TryDelete(note, logger);
                continue;
            }

            // Asked before the lock, which a running swap holds.
            if (UpgradeTrash.IsSwapping(trash))
            {
                continue;
            }

            try
            {
                if (!await db.RootFolders.IgnoreQueryFilters().AnyAsync(r => r.Path == entry.Root, ct))
                {
                    logger.LogWarning("Dropped the note of an interrupted replacement of {Path}: {Root} is no longer a root folder",
                        library, entry.Root);
                    TryDelete(note, logger);
                    continue;
                }

                if (!await RootAvailability.IsOnlineAsync(entry.Root, holdsFiles: true, ct))
                {
                    waiting.Add(Path.GetFullPath(trash));
                    continue;
                }

                using var seriesLock = await SeriesLocks.SeriesAsync(entry.SeriesId, ct);
                await SettleAsync(db, entry, library, trash, logger);
                TryDelete(note, logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Could not finish the interrupted replacement of {Path}; the original stays at {Trash}", library, trash);
                waiting.Add(Path.GetFullPath(trash));
            }
        }

        return waiting;
    }

    private static async Task SettleAsync(MakiDbContext db, Entry entry, string library, string trash, ILogger logger)
    {
        if (Stamp.Of(trash) is null)
        {
            return;
        }

        var named = await db.UpgradeHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath == entry.Trash) ||
                    await db.PageConversionHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath == entry.Trash);
        if (named)
        {
            return;
        }

        var current = Stamp.Of(library);
        if (current == entry.Original)
        {
            File.Delete(trash);
            return;
        }

        var row = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => entry.ChapterFileId == null ? f.SeriesId == entry.SeriesId && f.RelativePath == entry.Library : f.Id == entry.ChapterFileId)
            .Select(f => new { f.ReplacedAtUtc })
            .FirstOrDefaultAsync();
        var saved = row is not null && (entry.ChapterFileId is null || row.ReplacedAtUtc != entry.ReplacedAt);
        if (saved && entry.DropOriginal)
        {
            File.Delete(trash);
            return;
        }

        // Only over the copy the swap brought in, or where the swap left nothing.
        if (!saved && (current == entry.Packaged || (current is null && Directory.Exists(Path.GetDirectoryName(library)))))
        {
            UpgradeTrash.ReplaceFile(trash, library);
            logger.LogWarning("Maki stopped while replacing {Path}; put the original back", library);
            return;
        }

        FileTimes.TryStamp(trash, DateTime.UtcNow);
        logger.LogWarning("Maki stopped while replacing {Path}, which has changed since; the original stays at {Trash} until the trash is purged",
            library, trash);
    }

    private static void TryDelete(string path, ILogger logger)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Path}", path);
        }
    }
}
