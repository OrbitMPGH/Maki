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
/// between, or anything throws there, nothing else says that the trash holds the only copy of the original: no history
/// row names it, and a hardlinked copy keeps its old write time, so the purge would take it for expired trash.
/// <see cref="RecoverAsync"/> puts such an original back. Kept in the config folder, so a start with nothing to
/// recover never touches a library share.
/// </summary>
public static class SwapJournal
{
    /// <param name="RootId">The root folder's row, whose path an admin may change while the note waits.</param>
    /// <param name="Root">The root folder's path at the time.</param>
    /// <param name="Library">The replaced file, relative to the root.</param>
    /// <param name="Trash">The original's place in the trash, relative to the root.</param>
    /// <param name="ChapterFileId">The replaced file's row, or null when no row named it.</param>
    /// <param name="ReplacedAt">That row's <c>ReplacedAtUtc</c> before the swap, which a committed replacement changes.</param>
    /// <param name="DropOriginal">Whether the original is only kept until the rows are saved, as on a plain download.</param>
    internal sealed record Entry(int RootId, string Root, int SeriesId, string Library, string Trash, int? ChapterFileId,
        DateTime? ReplacedAt, bool DropOriginal, Stamp Original, Stamp Packaged);

    /// <summary>A file's length and write time, which a rename keeps.</summary>
    internal sealed record Stamp(long Length, long WrittenTicks)
    {
        public static Stamp? Of(string path) =>
            UpgradeTrash.StampOf(path) is { } stamp ? new Stamp(stamp.Length, stamp.Written.Ticks) : null;
    }

    private const string DraftSuffix = ".tmp";

    private static string Folder(AppPaths paths) => Path.Combine(paths.ConfigDir, "swaps");

    /// <summary>
    /// Records the swap and holds its trash path against a purge (<see cref="UpgradeTrash.KeepWhileSwapping"/>) until
    /// the returned swap is disposed, which keeps the note unless <see cref="Swap.Settled"/> was called.
    /// Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when either file cannot be read or
    /// the note cannot be written; the swap must not start then.
    /// </summary>
    /// <param name="packaged">The file about to take the original's place.</param>
    public static Swap Begin(AppPaths paths, int rootId, string root, int seriesId, string library, string trash, string packaged,
        int? chapterFileId, DateTime? replacedAt, bool dropOriginal, ILogger logger)
    {
        if (LibraryPaths.Resolve(root, library) is not { } libraryPath || Stamp.Of(libraryPath) is not { } original ||
            LibraryPaths.Resolve(root, trash) is not { } trashPath || Stamp.Of(packaged) is not { } replacement)
        {
            // A share that did not answer for a moment may answer the swap, which would then run without a note.
            throw new IOException($"Could not read {library} or the file to replace it with");
        }

        var folder = Folder(paths);
        Directory.CreateDirectory(folder);
        var note = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.json");
        // Renamed to its name once whole, or a recovery running now could take a half-written note for a torn one.
        var draft = note + DraftSuffix;
        var held = UpgradeTrash.KeepWhileSwapping(trashPath);
        try
        {
            using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                JsonSerializer.Serialize(stream, new Entry(rootId, root, seriesId, library, trash, chapterFileId, replacedAt,
                    dropOriginal, original, replacement));
                stream.Flush(flushToDisk: true);
            }

            File.Move(draft, note);
        }
        catch
        {
            held.Dispose();
            TryDelete(draft, logger);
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
    /// Whether a note still names this trash file, asked by a purge right before it deletes one: a swap that gave up
    /// since <see cref="RecoverAsync"/> ran has let go of the path and may not have been able to stamp the file. Asked by
    /// the path inside the root, since the root itself may have moved. A note that cannot be read counts.
    /// </summary>
    public static bool Names(AppPaths paths, string trashPath)
    {
        var folder = Folder(paths);
        if (!Directory.Exists(folder))
        {
            return false;
        }

        foreach (var note in Directory.GetFiles(folder, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<Entry>(File.ReadAllText(note)) is { } entry &&
                    UpgradeTrash.EndsWithPath(trashPath, entry.Trash))
                {
                    return true;
                }
            }
            catch (FileNotFoundException)
            {
                // Settled just now, by saved rows or a returned original.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
            catch (JsonException)
            {
            }
        }

        return false;
    }

    /// <summary>
    /// Settles every swap the process ended in the middle of. An original whose replacement was never saved goes back
    /// to the library, so the file matches its row again. A root folder that does not answer keeps its notes for the
    /// next run. Returns the trash paths still waiting, which a purge must leave alone.
    /// </summary>
    public static Task<IReadOnlySet<string>> RecoverAsync(MakiDbContext db, AppPaths paths, ILogger logger, CancellationToken ct) =>
        RecoverAsync(db, paths, logger, FileTimes.TryStamp, ct);

    /// <param name="stamp">Sets a file's write time, false where the share refuses.</param>
    internal static async Task<IReadOnlySet<string>> RecoverAsync(MakiDbContext db, AppPaths paths, ILogger logger,
        Func<string, DateTime, bool> stamp, CancellationToken ct)
    {
        var waiting = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var folder = Folder(paths);
        if (!Directory.Exists(folder))
        {
            return waiting;
        }

        foreach (var draft in Directory.GetFiles(folder, "*" + DraftSuffix)
                     .Where(d => File.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddDays(-1)))
        {
            TryDelete(draft, logger);
        }

        // Newest first: of two swaps of one file, the later one's original is what the earlier one brought in. While the
        // later one waits, so does the earlier.
        var unsettled = new HashSet<(int, string)>();
        foreach (var note in Directory.GetFiles(folder, "*.json").OrderDescending(StringComparer.Ordinal))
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
                // Torn by a power cut before it was on disk, so the swap it was for never began.
                entry = null;
            }

            if (entry is null)
            {
                TryDelete(note, logger);
                continue;
            }

            var root = await db.RootFolders.IgnoreQueryFilters()
                .Where(r => r.Id == entry.RootId || r.Path == entry.Root)
                .OrderByDescending(r => r.Id == entry.RootId)
                .Select(r => r.Path)
                .FirstOrDefaultAsync(ct);
            if (root is null)
            {
                logger.LogWarning("Dropped the note of an interrupted replacement of {Path}: {Root} is no longer a root folder",
                    entry.Library, entry.Root);
            }

            if (root is null || LibraryPaths.Resolve(root, entry.Library) is not { } library ||
                LibraryPaths.Resolve(root, entry.Trash) is not { } trash)
            {
                TryDelete(note, logger);
                continue;
            }

            var file = (entry.SeriesId, entry.Library);
            if (unsettled.Contains(file))
            {
                waiting.Add(Path.GetFullPath(trash));
                continue;
            }

            // Asked before the lock, which a running swap holds.
            unsettled.Add(file);
            if (UpgradeTrash.IsSwapping(trash))
            {
                continue;
            }

            try
            {
                if (!await RootAvailability.IsOnlineAsync(root, holdsFiles: true, ct))
                {
                    waiting.Add(Path.GetFullPath(trash));
                    continue;
                }

                using var seriesLock = await SeriesLocks.SeriesAsync(entry.SeriesId, ct);
                await SettleAsync(db, entry, root, library, trash, logger, stamp, ct);
                TryDelete(note, logger);
                unsettled.Remove(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Could not finish the interrupted replacement of {Path}; the original stays at {Trash}", library, trash);
                waiting.Add(Path.GetFullPath(trash));
            }
        }

        return waiting;
    }

    /// <summary>
    /// Throws <see cref="IOException"/>, which keeps the note, when the root folder went away or the original stays in the
    /// trash under its old write time.
    /// </summary>
    private static async Task SettleAsync(MakiDbContext db, Entry entry, string root, string library, string trash,
        ILogger logger, Func<string, DateTime, bool> stamp, CancellationToken ct)
    {
        if (Stamp.Of(trash) is null)
        {
            // A share that has just gone answers like a file that is not there.
            if (await RootAvailability.IsOnlineAsync(root, holdsFiles: true, ct) && Stamp.Of(trash) is null)
            {
                return;
            }

            throw new IOException($"{root} went away");
        }

        var named = await db.UpgradeHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath == entry.Trash) ||
                    await db.PageConversionHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath == entry.Trash);
        if (named)
        {
            return;
        }

        var row = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => entry.ChapterFileId == null ? f.SeriesId == entry.SeriesId && f.RelativePath == entry.Library : f.Id == entry.ChapterFileId)
            .Select(f => new { f.ReplacedAtUtc, f.RelativePath })
            .FirstOrDefaultAsync(ct);
        // A note can wait for its share for days, and the file may have been renamed or deleted in the meantime.
        var deleted = row is null && entry.ChapterFileId is not null;
        if (row is null && entry.ChapterFileId is null && Stamp.Of(library) is null)
        {
            // No row to follow, but a scan may have added the new file before it was renamed.
            var sameSize = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
                .Where(f => f.SeriesId == entry.SeriesId && f.Size == entry.Packaged.Length)
                .Select(f => new { f.ReplacedAtUtc, f.RelativePath })
                .ToListAsync(ct);
            row = sameSize.FirstOrDefault(f =>
                LibraryPaths.Resolve(root, f.RelativePath) is { } path && Stamp.Of(path) == entry.Packaged);
        }

        if (row is not null && LibraryPaths.Resolve(root, row.RelativePath) is { } now)
        {
            library = now;
        }

        var current = Stamp.Of(library);
        if (current == entry.Original)
        {
            File.Delete(trash);
            return;
        }

        var saved = row is not null && (entry.ChapterFileId is null || row.ReplacedAtUtc != entry.ReplacedAt);
        // A library scan that met the new file first changes the row as a save does, so the file itself has to be whole.
        if (saved && entry.DropOriginal && current == entry.Packaged)
        {
            File.Delete(trash);
            return;
        }

        // Only over the copy the swap brought in, or where the swap left nothing.
        if (!saved && !deleted &&
            (current == entry.Packaged || (current is null && Directory.Exists(Path.GetDirectoryName(library)))))
        {
            if (current is null)
            {
                UpgradeTrash.PlaceFile(trash, library);
            }
            else
            {
                UpgradeTrash.ReplaceFile(trash, library);
            }

            // The trash may have dated it. An older note knows the file by its own time.
            stamp(library, new DateTime(entry.Original.WrittenTicks, DateTimeKind.Utc));
            logger.LogWarning("Maki stopped while replacing {Path}; put the original back", library);
            return;
        }

        if (current is null && (!await RootAvailability.IsOnlineAsync(root, holdsFiles: true, ct) || Stamp.Of(library) is not null))
        {
            throw new IOException($"{root} went away");
        }

        // Undated, a hardlinked original looks older than the trash keeps anything, and only the note holds the purge off.
        if (!stamp(trash, DateTime.UtcNow))
        {
            throw new IOException($"Could not date {trash}");
        }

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
