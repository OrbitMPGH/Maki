using System.Globalization;
using Maki.Core.Configuration;
using Maki.Core.Paths;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class UpgradeTrash
{
    public const string FolderName = ".maki-trash";

    internal static TimeSpan[] MoveBackoff { get; set; } =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];

    public static string SeriesFolder(string rootPath, int seriesId) =>
        Path.Combine(rootPath, FolderName, seriesId.ToString(CultureInfo.InvariantCulture));

    public static void EnsureFolder(string rootPath, int seriesId) => EnsureDirectory(rootPath, SeriesFolder(rootPath, seriesId));

    public static void EnsureDirectory(string rootPath, string directory)
    {
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows())
        {
            var root = new DirectoryInfo(Path.Combine(rootPath, FolderName));
            if (!root.Attributes.HasFlag(FileAttributes.Hidden)) root.Attributes |= FileAttributes.Hidden;
        }
    }

    public static async Task<string> NewRelativePathAsync(MakiDbContext db, string rootPath, int seriesId, string prefix,
        string name, CancellationToken ct)
    {
        var folder = $"{FolderName}/{seriesId.ToString(CultureInfo.InvariantCulture)}";
        var under = folder + "/";
        var named = (await db.UpgradeHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null && h.TrashPath.StartsWith(under)).Select(h => h.TrashPath!)
                .ToListAsync(ct))
            .Concat(await db.PageConversionHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null && h.TrashPath.StartsWith(under)).Select(h => h.TrashPath!)
                .ToListAsync(ct))
            .Select(p => p.Normalize(System.Text.NormalizationForm.FormC))
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var candidate = $"{folder}/{prefix}-{name}";
        for (var n = 2; Taken(candidate); n++)
        {
            candidate = $"{folder}/{prefix}-{n.ToString(CultureInfo.InvariantCulture)}-{name}";
        }

        return candidate;

        bool Taken(string relative) =>
            named.Contains(relative.Normalize(System.Text.NormalizationForm.FormC)) ||
            (LibraryPaths.Resolve(rootPath, relative) is { } path && (SameVolumeMove.Occupied(path) || IsSwapping(path)));
    }

    public static bool HardlinksHoldUp(string rootPath, Func<string, string, bool> hardlink, ILogger logger)
    {
        var tmp = Path.Combine(rootPath, ".maki", "tmp");
        var scratch = Path.Combine(tmp, "conv-hardlink.probe");
        var link = scratch + ".link";
        var bytes = "maki hardlink probe"u8.ToArray();
        try
        {
            Directory.CreateDirectory(tmp);
            // A link left by a probe that never finished would make this one fail as if links did not work.
            TryDelete(link);
            File.WriteAllBytes(scratch, bytes);
            if (!hardlink(scratch, link)) return false;

            File.Delete(link);
            return File.ReadAllBytes(scratch).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "The hardlink probe in {Folder} failed, so hardlinks are not relied on there", tmp);
            return false;
        }
        finally
        {
            TryDelete(link);
            TryDelete(scratch);
        }

        static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static readonly TimeSpan HardlinkVerdictLifetime = TimeSpan.FromMinutes(10);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ulong? Device, bool HoldUp, long At)> HardlinkVerdicts =
        new(StringComparer.Ordinal);

    // The probe's scratch name is fixed per root, so two probes of one root at once would delete each other's
    // file. One gate per root, so a share that hangs holds up only its own root.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lock> ProbeGates = new(StringComparer.Ordinal);

    public static bool HardlinksHoldUpCached(string rootPath, ILogger logger) =>
        HardlinksHoldUpCached(rootPath, FileLinker.TryHardlink, logger);

    public static bool HardlinksHoldUpCached(string rootPath, Func<string, string, bool> hardlink, ILogger logger) =>
        HardlinksHoldUpCached(rootPath, hardlink, logger, () => Environment.TickCount64, SameVolumeMove.DeviceOf);

    internal static bool HardlinksHoldUpCached(string rootPath, Func<string, string, bool> hardlink, ILogger logger,
        Func<long> clock, Func<string, ulong?>? deviceOf = null)
    {
        var root = Path.TrimEndingDirectorySeparator(rootPath);
        var device = deviceOf?.Invoke(rootPath);
        if (Fresh(root, device, clock(), out var known)) return known;

        lock (ProbeGates.GetOrAdd(root, _ => new Lock()))
        {
            var now = clock();
            if (Fresh(root, device, now, out known)) return known;

            var holdUp = HardlinksHoldUp(rootPath, hardlink, logger);
            HardlinkVerdicts[root] = (device, holdUp, now);
            return holdUp;
        }

        static bool Fresh(string root, ulong? device, long now, out bool holdUp)
        {
            holdUp = false;
            if (HardlinkVerdicts.TryGetValue(root, out var verdict) && verdict.Device == device &&
                now - verdict.At < (long)HardlinkVerdictLifetime.TotalMilliseconds)
            {
                holdUp = verdict.HoldUp;
                return true;
            }

            return false;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Swapping =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static string SwapKey(string path) => Path.GetFullPath(path).Normalize(System.Text.NormalizationForm.FormC);

    public static IDisposable KeepWhileSwapping(string trashPath)
    {
        var key = SwapKey(trashPath);
        Swapping.TryAdd(key, 0);
        return new SwapHandle(key);
    }

    public static bool IsSwapping(string path) => !Swapping.IsEmpty && Swapping.ContainsKey(SwapKey(path));

    private sealed class SwapHandle(string key) : IDisposable
    {
        public void Dispose() => Swapping.TryRemove(key, out _);
    }

    public static void ReplaceFile(string from, string to) => ReplaceFile(from, to, SameVolumeMove.Replace);

    internal static void ReplaceFile(string from, string to, Func<string, string, MoveOutcome> replace)
    {
        var outcome = replace(from, to);
        if (outcome.Result == MoveResult.CrossVolume)
        {
            var staged = Path.Combine(Path.GetDirectoryName(to)!, "." + Path.GetFileName(to) + ".maki-replace");
            try
            {
                File.Copy(from, staged, overwrite: true);
                // As a rename would: the landed checks compare the file's write time with the source's.
                File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(from));
                outcome = replace(staged, to);
            }
            finally
            {
                if (outcome.Result != MoveResult.Moved)
                {
                    try { File.Delete(staged); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }

            if (outcome.Result == MoveResult.Moved)
            {
                try { File.Delete(from); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Done all the same; the tmp sweep takes what is left of the source.
                }

                return;
            }
        }

        if (outcome.Result != MoveResult.Moved)
        {
            throw outcome.Error as IOException ??
                  new IOException($"Could not replace {to} ({outcome.Result})", outcome.Error);
        }
    }

    public static (long Length, DateTime Written)? StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool LandedAs(string from, string to, (long Length, DateTime Written) stamp) =>
        !SameVolumeMove.Occupied(from) && StampOf(to) == stamp;

    public static bool IsReplaceable(string relativePath) =>
        Path.GetExtension(relativePath).ToLowerInvariant() is ".cbz" or ".zip";

    public static async Task<bool> MoveIntoTrashAsync(string from, string to, ILogger logger, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(from, to);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A share can report a failure for a rename that happened (an NFS retransmit). The
                // file is then in the trash, and saying otherwise would leave it there with no row.
                if (SameVolumeMove.Landed(from, to)) break;

                if (attempt >= MoveBackoff.Length)
                {
                    logger.LogWarning(ex, "Could not move {From} to {To}", from, to);
                    return false;
                }

                await Task.Delay(MoveBackoff[attempt], ct);
            }
        }

        try { File.SetLastWriteTimeUtc(to, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not stamp {Path} with its trash time", to);
        }

        return true;
    }
}

public static class UpgradeHistoryStates
{
    public static async Task<Dictionary<int, Maki.Api.Dtos.UpgradeHistoryState>> LoadAsync(
        MakiDbContext db, IReadOnlyCollection<int> historyIds, CancellationToken ct)
    {
        if (historyIds.Count == 0) return [];

        var rows = await db.UpgradeHistory.AsNoTracking()
            .Where(h => historyIds.Contains(h.Id))
            .Select(h => new
            {
                h.Id,
                h.RevertedAtUtc,
                h.TrashPath,
                RootPath = db.Series.Where(s => s.Id == h.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault()
            })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => new Maki.Api.Dtos.UpgradeHistoryState(
            r.RevertedAtUtc is not null,
            r.RevertedAtUtc is null && r.TrashPath is { } trash && r.RootPath is { } root &&
            LibraryPaths.Resolve(root, trash) is { } path && File.Exists(path)));
    }

    public static async Task<Dictionary<Guid, Maki.Api.Dtos.UpgradeHistoryState>> LoadGroupsAsync(
        MakiDbContext db, IReadOnlyCollection<Guid> groupIds, CancellationToken ct)
    {
        if (groupIds.Count == 0) return [];

        var rows = await db.UpgradeHistory.AsNoTracking()
            .Where(h => h.GroupId != null && groupIds.Contains(h.GroupId.Value))
            .Select(h => new
            {
                GroupId = h.GroupId!.Value,
                h.RevertedAtUtc,
                h.TrashPath,
                RootPath = db.Series.Where(s => s.Id == h.SeriesId).Select(s => s.RootFolder!.Path).FirstOrDefault()
            })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.GroupId).ToDictionary(g => g.Key, g => new Maki.Api.Dtos.UpgradeHistoryState(
            g.All(r => r.RevertedAtUtc is not null),
            g.All(r => r.RevertedAtUtc is null && r.TrashPath is { } trash && r.RootPath is { } root &&
                       LibraryPaths.Resolve(root, trash) is { } path && File.Exists(path))));
    }
}

public class UpgradeTrashService(MakiDbContext db, IAppSettings settings, ILogger<UpgradeTrashService> logger)
{
    public Task<(long Bytes, int Files)> SizeAsync(CancellationToken ct) => SizeAsync(db, ct);

    public static async Task<(long Bytes, int Files)> SizeAsync(MakiDbContext db, CancellationToken ct)
    {
        // A reverted group points every row at the one volume copy it put aside, so count paths, not rows.
        var rows = await db.UpgradeHistory.AsNoTracking()
            .Where(h => h.TrashPath != null)
            .Select(h => new { h.SeriesId, h.TrashPath, h.TrashBytes })
            .ToListAsync(ct);
        var files = rows.GroupBy(r => (r.SeriesId, r.TrashPath)).Select(g => g.Max(r => r.TrashBytes)).ToList();
        var originals = db.PageConversionHistory.Where(h => h.TrashPath != null);
        return (files.Sum() + await originals.SumAsync(h => h.TrashBytes ?? 0, ct),
            files.Count + await originals.CountAsync(ct));
    }

    public static async Task<Dictionary<int, long>> BytesBySeriesAsync(MakiDbContext db, CancellationToken ct)
    {
        var rows = await db.UpgradeHistory.AsNoTracking()
            .Where(h => h.TrashPath != null)
            .Select(h => new { h.SeriesId, h.TrashPath, h.TrashBytes })
            .ToListAsync(ct);
        var originals = await db.PageConversionHistory.AsNoTracking()
            .Where(h => h.TrashPath != null).GroupBy(h => h.SeriesId)
            .Select(g => new { SeriesId = g.Key, Bytes = g.Sum(h => h.TrashBytes ?? 0) })
            .ToListAsync(ct);
        return rows.GroupBy(r => (r.SeriesId, r.TrashPath)).Select(g => (g.Key.SeriesId, Bytes: g.Max(r => r.TrashBytes)))
            .Concat(originals.Select(o => (o.SeriesId, o.Bytes))).GroupBy(x => x.SeriesId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Bytes));
    }

    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var options = await UpgradeOptions.LoadAsync(settings, ct);
        var cutoff = DateTime.UtcNow.AddDays(-options.TrashRetentionDays);
        var binCutoff = DateTime.UtcNow.AddDays(-await RecycleBin.RetentionDaysAsync(settings, ct));
        var purged = await PurgeBinAsync(binCutoff, ct);

        var roots = await db.Series.IgnoreQueryFilters()
            .Select(s => new { s.Id, s.RootFolder!.Path })
            .ToDictionaryAsync(s => s.Id, s => s.Path, ct);
        // A path an expired row names may since have been given to a newer copy (its file was removed by hand), so
        // what a live row names or a swap holds stays, and only the expired row lets go of it.
        var live = (await db.UpgradeHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null && (h.RevertedAtUtc ?? h.CreatedAtUtc) >= cutoff)
                .Select(h => new { h.SeriesId, h.TrashPath })
                .ToListAsync(ct))
            .Concat(await db.PageConversionHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null && h.CreatedAtUtc >= cutoff)
                .Select(h => new { h.SeriesId, h.TrashPath })
                .ToListAsync(ct))
            .Where(r => roots.ContainsKey(r.SeriesId))
            .Select(r => LibraryPaths.Resolve(roots[r.SeriesId], r.TrashPath!)).OfType<string>()
            .Select(Path.GetFullPath)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        bool Held(string path) => live.Contains(Path.GetFullPath(path)) || UpgradeTrash.IsSwapping(path);

        var expired = await db.UpgradeHistory.IgnoreQueryFilters()
            .Where(h => h.TrashPath != null && (h.RevertedAtUtc ?? h.CreatedAtUtc) < cutoff).ToListAsync(ct);
        foreach (var row in expired)
        {
            if (roots.TryGetValue(row.SeriesId, out var rootPath) &&
                LibraryPaths.Resolve(rootPath, row.TrashPath!) is { } path)
            {
                try
                {
                    if (File.Exists(path) && !Held(path))
                    {
                        File.Delete(path);
                        purged++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not purge upgrade trash {Path}", path);
                    continue;
                }
            }

            row.TrashPath = null;
            row.TrashBytes = 0;
        }

        var converted = await db.PageConversionHistory.IgnoreQueryFilters()
            .Where(h => h.TrashPath != null && h.CreatedAtUtc < cutoff).ToListAsync(ct);
        foreach (var row in converted)
        {
            if (roots.TryGetValue(row.SeriesId, out var rootPath) &&
                LibraryPaths.Resolve(rootPath, row.TrashPath!) is { } path)
            {
                try
                {
                    if (File.Exists(path) && !Held(path))
                    {
                        File.Delete(path);
                        purged++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not purge converted original {Path}", path);
                    continue;
                }
            }

            row.TrashPath = null;
            row.TrashBytes = null;
        }

        await db.SaveChangesAsync(ct);

        var referenced = (await db.UpgradeHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null)
                .Select(h => new { h.SeriesId, h.TrashPath })
                .ToListAsync(ct))
            .Concat(await db.PageConversionHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null)
                .Select(h => new { h.SeriesId, h.TrashPath })
                .ToListAsync(ct));
        var binned = await db.RecycleBin.IgnoreQueryFilters().AsNoTracking()
            .Select(e => new { e.RootPath, e.BinPath })
            .ToListAsync(ct);
        var keep = referenced
            .Where(r => roots.ContainsKey(r.SeriesId))
            .Select(r => LibraryPaths.Resolve(roots[r.SeriesId], r.TrashPath!))
            .Concat(binned.Select(e => LibraryPaths.Resolve(e.RootPath, e.BinPath))).OfType<string>()
            .Select(Path.GetFullPath)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var rootPath in await db.RootFolders.Select(r => r.Path).ToListAsync(ct))
        {
            var trash = Path.Combine(rootPath, UpgradeTrash.FolderName);
            if (!Directory.Exists(trash)) continue;

            var bin = Path.GetFullPath(RecycleBin.Folder(rootPath)) + Path.DirectorySeparatorChar;
            foreach (var file in Directory.EnumerateFiles(trash, "*", SearchOption.AllDirectories).ToList())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var full = Path.GetFullPath(file);
                    var inBin = full.StartsWith(bin, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal);
                    // A swap registers its path before the file exists and stamps it before letting go, so
                    // asking first leaves no moment where an unstamped trash copy reads as old.
                    if (keep.Contains(full) || UpgradeTrash.IsSwapping(full) ||
                        File.GetLastWriteTimeUtc(file) >= (inBin ? binCutoff : cutoff))
                        continue;

                    // A binned file keeps its own old write time, and a delete may have recorded and
                    // moved it after the keep set was read. Its entry is saved before the move, so
                    // asking again now cannot miss it. Asked by the name's random tag rather than
                    // the whole path, which a filesystem may hand back in another Unicode form.
                    var named = inBin
                        ? await RecycleBin.TaggedAsync(db, Path.GetFileName(full), ct)
                        : await NamedByHistoryAsync(Path.GetFileName(full), ct) || UpgradeTrash.IsSwapping(full);
                    if (!named)
                    {
                        File.Delete(file);
                        purged++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not purge upgrade trash {Path}", file);
                }
            }

            var binFolders = Directory.Exists(RecycleBin.Folder(rootPath))
                ? Directory.EnumerateDirectories(RecycleBin.Folder(rootPath)).ToList()
                : [];
            foreach (var dir in binFolders.Concat(Directory.EnumerateDirectories(trash)))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not remove empty trash folder {Dir}", dir);
                }
            }
        }

        return purged;
    }

    private async Task<bool> NamedByHistoryAsync(string name, CancellationToken ct)
    {
        var composed = "/" + name.Normalize(System.Text.NormalizationForm.FormC);
        var decomposed = "/" + name.Normalize(System.Text.NormalizationForm.FormD);
        return await db.UpgradeHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath != null &&
                   (h.TrashPath.EndsWith(composed) || h.TrashPath.EndsWith(decomposed)), ct) ||
               await db.PageConversionHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath != null &&
                   (h.TrashPath.EndsWith(composed) || h.TrashPath.EndsWith(decomposed)), ct);
    }

    private async Task<int> PurgeBinAsync(DateTime cutoff, CancellationToken ct)
    {
        // An entry this fresh may belong to a delete still moving its file (retention 0 makes every
        // entry due at once): leave it for the next run rather than pull the row out from under it.
        var settled = DateTime.UtcNow - RecycleBin.SettleTime;
        if (cutoff > settled) cutoff = settled;

        var purged = 0;
        foreach (var entry in await db.RecycleBin.IgnoreQueryFilters().AsNoTracking()
                     .Where(e => e.DeletedAtUtc < cutoff).ToListAsync(ct))
        {
            if (RecycleBinService.BinFile(entry) is { } path)
            {
                try
                {
                    if (SameVolumeMove.Occupied(path))
                    {
                        File.Delete(path);
                        purged++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not purge {Path} from the recycle bin", path);
                    continue;
                }
            }

            // Its own statement: a restore may have taken the entry meanwhile, which is no error.
            await db.RecycleBin.IgnoreQueryFilters().Where(e => e.Id == entry.Id).ExecuteDeleteAsync(CancellationToken.None);
        }

        return purged;
    }
}
