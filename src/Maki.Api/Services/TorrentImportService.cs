using System.Text.Json.Serialization;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Entities;
using Maki.Core.Import;
using Maki.Core.Inbox;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Quality;
using Maki.Core.Storage;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public enum ImportPlacement { LinkOrCopy, Move }

public enum TorrentImportMode { Replace, SkipExisting }

public record ImportPlanExisting(int ChapterFileId, string RelativePath, long Size, IReadOnlyList<string> Chapters);

public record ImportPlanFile(string FileName, long Size, string? Label, IReadOnlyList<string> Chapters,
    IReadOnlyList<string> NewChapters, IReadOnlyList<ImportPlanExisting> Replaces, int UpgradeCount = 0,
    int AlreadyMetCount = 0);

public record ImportPlanChapter(string Label, decimal? Number, bool HasFile);
public record VolumeGuardFailure(string File, string Reason);
public record UnattendedDecision(bool Park, VolumeGuardFailure? Guard, IReadOnlySet<string>? SkipFiles);
public sealed record TakenChapter(int ChapterId, int? PreviousFileId);

public sealed class VolumeReplacementDetail
{
    public string RelativePath { get; set; } = "";
    public List<int> ChapterIds { get; set; } = [];
    public int ReplacementFileId { get; set; }
    public List<int> ReplacementFileIds { get; set; } = [];
    public DateTime DateAdded { get; set; }
    public List<TakenChapter> TakenChapters { get; set; } = [];

    public int ReplacementFor(int index) =>
        index < ReplacementFileIds.Count && ReplacementFileIds[index] != 0 ? ReplacementFileIds[index] : ReplacementFileId;
    public bool Trusted { get; set; }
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

public record TorrentImportPlan(int QueueItemId, int SeriesId, string SeriesTitle, string ReleaseName,
    IReadOnlyList<ImportPlanFile> Files, string? ErrorKey = null, object? ErrorArgs = null)
{
    public bool HasConflicts => Files.Any(f => f.Replaces.Count > 0);

    public int NewChapterCount => Files.SelectMany(f => f.NewChapters).Distinct().Count();

    public int ReplacedFileCount => Files.SelectMany(f => f.Replaces).Select(r => r.ChapterFileId).Distinct().Count();

    public bool IsUpgrade { get; init; }
    public IReadOnlyList<string> SuggestedSkips { get; init; } = [];

    [JsonIgnore]
    public IReadOnlySet<int>? DisplaceableFileIds { get; init; }
    public IReadOnlyList<ImportPlanChapter> Chapters { get; init; } = [];

    [JsonIgnore]
    public IReadOnlyList<ComicSource> Sources { get; init; } = [];
}

public record TorrentImportOutcome(
    bool Applied, string? Error, int Imported, int Linked, int Unrecognized, int Deleted, int Skipped,
    IReadOnlyList<string> ImportedPaths, string? ErrorKey = null, object? ErrorArgs = null, Guid? HistoryGroupId = null,
    bool PlacedFresh = false);

public class TorrentImportService(MakiDbContext db, ReleaseService releaseService,
    TorrentClientRegistry torrentClients, CbzLinkService cbzLinkService, SeriesRenameService seriesRenameService,
    ReaderArchiveCache archives, IAppSettings settings, UpgradeEvaluationService evaluation, InboxService inbox,
    ILogger<TorrentImportService> logger, TorrentPollState? pollState = null)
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

    public static async Task<T> UnderImportGateAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await ImportGate.WaitAsync(ct);
        try { return await action(); }
        finally
        {
            ImportGate.Release();
        }
    }

    public static bool IsImportRunning(int queueItemId) =>
        IsManualImportRunning(queueItemId) || IsAutomaticImportRunning(queueItemId);

    public const string SeriesChangedKey = "error.torrentImport.seriesChanged";

    public const string SeriesArchivedKey = "error.series.archived";

    public const string NoLongerImportingKey = "error.queue.notAwaitingImport";

    public async Task<string?> ResolveContentPathAsync(DownloadQueueItem item, CancellationToken ct)
    {
        var info = ReleaseInfoOf(item);
        if (info?.TorrentHash is not { } hash) return null;

        var pathMap = await releaseService.GetClientPathMapAsync(ct);
        var reported = await ListedContentPathAsync(hash, ct) ?? info.ContentPath;
        return reported is null ? null : PathRemapper.Map(reported, pathMap.From, pathMap.To);
    }

    private async Task<string?> ListedContentPathAsync(string hash, CancellationToken ct)
    {
        try
        {
            var client = await releaseService.GetClientSettingsAsync(ct);
            var torrents = await torrentClients.For(client.Kind).ListAsync(client, ct);
            return torrents.FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))?.ContentPath;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Not configured or not answering. TorrentClientException is an InvalidOperationException.
            return null;
        }
    }

    public async Task<TorrentImportPlan> PlanAsync(
        DownloadQueueItem item, Series series, string? contentPath, CancellationToken ct)
    {
        var releaseName = ReleaseInfoOf(item)?.Title ?? item.Title ?? "Release";
        if (contentPath is null) return Empty("error.torrentImport.notInClient");

        if (!Directory.Exists(contentPath) && !File.Exists(contentPath))
        {
            return Empty("error.torrentImport.pathNotAccessible", new { path = contentPath });
        }

        var sources = ScanSplittingPacks(contentPath);
        if (sources.Count == 0)
        {
            // Naming what was actually there: "no comics found" on its own reads exactly like a
            // download that arrived empty, and the two want completely different things done.
            var census = ComicSourceScanner.Census(contentPath);
            return census.Count == 0
                ? Empty("error.torrentImport.noComicsEmpty")
                : Empty("error.torrentImport.noComicsOfType",
                    new { census = string.Join(", ", census.Select(c => $"{c.Count} {c.Extension}")) });
        }

        var upgradeInfo = TorrentUpgradeInfo.Parse(item.UpgradeInfoJson);
        var chapters = (await db.Chapters
            .Where(c => c.SeriesId == series.Id)
            .ToListAsync(ct))
            .Where(c => upgradeInfo?.Language is not { } language || ChapterFileLanguage.Of(c) == language)
            .ToList();
        var existingFiles = await db.ChapterFiles.Where(f => f.SeriesId == series.Id).ToListAsync(ct);

        var isUpgrade = upgradeInfo is not null;
        var evaluator = isUpgrade ? await evaluation.ForSeriesAsync(series.Id, ct) : null;
        var releaseInfo = ReleaseInfoOf(item);
        var titleGroup = ReleaseTitleParser.Parse(releaseName).Group;
        var suggestedSkips = new List<string>();

        QualityScore CandidateFor(ParsedReleaseFile parsed) => evaluator!.Score(TorrentUpgradeRules.Candidate(
            releaseName, releaseInfo?.Indexer ?? "", titleGroup, parsed.IsVolume));

        // An upgrade's verdict may name volume files, and the linker takes chapters off exactly those. A
        // proposal Maki approved itself names them here, from the files that arrived: every file this
        // download is at least as good as, except files of chapters upgrades.unreadOnly keeps as they are,
        // as the verdict of a grab would. Null lets the linker take any chapter but an older volume's.
        // A grab's verdict was taken when it was grabbed, which can be days ago: a file protected since is no
        // longer the grab's to replace. Nor, for a grab the search made on its own, is one whose chapters
        // everyone has read since under upgrades.unreadOnly; a release somebody grabbed on purpose still is.
        var automaticGrab = upgradeInfo is { AutoApproved: true } ||
                            (upgradeInfo is { ProposalId: null } && item.QueuedByUserId is null);
        var heldBack = automaticGrab ? await UpgradeReadChapters.HeldBackAsync(db, settings, series.Id, ct) : [];
        IReadOnlySet<int>? displaceable = upgradeInfo is { AutoApproved: true }
            ? AtLeastAsGoodFiles()
            : upgradeInfo is { ReplacedFileIds.Count: > 0 } ? StillReplaceable(upgradeInfo.ReplacedFileIds) : null;
        var volumeFileIds = existingFiles
            .Where(f => displaceable?.Contains(f.Id) != true && ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume)
            .Select(f => f.Id).ToHashSet();

        var files = new List<ImportPlanFile>();
        foreach (var source in sources.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var parsed = ReleaseNameParser.ParseFileName(source.Name);
            var covered = ChaptersCoveredBy(chapters, parsed, source.Pages, volumeFileIds, source.Name);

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
                    suggestedSkips.Add(source.Name);
            }

            // Maki's own approval leaves out only a file that brings nothing: every chapter it covers
            // keeps a file this download is no match for.
            if (upgradeInfo is { AutoApproved: true } && covered.Count > 0 &&
                covered.All(c => c.ChapterFileId is { } fileId && displaceable?.Contains(fileId) != true))
                suggestedSkips.Add(source.Name);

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
                ParsedLabel(parsed),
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
                .OrderBy(c => c.Number ?? decimal.MaxValue).ToList(),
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
            if (evaluator is null) return [];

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

    public async Task<TorrentImportOutcome> ImportAsync(
        DownloadQueueItem item, Series series, string? contentPath, TorrentImportMode mode,
        CancellationToken ct, TorrentImportPlan? plan = null, IReadOnlySet<string>? skipFiles = null,
        ImportPlacement placement = ImportPlacement.LinkOrCopy, string? sourceName = null)
    {
        plan ??= await PlanAsync(item, series, contentPath, ct);
        if (plan.ErrorKey is not null)
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, 0, [], plan.ErrorKey, plan.ErrorArgs);

        var rootFolder = series.RootFolder
            ?? await db.RootFolders.FirstOrDefaultAsync(r => r.Id == series.RootFolderId, ct);
        if (rootFolder is null)
            return new TorrentImportOutcome(false, null, 0, 0, 0, 0, 0, [], "error.torrentImport.noRootFolder");

        var wanted = (mode == TorrentImportMode.Replace
                ? plan.Files
                // Nothing new and something to lose: the file is exactly what the library already has.
                : plan.Files.Where(f => f.Replaces.Count == 0 || f.NewChapters.Count > 0))
            .Where(f => skipFiles is null || !skipFiles.Contains(f.FileName)).ToList();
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
        var byName = SourcesOf(plan, contentPath!).ToDictionary(s => s.Name, s => s, StringComparer.Ordinal);
        var sourceFiles = wanted
            .Select(f => byName.GetValueOrDefault(f.FileName)).Where(s => s is not null).Select(s => s!).ToList();

        // Never a move: the client keeps seeding from where it downloaded. A hardlink gives the
        // library its own name for the same bytes; the copy is the fallback when the two folders
        // can't share an inode (different volumes, a share, a filesystem without hardlinks).
        var seriesDir = Path.Combine(rootFolder.Path, series.FolderName);
        var useHardlinks = await settings.GetAsync(SettingKeys.DownloadUseHardlinks, ct) != "false";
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
                .Where(q => q.Id == item.Id).Select(q => (QueueStatus?)q.Status)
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

        Directory.CreateDirectory(seriesDir);

        var imported = new List<string>();
        var hardlinked = 0;
        var freshCopies = 0;
        bool? linkFallback = null;
        foreach (var source in sourceFiles)
        {
            var target = Path.Combine(seriesDir, source.Name);
            if (!File.Exists(target))
            {
                try
                {
                    // A CBZ or a zip under another name is placed as it is and can still be
                    // hardlinked; a RAR or a folder of loose pages is built into a new archive,
                    // which is a fresh copy however the setting reads.
                    if (placement == ImportPlacement.Move && source is { IsReadyToPlace: true, Entry: null })
                    {
                        linkFallback ??= UpgradeTrash.HardlinksHoldUpCached(rootFolder.Path, logger);
                        MoveInto(source.Path, target, linkFallback.Value);
                        freshCopies++;
                    }
                    else if (ComicSourceConverter.Materialize(source, target, useHardlinks, ct)
                        == FilePlacement.Hardlinked)
                    {
                        hardlinked++;
                    }
                    else freshCopies++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Deliberately every exception: reading somebody else's archive is the part of
                    // an import most likely to throw something unforeseen, and a named file in the
                    // outcome beats an unhandled failure inside the completed-download job.
                    if (ex is IOException or UnauthorizedAccessException) HealthWriteProbe.Shared.Expire();
                    return new TorrentImportOutcome(
                        false, ex.Message, 0, 0, 0, 0, skipped, [], "error.torrentImport.copyFailed",
                        new { file = source.Name });
                }
            }

            imported.Add(target);
        }

        // Which file each chapter reads from before anything is linked, so the files this import
        // actually supersedes can be told apart from ones that were already spare.
        var backedBefore = await db.Chapters
            .Where(c => c.SeriesId == series.Id && c.ChapterFileId != null)
            .Select(c => new BackedChapter(c.Id, c.Number, c.Language, c.ChapterFileId!.Value)).ToListAsync(ct);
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
        var (linked, unrecognized) = await cbzLinkService.LinkFilesAsync(
            series, seriesDir, imported, sourceName ?? $"torrent:{ReleaseInfoOf(item)?.Indexer}",
            updateComicInfo: writeComicInfo, releaseName: ReleaseInfoOf(item)?.Title ?? item.Title,
            replaceExisting: mode == TorrentImportMode.Replace, ct: ct, queueConversion: true,
            // An upgrade may only take chapters off the files its verdict marked; a protected or
            // already good file inside the volume's span keeps its chapter.
            displaceableFileIds: mode == TorrentImportMode.Replace &&
                                 upgrade is { ReplacedFileIds.Count: > 0 } or { AutoApproved: true }
                ? upgrade.ReplacedFileIds.ToHashSet()
                : null,
            language: upgrade?.Language);

        var importedRows = await ImportedRowsAsync(series, imported, ct);
        var hash = ReleaseInfoOf(item)?.TorrentHash;
        foreach (var row in importedRows)
        {
            if (hash is not null) row.ReleaseHash = hash;

            archives.Invalidate(row.Id);
        }

        await db.SaveChangesAsync(ct);

        var (deleted, groupId) = mode == TorrentImportMode.Replace
            ? await TrashSupersededAsync(series, rootFolder.Path, backedBefore, item,
                importedRows.Select(r => r.Id).ToHashSet(), ct)
            : (0, null);

        // An auto-grab is blocked only while its row is live, so one that left a chapter on a file it was
        // grabbed to replace (a name that parses to nothing, a volume the linker cannot place) was the
        // search's top pick again a week later and downloaded whole every time. Applying it again would
        // change nothing, so the release is declined.
        if (upgrade is { ProposalId: null, AutoApproved: false, ReplacedFileIds.Count: > 0 } && item.QueuedByUserId is null)
        {
            var replaced = upgrade.ReplacedFileIds;
            if (await db.Chapters.AnyAsync(c => c.SeriesId == series.Id && c.ChapterFileId != null &&
                                                replaced.Contains(c.ChapterFileId.Value), ct))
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
            "Imported torrent '{Title}': {Files} file(s) ({Hardlinked} hardlinked), {Linked} linked to chapters, " +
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

    internal static void MoveInto(string source, string target, bool allowLinkFallback = true)
    {
        var outcome = SameVolumeMove.Move(source, target, allowLinkFallback);
        if (SameVolumeMove.Done(outcome, source, target)) return;

        if (outcome.Result != MoveResult.CrossVolume)
        {
            throw outcome.Error ?? new IOException($"Could not move {Path.GetFileName(source)}");
        }

        FileLinker.Place(source, target, preferHardlink: false);
        File.Delete(source);
    }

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
            return;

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

    public async Task ApplyNamingAsync(Series series, IReadOnlyList<string> importedPaths, CancellationToken ct)
    {
        if (importedPaths.Count == 0) return;

        // Gated here rather than at the two call sites so the unattended job and the reviewed
        // queue import can't disagree about it. A scene release's own name usually carries more
        // than the chapter format can express (edition, group, year), so "keep it" is a real
        // answer, and it's the one importing a series from disk has always given.
        if (await settings.GetAsync(SettingKeys.LibraryRenameImportedFiles, ct) == "false") return;

        // Resolved by path rather than returned by the linker: LinkFilesAsync answers with counts,
        // and these files sit directly in the series folder, which is exactly how it stored them.
        var relativePaths = importedPaths
            .Select(path => Path.Combine(series.FolderName, Path.GetFileName(path))).ToList();

        // RenameFilesAsync takes no lock of its own: the public RenameAsync holds it around the same code.
        SeriesRenameResult result;
        using (await SeriesLocks.SeriesAsync(series.Id, ct))
        {
            var fileIds = await db.ChapterFiles
                .Where(f => f.SeriesId == series.Id && relativePaths.Contains(f.RelativePath)).Select(f => f.Id)
                .ToListAsync(ct);
            result = await seriesRenameService.RenameFilesAsync(series.Id, fileIds, ct);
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
            .Select(path => Path.Combine(series.FolderName, Path.GetFileName(path))).ToList();
        return await db.ChapterFiles
            .Where(f => f.SeriesId == series.Id && relativePaths.Contains(f.RelativePath)).ToListAsync(ct);
    }

    private async Task<(int Trashed, Guid? GroupId)> TrashSupersededAsync(
        Series series, string rootPath, IReadOnlyList<BackedChapter> backedBefore, DownloadQueueItem item,
        IReadOnlySet<int> importedFileIds, CancellationToken ct)
    {
        var backedNow = await db.Chapters
            .Where(c => c.SeriesId == series.Id && c.ChapterFileId != null)
            .Select(c => new { c.Id, FileId = c.ChapterFileId!.Value })
            .ToDictionaryAsync(c => c.Id, c => c.FileId, ct);

        var nowFiles = backedNow.Values.ToHashSet();
        var superseded = backedBefore.Select(b => b.FileId).Distinct().Where(id => !nowFiles.Contains(id)).ToList();
        if (superseded.Count == 0) return (0, null);

        var rows = await db.ChapterFiles
            .Where(f => f.SeriesId == series.Id && superseded.Contains(f.Id)).ToListAsync(ct);
        var evaluator = await evaluation.ForSeriesAsync(series.Id, ct);
        var releaseInfo = ReleaseInfoOf(item);
        var groupId = Guid.NewGuid();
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
                .OrderBy(b => b.Number is null).ThenBy(b => b.Number).ThenBy(b => b.ChapterId).ToList();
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

        return trashed > 0 ? (trashed, (Guid?)groupId) : (0, null);
    }

    private async Task<QualitySnapshot> AfterSnapshotAsync(
        string rootPath, int fileId, string? language, ReleaseInfo? releaseInfo, UpgradeEvaluator? evaluator,
        CancellationToken ct)
    {
        var file = await db.ChapterFiles.FirstOrDefaultAsync(f => f.Id == fileId, ct);
        if (file is null)
        {
            return new QualitySnapshot { SourceName = $"torrent:{releaseInfo?.Indexer}", ReleaseName = releaseInfo?.Title };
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

    public async Task<VolumeGuardFailure?> CheckVolumeGuardAsync(
        DownloadQueueItem item, Series series, string contentPath, TorrentImportPlan plan, CancellationToken ct)
    {
        if (TorrentUpgradeInfo.Parse(item.UpgradeInfoJson) is not { } upgrade) return null;

        var byName = SourcesOf(plan, contentPath).ToDictionary(s => s.Name, s => s, StringComparer.Ordinal);
        var files = await db.ChapterFiles.AsNoTracking().Where(f => f.SeriesId == series.Id).ToDictionaryAsync(f => f.Id, ct);
        var tolerance = (await evaluation.ForSeriesAsync(series.Id, ct))?.Profile.PageTolerancePercent ?? 10;
        var replaced = upgrade.ReplacedFileIds.ToHashSet();
        var skipped = plan.SuggestedSkips.ToHashSet(StringComparer.Ordinal);

        // Every file that would take chapters off a replaced file is measured, volume or chapter.
        foreach (var planned in plan.Files.Where(f => !skipped.Contains(f.FileName)))
        {
            if (!planned.Replaces.Any(r => replaced.Contains(r.ChapterFileId)) ||
                !byName.TryGetValue(planned.FileName, out var source))
                continue;

            var measured = Measure(source, ct);
            if (measured?.MedianWidth is null)
                return new VolumeGuardFailure(planned.FileName, UpgradeReasons.Unmeasurable);

            var expected = planned.Replaces
                .Select(r => r.ChapterFileId).Where(replaced.Contains).Distinct()
                .Select(id => files.GetValueOrDefault(id))
                .Where(f => f is not null && !ReleaseNameParser.ParseFileName(f.RelativePath).IsVolume)
                .Sum(f => f!.PageCount ?? 0);
            if (measured.PageCount < expected * (1 - tolerance / 100.0))
                return new VolumeGuardFailure(planned.FileName, UpgradeReasons.FewerPages);
        }

        return null;
    }

    public async Task<UnattendedDecision> DecideUnattendedAsync(
        DownloadQueueItem item, Series series, string contentPath, TorrentImportPlan plan, CancellationToken ct)
    {
        if (TorrentUpgradeInfo.Parse(item.UpgradeInfoJson) is not { Outcome: TorrentUpgradeOutcomes.Pending } upgrade)
            return new UnattendedDecision(plan.HasConflicts, null, null);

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

        if (noneLeft) return new UnattendedDecision(true, null, null);

        // A proposal the user grabbed waits for them with the plan filled in; only the search's own
        // auto-grabs, and proposals Maki approved itself under the automatic approval rule, replace
        // files unattended. Both pass the volume guard below first.
        if (!upgrade.AutoApproved && (upgrade.ProposalId is not null || upgrade.ReplacedFileIds.Count == 0))
            return new UnattendedDecision(plan.HasConflicts, null, null);

        if (await CheckVolumeGuardAsync(item, series, contentPath, plan, ct) is { } failure)
        {
            ParkForGuard(item, failure);
            return new UnattendedDecision(true, failure, null);
        }

        return new UnattendedDecision(false, null, plan.SuggestedSkips.ToHashSet(StringComparer.Ordinal));
    }

    private static IReadOnlyList<ComicSource> SourcesOf(TorrentImportPlan plan, string contentPath) =>
        plan.Sources.Count > 0 ? plan.Sources : ScanSplittingPacks(contentPath);

    internal static List<ComicSource> ScanSplittingPacks(string contentPath)
    {
        var scanned = ComicSourceScanner.Scan(contentPath);
        var split = scanned.Select(VolumePackSplitter.Split).ToList();
        var clashing = split
            .SelectMany(parts => parts)
            .GroupBy(s => Path.GetFileNameWithoutExtension(s.Name), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. scanned.Zip(split, (whole, parts) =>
                parts.Count > 1 && parts.Any(p => clashing.Contains(Path.GetFileNameWithoutExtension(p.Name)))
                    ? [whole]
                    : parts).SelectMany(parts => parts)
        ];
    }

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
                return ChapterFileMeasurer.MeasureArchive(source.Path, GuardSamplePages, ct);

            if (source.Kind == ComicSourceKind.LooseImages && source.Pages.Count > 0)
            {
                var step = Math.Max(1, source.Pages.Count / GuardSamplePages);
                var sample = new List<(string Name, byte[] Bytes)>();
                for (var i = 0; i < source.Pages.Count && sample.Count < GuardSamplePages; i += step)
                {
                    var page = Path.Combine(source.Path, source.Pages[i]);
                    if (File.Exists(page)) sample.Add((source.Pages[i], File.ReadAllBytes(page)));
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

    public static List<Chapter> ChaptersCoveredBy(
        List<Chapter> chapters, ParsedReleaseFile parsed, IReadOnlyList<string> pages,
        IReadOnlySet<int>? volumeFileIds = null, string? fileName = null)
    {
        // On a series with several languages a file backs the rows of its own language only, as the
        // linker decides it. Without a file name every language counts.
        var languages = fileName is null
            ? null
            : ChapterFileLanguage.FromName(fileName, ChapterFileLanguage.SeriesLanguages(chapters));
        if (parsed.IsVolume) languages = ChapterFileLanguage.ForVolume(languages);

        if (languages is not null) chapters = chapters.Where(c => ChapterFileLanguage.Allows(languages, c)).ToList();

        if (volumeFileIds is { Count: > 0 })
        {
            chapters = chapters.Where(c => c.ChapterFileId is not { } fileId || !volumeFileIds.Contains(fileId)).ToList();
        }
        if (parsed.IsChapter) return chapters.Where(c => c.Number == parsed.Number).ToList();

        if (!parsed.IsVolume) return [];

        var end = parsed.VolumeEnd ?? parsed.Volume;
        var contained = VolumeChapterScanner.ChaptersInNames(pages).ToHashSet();
        bool InRange(Chapter c) => c.Volume >= parsed.Volume && c.Volume <= end;
        var listsContents = VolumeChapterScanner.ListsContents(contained, chapters.Where(InRange).Select(c => c.Number));
        return chapters
            .Where(c => (c.Number is { } n && contained.Contains(n)) ||
                        (InRange(c) && (c.ChapterFileId is null ? !listsContents : contained.Count == 0)))
            .ToList();
    }

    private static string Label(Chapter chapter) =>
        chapter.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? chapter.Title ?? "?";

    private static string? ParsedLabel(ParsedReleaseFile parsed)
    {
        if (parsed.IsChapter)
        {
            return $"Ch.{parsed.Number!.Value.ToString("0.###", CultureInfo.InvariantCulture)}";
        }

        if (!parsed.IsVolume) return null;

        return parsed.VolumeEnd is { } end && end != parsed.Volume
            ? $"Vol.{parsed.Volume}-{end}"
            : $"Vol.{parsed.Volume}";
    }

    public static ReleaseInfo? ReleaseInfoOf(DownloadQueueItem item) =>
        item.ReleaseInfoJson is null ? null : JsonSerializer.Deserialize<ReleaseInfo>(item.ReleaseInfoJson);
}

public sealed class TorrentPollState(TimeProvider time)
{
    public static readonly TimeSpan RecheckWhileIdle = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RecheckRemovalsWhileIdle = TimeSpan.FromMinutes(30);

    private long _generation;
    private long _idleGeneration = -1;
    private long _idleSinceTicks;

    public long Generation => Interlocked.Read(ref _generation);

    public bool CanSkip =>
        Interlocked.Read(ref _idleGeneration) == Interlocked.Read(ref _generation) &&
        time.GetUtcNow().UtcTicks - Interlocked.Read(ref _idleSinceTicks) < RecheckWhileIdle.Ticks;

    public void MarkIdle(long generation)
    {
        Interlocked.Exchange(ref _idleSinceTicks, time.GetUtcNow().UtcTicks);
        Interlocked.Exchange(ref _idleGeneration, generation);
    }

    public void TorrentAdded() => Interlocked.Increment(ref _generation);

    private long _removalGeneration;
    private long _removalIdleGeneration = -1;
    private long _removalIdleSinceTicks;

    public long RemovalGeneration => Interlocked.Read(ref _removalGeneration);

    public bool CanSkipRemovals =>
        Interlocked.Read(ref _removalIdleGeneration) == Interlocked.Read(ref _removalGeneration) &&
        time.GetUtcNow().UtcTicks - Interlocked.Read(ref _removalIdleSinceTicks) < RecheckRemovalsWhileIdle.Ticks;

    public void MarkRemovalsIdle(long generation)
    {
        Interlocked.Exchange(ref _removalIdleSinceTicks, time.GetUtcNow().UtcTicks);
        Interlocked.Exchange(ref _removalIdleGeneration, generation);
    }

    public void RemovalMarked() => Interlocked.Increment(ref _removalGeneration);
}
