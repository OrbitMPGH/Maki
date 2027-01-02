using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maki.Api.Configuration;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Import;
using Maki.Core.Naming;
using Maki.Core.Inbox;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Quality;
using Maki.Core.Sources;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>What an import is allowed to do to files the library already has.</summary>
/// <summary>How an import puts a file in the series folder.</summary>
public enum ImportPlacement
{
    /// <summary>Hardlink when <c>download.usehardlinks</c> allows it, else copy. The original stays.</summary>
    LinkOrCopy,

    /// <summary>
    /// Rename into the series folder, or copy and then delete across volumes. Only a ready CBZ, zip
    /// or PDF moves; anything that has to be built is built beside its original, which stays.
    /// </summary>
    Move,
}

public enum TorrentImportMode
{
    /// <summary>
    /// Import everything and delete the files this download supersedes. A file is only deleted
    /// once every chapter that pointed at it points at an imported file instead.
    /// </summary>
    Replace,

    /// <summary>
    /// Import only what the library is missing: a downloaded file that brings no new chapter is
    /// left in the download folder, and no chapter is moved off the file backing it today.
    /// </summary>
    SkipExisting
}

/// <param name="RelativePath">The existing file's path, relative to the root folder.</param>
/// <param name="Chapters">Chapter numbers it backs today.</param>
public record ImportPlanExisting(int ChapterFileId, string RelativePath, long Size, IReadOnlyList<string> Chapters);

/// <param name="Label">"Vol.1", "Ch.24", or null when the name parses to neither.</param>
/// <param name="Chapters">Chapter numbers this file would cover.</param>
/// <param name="NewChapters">Of those, the ones no file backs today.</param>
/// <param name="Replaces">Files the library would stop using if this one is imported.</param>
/// <param name="UpgradeCount">For an upgrade download, covered chapters whose file this improves on.</param>
/// <param name="AlreadyMetCount">For an upgrade download, covered chapters whose file is already as good or protected.</param>
public record ImportPlanFile(
    string FileName,
    long Size,
    string? Label,
    IReadOnlyList<string> Chapters,
    IReadOnlyList<string> NewChapters,
    IReadOnlyList<ImportPlanExisting> Replaces,
    int UpgradeCount = 0,
    int AlreadyMetCount = 0);

/// <param name="HasFile">Every row with this label is backed by a file today.</param>
public record ImportPlanChapter(string Label, decimal? Number, bool HasFile);

/// <param name="Reason"><c>unmeasurable</c> or <c>fewer_pages</c>.</param>
public record VolumeGuardFailure(string File, string Reason);

/// <param name="Park">Leave it for the user: it would displace files, or the guard held it back.</param>
/// <param name="Guard">Set when the upgrade guard is why it parked; the item is already parked.</param>
/// <param name="SkipFiles">For an unattended upgrade import, the files to leave out.</param>
public record UnattendedDecision(bool Park, VolumeGuardFailure? Guard, IReadOnlySet<string>? SkipFiles);

public sealed record TakenChapter(int ChapterId, int? PreviousFileId);

/// <summary>
/// What a grouped <c>UpgradeHistory</c> row needs to rebuild the superseded file's row on revert.
/// Stored as <c>UpgradeHistory.DetailJson</c>.
/// </summary>
public sealed class VolumeReplacementDetail
{
    public string RelativePath { get; set; } = "";
    public List<int> ChapterIds { get; set; } = [];
    public int ReplacementFileId { get; set; }

    /// <summary>The file each of <see cref="ChapterIds"/> moved to, in the same order; a file split across two volumes names both.</summary>
    public List<int> ReplacementFileIds { get; set; } = [];

    public DateTime DateAdded { get; set; }

    /// <summary>
    /// Every chapter the group's imported files took, with the file it read from before (null when it
    /// had none). The same list sits on each row of a group, so losing one row loses nothing.
    /// </summary>
    public List<TakenChapter> TakenChapters { get; set; } = [];

    public int ReplacementFor(int index) =>
        index < ReplacementFileIds.Count && ReplacementFileIds[index] != 0 ? ReplacementFileIds[index] : ReplacementFileId;
    public bool Trusted { get; set; }

    /// <summary>The file's KOReader document ids, which go with its row, for the row a revert gives it back.</summary>
    public List<KoreaderDocumentIndexer.Carried> KoreaderDocuments { get; set; } = [];

    public string Serialize() => JsonSerializer.Serialize(this, Maki.Core.Quality.QualitySnapshot.Json);

    public static VolumeReplacementDetail? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<VolumeReplacementDetail>(json, Maki.Core.Quality.QualitySnapshot.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <param name="ErrorKey">
/// Catalogue key, set when the plan could not be built at all (download path gone, say). Never
/// English prose: this reaches the queue's stored, render-at-read-time error columns as well as a
/// request that wants it worded immediately, so the caller decides how and when to render it.
/// </param>
/// <param name="ErrorArgs">Placeholders for <paramref name="ErrorKey"/>, or null when it has none.</param>
public record TorrentImportPlan(
    int QueueItemId,
    int SeriesId,
    string SeriesTitle,
    string ReleaseName,
    IReadOnlyList<ImportPlanFile> Files,
    string? ErrorKey = null,
    object? ErrorArgs = null)
{
    /// <summary>Whether importing this download would take chapters off files the library has.</summary>
    public bool HasConflicts => Files.Any(f => f.Replaces.Count > 0);

    public int NewChapterCount => Files.SelectMany(f => f.NewChapters).Distinct().Count();

    public int ReplacedFileCount => Files.SelectMany(f => f.Replaces).Select(r => r.ChapterFileId).Distinct().Count();

    /// <summary>The item carries a <c>TorrentUpgradeInfo</c>.</summary>
    public bool IsUpgrade { get; init; }

    /// <summary>For an upgrade, the files whose chapters are all already at cutoff or protected.</summary>
    public IReadOnlyList<string> SuggestedSkips { get; init; } = [];

    /// <summary>
    /// The existing files this import may take chapters off, or null when any file may lose one but an
    /// older volume. For a proposal Maki approved itself, the files the download is at least as good as.
    /// </summary>
    [JsonIgnore]
    public IReadOnlySet<int>? DisplaceableFileIds { get; init; }

    /// <summary>Every chapter of the series in reading order, for the review's chapter map.</summary>
    public IReadOnlyList<ImportPlanChapter> Chapters { get; init; } = [];

    /// <summary>
    /// The scan <see cref="Files"/> was built from, kept so the guard and the import reuse it rather
    /// than opening every archive in the download again. Empty for a plan that could not be built.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<ComicSource> Sources { get; init; } = [];
}

/// <param name="Deleted">Superseded files moved to the trash, under <see cref="TorrentImportMode.Replace"/>.</param>
/// <param name="Skipped">Downloaded files left alone because they brought nothing new.</param>
/// <param name="Error">
/// Raw text Maki did not word: an exception message from reading somebody else's archive. Alone it is
/// the whole reason; beside an <see cref="ErrorKey"/> it is the detail shown after it, same split as
/// <c>DownloadQueueItem.ErrorKey</c>/<c>ErrorMessage</c>.
/// </param>
/// <param name="ErrorKey">Catalogue key for a failure Maki worded, or null. See <see cref="Error"/>.</param>
/// <param name="ErrorArgs">Placeholders for <paramref name="ErrorKey"/>, or null when it has none.</param>
/// <param name="PlacedFresh">
/// Every imported file was hardlinked or copied into the library by this import, none adopted from a
/// file already at its name. Only then is deleting the download known to leave the library whole.
/// </param>
public record TorrentImportOutcome(
    bool Applied, string? Error, int Imported, int Linked, int Unrecognized, int Deleted, int Skipped,
    IReadOnlyList<string> ImportedPaths, string? ErrorKey = null, object? ErrorArgs = null, Guid? HistoryGroupId = null,
    bool PlacedFresh = false);

/// <summary>
/// Imports the comics of a finished torrent or direct release into a series folder, and works out first whether
/// doing so would displace files the library already has.
/// <para>
/// Split out of <c>CompletedDownloadJob</c> because the same import has to run from two places
/// that know very different amounts: the job, which imports on its own when nothing is at stake,
/// and the queue endpoint, where someone has looked at the plan and said what should happen to the
/// existing files. Keeping one implementation is what stops the unattended path and the reviewed
/// path drifting into two sets of rules about deleting a user's library.
/// </para>
/// </summary>
public class TorrentImportService(
    MakiDbContext db,
    ReleaseService releaseService,
    TorrentClientRegistry torrentClients,
    CbzLinkService cbzLinkService,
    SeriesRenameService seriesRenameService,
    ReaderArchiveCache archives,
    IAppSettings settings,
    UpgradeEvaluationService evaluation,
    InboxService inbox,
    ILogger<TorrentImportService> logger,
    TorrentPollState? pollState = null,
    AppPaths? paths = null)
{
    public const int GuardSamplePages = 6;

    // Queue ids a request is importing right now (QueueController.Import). The poll job skips those,
    // and treats any other row reading Importing as one whose request died with the process.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> ManualImports = new();

    public static bool TryBeginManualImport(int queueItemId) => ManualImports.TryAdd(queueItemId, 0);

    public static void EndManualImport(int queueItemId) => ManualImports.TryRemove(queueItemId, out _);

    public static bool IsManualImportRunning(int queueItemId) => ManualImports.ContainsKey(queueItemId);

    // Queue ids CompletedDownloadJob is planning or importing. The row only reads Importing once the job
    // claims it, right before the files move, so the delete guards read this as well as the row.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> AutomaticImports = new();

    public static void BeginAutomaticImport(int queueItemId) => AutomaticImports.TryAdd(queueItemId, 0);

    public static void EndAutomaticImport(int queueItemId) => AutomaticImports.TryRemove(queueItemId, out _);

    public static int[] AutomaticImportIds() => AutomaticImports.Keys.ToArray();

    public static bool IsAutomaticImportRunning(int queueItemId) => AutomaticImports.ContainsKey(queueItemId);

    // Every claim of a torrent row to Importing, and every "no import holds this Importing row" check together
    // with the write that settles the row, run under this one gate. Between a check and its write an import
    // could otherwise end, a new one register and claim the row again, and lose it to the write.
    private static readonly SemaphoreSlim ImportGate = new(1, 1);

    /// <summary>Runs <paramref name="action"/> under the gate shared by import claims and orphan checks.</summary>
    public static async Task<T> UnderImportGateAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await ImportGate.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            ImportGate.Release();
        }
    }

    /// <summary>Whether a request or the poll job is importing this queue row right now.</summary>
    public static bool IsImportRunning(int queueItemId) =>
        IsManualImportRunning(queueItemId) || IsAutomaticImportRunning(queueItemId);

    /// <summary>The series was deleted or moved between planning and taking its lock.</summary>
    public const string SeriesChangedKey = "error.torrentImport.seriesChanged";

    /// <summary>The series was archived between planning and taking its lock; the row fails with this.</summary>
    public const string SeriesArchivedKey = "error.series.archived";

    /// <summary>
    /// The queue row was cancelled, completed or deleted before the lock was taken, so whoever did that
    /// settled it and the caller writes nothing over it.
    /// </summary>
    public const string NoLongerImportingKey = "error.queue.notAwaitingImport";

    /// <summary>
    /// Where the download client put this item's data, as Maki sees it. The client's answer wins while
    /// it lists the torrent; once it doesn't (removed there, or the client is down), the path recorded
    /// when the download finished, even if that is gone too, so the plan can name it. Null when the
    /// torrent was never seen finished and the client no longer has it. A direct release is wherever Maki
    /// staged it. Null too when the torrent shares its folder with other downloads and the client did not say which
    /// files are its own; when it did, they are put on <paramref name="item"/> for the plan.
    /// </summary>
    public async Task<string?> ResolveContentPathAsync(DownloadQueueItem item, CancellationToken ct)
    {
        var info = ReleaseInfoOf(item);
        if (info?.Direct is { } direct)
        {
            return paths is null ? null : DirectStaging.FileOf(paths, item.Id, direct.Path);
        }

        if (info?.TorrentHash is not { } hash)
        {
            return null;
        }

        var pathMap = await releaseService.GetClientPathMapAsync(ct);
        var reported = info.ContentPath;
        if (await ListedTorrentAsync(hash, ct) is { } listed)
        {
            reported = listed.Torrent.ContentPath;
            if (listed.Torrent.SharesFolder && listed.Files is null)
            {
                return null;
            }

            if (listed.Torrent.SharesFolder || info.ContentFiles is not null)
            {
                item.ReleaseInfoJson = JsonSerializer.Serialize(info with { ContentPath = reported, ContentFiles = listed.Files });
            }
        }

        return reported is null ? null : PathRemapper.Map(reported, pathMap.From, pathMap.To);
    }

    /// <summary>The torrent as the client lists it now, with its files when it <see cref="ClientTorrent.SharesFolder"/>.</summary>
    private async Task<(ClientTorrent Torrent, IReadOnlyList<string>? Files)?> ListedTorrentAsync(string hash, CancellationToken ct)
    {
        try
        {
            var client = await releaseService.GetClientSettingsAsync(ct);
            var driver = torrentClients.For(client.Kind);
            var torrent = (await driver.ListAsync(client, ct))
                .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
            if (torrent is null)
            {
                return null;
            }

            return (torrent, torrent.SharesFolder ? await FilesOfAsync(driver, client, torrent, logger, ct) : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Not configured or not answering. TorrentClientException is an InvalidOperationException.
            return null;
        }
    }

    /// <summary>
    /// The files of a torrent lying loose in a folder with other downloads. Null when the client did not say: nothing
    /// may be imported then, since the folder alone would bring in every other download's comics.
    /// </summary>
    public static async Task<IReadOnlyList<string>?> FilesOfAsync(
        ITorrentClient driver, TorrentClientSettings client, ClientTorrent torrent, ILogger logger, CancellationToken ct)
    {
        try
        {
            var files = await driver.ListFilesAsync(client, torrent.Hash, ct);
            return files is { Count: > 0 } ? files : null;
        }
        catch (TorrentClientException ex)
        {
            logger.LogWarning(ex, "Could not list the files of '{Title}', which shares its folder with other downloads", torrent.Name);
            return null;
        }
    }

    /// <summary>
    /// What importing this download would do: which chapters each file covers, which of those the
    /// library is missing, and which existing files would be left backing nothing.
    /// </summary>
    public async Task<TorrentImportPlan> PlanAsync(
        DownloadQueueItem item, Series series, string? contentPath, CancellationToken ct)
    {
        var releaseName = ReleaseInfoOf(item)?.Title ?? item.Title ?? "Release";
        if (contentPath is null)
        {
            return Empty("error.torrentImport.notInClient");
        }

        if (!Directory.Exists(contentPath) && !File.Exists(contentPath))
        {
            return Empty("error.torrentImport.pathNotAccessible", new { path = contentPath });
        }

        var listed = ReleaseInfoOf(item)?.ContentFiles;
        var sources = ScanSplittingPacks(contentPath, releaseName, listed);
        if (sources.Count == 0)
        {
            // Naming what was actually there: "no comics found" on its own reads exactly like a
            // download that arrived empty, and the two want completely different things done.
            var census = ComicSourceScanner.Census(contentPath, listed);
            return census.Count == 0
                ? Empty("error.torrentImport.noComicsEmpty")
                : Empty("error.torrentImport.noComicsOfType",
                    new { census = string.Join(", ", census.Select(c => $"{c.Count} {c.Extension}")) });
        }

        var upgradeInfo = TorrentUpgradeInfo.Parse(item.UpgradeInfoJson);
        var importLanguage = LanguageOf(item, upgradeInfo);
        var chapters = (await db.Chapters
            .Where(c => c.SeriesId == series.Id)
            .ToListAsync(ct))
            .Where(c => importLanguage is null || SourceLanguages.Same(ChapterFileLanguage.Of(c), importLanguage))
            .OrderBy(c => c.Number ?? decimal.MaxValue)
            .ToList();
        var existingFiles = await db.ChapterFiles
            .Where(f => f.SeriesId == series.Id)
            .ToListAsync(ct);

        var additive = ReleaseInfoOf(item)?.RequestedChapterIds is not null;
        var isUpgrade = upgradeInfo is not null;
        var evaluator = isUpgrade ? await evaluation.ForSeriesAsync(series.Id, ct) : null;
        var releaseInfo = ReleaseInfoOf(item);
        var titleGroup = ReleaseTitleParser.Parse(releaseName).Group;
        var suggestedSkips = new List<string>();

        QualityScore CandidateFor(ParsedReleaseFile parsed) => evaluator!.Score(TorrentUpgradeRules.Candidate(
            releaseName, ProvenanceOf(releaseInfo), titleGroup, parsed.IsVolume));

        // An upgrade's verdict may name volume files, and the linker takes chapters off exactly those. A
        // proposal Maki approved itself names them here, from the files that arrived: every file this
        // download is at least as good as, except files of chapters upgrades.unreadOnly keeps as they are,
        // as the verdict of a grab would. Null lets the linker take any chapter but an older volume's.
        // A grab's verdict was taken when it was grabbed, which can be days ago: a file protected since is no
        // longer the grab's to replace. Nor, for a grab the search made on its own, is one whose chapters
        // everyone has read since under upgrades.unreadOnly; a release somebody grabbed on purpose still is.
        var automaticGrab = upgradeInfo is { AutoApproved: true } ||
                            (upgradeInfo is { ProposalId: null } && item.QueuedByUserId is null);
        var heldBack = automaticGrab
            ? await UpgradeReadChapters.HeldBackAsync(db, settings, series.Id, ct)
            : [];
        IReadOnlySet<int>? displaceable = upgradeInfo is { AutoApproved: true }
            ? AtLeastAsGoodFiles()
            : upgradeInfo is { ReplacedFileIds.Count: > 0 } ? StillReplaceable(upgradeInfo.ReplacedFileIds) : null;
        var volumeFileIds = existingFiles
            .Where(f => displaceable?.Contains(f.Id) != true && ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume)
            .Select(f => f.Id)
            .ToHashSet();

        var files = new List<ImportPlanFile>();
        foreach (var source in sources.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var parsed = ReleaseNameParser.ParseFileName(source.Name);
            var covered = ChaptersCoveredBy(chapters, parsed, source.Pages, volumeFileIds, source.Name);
            if (additive)
            {
                // Taken for the chapters nobody has. One whose file was removed on purpose stays removed.
                covered.RemoveAll(Chapter.IsRemoved);
                if (!covered.Any(Chapter.IsMissing))
                {
                    suggestedSkips.Add(source.Name);
                }
            }

            var upgradeCount = 0;
            var alreadyMetCount = 0;
            if (evaluator is not null)
            {
                var candidate = CandidateFor(parsed);
                var states = covered
                    .Select(c => TorrentUpgradeRules.StateOf(evaluator, c,
                        existingFiles.FirstOrDefault(f => f.Id == c.ChapterFileId), candidate))
                    .ToList();
                upgradeCount = states.Count(s => s == ChapterSpanState.Upgrade);
                alreadyMetCount = states.Count(s => s == ChapterSpanState.AlreadyMet);
                if (upgradeInfo is not { AutoApproved: true } &&
                    states.Count > 0 && states.All(s => s == ChapterSpanState.AlreadyMet))
                {
                    suggestedSkips.Add(source.Name);
                }
            }

            // Maki's own approval leaves out only a file that brings nothing: every chapter it covers
            // keeps a file this download is no match for.
            if (upgradeInfo is { AutoApproved: true } && covered.Count > 0 &&
                covered.All(c => c.ChapterFileId is { } fileId && displaceable?.Contains(fileId) != true))
            {
                suggestedSkips.Add(source.Name);
            }

            // With a displaceable set the linker leaves every other file its chapters, so only those count.
            var replaces = covered
                .Where(c => c.ChapterFileId is { } fileId && (displaceable is null || displaceable.Contains(fileId)))
                .GroupBy(c => c.ChapterFileId!.Value)
                .Select(g =>
                {
                    var existing = existingFiles.FirstOrDefault(f => f.Id == g.Key);
                    return new ImportPlanExisting(
                        g.Key,
                        existing?.RelativePath ?? "(unknown)",
                        existing?.Size ?? 0,
                        // Every chapter on that file, not just the ones this download covers:
                        // what matters to the reader is what they lose, not what we asked about.
                        chapters.Where(c => c.ChapterFileId == g.Key).Select(Label).ToList());
                })
                .ToList();

            files.Add(new ImportPlanFile(
                source.Name,
                source.Size,
                parsed.Label,
                covered.Select(Label).ToList(),
                covered.Where(c => c.ChapterFileId == null).Select(Label).ToList(),
                replaces,
                upgradeCount,
                alreadyMetCount));
        }

        return new TorrentImportPlan(item.Id, series.Id, series.Title, releaseName, files)
        {
            IsUpgrade = isUpgrade,
            SuggestedSkips = suggestedSkips,
            DisplaceableFileIds = displaceable,
            Chapters = chapters
                .GroupBy(Label)
                .Select(g => new ImportPlanChapter(g.Key, g.First().Number, g.All(c => c.ChapterFileId != null)))
                .OrderBy(c => c.Number ?? decimal.MaxValue)
                .ToList(),
            Sources = sources
        };

        TorrentImportPlan Empty(string errorKey, object? args = null) =>
            new(item.Id, series.Id, series.Title, releaseName, [], errorKey, args);

        // Per existing file: this download is at least as good for every chapter of it that it covers.
        // Without a profile nothing can be compared, so every file keeps its chapters.
        HashSet<int> StillReplaceable(IEnumerable<int> fileIds)
        {
            var byId = existingFiles.ToDictionary(f => f.Id);
            return fileIds
                .Where(id => byId.TryGetValue(id, out var file) && !file.Trusted &&
                             !chapters.Any(c => c.ChapterFileId == id && heldBack.Contains(c.Id)))
                .ToHashSet();
        }

        HashSet<int> AtLeastAsGoodFiles()
        {
            if (evaluator is null)
            {
                return [];
            }

            var byId = existingFiles.ToDictionary(f => f.Id);
            var verdicts = new Dictionary<int, bool>();
            foreach (var source in sources)
            {
                var parsed = ReleaseNameParser.ParseFileName(source.Name);
                var candidate = CandidateFor(parsed);
                foreach (var chapter in ChaptersCoveredBy(chapters, parsed, source.Pages, fileName: source.Name))
                {
                    if (chapter.ChapterFileId is { } fileId && byId.TryGetValue(fileId, out var file))
                    {
                        verdicts[fileId] = verdicts.GetValueOrDefault(fileId, true) && !heldBack.Contains(chapter.Id) &&
                                           TorrentUpgradeRules.AtLeastAsGood(evaluator, chapter, file, candidate);
                    }
                }
            }

            return [.. verdicts.Where(v => v.Value).Select(v => v.Key)];
        }
    }

    /// <summary>
    /// Places the download's files in the series folder, links them, names them, and under
    /// <see cref="TorrentImportMode.Replace"/> deletes the files left backing nothing.
    /// </summary>
    /// <param name="plan">
    /// A plan the caller already built for this same item and content path, reused rather than
    /// rebuilt. <see cref="PlanAsync"/> opens and scans the page names of every volume archive in
    /// the download, so a caller that planned in order to decide whether to call this at all would
    /// otherwise pay for that walk twice. Null plans here.
    /// </param>
    /// <param name="skipFiles">Downloaded file names to leave out entirely, whatever the mode.</param>
    /// <param name="placement">Move only for a manual or drop-folder import; a torrent keeps seeding.</param>
    /// <param name="sourceName">The imported rows' <c>ChapterFile.SourceName</c>; null names the indexer.</param>
    public async Task<TorrentImportOutcome> ImportAsync(
        DownloadQueueItem item, Series series, string? contentPath, TorrentImportMode mode,
        CancellationToken ct, TorrentImportPlan? plan = null, IReadOnlySet<string>? skipFiles = null,
        ImportPlacement placement = ImportPlacement.LinkOrCopy, string? sourceName = null)
    {
        plan ??= await PlanAsync(item, series, contentPath, ct);
        if (plan.ErrorKey is not null)
        {
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, 0, [], plan.ErrorKey, plan.ErrorArgs);
        }

        var rootFolder = series.RootFolder
            ?? await db.RootFolders.FirstOrDefaultAsync(r => r.Id == series.RootFolderId, ct);
        if (rootFolder is null)
        {
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, 0, [], "error.torrentImport.noRootFolder");
        }

        var wanted = (mode == TorrentImportMode.Replace
                ? plan.Files
                // Nothing new and something to lose: the file is exactly what the library already has.
                : plan.Files.Where(f => f.Replaces.Count == 0 || f.NewChapters.Count > 0))
            .Where(f => skipFiles is null || !skipFiles.Contains(f.FileName))
            .ToList();
        var skipped = plan.Files.Count - wanted.Count;
        if (wanted.Count == 0)
        {
            if (TorrentUpgradeInfo.Parse(item.UpgradeInfoJson) is { } nothingImported)
            {
                nothingImported.Outcome = TorrentUpgradeOutcomes.Applied;
                nothingImported.HistoryGroupId = null;
                item.UpgradeInfoJson = nothingImported.Serialize();
            }

            return new TorrentImportOutcome(true, null, 0, 0, 0, 0, skipped, []);
        }

        // Safe to key on the name: the scan already returns one comic per name, which is the same
        // set PlanAsync named its rows after.
        var byName = SourcesOf(plan, contentPath!, item).ToDictionary(s => s.Name, s => s, StringComparer.Ordinal);
        var sourceFiles = wanted
            .Select(f => byName.GetValueOrDefault(f.FileName))
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList();

        // Never a move: the client keeps seeding from where it downloaded. A hardlink gives the
        // library its own name for the same bytes; the copy is the fallback when the two folders
        // can't share an inode (different volumes, a share, a filesystem without hardlinks).
        var seriesDir = Path.Combine(rootFolder.Path, series.FolderName);
        // A direct release's staged file is deleted once it is imported, so a hardlink would only keep the
        // library's copy from being tidied like Maki's other downloads.
        var direct = ReleaseInfoOf(item)?.Direct;
        var useHardlinks = direct is null && await settings.GetAsync(SettingKeys.DownloadUseHardlinks, ct) != "false";
        var writeComicInfoSetting = await settings.GetAsync(SettingKeys.LibraryWriteComicInfo, ct) != "false";

        // From the first file placed through the trash moves: a plain copy lands at its final name, so
        // a rescan running beside it would adopt a half-written archive. Released before the inbox row.
        using var seriesLock = await SeriesLocks.SeriesAsync(series.Id, ct);

        // Everything above was read without the lock. A delete that ran meanwhile would get its
        // folder recreated and filled with files no row can own.
        var current = await db.Series.IgnoreQueryFilters()
            .Where(s => s.Id == series.Id)
            .Select(s => new { s.FolderName, s.RootFolderId, s.ArchivedAt })
            .FirstOrDefaultAsync(ct);
        if (current is null || current.FolderName != series.FolderName || current.RootFolderId != series.RootFolderId)
        {
            logger.LogWarning("Not importing '{Title}': series {SeriesId} was deleted or moved while it was planned",
                item.Title, series.Id);
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, skipped, [], SeriesChangedKey);
        }

        // Both queue callers claim the row as Importing first, and nothing may settle it after that; this
        // catches what got past them. A manual import's row is unsaved (Id 0). Asked before the archive,
        // which cancels the series' rows in the transaction that archives it: that Cancelled stands.
        if (item.Id > 0 && await db.DownloadQueue.IgnoreQueryFilters()
                .Where(q => q.Id == item.Id)
                .Select(q => (QueueStatus?)q.Status)
                .FirstOrDefaultAsync(ct) is null or QueueStatus.Cancelled or QueueStatus.Completed)
        {
            logger.LogWarning("Not importing '{Title}': queue item {Id} was settled while it was planned", item.Title, item.Id);
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, skipped, [], NoLongerImportingKey);
        }

        // The archive's in-flight check can run before this import registers, and then this waited on
        // the lock the archive held.
        if (current.ArchivedAt is not null)
        {
            logger.LogWarning("Not importing '{Title}': series {SeriesId} was archived while it was planned",
                item.Title, series.Id);
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, skipped, [], SeriesArchivedKey);
        }

        if (!await RootFolders.IsOnlineAsync(db, rootFolder, ct))
        {
            logger.LogWarning("Not importing '{Title}': root folder {Path} is not available", item.Title, rootFolder.Path);
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, skipped, [], ChapterDownloadProcessor.RootFolderUnavailableKey);
        }

        Directory.CreateDirectory(seriesDir);

        // Which file each chapter reads from before anything is linked, so the files this import
        // actually supersedes can be told apart from ones that were already spare.
        var backedBefore = await db.Chapters
            .Where(c => c.SeriesId == series.Id && c.ChapterFileId != null)
            .Select(c => new BackedChapter(c.Id, c.Number, c.Language, c.ChapterFileId!.Value))
            .ToListAsync(ct);
        var noteReplaced = paths is not null && mode == TorrentImportMode.Replace && item.Id > 0 && backedBefore.Count > 0;
        var (historyGroup, replacedByTry) = noteReplaced ? KeepReplaced(fresh: false) : (Guid.NewGuid(), []);
        if (noteReplaced && await db.UpgradeHistory.AnyAsync(h => h.GroupId == historyGroup && h.RevertedAtUtc != null, ct))
        {
            // The user undid what an earlier try replaced, and a group is reverted only once.
            (historyGroup, replacedByTry) = KeepReplaced(fresh: true);
        }

        (Guid, Dictionary<int, int>) KeepReplaced(bool fresh) => ReplacedFilesNote.Keep(
            paths!, item.Id, series.Id, item.QueuedAt, backedBefore.ToDictionary(b => b.ChapterId, b => b.FileId), fresh);

        using var journal = MoveJournal.Begin(paths, MoveCommit.FileRecorded, series.Id, [rootFolder], logger);
        var earlier = direct is null ? null : await EarlierTryAsync(item, series, ct);
        var converted = (await db.ChapterFiles.AsNoTracking()
                .Where(f => f.SeriesId == series.Id && f.OriginalImageFormat != null)
                .Select(f => f.RelativePath)
                .ToListAsync(ct))
            .Select(p => Path.GetFileName(LibraryPaths.ComparisonKey(p)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var placed = new List<string>();
        var imported = new List<string>();
        var hardlinked = 0;
        var freshCopies = 0;
        bool? linkFallback = null;
        foreach (var source in sourceFiles)
        {
            var target = Path.Combine(seriesDir, FileNameSanitizer.Fit(source.Name, FileNameSanitizer.LongestName));
            if (direct is not null)
            {
                target = FreeName(target, source, earlier!);
            }
            else
            {
                // Another comic under the same name ("001.cbz"): keeping the one there and reporting this one
                // as imported lost it.
                target = FreeName(target, source, NoNames, converted);
            }

            if (!File.Exists(target))
            {
                placed.Add(target);
                try
                {
                    // A CBZ or a zip under another name is placed as it is and can still be
                    // hardlinked; a RAR or a folder of loose pages is built into a new archive,
                    // which is a fresh copy however the setting reads.
                    if (placement == ImportPlacement.Move && source is { IsReadyToPlace: true, Entry: null })
                    {
                        ComicSourceConverter.RefuseLocked(source);
                        linkFallback ??= UpgradeTrash.HardlinksHoldUpCached(rootFolder.Path, logger);
                        journal.Moving(source.Path, target);
                        MoveInto(source.Path, target, linkFallback.Value);
                        freshCopies++;
                    }
                    else if (ComicSourceConverter.Materialize(source, target, useHardlinks, ct)
                        == FilePlacement.Hardlinked)
                    {
                        hardlinked++;
                    }
                    else
                    {
                        freshCopies++;
                    }
                }
                catch (OperationCanceledException)
                {
                    await journal.PutBackAsync();
                    if (direct is not null)
                    {
                        await DiscardUnrecordedAsync(series.Id, rootFolder.Path, placed);
                    }

                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Deliberately every exception: reading somebody else's archive is the part of
                    // an import most likely to throw something unforeseen, and a named file in the
                    // outcome beats an unhandled failure inside the completed-download job.
                    if (ex is IOException or UnauthorizedAccessException) HealthWriteProbe.Shared.Expire();
                    await journal.PutBackAsync();
                    if (direct is not null)
                    {
                        await DiscardUnrecordedAsync(series.Id, rootFolder.Path, placed);
                    }

                    return new TorrentImportOutcome(
                        false, ex.Message, 0, 0, 0, 0, skipped, [], "error.torrentImport.copyFailed",
                        new { file = source.Name });
                }
            }

            imported.Add(target);
        }

        var upgrade = TorrentUpgradeInfo.Parse(item.UpgradeInfoJson);

        // Honor the global "don't modify my files" setting for adopted torrent files. Chapters Maki
        // downloads itself still get ComicInfo — those CBZs are built by Maki, not existing files.
        //
        // Only a file this import copied byte-for-byte is rewritten at all. Standardizing ComicInfo
        // builds a new archive and swaps it over the library's name: the seeded data survives, but
        // the sharing does not, so a hardlinked import would silently turn into the second full copy
        // hardlinking exists to avoid. Kavita grouping is what the space saving costs, and turning
        // hardlinks off is how a user picks the other side of that. A file already in the folder is
        // skipped for the same reason — it may be a hardlink from an earlier run, and whatever
        // imported it already decided about its ComicInfo.
        var writeComicInfo = writeComicInfoSetting && freshCopies == imported.Count;
        int linked, unrecognized;
        var deleted = 0;
        Guid? groupId = null;

        // Before any archive is rewritten: only backedBefore knows which files were replaced, and once the
        // links are saved a second try can't work it out again.
        async Task SettleReplacedAsync()
        {
            var importedRows = await ImportedRowsAsync(series, imported, CancellationToken.None);
            var hash = ReleaseInfoOf(item)?.TorrentHash;
            foreach (var row in importedRows)
            {
                if (hash is not null)
                {
                    row.ReleaseHash = hash;
                }

                archives.Invalidate(row.Id);
            }

            await db.SaveChangesAsync(CancellationToken.None);
            if (mode == TorrentImportMode.Replace)
            {
                var importedIds = importedRows.Select(r => r.Id).ToHashSet();
                // A chapter already on one of these files was linked by a try that was cut off before the trash.
                var before = backedBefore
                    .Select(b => importedIds.Contains(b.FileId) && replacedByTry.TryGetValue(b.ChapterId, out var replaced)
                        ? b with { FileId = replaced }
                        : b)
                    .ToList();
                (deleted, groupId) = await TrashSupersededAsync(series, rootFolder, before, item, importedIds, historyGroup, CancellationToken.None);
                if (noteReplaced)
                {
                    ReplacedFilesNote.Drop(paths!, item.Id, logger);
                }
            }
        }

        try
        {
            (linked, unrecognized) = await cbzLinkService.LinkFilesAsync(
                series, seriesDir, imported, sourceName ?? ProvenanceOf(ReleaseInfoOf(item)),
                updateComicInfo: writeComicInfo, releaseName: ReleaseInfoOf(item)?.Title ?? item.Title,
                replaceExisting: mode == TorrentImportMode.Replace, ct: ct, queueConversion: true,
                // An upgrade may only take chapters off the files its verdict marked; a protected or
                // already good file inside the volume's span keeps its chapter.
                displaceableFileIds: mode == TorrentImportMode.Replace &&
                                     upgrade is { ReplacedFileIds.Count: > 0 } or { AutoApproved: true }
                    ? upgrade.ReplacedFileIds.ToHashSet()
                    : null,
                language: LanguageOf(item, upgrade),
                // The catalogue names a direct release's language, so a series with no rows in it can get them.
                buildChapters: direct is not null,
                leaveRemoved: ReleaseInfoOf(item)?.RequestedChapterIds is not null,
                afterLinks: SettleReplacedAsync);
            journal.Settled();
        }
        catch (Exception)
        {
            await journal.SettleAsync(db);
            if (direct is not null)
            {
                await DiscardUnrecordedAsync(series.Id, rootFolder.Path, placed);
            }

            throw;
        }

        // An auto-grab is blocked only while its row is live, so one that left a chapter on a file it was
        // grabbed to replace (a name that parses to nothing, a volume the linker cannot place) was the
        // search's top pick again a week later and downloaded whole every time. Applying it again would
        // change nothing, so the release is declined.
        if (upgrade is { ProposalId: null, AutoApproved: false, ReplacedFileIds.Count: > 0 } && item.QueuedByUserId is null)
        {
            var replaced = upgrade.ReplacedFileIds;
            if (await db.Chapters.AnyAsync(c => c.SeriesId == series.Id && c.ChapterFileId != null &&
                                                replaced.Contains(c.ChapterFileId.Value), CancellationToken.None))
            {
                await TorrentUpgradeService.DeclineAsync(db, series.Id, item.ReleaseInfoJson, null,
                    DateTime.UtcNow, CancellationToken.None);
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        seriesLock.Dispose();

        if (upgrade is not null)
        {
            upgrade.Outcome = TorrentUpgradeOutcomes.Applied;
            upgrade.HistoryGroupId = groupId;
            item.UpgradeInfoJson = upgrade.Serialize();
            if (groupId is not null && item.QueuedByUserId is null)
            {
                inbox.RaiseForSeries(InboxEventType.VolumeUpgraded, new InboxMessage(
                    Key: "inbox.upgrade.volume",
                    Params: InboxMessage.Args(new
                    {
                        fileName = Path.GetFileName(imported[0]),
                        replaced = deleted
                    }),
                    SeriesId: series.Id,
                    Url: $"/series/{series.Id}"), series.Id);
            }
        }

        logger.LogInformation(
            "Imported release '{Title}': {Files} file(s) ({Hardlinked} hardlinked), {Linked} linked to chapters, " +
            "{Unrecognized} unrecognized, {Skipped} skipped, {Deleted} superseded file(s) moved to the trash",
            item.Title, imported.Count, hardlinked, linked, unrecognized, skipped, deleted);
        if (hardlinked > 0)
        {
            logger.LogInformation(
                "Left ComicInfo.xml untouched in '{Title}': the imported file(s) are hardlinks and still seeding",
                item.Title);
        }

        return new TorrentImportOutcome(
            true, null, imported.Count, linked, unrecognized, deleted, skipped, imported, HistoryGroupId: groupId,
            PlacedFresh: hardlinked + freshCopies == imported.Count);
    }

    /// <summary>
    /// A rename when both paths share a volume, else a copy through a partial name and then the
    /// delete. Never <see cref="File.Move(string, string)"/>, which copies silently across volumes and
    /// can leave a half-written file under the real name.
    /// </summary>
    /// <param name="allowLinkFallback">Whether hardlinks hold up in the target's root; see <see cref="SameVolumeMove.Move"/>.</param>
    internal static void MoveInto(string source, string target, bool allowLinkFallback = true)
    {
        var outcome = SameVolumeMove.Move(source, target, allowLinkFallback);
        if (SameVolumeMove.Done(outcome, source, target))
        {
            return;
        }

        if (outcome.Result != MoveResult.CrossVolume)
        {
            throw outcome.Error ?? new IOException($"Could not move {Path.GetFileName(source)}");
        }

        FileLinker.Place(source, target, preferHardlink: false);
        File.Delete(source);
    }

    /// <summary>
    /// Queues the torrent behind a just-imported item for removal from the client, when
    /// <see cref="SettingKeys.DownloadClientRemoveCompleted"/> asks for it. What the removal will do is
    /// decided here and kept on the row; the caller saves it with the item's Completed status.
    /// <para>
    /// An unattended import that brought nothing in leaves the torrent alone, since nobody looked at it, and
    /// so does one the client already had before the grab (or that the poll never saw, so nobody can say).
    /// The files are deleted with it only when the setting allows and this import placed every one itself.
    /// </para>
    /// </summary>
    /// <returns>False when the settings could not be read; the row is then left unmarked and the torrent stays.</returns>
    public async Task<bool> TryMarkForClientRemovalAsync(
        DownloadQueueItem item, TorrentImportOutcome outcome, bool settledByUser)
    {
        // The files are already in the library: neither a dropped request nor a shutdown may stop the row settling.
        try
        {
            await MarkForClientRemovalAsync(item, outcome, settledByUser, CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the torrent removal settings after importing '{Title}'; leaving the torrent in the client",
                item.Title);
            return false;
        }
    }

    public async Task MarkForClientRemovalAsync(
        DownloadQueueItem item, TorrentImportOutcome outcome, bool settledByUser, CancellationToken ct)
    {
        var mode = TorrentRemovalModes.Parse(await settings.GetAsync(SettingKeys.DownloadClientRemoveCompleted, ct));
        if (!TorrentRemovalModes.Removes(mode) || ReleaseInfoOf(item) is not { TorrentHash: not null, AddedBeforeGrab: false } ||
            (!settledByUser && outcome.Imported == 0))
        {
            return;
        }

        // Every read first, so one that throws leaves the row unmarked rather than half marked.
        var client = await DownloadClientSettingsStore.LoadAsync(settings, ct);
        var deleteData = outcome is { Imported: > 0, PlacedFresh: true } &&
            await settings.GetAsync(SettingKeys.DownloadClientRemoveData, ct) != "false";
        item.ClientRemovalPendingAt = DateTime.UtcNow;
        item.ClientRemovalMode = mode;
        item.ClientRemovalDeleteData = deleteData;
        item.ClientRemovalClient = DownloadClientSettingsStore.Fingerprint(client);
        pollState?.RemovalMarked();
    }

    /// <summary>
    /// Names the files an import just added, and only those.
    /// <para>
    /// Deliberately not a whole-series rename. That would move the series folder too, off the back
    /// of one grabbed release and with nobody watching: the default folder format carries a release
    /// year that folders created before it do not, so the first torrent for a series would rewrite
    /// every path in it — and it would do so whatever <see cref="SettingKeys.LibraryFolderNamingMode"/>
    /// says, including for a user who asked Maki to leave their folder names alone. Renaming a
    /// series is what <c>POST /series/{id}/rename</c> is for, where the plan is shown first.
    /// </para>
    /// </summary>
    /// <param name="importedPaths">Absolute paths <see cref="ImportAsync"/> placed in the folder.</param>
    public async Task ApplyNamingAsync(Series series, IReadOnlyList<string> importedPaths, CancellationToken ct)
    {
        if (importedPaths.Count == 0)
        {
            return;
        }

        // Gated here rather than at the two call sites so the unattended job and the reviewed
        // queue import can't disagree about it. A scene release's own name usually carries more
        // than the chapter format can express (edition, group, year), so "keep it" is a real
        // answer, and it's the one importing a series from disk has always given.
        if (await settings.GetAsync(SettingKeys.LibraryRenameImportedFiles, ct) == "false")
        {
            return;
        }

        // Resolved by path rather than returned by the linker: LinkFilesAsync answers with counts,
        // and these files sit directly in the series folder, which is exactly how it stored them.
        var relativePaths = importedPaths
            .Select(path => Path.Combine(series.FolderName, Path.GetFileName(path)))
            .ToList();

        // RenameFilesAsync takes no lock of its own: the public RenameAsync holds it around the same code.
        SeriesRenameResult result;
        using (await SeriesLocks.SeriesAsync(series.Id, ct))
        {
            var fileIds = await db.ChapterFiles
                .Where(f => f.SeriesId == series.Id && relativePaths.Contains(f.RelativePath))
                .Select(f => f.Id)
                .ToListAsync(ct);
            result = await seriesRenameService.RenameFilesAsync(series.Id, fileIds, ct, duringDownloads: true);
        }

        if (!result.Applied)
        {
            logger.LogWarning(
                "Could not apply the chapter naming format to '{Title}' after torrent import: {Error}",
                series.Title, result.Error);
            return;
        }

        // Applied with warnings is the case that used to vanish: a skipped collision or a file that
        // was not where its row said still leaves the library half-named, and this is the only
        // thing watching.
        foreach (var warning in result.Warnings)
        {
            logger.LogWarning("Naming '{Title}' after torrent import: {Warning}", series.Title, warning);
        }
    }

    private sealed record BackedChapter(int ChapterId, decimal? Number, string? Language, int FileId);

    private async Task<List<ChapterFile>> ImportedRowsAsync(Series series, IReadOnlyList<string> importedPaths, CancellationToken ct)
    {
        var relativePaths = importedPaths
            .Select(path => Path.Combine(series.FolderName, Path.GetFileName(path)))
            .ToList();
        return await db.ChapterFiles
            .Where(f => f.SeriesId == series.Id && relativePaths.Contains(f.RelativePath))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Moves the files this import left backing nothing into the trash: every chapter that read from
    /// them now reads from an imported file instead. A file that was already spare before the import
    /// (an adopted archive nothing matched, an extra) is untouched; it wasn't superseded, it was just
    /// never used. Each moved file gets an <c>UpgradeHistory</c> row, all sharing one group id, so the
    /// whole import can be reverted. This is the one code path that trashes a user's file without
    /// them naming it, hence <c>LibraryPaths.Resolve</c> and the per-file failure handling. A move is
    /// a rename, so a hardlinked file keeps its bytes and the torrent keeps seeding.
    /// </summary>
    /// <param name="groupId">The same for every try of an import: a revert of half the files would refuse the other half.</param>
    private async Task<(int Trashed, Guid? GroupId)> TrashSupersededAsync(
        Series series, RootFolder rootFolder, IReadOnlyList<BackedChapter> backedBefore, DownloadQueueItem item,
        IReadOnlySet<int> importedFileIds, Guid groupId, CancellationToken ct)
    {
        async Task<Guid?> GroupAsync() => await db.UpgradeHistory.AnyAsync(h => h.GroupId == groupId, ct) ? groupId : null;
        var backedNow = await db.Chapters
            .Where(c => c.SeriesId == series.Id && c.ChapterFileId != null)
            .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value })
            .ToDictionaryAsync(c => c.Id, c => c.FileId, ct);

        var nowFiles = backedNow.Values.ToHashSet();
        var superseded = backedBefore.Select(b => b.FileId).Distinct().Where(id => !nowFiles.Contains(id)).ToList();
        if (superseded.Count == 0)
        {
            return (0, await GroupAsync());
        }

        var rows = await db.ChapterFiles
            .Where(f => f.SeriesId == series.Id && superseded.Contains(f.Id))
            .ToListAsync(ct);
        var rootPath = rootFolder.Path;
        using var journal = MoveJournal.Begin(paths, MoveCommit.TrashRecorded, series.Id, [rootFolder], logger);
        var evaluator = await evaluation.ForSeriesAsync(series.Id, ct);
        var releaseInfo = ReleaseInfoOf(item);
        var now = DateTime.UtcNow;
        var afterByFile = new Dictionary<int, QualitySnapshot>();

        // Every chapter an imported file took and where it read from before, so a revert can hand a
        // chapter back to a file this import did not supersede.
        var beforeById = backedBefore.ToDictionary(b => b.ChapterId, b => b.FileId);
        var taken = backedNow
            .Where(c => importedFileIds.Contains(c.Value) && beforeById.GetValueOrDefault(c.Key) != c.Value)
            .Select(c => new TakenChapter(c.Key, beforeById.TryGetValue(c.Key, out var previous) ? previous : null))
            .ToList();

        // The history row is saved before the file moves and taken back if the move fails, so the
        // trash never holds a file without a row; once the first row is written nothing is cancelled.
        var trashed = 0;
        foreach (var row in rows)
        {
            var backed = backedBefore.Where(b => b.FileId == row.Id)
                .OrderBy(b => b.Number is null).ThenBy(b => b.Number).ThenBy(b => b.ChapterId)
                .ToList();
            var replacements = backed.Select(b => backedNow.GetValueOrDefault(b.ChapterId)).ToList();
            var replacementId = replacements.FirstOrDefault(id => id != 0);

            // SQLite reuses rowids after a delete, so a later adopt can land on this id with a
            // different archive behind it and the cache's size guard would not notice.
            archives.Invalidate(row.Id);
            var path = LibraryPaths.Resolve(rootPath, row.RelativePath);
            if (path is null || !File.Exists(path))
            {
                // Already gone from disk: nothing to put aside or bring back, so no history row.
                db.ChapterFiles.Remove(row);
                await db.SaveChangesAsync(CancellationToken.None);
                continue;
            }

            UpgradeTrash.EnsureFolder(rootPath, series.Id);
            var trashRelative = await UpgradeTrash.NewRelativePathAsync(db, rootPath, series.Id,
                row.Id.ToString(CultureInfo.InvariantCulture), Path.GetFileName(row.RelativePath), CancellationToken.None);
            var trashPath = LibraryPaths.Resolve(rootPath, trashRelative)!;
            // Ahead of the rows: when the note cannot be written they must not be left for a later save to pick up.
            journal.Moving(path, trashPath);

            var carried = await KoreaderDocumentIndexer.CarryAsync(db, row.Id, CancellationToken.None);
            var beforeScore = evaluator?.Evaluate(row, backed[0].Language) is { } current ? current.Score.Score : 0;
            if (!afterByFile.TryGetValue(replacementId, out var after))
            {
                after = await AfterSnapshotAsync(rootPath, replacementId, backed[0].Language, releaseInfo, evaluator,
                    CancellationToken.None);
                afterByFile[replacementId] = after;
            }

            var history = new UpgradeHistory
            {
                SeriesId = series.Id,
                ChapterId = backed[0].ChapterId,
                ChapterFileId = row.Id,
                QueueItemId = item.Id == 0 ? null : item.Id,
                ProfileId = evaluator?.Profile.Id ?? 0,
                ProfileVersion = evaluator?.Profile.Version ?? 0,
                QueuedByUserId = item.QueuedByUserId,
                BeforeJson = UpgradeEvaluator.Snapshot(row, beforeScore).Serialize(),
                AfterJson = after.Serialize(),
                TrashPath = trashRelative,
                TrashBytes = new FileInfo(path).Length,
                CreatedAtUtc = now,
                GroupId = groupId,
                DetailJson = new VolumeReplacementDetail
                {
                    RelativePath = row.RelativePath,
                    ChapterIds = [.. backed.Select(b => b.ChapterId)],
                    ReplacementFileId = replacementId,
                    ReplacementFileIds = replacements,
                    DateAdded = row.DateAdded,
                    Trusted = row.Trusted,
                    TakenChapters = taken,
                    KoreaderDocuments = carried
                }.Serialize()
            };
            db.UpgradeHistory.Add(history);
            db.ChapterFiles.Remove(row);
            await db.SaveChangesAsync(CancellationToken.None);

            if (!await UpgradeTrash.MoveIntoTrashAsync(path, trashPath, logger, CancellationToken.None))
            {
                logger.LogWarning("Could not move superseded file {Path} to the trash", row.RelativePath);
                db.UpgradeHistory.Remove(history);
                db.ChapterFiles.Add(row);
                await db.SaveChangesAsync(CancellationToken.None);
                await KoreaderDocumentIndexer.RestoreAsync(db, row.Id, carried, logger, CancellationToken.None);
                continue;
            }

            trashed++;
            logger.LogInformation("Moved superseded file {Path} for '{Title}' to the trash", row.RelativePath, series.Title);
        }

        journal.Settled();
        return (trashed, await GroupAsync());
    }

    private async Task<QualitySnapshot> AfterSnapshotAsync(
        string rootPath, int fileId, string? language, ReleaseInfo? releaseInfo, UpgradeEvaluator? evaluator,
        CancellationToken ct)
    {
        var file = await db.ChapterFiles.FirstOrDefaultAsync(f => f.Id == fileId, ct);
        if (file is null)
        {
            return new QualitySnapshot { SourceName = ProvenanceOf(releaseInfo), ReleaseName = releaseInfo?.Title };
        }

        var snapshot = UpgradeEvaluator.Snapshot(file,
            evaluator?.Score(evaluator.CandidateFor(file, language)).Score ?? 0);
        snapshot.ReleaseHash = releaseInfo?.TorrentHash ?? file.ReleaseHash;
        if (LibraryPaths.Resolve(rootPath, file.RelativePath) is { } path && File.Exists(path))
        {
            try
            {
                var measured = ChapterFileMeasurer.MeasureArchive(path, GuardSamplePages, ct);
                snapshot.PageCount = measured.PageCount;
                snapshot.MedianWidth = measured.MedianWidth;
                snapshot.MedianHeight = measured.MedianHeight;
                snapshot.ImageFormat = measured.ImageFormat;
                // The row's verdict may describe the file this import replaced, not the one measured here.
                snapshot.UpscaleFactor = null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not measure {Path}", path);
            }
        }

        return snapshot;
    }

    /// <summary>
    /// The check an upgrade download passes before it may replace anything on its own: every volume
    /// file it would import must be measurable and carry at least as many pages as the single-chapter
    /// files it replaces, less the profile's page tolerance. Null when it passes or the item is not an
    /// upgrade. A failure parks the item for the user rather than importing it.
    /// </summary>
    public async Task<VolumeGuardFailure?> CheckVolumeGuardAsync(
        DownloadQueueItem item, Series series, string contentPath, TorrentImportPlan plan, CancellationToken ct)
    {
        if (TorrentUpgradeInfo.Parse(item.UpgradeInfoJson) is not { } upgrade)
        {
            return null;
        }

        var byName = SourcesOf(plan, contentPath, item).ToDictionary(s => s.Name, s => s, StringComparer.Ordinal);
        var files = await db.ChapterFiles.AsNoTracking().Where(f => f.SeriesId == series.Id).ToDictionaryAsync(f => f.Id, ct);
        var tolerance = (await evaluation.ForSeriesAsync(series.Id, ct))?.Profile.PageTolerancePercent ?? 10;
        var replaced = upgrade.ReplacedFileIds.ToHashSet();
        var skipped = plan.SuggestedSkips.ToHashSet(StringComparer.Ordinal);

        // Every file that would take chapters off a replaced file is measured, volume or chapter.
        foreach (var planned in plan.Files.Where(f => !skipped.Contains(f.FileName)))
        {
            if (!planned.Replaces.Any(r => replaced.Contains(r.ChapterFileId)) ||
                !byName.TryGetValue(planned.FileName, out var source))
            {
                continue;
            }

            var measured = Measure(source, ct);
            if (measured?.MedianWidth is null)
            {
                return new VolumeGuardFailure(planned.FileName, UpgradeReasons.Unmeasurable);
            }

            var expected = planned.Replaces
                .Select(r => r.ChapterFileId)
                .Where(replaced.Contains)
                .Distinct()
                .Select(id => files.GetValueOrDefault(id))
                .Where(f => f is not null && !ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume)
                .Sum(f => f!.PageCount ?? 0);
            if (measured.PageCount < expected * (1 - tolerance / 100.0))
            {
                return new VolumeGuardFailure(planned.FileName, UpgradeReasons.FewerPages);
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a direct release may be placed without anybody looking: its page names say what the catalogue
    /// said, and its chapter numbers do not contradict the series'. The error key to park it under, or null. What
    /// a source could not list before the download is stored now.
    /// </summary>
    public async Task<string?> CheckDirectContentsAsync(
        DownloadQueueItem item, Series series, TorrentImportPlan plan, CancellationToken ct)
    {
        if (ReleaseInfoOf(item)?.Direct is not { } direct)
        {
            return null;
        }

        var markers = plan.Sources.SelectMany(s => VolumeChapterScanner.ChaptersInNames(s.Pages)).ToHashSet();
        var row = await db.SourceReleases
            .FirstOrDefaultAsync(r => r.SourceMappingId == direct.MappingId && r.Path == direct.Path, ct);
        if (row is not null)
        {
            if (!DirectRelease.From(row, direct.Source).SameUpload(direct))
            {
                // Replaced on the site while it was downloading, so the file may be either upload.
                return "error.download.directContentsDiffer";
            }

            var listed = row.Markers;
            if (row.Contents == ReleaseContentState.FromPages && !markers.SetEquals(listed) ||
                row.Contents == ReleaseContentState.FromName && markers.Any(n => n < listed.Min() || n > listed.Max()))
            {
                return "error.download.directContentsDiffer";
            }

            if (markers.Count > 0 && row.Contents is not (ReleaseContentState.FromPages or ReleaseContentState.FromName))
            {
                row.ForgetContents();
                row.Contents = ReleaseContentState.FromPages;
                row.MarkersJson = SourceRelease.FormatMarkers(markers);
                row.ContentsReadAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }

        var verdicts = await new SourceReleaseCatalogue(db).ForSeriesAsync(series.Id, ct);
        return verdicts.Any(v => v.Key.SourceMappingId == direct.MappingId && v.Key.Path == direct.Path &&
                                 v.Value == ReleaseVerdict.Ambiguous)
            ? "error.download.directContentsAmbiguous"
            : null;
    }

    /// <summary>
    /// What the unattended job does with a finished download. An auto-grabbed upgrade whose verdict named
    /// files to replace imports on its own once the guard passes, skipping the suggested files. So does a
    /// proposal Maki approved itself, replacing only the files the download is at least as good as; the
    /// rest keep their chapters. Anything else, a grabbed proposal or an upgrade that names no file
    /// included, parks when it would displace one.
    /// </summary>
    public async Task<UnattendedDecision> DecideUnattendedAsync(
        DownloadQueueItem item, Series series, string contentPath, TorrentImportPlan plan, CancellationToken ct)
    {
        // Displaces nothing, so there is nothing to decide.
        if (ReleaseInfoOf(item)?.RequestedChapterIds is not null)
        {
            return new UnattendedDecision(false, null, plan.SuggestedSkips.ToHashSet(StringComparer.Ordinal));
        }

        if (TorrentUpgradeInfo.Parse(item.UpgradeInfoJson) is not { Outcome: TorrentUpgradeOutcomes.Pending } upgrade)
        {
            return new UnattendedDecision(plan.HasConflicts, null, null);
        }

        upgrade.SkipFileNames = [.. plan.SuggestedSkips];
        var named = upgrade.ReplacedFileIds.Count;
        var stillReplaceable = plan.DisplaceableFileIds ?? new HashSet<int>();
        // Every file the grab was for is protected or held back now. Imported as it stands, the linker would
        // be free to take chapters off any file, so the user decides. The verdict's list stays as it was: an
        // empty one would read as "no restriction" when the user settles the import with Replace.
        var noneLeft = !upgrade.AutoApproved && named > 0 && stillReplaceable.Count == 0;
        if (upgrade.AutoApproved || (named > 0 && !noneLeft))
        {
            // Decided on the files that arrived rather than the listing, and for a grab on the files its
            // verdict named that may still be replaced: the guard measures these and the import takes
            // chapters off nothing else.
            upgrade.ReplacedFileIds = [.. stillReplaceable];
        }

        item.UpgradeInfoJson = upgrade.Serialize();

        if (noneLeft)
        {
            return new UnattendedDecision(true, null, null);
        }

        // A proposal the user grabbed waits for them with the plan filled in; only the search's own
        // auto-grabs, and proposals Maki approved itself under the automatic approval rule, replace
        // files unattended. Both pass the volume guard below first.
        if (!upgrade.AutoApproved && (upgrade.ProposalId is not null || upgrade.ReplacedFileIds.Count == 0))
        {
            return new UnattendedDecision(plan.HasConflicts, null, null);
        }

        if (await CheckVolumeGuardAsync(item, series, contentPath, plan, ct) is { } failure)
        {
            ParkForGuard(item, failure);
            return new UnattendedDecision(true, failure, null);
        }

        return new UnattendedDecision(false, null, plan.SuggestedSkips.ToHashSet(StringComparer.Ordinal));
    }

    private static IReadOnlyList<ComicSource> SourcesOf(TorrentImportPlan plan, string contentPath, DownloadQueueItem item) =>
        plan.Sources.Count > 0
            ? plan.Sources
            : ScanSplittingPacks(contentPath, ReleaseInfoOf(item)?.Title ?? item.Title, ReleaseInfoOf(item)?.ContentFiles);

    /// <summary>
    /// A multi-volume pack becomes one comic per volume here and not in the scanner, because the
    /// library import registers a CBZ where it lies and would register the pack once per volume.
    /// A pack whose volume names clash with another comic in the download stays whole, since the
    /// import keys comics by name.
    /// </summary>
    /// <param name="listed">
    /// The download's own files when it shares its folder (<see cref="ReleaseInfo.ContentFiles"/>); loose pages in that
    /// folder are then named after <paramref name="releaseName"/>, since the folder's name says nothing about them.
    /// </param>
    internal static List<ComicSource> ScanSplittingPacks(
        string contentPath, string? releaseName = null, IReadOnlyCollection<string>? listed = null)
    {
        var scanned = listed is null
            ? ComicSourceScanner.Scan(contentPath)
            : ComicSourceScanner.Scan(contentPath, FileNameSanitizer.Sanitize(releaseName ?? "Release"), only: listed);
        var split = scanned.Select(VolumePackSplitter.Split).ToList();
        var clashing = split
            .SelectMany(parts => parts)
            .GroupBy(s => Path.GetFileNameWithoutExtension(s.Name), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. scanned.Zip(split, (whole, parts) =>
                parts.Count > 1 && parts.Any(p => clashing.Contains(Path.GetFileNameWithoutExtension(p.Name)))
                    ? [whole]
                    : parts).SelectMany(parts => parts)
        ];
    }

    /// <summary>Parks an upgrade download that failed <see cref="CheckVolumeGuardAsync"/> for the user to settle.</summary>
    public static void ParkForGuard(DownloadQueueItem item, VolumeGuardFailure failure)
    {
        item.Status = QueueStatus.AwaitingImport;
        item.PagesDone = item.PagesTotal;
        item.SetError("error.upgrades.volumeGuard", new { file = failure.File, reason = failure.Reason });
        if (TorrentUpgradeInfo.Parse(item.UpgradeInfoJson) is { } upgrade)
        {
            upgrade.Outcome = TorrentUpgradeOutcomes.Parked;
            item.UpgradeInfoJson = upgrade.Serialize();
        }
    }

    private ChapterFileMeasurement? Measure(ComicSource source, CancellationToken ct)
    {
        try
        {
            if (source.Entry is null && source.Slice is null && source.Kind is ComicSourceKind.Cbz or ComicSourceKind.Zip)
            {
                return ChapterFileMeasurer.MeasureArchive(source.Path, GuardSamplePages, ct);
            }

            if (source.Kind == ComicSourceKind.LooseImages && source.Pages.Count > 0)
            {
                var step = Math.Max(1, source.Pages.Count / GuardSamplePages);
                var sample = new List<(string Name, byte[] Bytes)>();
                for (var i = 0; i < source.Pages.Count && sample.Count < GuardSamplePages; i += step)
                {
                    var page = Path.Combine(source.Path, source.Pages[i]);
                    if (File.Exists(page))
                    {
                        sample.Add((source.Pages[i], File.ReadAllBytes(page)));
                    }
                }

                var measured = ChapterFileMeasurer.Measure(sample);
                return measured with { PageCount = source.Pages.Count };
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not measure {Name} for the upgrade guard", source.Name);
        }

        return null;
    }

    /// <summary>
    /// The chapters a downloaded file would end up backing: its own number for a chapter file, and
    /// for a compilation both the volume range the provider assigns and the chapter markers in its
    /// page names, which is the pair <c>CbzLinkService</c> links on. When the markers list the
    /// volume's contents (<see cref="VolumeChapterScanner.ListsContents"/>) the range adds nothing,
    /// so a source's 2.1 split is not counted; otherwise markers keep the range off chapters that
    /// already have a file, the same limits the linker has.
    /// A chapter already on one of <paramref name="volumeFileIds"/> is never counted: the linker does
    /// not take chapters off a volume it was not told to displace, so the import would neither gain
    /// nor replace it.
    /// </summary>
    public static List<Chapter> ChaptersCoveredBy(
        List<Chapter> chapters, ParsedReleaseFile parsed, IReadOnlyList<string> pages,
        IReadOnlySet<int>? volumeFileIds = null, string? fileName = null)
    {
        // On a series with several languages a file backs the rows of its own language only, as the
        // linker decides it. Without a file name every language counts.
        var languages = fileName is null
            ? null
            : ChapterFileLanguage.FromName(fileName, ChapterFileLanguage.SeriesLanguages(chapters));
        if (parsed.IsVolume)
        {
            languages = ChapterFileLanguage.ForVolume(languages);
        }

        if (languages is not null)
        {
            chapters = chapters.Where(c => ChapterFileLanguage.Allows(languages, c)).ToList();
        }

        // Read before the next filter: a chapter on another volume still says how the series is numbered.
        var allowed = chapters;
        if (volumeFileIds is { Count: > 0 })
        {
            chapters = chapters.Where(c => c.ChapterFileId is not { } fileId || !volumeFileIds.Contains(fileId)).ToList();
        }
        if (parsed.IsChapter)
        {
            if (parsed.Chapters is null)
            {
                return chapters.Where(c => c.Number == parsed.Number).ToList();
            }

            var numbers = parsed.Contents(VolumeChapterScanner.ChaptersInNames(pages), chapters.Select(c => c.Number)).ToHashSet();
            return chapters.Where(c => c.Number is { } n && numbers.Contains(n)).ToList();
        }

        if (!parsed.IsVolume)
        {
            return [];
        }

        var end = parsed.VolumeEnd ?? parsed.Volume;
        var contained = parsed.Contents(VolumeChapterScanner.ChaptersInNames(pages), chapters.Select(c => c.Number)).ToHashSet();
        bool InRange(Chapter c) => c.Volume >= parsed.Volume && c.Volume <= end;
        var listsContents = VolumeChapterScanner.ListsContents(
            contained, allowed.Where(InRange).Select(c => c.Number), allowed.Select(c => c.Number));
        return chapters
            .Where(c => (c.Number is { } n && contained.Contains(n)) ||
                        (InRange(c) && (c.ChapterFileId is null
                            ? !listsContents || CbzLinkService.IsEntryOf(c, parsed)
                            : contained.Count == 0)))
            .ToList();
    }

    private static string Label(Chapter chapter) =>
        chapter.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? chapter.Title ?? "?";

    /// <summary>
    /// A name in the library for a direct release's file. Two groups may give a volume the same file name, and
    /// taking the one already there for this one would link the wrong archive. One an earlier try of this import
    /// placed is used again, and so is the very same file.
    /// </summary>
    private static readonly HashSet<string> NoNames = [];

    /// <param name="converted">See <see cref="SameComic"/>; null compares the bytes alone.</param>
    private static string FreeName(
        string target, ComicSource source, IReadOnlySet<string> earlier, IReadOnlySet<string>? converted = null)
    {
        var folder = Path.GetDirectoryName(target)!;
        var name = Path.GetFileName(target);
        for (var n = 2; File.Exists(target) && !earlier.Contains(Path.GetFileName(target)) &&
             !(converted is null ? SameBytes(source, target) : SameComic(source, target, converted)); n++)
        {
            target = Path.Combine(folder, FileNameSanitizer.WithMark(name, $" ({n.ToString(CultureInfo.InvariantCulture)})"));
        }

        return target;
    }

    /// <summary>
    /// The names in the series folder an earlier try of this queue row recorded before it failed. Their bytes
    /// need not match the download's: a file built from a pack or given a ComicInfo never does.
    /// </summary>
    private async Task<HashSet<string>> EarlierTryAsync(DownloadQueueItem item, Series series, CancellationToken ct)
    {
        var info = ReleaseInfoOf(item)!;
        var recorded = await db.ChapterFiles.AsNoTracking()
            .Where(f => f.SeriesId == series.Id && f.SourceName == info.Provenance && f.ReleaseName == info.Title &&
                        f.DateAdded >= item.QueuedAt)
            .Select(f => f.RelativePath)
            .ToListAsync(ct);
        return recorded
            .Select(LibraryPaths.ComparisonKey)
            .Where(p => string.Equals(p, LibraryPaths.ComparisonKey(Path.Combine(series.FolderName, Path.GetFileName(p))),
                StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFileName(p))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Takes back what a failed import placed and no row names, or the next try would find the names taken and
    /// place a second copy beside them. Best effort.
    /// </summary>
    private async Task DiscardUnrecordedAsync(int seriesId, string rootPath, IReadOnlyList<string> placed)
    {
        try
        {
            var recorded = (await db.ChapterFiles.AsNoTracking()
                    .Where(f => f.SeriesId == seriesId)
                    .Select(f => f.RelativePath)
                    .ToListAsync(CancellationToken.None))
                .Select(LibraryPaths.ComparisonKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in placed)
            {
                if (!recorded.Contains(LibraryPaths.ComparisonKey(Path.GetRelativePath(rootPath, path))))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not take back the files of a failed import for series {SeriesId}", seriesId);
        }
    }

    /// <summary>
    /// Whether the library's file is this comic from an earlier import. Its ComicInfo may have been written since,
    /// or the archive rebuilt, so the pages' sizes decide; one whose pages were converted since only keeps their number.
    /// </summary>
    /// <param name="converted">The names of the series' files with converted pages.</param>
    private static bool SameComic(ComicSource source, string target, IReadOnlySet<string> converted)
    {
        // Pages of an archive inside an archive are not known without extracting it.
        if (source.Entry is not null || source.Slice is not null || SameBytes(source, target))
        {
            return true;
        }

        if (source.Kind == ComicSourceKind.Pdf || ComicFile.IsPdf(target))
        {
            return false;
        }

        var mine = ComicSourceScanner.PageSizes(source);
        var theirs = ComicSourceScanner.PageSizes(target);
        // Nothing read out of either says nothing about the two.
        return mine.Count > 0 && (mine.SequenceEqual(theirs) ||
               (converted.Contains(Path.GetFileName(target)) && mine.Count == theirs.Count));
    }

    private static bool SameBytes(ComicSource source, string target)
    {
        if (source is not { IsReadyToPlace: true, Entry: null } || new FileInfo(target).Length != new FileInfo(source.Path).Length)
        {
            return false;
        }

        using var first = File.OpenRead(source.Path);
        using var second = File.OpenRead(target);
        var (a, b) = (new byte[1 << 16], new byte[1 << 16]);
        int read;
        while ((read = first.ReadAtLeast(a, a.Length, throwOnEndOfStream: false)) > 0)
        {
            if (second.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) != read || !a.AsSpan(0, read).SequenceEqual(b.AsSpan(0, read)))
            {
                return false;
            }
        }

        return true;
    }

    private static string ProvenanceOf(ReleaseInfo? info) => info?.Provenance ?? "torrent:";

    /// <summary>The one language an import is for: the verdict's, or the one a source lists the archive under.</summary>
    private static string? LanguageOf(DownloadQueueItem item, TorrentUpgradeInfo? upgrade) =>
        upgrade?.Language ?? ReleaseInfoOf(item)?.Direct?.Language;

    public static ReleaseInfo? ReleaseInfoOf(DownloadQueueItem item) =>
        item.ReleaseInfoJson is null ? null : JsonSerializer.Deserialize<ReleaseInfo>(item.ReleaseInfoJson);
}
