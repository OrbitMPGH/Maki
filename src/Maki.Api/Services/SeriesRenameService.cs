using System.Security.Cryptography;
using System.Text;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public record SeriesRenameFile(int ChapterFileId, string From, string To);

public record SeriesRenamePlan(int SeriesId, string Title, string FolderFrom, string FolderTo,
    IReadOnlyList<SeriesRenameFile> Files, IReadOnlyList<string> Conflicts)
{
    public bool FolderChanged => !string.Equals(FolderFrom, FolderTo, StringComparison.Ordinal);

    public bool HasChanges => FolderChanged || Files.Count > 0;

    public string Fingerprint
    {
        get
        {
            var text = new StringBuilder(FolderTo);
            foreach (var file in Files.OrderBy(f => f.ChapterFileId))
                text.Append('\n').Append(file.ChapterFileId).Append('\t').Append(file.To);

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
    }
}

public record SeriesRenameResult(SeriesRenamePlan? Plan, bool Applied, string? Error, IReadOnlyList<string> Warnings,
    string? ErrorCode = null);

public class SeriesRenameService(MakiDbContext db, NamingService naming, KavitaScanService kavitaScans,
    ILocalizer localizer, ILogger<SeriesRenameService> logger, SourceRegistry? sources = null)
{
    private const string TempSuffix = ".maki-rename";

    internal static string StagedName(string path)
    {
        var ext = Path.GetExtension(path);
        var stem = path[..^ext.Length];
        return stem + TempSuffix + "-" + Guid.NewGuid().ToString("N")[..8] + ext;
    }

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record RenameScope(bool RenameFolder, IReadOnlySet<int>? FileIds)
    {
        public static readonly RenameScope Everything = new(true, null);
    }

    public async Task<SeriesRenamePlan?> PlanAsync(int seriesId, CancellationToken ct)
    {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        return series is null ? null : await PlanAsync(series, ct);
    }

    public Task<SeriesRenamePlan> PlanAsync(Series series, CancellationToken ct) =>
        PlanAsync(series, RenameScope.Everything, ct);

    private async Task<SeriesRenamePlan> PlanAsync(Series series, RenameScope scope, CancellationToken ct)
    {
        var folderTo = scope.RenameFolder ? await naming.BuildSeriesFolderNameAsync(series, ct) : series.FolderName;

        // Only chapters carry enough to name a file. A ChapterFile nothing points at (an adopted
        // archive that never matched a chapter) is left exactly where it is.
        var chapters = await db.Chapters
            .Include(c => c.ChapterFile).Where(c => c.SeriesId == series.Id && c.ChapterFileId != null)
            .ToListAsync(ct);

        var files = new List<SeriesRenameFile>();
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<string>();

        // A single ChapterFile can back more than one Chapter row (a combined-volume archive), and
        // it gets one name for the whole span. Naming it after its first chapter alone hands it the
        // name that chapter's own file wants — on a case-sensitive filesystem that lands a second
        // file beside the first rather than being refused.
        var ordered = chapters.OrderBy(c => c.Volume).ThenBy(c => c.Number).ToList();
        foreach (var group in ordered
                     .Where(c => c.ChapterFile is not null)
                     .GroupBy(c => c.ChapterFileId!.Value))
        {
            // A chapter with no volume sorts before every volume, which named v01 holding 1-5 and a
            // source's 2.1 "Ch.2.1-5", a name that reads back as chapter 2.1. Without a volume on
            // every chapter, the numbers alone order the span.
            var span = group.Any(c => c.Volume is null)
                ? group.OrderBy(c => c.Number ?? decimal.MaxValue).ToList()
                : group.ToList();
            var chapter = span[0];
            var file = chapter.ChapterFile!;

            if (scope.FileIds is { } wanted && !wanted.Contains(file.Id)) continue;

            var through = span[^1];
            var existingExtension = Path.GetExtension(file.RelativePath);
            var source = sources?.Find(file.SourceName)?.DisplayName;
            var to = Path.Combine(folderTo, ComicFile.IsPdf(existingExtension)
                ? await naming.BuildChapterFileNameAsync(
                    series, chapter, through, CoversWholeVolumes(ordered, span), existingExtension, ct,
                    group: file.Group, source: source, tier: file.Tier)
                : await naming.BuildChapterFileNameAsync(
                    series, chapter, through, CoversWholeVolumes(ordered, span), ct, group: file.Group,
                    source: source, tier: file.Tier));

            if (targets.TryGetValue(to, out var claimedBy))
            {
                conflicts.Add(localizer.Get("error.seriesRename.conflict", new
                {
                    file = Path.GetFileName(to), first = claimedBy, second = file.RelativePath,
                }));
                continue;
            }

            targets[to] = file.RelativePath;

            if (!string.Equals(file.RelativePath, to, StringComparison.Ordinal))
                files.Add(new SeriesRenameFile(file.Id, file.RelativePath, to));
        }

        return new SeriesRenamePlan(series.Id, series.Title, series.FolderName, folderTo, files, conflicts);
    }

    private static bool CoversWholeVolumes(IReadOnlyCollection<Chapter> all, IEnumerable<Chapter> span)
    {
        var volumes = span.Select(c => c.Volume).ToList();
        if (volumes.Count < 2 || volumes.Any(v => v is null)) return false;

        var fileId = span.First().ChapterFileId;
        return all
            .Where(c => c.Volume >= volumes.Min() && c.Volume <= volumes.Max()).All(c => c.ChapterFileId == fileId);
    }

    public Task<SeriesRenameResult> RenameAsync(int seriesId, CancellationToken ct) =>
        RenameAsync(seriesId, expectedFingerprint: null, ct);

    public async Task<SeriesRenameResult> RenameAsync(
        int seriesId, string? expectedFingerprint, CancellationToken ct)
    {
        using var seriesLock = await SeriesLocks.SeriesAsync(seriesId, ct);
        return await RenameAsync(seriesId, RenameScope.Everything, expectedFingerprint, ct);
    }

    public Task<SeriesRenameResult> RenameFilesAsync(
        int seriesId, IReadOnlyCollection<int> chapterFileIds, CancellationToken ct) =>
        chapterFileIds.Count == 0
            ? Task.FromResult(new SeriesRenameResult(null, true, null, []))
            : RenameAsync(seriesId, new RenameScope(false, chapterFileIds.ToHashSet()), null, ct);

    private async Task<SeriesRenameResult> RenameAsync(
        int seriesId, RenameScope scope, string? expectedFingerprint, CancellationToken ct)
    {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null)
            return new SeriesRenameResult(null, false, localizer.Get("error.seriesRename.notFound"), []);

        if (series.RootFolder is null)
            return new SeriesRenameResult(null, false, localizer.Get("error.series.noRootFolder"), []);

        var plan = await PlanAsync(series, scope, ct);

        if (expectedFingerprint is not null &&
            !string.Equals(expectedFingerprint, plan.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            const string planChanged = "error.seriesRename.planChanged";
            return new SeriesRenameResult(plan, false, localizer.Get(planChanged), [], planChanged);
        }

        if (plan.Conflicts.Count > 0)
            return new SeriesRenameResult(plan, false,
                localizer.Get("error.seriesRename.formatCollision"), plan.Conflicts);

        if (!plan.HasChanges) return new SeriesRenameResult(plan, true, null, []);

        var active = await SeriesLocks.InFlight(db.DownloadQueue).AnyAsync(q => q.SeriesId == series.Id, ct);
        if (active)
            return new SeriesRenameResult(plan, false,
                localizer.Get("error.seriesRename.activeDownload"), []);

        var root = series.RootFolder.Path;

        // An unmounted share has no folder to move and no files to rename, and repointing the rows
        // at the new layout anyway would have the next rescan drop every one of them.
        if (!LibraryPaths.RootListable(root) &&
            (!Directory.Exists(root) || await db.ChapterFiles.AnyAsync(f => f.SeriesId == series.Id, ct)))
        {
            logger.LogWarning("Not renaming '{Title}': root folder {Root} is not reachable", series.Title, root);
            const string rootUnavailable = "error.series.rootUnavailable";
            return new SeriesRenameResult(plan, false, localizer.Get(rootUnavailable), [], rootUnavailable);
        }

        var oldFolder = Path.Combine(root, plan.FolderFrom);
        var newFolder = Path.Combine(root, plan.FolderTo);

        // Two works can standardize to one name, and a series whose own folder is not on disk yet skipped
        // every check below, so it took another series' folder: downloads and rescans then mixed the two.
        // Held to the save, so a series created meanwhile cannot claim the name either.
        using var folderNameLock = plan.FolderChanged ? await SeriesLocks.FolderNamesAsync(ct) : null;
        if (plan.FolderChanged &&
            (await SeriesCreationService.SeriesFoldersInRootAsync(db, series.RootFolder.Id, series.Id, ct)).Contains(plan.FolderTo))
        {
            return new SeriesRenameResult(plan, false,
                localizer.Get("error.series.destinationExists", new { folder = newFolder }), []);
        }

        var warnings = new List<string>();
        var occupied = new OccupiedNames();
        var moves = new List<Move>();
        var folderMissing = plan.FolderChanged && !Directory.Exists(oldFolder);

        if (plan.FolderChanged && !folderMissing)
        {
            if (occupied.Taken(newFolder) && !SamePathIgnoringCase(oldFolder, newFolder))
            {
                return new SeriesRenameResult(plan, false,
                    localizer.Get("error.series.destinationExists", new { folder = newFolder }), []);
            }

            try
            {
                MovePath(oldFolder, newFolder, Directory.Move);
                moves.Add(new Move(oldFolder, newFolder, IsFolder: true));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not rename series folder for {Title}", series.Title);
                return new SeriesRenameResult(plan, false,
                    localizer.Get("error.seriesRename.folderFailed"), []);
            }
        }

        // The folder move above already carried the files, so each one is now under the new folder
        // at its old name. That, not the stored RelativePath, is where it actually is.
        var sources = plan.Files.ToDictionary( f => f.ChapterFileId, f => SourceAfterFolderMove(root, plan, f.From));

        // A file whose current name another planned file wants (a swap, or a chain) steps aside to a
        // temporary name first, so in-plan sources are vacated before anything needs their names.
        foreach (var file in plan.Files)
        {
            var from = sources[file.ChapterFileId];
            var wanted = plan.Files.Any(other => other.ChapterFileId != file.ChapterFileId &&
                string.Equals(Path.Combine(root, other.To), from, StringComparison.OrdinalIgnoreCase));
            if (!wanted || !System.IO.File.Exists(from)) continue;

            var staged = StagedName(from);
            try
            {
                System.IO.File.Move(from, staged);
                occupied.Moved(from, staged);
                moves.Add(new Move(from, staged, IsFolder: false));
                sources[file.ChapterFileId] = staged;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not stage {From} for {Title}", file.From, series.Title);
            }
        }

        var renamed = new List<SeriesRenameFile>();
        foreach (var file in plan.Files)
        {
            var from = sources[file.ChapterFileId];
            var original = SourceAfterFolderMove(root, plan, file.From);
            var to = Path.Combine(root, file.To);

            if (!System.IO.File.Exists(from) && folderMissing)
            {
                // No folder moved, so a file missing here was not carried anywhere: the row keeps
                // the path it had rather than one nothing answers to.
                logger.LogWarning("Left {File} of {Title} where it was: neither it nor the series folder is on disk",
                    file.From, series.Title);
                warnings.Add(localizer.Get("error.seriesRename.fileFailed", new { file = Path.GetFileName(file.From) }));
                continue;
            }

            if (string.Equals(from, to, StringComparison.Ordinal))
            {
                // Only the folder changed; the folder move already put the file where it belongs
                // and the row just has to catch up.
                renamed.Add(file);
                continue;
            }

            if (occupied.Taken(to) && !SamePathIgnoringCase(from, to))
            {
                // Ahead of the missing-from-disk case below: repointing a row at a name another
                // file already answers to leaves two rows describing one archive.
                warnings.Add(localizer.Get("error.seriesRename.fileSkippedExists", new
                {
                    from = Path.GetFileName(file.From), to = Path.GetFileName(file.To)
                }));
                renamed.Add(file with { To = StayPut(root, from, original, occupied, moves) });
                continue;
            }

            if (!System.IO.File.Exists(from))
            {
                // Nothing on disk to move, but the row still has to follow the folder rename or it
                // points at a path that no longer exists.
                renamed.Add(file);
                warnings.Add(localizer.Get("error.seriesRename.fileMissingUpdated", new { file = file.From }));
                continue;
            }

            try
            {
                MovePath(from, to, (s, d) => System.IO.File.Move(s, d));
                occupied.Moved(from, to);
                moves.Add(new Move(from, to, IsFolder: false));
                renamed.Add(file);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not rename {From} for {Title}", file.From, series.Title);
                warnings.Add(localizer.Get("error.seriesRename.fileFailed", new { file = Path.GetFileName(file.From) }));
                renamed.Add(file with { To = StayPut(root, from, original, occupied, moves) });
            }
        }

        // Once anything has moved, a cancelled request must not leave the rows describing the old
        // layout. One save for the whole series: a half-written set of paths is far worse to
        // recover from than a rename that failed outright.
        var saveToken = moves.Count > 0 ? CancellationToken.None : ct;
        series.FolderName = plan.FolderTo;
        var byId = renamed
            .Where(f => !string.Equals(f.From, f.To, StringComparison.Ordinal))
            .ToDictionary(f => f.ChapterFileId, f => f.To);
        if (plan.FolderChanged)
        {
            // The folder move carried every file in it, including the ones the plan leaves alone
            // (no chapter to name them after). Their rows follow, or they read as missing beside an
            // unlinked copy of themselves.
            var planned = plan.Files.Select(f => f.ChapterFileId).ToList();
            var unplanned = await db.ChapterFiles.AsNoTracking()
                .Where(f => f.SeriesId == series.Id && !planned.Contains(f.Id))
                .Select(f => new { f.Id, f.RelativePath })
                .ToListAsync(saveToken);
            foreach (var file in unplanned)
            {
                if (TailUnder(plan.FolderFrom, file.RelativePath) is { } tail)
                {
                    var to = Path.Combine(plan.FolderTo, tail);
                    if (folderMissing && !System.IO.File.Exists(Path.Combine(root, to))) continue;

                    byId[file.Id] = to;
                    renamed.Add(new SeriesRenameFile(file.Id, file.RelativePath, to));
                }
            }
        }

        if (byId.Count > 0)
        {
            var ids = byId.Keys.ToList();
            var rows = await db.ChapterFiles.Where(f => ids.Contains(f.Id)).ToListAsync(saveToken);
            foreach (var row in rows)
            {
                // A folder-only move keeps the release's own file name.
                if (!string.Equals(Path.GetFileName(row.RelativePath), Path.GetFileName(byId[row.Id]),
                        StringComparison.Ordinal))
                    row.NamedByMaki = true;

                row.RelativePath = byId[row.Id];
            }
        }

        // The health inventory follows in the same save. Left at the old paths, the next series scan
        // verified each file at its new path and flagged it identical to its own old row.
        List<string> retiredHashes;
        try
        {
            var repathed = renamed
                .Where(f => !string.Equals(f.From, f.To, StringComparison.Ordinal))
                .GroupBy(f => f.From, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().To, StringComparer.Ordinal);
            var folderMoved = plan.FolderChanged && !folderMissing;
            retiredHashes = await HealthInventory.RepathAsync(db, series.RootFolderId,
                repathed, folderMoved ? plan.FolderFrom : null, folderMoved ? plan.FolderTo : null, saveToken);
            await db.SaveChangesAsync(saveToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Saving the rename of {Title} failed; reversing {Count} moves",
                series.Title, moves.Count);
            UndoMoves(moves, series.Title);
            DiscardPending();
            throw;
        }

        if (retiredHashes.Count > 0)
            await HealthDuplicates.ResolveLonelyAsync(db, retiredHashes, CancellationToken.None);

        // ReaderArchiveCache needs no invalidation: it is keyed by ChapterFile id and validated
        // against the file's size, and a rename changes neither.
        kavitaScans.QueueScan(oldFolder, series.Id);
        kavitaScans.QueueScan(newFolder, series.Id);

        return new SeriesRenameResult(plan, true, null, warnings);
    }

    private void DiscardPending()
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case EntityState.Modified:
                case EntityState.Deleted:
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                    break;
            }
        }
    }

    public async Task<IReadOnlyList<SeriesRenameResult>> RenameManyAsync(
        IEnumerable<int> seriesIds, CancellationToken ct)
    {
        var results = new List<SeriesRenameResult>();
        foreach (var id in seriesIds.Distinct())
            results.Add(await RenameAsync(id, ct));

        return results;
    }

    private static string SourceAfterFolderMove(string root, SeriesRenamePlan plan, string storedPath)
    {
        var tail = TailUnder(plan.FolderFrom, storedPath);
        return tail is null ? Path.Combine(root, storedPath) : Path.Combine(root, plan.FolderTo, tail);
    }

    private static string? TailUnder(string folder, string path)
    {
        if (folder.Length == 0 || path.Length <= folder.Length + 1 ||
            !path.StartsWith(folder, PathComparison))
            return null;

        return path[folder.Length] is '/' or '\\' ? path[(folder.Length + 1)..] : null;
    }

    internal static void MovePath(string from, string to, Action<string, string> move)
    {
        if (!SamePathIgnoringCase(from, to))
        {
            move(from, to);
            return;
        }

        var staging = to + TempSuffix;
        move(from, staging);
        try { move(staging, to); }
        catch
        {
            move(staging, from);
            throw;
        }
    }

    private sealed record Move(string From, string To, bool IsFolder);

    private string StayPut(
        string root, string current, string original, OccupiedNames occupied, List<Move> moves)
    {
        if (!string.Equals(current, original, StringComparison.Ordinal) &&
            System.IO.File.Exists(current) && !occupied.Taken(original))
        {
            try
            {
                System.IO.File.Move(current, original);
                occupied.Moved(current, original);
                moves.Add(new Move(current, original, IsFolder: false));
                current = original;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not move staged {Staged} back to {Original}", current, original);
            }
        }

        return Path.GetRelativePath(root, current);
    }

    private void UndoMoves(List<Move> moves, string title)
    {
        for (var i = moves.Count - 1; i >= 0; i--)
        {
            var move = moves[i];
            try
            {
                if (move.IsFolder) MovePath(move.To, move.From, Directory.Move);
                else MovePath(move.To, move.From, (s, d) => System.IO.File.Move(s, d));

                logger.LogInformation("Reversed rename of {To} to {From} for {Title}", move.To, move.From, title);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not reverse rename of {To} to {From} for {Title}",
                    move.To, move.From, title);
            }
        }
    }

    private static bool SamePathIgnoringCase(string a, string b) =>
        !string.Equals(a, b, StringComparison.Ordinal) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private sealed class OccupiedNames
    {
        private readonly Dictionary<string, HashSet<string>> _byDirectory = new(StringComparer.OrdinalIgnoreCase);

        public bool Taken(string path) => Names(path).Contains(Path.GetFileName(path));

        public void Moved(string from, string to)
        {
            Names(from).Remove(Path.GetFileName(from));
            Names(to).Add(Path.GetFileName(to));
        }

        private HashSet<string> Names(string path)
        {
            var directory = Path.GetDirectoryName(path) ?? string.Empty;
            if (_byDirectory.TryGetValue(directory, out var names)) return names;

            names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                    names.Add(Path.GetFileName(entry));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable directory: nothing known to be taken, and the move that follows
                // reports the real error per file rather than failing the whole rename here.
            }

            _byDirectory[directory] = names;
            return names;
        }
    }
}
