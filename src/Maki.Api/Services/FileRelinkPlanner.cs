using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Core.Entities;
using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>How the planner decided a file contains a chapter, strongest first.</summary>
public enum RelinkConfidence
{
    /// <summary>The chapter marker is in the volume archive's page file names.</summary>
    PageMarkers,
    /// <summary>The chapter's provider volume falls inside the file name's volume range.</summary>
    VolumeRange,
    /// <summary>A single-chapter file whose name carries the number.</summary>
    FileName,
    /// <summary>Proportional guess for a finished series whose volume files cover every volume.</summary>
    Estimated,
    /// <summary>The chapter is on this file today and nothing in the file explains why.</summary>
    Existing,
}

/// <param name="ExcludedPaths">Files left exactly as they are: they neither gain nor lose chapters.</param>
/// <param name="PinnedChapterIds">Chapters that stay on whatever file backs them today.</param>
public record RelinkOptions(IReadOnlyList<string> ExcludedPaths, IReadOnlyList<int> PinnedChapterIds)
{
    public static readonly RelinkOptions None = new([], []);
}

public record RelinkChapterRef(int Id, string Label);

/// <param name="Confidence">Strongest confidence among the chapters the file ends up with, or null.</param>
/// <param name="Chapters">Chapter labels the file backs after the plan.</param>
/// <param name="Gains">Of those, chapters moving onto it.</param>
/// <param name="Loses">Chapters it backs today that move elsewhere.</param>
/// <param name="Superseded">Backs nothing after the plan and every chapter it could hold lives on another file.</param>
public record RelinkPlanFile(
    string RelativePath,
    string FileName,
    long Size,
    string? Label,
    bool IsVolume,
    bool Recognized,
    string? Confidence,
    List<string> Chapters,
    List<RelinkChapterRef> Gains,
    List<RelinkChapterRef> Loses,
    bool Superseded,
    bool Excluded);

/// <param name="State">
/// What happens to the chapter, for the map: movesToVolume, becomesReadable, unchanged, kept,
/// availableNotLinked (a file on disk could back it but is held back), missing.
/// </param>
/// <param name="ToLabel">Parsed label of the file it ends up on, when that changes.</param>
public record RelinkPlanChapter(int Id, string Label, decimal? Number, string State, string? ToLabel);

/// <summary>
/// A plan with a <see cref="Problem"/> holds nothing else: what could not be read is never planned as missing.
/// </summary>
public record RelinkPlan(
    int SeriesId,
    List<RelinkPlanFile> Files,
    List<RelinkPlanChapter> Chapters,
    int Moved,
    int SupersededCount,
    long SupersededBytes,
    int Unrecognized)
{
    /// <summary>Why there is no plan, or null when there is one.</summary>
    public RelinkProblem? Problem { get; init; }

    /// <summary>
    /// Folders the series has records in where no comic file is left. The library folder answered and the
    /// series' other folders were read, so their chapters do count as missing.
    /// </summary>
    public IReadOnlyList<string> EmptyFolders { get; init; } = [];
}

/// <param name="Reason">One of the constants here; the client words it.</param>
/// <param name="Folder">
/// The folder it is about, relative to the library folder, except for <see cref="LibraryOffline"/>: that
/// is the library folder's own path, which only an admin may see.
/// </param>
public record RelinkProblem(string Reason, string? Folder)
{
    public const string LibraryOffline = "libraryOffline";
    public const string FolderGone = "folderGone";
    public const string OutsideLibrary = "outsideLibrary";
    public const string Unreadable = "unreadable";
    public const string NoComics = "noComics";
}

/// <param name="Kept">Superseded files left on disk because another series' record still points at them.</param>
public record RelinkResult(int Moved, int Superseded, int Deleted, int Kept, int Failed, long FreedBytes)
{
    /// <summary>Set when the folders could not be read, and then nothing was changed.</summary>
    public RelinkProblem? Problem { get; init; }
}

/// <summary>
/// Rebuilds a series' chapter-to-file map from what is on disk, volumes first. The incremental
/// linker (<see cref="CbzLinkService"/>) hands each chapter to whichever file arrived first, so a
/// library holding both an omnibus and the single chapters it contains ends up split between the
/// two depending on adoption order. This planner ignores history: every chapter goes to the best
/// file that provably contains it, and a single-chapter file left backing nothing whose chapter
/// now sits on a volume is reported as superseded so its space can be reclaimed.
/// </summary>
public class FileRelinkPlanner(
    MakiDbContext db,
    ReaderArchiveCache archives,
    KavitaScanService kavitaScans,
    ChapterFileDeletion deletion,
    ILogger<FileRelinkPlanner> logger)
{
    private sealed class Candidate
    {
        public required string RelativePath { get; init; }
        public required string AbsolutePath { get; init; }
        public required long Size { get; init; }
        public required ParsedReleaseFile Parsed { get; init; }
        public ChapterFile? Record { get; set; }
        public bool Excluded { get; init; }
        /// <summary>Chapters this file contains and how sure we are, keyed by chapter id.</summary>
        public Dictionary<int, RelinkConfidence> Covers { get; } = [];
        public bool HasMarkers { get; set; }
        /// <summary>The markers list everything the volume holds; see <see cref="VolumeChapterScanner.ListsContents"/>.</summary>
        public bool ListsContents { get; set; }
        /// <summary>Chapters somebody marked a start for in this file.</summary>
        public IReadOnlyCollection<decimal> Marked => _marked ??=
            ChapterMarks.Parse(Record?.ChapterMarks)?.Starts.Select(s => s.Chapter).ToHashSet() ?? [];
        private HashSet<decimal>? _marked;
        /// <summary>Languages a single-chapter file may back; null for any.</summary>
        public HashSet<string>? Languages { get; set; }
        public int Span => Parsed.IsVolume ? (Parsed.VolumeEnd ?? Parsed.Volume!.Value) - Parsed.Volume!.Value : Parsed.NamedChapters.Count;
    }

    private sealed record Built(
        Series Series,
        List<Chapter> Chapters,
        List<ChapterFile> Records,
        List<Candidate> Candidates,
        Dictionary<int, Candidate?> Assignment,
        Dictionary<int, Candidate> CandidateByRecordId,
        HashSet<int> Pinned,
        IReadOnlyList<string> EmptyFolders);

    public async Task<RelinkPlan> PlanAsync(Series series, RelinkOptions options, CancellationToken ct = default)
    {
        var (built, problem) = await BuildAsync(series, options, ct);
        return built is null
            ? new RelinkPlan(series.Id, [], [], 0, 0, 0, 0) { Problem = problem }
            : ToPlan(built);
    }

    /// <param name="confirmedSuperseded">
    /// Superseded paths the caller previewed. The plan is recomputed from disk, so a file only goes
    /// when it is superseded now and was also shown as superseded to whoever confirmed the delete.
    /// </param>
    public async Task<RelinkResult> ApplyAsync(
        Series series, RelinkOptions options, bool deleteSuperseded, IReadOnlyCollection<string> confirmedSuperseded,
        CancellationToken ct = default)
    {
        var (built, problem) = await BuildAsync(series, options, ct);
        if (built is null)
        {
            return new RelinkResult(0, 0, 0, 0, 0, 0) { Problem = problem };
        }

        var plan = ToPlan(built);
        var rootPath = series.RootFolder!.Path;

        // Records first: a file adopted here needs an id before a chapter can point at it.
        foreach (var candidate in built.Candidates.Where(c => c.Record is null))
        {
            if (!built.Assignment.Values.Any(a => ReferenceEquals(a, candidate)))
            {
                continue;
            }

            candidate.Record = new ChapterFile
            {
                SeriesId = series.Id,
                RelativePath = candidate.RelativePath,
                Size = candidate.Size,
                SourceName = ChapterFile.RelinkSourceName,
                DateAdded = DateTime.UtcNow,
            };
            ChapterFileQualityService.StampTierOnly(candidate.Record, null, null);
            db.ChapterFiles.Add(candidate.Record);
        }

        await db.SaveChangesAsync(ct);

        var moved = 0;
        var touched = new HashSet<int>();
        foreach (var chapter in built.Chapters)
        {
            if (!built.Assignment.TryGetValue(chapter.Id, out var target) || target?.Record is null)
            {
                // Its file is on disk but does not hold it (another language's file, say).
                if (target is null && chapter.ChapterFileId is { } stale && built.CandidateByRecordId.ContainsKey(stale))
                {
                    chapter.ChapterFileId = null;
                    touched.Add(stale);
                    moved++;
                }

                continue;
            }

            if (chapter.ChapterFileId == target.Record.Id)
            {
                continue;
            }

            if (chapter.ChapterFileId is { } old)
            {
                touched.Add(old);
            }

            chapter.ChapterFileId = target.Record.Id;
            touched.Add(target.Record.Id);
            if (target.Parsed.VolumeEnd is null && target.Parsed.Volume is { } volume)
            {
                chapter.Volume ??= volume;
            }

            moved++;
        }

        // Links land before any file is deleted: a failure after this point leaves at worst an
        // orphaned record for a file that backs nothing, never a chapter pointing at a deleted file.
        await db.SaveChangesAsync(ct);

        var deleted = 0;
        var kept = 0;
        var failed = 0;
        long freed = 0;
        var confirmed = confirmedSuperseded.Select(LibraryPaths.ComparisonKey).ToHashSet(StringComparer.Ordinal);
        var supersededPaths = plan.Files
            .Where(f => f.Superseded && confirmed.Contains(LibraryPaths.ComparisonKey(f.RelativePath)))
            .Select(f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        void LetGo(ChapterFile? record)
        {
            if (record is not null)
            {
                archives.Invalidate(record.Id);
                db.ChapterFiles.Remove(record);
            }
        }

        var toDelete = new List<(string AbsolutePath, long Size, ChapterFile? Record, string RelativePath)>();
        if (deleteSuperseded)
        {
            var superseded = built.Candidates.Where(c => supersededPaths.Contains(c.RelativePath)).ToList();
            var leaving = superseded.Where(c => c.Record is not null).Select(c => c.Record!.Id).ToHashSet();
            var targets = await deletion.TargetsAsync(rootPath, superseded.Select(c => c.RelativePath), leaving, ct);
            foreach (var (candidate, target) in superseded.Zip(targets))
            {
                if (target.AbsolutePath is null)
                {
                    logger.LogWarning("Refusing to delete superseded {File}: resolves outside the root or through a linked folder",
                        candidate.RelativePath);
                    failed++;
                    continue;
                }

                if (target.Deletable)
                {
                    toDelete.Add((target.AbsolutePath, candidate.Size, candidate.Record, candidate.RelativePath));
                }
                else
                {
                    logger.LogInformation("Kept superseded {File} on disk: another record still points at it", target.AbsolutePath);
                    kept++;
                    LetGo(candidate.Record);
                }
            }
        }

        // To the recycle bin, like every other delete a user confirms: a superseded file can be the only
        // copy of a chapter the volume was wrongly taken to hold. Entries are saved before any file moves,
        // and a row goes only once its file is in the bin; a file the bin cannot take stays with its row.
        var refusal = toDelete.Count > 0 ? deletion.Bin.Refusal(rootPath, toDelete.Select(d => d.AbsolutePath)) : null;
        if (refusal is not null)
        {
            logger.LogWarning("Kept {Count} superseded file(s) of '{Title}' on disk: the recycle bin cannot take them ({Reason})",
                toDelete.Count, series.Title, refusal);
            failed += toDelete.Count;
            toDelete.Clear();
        }

        var binned = toDelete
            .Select(d => (d.Size, d.Record, Entry: deletion.Bin.Record(series, rootPath, d.RelativePath, d.AbsolutePath, d.Record, [],
                RecycleReason.DeleteFile)))
            .ToList();
        await db.SaveChangesAsync(ct);
        var stuck = new List<RecycleBinEntry>();
        foreach (var (size, record, entry) in binned)
        {
            if (await deletion.Bin.MoveInAsync(entry, CancellationToken.None))
            {
                freed += size;
                deleted++;
                LetGo(record);
            }
            else
            {
                stuck.Add(entry);
                failed++;
            }
        }

        await deletion.Bin.ForgetAsync(stuck);
        await db.SaveChangesAsync(CancellationToken.None);

        foreach (var id in touched)
        {
            archives.Invalidate(id);
        }

        if (moved > 0 || deleted > 0)
        {
            kavitaScans.QueueScan(Path.Combine(rootPath, series.FolderName), series.Id);
            logger.LogInformation(
                "Relinked '{Title}': {Moved} chapter link(s) moved, {Superseded} file(s) superseded, {Deleted} deleted",
                series.Title, moved, plan.SupersededCount, deleted);
        }

        return new RelinkResult(moved, plan.SupersededCount, deleted, kept, failed, freed);
    }

    private async Task<(Built? Built, RelinkProblem? Problem)> BuildAsync(
        Series series, RelinkOptions options, CancellationToken ct)
    {
        var excluded = options.ExcludedPaths.Select(LibraryPaths.ComparisonKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pinned = options.PinnedChapterIds.ToHashSet();
        var rootFolder = series.RootFolder ?? throw new InvalidOperationException("Series has no root folder loaded");
        var chapters = await db.Chapters.Where(c => c.SeriesId == series.Id).ToListAsync(ct);
        var records = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);
        var recordByKey = new Dictionary<string, ChapterFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            recordByKey.TryAdd(LibraryPaths.ComparisonKey(record.RelativePath), record);
        }

        // First, and with a limit of its own: a dropped share holds every call below instead of failing it.
        if (!await RootAvailability.IsOnlineAsync(rootFolder.Path, holdsFiles: records.Count > 0, ct))
        {
            return (null, new RelinkProblem(RelinkProblem.LibraryOffline, rootFolder.Path));
        }

        var candidates = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recordFolders = records.Select(r => LibraryPaths.TopFolder(r.RelativePath)).OfType<string>()
            .ToHashSet(LibraryPaths.FolderComparer);
        var emptyFolders = new List<string>();
        RelinkProblem? nothingFound = null;
        foreach (var folder in await SeriesFolders.ForAsync(db, series, ct))
        {
            var before = candidates.Count;
            var problem = Collect(folder);
            if (problem is not null)
            {
                logger.LogWarning("Relink of '{Title}': folder {Folder} is not usable ({Reason})", series.Title, problem.Folder, problem.Reason);
            }

            if (problem is { Reason: RelinkProblem.Unreadable } ||
                problem is { Reason: RelinkProblem.OutsideLibrary } && recordFolders.Contains(folder))
            {
                return (null, problem);
            }

            if (candidates.Count == before)
            {
                problem ??= new RelinkProblem(RelinkProblem.NoComics, folder);
                // A folder that should hold files says more than one that was never used.
                if (nothingFound is null || emptyFolders.Count == 0 && recordFolders.Contains(folder))
                {
                    nothingFound = problem;
                }

                if (recordFolders.Contains(folder))
                {
                    emptyFolders.Add(folder);
                }
            }
        }

        if (candidates.Count == 0)
        {
            return (null, nothingFound);
        }

        RelinkProblem? Collect(string folder)
        {
            if (LibraryPaths.ResolveNoLinks(rootFolder.Path, folder) is not { } seriesDir)
            {
                return new RelinkProblem(RelinkProblem.OutsideLibrary, folder);
            }

            string? unreadable = null;
            var listing = false;
            try
            {
                // Directory.Exists calls a folder it may not look at gone.
                if (!File.GetAttributes(seriesDir).HasFlag(FileAttributes.Directory))
                {
                    return new RelinkProblem(RelinkProblem.FolderGone, folder);
                }

                // From here a file that goes missing leaves the folder half read.
                listing = true;
                foreach (var file in LibraryPaths.EnumerateFilesNoLinks(
                                 seriesDir, child => !LibraryPaths.IsSystemFolder(child), (child, _) => unreadable ??= child)
                             .Where(ComicFile.IsComic).OrderBy(f => f, StringComparer.Ordinal))
                {
                    var relativePath = Path.Combine(folder, Path.GetRelativePath(seriesDir, file));
                    var key = LibraryPaths.ComparisonKey(relativePath);
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    var record = recordByKey.GetValueOrDefault(key);
                    candidates.Add(new Candidate
                    {
                        RelativePath = record?.RelativePath ?? relativePath,
                        AbsolutePath = file,
                        Size = new FileInfo(file).Length,
                        Parsed = ReleaseNameParser.ParseFileName(file),
                        Record = record,
                        Excluded = excluded.Contains(key),
                    });
                }
            }
            catch (Exception ex) when (!listing && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new RelinkProblem(RelinkProblem.FolderGone, folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new RelinkProblem(RelinkProblem.Unreadable, folder);
            }

            return unreadable is null
                ? null
                : new RelinkProblem(RelinkProblem.Unreadable, Path.Combine(folder, Path.GetRelativePath(seriesDir, unreadable)));
        }

        var estimator = CompletedSeriesEstimator(series, candidates);
        var seriesLanguages = ChapterFileLanguage.SeriesLanguages(chapters);
        foreach (var candidate in candidates)
        {
            Cover(candidate, chapters, estimator, seriesLanguages);
        }

        var candidateByRecordId = candidates
            .Where(c => c.Record is not null)
            .ToDictionary(c => c.Record!.Id);

        // What a file backs today is evidence too, on top of what its name and pages say, except on a
        // volume whose markers list its contents and leave the chapter out: older builds linked a
        // source's splits and specials there by range. A hand-made link still counts, as does a chapter
        // whose start somebody marked in the file.
        foreach (var chapter in chapters)
        {
            if (chapter.ChapterFileId is { } fileId && candidateByRecordId.TryGetValue(fileId, out var holder)
                && ChapterFileLanguage.Allows(holder.Languages, chapter)
                && (!holder.ListsContents || holder.Record is { SourceName: "Manual" } ||
                    (chapter.Number is { } number && holder.Marked.Contains(number))))
            {
                holder.Covers.TryAdd(chapter.Id, RelinkConfidence.Existing);
            }
        }

        var assignment = new Dictionary<int, Candidate?>();
        foreach (var chapter in chapters)
        {
            var current = chapter.ChapterFileId is { } id ? candidateByRecordId.GetValueOrDefault(id) : null;
            if (pinned.Contains(chapter.Id) || current is { Excluded: true })
            {
                if (current is not null)
                {
                    current.Covers.TryAdd(chapter.Id, RelinkConfidence.Existing);
                    assignment[chapter.Id] = current;
                }

                continue;
            }

            var best = candidates
                .Where(c => !c.Excluded && c.Covers.ContainsKey(chapter.Id))
                .OrderBy(c => Rank(c, c.Covers[chapter.Id]))
                .ThenBy(c => c.Span)
                // A tie keeps the file the chapter is on, so applying a plan twice changes nothing.
                .ThenBy(c => ReferenceEquals(c, current) ? 0 : 1)
                .ThenBy(c => c.RelativePath, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best is not null)
            {
                assignment[chapter.Id] = best;
            }
        }

        return (new Built(series, chapters, records, candidates, assignment, candidateByRecordId, pinned, emptyFolders), null);
    }

    private static int Rank(Candidate candidate, RelinkConfidence confidence) => confidence switch
    {
        RelinkConfidence.PageMarkers => 0,
        RelinkConfidence.VolumeRange when !candidate.HasMarkers => 1,
        RelinkConfidence.FileName => 2,
        RelinkConfidence.Existing when !candidate.Parsed.IsVolume => 2,
        // Neither the volume's pages nor its range name the chapter, so the link is most likely an
        // old proportional estimate: kept when nothing better exists, never proof.
        RelinkConfidence.Existing => 3,
        // Page markers that leave a chapter out are evidence the volume lacks it, so the range
        // then only claims a chapter no file names.
        RelinkConfidence.VolumeRange => 4,
        _ => 4,
    };

    private const int WeakestEvidenceRank = 2;

    private static bool IsEvidence(Candidate candidate, RelinkConfidence confidence) =>
        Rank(candidate, confidence) <= WeakestEvidenceRank;

    /// <summary>
    /// The language rows the candidate may back, or null for any. A hand-made link says which row the
    /// file is for; the name only speaks for unlinked files.
    /// </summary>
    private static HashSet<string>? LanguagesOf(
        Candidate candidate, List<Chapter> chapters, IReadOnlySet<string> seriesLanguages)
    {
        HashSet<string>? languages = null;
        if (candidate.Record is { SourceName: "Manual" } manual)
        {
            var linked = chapters.Where(c => c.ChapterFileId == manual.Id).Select(ChapterFileLanguage.Of)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (linked.Count > 0) languages = linked;
        }

        languages ??= ChapterFileLanguage.FromName(candidate.RelativePath, seriesLanguages);
        if (languages is { Count: 0 } && candidate.Record is { } record)
        {
            languages = chapters.Where(c => c.ChapterFileId == record.Id).Select(ChapterFileLanguage.Of)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return languages;
    }

    private static void Cover(
        Candidate candidate, List<Chapter> chapters, Func<Chapter, int?>? estimator, IReadOnlySet<string> seriesLanguages)
    {
        var parsed = candidate.Parsed;
        var languages = LanguagesOf(candidate, chapters, seriesLanguages);
        if (parsed.Chapters is not null)
        {
            CoverRange(candidate, chapters, languages);
            return;
        }

        if (parsed.IsChapter)
        {
            candidate.Languages = languages;
            foreach (var chapter in chapters.Where(c => c.Number == parsed.Number && ChapterFileLanguage.Allows(languages, c)))
            {
                candidate.Covers[chapter.Id] = RelinkConfidence.FileName;
            }

            return;
        }

        if (!parsed.IsVolume)
        {
            return;
        }

        languages = ChapterFileLanguage.ForVolume(languages);
        var start = parsed.Volume!.Value;
        var end = parsed.VolumeEnd ?? start;
        var markers = VolumeChapterScanner.ScanCbz(candidate.AbsolutePath).ToHashSet();
        candidate.HasMarkers = markers.Count > 0;
        // An English volume does not cover the Spanish row of the same chapter.
        var allowed = chapters.Where(c => ChapterFileLanguage.Allows(languages, c)).ToList();
        candidate.ListsContents = VolumeChapterScanner.ListsContents(markers,
            allowed.Where(c => c.Volume >= start && c.Volume <= end).Select(c => c.Number),
            allowed.Select(c => c.Number));
        foreach (var chapter in allowed)
        {
            if (chapter.Number is { } number && markers.Contains(number))
            {
                candidate.Covers[chapter.Id] = RelinkConfidence.PageMarkers;
            }
            else if (!candidate.ListsContents && chapter.Volume is { } volume && volume >= start && volume <= end)
            {
                candidate.Covers[chapter.Id] = RelinkConfidence.VolumeRange;
            }
            else if (markers.Count == 0 && estimator?.Invoke(chapter) is { } guessed && guessed >= start && guessed <= end)
            {
                candidate.Covers[chapter.Id] = RelinkConfidence.Estimated;
            }
        }
    }

    /// <summary>
    /// A name that gives a range of chapters ("c006-010 (v02)") holds those and no others. As in the linker, one
    /// that is a volume may take them off single files, and a chapter file only gets what nothing else backs.
    /// </summary>
    private static void CoverRange(Candidate candidate, List<Chapter> chapters, HashSet<string>? languages)
    {
        var parsed = candidate.Parsed;
        if (parsed.IsVolume)
        {
            languages = ChapterFileLanguage.ForVolume(languages);
        }
        else
        {
            candidate.Languages = languages;
        }

        var allowed = chapters.Where(c => ChapterFileLanguage.Allows(languages, c)).ToList();
        var markers = VolumeChapterScanner.ScanCbz(candidate.AbsolutePath).ToList();
        var held = parsed.Contents(markers, allowed.Select(c => c.Number)).ToHashSet();
        candidate.HasMarkers = markers.Count > 0;
        candidate.ListsContents = parsed.IsVolume;
        var confidence = !parsed.IsVolume ? RelinkConfidence.FileName
            : candidate.HasMarkers ? RelinkConfidence.PageMarkers
            : RelinkConfidence.VolumeRange;
        foreach (var chapter in allowed.Where(c => c.Number is { } number && held.Contains(number)))
        {
            candidate.Covers[chapter.Id] = confidence;
        }
    }

    /// <summary>
    /// Mirrors <c>CbzLinkService.EstimateCompletedVolumeLinksAsync</c>: when a finished series has
    /// a volume file for every volume the provider counts, each chapter is provably somewhere in
    /// them, and position in the run picks which. Null when the premise does not hold.
    /// </summary>
    private static Func<Chapter, int?>? CompletedSeriesEstimator(Series series, List<Candidate> candidates)
    {
        if (series.Status is not (SeriesStatus.Completed or SeriesStatus.Cancelled) ||
            series.TotalVolumes is not > 0 || series.TotalChapters is not > 0)
        {
            return null;
        }

        var covered = candidates
            .Where(c => c.Parsed.IsVolume && c.Parsed.Chapters is null)
            .SelectMany(c => Enumerable.Range(c.Parsed.Volume!.Value, (c.Parsed.VolumeEnd ?? c.Parsed.Volume!.Value) - c.Parsed.Volume!.Value + 1))
            .ToHashSet();
        var totalVolumes = series.TotalVolumes.Value;
        if (Enumerable.Range(1, totalVolumes).Any(v => !covered.Contains(v)))
        {
            return null;
        }

        var chaptersPerVolume = (decimal)series.TotalChapters.Value / totalVolumes;
        return chapter => chapter.Number is > 0
            ? Math.Clamp((int)Math.Ceiling(chapter.Number.Value / chaptersPerVolume), 1, totalVolumes)
            : null;
    }

    private static RelinkPlan ToPlan(Built built)
    {
        var chapterById = built.Chapters.ToDictionary(c => c.Id);
        var files = new List<RelinkPlanFile>();
        var moved = 0;

        foreach (var candidate in built.Candidates)
        {
            var after = built.Assignment
                .Where(a => ReferenceEquals(a.Value, candidate))
                .Select(a => chapterById[a.Key])
                .ToList();
            var before = candidate.Record is { } record
                ? built.Chapters.Where(c => c.ChapterFileId == record.Id).ToList()
                : [];
            var afterIds = after.Select(c => c.Id).ToHashSet();
            var beforeIds = before.Select(c => c.Id).ToHashSet();
            var gains = after.Where(c => !beforeIds.Contains(c.Id)).ToList();
            var loses = before.Where(c => !afterIds.Contains(c.Id)).ToList();
            moved += gains.Count;

            var superseded = !candidate.Excluded
                && candidate.Parsed.IsRecognized
                && after.Count == 0
                && IsSuperseded(candidate, built.Assignment);

            RelinkConfidence? confidence = after.Count == 0
                ? null
                : after.Select(c => candidate.Covers[c.Id]).MinBy(c => Rank(candidate, c));

            files.Add(new RelinkPlanFile(
                candidate.RelativePath,
                Path.GetFileName(candidate.RelativePath),
                candidate.Size,
                candidate.Parsed.Label,
                candidate.Parsed.IsVolume,
                candidate.Parsed.IsRecognized,
                confidence is { } c ? char.ToLowerInvariant(c.ToString()[0]) + c.ToString()[1..] : null,
                Labels(after),
                Refs(gains),
                Refs(loses),
                superseded,
                candidate.Excluded));
        }

        var pinned = built.Pinned;
        var chapterStates = built.Chapters
            .OrderBy(c => c.Number ?? decimal.MaxValue)
            .ThenBy(c => c.Id)
            .Select(c =>
            {
                var current = c.ChapterFileId is { } id ? built.CandidateByRecordId.GetValueOrDefault(id) : null;
                var target = built.Assignment.GetValueOrDefault(c.Id);
                var anyFile = built.Candidates.Any(k => k.Covers.ContainsKey(c.Id));
                string state;
                if (pinned.Contains(c.Id))
                {
                    state = "kept";
                }
                else if (target is not null && !ReferenceEquals(target, current))
                {
                    state = target.Parsed.IsVolume ? "movesToVolume" : "becomesReadable";
                }
                else if (target is not null)
                {
                    state = "unchanged";
                }
                else
                {
                    state = anyFile ? "availableNotLinked" : "missing";
                }

                var toLabel = target is not null && !ReferenceEquals(target, current) ? target.Parsed.Label : null;
                return new RelinkPlanChapter(c.Id, Label(c), c.Number, state, toLabel);
            })
            .ToList();

        var supersededFiles = files.Where(f => f.Superseded).ToList();
        return new RelinkPlan(
            built.Series.Id,
            files
                .OrderBy(f => f.Superseded ? 1 : 0)
                .ThenBy(f => f.IsVolume ? 0 : 1)
                .ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            chapterStates,
            moved,
            supersededFiles.Count,
            supersededFiles.Sum(f => f.Size),
            files.Count(f => !f.Recognized))
        {
            EmptyFolders = built.EmptyFolders,
        };
    }

    /// <summary>Safe to drop: its known contents all end up on files that provably hold them.</summary>
    private static bool IsSuperseded(Candidate candidate, Dictionary<int, Candidate?> assignment)
    {
        // Without page markers, a volume placed partly by a guess may hold chapters nobody knows about.
        if (candidate.Parsed.IsVolume && !candidate.HasMarkers &&
            candidate.Covers.Values.Any(c => c is RelinkConfidence.Estimated or RelinkConfidence.Existing))
        {
            return false;
        }

        var held = candidate.Covers.Where(c => IsEvidence(candidate, c.Value)).Select(c => c.Key).ToList();
        return held.Count > 0 && held.All(id =>
            assignment.GetValueOrDefault(id) is { } holder && IsEvidence(holder, holder.Covers[id]));
    }

    private static List<string> Labels(IEnumerable<Chapter> chapters) => chapters
        .OrderBy(c => c.Number ?? decimal.MaxValue)
        .Select(Label)
        .ToList();

    private static List<RelinkChapterRef> Refs(IEnumerable<Chapter> chapters) => chapters
        .OrderBy(c => c.Number ?? decimal.MaxValue)
        .Select(c => new RelinkChapterRef(c.Id, Label(c)))
        .ToList();

    private static string Label(Chapter c) =>
        c.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? c.Title ?? "?";
}

/// <summary>Which language rows a single-chapter file may back, shared by the linker and the relink planner.</summary>
public static partial class ChapterFileLanguage
{
    public static string Of(Chapter chapter) =>
        string.IsNullOrWhiteSpace(chapter.Language) ? FileNameBuilder.DefaultLanguage : chapter.Language;

    public static HashSet<string> SeriesLanguages(IEnumerable<Chapter> chapters) =>
        chapters.Select(Of).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a file speaking <paramref name="languages"/> (null: any) may back this chapter row.</summary>
    public static bool Allows(IReadOnlySet<string>? languages, Chapter chapter) =>
        languages is null || languages.Any(language => SourceLanguages.Same(language, Of(chapter)));

    /// <summary>
    /// <see cref="FromName"/> for a volume: a name that says nothing usable (untagged, in a series
    /// with several languages and none of them the default) links by range as it always did, rather
    /// than backing no chapter at all.
    /// </summary>
    public static HashSet<string>? ForVolume(HashSet<string>? languages) =>
        languages is { Count: 0 } ? null : languages;

    /// <summary>
    /// Follows <c>FileNameBuilder</c>: a <c>[es]</c> tag or a trailing <c>{Chapter Language}</c> code names
    /// the language, and an untagged file is the default language. Null means any language (the series
    /// has one), empty means the name says nothing usable.
    /// </summary>
    public static HashSet<string>? FromName(string path, IReadOnlySet<string> seriesLanguages)
    {
        if (seriesLanguages.Count <= 1)
        {
            return null;
        }

        var name = Path.GetFileNameWithoutExtension(path);
        var tagged = BracketTag().Matches(name)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(tag => HasLanguage(seriesLanguages, tag) || LanguageCode().IsMatch(tag))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (tagged.Count > 0)
        {
            return tagged;
        }

        var last = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (last is not null && HasLanguage(seriesLanguages, last))
        {
            return new HashSet<string>([last], StringComparer.OrdinalIgnoreCase);
        }

        return HasLanguage(seriesLanguages, FileNameBuilder.DefaultLanguage)
            ? new HashSet<string>([FileNameBuilder.DefaultLanguage], StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    // "zh" on an old row and "zh-Hans" in a file name are one language.
    private static bool HasLanguage(IReadOnlySet<string> seriesLanguages, string code) =>
        seriesLanguages.Contains(code) || seriesLanguages.Any(l => SourceLanguages.Same(l, code));

    [GeneratedRegex(@"\[([^\[\]]+)\]")]
    private static partial Regex BracketTag();

    // Lowercase like every code Maki writes, so a scene group tag such as [Oak] is not read as one.
    [GeneratedRegex(@"^[a-z]{2}(?:-[a-z0-9]{2,8})?$")]
    private static partial Regex LanguageCode();
}
