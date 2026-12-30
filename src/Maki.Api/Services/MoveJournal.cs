using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Api.Configuration;
using Maki.Core.Entities;
using Maki.Core.Io;
using Maki.Core.Paths;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>What in the database says that the moves of a journal were saved.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MoveCommit>))]
public enum MoveCommit
{
    /// <summary>The series is in root folder <c>Id</c>.</summary>
    SeriesInRoot,

    /// <summary>The series' folder is <c>Value</c>; with none, any file's row has the last path it was moved to.</summary>
    SeriesRenamed,

    /// <summary><see cref="UpgradeHistory"/> row <c>Id</c> is reverted.</summary>
    UpgradeReverted,

    /// <summary><see cref="PageConversionHistory"/> row <c>Id</c> is undone.</summary>
    ConversionUndone,

    /// <summary>The series has a file at all. An import into an existing series only ever runs when it has none.</summary>
    SeriesHasFiles,

    /// <summary>Asked per file: a row of the series names the place it was moved to.</summary>
    FileRecorded,

    /// <summary>
    /// Asked per file: an <see cref="UpgradeHistory"/> row names the place in the trash. The row is saved before the
    /// move, so here recovery finishes the move instead of undoing it.
    /// </summary>
    TrashRecorded,
}

/// <summary>
/// A note on disk of the files and folders an operation moves, written before each move and removed once the rows that
/// describe the new places are saved. When the process ends in between, nothing else says where the files went, and the
/// rows point at places that are empty. <see cref="RecoverAsync"/> then moves everything back. Kept in the config
/// folder, like <see cref="SwapJournal"/>, which covers one file replaced by another.
/// </summary>
public sealed class MoveJournal : IDisposable
{
    /// <param name="Root">The root folder's row, or 0 when <paramref name="Path"/> is absolute.</param>
    /// <param name="Mounted">Whether something was mounted on the root folder itself; null where that cannot be told.</param>
    internal sealed record Place(int Root, string Path, bool? Mounted);

    /// <param name="PreviousRootId">With <paramref name="PreviousFolder"/>, what the series goes back to with its files.</param>
    internal sealed record Header(MoveCommit Commit, int SeriesId, int Id, string? Value, int? PreviousRootId, string? PreviousFolder);

    /// <param name="Copies">A folder that may go to another volume, so a cut-off can leave both places filled.</param>
    /// <param name="Length">The file's length, which tells it from another file that took its new place since.</param>
    internal sealed record Step(Place From, Place To, bool Folder, bool Copies, int? FileId, long? Length)
    {
        /// <summary>Where the step's line starts in the note. Its first byte says how far the step got.</summary>
        [JsonIgnore]
        public long Offset { get; init; }

        [JsonIgnore]
        public char State { get; set; } = Noted;
    }

    private const string Extension = ".moves";

    /// <summary>The first byte of a line, overwritten in place: that works on a full disk too, where a new line does not.</summary>
    private const char Noted = '{';

    private const char Landed = '+';

    private const char TakenBack = '#';

    private static readonly ConcurrentDictionary<string, byte> Running = new(StringComparer.Ordinal);

    private readonly AppPaths? _paths;
    private readonly IReadOnlyList<(int Id, string Path)> _roots;
    private readonly Header _header;
    private readonly List<Step> _steps = [];
    private readonly Dictionary<int, bool?> _mounted = [];
    private readonly ILogger _logger;
    private readonly string _note;
    private FileStream? _stream;
    private bool _settled;

    private MoveJournal(AppPaths? paths, IReadOnlyList<(int, string)> roots, Header header, ILogger logger)
    {
        (_paths, _roots, _header, _logger) = (paths, roots, header, logger);
        _note = paths is null ? "" : Path.Combine(Folder(paths), $"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}{Extension}");
    }

    internal static string Folder(AppPaths paths) => Path.Combine(paths.ConfigDir, "moves");

    /// <param name="paths">Null writes no note; <see cref="PutBackAsync"/> still works.</param>
    /// <param name="roots">The root folders the files are in.</param>
    public static MoveJournal Begin(AppPaths? paths, MoveCommit commit, int seriesId, IEnumerable<RootFolder> roots,
        ILogger logger, int id = 0, string? value = null, Series? previous = null) =>
        new(paths, [.. roots.Select(r => (r.Id, r.Path))],
            new Header(commit, seriesId, id, value, previous?.RootFolderId, previous?.FolderName), logger);

    /// <summary>
    /// Notes a move about to happen. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when
    /// it cannot; the move must not start then.
    /// </summary>
    public void Moving(string from, string to, bool folder = false, bool copies = false, int? fileId = null)
    {
        var step = new Step(PlaceOf(from), PlaceOf(to), folder, copies, fileId, folder ? null : UpgradeTrash.StampOf(from)?.Length);
        var first = _stream is null;
        if (_paths is not null)
        {
            if (first)
            {
                Directory.CreateDirectory(Folder(_paths));
                Running.TryAdd(_note, 0);
                _stream = new FileStream(_note, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                _stream.Write([.. JsonSerializer.SerializeToUtf8Bytes(_header), (byte)'\n']);
            }

            step = step with { Offset = _stream!.Position };
            _stream.Write([.. JsonSerializer.SerializeToUtf8Bytes(step), (byte)'\n']);
            // The rest reach the disk when the system writes them, which only a power cut can beat: a flush for each
            // file of a long series takes a slow disk far longer than the renames.
            _stream.Flush(flushToDisk: first || folder);
        }

        _steps.Add(step);
    }

    /// <summary>
    /// The folder last noted has moved. If its old name is taken again before it can go back, this is what tells its new
    /// place from a folder somebody else made there.
    /// </summary>
    public void Moved() => Mark(_stream, _steps[^1], Landed, _logger);

    private static void Mark(FileStream? note, Step step, char state, ILogger logger)
    {
        step.State = state;
        try
        {
            if (note is not null)
            {
                note.Position = step.Offset;
                note.WriteByte((byte)state);
                note.Position = note.Length;
            }
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Could not update {Note}", note?.Name);
        }
    }

    /// <summary>Whether any move was noted, and so may have happened.</summary>
    public bool HasMoves => _steps.Count > 0;

    /// <summary>The rows are saved, or everything is back where it was.</summary>
    public void Settled() => _settled = true;

    /// <summary>Moves everything back now. Whatever cannot go back keeps the note, for a later <see cref="RecoverAsync"/>.</summary>
    public async Task PutBackAsync()
    {
        if (await UndoAsync(_header.Commit, _steps, _roots.ToDictionary(r => r.Id, r => r.Path), _stream, _logger, CancellationToken.None))
        {
            _settled = true;
        }
    }

    /// <summary>
    /// What <see cref="RecoverAsync"/> would do, now: keeps what the database says was saved and moves the rest back.
    /// For a failed save, which can report an error and still have been written. The caller holds the series lock. False when it could not, which keeps the note.
    /// </summary>
    public async Task<bool> SettleAsync(MakiDbContext db)
    {
        try
        {
            return _settled = await SettleAsync(db, _header, _steps, _stream, _logger, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not finish an interrupted file operation; trying again later");
            return false;
        }
    }

    public void Dispose()
    {
        if (_stream is null)
        {
            Running.TryRemove(_note, out _);
            return;
        }

        _stream.Dispose();
        _stream = null;
        if (_settled)
        {
            TryDelete(_note, _logger);
        }

        Running.TryRemove(_note, out _);
    }

    private Place PlaceOf(string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var (id, root) in _roots.OrderByDescending(r => r.Path.Length))
        {
            if (RootFolderPathService.Under(full, Path.GetFullPath(root)))
            {
                if (!_mounted.TryGetValue(id, out var mounted))
                {
                    _mounted[id] = mounted = IsMounted(root);
                }

                return new Place(id, LibraryPaths.ComparisonKey(Path.GetRelativePath(root, full)), mounted);
            }
        }

        return new Place(0, full, null);
    }

    private static bool? IsMounted(string root) =>
        SameVolumeMove.DeviceOf(root) is { } device && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root)) is { } parent &&
        SameVolumeMove.DeviceOf(parent) is { } outside
            ? device != outside
            : null;

    /// <summary>Whether a journal names this file, which a purge must leave alone. One that cannot be read counts.</summary>
    public static bool Names(AppPaths paths, string path)
    {
        if (!Directory.Exists(Folder(paths)))
        {
            return false;
        }

        foreach (var note in Directory.GetFiles(Folder(paths), "*" + Extension))
        {
            try
            {
                if (Read(note) is var (_, steps) && steps.Where(s => s.State != TakenBack).SelectMany(s => new[] { s.From, s.To })
                        .Any(p => p.Root > 0 && UpgradeTrash.EndsWithPath(path, p.Path)))
                {
                    return true;
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Settles every operation the process ended in the middle of. One whose root folder does not answer, or whose files
    /// cannot go back yet, keeps its note for the next run.
    /// </summary>
    public static Task RecoverAsync(MakiDbContext db, AppPaths paths, ILogger logger, CancellationToken ct) =>
        RecoverAsync(db, paths, null, logger, ct);

    /// <summary>
    /// <see cref="RecoverAsync(MakiDbContext, AppPaths, ILogger, CancellationToken)"/> for one series, whose lock the caller
    /// holds. Ask before reading its files as missing or moving them: a note that is still waiting says they are somewhere
    /// else. False when one could not be settled yet.
    /// </summary>
    public static Task<bool> RecoverSeriesAsync(MakiDbContext db, AppPaths paths, int seriesId, ILogger logger, CancellationToken ct) =>
        RecoverAsync(db, paths, seriesId, logger, ct);

    private static async Task<bool> RecoverAsync(MakiDbContext db, AppPaths paths, int? only, ILogger logger, CancellationToken ct)
    {
        if (!Directory.Exists(Folder(paths)))
        {
            return true;
        }

        // Newest first, so the places an earlier operation left are what its own steps expect. For the same reason the
        // earlier ones of a series wait for a newer one that could not be settled.
        var waiting = new HashSet<int>();
        var done = true;
        foreach (var note in Directory.GetFiles(Folder(paths), "*" + Extension).OrderDescending(StringComparer.Ordinal))
        {
            var known = false;
            try
            {
                var running = Running.ContainsKey(note);
                if (Read(note) is not var (header, steps))
                {
                    if (!running)
                    {
                        // Cut off before the first step was whole, so nothing moved.
                        TryDelete(note, logger);
                    }

                    continue;
                }

                if (only is not null && header.SeriesId != only)
                {
                    continue;
                }

                known = true;
                if (!waiting.Add(header.SeriesId) || running)
                {
                    done &= running;
                    continue;
                }

                using var seriesLock = only is null ? await SeriesLocks.SeriesAsync(header.SeriesId, ct) : null;
                bool settled;
                using (var stream = new FileStream(note, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
                {
                    settled = await SettleAsync(db, header, steps, stream, logger, ct);
                }

                if (settled)
                {
                    TryDelete(note, logger);
                    waiting.Remove(header.SeriesId);
                }

                done &= settled;
            }
            catch (FileNotFoundException)
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Could not finish an interrupted file operation; trying again later");
                done &= !known;
            }
        }

        return done;
    }

    private static async Task<bool> SettleAsync(MakiDbContext db, Header header, IReadOnlyList<Step> steps, FileStream? note,
        ILogger logger, CancellationToken ct)
    {
        var roots = await db.RootFolders.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Path, ct);
        var series = await db.Series.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == header.SeriesId)
            .Select(s => new { s.RootFolderId, s.FolderName, s.Title })
            .FirstOrDefaultAsync(ct);
        if (series is null)
        {
            return true;
        }

        var files = await db.ChapterFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.SeriesId == header.SeriesId)
            .Select(f => new { f.Id, f.RelativePath })
            .ToListAsync(ct);
        var recorded = files.Select(f => LibraryPaths.ComparisonKey(f.RelativePath)).ToHashSet(StringComparer.Ordinal);
        switch (header.Commit)
        {
            case MoveCommit.SeriesInRoot when series.RootFolderId == header.Id:
            case MoveCommit.SeriesRenamed when header.Value is not null && series.FolderName == header.Value:
            case MoveCommit.SeriesRenamed when header.Value is null && steps.Where(s => s.FileId is not null)
                .GroupBy(s => s.FileId)
                .Any(g => LibraryPaths.ComparisonKey(g.First().From.Path) != LibraryPaths.ComparisonKey(g.Last().To.Path) &&
                          files.Any(f => f.Id == g.Key && LibraryPaths.ComparisonKey(f.RelativePath) == LibraryPaths.ComparisonKey(g.Last().To.Path))):
            case MoveCommit.SeriesHasFiles when files.Count > 0:
            case MoveCommit.UpgradeReverted when await db.UpgradeHistory.IgnoreQueryFilters()
                .AnyAsync(h => h.Id == header.Id && h.RevertedAtUtc != null, ct):
            case MoveCommit.ConversionUndone when await db.PageConversionHistory.IgnoreQueryFilters()
                .AnyAsync(h => h.Id == header.Id && h.UndoneAtUtc != null, ct):
                return true;
            case MoveCommit.TrashRecorded:
                return await FinishAsync(db, steps, roots, logger, ct);
            case MoveCommit.FileRecorded:
                steps = [.. steps.Where(s => !recorded.Contains(LibraryPaths.ComparisonKey(s.To.Path)))];
                break;
            case MoveCommit.SeriesRenamed when header.Value is null:
                // A rescan in between gave the file a new row at its new place and dropped the old one.
                var adopted = steps.Where(s => s.FileId is not null).GroupBy(s => s.FileId)
                    .Where(g => recorded.Contains(LibraryPaths.ComparisonKey(g.Last().To.Path)) &&
                                !recorded.Contains(LibraryPaths.ComparisonKey(g.First().From.Path)))
                    .Select(g => g.Key).ToHashSet();
                steps = [.. steps.Where(s => s.FileId is null || !adopted.Contains(s.FileId))];
                break;
        }

        if (!await UndoAsync(header.Commit, steps, roots, note, logger, ct))
        {
            return false;
        }

        if (header is { PreviousRootId: { } rootId, PreviousFolder: { } folder })
        {
            await db.Series.IgnoreQueryFilters().Where(s => s.Id == header.SeriesId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.RootFolderId, rootId).SetProperty(s => s.FolderName, folder), ct);
        }

        logger.LogWarning("An operation on the files of {Title} did not finish; put them back where they were", series.Title);
        return true;
    }

    private static async Task<bool> FinishAsync(MakiDbContext db, IReadOnlyList<Step> steps, Dictionary<int, string> roots, ILogger logger, CancellationToken ct)
    {
        foreach (var step in steps)
        {
            if (!await db.UpgradeHistory.IgnoreQueryFilters().AnyAsync(h => h.TrashPath == step.To.Path, ct) ||
                Resolve(step.From, roots) is not { } from || Resolve(step.To, roots) is not { } to)
            {
                continue;
            }

            if (!await OnlineAsync(FolderOf(step.From), roots, ct) || !await OnlineAsync(FolderOf(step.To), roots, ct))
            {
                return false;
            }

            if (UpgradeTrash.StampOf(from) is { } stamp && stamp.Length == step.Length && !File.Exists(to))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (!await UpgradeTrash.MoveIntoTrashAsync(from, to, logger, ct))
                {
                    return false;
                }
            }
            // A share that dropped after it was asked shows no file either.
            else if (!await OnlineAsync(FolderOf(step.From), roots, ct))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Takes the steps back, last first. A step that never ran is left. One that was taken back is marked, or a second
    /// run after another cut-off would take what an earlier step put back for a file still to be moved. A step that could
    /// not be taken back holds the ones before it that share a place with it. False when some could not.
    /// </summary>
    private static async Task<bool> UndoAsync(MoveCommit commit, IReadOnlyList<Step> steps, IReadOnlyDictionary<int, string> roots,
        FileStream? note, ILogger logger, CancellationToken ct)
    {
        var done = true;
        var online = new Dictionary<Place, bool>();
        var stuck = new StuckPlaces();
        var absent = new List<Step>();
        foreach (var step in steps.Reverse().Where(s => s.State != TakenBack))
        {
            if (Resolve(step.From, roots) is not { } from || Resolve(step.To, roots) is not { } to)
            {
                continue;
            }

            try
            {
                // Where a share is not mounted nothing is at either place, and a file put back would land under it.
                if (stuck.Holds(from) || stuck.Holds(to) || !await StillOnlineAsync(step.From) || !await StillOnlineAsync(step.To))
                {
                    stuck.Add(from, to);
                    done = false;
                    continue;
                }

                bool found;
                if (step.Folder)
                {
                    found = UndoFolder(step, from, to);
                }
                else
                {
                    found = UndoFile(step, from, to, logger);
                    if (commit == MoveCommit.SeriesInRoot && step.To.Root > 0)
                    {
                        // The move made these folders, and the next try refuses one that is there.
                        RemoveEmptyFolders(Path.GetDirectoryName(to), roots[step.To.Root]);
                    }
                }

                if (found)
                {
                    Mark(note, step, TakenBack, logger);
                }
                else
                {
                    absent.Add(step);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Could not move {To} back to {From}", to, from);
                stuck.Add(from, to);
                done = false;
            }
        }

        // Asked again: a share that dropped in between made its files look like moves that never ran.
        var answering = true;
        foreach (var place in online.Keys)
        {
            answering = answering && await OnlineAsync(place, roots, ct);
        }

        if (answering)
        {
            absent.ForEach(s => Mark(note, s, TakenBack, logger));
        }

        return done && answering;

        async Task<bool> StillOnlineAsync(Place place)
        {
            var key = FolderOf(place);
            return online.TryGetValue(key, out var known) ? known : online[key] = await OnlineAsync(key, roots, ct);
        }
    }

    /// <summary>False when there is nothing at either place.</summary>
    private static bool UndoFolder(Step step, string from, string to)
    {
        if (step.Copies)
        {
            return FolderMover.Undo(from, to, step.State == Landed);
        }

        // A rename that only changes the case goes through the other name, which nobody else uses.
        var halfway = SeriesRenameService.HalfwayName(to);
        if (!Directory.Exists(from))
        {
            var source = Directory.Exists(to) ? to : halfway;
            if (!Directory.Exists(source))
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(from)!);
            Directory.Move(source, from);
            return true;
        }

        if (Directory.Exists(halfway))
        {
            FolderMover.Merge(halfway, from);
        }

        if (LibraryPaths.IsSameDirectory(from, to))
        {
            SeriesRenameService.MovePath(to, from, Directory.Move);
        }
        else if (step.State == Landed && Directory.Exists(to))
        {
            FolderMover.Merge(to, from);
        }

        return true;
    }

    /// <summary>False when there is nothing at either place.</summary>
    private static bool UndoFile(Step step, string from, string to, ILogger logger)
    {
        var halfway = SeriesRenameService.HalfwayName(to);
        if (File.Exists(from))
        {
            if (File.Exists(halfway))
            {
                FolderMover.PlaceBeside(halfway, from);
            }

            if (SeriesRenameService.SamePathIgnoringCase(from, to) && File.Exists(to) && LibraryPaths.IsSameFile(from, to))
            {
                SeriesRenameService.MovePath(to, from, File.Move);
            }
            else if (step.From.Root != step.To.Root)
            {
                // What a copy to another volume leaves when it is cut off before the original goes.
                if (File.Exists(UpgradeTrash.StagedName(to)))
                {
                    ForceDelete.File(UpgradeTrash.StagedName(to));
                }

                if (UpgradeTrash.StampOf(to)?.Length == step.Length &&
                    FileIdentity.Compare(from, to) == FileSameness.Different && FolderMover.SameBytes(from, to))
                {
                    ForceDelete.File(to);
                }
            }

            return true;
        }

        var source = File.Exists(to) ? to : halfway;
        if (UpgradeTrash.StampOf(source) is not { } stamp)
        {
            return false;
        }

        if (step.Length is { } length && stamp.Length != length)
        {
            logger.LogWarning("Left {To} where it is: it is not the file that was moved there from {From}", source, from);
            return true;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(from)!);
        UpgradeTrash.PlaceFile(source, from);
        return true;
    }

    /// <summary>The places of steps that could not be taken back. Any place inside or around one of them has to wait.</summary>
    private sealed class StuckPlaces
    {
        private readonly HashSet<string> _places = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _above = new(StringComparer.OrdinalIgnoreCase);

        public void Add(params string[] places)
        {
            foreach (var place in places)
            {
                _places.Add(place);
                for (var up = Path.GetDirectoryName(place); up is not null && _above.Add(up); up = Path.GetDirectoryName(up))
                {
                }
            }
        }

        public bool Holds(string place)
        {
            if (_above.Contains(place))
            {
                return true;
            }

            for (var up = place; up is not null && _places.Count > 0; up = Path.GetDirectoryName(up))
            {
                if (_places.Contains(up))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static void RemoveEmptyFolders(string? folder, string root)
    {
        for (; folder is not null && !string.Equals(Path.GetFullPath(folder), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
                 StringComparison.OrdinalIgnoreCase) && RootFolderPathService.Under(folder, root);
             folder = Path.GetDirectoryName(folder))
        {
            if (Directory.Exists(folder))
            {
                if (Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    return;
                }

                Directory.Delete(folder);
            }
        }
    }

    private static string? Resolve(Place place, IReadOnlyDictionary<int, string> roots) =>
        place.Root == 0 ? place.Path : roots.TryGetValue(place.Root, out var root) ? LibraryPaths.Resolve(root, place.Path) : null;

    /// <summary>What has to answer before a file at <paramref name="place"/> can be called missing.</summary>
    private static Place FolderOf(Place place) =>
        place with { Path = place.Root == 0 ? Path.GetDirectoryName(place.Path) ?? place.Path : "" };

    private static async Task<bool> OnlineAsync(Place place, IReadOnlyDictionary<int, string> roots, CancellationToken ct)
    {
        if (place.Root == 0)
        {
            return await RootAvailability.IsOnlineAsync(place.Path, holdsFiles: false, ct);
        }

        // First, since it is the one question with a time limit: asking a share that hangs for its device never returns.
        var root = roots[place.Root];
        if (!await RootAvailability.IsOnlineAsync(root, holdsFiles: false, ct))
        {
            return false;
        }

        var mounted = IsMounted(root);
        if (place.Mounted == true && mounted == false)
        {
            // Whatever is listed now is in the folder the share is mounted over.
            return false;
        }

        // The last series may have moved out, and an empty folder is also what an unmounted share leaves.
        return mounted == place.Mounted || await RootAvailability.IsOnlineAsync(root, holdsFiles: true, ct);
    }

    /// <summary>Null when not even one step is whole.</summary>
    private static (Header Header, List<Step> Steps)? Read(string note)
    {
        byte[] bytes;
        using (var stream = new FileStream(note, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            bytes = copy.ToArray();
        }

        Header? header = null;
        var steps = new List<Step>();
        try
        {
            for (int start = 0, end; (end = Array.IndexOf(bytes, (byte)'\n', start)) >= 0; start = end + 1)
            {
                var line = bytes.AsSpan(start, end - start);
                if (header is null)
                {
                    header = JsonSerializer.Deserialize<Header>(line);
                    continue;
                }

                var state = (char)line[0];
                line[0] = (byte)Noted;
                if (JsonSerializer.Deserialize<Step>(line) is { } step)
                {
                    steps.Add(step with { Offset = start, State = state });
                }
            }
        }
        catch (JsonException)
        {
            // A power cut can leave garbage at the end.
        }

        return header is null || steps.Count == 0 ? null : (header, steps);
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
