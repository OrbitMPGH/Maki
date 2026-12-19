using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Core.Security;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class RecycleBin
{
    public const string FolderName = "bin";
    public const int DefaultRetentionDays = 14;

    public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(5);

    public static string Folder(string rootPath) => Path.Combine(rootPath, UpgradeTrash.FolderName, FolderName);

    private const int MaxNameBytes = 255;

    public static string NewRelativePath(int seriesId, string name)
    {
        var tag = Guid.NewGuid().ToString("N")[..12];
        return $"{UpgradeTrash.FolderName}/{FolderName}/{seriesId.ToString(CultureInfo.InvariantCulture)}/{tag}-{Fit(name, MaxNameBytes - tag.Length - 1)}";
    }

    public static string Fit(string name, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(name) <= maxBytes) return name;

        var extension = Path.GetExtension(name);
        if (Encoding.UTF8.GetByteCount(extension) > maxBytes / 2) extension = string.Empty;

        var budget = maxBytes - Encoding.UTF8.GetByteCount(extension);
        var stem = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(name[..^extension.Length]);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            budget -= Encoding.UTF8.GetByteCount(element);
            if (budget < 0) break;

            stem.Append(element);
        }

        return stem + extension;
    }

    private static readonly Regex Tag = new("^([0-9a-f]{12})-", RegexOptions.CultureInvariant);

    public static async Task<bool> TaggedAsync(MakiDbContext db, string fileName, CancellationToken ct)
    {
        if (Tag.Match(fileName) is not { Success: true } match) return false;

        var needle = $"/{match.Groups[1].Value}-";
        return await db.RecycleBin.IgnoreQueryFilters().AnyAsync(e => e.BinPath.Contains(needle), ct);
    }

    public static async Task<int> RetentionDaysAsync(IAppSettings settings, CancellationToken ct) =>
        int.TryParse(await settings.GetAsync(SettingKeys.RecycleBinRetentionDays, ct), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var days)
            ? Math.Clamp(days, 0, 365)
            : DefaultRetentionDays;
}

public class RecycleBinMover
{
    public virtual MoveOutcome Move(string source, string target, bool allowLinkFallback) =>
        SameVolumeMove.Move(source, target, allowLinkFallback);
}

public class RecycleBinService(MakiDbContext db, IAppSettings settings, ICurrentUser currentUser,
    RecycleBinMover mover, TimeProvider time, ILogger<RecycleBinService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record ChapterSnapshot(int Id, decimal? Number, int? Volume, string Language);

    public enum RestoreStatus
    {
        Linked,
        Unlinked,
        NotFound,
        FileMissing,
        TargetExists,
        TargetInvalid,
        CrossVolume,
        Failed
    }

    public sealed record RestoreResult(RestoreStatus Status, int ChaptersLinked = 0);

    public enum DeleteStatus { Deleted, StillMoving, Failed }

    public string? Refusal(string rootPath, IEnumerable<string> absolutePaths)
    {
        var bin = RecycleBin.Folder(rootPath);
        var paths = absolutePaths.ToList();
        if (paths.Count == 0) return null;

        try { UpgradeTrash.EnsureDirectory(rootPath, bin); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not create the recycle bin in {Root}", rootPath);
            return "error.recycleBin.unavailable";
        }

        foreach (var directory in paths.Select(Path.GetDirectoryName).OfType<string>()
                     .Distinct(LibraryPaths.FolderComparer))
        {
            var name = $".maki-bin-probe-{Guid.NewGuid():N}";
            var probe = Path.Combine(directory, name);
            var landed = Path.Combine(bin, name);
            try
            {
                if (!Directory.Exists(directory)) continue;

                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write)) { }

                if (mover.Move(probe, landed, LinkFallback(rootPath)).Result == MoveResult.CrossVolume)
                {
                    logger.LogWarning("{Directory} is on another volume than the recycle bin in {Root}", directory, rootPath);
                    return "error.recycleBin.crossVolume";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not probe {Directory} for the recycle bin", directory);
            }
            finally
            {
                TryDelete(probe);
                TryDelete(landed);
            }
        }

        return null;
    }

    public RecycleBinEntry Record(
        Series series, string rootPath, string relativePath, string absolutePath, ChapterFile? file,
        IEnumerable<Chapter> chapters, RecycleReason reason)
    {
        long size = file?.Size ?? 0;
        try { size = new FileInfo(absolutePath).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var entry = new RecycleBinEntry
        {
            RootFolderId = series.RootFolderId,
            RootPath = rootPath,
            RelativePath = relativePath,
            OriginalPath = absolutePath,
            BinPath = RecycleBin.NewRelativePath(series.Id, Path.GetFileName(absolutePath)),
            SeriesId = series.Id,
            SeriesTitle = series.Title,
            ChapterFileId = file?.Id,
            FileJson = file is null ? null : JsonSerializer.Serialize(file, Json),
            ChaptersJson = JsonSerializer.Serialize(
                chapters.Select(c => new ChapterSnapshot(c.Id, c.Number, c.Volume, c.Language)).ToList(), Json),
            Size = size,
            Reason = reason,
            DeletedAtUtc = time.GetUtcNow().UtcDateTime,
            DeletedByUserId = currentUser.UserId == 0 ? null : currentUser.UserId,
            DeletedByName = currentUser.UserId == 0 ? null : currentUser.UserName
        };
        db.RecycleBin.Add(entry);
        return entry;
    }

    public async Task<bool> MoveInAsync(RecycleBinEntry entry, CancellationToken ct)
    {
        if (LibraryPaths.Resolve(entry.RootPath, entry.BinPath) is not { } target) return false;

        try { UpgradeTrash.EnsureDirectory(entry.RootPath, Path.GetDirectoryName(target)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not create the recycle bin folder for {File}", entry.OriginalPath);
            return false;
        }

        // The housekeeping purge removes empty bin folders, and may take this one before the move.
        var outcome = await MoveAsync(entry.RootPath, entry.OriginalPath, target, ct,
            () => UpgradeTrash.EnsureDirectory(entry.RootPath, Path.GetDirectoryName(target)!));
        if (outcome.Result != MoveResult.Moved)
        {
            logger.LogWarning(outcome.Error, "Could not move {File} to the recycle bin ({Result})", entry.OriginalPath, outcome.Result);
        }

        return outcome.Result == MoveResult.Moved;
    }

    public async Task ForgetAsync(IReadOnlyCollection<RecycleBinEntry> entries)
    {
        if (entries.Count == 0) return;

        var ids = entries.Select(e => e.Id).ToList();
        foreach (var entry in entries)
        {
            db.Entry(entry).State = EntityState.Detached;
        }

        await db.RecycleBin.IgnoreQueryFilters().Where(e => ids.Contains(e.Id)).ExecuteDeleteAsync(CancellationToken.None);
    }

    private bool LinkFallback(string rootPath) => UpgradeTrash.HardlinksHoldUpCached(rootPath, logger);

    private async Task<MoveOutcome> MoveAsync(
        string rootPath, string from, string to, CancellationToken ct, Action? prepare = null)
    {
        var linkFallback = LinkFallback(rootPath);
        for (var attempt = 0; ; attempt++)
        {
            if (attempt > 0 && prepare is not null)
            {
                try { prepare(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not prepare the move of {From}", from);
                }
            }

            var outcome = mover.Move(from, to, linkFallback);
            if (outcome.Racy)
            {
                // Expected where the root's hardlinks do not hold up and the link fallback was turned down.
                logger.Log(linkFallback ? LogLevel.Warning : LogLevel.Debug,
                    "Moved {From} with a check then a rename: the filesystem has no no-replace rename, and no hard links that hold up", from);
            }

            // A share can report a failure for a rename that happened (an NFS retransmit).
            if (outcome.Result != MoveResult.Moved && SameVolumeMove.Done(outcome, from, to))
                return new MoveOutcome(MoveResult.Moved);

            // An indeterminate move left the target linked, so another try would only meet it as TargetExists.
            if (outcome.Result != MoveResult.Failed || outcome.Indeterminate || attempt >= UpgradeTrash.MoveBackoff.Length || !SameVolumeMove.Occupied(from))
                return outcome;

            await Task.Delay(UpgradeTrash.MoveBackoff[attempt], ct);
        }
    }

    public static List<ChapterSnapshot> Chapters(RecycleBinEntry entry) =>
        JsonSerializer.Deserialize<List<ChapterSnapshot>>(entry.ChaptersJson, Json) ?? [];

    public static string? BinFile(RecycleBinEntry entry) => LibraryPaths.Resolve(entry.RootPath, entry.BinPath);

    public async Task<RestoreResult> RestoreAsync(int id, CancellationToken ct)
    {
        var entry = await db.RecycleBin.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (entry is null) return new RestoreResult(RestoreStatus.NotFound);

        using var seriesLock = await SeriesLocks.SeriesAsync(entry.SeriesId, ct);
        if (!await db.RecycleBin.AnyAsync(e => e.Id == id, ct)) return new RestoreResult(RestoreStatus.NotFound);

        // Occupied rather than File.Exists: a binned symlink whose target is gone is still a file to put back.
        if (BinFile(entry) is not { } source || !SameVolumeMove.Occupied(source))
            return new RestoreResult(RestoreStatus.FileMissing);

        var candidates = (await RestorePathsAsync(entry, ct))
            .Select(p => (Relative: p, Absolute: LibraryPaths.ResolveNoLinks(entry.RootPath, p)))
            .Where(c => c.Absolute is not null).ToList();
        if (candidates.Count == 0) return new RestoreResult(RestoreStatus.TargetInvalid);

        if (candidates.FirstOrDefault(c => !SameVolumeMove.Occupied(c.Absolute!)) is not { Absolute: { } target } free)
            return new RestoreResult(RestoreStatus.TargetExists);

        var relativePath = free.Relative;

        try { Directory.CreateDirectory(Path.GetDirectoryName(target)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not recreate the folder for {File}", target);
            return new RestoreResult(RestoreStatus.Failed);
        }

        var outcome = await MoveAsync(entry.RootPath, source, target, ct);
        switch (outcome.Result)
        {
            case MoveResult.TargetExists:
                return new RestoreResult(RestoreStatus.TargetExists);
            case MoveResult.CrossVolume:
                return new RestoreResult(RestoreStatus.CrossVolume);
            case MoveResult.Failed:
                logger.LogWarning(outcome.Error, "Could not restore {File} from the recycle bin", target);
                return new RestoreResult(RestoreStatus.Failed);
        }

        // The file is back where it was. Whatever happens to the rows now, it is on disk, and at
        // worst Health reports it as an unlinked file. The entry goes in its own statement: a purge
        // or a bin delete may have taken it meanwhile, and that must not cost the relink.
        var linked = 0;
        var relinked = false;
        try
        {
            (relinked, linked) = await RelinkAsync(entry, relativePath, ct);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Restored {File} to disk but could not update its records", target);
            db.ChangeTracker.Clear();
            relinked = false;
        }

        try { await ForgetAsync([entry]); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Restored {File} to disk but could not remove its recycle bin entry", target);
        }

        await QueueHealthScanAsync(entry, relinked);
        return new RestoreResult(relinked ? RestoreStatus.Linked : RestoreStatus.Unlinked, linked);
    }

    private async Task<List<string>> RestorePathsAsync(RecycleBinEntry entry, CancellationToken ct)
    {
        if (LibraryPaths.TopFolder(entry.RelativePath) is not { } top) return [entry.RelativePath];

        var series = await db.Series.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == entry.SeriesId && s.RootFolderId == entry.RootFolderId, ct);
        if (series is null || (await SeriesFolders.ForAsync(db, series, ct)).Contains(top, LibraryPaths.FolderComparer))
            return [entry.RelativePath];

        var taken = (await db.Series.IgnoreQueryFilters()
                .Where(s => s.RootFolderId == entry.RootFolderId && s.Id != series.Id).Select(s => s.FolderName)
                .ToListAsync(ct))
            .Contains(top, LibraryPaths.FolderComparer);
        if (taken) return [Path.Combine(series.FolderName, entry.RelativePath[(top.Length + 1)..])];

        var gone = LibraryPaths.ResolveNoLinks(entry.RootPath, top) is not { } folder || !Directory.Exists(folder);
        return gone
            ? [Path.Combine(series.FolderName, entry.RelativePath[(top.Length + 1)..]), entry.RelativePath]
            : [entry.RelativePath];
    }

    private async Task<(bool Relinked, int Chapters)> RelinkAsync(
        RecycleBinEntry entry, string relativePath, CancellationToken ct)
    {
        var series = await db.Series.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == entry.SeriesId && s.RootFolderId == entry.RootFolderId, ct);
        if (series is null) return (false, 0);

        var key = LibraryPaths.ComparisonKey(relativePath);
        var rows = await db.ChapterFiles.IgnoreQueryFilters().Where(f => f.SeriesId == series.Id).ToListAsync(ct);
        // Binned but never settled (the save after the move failed): the row was never removed.
        if (rows.FirstOrDefault(f => f.Id == entry.ChapterFileId) is { } kept &&
            LibraryPaths.ComparisonKey(kept.RelativePath) == key)
            return (true, 0);

        if (entry.FileJson is null || JsonSerializer.Deserialize<ChapterFile>(entry.FileJson, Json) is not { } snapshot)
            return (false, 0);

        var chapterIds = Chapters(entry).Select(c => c.Id).ToList();
        var chapters = await db.Chapters.IgnoreQueryFilters()
            .Where(c => chapterIds.Contains(c.Id) && c.SeriesId == series.Id && c.ChapterFileId == null)
            .ToListAsync(ct);
        if (chapters.Count == 0) return (false, 0);

        var file = rows.FirstOrDefault(f => LibraryPaths.ComparisonKey(f.RelativePath) == key);
        if (file is null)
        {
            file = snapshot;
            file.Id = 0;
            file.SeriesId = series.Id;
            file.RelativePath = relativePath;
            db.ChapterFiles.Add(file);
        }

        // Linking clears FileRemovedAt (MakiDbContext.StampFileAndCompletion).
        foreach (var chapter in chapters)
            chapter.ChapterFile = file;

        return (true, chapters.Count);
    }

    private async Task QueueHealthScanAsync(RecycleBinEntry entry, bool relinked)
    {
        try
        {
            if (!await db.RootFolders.AnyAsync(r => r.Id == entry.RootFolderId)) return;

            int? seriesId = relinked ? entry.SeriesId : null;
            if (await db.HealthScans.AnyAsync(s => s.Status == "pending" && s.RootFolderId == entry.RootFolderId &&
                                                   s.SeriesId == seriesId && s.FileIdsJson == "[]"))
                return;

            db.HealthScans.Add(new HealthScan { RootFolderId = entry.RootFolderId, SeriesId = seriesId });
            await db.SaveChangesAsync();
            HealthWorker.Wake();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Could not queue a health scan after restoring {File}", entry.OriginalPath);
        }
    }

    private bool StillMoving(RecycleBinEntry entry)
    {
        if (entry.DeletedAtUtc <= time.GetUtcNow().UtcDateTime - RecycleBin.SettleTime || BinFile(entry) is not { } path
            || SameVolumeMove.Occupied(path))
            return false;

        logger.LogInformation("Left {File} in the recycle bin: its delete is still moving it there", entry.OriginalPath);
        return true;
    }

    public async Task<DeleteStatus> DeleteAsync(RecycleBinEntry entry, CancellationToken ct)
    {
        if (StillMoving(entry)) return DeleteStatus.StillMoving;

        if (!DeleteFile(entry)) return DeleteStatus.Failed;

        await ForgetAsync([entry]);
        return DeleteStatus.Deleted;
    }

    public async Task<(int Deleted, int Failed)> EmptyAsync(CancellationToken ct)
    {
        var deleted = 0;
        var failed = 0;
        foreach (var entry in await db.RecycleBin.AsNoTracking().ToListAsync(ct))
        {
            if (!StillMoving(entry) && DeleteFile(entry))
            {
                await ForgetAsync([entry]);
                deleted++;
            }
            else failed++;
        }

        return (deleted, failed);
    }

    internal bool DeleteFile(RecycleBinEntry entry)
    {
        if (BinFile(entry) is not { } path) return true;

        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {File} from the recycle bin", path);
            return false;
        }
    }

    public static async Task<(long Bytes, int Files)> SizeAsync(MakiDbContext db, CancellationToken ct)
    {
        var sizes = await db.RecycleBin.IgnoreQueryFilters().AsNoTracking().Select(e => e.Size).ToListAsync(ct);
        return (sizes.Sum(), sizes.Count);
    }

    public Task<int> RetentionDaysAsync(CancellationToken ct) => RecycleBin.RetentionDaysAsync(settings, ct);

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not remove probe {Path}", path);
        }
    }
}
