using System.Globalization;
using System.Text.Json;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Import;
using Maki.Core.Metadata;
using Maki.Core.Naming;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Core.Storage;
using Maki.Core.Tags;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class ImportStage
{
    public const string FetchingMetadata = "fetchingMetadata";
    public const string RenamingFolder = "renamingFolder";
    public const string MergingFolder = "mergingFolder";
    public const string DownloadingCover = "downloadingCover";
    public const string AddingFiles = "addingFiles";
    public const string UpdatingComicInfo = "updatingComicInfo";
    public const string LinkingFiles = "linkingFiles";
    public const string Imported = "imported";
    public const string Failed = "failed";
}

public record ImportScanCandidate(string FolderName, string CleanedTitle, int ComicCount, int RecognizedCount,
    IReadOnlyList<MetadataSearchResult> Matches, int? ExistingSeriesId = null, string Kind = ImportCandidateKind.New,
    string? MatchSource = null, string? MatchHint = null, IReadOnlyList<string>? LooseFiles = null,
    string? LocalTitle = null);

public static class ImportMatchSource
{
    public const string Link = "link";

    public const string ComicInfo = FolderHintOrigin.ComicInfo;
    public const string SeriesJson = FolderHintOrigin.SeriesJson;

    public const string Folder = "folder";

    public const string Library = "library";
}

public record ImportRequestItem(
    string FolderName, string MetadataProviderId, IReadOnlyList<string>? LooseFiles = null, string? LocalTitle = null)
{
    public bool IsLocal => string.IsNullOrEmpty(MetadataProviderId) && !string.IsNullOrWhiteSpace(LocalTitle);
}

public record ImportResult(string FolderName, bool Success, string? Error, int? SeriesId = null,
    string? NewFolderName = null, int FilesLinked = 0, int FilesUnrecognized = 0,
    IReadOnlyList<string>? Warnings = null, IReadOnlyList<ImportSkippedFile>? Skipped = null, int FilesAdded = 0,
    bool LinkPending = false);

public record ImportSkippedFile(string Name, string Reason);

public static class ImportSkipReason
{
    public const string Unreadable = "unreadable";

    public const string NoMatchingChapter = "noMatchingChapter";

    public const string Unrecognized = "unrecognized";

    public const string Duplicate = "duplicate";

    public const string LeftBehind = "leftBehind";
}

public class LibraryImportService(MakiDbContext db, IEnumerable<IMetadataProvider> metadataProviders,
    CoverService coverService, CbzLinkService cbzLinkService, SourceMatchQueue sourceMatchQueue,
    EventBroadcaster events, IAppSettings appSettings, NamingService naming, StatsEventService stats,
    SeriesIdentityService identity, ILocalizer localizer, ICurrentUser currentUser, SeriesArchiveService archive,
    ILogger<LibraryImportService> logger, LibraryImportResolver? resolver = null, AutoTagRuleService? autoTags = null)
{
    public static List<List<int>> ImportLanes(IReadOnlyList<ImportRequestItem> items)
    {
        var parent = Enumerable.Range(0, items.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);

        var byProvider = new Dictionary<string, int>(StringComparer.Ordinal);
        var byFolder = new Dictionary<string, int>(LibraryPaths.FolderComparer);
        for (var i = 0; i < items.Count; i++)
        {
            if (!items[i].IsLocal && !byProvider.TryAdd(items[i].MetadataProviderId, i))
                parent[Find(i)] = Find(byProvider[items[i].MetadataProviderId]);

            if (!byFolder.TryAdd(items[i].FolderName, i)) parent[Find(i)] = Find(byFolder[items[i].FolderName]);
        }

        return Enumerable.Range(0, items.Count).GroupBy(Find).Select(g => g.ToList()).ToList();
    }

    public async Task<List<ImportScanCandidate>> ScanAsync(int rootFolderId, CancellationToken ct = default)
    {
        if (!currentUser.AllRootFolders && !currentUser.RootFolderIds.Contains(rootFolderId))
            throw new InvalidOperationException("Root folder not found");

        var rootFolder = await db.RootFolders.FindAsync([rootFolderId], ct)
            ?? throw new InvalidOperationException("Root folder not found");

        // A folder is "claimed" once any series has files in it: its own folder, or the original
        // folder a keep-new-standard import left the files in while FolderName moved on. A series
        // that was added but never downloaded stays importable so files dropped into its folder
        // can be linked in without re-adding it.
        var seriesInRoot = await db.Series.AsNoTracking().Where(s => s.RootFolderId == rootFolderId).ToListAsync(ct);
        var rootSeriesIds = seriesInRoot.Select(s => s.Id).ToList();
        var files = await db.ChapterFiles
            .Where(f => rootSeriesIds.Contains(f.SeriesId))
            .Select(f => new { f.SeriesId, f.RelativePath })
            .ToListAsync(ct);
        var idsWithFiles = files.Select(f => f.SeriesId).ToHashSet();
        var claimed = seriesInRoot
            .Where(s => idsWithFiles.Contains(s.Id)).Select(s => s.FolderName)
            .Concat(files.Select(f => LibraryPaths.TopFolder(f.RelativePath)).OfType<string>())
            .ToHashSet(LibraryPaths.FolderComparer);
        var withoutFiles = new Dictionary<string, Series>(LibraryPaths.FolderComparer);
        foreach (var series in seriesInRoot.Where(s => !idsWithFiles.Contains(s.Id)))
            withoutFiles.TryAdd(series.FolderName, series);

        // Dismissed by hand ("Extras", "Art"): skipped before the folder is listed or searched.
        var ignored = (await db.ImportIgnoredFolders
                .Where(x => x.RootFolderId == rootFolderId)
                .Select(x => x.FolderName)
                .ToListAsync(ct))
            .ToHashSet(LibraryPaths.FolderComparer);

        var provider = metadataProviders.First();
        var dirs = ImportFolders(rootFolder.Path, claimed, ignored, await OtherRootPathsAsync(rootFolder, ct));
        var loose = LooseFileGroups(rootFolder.Path);
        var candidates = new ImportScanCandidate?[dirs.Count + loose.Count];

        // Listing a folder's archives and searching its title are independent per folder and touch
        // no DbContext, so a large root does not have to pay for them one at a time.
        await Parallel.ForEachAsync(
            Enumerable.Range(0, candidates.Length),
            new ParallelOptions { MaxDegreeOfParallelism = ScanConcurrency, CancellationToken = ct },
            async (index, itemCt) => candidates[index] = index < dirs.Count
                ? await ScanFolderAsync(dirs[index].Dir, dirs[index].Name, provider, withoutFiles, itemCt)
                : await ScanLooseGroupAsync(rootFolder.Path, loose[index - dirs.Count], provider, itemCt));

        return await ResolveByTopMatchAsync(candidates.OfType<ImportScanCandidate>().ToList(), ct);
    }

    private async Task<List<ImportScanCandidate>> ResolveByTopMatchAsync(
        List<ImportScanCandidate> candidates, CancellationToken ct)
    {
        static int? TopMatchId(ImportScanCandidate c) =>
            c.ExistingSeriesId is null && c.Matches.Count > 0 &&
            int.TryParse(c.Matches[0].ProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? id
                : null;

        var ids = candidates.Select(TopMatchId).OfType<int>().Distinct().ToList();
        if (ids.Count == 0) return candidates;

        var series = await db.Series.AsNoTracking()
            .Where(s => s.MangaBakaId != null && ids.Contains(s.MangaBakaId.Value) && s.ArchivedAt != null &&
                        !db.ChapterFiles.Any(f => f.SeriesId == s.Id))
            .ToListAsync(ct);
        var byId = series
            .GroupBy(s => s.MangaBakaId!.Value).ToDictionary(g => g.Key, g => g.OrderBy(s => s.Id).First());
        return candidates
            .Select(c => TopMatchId(c) is { } id && byId.TryGetValue(id, out var existing)
                ? c with { ExistingSeriesId = existing.Id, Kind = KindOf(existing) }
                : c)
            .ToList();
    }

    private const int ScanConcurrency = 4;

    internal const int MaxGroupingDepth = 2;

    internal sealed record ImportFolder(string Dir, string Name);

    internal static List<ImportFolder> ImportFolders(
        string rootPath, IReadOnlySet<string> claimed, IReadOnlySet<string> ignored, IReadOnlyList<string>? otherRoots = null)
    {
        var found = new List<ImportFolder>();
        Walk(rootPath, null, 0);
        return found;

        void Walk(string dir, string? prefix, int depth)
        {
            foreach (var child in Directory.GetDirectories(dir).Order(StringComparer.Ordinal))
            {
                var leaf = Path.GetFileName(child);
                var name = prefix is null ? leaf : $"{prefix}/{leaf}";
                if (leaf.StartsWith('.') || LibraryPaths.IsLink(child) || ignored.Contains(name) ||
                    (prefix is null && claimed.Contains(leaf)) ||
                    otherRoots?.Any(other =>
                        RootFolderPathService.Under(other, child) || RootFolderPathService.Under(child, other)) == true)
                    continue;

                if (depth < MaxGroupingDepth && IsGroupingFolder(child)) Walk(child, name, depth + 1);
                else found.Add(new ImportFolder(child, name));
            }
        }
    }

    internal static bool IsGroupingFolder(string dir)
    {
        try
        {
            if (Directory.EnumerateFiles(dir).Any(f =>
                    ComicSourceScanner.IsArchive(f) || ComicFile.IsPdf(f) || CbzReader.IsImage(f)))
                return false;

            var children = Directory.GetDirectories(dir)
                .Where(d => !Path.GetFileName(d).StartsWith('.') && !LibraryPaths.IsLink(d)).ToList();
            if (children.Count == 0 ||
                children.Any(d => Directory.EnumerateFiles(d).Any(CbzReader.IsImage)))
                return false;

            var numbered = children.Count(d => ReleaseNameParser.ParseFileName(Path.GetFileName(d)).IsRecognized);
            if (numbered * 2 > children.Count) return false;

            var own = Path.GetFileName(dir);
            return !children.All(d => IsEditionFolder(Path.GetFileName(d))) &&
                   !children.Any(d => ComicsNameSeries(d, own));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static readonly HashSet<string> EditionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "edition", "editions", "digital", "omnibus", "deluxe", "colored", "coloured", "fullcolor",
        "raw", "raws", "scans", "scanlation", "vizbig", "kanzenban", "webrip",
    };

    private static bool IsEditionFolder(string leaf) =>
        (leaf.StartsWith('[') && leaf.EndsWith(']')) || (leaf.StartsWith('(') && leaf.EndsWith(')')) ||
        leaf.Split([' ', '-', '_', '.', '(', ')', '[', ']'], StringSplitOptions.RemoveEmptyEntries).Any(EditionWords.Contains);

    private static bool ComicsNameSeries(string dir, string series)
    {
        var key = SeriesKey(series);
        return key.Length > 0 && Directory.EnumerateFiles(dir)
            .Where(f => ComicSourceScanner.IsArchive(f) || ComicFile.IsPdf(f)).Take(3)
            .Any(f => LooseSeriesName(Path.GetFileName(f)) is { } name && SeriesKey(name) == key);

        static string SeriesKey(string name) =>
            new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    internal sealed record LooseGroup(string FolderName, string SeriesName, List<string> Files);

    internal static List<LooseGroup> LooseFileGroups(string rootPath)
    {
        List<string> files;
        HashSet<string> taken;
        try
        {
            files = Directory.EnumerateFiles(rootPath)
                .Where(f => !Path.GetFileName(f).StartsWith('.') && !LibraryPaths.IsLink(f) &&
                            (ComicSourceScanner.IsArchive(f) || ComicFile.IsPdf(f)))
                .Order(StringComparer.Ordinal).ToList();
            taken = Directory.GetFileSystemEntries(rootPath)
                .Select(Path.GetFileName).OfType<string>().ToHashSet(LibraryPaths.FolderComparer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var groups = new List<LooseGroup>();
        foreach (var group in files
                     .Select(f => (File: Path.GetFileName(f), Series: LooseSeriesName(Path.GetFileName(f))))
                     .Where(x => x.Series is not null)
                     .GroupBy(x => x.Series!, StringComparer.OrdinalIgnoreCase))
        {
            var name = group.First().Series!;
            var folder = name;
            for (var n = 2; taken.Contains(folder); n++)
            {
                folder = $"{name} ({n})";
            }

            taken.Add(folder);
            groups.Add(new LooseGroup(folder, name, group.Select(x => x.File).ToList()));
        }

        return groups;
    }

    private static readonly HashSet<char> UnsafeInFolderNames =
        [.. Path.GetInvalidFileNameChars(), '/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    internal static string? LooseSeriesName(string fileName)
    {
        var bare = ComicSourceScanner.IsArchive(fileName) || ComicFile.IsPdf(fileName)
            ? Path.GetFileNameWithoutExtension(fileName)
            : fileName;
        var parsed = ReleaseTitleParser.Parse(bare);
        var title = parsed.TitleWithoutTrailingNumber ?? parsed.TitleCandidates.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(title)) return null;

        var safe = new string(title.Select(c => UnsafeInFolderNames.Contains(c) ? ' ' : c).ToArray());
        safe = string.Join(' ', safe.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        return safe.Length == 0 ? null : safe;
    }

    private async Task<ImportScanCandidate?> ScanLooseGroupAsync(
        string rootPath, LooseGroup group, IMetadataProvider provider, CancellationToken ct)
    {
        var comics = new List<ComicSource>();
        foreach (var file in group.Files)
        {
            try { comics.AddRange(ComicSourceScanner.Scan(Path.Combine(rootPath, file))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Skipping unreadable file {File} in the import scan", file);
            }
        }

        if (comics.Count == 0) return null;

        var recognized = comics.Count(c => ReleaseNameParser.ParseFileName(c.Name).IsRecognized);
        // No series.json: the root's own would describe every loose file at once.
        var (matches, source, hint, named) = await FindMatchesAsync(null, comics, group.SeriesName, provider, ct);
        return new ImportScanCandidate(
            group.FolderName, group.SeriesName, comics.Count, recognized, matches, null, ImportCandidateKind.New,
            source, hint, group.Files, named ?? group.SeriesName);
    }

    public async Task<List<ImportIgnoredFolder>> IgnoredFoldersAsync(int rootFolderId, CancellationToken ct) =>
        CanSeeRoot(rootFolderId)
            ? await db.ImportIgnoredFolders
                .AsNoTracking().Where(x => x.RootFolderId == rootFolderId).OrderBy(x => x.FolderName).ToListAsync(ct)
            : [];

    public async Task<string?> IgnoreFolderAsync(int rootFolderId, string folderName, CancellationToken ct)
    {
        if (!CanSeeRoot(rootFolderId) || !await db.RootFolders.AnyAsync(r => r.Id == rootFolderId, ct))
            return "error.series.rootFolderNotFound";

        if (!IsImportFolderPath(folderName)) return "error.libraryImport.invalidFolderName";

        // The unique index compares exactly, while folder names ignore case, so "Extras" and
        // "extras" ignored at once would both get in without this.
        await IgnoreGate.WaitAsync(ct);
        try
        {
            if (!await IsIgnoredAsync(rootFolderId, folderName, ct))
                await InsertIgnoredFolderAsync(rootFolderId, folderName, ct);
        }
        finally
        {
            IgnoreGate.Release();
        }

        return null;
    }

    private static readonly SemaphoreSlim IgnoreGate = new(1, 1);

    private async Task<bool> IsIgnoredAsync(int rootFolderId, string folderName, CancellationToken ct) =>
        (await db.ImportIgnoredFolders
            .AsNoTracking()
            .Where(x => x.RootFolderId == rootFolderId)
            .Select(x => x.FolderName)
            .ToListAsync(ct))
        .Contains(folderName, LibraryPaths.FolderComparer);

    internal async Task InsertIgnoredFolderAsync(int rootFolderId, string folderName, CancellationToken ct)
    {
        var row = new ImportIgnoredFolder
        {
            RootFolderId = rootFolderId, FolderName = folderName, CreatedAt = DateTime.UtcNow,
        };
        db.ImportIgnoredFolders.Add(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(row).State = EntityState.Detached;
            if (!await IsIgnoredAsync(rootFolderId, folderName, ct)) throw;
        }
    }

    public async Task<bool> UnignoreFolderAsync(int id, CancellationToken ct)
    {
        var row = await db.ImportIgnoredFolders.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null || !CanSeeRoot(row.RootFolderId)) return false;

        db.ImportIgnoredFolders.RemoveRange((await db.ImportIgnoredFolders
                .Where(x => x.RootFolderId == row.RootFolderId)
                .ToListAsync(ct))
            .Where(x => LibraryPaths.FolderComparer.Equals(x.FolderName, row.FolderName)));
        await db.SaveChangesAsync(ct);
        return true;
    }

    private bool CanSeeRoot(int rootFolderId) =>
        currentUser.AllRootFolders || currentUser.RootFolderIds.Contains(rootFolderId);

    private static bool IsPlainFolderName(string? folderName) =>
        !string.IsNullOrEmpty(folderName) &&
        Path.GetFileName(folderName) == folderName &&
        !folderName.Contains('\\') && folderName.Trim('.', ' ').Length > 0;

    internal static bool IsImportFolderPath(string? folderName) =>
        !string.IsNullOrEmpty(folderName) &&
        folderName.Split('/') is var segments &&
        segments.Length <= MaxGroupingDepth + 1 && segments.All(IsPlainFolderName);

    internal static string LeafOf(string folderName) => folderName[(folderName.LastIndexOf('/') + 1)..];

    internal static bool IsNested(string folderName) => folderName.Contains('/');

    private async Task<ImportScanCandidate?> ScanFolderAsync(
        string dir, string folderName, IMetadataProvider provider, IReadOnlyDictionary<string, Series> withoutFiles,
        CancellationToken ct)
    {
        IReadOnlyList<ComicSource> comics;
        try { comics = ComicSourceScanner.Scan(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // lost+found on a mount root, System Volume Information on a drive root: one folder
            // the process cannot read must not fail the whole scan.
            logger.LogWarning(ex, "Skipping unreadable folder {Folder} in the import scan", dir);
            return null;
        }

        if (comics.Count == 0)
        {
            // Nothing here to import: the empty folder Maki made when a series was added, or a
            // folder of covers, notes or anything else that is not a comic. Not worth a search.
            return null;
        }

        var existing = withoutFiles.GetValueOrDefault(folderName);

        var recognized = comics.Count(c => ReleaseNameParser.ParseFileName(c.Name).IsRecognized);
        var cleanedTitle = ReleaseNameParser.CleanFolderTitle(LeafOf(folderName));

        if (existing?.MangaBakaId is { } mangaBakaId)
        {
            // Importing matches the series by provider id, so offering anything else would
            // add a second copy instead of filling this one.
            IReadOnlyList<MetadataSearchResult> own =
            [
                new MetadataSearchResult(mangaBakaId.ToString(CultureInfo.InvariantCulture), existing.Title,
                    null, existing.Year, existing.Status, null, null)
            ];
            return new ImportScanCandidate(
                folderName, cleanedTitle, comics.Count, recognized, own, existing.Id, KindOf(existing),
                ImportMatchSource.Library);
        }

        var (matches, source, hint, named) = await FindMatchesAsync(dir, comics, cleanedTitle, provider, ct);
        return new ImportScanCandidate(
            folderName, cleanedTitle, comics.Count, recognized, matches, existing?.Id, KindOf(existing), source, hint,
            LocalTitle: named ?? cleanedTitle);
    }

    private const int MaxMatches = 5;

    private async Task<(IReadOnlyList<MetadataSearchResult> Matches, string? Source, string? Hint, string? Named)> FindMatchesAsync(
        string? dir, IReadOnlyList<ComicSource> comics, string cleanedTitle, IMetadataProvider provider,
        CancellationToken ct)
    {
        var hints = FolderMetadataHints.Read(dir, comics);
        var found = new List<(MetadataSearchResult Match, string Source, string? Hint)>();

        if (resolver is not null && hints.WebLinks.Count > 0)
        {
            try
            {
                if (await resolver.ResolveLinksAsync(hints.WebLinks, ct) is var (linked, link))
                    found.Add((linked, ImportMatchSource.Link, link));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not resolve the web links in {Folder}", dir);
            }
        }

        var hintName = hints.SeriesName is { } name &&
                       !string.Equals(ReleaseNameParser.CleanFolderTitle(name), cleanedTitle,
                           StringComparison.OrdinalIgnoreCase)
            ? name
            : null;
        if (hintName is not null)
            found.AddRange((await SearchAsync(hintName)).Select(m => (m, hints.NameOrigin!, (string?)hintName)));

        found.AddRange((await SearchAsync(cleanedTitle)).Select(m => (m, ImportMatchSource.Folder, (string?)null)));

        var distinct = found
            .GroupBy(f => f.Match.ProviderId, StringComparer.Ordinal).Select(g => g.First()).Take(MaxMatches)
            .ToList();
        return distinct.Count == 0
            ? ([], null, null, hints.SeriesName)
            : (distinct.Select(d => d.Match).ToList(), distinct[0].Source, distinct[0].Hint, hints.SeriesName);

        async Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query)
        {
            try
            {
                // Deliberately unfiltered: this names folders that are already sitting in the
                // caller's own root folder, so a ceiling here hides nothing they cannot already see
                // and would instead leave those folders permanently unmatchable, with nothing on
                // screen to say why. The ceiling governs discovering new series, not adopting files.
                return (await provider.SearchAsync(query, ContentRating.Pornographic, ct)).Take(MaxMatches).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Metadata search failed for {Title}", query);
                return [];
            }
        }
    }

    private SeriesMetadata? LocalMetadataOf(ImportRequestItem item, string rootPath, string sourceDir)
    {
        var title = item.LocalTitle?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > LocalSeriesMetadata.MaxTitleLength) return null;

        var comics = item.LooseFiles is { Count: > 0 } loose && !Directory.Exists(sourceDir)
            ? loose.Select(f => LibraryPaths.ResolveNoLinks(rootPath, f))
                .OfType<string>().SelectMany(ScanOrEmpty).ToList()
            : ScanOrEmpty(sourceDir);
        return LocalSeriesMetadata.From(title, FolderMetadataHints.FirstComicInfo(comics));
    }

    private IReadOnlyList<ComicSource> ScanOrEmpty(string dir)
    {
        try { return Directory.Exists(dir) || File.Exists(dir) ? ComicSourceScanner.Scan(dir) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not list {Folder} for a local import", dir);
            return [];
        }
    }

    private async Task StoreLocalCoverAsync(Series series, string dir, CancellationToken ct)
    {
        if (LocalSeriesMetadata.FindCover(dir, ScanOrEmpty(dir)) is not { } bytes) return;

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            series.CoverPath = await coverService.StoreUploadedCoverAsync(series.Id, stream, ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not make a cover for {Title} from {Folder}", series.Title, dir);
        }
    }

    private async Task<List<string>> OtherRootPathsAsync(RootFolder root, CancellationToken ct)
    {
        var self = RootFolderPathService.Normalize(root.Path);
        return (await db.RootFolders.IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.Id != root.Id)
                .Select(r => r.Path)
                .ToListAsync(ct))
            .Select(RootFolderPathService.Normalize).OfType<string>()
            .Where(other => self is not null && RootFolderPathService.Under(other, self)).ToList();
    }

    private async Task<bool> FolderClaimedAsync(RootFolder rootFolder, string folderName, CancellationToken ct)
    {
        var rootFolderId = rootFolder.Id;
        var top = folderName.Split('/')[0];
        var seriesFolders = await db.Series.IgnoreQueryFilters()
            .Where(s => s.RootFolderId == rootFolderId).Select(s => s.FolderName).ToListAsync(ct);
        if (seriesFolders.Contains(top, LibraryPaths.FolderComparer)) return true;

        var forward = top + "/";
        var back = top + "\\";
        var seriesInRoot = db.Series.IgnoreQueryFilters().Where(s => s.RootFolderId == rootFolderId).Select(s => s.Id);
        return await db.ChapterFiles.IgnoreQueryFilters()
            .AnyAsync(f => seriesInRoot.Contains(f.SeriesId) &&
                           (f.RelativePath.StartsWith(forward) || f.RelativePath.StartsWith(back)), ct);
    }

    private static string KindOf(Series? existing) => existing switch
    {
        null => ImportCandidateKind.New,
        { ArchivedAt: not null } => ImportCandidateKind.Restore,
        _ => ImportCandidateKind.InLibrary,
    };

    public async Task<LibraryImportPlan> PlanAsync(int rootFolderId, ImportRequestItem item, CancellationToken ct = default)
    {
        var (rootFolder, sourceDir, sourceError) = await ResolveSourceAsync(rootFolderId, item, ct);
        if (sourceError is not null) return new LibraryImportPlan(item.FolderName, localizer.Get(sourceError));

        var metadata = item.IsLocal
            ? LocalMetadataOf(item, rootFolder.Path, sourceDir)
            : await metadataProviders.First().GetAsync(item.MetadataProviderId, ct);
        if (metadata is null)
            return new LibraryImportPlan(item.FolderName, localizer.Get("error.libraryImport.metadataLookupFailed"));

        var existingSeries = metadata.MangaBakaId is { } existingId
            ? await db.Series.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.MangaBakaId == existingId, ct)
            : null;
        if (existingSeries is not null &&
            (!await db.Series.AnyAsync(s => s.Id == existingSeries.Id, ct) ||
             await db.ChapterFiles.AnyAsync(f => f.SeriesId == existingSeries.Id, ct)))
        {
            return new LibraryImportPlan(item.FolderName,
                localizer.Get("error.libraryImport.alreadyInLibrary", new { title = metadata.Title }));
        }

        if (existingSeries?.ArchivedAt is not null && !currentUser.Has(MakiPermission.ArchiveSeries))
            return new LibraryImportPlan(item.FolderName, localizer.Get("error.series.archived"));

        if (existingSeries is null && await FolderClaimedAsync(rootFolder, item.FolderName, ct))
            return new LibraryImportPlan(item.FolderName, localizer.Get("error.libraryImport.folderOwnedByOtherSeries"));

        var series = existingSeries ?? SeriesMetadataMapper.NewFromMetadata(metadata);
        var standardName = await naming.BuildSeriesFolderNameAsync(series, ct);
        var namingMode = await GetFolderNamingModeAsync(ct);
        var otherFolders = await SeriesCreationService.SeriesFoldersInRootAsync(db, rootFolder.Id, existingSeries?.Id, ct);
        var decision = DecideFolder(
            namingMode, standardName, series.MangaBakaId, rootFolder.Path, sourceDir, item.FolderName, otherFolders,
            existingSeries?.FolderName);
        if (decision.ErrorKey is not null)
            return new LibraryImportPlan(item.FolderName, localizer.Get(decision.ErrorKey, decision.ErrorArgs));

        // Loose pages at the folder's root are named after the folder they are built in, which a
        // rename or merge has given the series' name by then.
        var plan = item.LooseFiles is { Count: > 0 } loose
            ? PlanLooseComics(rootFolder.Path, loose, sourceDir)
            : PlanComics(sourceDir,
                decision.Action is ImportFolderAction.Rename or ImportFolderAction.Merge ? decision.TargetName : null);
        var comics = plan.Comics.Select(c => (Comic: c, Name: Path.GetRelativePath(sourceDir, c.Target))).ToList();
        var skipped = plan.Unreadable
            .Select(f => new ImportSkippedFile(Path.GetRelativePath(sourceDir, f), ImportSkipReason.Unreadable))
            .Concat(plan.Duplicates
                .Select(f => new ImportSkippedFile(Path.GetRelativePath(sourceDir, f), ImportSkipReason.Duplicate)))
            .ToList();

        if (decision.Action == ImportFolderAction.Merge)
        {
            // A merge moves only the names the series folder does not have yet. What stays behind is
            // not imported, and the series folder's own comics are registered with the moved ones.
            var targetDir = TargetDirOf(rootFolder.Path, decision.TargetName);
            var leftBehind = comics
                .Where(c => File.Exists(Path.Combine(targetDir, Path.GetRelativePath(sourceDir, c.Comic.Source.Path))))
                .ToList();
            skipped.AddRange(leftBehind.Select(c =>
                new ImportSkippedFile(Path.GetRelativePath(sourceDir, c.Comic.Source.Path), ImportSkipReason.LeftBehind)));
            // After the move one scan of the series folder sees both sides, and it keeps one comic per
            // name the way ComicSourceScanner.Scan does: a ready CBZ over anything to repack.
            var merged = comics
                .Except(leftBehind)
                .Select(c => (c.Comic, c.Name, Moved: true))
                .Concat(PlanComics(targetDir).Comics
                    .Select(c => (Comic: c, Name: Path.GetRelativePath(targetDir, c.Target), Moved: false)))
                .GroupBy(c => Path.GetFileNameWithoutExtension(c.Comic.Source.Name), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(c => ComicSourceScanner.Preference(c.Comic.Source)).ToList()).ToList();
            skipped.AddRange(merged
                .SelectMany(g => g.Skip(1))
                .Where(c => c.Moved)
                .Select(c => new ImportSkippedFile(
                    Path.GetRelativePath(sourceDir, c.Comic.Source.Path), ImportSkipReason.Duplicate)));
            comics = merged.Select(g => (g[0].Comic, g[0].Name)).ToList();
        }

        var chapters = existingSeries is null
            ? []
            : await db.Chapters.AsNoTracking().Where(c => c.SeriesId == existingSeries.Id).ToListAsync(ct);
        var linkDeferred = chapters.Count == 0;
        var files = comics
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .Select(c =>
            {
                var parsed = ReleaseNameParser.ParseFileName(c.Comic.Target);
                // The link stage's lone-file rule: one file, one chapter, a name that says nothing.
                var lone = comics.Count == 1 && !parsed.IsRecognized && (linkDeferred || chapters.Count == 1);
                IReadOnlyList<string>? covered = linkDeferred
                    ? null
                    : lone
                        ? chapters.Select(ChapterLabel).ToList()
                        : TorrentImportService.ChaptersCoveredBy(chapters, parsed, c.Comic.Source.Pages, null, c.Name)
                            .Select(ChapterLabel).ToList();
                var unlinked = lone ? null
                    : !parsed.IsRecognized ? ImportSkipReason.Unrecognized
                    : covered is { Count: 0 } ? ImportSkipReason.NoMatchingChapter
                    : null;
                return new LibraryImportPlanFile(
                    c.Name,
                    Path.GetRelativePath(sourceDir, c.Comic.Source.Path),
                    c.Comic.Source.Entry,
                    JsonNamingPolicy.CamelCase.ConvertName(c.Comic.Source.Kind.ToString()),
                    c.Comic.Action,
                    c.Comic.Aside is null ? null : Path.GetRelativePath(sourceDir, c.Comic.Aside),
                    c.Comic.Source.Size,
                    parsed.Number?.ToString("0.###", CultureInfo.InvariantCulture),
                    parsed.Volume,
                    parsed.VolumeEnd,
                    covered,
                    unlinked,
                    lone);
            })
            .ToList();

        // Only a new series gets a cover written into its folder, and never over one already there; see ImportAsync.
        var writesCover = existingSeries is null && metadata.CoverUrl is not null &&
                          !File.Exists(Path.Combine(sourceDir, LibraryCoverFileName)) &&
                          await appSettings.GetAsync(SettingKeys.LibraryWriteCoverToFolder, ct) == "true";
        return new LibraryImportPlan(
            item.FolderName, null, metadata.Title, existingSeries?.Id, decision.Action, decision.TargetName,
            decision.SeriesFolderName, linkDeferred, files, skipped, writesCover, KindOf(existingSeries),
            item.LooseFiles?.Count ?? 0);
    }

    internal const string LibraryCoverFileName = "cover.jpg";

    private static string ChapterLabel(Chapter chapter) =>
        chapter.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? chapter.Title ?? "?";

    public async Task<ImportResult> ImportAsync(
        int rootFolderId, ImportRequestItem item, bool updateComicInfo = true, string? operationId = null,
        CancellationToken ct = default)
    {
        var (rootFolder, sourceDir, sourceError) = await ResolveSourceAsync(rootFolderId, item, ct);
        if (sourceError is not null) return new ImportResult(item.FolderName, false, localizer.Get(sourceError));

        if (item.LooseFiles is not { Count: > 0 } loose)
            return await ImportFolderAsync(rootFolder, sourceDir, item, updateComicInfo, operationId, [], ct);

        // Moved into their folder only now the import is confirmed, and moved back when it ends
        // without keeping anything, so a refused or failed import leaves the root as it was.
        var gathered = new List<string>();
        ImportResult result;
        try
        {
            GatherLooseFiles(rootFolder.Path, sourceDir, loose, gathered,
                UpgradeTrash.HardlinksHoldUpCached(rootFolder.Path, logger));
            result = await ImportFolderAsync(rootFolder, sourceDir, item, updateComicInfo, operationId, gathered, ct);
        }
        catch
        {
            UngatherLooseFiles(rootFolder.Path, sourceDir, gathered);
            throw;
        }

        if (!result.Success && result.SeriesId is null) UngatherLooseFiles(rootFolder.Path, sourceDir, gathered);

        return result;
    }

    private async Task<ImportResult> ImportFolderAsync(
        RootFolder rootFolder, string sourceDir, ImportRequestItem item, bool updateComicInfo, string? operationId,
        IReadOnlyList<string> gathered, CancellationToken ct)
    {
        await events.ImportProgress(item.FolderName, ImportStage.FetchingMetadata, operationId: operationId);
        var provider = metadataProviders.First();
        var metadata = item.IsLocal ? LocalMetadataOf(item, rootFolder.Path, sourceDir) : await provider.GetAsync(item.MetadataProviderId, ct);
        if (metadata is null)
            return new ImportResult(item.FolderName, false,
                localizer.Get("error.libraryImport.metadataLookupFailed"));

        // Held from the lookup below through the insert: an add or an import list can be putting
        // the same work in the library at this moment.
        using var providerLock = metadata.MangaBakaId is { } lockId
            ? await SeriesLocks.ProviderIdAsync(lockId, ct)
            : null;

        // Already in the library? If the existing series has no downloaded/linked files,
        // treat this as re-linking on-disk files into it rather than a failure. If it
        // already has files, adding another folder for it would be ambiguous, so refuse.
        var existingSeries = metadata.MangaBakaId is { } existingId
            ? await db.Series.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.MangaBakaId == existingId, ct)
            : null;
        if (existingSeries is not null && !await db.Series.AnyAsync(s => s.Id == existingSeries.Id, ct))
        {
            return new ImportResult(item.FolderName, false,
                localizer.Get("error.libraryImport.alreadyInLibrary", new { title = metadata.Title }));
        }

        if (existingSeries?.ArchivedAt is not null)
        {
            if (await db.ChapterFiles.AnyAsync(f => f.SeriesId == existingSeries.Id, ct))
            {
                return new ImportResult(item.FolderName, false,
                    localizer.Get("error.libraryImport.alreadyInLibrary", new { title = metadata.Title }));
            }

            if (!currentUser.Has(MakiPermission.ArchiveSeries))
                return new ImportResult(item.FolderName, false, localizer.Get("error.series.archived"));
        }

        var owedLink = updateComicInfo ? PendingImportLink.LinkAndComicInfo : PendingImportLink.Link;
        if (existingSeries is not null)
        {
            ImportResult reimported;
            bool restoring;
            using (await SeriesLocks.SeriesAsync(existingSeries.Id, ct))
            {
                // Archived or restored by somebody else between the read above and the lock.
                await db.Entry(existingSeries).ReloadAsync(ct);
                if (await db.ChapterFiles.AnyAsync(f => f.SeriesId == existingSeries.Id, ct))
                {
                    return new ImportResult(item.FolderName, false,
                        localizer.Get("error.libraryImport.alreadyInLibrary", new { title = metadata.Title }));
                }

                // Linked into the archived row as it is, the files would sit in a series that never
                // syncs, so the import restores it once the files are in.
                restoring = existingSeries.ArchivedAt is not null;
                if (restoring && !currentUser.Has(MakiPermission.ArchiveSeries))
                    return new ImportResult(item.FolderName, false, localizer.Get("error.series.archived"));

                try
                {
                    reimported = await ReimportIntoExistingAsync(
                        existingSeries, rootFolder, item, sourceDir, updateComicInfo, operationId, restoring, gathered,
                        ct);
                }
                catch (Exception ex)
                {
                    return await RecoverFailedImportAsync(
                        existingSeries, item, existingSeries.FolderName, created: false, ex, owedLink);
                }
            }

            // A deferred link is still to come; the match that runs it syncs the series itself.
            if (restoring && reimported.Success && !reimported.LinkPending)
                _ = archive.StartRestoreRefresh(existingSeries.Id);

            return reimported;
        }

        // Standardize the folder name to the configured series folder format, unless the folder
        // naming setting says to leave the on-disk folder alone. The row is mapped up here rather
        // than after the rename because the format reads the year and the tracker ids off it.
        var series = SeriesMetadataMapper.NewFromMetadata(metadata);
        var standardName = await naming.BuildSeriesFolderNameAsync(series, ct);
        var namingMode = await GetFolderNamingModeAsync(ct);
        // Held from reading which folders are taken through the insert: imports run in parallel, and
        // two works standardizing to one name must not both be told it is free.
        using var folderNameLock = await SeriesLocks.FolderNamesAsync(ct);
        // A local import has no provider id to find the series it may already be, so a resubmitted
        // one would otherwise rename the first import's folder out from under it.
        if (await FolderClaimedAsync(rootFolder, item.FolderName, ct))
            return new ImportResult(item.FolderName, false, localizer.Get("error.libraryImport.folderOwnedByOtherSeries"));

        var otherFolders = await SeriesCreationService.SeriesFoldersInRootAsync(db, rootFolder.Id, null, ct);
        var decision = DecideFolder(
            namingMode, standardName, series.MangaBakaId, rootFolder.Path, sourceDir, item.FolderName, otherFolders,
            existingSeriesFolderName: null);
        if (decision.ErrorKey is not null)
            return new ImportResult(item.FolderName, false, localizer.Get(decision.ErrorKey, decision.ErrorArgs));

        var targetDir = sourceDir;
        var seriesFolderName = decision.SeriesFolderName;
        string? renamedFrom = null;
        if (decision.Action == ImportFolderAction.Rename)
        {
            targetDir = TargetDirOf(rootFolder.Path, decision.TargetName);
            await events.ImportProgress(item.FolderName, ImportStage.RenamingFolder, operationId: operationId);
            SeriesRenameService.MovePath(sourceDir, targetDir, Directory.Move);
            logger.LogInformation("Renamed '{Old}' -> '{New}'", item.FolderName, decision.TargetName);
            renamedFrom = sourceDir;
        }

        try
        {
            series.MonitorNewItems = await MonitorDefaults.ForNewSeriesAsync(appSettings, ct);
            // Same per-rating default as the add path. An imported pornographic title would otherwise
            // start public and be scrobbled before anyone looked at it.
            series.Incognito = await IncognitoRatingRules.ResolveAsync(appSettings, series.ContentRating, ct);
            series.RootFolderId = rootFolder.Id;
            series.FolderName = seriesFolderName;
            db.Series.Add(series);
            await db.SaveChangesAsync(ct);
        }
        catch when (renamedFrom is not null)
        {
            // No series yet to recover through below: a folder renamed for a series that was never saved
            // is put back, or it is left under a name nothing knows.
            RestoreRenamedFolder(renamedFrom, targetDir);
            throw;
        }

        folderNameLock.Dispose();
        providerLock?.Dispose();

        try
        {
            // Same as the Add path: importing a folder back after a delete re-attaches its history.
            await identity.AdoptOrphansAsync(series, ct);

            var folderCover = Path.Combine(targetDir, LibraryCoverFileName);
            var coverExisted = File.Exists(folderCover);
            if (metadata.CoverUrl != null)
            {
                await events.ImportProgress(item.FolderName, ImportStage.DownloadingCover, operationId: operationId);
                var coverPath = await coverService.DownloadCoverAsync(series.Id, metadata.CoverUrl, ct);
                if (coverPath != null)
                {
                    series.CoverPath = coverPath;
                    await db.SaveChangesAsync(ct);
                    await coverService.WriteLibraryCoverAsync(series.Id, targetDir, ct);
                }
            }

            var (added, skipped, built, registered) =
                await RegisterAndDeferLinkAsync(series, item, targetDir, owedLink, operationId, ct);
            // After the register step, which repacks RAR and 7z volumes into the CBZs a first page is read from.
            if (item.IsLocal && metadata.CoverUrl is null) await StoreLocalCoverAsync(series, targetDir, ct);
            var wroteCover = !coverExisted && File.Exists(folderCover);
            await RecordBatchFolderAsync(rootFolder.Id, operationId, series, created: true, item.FolderName, targetDir,
                new ImportOperations
                {
                    FolderAction = decision.Action,
                    Built = built,
                    RegisteredFileIds = registered.Keys.ToList(),
                    RegisteredPaths = registered,
                    WroteCover = wroteCover,
                    CoverHashes = wroteCover && coverService.LibraryCoverHash(series.Id) is { } coverHash
                        ? [coverHash]
                        : [],
                    Gathered = [.. gathered],
                });

            // After registering rather than at the insert, so an import rolled back below leaves no
            // "added" behind it. Still after the orphan adoption, so a series removed and put back
            // reads as one continuous history.
            await stats.RecordAsync(StatsEventType.SeriesAdded, series.Id, series.Title, ct: ct);
            if (autoTags is not null)
            {
                await autoTags.ApplyOnAddAsync(series, AutoTagAddedVia.LibraryImport,
                    currentUser.IsAuthenticated ? currentUser.UserId : null, ct);
            }

            return new ImportResult(item.FolderName, true, null, series.Id, seriesFolderName,
                Skipped: skipped.Count > 0 ? skipped : null, FilesAdded: added, LinkPending: true);
        }
        catch (Exception ex)
        {
            return await RecoverFailedImportAsync(
                series, item, seriesFolderName, created: true, ex, owedLink,
                renamedFrom is null ? null : (renamedFrom, targetDir));
        }
    }

    private async Task<(int Added, List<ImportSkippedFile> Unreadable, List<ImportBuiltFile> Built,
            Dictionary<int, string> Registered)>
        RegisterAndDeferLinkAsync(
            Series series, ImportRequestItem item, string targetDir, PendingImportLink owedLink, string? operationId,
            CancellationToken ct, bool locked = false, bool restore = false)
    {
        using var seriesLock = locked ? null : await SeriesLocks.SeriesAsync(series.Id, ct);
        await events.ImportProgress(item.FolderName, ImportStage.AddingFiles, operationId: operationId);
        var (cbzFiles, unreadable, built) = MaterializeComics(targetDir, ct);
        var added = await cbzLinkService.RegisterFilesAsync(series, targetDir, cbzFiles, "import", ct);
        series.SourceMatchPending = true;
        series.PendingImportLink = owedLink;
        // In the save that sets the flags: the match worker and its startup recovery pass over an
        // archived series, so flags on one still archived would never be linked.
        if (restore) archive.ClearArchive(series);

        await db.SaveChangesAsync(ct);
        var registered = await RegisteredFilesAsync(series.Id, ct);
        sourceMatchQueue.Enqueue(series.Id, SourceMatchLane.Background);

        var skipped = unreadable
            .Select(f => new ImportSkippedFile(Path.GetRelativePath(targetDir, f), ImportSkipReason.Unreadable))
            .ToList();
        return (added, skipped, BuiltFiles(targetDir, built), registered);
    }

    private Task<Dictionary<int, string>> RegisteredFilesAsync(int seriesId, CancellationToken ct) =>
        db.ChapterFiles.Where(f => f.SeriesId == seriesId).ToDictionaryAsync(f => f.Id, f => f.RelativePath, ct);

    private static List<ImportBuiltFile> BuiltFiles(string dir, IEnumerable<PlannedComic> built) =>
        built.Select(c => new ImportBuiltFile(
                Path.GetRelativePath(dir, c.Target),
                Path.GetRelativePath(dir, c.Source.Path),
                c.Source.Entry,
                c.Action,
                c.Aside is null ? null : Path.GetRelativePath(dir, c.Aside),
                JsonNamingPolicy.CamelCase.ConvertName(c.Source.Kind.ToString()),
                c.Source.Pages,
                ImportBuiltFile.DigestOf(c.Target)))
            .ToList();

    private async Task RecordBatchFolderAsync(
        int rootFolderId, string? operationId, Series series, bool created, string originalFolderName,
        string targetDir, ImportOperations operations)
    {
        var row = new ImportBatchFolder
        {
            BatchId = operationId is { Length: > 0 and <= 64 } ? operationId : Guid.NewGuid().ToString("N"),
            RootFolderId = rootFolderId,
            SeriesId = series.Id,
            SeriesTitle = series.Title,
            CreatedSeries = created,
            OriginalFolderName = originalFolderName,
            FolderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(targetDir)),
            OperationsJson = operations.Serialize(),
            UserId = currentUser.IsAuthenticated && currentUser.UserId > 0 ? currentUser.UserId : null,
            CreatedAt = DateTime.UtcNow,
        };
        try
        {
            db.ImportBatchFolders.Add(row);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.Entry(row).State = EntityState.Detached;
            logger.LogWarning(ex, "Could not record the import of '{Folder}', so it cannot be undone", originalFolderName);
        }
    }

    private async Task<ImportResult> RecoverFailedImportAsync(
        Series series, ImportRequestItem item, string folderName, bool created, Exception ex,
        PendingImportLink owedLink, (string From, string To)? renamed = null)
    {
        logger.LogError(ex, "Import of '{Folder}' into series {SeriesId} failed part way", item.FolderName, series.Id);
        var none = CancellationToken.None;
        var seriesId = series.Id;
        var title = series.Title;
        try
        {
            db.ChangeTracker.Clear();
            var linkedAny = await db.ChapterFiles.AnyAsync(f => f.SeriesId == seriesId, none);
            if (created && !linkedAny)
            {
                if (await db.Series.FindAsync([seriesId], none) is { } row)
                {
                    db.Series.Remove(row);
                    await db.SaveChangesAsync(none);
                }

                coverService.DeleteCover(seriesId);
                if (renamed is var (from, to)) RestoreRenamedFolder(from, to);

                return new ImportResult(item.FolderName, false, localizer.Get("error.libraryImport.failed"));
            }

            if (created) await stats.RecordAsync(StatsEventType.SeriesAdded, seriesId, title, ct: none);

            // Files went on record but the import stopped before handing the series to the match,
            // or the hand-off itself failed. Without this the files would wait for a restart.
            if (linkedAny && !await db.Chapters.AnyAsync(c => c.SeriesId == seriesId, none) &&
                await db.Series.FindAsync([seriesId], none) is { } kept)
            {
                kept.SourceMatchPending = true;
                kept.PendingImportLink = owedLink;
                await db.SaveChangesAsync(none);
                sourceMatchQueue.Enqueue(seriesId, SourceMatchLane.Background);
            }
        }
        catch (Exception cleanupEx)
        {
            logger.LogError(cleanupEx, "Could not clean up after the failed import of '{Folder}'", item.FolderName);
        }

        return new ImportResult(item.FolderName, false,
            localizer.Get("error.libraryImport.partial", new { title }), seriesId, folderName);
    }

    private void RestoreRenamedFolder(string from, string to)
    {
        try
        {
            if (Directory.Exists(to) && (!Directory.Exists(from) || LibraryPaths.IsSameDirectory(from, to)))
                SeriesRenameService.MovePath(to, from, Directory.Move);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not move '{Folder}' back to '{Original}' after the failed import", to, from);
        }
    }

    private async Task<(RootFolder Root, string SourceDir, string? ErrorKey)> ResolveSourceAsync(
        int rootFolderId, ImportRequestItem item, CancellationToken ct)
    {
        var rootFolder = CanSeeRoot(rootFolderId) ? await db.RootFolders.FindAsync([rootFolderId], ct) : null;
        if (rootFolder is null) return (null!, null!, "error.series.rootFolderNotFound");

        // FolderName comes straight off the request. Anything but a folder path inside the root could
        // move or rewrite files anywhere on disk the process can reach.
        var folderName = item.FolderName;
        var loose = item.LooseFiles is { Count: > 0 };
        var valid = loose ? IsPlainFolderName(folderName) : IsImportFolderPath(folderName);
        var sourceDir = valid ? LibraryPaths.ResolveNoLinks(rootFolder.Path, folderName) : null;
        if (sourceDir is null) return (rootFolder, null!, "error.libraryImport.invalidFolderName");

        if (!loose)
        {
            if (!Directory.Exists(sourceDir)) return (rootFolder, sourceDir, "error.libraryImport.folderGone");

            // A folder that is, holds or sits inside another root folder belongs to that root, whoever's
            // series live there: importing it would move files out of the root that owns them.
            return RootFolderPathService.Normalize(sourceDir) is { } full &&
                   (await OtherRootPathsAsync(rootFolder, ct)).Any(other =>
                       RootFolderPathService.Under(other, full) || RootFolderPathService.Under(full, other))
                ? (rootFolder, sourceDir, "error.libraryImport.folderInOtherRoot")
                : (rootFolder, sourceDir, null);
        }

        if (SameVolumeMove.Occupied(sourceDir))
            return (rootFolder, sourceDir, "error.libraryImport.renameTargetExists");

        foreach (var file in item.LooseFiles!)
        {
            var path = IsPlainFolderName(file) ? LibraryPaths.ResolveNoLinks(rootFolder.Path, file) : null;
            if (path is null || !(ComicSourceScanner.IsArchive(path) || ComicFile.IsPdf(path)))
                return (rootFolder, sourceDir, "error.libraryImport.invalidFolderName");

            if (!File.Exists(path) || LibraryPaths.IsLink(path))
                return (rootFolder, sourceDir, "error.libraryImport.folderGone");
        }

        return (rootFolder, sourceDir, null);
    }

    internal static void GatherLooseFiles(
        string rootPath, string dir, IReadOnlyList<string> files, List<string> gathered, bool allowLinkFallback = true)
    {
        Directory.CreateDirectory(dir);
        foreach (var file in files)
        {
            var from = Path.Combine(rootPath, file);
            var to = Path.Combine(dir, file);
            var outcome = SameVolumeMove.Move(from, to, allowLinkFallback);
            if (!SameVolumeMove.Done(outcome, from, to))
            {
                throw new IOException($"Could not move {file} into {Path.GetFileName(dir)}", outcome.Error);
            }

            gathered.Add(file);
        }
    }

    internal void UngatherLooseFiles(string rootPath, string dir, List<string> gathered)
    {
        var linkFallback = gathered.Count > 0 && UpgradeTrash.HardlinksHoldUpCached(rootPath, logger);
        foreach (var file in gathered.ToList())
        {
            var outcome = SameVolumeMove.Move(Path.Combine(dir, file), Path.Combine(rootPath, file), linkFallback);
            if (outcome.Result == MoveResult.Moved) gathered.Remove(file);
            else
            {
                logger.LogWarning(outcome.Error, "Could not move {File} back out of {Folder}", file, dir);
            }
        }

        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static ComicPlan PlanLooseComics(string rootPath, IReadOnlyList<string> files, string dir)
    {
        var comics = new List<PlannedComic>();
        var unreadable = new List<string>();
        var duplicates = new List<string>();
        var sources = new List<ComicSource>();
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            var gatheredPath = Path.Combine(dir, file);
            var found = ComicSourceScanner.Scan(Path.Combine(rootPath, file));
            if (found.Count == 0) unreadable.Add(gatheredPath);

            sources.AddRange(found.Select(source => source with { Path = gatheredPath }));
        }

        foreach (var group in sources.GroupBy(c => Path.GetFileNameWithoutExtension(c.Name), StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group.OrderBy(ComicSourceScanner.Preference).ToList();
            duplicates.AddRange(ordered.Skip(1).Select(c => c.Path).Where(p => p != ordered[0].Path));
            var source = ordered[0];
            if (source.Kind is ComicSourceKind.Cbz or ComicSourceKind.Pdf)
            {
                comics.Add(new PlannedComic(source, source.Path, ImportFileAction.Register, null));
                continue;
            }

            var target = Path.Combine(dir, source.Name);
            if (source.Entry is null && string.Equals(target, source.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (ComicSourceConverter.AsideFor(source.Path) is { } aside &&
                    !sources.Any(s => string.Equals(s.Path, aside, StringComparison.OrdinalIgnoreCase)))
                    comics.Add(new PlannedComic(source, target, ImportFileAction.RebuildInPlace, aside));
                else unreadable.Add(source.Path);
            }
            else comics.Add(new PlannedComic(source, target, ImportFileAction.Build, null));
        }

        return new ComicPlan(comics, unreadable, duplicates.Distinct().ToList());
    }

    internal sealed record FolderDecision(
        string Action, string TargetName, string SeriesFolderName, string? ErrorKey = null, object? ErrorArgs = null);

    internal static FolderDecision DecideFolder(
        string namingMode, string standardName, int? mangaBakaId, string rootPath, string sourceDir,
        string folderName, IReadOnlySet<string> otherFolders, string? existingSeriesFolderName)
    {
        var existing = existingSeriesFolderName is not null;
        if (namingMode == FolderNamingMode.Rename)
        {
            // Two series in one folder rescan each other's files and delete them with their own. A new
            // series never renames onto another folder; an existing one merges into its own.
            var wanted = SeriesCreationService.FreeFolderName(
                standardName, mangaBakaId,
                existing
                    ? name => !otherFolders.Contains(name)
                    : name => !otherFolders.Contains(name) && RenameTargetFree(rootPath, sourceDir, name));
            if (string.Equals(folderName, wanted, StringComparison.Ordinal))
                return new FolderDecision(ImportFolderAction.Keep, folderName, folderName);

            var targetDir = TargetDirOf(rootPath, wanted);
            // The same folder under another spelling on a case-insensitive filesystem is a rename:
            // merging it into itself would move nothing and then delete it.
            if (LibraryPaths.IsSameDirectory(sourceDir, targetDir) || !Directory.Exists(targetDir))
                return new FolderDecision(ImportFolderAction.Rename, wanted, wanted);

            return existing
                ? new FolderDecision(ImportFolderAction.Merge, wanted, wanted)
                : new FolderDecision(ImportFolderAction.Keep, folderName, folderName,
                    "error.libraryImport.renameTargetExists", new { name = wanted });
        }

        if (IsNested(folderName))
            return DecideNestedFolder(
                namingMode, standardName, mangaBakaId, rootPath, sourceDir, folderName, otherFolders,
                existingSeriesFolderName);

        // The files stay in this folder, so it must not already be another series' own.
        if (otherFolders.Contains(folderName))
            return new FolderDecision(ImportFolderAction.Keep, folderName, folderName,
                "error.libraryImport.folderOwnedByOtherSeries");

        if (namingMode != FolderNamingMode.KeepOriginalNewStandard)
            return new FolderDecision(ImportFolderAction.Keep, folderName, folderName);

        // Existing files stay where they are; future downloads go into a separate, standard-named
        // folder that isn't created until something downloads into it.
        var seriesFolderName = SeriesCreationService.FreeFolderName(
            standardName, mangaBakaId,
            name => !otherFolders.Contains(name) &&
                    (LibraryPaths.FolderComparer.Equals(name, folderName) ||
                     (existing && LibraryPaths.FolderComparer.Equals(name, existingSeriesFolderName)) ||
                     !SeriesCreationService.HoldsComics(rootPath, name)));
        return new FolderDecision(ImportFolderAction.Keep, folderName, seriesFolderName);
    }

    private static FolderDecision DecideNestedFolder(
        string namingMode, string standardName, int? mangaBakaId, string rootPath, string sourceDir,
        string folderName, IReadOnlySet<string> otherFolders, string? existingSeriesFolderName)
    {
        var leaf = LeafOf(folderName);
        if (otherFolders.Contains(leaf))
            return new FolderDecision(ImportFolderAction.Keep, folderName, folderName,
                "error.libraryImport.folderOwnedByOtherSeries");

        if (!RenameTargetFree(rootPath, sourceDir, leaf))
        {
            return existingSeriesFolderName is not null &&
                   LibraryPaths.FolderComparer.Equals(leaf, existingSeriesFolderName)
                ? new FolderDecision(ImportFolderAction.Merge, leaf, leaf)
                : new FolderDecision(ImportFolderAction.Keep, folderName, folderName,
                    "error.libraryImport.renameTargetExists", new { name = leaf });
        }

        if (namingMode != FolderNamingMode.KeepOriginalNewStandard)
            return new FolderDecision(ImportFolderAction.Rename, leaf, leaf);

        var seriesFolderName = SeriesCreationService.FreeFolderName(
            standardName, mangaBakaId,
            name => !otherFolders.Contains(name) &&
                    (LibraryPaths.FolderComparer.Equals(name, leaf) ||
                     (existingSeriesFolderName is not null &&
                      LibraryPaths.FolderComparer.Equals(name, existingSeriesFolderName)) ||
                     !SeriesCreationService.HoldsComics(rootPath, name)));
        return new FolderDecision(ImportFolderAction.Rename, leaf, seriesFolderName);
    }

    private static string TargetDirOf(string rootPath, string name) =>
        LibraryPaths.Resolve(rootPath, name) ?? Path.Combine(rootPath, name);

    internal static bool RenameTargetFree(string rootPath, string sourceDir, string name)
    {
        var target = TargetDirOf(rootPath, name);
        return LibraryPaths.IsSameDirectory(sourceDir, target) || !Directory.Exists(target);
    }

    private async Task<ImportResult> ReimportIntoExistingAsync(
        Series series, RootFolder rootFolder, ImportRequestItem item, string sourceDir,
        bool updateComicInfo, string? operationId, bool restore, IReadOnlyList<string> gathered, CancellationToken ct)
    {
        var standardName = await naming.BuildSeriesFolderNameAsync(series, ct);
        var namingMode = await GetFolderNamingModeAsync(ct);
        using var folderNameLock = await SeriesLocks.FolderNamesAsync(ct);
        var otherFolders = await SeriesCreationService.SeriesFoldersInRootAsync(db, rootFolder.Id, series.Id, ct);
        var decision = DecideFolder(
            namingMode, standardName, series.MangaBakaId, rootFolder.Path, sourceDir, item.FolderName, otherFolders,
            existingSeriesFolderName: series.FolderName);
        if (decision.ErrorKey is not null)
            return new ImportResult(item.FolderName, false, localizer.Get(decision.ErrorKey, decision.ErrorArgs));

        var targetDir = sourceDir;
        var seriesFolderName = decision.SeriesFolderName;
        var warnings = new List<string>();
        var operations = new ImportOperations
        {
            FolderAction = decision.Action,
            PreviousSeriesFolderName = series.FolderName,
            PreviousRootFolderId = series.RootFolderId,
            PreviousArchivedAt = restore ? series.ArchivedAt : null,
            PreviousArchivedByUserId = restore ? series.ArchivedByUserId : null,
            ChapterIdFloor = await db.Chapters.Where(c => c.SeriesId == series.Id).MaxAsync(c => (int?)c.Id, ct) ?? 0,
            Gathered = [.. gathered],
        };
        if (decision.Action == ImportFolderAction.Rename)
        {
            targetDir = TargetDirOf(rootFolder.Path, decision.TargetName);
            await events.ImportProgress(item.FolderName, ImportStage.RenamingFolder, operationId: operationId);
            SeriesRenameService.MovePath(sourceDir, targetDir, Directory.Move);
            logger.LogInformation("Renamed '{Old}' -> '{New}'", item.FolderName, decision.TargetName);
        }
        else if (decision.Action == ImportFolderAction.Merge)
        {
            // The series' standardized folder already exists (e.g. an empty folder created when it
            // was added), so fold the scanned folder's files into it.
            targetDir = TargetDirOf(rootFolder.Path, decision.TargetName);
            await events.ImportProgress(item.FolderName, ImportStage.MergingFolder, operationId: operationId);
            var (collided, stuck) = MergeDirectory(sourceDir, targetDir, operations.Moved);
            logger.LogInformation("Merged '{Old}' into existing '{New}'", item.FolderName, decision.TargetName);
            if (collided.Count > 0)
            {
                logger.LogWarning(
                    "Left {Count} files in '{Old}' whose names already exist in '{New}': {Files}",
                    collided.Count, item.FolderName, decision.TargetName, string.Join(", ", collided));
                warnings.Add(localizer.Get("error.libraryImport.mergeLeftFiles",
                    new { count = collided.Count, folder = item.FolderName }));
            }

            if (stuck.Count > 0)
            {
                logger.LogWarning(
                    "Left {Count} files in '{Old}' that could not be moved into '{New}': {Files}",
                    stuck.Count, item.FolderName, decision.TargetName, string.Join(", ", stuck));
                warnings.Add(localizer.Get("error.libraryImport.mergeLockedFiles",
                    new { count = stuck.Count, folder = item.FolderName }));
            }
        }

        // Point the series at this location if it drifted (root folder or folder name).
        if (series.RootFolderId != rootFolder.Id ||
            !string.Equals(series.FolderName, seriesFolderName, StringComparison.Ordinal))
        {
            if (series.RootFolderId != rootFolder.Id)
                await HealthInventory.MoveSeriesAsync(db, series.Id, rootFolder.Id, [], ct);
            series.RootFolderId = rootFolder.Id;
            series.FolderName = seriesFolderName;
            await db.SaveChangesAsync(ct);
        }

        folderNameLock.Dispose();

        // A series added but never matched has no chapters to link against yet, so its files wait
        // for the background match like a new series' do. The caller holds the series lock.
        if (!await db.Chapters.AnyAsync(c => c.SeriesId == series.Id, ct))
        {
            var owedLink = updateComicInfo ? PendingImportLink.LinkAndComicInfo : PendingImportLink.Link;
            var (added, unreadableSkipped, deferredBuilt, deferredFiles) = await RegisterAndDeferLinkAsync(
                series, item, targetDir, owedLink, operationId, ct, locked: true, restore: restore);
            operations.Built = deferredBuilt;
            operations.RegisteredFileIds = deferredFiles.Keys.ToList();
            operations.RegisteredPaths = deferredFiles;
            await RecordBatchFolderAsync(
                rootFolder.Id, operationId, series, created: false, item.FolderName, targetDir, operations);
            return new ImportResult(item.FolderName, true, null, series.Id, seriesFolderName,
                Warnings: warnings.Count > 0 ? warnings : null,
                Skipped: unreadableSkipped.Count > 0 ? unreadableSkipped : null,
                FilesAdded: added, LinkPending: true);
        }

        operations.PreviousFileRemovedAt = await db.Chapters
            .Where(c => c.SeriesId == series.Id && c.FileRemovedAt != null)
            .ToDictionaryAsync(c => c.Id, c => c.FileRemovedAt!.Value, ct);
        var (cbzFiles, unreadable, built) = MaterializeComics(targetDir, ct);
        var linkStage = updateComicInfo ? ImportStage.UpdatingComicInfo : ImportStage.LinkingFiles;
        var (linked, unrecognized) = await cbzLinkService.LinkFilesAsync(
            series, targetDir, cbzFiles, "import",
            (current, total) => events.ImportProgress(item.FolderName, linkStage, current, total, operationId: operationId),
            updateComicInfo, ct: ct);
        var skipped = await SkippedFilesAsync(series.Id, targetDir, cbzFiles, unreadable, ct);
        operations.ChapterIdCeiling = await db.Chapters.Where(c => c.SeriesId == series.Id).MaxAsync(c => (int?)c.Id, ct) ?? 0;
        operations.Built = BuiltFiles(targetDir, built);
        operations.RegisteredPaths = await RegisteredFilesAsync(series.Id, ct);
        operations.RegisteredFileIds = operations.RegisteredPaths.Keys.ToList();
        await RecordBatchFolderAsync(
            rootFolder.Id, operationId, series, created: false, item.FolderName, targetDir, operations);

        // Last, so anything above that throws leaves the series archived.
        if (restore) await archive.RestoreUnderLockAsync(series, redownloadRemoved: false, CancellationToken.None);

        return new ImportResult(item.FolderName, true, null, series.Id, seriesFolderName, linked, unrecognized,
            warnings.Count > 0 ? warnings : null, skipped.Count > 0 ? skipped : null);
    }

    internal async Task<List<ImportSkippedFile>> SkippedFilesAsync(
        int seriesId, string targetDir, IReadOnlyList<string> files, IReadOnlyList<string> unreadable,
        CancellationToken ct)
    {
        var linkedIds = (await db.Chapters
                .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null).Select(c => c.ChapterFileId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        var linkedPaths = (await db.ChapterFiles
                .Where(f => f.SeriesId == seriesId)
                .Select(f => new { f.Id, f.RelativePath })
                .ToListAsync(ct))
            .Where(f => linkedIds.Contains(f.Id)).Select(f => LibraryPaths.ComparisonKey(f.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(targetDir));
        var skipped = new List<ImportSkippedFile>();
        foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetRelativePath(targetDir, file);
            if (linkedPaths.Contains(LibraryPaths.ComparisonKey(Path.Combine(folderName, name)))) continue;

            skipped.Add(new ImportSkippedFile(name, ReleaseNameParser.ParseFileName(file).IsRecognized
                ? ImportSkipReason.NoMatchingChapter
                : ImportSkipReason.Unrecognized));
        }

        skipped.AddRange(unreadable.Select(f =>
            new ImportSkippedFile(Path.GetRelativePath(targetDir, f), ImportSkipReason.Unreadable)));
        return skipped;
    }

    internal (List<string> Files, List<string> Unreadable, List<PlannedComic> Built) MaterializeComics(
        string targetDir, CancellationToken ct = default)
    {
        var plan = PlanComics(targetDir);
        var files = new List<string>();
        var unreadable = plan.Unreadable.ToList();
        var built = new List<PlannedComic>();

        foreach (var comic in plan.Comics)
        {
            ct.ThrowIfCancellationRequested();
            if (comic.Action is ImportFileAction.Register or ImportFileAction.UseExisting)
            {
                files.Add(comic.Target);
                continue;
            }

            // Read again rather than trusted from the plan: a name taken since is the user's file,
            // which must never be recorded as one Maki built.
            if (comic.Action == ImportFileAction.Build && File.Exists(comic.Target))
            {
                files.Add(comic.Target);
                continue;
            }

            try
            {
                ComicSourceConverter.Materialize(comic.Source, comic.Target, ct: ct);
                logger.LogInformation(
                    "Built {Target} from {Source}", comic.Source.Name, Path.GetFileName(comic.Source.Path));
                files.Add(comic.Target);
                built.Add(comic);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One unreadable archive must not cost the folder its other files.
                logger.LogWarning(ex, "Could not build a CBZ from {Source}", comic.Source.Path);
                unreadable.Add(comic.Source.Entry is null ? comic.Source.Path : comic.Target);
            }
        }

        return (files, unreadable, built);
    }

    internal sealed record PlannedComic(ComicSource Source, string Target, string Action, string? Aside);

    internal sealed record ComicPlan(
        List<PlannedComic> Comics, List<string> Unreadable, List<string> Duplicates);

    internal static ComicPlan PlanComics(string dir, string? rootName = null)
    {
        var sources = ComicSourceScanner.Scan(dir, rootName);

        // An archive the scan read nothing out of drops from its list without a trace. One whose
        // name a found comic shares is a second copy of it (an X.cbr beside X.cbz), not a failure.
        var found = sources
            .SelectMany(s => new[] { s.Path, Path.Combine(dir, s.Name) })
            .Select(WithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = sources.Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unreadable = new List<string>();
        var duplicates = new List<string>();
        foreach (var file in LibraryPaths.EnumerateFilesNoLinks(dir)
                     .Where(f => ComicSourceScanner.IsArchive(f) || ComicFile.IsPdf(f))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            if (!found.Contains(WithoutExtension(file))) unreadable.Add(file);
            else if (!used.Contains(file)) duplicates.Add(file);
        }

        var comics = new List<PlannedComic>();
        foreach (var source in sources)
        {
            if (source.Kind is ComicSourceKind.Cbz or ComicSourceKind.Pdf)
            {
                comics.Add(new PlannedComic(source, source.Path, ImportFileAction.Register, null));
                continue;
            }

            // A 7z or RAR under a ".cbz" name targets its own path; Materialize rebuilds it in place.
            var target = Path.Combine(dir, source.Name);
            if (File.Exists(target) && !ComicSourceConverter.IsSameFile(target, source.Path))
                comics.Add(new PlannedComic(source, target, ImportFileAction.UseExisting, null));
            else if (source.Entry is null && ComicSourceConverter.IsSameFile(target, source.Path))
            {
                // Materialize refuses when the name the original would move to is taken, and the
                // import then reports the file as unreadable, so the plan does too.
                if (ComicSourceConverter.AsideFor(source.Path) is { } aside && !File.Exists(aside))
                    comics.Add(new PlannedComic(source, target, ImportFileAction.RebuildInPlace, aside));
                else unreadable.Add(source.Path);
            }
            else comics.Add(new PlannedComic(source, target, ImportFileAction.Build, null));
        }

        return new ComicPlan(comics, unreadable, duplicates);
    }

    private static string WithoutExtension(string path) =>
        Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path));

    private async Task<string> GetFolderNamingModeAsync(CancellationToken ct)
    {
        var mode = await appSettings.GetAsync(SettingKeys.LibraryFolderNamingMode, ct);
        return FolderNamingMode.IsValid(mode) ? mode! : FolderNamingMode.Default;
    }

    internal static (List<string> Collided, List<string> Stuck) MergeDirectory(
        string sourceDir, string targetDir, List<string>? moved = null)
    {
        var collided = new List<string>();
        var stuck = new List<string>();
        foreach (var file in LibraryPaths.EnumerateFilesNoLinks(sourceDir).ToList())
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var dest = Path.Combine(targetDir, rel);
            if (File.Exists(dest))
            {
                collided.Add(rel);
                continue;
            }

            // A file a scanner or antivirus holds is left behind too. Thrown, it ended
            // the merge halfway with the moves made so far unrecorded, so the import could not be undone.
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file, dest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stuck.Add(rel);
                continue;
            }

            moved?.Add(rel);
        }

        // Deepest first, and never recursive: a folder that still holds a collision, a link or a
        // file that arrived meanwhile refuses the delete and stays.
        var folders = LibraryPaths.EnumerateDirectoriesNoLinks(sourceDir)
            .OrderByDescending(d => d.Length).Append(sourceDir);
        foreach (var folder in folders)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return (collided, stuck);
    }
}
