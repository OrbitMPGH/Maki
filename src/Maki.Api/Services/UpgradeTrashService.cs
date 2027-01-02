using System.Globalization;
using System.Text.Json;
using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Io;
using Maki.Core.Naming;
using Maki.Core.Paths;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Where replaced files wait before they are purged: <c>&lt;root&gt;/.maki-trash/&lt;SeriesId&gt;/</c>,
/// on the same volume as the library so putting a file aside is a rename, never a copy.
/// </summary>
public static class UpgradeTrash
{
    public const string FolderName = ".maki-trash";

    internal static TimeSpan[] MoveBackoff { get; set; } =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];

    public static string SeriesFolder(string rootPath, int seriesId) =>
        Path.Combine(rootPath, FolderName, seriesId.ToString(CultureInfo.InvariantCulture));

    /// <summary>Creates the series' trash folder, and hides the trash root on Windows.</summary>
    public static void EnsureFolder(string rootPath, int seriesId) => EnsureDirectory(rootPath, SeriesFolder(rootPath, seriesId));

    /// <summary>Creates <paramref name="directory"/>, somewhere under the trash root, and hides the trash root on Windows.</summary>
    public static void EnsureDirectory(string rootPath, string directory)
    {
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows())
        {
            var root = new DirectoryInfo(Path.Combine(rootPath, FolderName));
            if (!root.Attributes.HasFlag(FileAttributes.Hidden))
            {
                root.Attributes |= FileAttributes.Hidden;
            }
        }
    }

    /// <summary>
    /// <c>.maki-trash/&lt;seriesId&gt;/&lt;prefix&gt;-&lt;name&gt;</c>, numbered when a file upgraded twice would collide:
    /// with a file on disk, a path a history row still names, or one a swap holds. A trash file removed by hand
    /// leaves its row, and that row's purge would take a new copy that reused the name.
    /// </summary>
    public static async Task<string> NewRelativePathAsync(MakiDbContext db, string rootPath, int seriesId, string prefix,
        string name, CancellationToken ct)
    {
        var folder = $"{FolderName}/{seriesId.ToString(CultureInfo.InvariantCulture)}";
        var under = folder + "/";
        var named = (await db.UpgradeHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null && h.TrashPath.StartsWith(under))
                .Select(h => h.TrashPath!)
                .ToListAsync(ct))
            .Concat(await db.PageConversionHistory.IgnoreQueryFilters()
                .Where(h => h.TrashPath != null && h.TrashPath.StartsWith(under))
                .Select(h => h.TrashPath!)
                .ToListAsync(ct))
            .Select(p => p.Normalize(System.Text.NormalizationForm.FormC))
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // The name keeps its real length only when the prefix still fits beside it; the rows hold the real one.
        string Named(string before) =>
            $"{folder}/{before}-{FileNameSanitizer.Fit(name, FileNameSanitizer.LongestName - before.Length - 1)}";

        var candidate = Named(prefix);
        for (var n = 2; Taken(candidate); n++)
        {
            candidate = Named($"{prefix}-{n.ToString(CultureInfo.InvariantCulture)}");
        }

        return candidate;

        bool Taken(string relative) =>
            named.Contains(relative.Normalize(System.Text.NormalizationForm.FormC)) ||
            (LibraryPaths.Resolve(rootPath, relative) is { } path && (SameVolumeMove.Occupied(path) || IsSwapping(path)));
    }

    /// <summary>
    /// Hardlinks a scratch file in <c>&lt;root&gt;/.maki/tmp</c>, deletes the link and reads the scratch file
    /// back. On a Docker Desktop for Windows bind mount the link and the delete both succeed and then the
    /// first name is gone for the running container, though still on disk, so a link that was made proves
    /// nothing. A library file is never used for this: the probe itself can break it. The name is fixed
    /// because on that mount the scratch file outlives its delete.
    /// </summary>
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
            if (!hardlink(scratch, link))
            {
                return false;
            }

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
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// How long a root's <see cref="HardlinksHoldUpCached"/> verdict is trusted. A remount (a share coming back,
    /// a container started on another mount) can change it, so it is probed again after this.
    /// </summary>
    public static readonly TimeSpan HardlinkVerdictLifetime = TimeSpan.FromMinutes(10);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ulong? Device, bool HoldUp, long At)> HardlinkVerdicts =
        new(StringComparer.Ordinal);

    // The probe's scratch name is fixed per root, so two probes of one root at once would delete each other's
    // file. One gate per root, so a share that hangs holds up only its own root.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lock> ProbeGates = new(StringComparer.Ordinal);

    /// <summary>
    /// <see cref="HardlinksHoldUp"/> with <see cref="FileLinker.TryHardlink"/>, probed at most once per
    /// <see cref="HardlinkVerdictLifetime"/> for each root and, on Linux, each device mounted there, so a share
    /// mounted over the folder after a probe is probed afresh. Decides whether a move may fall back to link then
    /// unlink (<see cref="SameVolumeMove.Move"/>), as well as how the swaps keep an original.
    /// </summary>
    public static bool HardlinksHoldUpCached(string rootPath, ILogger logger) =>
        HardlinksHoldUpCached(rootPath, FileLinker.TryHardlink, logger);

    /// <inheritdoc cref="HardlinksHoldUpCached(string, ILogger)"/>
    public static bool HardlinksHoldUpCached(string rootPath, Func<string, string, bool> hardlink, ILogger logger) =>
        HardlinksHoldUpCached(rootPath, hardlink, logger, () => Environment.TickCount64, SameVolumeMove.DeviceOf);

    /// <param name="clock">Milliseconds on a monotonic clock.</param>
    /// <param name="deviceOf">The device the root is on, or null where that cannot be told.</param>
    internal static bool HardlinksHoldUpCached(string rootPath, Func<string, string, bool> hardlink, ILogger logger,
        Func<long> clock, Func<string, ulong?>? deviceOf = null)
    {
        var root = Path.TrimEndingDirectorySeparator(rootPath);
        var device = deviceOf?.Invoke(rootPath);
        if (Fresh(root, device, clock(), out var known))
        {
            return known;
        }

        lock (ProbeGates.GetOrAdd(root, _ => new Lock()))
        {
            var now = clock();
            if (Fresh(root, device, now, out known))
            {
                return known;
            }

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

    /// <summary>
    /// Marks a trash path a swap is about to fill, until the returned handle is disposed, which the swap does
    /// once a history row names the file or the swap gave up. A hardlinked original keeps the library file's
    /// old write time until it is stamped after the rename, so the purge's orphan sweep would otherwise read it
    /// as old trash nothing names.
    /// </summary>
    public static IDisposable KeepWhileSwapping(string trashPath)
    {
        var key = SwapKey(trashPath);
        Swapping.TryAdd(key, 0);
        return new SwapHandle(key);
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="relative"/> under some root, in either Unicode form.</summary>
    public static bool EndsWithPath(string path, string relative) => SwapKey(path).EndsWith(
        Path.DirectorySeparatorChar + relative.Normalize(System.Text.NormalizationForm.FormC).Replace('/', Path.DirectorySeparatorChar),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Whether a swap registered this path. Ask before reading the file's write time.</summary>
    public static bool IsSwapping(string path) => !Swapping.IsEmpty && Swapping.ContainsKey(SwapKey(path));

    private sealed class SwapHandle(string key) : IDisposable
    {
        public void Dispose() => Swapping.TryRemove(key, out _);
    }

    /// <summary>
    /// Puts <paramref name="from"/> over <paramref name="to"/> by a rename that never copies onto <paramref name="to"/>
    /// (<see cref="SameVolumeMove.Replace"/>), so a failure leaves the file there whole. Across volumes the file is
    /// first copied beside <paramref name="to"/>, under a name nothing scans, and renamed from there. Throws
    /// <see cref="IOException"/> when it did not happen.
    /// </summary>
    public static void ReplaceFile(string from, string to) => ReplaceFile(from, to, SameVolumeMove.Replace);

    /// <summary>
    /// <see cref="ReplaceFile(string, string)"/> for a path nothing should be at: a file that is there after all, which a
    /// share that did not answer can hide from the check before, stays and the move throws.
    /// </summary>
    public static void PlaceFile(string from, string to) =>
        ReplaceFile(from, to, (source, target) => SameVolumeMove.Move(source, target, allowLinkFallback: false));

    /// <summary>Where a file from another volume is copied before it is renamed to <paramref name="to"/>.</summary>
    internal static string StagedName(string to) =>
        FileNameSanitizer.PartialPath(Path.Combine(Path.GetDirectoryName(to)!, "." + Path.GetFileName(to)), ".maki-replace");

    internal static void ReplaceFile(string from, string to, Func<string, string, MoveOutcome> replace)
    {
        var outcome = replace(from, to);
        if (outcome.Result == MoveResult.CrossVolume)
        {
            var staged = StagedName(to);
            try
            {
                ForceDelete.File(staged);
                File.Copy(from, staged, overwrite: true);
                FileModes.TryCarry(from, staged);
                // As a rename would: the landed checks compare the file's write time with the source's. Without it
                // a move that reports a failure is taken as one, and the original goes back.
                FileTimes.TryStamp(staged, File.GetLastWriteTimeUtc(from));
                outcome = replace(staged, to);
            }
            finally
            {
                if (outcome.Result != MoveResult.Moved)
                {
                    try
                    {
                        ForceDelete.File(staged);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            if (outcome.Result == MoveResult.Moved)
            {
                try
                {
                    ForceDelete.File(from);
                }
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

    /// <summary>
    /// A file's length and write time, or null when it is not there. A rename keeps both, so a move that reported a
    /// failure landed when its source is gone and the target carries the source's stamp.
    /// </summary>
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

    /// <summary>Whether a move from <paramref name="from"/> stamped <paramref name="stamp"/> reached <paramref name="to"/>.</summary>
    public static bool LandedAs(string from, string to, (long Length, DateTime Written) stamp) =>
        !SameVolumeMove.Occupied(from) && StampOf(to) == stamp;

    /// <summary>Only an archive can be replaced by the zip the downloader packages; a PDF cannot.</summary>
    public static bool IsReplaceable(string relativePath) =>
        Path.GetExtension(relativePath).ToLowerInvariant() is ".cbz" or ".zip";

    /// <summary>
    /// A rename into the trash, retried because the reader or Kavita may hold the file for a moment.
    /// False leaves the source untouched. The write time is set to now since the purge ages trash by it.
    /// </summary>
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
                if (SameVolumeMove.Landed(from, to))
                {
                    break;
                }

                if (attempt >= MoveBackoff.Length)
                {
                    logger.LogWarning(ex, "Could not move {From} to {To}", from, to);
                    return false;
                }

                await Task.Delay(MoveBackoff[attempt], ct);
            }
        }

        try
        {
            File.SetLastWriteTimeUtc(to, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not stamp {Path} with its trash time", to);
        }

        return true;
    }
}

public static class UpgradeHistoryStates
{
    /// <summary>Reverted and trash-available for each history id, in one query.</summary>
    public static async Task<Dictionary<int, Maki.Api.Dtos.UpgradeHistoryState>> LoadAsync(
        MakiDbContext db, IReadOnlyCollection<int> historyIds, CancellationToken ct)
    {
        if (historyIds.Count == 0)
        {
            return [];
        }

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

    /// <summary>The same per torrent replacement group: revertible while no row is reverted and every trash file exists.</summary>
    public static async Task<Dictionary<Guid, Maki.Api.Dtos.UpgradeHistoryState>> LoadGroupsAsync(
        MakiDbContext db, IReadOnlyCollection<Guid> groupIds, CancellationToken ct)
    {
        if (groupIds.Count == 0)
        {
            return [];
        }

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

/// <summary>Reports and purges what <see cref="UpgradeTrash"/> holds, the recycle bin included.</summary>
public class UpgradeTrashService(MakiDbContext db, IAppSettings settings, ILogger<UpgradeTrashService> logger, AppPaths? paths = null)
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
            .Where(h => h.TrashPath != null)
            .GroupBy(h => h.SeriesId)
            .Select(g => new { SeriesId = g.Key, Bytes = g.Sum(h => h.TrashBytes ?? 0) })
            .ToListAsync(ct);
        return rows.GroupBy(r => (r.SeriesId, r.TrashPath)).Select(g => (g.Key.SeriesId, Bytes: g.Max(r => r.TrashBytes)))
            .Concat(originals.Select(o => (o.SeriesId, o.Bytes)))
            .GroupBy(x => x.SeriesId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Bytes));
    }

    /// <summary>
    /// Deletes trash older than <c>upgrades.trashRetentionDays</c>, referenced or not, and recycle bin
    /// entries older than <c>library.recyclebindays</c>, and returns the count.
    /// </summary>
    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var options = await UpgradeOptions.LoadAsync(settings, ct);
        var cutoff = DateTime.UtcNow.AddDays(-options.TrashRetentionDays);
        var binCutoff = DateTime.UtcNow.AddDays(-await RecycleBin.RetentionDaysAsync(settings, ct));
        var purged = await PurgeBinAsync(binCutoff, ct);
        if (paths is not null)
        {
            await MoveJournal.RecoverAsync(db, paths, logger, ct);
        }

        var interrupted = paths is null ? new HashSet<string>() : await SwapJournal.RecoverAsync(db, paths, logger, ct);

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
            .Select(r => LibraryPaths.Resolve(roots[r.SeriesId], r.TrashPath!))
            .OfType<string>()
            .Select(Path.GetFullPath)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        bool Held(string path) => live.Contains(Path.GetFullPath(path)) || UpgradeTrash.IsSwapping(path);
        // An operation that has not finished may put the file back, and its row has to name it then.
        bool Unfinished(string path) => paths is not null && (SwapJournal.Names(paths, path) || MoveJournal.Names(paths, path));

        var expired = await db.UpgradeHistory.IgnoreQueryFilters()
            .Where(h => h.TrashPath != null && (h.RevertedAtUtc ?? h.CreatedAtUtc) < cutoff)
            .ToListAsync(ct);
        foreach (var row in expired)
        {
            if (roots.TryGetValue(row.SeriesId, out var rootPath) &&
                LibraryPaths.Resolve(rootPath, row.TrashPath!) is { } path)
            {
                try
                {
                    if (Unfinished(path))
                    {
                        continue;
                    }

                    if (File.Exists(path) && !Held(path))
                    {
                        ForceDelete.File(path);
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
            .Where(h => h.TrashPath != null && h.CreatedAtUtc < cutoff)
            .ToListAsync(ct);
        foreach (var row in converted)
        {
            if (roots.TryGetValue(row.SeriesId, out var rootPath) &&
                LibraryPaths.Resolve(rootPath, row.TrashPath!) is { } path)
            {
                try
                {
                    if (Unfinished(path))
                    {
                        continue;
                    }

                    if (File.Exists(path) && !Held(path))
                    {
                        ForceDelete.File(path);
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
            .Concat(binned.Select(e => LibraryPaths.Resolve(e.RootPath, e.BinPath)))
            .OfType<string>()
            .Select(Path.GetFullPath)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var unnamed = await UnnamedInBinAsync(ct);
        var unnamedNow = new Dictionary<string, DateTime>(unnamed.Comparer);
        // At least a week, however short files are kept: these are the ones nobody can see in Maki.
        var unnamedCutoff = binCutoff < DateTime.UtcNow - UnnamedKept ? binCutoff : DateTime.UtcNow - UnnamedKept;

        foreach (var rootPath in await db.RootFolders.Select(r => r.Path).ToListAsync(ct))
        {
            var trash = Path.Combine(rootPath, UpgradeTrash.FolderName);
            if (!Directory.Exists(trash))
            {
                // A share that is away: its files go on ageing from the day they were first seen.
                if (!LibraryPaths.RootListable(rootPath))
                {
                    var under = Path.GetFullPath(trash) + Path.DirectorySeparatorChar;
                    foreach (var (path, since) in unnamed.Where(u => u.Key.StartsWith(under, StringComparison.OrdinalIgnoreCase)))
                    {
                        unnamedNow[path] = since;
                    }
                }

                continue;
            }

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
                    if (keep.Contains(full) || interrupted.Contains(full) || UpgradeTrash.IsSwapping(full) ||
                        !inBin && File.GetLastWriteTimeUtc(file) >= cutoff)
                    {
                        continue;
                    }

                    // A binned file keeps its own old write time, and a delete may have recorded and
                    // moved it after the keep set was read. Its entry is saved before the move, so
                    // asking again now cannot miss it. Asked by the name's random tag rather than
                    // the whole path, which a filesystem may hand back in another Unicode form.
                    var named = inBin
                        ? await RecycleBin.TaggedAsync(db, Path.GetFileName(full), ct)
                        : await NamedByHistoryAsync(Path.GetFileName(full), ct) || UpgradeTrash.IsSwapping(full) ||
                          Unfinished(full);
                    if (!named && inBin)
                    {
                        // A binned file keeps the write time it had in the library, often years old, so it says nothing
                        // about when it was deleted. A restored backup leaves every later delete here without an entry.
                        var since = unnamed.TryGetValue(full, out var first) ? first : DateTime.UtcNow;
                        if (since >= unnamedCutoff)
                        {
                            unnamedNow[full] = since;
                            continue;
                        }
                    }

                    if (!named)
                    {
                        ForceDelete.File(file);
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
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not remove empty trash folder {Dir}", dir);
                }
            }
        }

        if (unnamed.Count > 0 || unnamedNow.Count > 0)
        {
            await settings.SetAsync(UnnamedInBinKey, JsonSerializer.Serialize(unnamedNow), ct);
        }

        return purged;
    }

    /// <summary>When each bin file without an entry was first seen, as JSON by path. Internal, never shown.</summary>
    internal const string UnnamedInBinKey = "library.recycleBinUnnamedSince";

    internal static readonly TimeSpan UnnamedKept = TimeSpan.FromDays(7);

    private async Task<Dictionary<string, DateTime>> UnnamedInBinAsync(CancellationToken ct)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(await settings.GetAsync(UnnamedInBinKey, ct) ?? "{}");
            return new Dictionary<string, DateTime>(stored ?? [], comparer);
        }
        catch (JsonException)
        {
            return new Dictionary<string, DateTime>(comparer);
        }
    }

    /// <summary>
    /// Whether a history row names a trash file of this name now. A swap that committed after the keep set was read
    /// and could not stamp its hardlinked copy would otherwise lose it. Asked by name in both Unicode forms, since the
    /// filesystem may hand the name back in another one; a name shared across series only keeps more.
    /// </summary>
    private async Task<bool> NamedByHistoryAsync(string name, CancellationToken ct)
    {
        var composed = "/" + name.Normalize(System.Text.NormalizationForm.FormC);
        var decomposed = "/" + name.Normalize(System.Text.NormalizationForm.FormD);
        return await db.UpgradeHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath != null &&
                   (h.TrashPath.EndsWith(composed) || h.TrashPath.EndsWith(decomposed)), ct) ||
               await db.PageConversionHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath != null &&
                   (h.TrashPath.EndsWith(composed) || h.TrashPath.EndsWith(decomposed)), ct);
    }

    /// <summary>Deletes bin entries older than <paramref name="cutoff"/>: the file first, the entry only once it is gone.</summary>
    private async Task<int> PurgeBinAsync(DateTime cutoff, CancellationToken ct)
    {
        // An entry this fresh may belong to a delete still moving its file (retention 0 makes every
        // entry due at once): leave it for the next run rather than pull the row out from under it.
        var settled = DateTime.UtcNow - RecycleBin.SettleTime;
        if (cutoff > settled)
        {
            cutoff = settled;
        }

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
                        ForceDelete.File(path);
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
