using System.Globalization;
using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Inbox;
using Maki.Core.Io;
using Maki.Core.Notifications;
using Maki.Core.Paths;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum FileConversionStatus
{
    Converted,

    /// <summary>Looked at and left as it was; <see cref="FileConversion.Outcome"/> says why.</summary>
    Unchanged,

    /// <summary>Shares its data with a torrent client's seeding copy, so a converted copy would add to the disk, not save.</summary>
    Hardlinked,

    /// <summary>A download, rename or other writer had the file; tried again on the next pass.</summary>
    Busy,

    /// <summary>Not on disk, or could not be read or replaced right now; tried again on the next pass.</summary>
    Failed
}

/// <param name="Reading">Busy because a reader has it open; a pass comes back to it.</param>
public sealed record FileConversion(
    FileConversionStatus Status, long SavedBytes = 0, ArchiveConversionOutcome? Outcome = null, bool Reading = false);

/// <summary>What one pass works out once and reuses for every file.</summary>
public sealed class PageConversionPassCache
{
    /// <summary>Whether hardlinks hold up in each root folder, so each root is probed once.</summary>
    public Dictionary<string, bool> Hardlinks { get; } = new(StringComparer.Ordinal);

    /// <summary>Per series, the files read-file cleanup deletes within <see cref="PageConversionService.CleanupHorizonDays"/>.</summary>
    public Dictionary<int, HashSet<int>> CleanupDue { get; } = [];

    /// <summary>The pass's start stamp, recorded on each history row it writes.</summary>
    public string? PassId { get; init; }
}

/// <summary>
/// Converts the pages of one library file in place. The original goes to the upgrade trash
/// (<c>.maki-trash/&lt;SeriesId&gt;/conv-&lt;FileId&gt;-&lt;name&gt;</c>) and a
/// <see cref="PageConversionHistory"/> row records it, so an undo can put it back until the trash
/// purge removes it after <c>upgrades.trashRetentionDays</c>. The converted copy is built
/// under <c>&lt;root&gt;/.maki/tmp</c>, outside the series lock, and swapped in under it with a rename,
/// so a crash leaves the library path holding one complete archive or the other.
/// </summary>
public class PageConversionService(
    MakiDbContext db, ReaderArchiveCache archives, KavitaScanService kavitaScans, IAppSettings appSettings,
    InboxService inbox, AppPaths paths, ILogger<PageConversionService> logger)
{
    public const string TrashPrefix = "conv-";

    /// <summary>A file read-file cleanup will delete within this many days is not worth converting.</summary>
    public const int CleanupHorizonDays = 7;

    /// <summary>
    /// How long after its last page request a file still counts as being read. A swap mid-chapter changes
    /// the archive version, which drops the chapter's server upscales and cached pages.
    /// </summary>
    public static readonly TimeSpan ReadingQuiet = TimeSpan.FromMinutes(10);

    internal Func<string, string, bool> Hardlink { get; init; } = FileLinker.TryHardlink;

    internal Action<string, string> MoveOver { get; init; } = UpgradeTrash.ReplaceFile;

    internal Func<string, long?> FreeSpace { get; init; } = DiskSpace.AvailableFor;

    internal Action<string> DropCache { get; init; } = PageCache.DropAfterScan;

    /// <summary>
    /// Windows refuses to rename an open file or move the folder it is in, and a conversion can take
    /// minutes, so there it reads a copy rather than holding the library file.
    /// </summary>
    internal bool CopiesSource { get; init; } = OperatingSystem.IsWindows();

    /// <summary>Rewrites the archive; the pages the probe converted are passed in so they are not encoded twice.</summary>
    internal Func<string, string, PageConversionSettings, IReadOnlyList<ProbedPage>?, CancellationToken, Task<ArchiveConversionResult>> Converter { get; init; } =
        ArchivePageConverter.ConvertAsync;

    internal Func<string, PageConversionSettings, CancellationToken, Task<ArchiveProbe>> Probe { get; init; } =
        ArchivePageConverter.ProbePagesAsync;

    public Task<FileConversion> ConvertAsync(int fileId, PageConversionSettings settings, CancellationToken ct) =>
        ConvertAsync(fileId, PageConversionPlan.For(settings), new PageConversionPassCache(), ct);

    public Task<FileConversion> ConvertAsync(int fileId, PageConversionSettings settings,
        PageConversionPassCache cache, CancellationToken ct) =>
        ConvertAsync(fileId, PageConversionPlan.For(settings), cache, ct);

    /// <param name="plan">The plan the pass started with; every file of a pass is decided by the same one.</param>
    /// <param name="cache">Shared across a pass.</param>
    /// <param name="queued">
    /// For <see cref="PageConversionWorker"/>'s queue of new files rather than a pass. A file Maki downloaded
    /// from a source keeps no original, as when downloads converted before placement; an import's still goes
    /// to the trash. Only a download of one of the file's own chapters holds it up, not one anywhere in the
    /// series.
    /// </param>
    public async Task<FileConversion> ConvertAsync(int fileId, PageConversionPlan plan,
        PageConversionPassCache cache, CancellationToken ct, bool queued = false)
    {
        var row = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.Id == fileId)
            .Select(f => new
            {
                File = f,
                Root = db.Series.IgnoreQueryFilters().Where(s => s.Id == f.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault(),
                RootId = db.Series.IgnoreQueryFilters().Where(s => s.Id == f.SeriesId).Select(s => s.RootFolderId).FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct);
        if (row?.Root is null || row.File.ConversionCheckedAtUtc is not null)
        {
            return new FileConversion(FileConversionStatus.Unchanged);
        }

        var file = row.File;
        var path = LibraryPaths.Resolve(row.Root, file.RelativePath);
        if (path is null || !UpgradeTrash.IsReplaceable(file.RelativePath))
        {
            await MarkCheckedAsync(file, PlanAction.HardSkipName, ct);
            return new FileConversion(FileConversionStatus.Unchanged);
        }

        if (!File.Exists(path))
        {
            return new FileConversion(FileConversionStatus.Failed);
        }

        if (HardLinks.IsShared(path))
        {
            await MarkCheckedAsync(file, PlanAction.HardSkipName, ct);
            return new FileConversion(FileConversionStatus.Hardlinked);
        }

        if (await BusyAsync(file, queued, ct))
        {
            return new FileConversion(FileConversionStatus.Busy);
        }

        // Only a split reaches a file conversion already rewrote. Its original is already in the trash
        // (and its history row is extended) or was never kept, so this copy is not kept either.
        var converted = file.OriginalImageFormat is not null;
        var keepOriginal = !converted && (!queued || file.SourceChapterId is null);
        var candidate = PageConversionPlanService.Candidate(file,
            await PageConversionPlanService.SeriesFactsAsync(db, file.SeriesId, ct));
        var action = converted ? plan.ResolveConverted(candidate) : plan.Resolve(candidate);
        if (action is not PlanAction.Convert { Settings: var settings })
        {
            await MarkCheckedAsync(file, action.Name, ct);
            return new FileConversion(FileConversionStatus.Unchanged);
        }

        // Left unchecked: whether it is still due when the next pass comes round can change.
        if (await CleanupDueAsync(file, cache, ct))
        {
            return new FileConversion(FileConversionStatus.Unchanged);
        }

        // Only now, or a file the plan leaves alone would keep a pass waiting for its reader.
        if (archives.ReadWithin(path, ReadingQuiet))
        {
            return new FileConversion(FileConversionStatus.Busy, Reading: true);
        }

        // A pass reads each file end to end once and never again soon, so whatever it leaves as it was goes
        // out of the page cache. A queued file is a fresh download, likely to be read next.
        void LeaveCold()
        {
            if (!queued)
            {
                DropCache(path);
            }
        }

        if (!await StartEncodingAsync(file, ct))
        {
            await MarkCheckedAsync(file, PlanAction.HardSkipName, ct);
            RaiseInterrupted(file);
            return new FileConversion(FileConversionStatus.Unchanged);
        }

        var before = new FileInfo(path);
        var (length, written) = (before.Length, before.LastWriteTimeUtc);
        var tmp = Path.Combine(row.Root, ".maki", "tmp", $"{TrashPrefix}{fileId.ToString(CultureInfo.InvariantCulture)}.cbz");
        ArchiveConversionResult result;
        bool hardlinks;
        try
        {
            var probe = await Probe(path, settings, ct);
            if (!probe.Worth)
            {
                await MarkCheckedAsync(file, action.Name, ct);
                LeaveCold();
                return new FileConversion(FileConversionStatus.Unchanged, Outcome: ArchiveConversionOutcome.NotSmaller);
            }

            hardlinks = true;
            if (keepOriginal && !cache.Hardlinks.TryGetValue(row.Root, out hardlinks))
            {
                hardlinks = HardlinksHoldUp(row.Root);
                cache.Hardlinks[row.Root] = hardlinks;
            }

            if (!HasRoomToSwap(row.Root, file.RelativePath, length, hardlinks))
            {
                return new FileConversion(FileConversionStatus.Failed);
            }

            var source = CopiesSource ? Path.ChangeExtension(tmp, ".source.cbz") : path;
            try
            {
                if (source != path)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                    File.Copy(path, source, overwrite: true);
                    // The copy keeps the library file's write time, which the housekeeping tmp sweep would
                    // read as a day-old leftover and delete mid-conversion.
                    FileTimes.TryStamp(source, DateTime.UtcNow);
                }

                result = await Converter(source, tmp, settings, probe.AllPages, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not convert {Path}", path);
                LeaveCold();
                return new FileConversion(FileConversionStatus.Failed);
            }
            finally
            {
                if (source != path)
                {
                    TryDelete(source);
                }
            }
        }
        finally
        {
            await EndEncodingAsync();
        }

        if (result.Outcome != ArchiveConversionOutcome.Converted)
        {
            await MarkCheckedAsync(file, action.Name, ct);
            LeaveCold();
            return new FileConversion(FileConversionStatus.Unchanged, Outcome: result.Outcome);
        }

        var swapped = false;

        try
        {
            using var seriesLock = await SeriesLocks.SeriesAsync(file.SeriesId, ct);
            var current = await db.ChapterFiles.IgnoreQueryFilters().FirstOrDefaultAsync(f => f.Id == fileId, ct);
            var onDisk = new FileInfo(path);
            if (current is null || current.RelativePath != file.RelativePath || current.ConversionCheckedAtUtc is not null ||
                !onDisk.Exists || onDisk.Length != length || onDisk.LastWriteTimeUtc != written ||
                await BusyAsync(current, queued, ct))
            {
                LeaveCold();
                return new FileConversion(FileConversionStatus.Busy);
            }

            if (archives.ReadWithin(path, ReadingQuiet))
            {
                return new FileConversion(FileConversionStatus.Busy, Reading: true);
            }

            var chapterId = await db.Chapters.IgnoreQueryFilters()
                .Where(c => c.ChapterFileId == current.Id)
                .OrderBy(c => c.Id)
                .Select(c => (int?)c.Id)
                .FirstOrDefaultAsync(ct);
            var trashRelative = keepOriginal ? await NewTrashPathAsync(row.Root, current, path, ct) : null;
            SwapJournal.Swap? begun;
            try
            {
                begun = trashRelative is null
                    ? null
                    : SwapJournal.Begin(paths, row.RootId, row.Root, current.SeriesId, current.RelativePath, trashRelative, tmp,
                        current.Id, current.ReplacedAtUtc, dropOriginal: false, logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not note the conversion of {Path}; left as it was", path);
                LeaveCold();
                return new FileConversion(FileConversionStatus.Failed);
            }

            // Until the history row names it, the purge's orphan sweep must not read the trash copy as old.
            using var note = begun;
            var swap = keepOriginal
                ? Swap(row.Root, trashRelative!, path, tmp, hardlinks, (length, written))
                : Replace(path, tmp) ? SwapResult.Swapped : SwapResult.LeftAsItWas;
            // Not for OriginalGone: a share that went away also answers that the trash copy is gone.
            if (swap is SwapResult.LeftAsItWas or SwapResult.BeingRead)
            {
                note?.Settled();
            }

            if (swap is SwapResult.OriginalInTrash or SwapResult.OriginalGone)
            {
                // The library file is neither the original nor the converted copy. A later pass would convert it
                // again and leave the real original in the trash with no row, so it waits for an admin.
                await MarkCheckedAsync(current, PlanAction.HardSkipName, CancellationToken.None);
                RaiseRestoreFailed(current, chapterId, trashRelative!, swap == SwapResult.OriginalInTrash);
            }

            if (swap == SwapResult.BeingRead)
            {
                return new FileConversion(FileConversionStatus.Busy, Reading: true);
            }

            if (swap != SwapResult.Swapped)
            {
                LeaveCold();
                return new FileConversion(FileConversionStatus.Failed);
            }

            swapped = true;

            // The bytes have changed: from here the row has to be saved whatever happens.
            archives.Invalidate(current.Id);
            var (pathBefore, sizeBefore) = (current.RelativePath, current.Size);
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
                if (result.Split is { IsEmpty: false } split && result.PagesBefore is { } pagesBefore)
                {
                    await PageSplitRemap.ApplyAsync(db, current.Id, pagesBefore, split, undo: false, CancellationToken.None);
                }

                var acquired = current.MeasuredAtUtc is null ? null : current.ImageFormat;
                var now = DateTime.UtcNow;
                var (formatBefore, savedBefore, splitBefore) =
                    (current.OriginalImageFormat, current.ConversionSavedBytes, current.SplitPageCount);
                var history = converted && result.Split is not null
                    ? await PageConversionUndoService.Restorable(db, current.SeriesId)
                        .Where(h => h.ChapterFileId == current.Id)
                        .FirstOrDefaultAsync(CancellationToken.None)
                    : null;
                PageConversionOptions.Apply(current, result, acquired, action.Name, now);
                current.SplitPageCount = result.Split is { IsEmpty: false } cut && result.PagesBefore is { } namesBefore
                    ? cut.NewStart(namesBefore.Count)
                    : splitBefore;
                if (converted)
                {
                    current.OriginalImageFormat = formatBefore;
                    current.ConversionSavedBytes = savedBefore + result.SavedBytes;
                }

                current.Size = new FileInfo(path).Length;
                current.ConversionQueuedAtUtc = null;
                if (history is not null)
                {
                    // The trash still holds the original from before the first conversion, which an undo
                    // restores, so the split map has to describe the way from there.
                    history.BytesAfter = current.Size;
                    history.ResultFormat = result.ResultFormat;
                    history.SplitPages = (PageSplitMap.Parse(history.SplitPages) is { } earlier
                        ? earlier.Then(result.Split!)
                        : result.Split!).ToString();
                }

                if (trashRelative is not null)
                {
                    db.PageConversionHistory.Add(new PageConversionHistory
                    {
                        ChapterFileId = current.Id,
                        SeriesId = current.SeriesId,
                        ChapterId = chapterId,
                        PassId = cache.PassId,
                        TrashPath = trashRelative,
                        TrashBytes = length,
                        Action = action.Name,
                        BytesBefore = length,
                        BytesAfter = current.Size,
                        SourceFormat = result.SourceFormat,
                        ResultFormat = result.ResultFormat,
                        SplitPages = result.Split?.ToString(),
                        CreatedAtUtc = now
                    });
                }

                await db.SaveChangesAsync(CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);
                note?.Settled();
                PageConversionPreviewService.InvalidateSamples();
            }
            catch when (trashRelative is not null)
            {
                var back = PutOriginalBack(row.Root, trashRelative, path);
                if (back == SwapResult.LeftAsItWas)
                {
                    note?.Settled();
                }

                archives.Invalidate(current.Id);
                if (back is SwapResult.OriginalInTrash or SwapResult.OriginalGone)
                {
                    await HardSkipAfterFailedCommitAsync(current.Id, pathBefore, sizeBefore, path);
                    RaiseRestoreFailed(current, chapterId, trashRelative, back == SwapResult.OriginalInTrash);
                }

                throw;
            }
        }
        finally
        {
            TryDelete(tmp);
            // The converted copy was flushed before it was renamed in, so its pages are clean and can go.
            if (swapped)
            {
                LeaveCold();
            }
        }

        var topFolder = file.RelativePath.Split('/', '\\')[0];
        kavitaScans.QueueScan(Path.Combine(row.Root, topFolder), file.SeriesId);
        logger.LogInformation("Converted the pages of {Path}: {Before} to {After} bytes, {Split} pages split",
            file.RelativePath, result.SourceBytes, result.ResultBytes, result.Split?.Pieces.Count ?? 0);
        return new FileConversion(FileConversionStatus.Converted, result.SavedBytes, result.Outcome);
    }

    private Task<string> NewTrashPathAsync(string root, ChapterFile file, string path, CancellationToken ct)
    {
        UpgradeTrash.EnsureFolder(root, file.SeriesId);
        return UpgradeTrash.NewRelativePathAsync(db, root, file.SeriesId,
            $"{TrashPrefix}{file.Id.ToString(CultureInfo.InvariantCulture)}", Path.GetFileName(path), ct);
    }

    private enum SwapResult
    {
        Swapped,
        LeftAsItWas,

        /// <summary>As <see cref="LeftAsItWas"/>, because someone opened the file while its trash copy was made.</summary>
        BeingRead,

        /// <summary>The failed rename changed the library file and the original could not be put back; it stays in the trash.</summary>
        OriginalInTrash,

        /// <summary>As <see cref="OriginalInTrash"/>, but the trash copy is gone too.</summary>
        OriginalGone
    }

    /// <summary>
    /// How many times encoding one file may be cut off by the process ending before the file is skipped.
    /// A page past what the host has memory for can get the process killed mid-encode, and the pass
    /// resumes at startup on the same file; one interruption may be a restart or power cut, two in a row
    /// on the same file are taken as the file being what kills it.
    /// </summary>
    internal const int MaxInterruptedEncodes = 2;

    /// <summary>
    /// Records <paramref name="file"/> in <see cref="SettingKeys.PageConversionEncoding"/> as
    /// <c>&lt;fileId&gt;:&lt;attempts&gt;</c> before its pages are encoded, or returns false when the
    /// marker shows its encode was cut off <see cref="MaxInterruptedEncodes"/> times already.
    /// </summary>
    private async Task<bool> StartEncodingAsync(ChapterFile file, CancellationToken ct)
    {
        var attempts = 0;
        if (await appSettings.GetAsync(SettingKeys.PageConversionEncoding, ct) is { } marker &&
            marker.Split(':') is [var id, var count] &&
            id == file.Id.ToString(CultureInfo.InvariantCulture) &&
            int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var earlier))
        {
            attempts = earlier;
        }

        if (attempts >= MaxInterruptedEncodes)
        {
            logger.LogWarning("Skipped converting {Path}: the process ended while encoding it {Attempts} times",
                file.RelativePath, attempts);
            await appSettings.SetAsync(SettingKeys.PageConversionEncoding, null, ct);
            return false;
        }

        await appSettings.SetAsync(SettingKeys.PageConversionEncoding,
            string.Create(CultureInfo.InvariantCulture, $"{file.Id}:{attempts + 1}"), ct);
        return true;
    }

    /// <summary>Clears the marker whatever the encode's outcome: only the process ending leaves it set.</summary>
    private async Task EndEncodingAsync()
    {
        try
        {
            await appSettings.SetAsync(SettingKeys.PageConversionEncoding, null, CancellationToken.None);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or DbUpdateException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not clear the page conversion encode marker");
        }
    }

    private void RaiseInterrupted(ChapterFile file) =>
        inbox.Raise(InboxEventType.UpgradeRestoreFailed, new InboxMessage(
            Key: "inbox.conversion.interrupted",
            Params: InboxMessage.Args(new { file = file.RelativePath }),
            Level: NotificationLevel.Warning,
            SeriesId: file.SeriesId,
            Url: $"/series/{file.SeriesId}"), InboxAudience.Admins);

    private void RaiseRestoreFailed(ChapterFile file, int? chapterId, string trashRelative, bool inTrash) =>
        inbox.Raise(InboxEventType.UpgradeRestoreFailed, new InboxMessage(
            Key: inTrash ? "inbox.conversion.restoreFailed" : "inbox.conversion.restoreFailedGone",
            Params: inTrash
                ? InboxMessage.Args(new { file = file.RelativePath, trashPath = trashRelative })
                : InboxMessage.Args(new { file = file.RelativePath }),
            Level: NotificationLevel.Error,
            SeriesId: file.SeriesId,
            ChapterId: chapterId,
            Url: $"/series/{file.SeriesId}"), InboxAudience.Admins);

    /// <summary>
    /// Puts the original into the trash and the converted copy at its path: a hardlink (or, where the
    /// probe found none that hold up, a copy) into the trash first, then a rename over the original, so the
    /// library path holds a whole archive at every step. Moving the original out instead would leave
    /// the path empty whenever moving a file back in failed too. A library file the failed rename changed
    /// is put back from the trash, and when that fails too the trash copy stays.
    /// </summary>
    private SwapResult Swap(string root, string trashRelative, string path, string converted, bool hardlinks,
        (long Length, DateTime Written) original)
    {
        var trash = LibraryPaths.Resolve(root, trashRelative)!;
        if (UpgradeTrash.StampOf(converted) is not { } stamp)
        {
            logger.LogWarning("Could not replace {Path}: its converted copy {Converted} is gone", path, converted);
            return SwapResult.LeftAsItWas;
        }

        try
        {
            if (!hardlinks || !Hardlink(path, trash))
            {
                File.Copy(path, trash);
                FileModes.TryCarry(path, trash);
                // A copy is its own file, so it takes its trash time now; a hardlink waits for the rename.
                StampTrash(trash);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(trash);
            logger.LogWarning(ex, "Could not keep {Path} in the trash; left as it was", path);
            return SwapResult.LeftAsItWas;
        }

        // Without hardlinks the copy above can take seconds on a NAS.
        if (archives.ReadWithin(path, ReadingQuiet))
        {
            TryDelete(trash);
            return SwapResult.BeingRead;
        }

        try
        {
            FileModes.TryCarry(path, converted);
            MoveOver(converted, path);
        }
        // A share can report a failure for a rename that happened (an NFS retransmit).
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && UpgradeTrash.LandedAs(converted, path, stamp))
        {
            logger.LogDebug(ex, "Replacing {Path} reported a failure but the converted copy is in place", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (UpgradeTrash.StampOf(path) == original)
            {
                TryDelete(trash);
                logger.LogWarning(ex, "Could not replace {Path} with its converted copy; left as it was", path);
                return SwapResult.LeftAsItWas;
            }

            logger.LogError(ex, "Replacing {Path} failed and left it changed; putting the original back from {Trash}", path, trash);
            if (UpgradeTrash.StampOf(trash) is not { } kept)
            {
                logger.LogError("Could not put the original back at {Path}: its trash copy {Trash} is gone", path, trash);
                return SwapResult.OriginalGone;
            }

            try
            {
                MoveOver(trash, path);
                return SwapResult.LeftAsItWas;
            }
            catch (Exception back) when ((back is IOException or UnauthorizedAccessException) && UpgradeTrash.LandedAs(trash, path, kept))
            {
                return SwapResult.LeftAsItWas;
            }
            catch (Exception back) when (back is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(back, "Putting {Trash} back failed", trash);
            }

            StampTrash(trash, LogLevel.Warning);
            logger.LogError("Could not put {Trash} back at {Path}; the original is kept in the trash", trash, path);
            return SwapResult.OriginalInTrash;
        }

        // Stamped only now: before the rename a hardlinked copy carried the library file's write time too.
        StampTrash(trash);

        // The original, the same inode when hardlinked, is only read again by an undo.
        DropCache(trash);
        return SwapResult.Swapped;
    }

    private void StampTrash(string trash, LogLevel failure = LogLevel.Debug)
    {
        try
        {
            if (SameVolumeMove.Occupied(trash))
            {
                File.SetLastWriteTimeUtc(trash, DateTime.UtcNow);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Log(failure, ex, "Could not stamp {Path} with its trash time", trash);
        }
    }

    /// <summary>
    /// The rows could not be saved after the swap: the trash copy goes back over the converted one, so
    /// the file matches the progress, notes and history the rollback kept. Otherwise as a failed rename in
    /// <see cref="Swap"/>: the trash copy stays, stamped, and the result says whether it is there.
    /// </summary>
    private SwapResult PutOriginalBack(string root, string trashRelative, string path)
    {
        var trash = LibraryPaths.Resolve(root, trashRelative)!;
        if (UpgradeTrash.StampOf(trash) is not { } kept)
        {
            logger.LogError("Could not save the conversion of {Path} or put the original back: its trash copy {Trash} is gone",
                path, trash);
            return SwapResult.OriginalGone;
        }

        try
        {
            MoveOver(trash, path);
            logger.LogWarning("Could not save the conversion of {Path}; put the original back", path);
            return SwapResult.LeftAsItWas;
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && UpgradeTrash.LandedAs(trash, path, kept))
        {
            logger.LogWarning(ex, "Could not save the conversion of {Path}; put the original back", path);
            return SwapResult.LeftAsItWas;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not save the conversion of {Path} or put the original back from {Trash}", path, trash);
        }

        StampTrash(trash, LogLevel.Warning);
        return SwapResult.OriginalInTrash;
    }

    /// <summary>Renames the converted copy over the original, which is not kept. False when the file was left as it was.</summary>
    private bool Replace(string path, string converted)
    {
        if (UpgradeTrash.StampOf(converted) is not { } stamp)
        {
            logger.LogWarning("Could not replace {Path}: its converted copy {Converted} is gone", path, converted);
            return false;
        }

        try
        {
            FileModes.TryCarry(path, converted);
            MoveOver(converted, path);
            return true;
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && UpgradeTrash.LandedAs(converted, path, stamp))
        {
            logger.LogDebug(ex, "Replacing {Path} reported a failure but the converted copy is in place", path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not replace {Path} with its converted copy; left as it was", path);
            return false;
        }
    }

    /// <summary>
    /// Without hardlinks the swap copies the original into the trash after the encode, and where the
    /// converter reads a copy of the source that copy sits beside the converted one during the encode.
    /// Either way the volume needs room for a second whole copy next to the converted one. Checked
    /// before anything is copied or encoded, so a full volume skips the file instead of filling up and
    /// failing on every pass.
    /// </summary>
    private bool HasRoomToSwap(string root, string relativePath, long length, bool hardlinks)
    {
        if (!hardlinks)
        {
            return HasRoomFor(root, relativePath, length,
                "this volume has no working hardlinks, so the original is copied into the trash");
        }

        return !CopiesSource || HasRoomFor(root, relativePath, length,
            "the source is copied into .maki/tmp to be read");
    }

    internal bool HardlinksHoldUp(string root) => UpgradeTrash.HardlinksHoldUpCached(root, Hardlink, logger);

    private bool HasRoomFor(string root, string relativePath, long length, string why)
    {
        var needed = 2 * length + PageConversionWorker.DiskReserveBytes;
        if (FreeSpace(root) is not { } free || free >= needed)
        {
            return true;
        }

        logger.LogWarning("Skipped converting {Path}: {Why}, which needs {Needed} bytes free and {Free} are",
            relativePath, why, needed, free);
        return false;
    }

    /// <summary>
    /// A download in flight for the series, or with <paramref name="queued"/> only one that can touch this
    /// file: a chapter on it, or a row with no chapter (a torrent), which may place anything in the series.
    /// </summary>
    private Task<bool> BusyAsync(ChapterFile file, bool queued, CancellationToken ct)
    {
        var inFlight = SeriesLocks.InFlight(db.DownloadQueue.IgnoreQueryFilters()).Where(q => q.SeriesId == file.SeriesId);
        return queued
            ? inFlight.AnyAsync(q => q.ChapterId == null ||
                                     db.Chapters.IgnoreQueryFilters().Any(c => c.Id == q.ChapterId && c.ChapterFileId == file.Id), ct)
            : inFlight.AnyAsync(ct);
    }

    /// <summary>
    /// Whether read-file cleanup will delete the file within <see cref="CleanupHorizonDays"/>, by its own
    /// schedule, worked out once per series per pass.
    /// </summary>
    private async Task<bool> CleanupDueAsync(ChapterFile file, PageConversionPassCache cache, CancellationToken ct)
    {
        if (!cache.CleanupDue.TryGetValue(file.SeriesId, out var due))
        {
            due = await CleanupDueFilesAsync(db, appSettings, file.SeriesId, ct);
            cache.CleanupDue[file.SeriesId] = due;
        }

        return due.Contains(file.Id);
    }

    /// <summary>The files of a series read-file cleanup deletes within <see cref="CleanupHorizonDays"/>.</summary>
    public static async Task<HashSet<int>> CleanupDueFilesAsync(MakiDbContext db, IAppSettings appSettings, int seriesId,
        CancellationToken ct)
    {
        var horizon = DateTime.UtcNow.AddDays(CleanupHorizonDays);
        var chapters = (await ReadFileCleanupService.PendingAsync(db, appSettings, seriesId, ct))
            .Where(c => c.Value <= horizon)
            .Select(c => c.Key)
            .ToList();
        return chapters.Count == 0
            ? []
            : (await db.Chapters.IgnoreQueryFilters()
                .Where(c => chapters.Contains(c.Id) && c.ChapterFileId != null)
                .Select(c => c.ChapterFileId!.Value)
                .ToListAsync(ct)).ToHashSet();
    }

    /// <summary>Matches nothing when a download or relink changed the row since it was read.</summary>
    private Task MarkCheckedAsync(ChapterFile file, string checkedWith, CancellationToken ct) =>
        db.ChapterFiles.IgnoreQueryFilters()
            .Where(f => f.Id == file.Id && f.RelativePath == file.RelativePath && f.Size == file.Size &&
                        f.ConversionCheckedAtUtc == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(f => f.ConversionCheckedAtUtc, DateTime.UtcNow)
                .SetProperty(f => f.CheckedWith, checkedWith), ct);

    /// <summary>
    /// <see cref="MarkCheckedAsync"/> with <see cref="PlanAction.HardSkipName"/> after a commit that failed, matched on
    /// the row as the rollback left it, since the tracked one already holds the converted values. Best effort: the
    /// database may be what failed.
    /// </summary>
    private async Task HardSkipAfterFailedCommitAsync(int fileId, string relativePath, long size, string path)
    {
        try
        {
            await db.ChapterFiles.IgnoreQueryFilters()
                .Where(f => f.Id == fileId && f.RelativePath == relativePath && f.Size == size &&
                            f.ConversionCheckedAtUtc == null)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(f => f.ConversionCheckedAtUtc, DateTime.UtcNow)
                    .SetProperty(f => f.CheckedWith, PlanAction.HardSkipName), CancellationToken.None);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or DbUpdateException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not mark {Path} so no pass converts it again", path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
