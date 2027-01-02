using System.Text.Json;
using Maki.Api.Dtos;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// The files of <c>GET health/files</c>, one row per series instead of one per file. The filters mean the
/// same, so the files of every row add up to that list's number.
/// </summary>
public sealed class HealthFilesBySeries(MakiDbContext db, HealthMatchService matches, HealthOperationService operations,
    ChapterSourceResolver sources, IUserSettings userSettings, ILogger<HealthFilesBySeries> logger)
{
    public const int PageSize = 30;
    private const int LooseNames = 3;

    /// <param name="Search">Part of a path, or of the title of a series, which then counts with all its files.</param>
    /// <param name="Case">Under the Unlinked filter, only files of one <see cref="HealthMatchService.Cases"/> case.</param>
    public sealed record Filter(string? Search = null, int? RootId = null, string? Kind = null, string? State = null, string? Case = null);

    /// <summary>What is wrong with a file, the worst first. A file with several findings counts once, as its worst.</summary>
    public static class Groups
    {
        public const string Fine = "fine";
        public const string Missing = "missing";
        public const string Damaged = "damaged";
        public const string Duplicate = "duplicate";
        public const string Unlinked = "unlinked";
        public const string Unreadable = "unreadable";
        public const string Size = "sizeMismatch";
        public const string Other = "other";

        public static readonly string[] Worst = [Missing, Damaged, Duplicate, Unlinked, Unreadable, Size, Other];

        public static string Of(string kind) => kind switch
        {
            "missing" or "duplicate" or "unlinked" or "unreadable" or "sizeMismatch" => kind,
            "corrupt" or "damagedImage" or "empty" or "noPages" => Damaged,
            _ => Other,
        };
    }

    public sealed record GroupCount(string Group, int Count);

    /// <summary>Neighbours in reading order that are in one state. The labels are chapter numbers, of a state other than fine.</summary>
    public sealed record StateRun(string Group, int Count, string? First, string? Last);

    /// <param name="Kind">
    /// download, sources, import, compare, records or look. A series no enabled source is linked to has nowhere to
    /// download from, so it gets <c>sources</c> for the same files.
    /// </param>
    /// <param name="FileId">The file the panel opens for compare and look.</param>
    public sealed record RowAction(string Kind, int Count, int? FileId = null);

    public sealed record SeriesRow(int Id, string Title, string? CoverUrl, int Files, int Total,
        List<GroupCount> Groups, List<StateRun> Runs, bool Offline, List<RowAction> Actions);

    public sealed record LooseFiles(int Files, int Folders, List<string> Names, List<GroupCount> Groups);

    public sealed record KindCount(string Kind, int Count);

    /// <param name="Total">Series, over every page.</param>
    /// <param name="Files">Files over every row, the loose ones too.</param>
    /// <param name="Before">Files of the series on the pages before this one.</param>
    public sealed record SeriesPage(int Total, int Files, int Before, List<SeriesRow> Items, LooseFiles? Loose, List<KindCount> Kinds);

    /// <param name="Listed">The filter covers it. The others are here because the map shows every file.</param>
    /// <param name="Linked">A record points at it, so there is a chapter to download again.</param>
    /// <param name="Importable">Nothing holds the chapter or volume its name says.</param>
    /// <param name="Reviewed">It has a finding somebody acknowledged or ignored. Only <see cref="MapAsync"/> fills it.</param>
    public sealed record MapFile(int Id, string Version, string RelativePath, decimal? Number, decimal? NumberEnd,
        int? Volume, int? VolumeEnd, string Group, bool Listed, bool Linked, bool Spare, bool Importable, List<string> Kinds, bool Reviewed);

    public sealed record SeriesMap(int Id, string Title, string? CoverUrl, bool Offline, List<MapFile> Files);

    public sealed record RepairFailure(int Id, string RelativePath, string Key);
    public sealed record RepairResult(int Requested, int Verifying, List<RepairFailure> Failures);

    /// <param name="Done">Chapters whose new copy has arrived, of <paramref name="Total"/>.</param>
    public sealed record RunningOperation(int Id, string Kind, string Status, int Done, int Total);

    /// <summary>The series a file belongs to, by its record or by the folder it sits in.</summary>
    public sealed record FileSeries(int Id, string Title, string? CoverUrl);

    private readonly record struct Row(int Id, int RootFolderId, int? SeriesId, int? ChapterFileId, string RelativePath, string Version);
    private readonly record struct Finding(string Kind, string State);
    private readonly record struct FindingRow(int FileId, string Kind, string State, string Version);
    private readonly record struct FileVersionRow(int FileId, string Version);
    private readonly record struct FoundRow(string Kind, string State, int Id, int RootFolderId, int? SeriesId, int? ChapterFileId, string RelativePath, string Version);
    private readonly record struct ChapterRecordRow(int ChapterFileId, decimal? Number, int? Volume);
    private readonly record struct ChapterSeriesRow(int SeriesId, int? ChapterFileId, decimal? Number, int? Volume);
    private sealed record Owner(int Id, int RootFolderId, string FolderName, string Title);

    private static readonly Finding[] EmptyFindings = [];

    private sealed class Matched
    {
        public required Dictionary<int, Row> Files { get; init; }
        public required Dictionary<int, List<Finding>> Findings { get; init; }
        /// <summary>A file's series, by its record or by the folder it sits in. Absent when no series owns it.</summary>
        public required Dictionary<int, int> OwnerOf { get; init; }
        public required Dictionary<int, Owner> Series { get; init; }
        public required HealthMatchService.SeriesFolders Folders { get; init; }
        public required List<KindCount> Kinds { get; init; }
        /// <summary>True when <see cref="Files"/> already holds every live file across the library.</summary>
        public required bool AllLiveLoaded { get; init; }

        public IReadOnlyList<Finding> FindingsOf(int fileId) =>
            Findings.TryGetValue(fileId, out var list) ? list : EmptyFindings;
    }

    private const int MissingRank = 0;
    private const int DamagedRank = 1;
    private const int UnlinkedRank = 3;

    private static readonly Dictionary<string, int> Rank = Groups.Worst.Select((g, i) => (g, i)).ToDictionary(x => x.g, x => x.i);

    private static int RankOf(string kind) => kind switch
    {
        "missing" => MissingRank,
        "corrupt" or "damagedImage" or "empty" or "noPages" => DamagedRank,
        "duplicate" => 2,
        "unlinked" => UnlinkedRank,
        "unreadable" => 4,
        "sizeMismatch" => 5,
        _ => 6,
    };

    private static int GroupRank(IReadOnlyList<Finding> findings, Filter filter)
    {
        if (findings.Count == 0) return -1;
        var worst = int.MaxValue;
        for (var i = 0; i < findings.Count; i++)
        {
            var finding = findings[i];
            var rank = RankOf(finding.Kind);
            if (filter.Kind == finding.Kind) return rank;
            if (rank < worst) worst = rank;
        }
        return worst == int.MaxValue ? -1 : worst;
    }

    /// <summary>The findings a file stands for under the filter: the kind asked for, or else its worst.</summary>
    private static string GroupOf(IReadOnlyList<Finding> findings, Filter filter) =>
        GroupRank(findings, filter) is var rank and >= 0 ? Groups.Worst[rank] : Groups.Fine;

    private static string GroupOf(IEnumerable<Finding> findings, Filter filter)
    {
        var worst = int.MaxValue;
        foreach (var finding in findings)
        {
            var rank = RankOf(finding.Kind);
            if (filter.Kind == finding.Kind) return Groups.Worst[rank];
            if (rank < worst) worst = rank;
        }
        return worst == int.MaxValue ? Groups.Fine : Groups.Worst[worst];
    }

    private static void AddFinding(Dictionary<int, List<Finding>> byFile, int fileId, Finding finding)
    {
        if (!byFile.TryGetValue(fileId, out var list))
        {
            list = new List<Finding>(1);
            byFile[fileId] = list;
        }
        list.Add(finding);
    }

    /// <summary>
    /// The files the filter covers with their findings, and the series each belongs to. The ones of a
    /// series that has none itself still know their folder's.
    /// </summary>
    /// <param name="only">Leaves out the files of every other series, for a caller that shows one.</param>
    private async Task<Matched> MatchAsync(Filter filter, CancellationToken ct, int? only = null)
    {
        var search = string.IsNullOrWhiteSpace(filter.Search) ? null : filter.Search;
        var state = filter.State;
        var live = db.HealthFiles.AsNoTracking().Where(f => !f.Removed);
        if (filter.RootId is { } rootId) live = live.Where(f => f.RootFolderId == rootId);
        if (only != null) live = live.Where(f => f.SeriesId == only || f.SeriesId == null);

        // Written out for "open", because only a constant can use that state's own index.
        var stated = state switch
        {
            null => db.HealthFindings.AsNoTracking().Where(i => i.State != "resolved"),
            "open" => db.HealthFindings.AsNoTracking().Where(i => i.State == "open"),
            _ => db.HealthFindings.AsNoTracking().Where(i => i.State == state),
        };
        var filesById = new Dictionary<int, Row>();
        var findingsByFile = new Dictionary<int, List<Finding>>();
        HashSet<int>? ofKind = null;
        if (state == null)
        {
            // The comparison is always true: it lets SQLite walk the index of live paths instead of the
            // whole table, whose Removed column sits behind the analysis.
            await foreach (var row in live.Where(f => string.Compare(f.RelativePath, "") >= 0)
                .Select(f => new Row(f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                filesById[row.Id] = row;
            }
            await foreach (var item in stated
                .Select(i => new FindingRow(i.FileId, i.Kind, i.State, i.Version))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                if (filesById.TryGetValue(item.FileId, out var file) && file.Version == item.Version)
                    AddFinding(findingsByFile, item.FileId, new Finding(item.Kind, item.State));
            }
            if (filter.Kind is { } anyState)
            {
                ofKind = [];
                await foreach (var item in db.HealthFindings.AsNoTracking()
                    .Where(i => i.Kind == anyState)
                    .Select(i => new FileVersionRow(i.FileId, i.Version))
                    .AsAsyncEnumerable().WithCancellation(ct))
                {
                    if (filesById.TryGetValue(item.FileId, out var file) && file.Version == item.Version)
                        ofKind.Add(item.FileId);
                }
            }
        }
        else
        {
            await foreach (var x in stated
                .Join(live, i => i.FileId, f => f.Id, (i, f) => new { i.Kind, i.State, Found = i.Version, f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version })
                .Where(x => x.Found == x.Version)
                .Select(x => new FoundRow(x.Kind, x.State, x.Id, x.RootFolderId, x.SeriesId, x.ChapterFileId, x.RelativePath, x.Version))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                filesById.TryAdd(x.Id, new Row(x.Id, x.RootFolderId, x.SeriesId, x.ChapterFileId, x.RelativePath, x.Version));
                AddFinding(findingsByFile, x.Id, new Finding(x.Kind, x.State));
            }
        }

        var byId = new Dictionary<int, Owner>();
        HashSet<int>? titled = null;
        if (search == null)
        {
            await foreach (var s in db.Series.AsNoTracking()
                .Select(s => new Owner(s.Id, s.RootFolderId, s.FolderName, s.Title))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                byId[s.Id] = s;
            }
        }
        else
        {
            titled = [];
            await foreach (var s in db.Series.AsNoTracking()
                .Select(s => new { s.Id, s.RootFolderId, s.FolderName, s.Title, s.OriginalTitle, s.AltTitles })
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                byId[s.Id] = new Owner(s.Id, s.RootFolderId, s.FolderName, s.Title);
                if (Has(s.Title) || Has(s.OriginalTitle) || (s.AltTitles != null && s.AltTitles.Any(a => Has(a.Title))))
                    titled.Add(s.Id);
            }
            bool Has(string? title) => title?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;
        }

        var folders = new HealthMatchService.SeriesFolders(byId.Values.Select(s => (s.Id, s.RootFolderId, s.FolderName)));
        var ownerOf = new Dictionary<int, int>(filesById.Count);
        foreach (var row in filesById.Values)
        {
            if ((row.SeriesId is { } linked && byId.ContainsKey(linked) ? linked : folders.OwnerOf(row.RootFolderId, row.RelativePath)) is { } owner)
                ownerOf[row.Id] = owner;
        }

        if (search != null)
        {
            // Case counts for a path, as in the list of files. A title is found either way.
            var filtered = new Dictionary<int, Row>();
            foreach (var (id, row) in filesById)
            {
                if (row.RelativePath.Contains(search, StringComparison.Ordinal)
                    || (ownerOf.TryGetValue(id, out var owner) && titled!.Contains(owner)))
                    filtered[id] = row;
            }
            filesById = filtered;
        }

        // Without a state the list takes a resolved finding of the kind too, which nothing here has read.
        List<KindCount> kinds;
        if (state == null || filesById.Count == 0)
        {
            kinds = [];
        }
        else
        {
            var kindCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var fileId in filesById.Keys)
            {
                if (!findingsByFile.TryGetValue(fileId, out var list) || list.Count == 0) continue;
                if (list.Count == 1)
                {
                    var k = list[0].Kind;
                    kindCounts[k] = kindCounts.GetValueOrDefault(k) + 1;
                }
                else
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        var k = list[i].Kind;
                        var seen = false;
                        for (var j = 0; j < i; j++)
                        {
                            if (list[j].Kind == k) { seen = true; break; }
                        }
                        if (!seen) kindCounts[k] = kindCounts.GetValueOrDefault(k) + 1;
                    }
                }
            }
            kinds = new List<KindCount>(kindCounts.Count);
            foreach (var (k, count) in kindCounts) kinds.Add(new KindCount(k, count));
        }

        if (filter.Kind is { } kind)
        {
            var filtered = new Dictionary<int, Row>();
            if (ofKind != null)
            {
                foreach (var (id, row) in filesById)
                    if (ofKind.Contains(id)) filtered[id] = row;
            }
            else
            {
                foreach (var (id, row) in filesById)
                {
                    if (!findingsByFile.TryGetValue(id, out var list)) continue;
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i].Kind == kind) { filtered[id] = row; break; }
                    }
                }
            }
            filesById = filtered;
        }
        if (filter is { Kind: "unlinked", Case: { } wanted })
        {
            if (filesById.Count == 0)
            {
                filesById = [];
            }
            else
            {
                var ids = filesById.Keys.ToArray();
                var ofCase = (await matches.ClassifyAsync(db.HealthFiles.Where(f => EF.Parameter(ids).Contains(f.Id)), ct))
                    .Where(c => c.Case == wanted).Select(c => c.Id).ToHashSet();
                var filtered = new Dictionary<int, Row>(ofCase.Count);
                foreach (var (id, row) in filesById)
                    if (ofCase.Contains(id)) filtered[id] = row;
                filesById = filtered;
            }
        }
        return new Matched
        {
            Files = filesById,
            Findings = findingsByFile,
            OwnerOf = ownerOf,
            Series = byId,
            Folders = folders,
            Kinds = kinds,
            AllLiveLoaded = state == null && filter.RootId == null && search == null && filter.Kind == null && only == null,
        };
    }

    private sealed class SeriesAccumulator(Owner owner, bool offline)
    {
        public Owner Owner { get; } = owner;
        public bool Offline { get; } = offline;
        public int Files;
        public int[]? GroupCounts;

        public int BrokenCount => GroupCounts == null ? 0 : GroupCounts[MissingRank] + GroupCounts[DamagedRank];
    }

    private static List<GroupCount> ToGroupCounts(int[]? counts)
    {
        if (counts == null) return [];
        var list = new List<GroupCount>();
        for (var i = 0; i < counts.Length; i++)
            if (counts[i] > 0) list.Add(new GroupCount(Groups.Worst[i], counts[i]));
        return list;
    }

    public async Task<SeriesPage> PageAsync(Filter filter, int page, CancellationToken ct)
    {
        var matched = await MatchAsync(filter, ct);
        var offline = await HealthMonitor.OfflineRootsAsync(db, ct);

        var bySeries = new Dictionary<int, SeriesAccumulator>();
        var looseCount = 0;
        Dictionary<string, int>? looseFolderCounts = null;
        int[]? looseGroupCounts = null;

        foreach (var row in matched.Files.Values)
        {
            var rank = GroupRank(matched.FindingsOf(row.Id), filter);
            if (matched.OwnerOf.TryGetValue(row.Id, out var ownerId))
            {
                if (!bySeries.TryGetValue(ownerId, out var acc))
                {
                    var owner = matched.Series[ownerId];
                    acc = new SeriesAccumulator(owner, offline.Contains(owner.RootFolderId));
                    bySeries[ownerId] = acc;
                }
                acc.Files++;
                if (rank >= 0) (acc.GroupCounts ??= new int[Groups.Worst.Length])[rank]++;
            }
            else
            {
                looseCount++;
                var top = LibraryPaths.TopFolder(row.RelativePath) ?? "";
                looseFolderCounts ??= new Dictionary<string, int>(LibraryPaths.FolderComparer);
                looseFolderCounts[top] = looseFolderCounts.GetValueOrDefault(top) + 1;
                if (rank >= 0) (looseGroupCounts ??= new int[Groups.Worst.Length])[rank]++;
            }
        }

        // What can be acted on first; then what is lost or broken, most files first.
        var groups = bySeries.Values
            .OrderBy(g => g.Offline)
            .ThenByDescending(g => g.BrokenCount)
            .ThenByDescending(g => g.Files)
            .ThenBy(g => g.Owner.Title, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Owner.Id)
            .ToList();
        var skip = (Math.Clamp(page, 1, int.MaxValue / PageSize) - 1) * PageSize;
        var shown = groups.Skip(skip).Take(PageSize).ToList();
        var parts = await PartsAsync(shown.Select(g => g.Owner).ToList(), matched, filter, ct);
        var sourced = await sources.SeriesWithEnabledMappingAsync(db, shown.Select(g => g.Owner.Id).ToList(), ct);
        var before = 0;
        var beforeLimit = Math.Min(skip, groups.Count);
        for (var i = 0; i < beforeLimit; i++) before += groups[i].Files;

        LooseFiles? looseDto = null;
        if (looseCount > 0)
        {
            var looseNames = looseFolderCounts!
                .OrderByDescending(g => g.Value).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Take(LooseNames).Select(g => g.Key).ToList();
            looseDto = new LooseFiles(looseCount, looseFolderCounts!.Count, looseNames, ToGroupCounts(looseGroupCounts));
        }

        return new SeriesPage(groups.Count, matched.Files.Count, before,
            shown.Select(g =>
            {
                var (title, cover, files) = parts[g.Owner.Id];
                return new SeriesRow(g.Owner.Id, title, cover, g.Files, files.Count, ToGroupCounts(g.GroupCounts), Runs(files), g.Offline,
                    g.Offline ? [] : Actions(files, matched, filter, sourced.Contains(g.Owner.Id)));
            }).ToList(),
            looseDto,
            matched.Kinds);
    }

    /// <summary>Null when the series is gone.</summary>
    public async Task<SeriesMap?> MapAsync(int seriesId, Filter filter, CancellationToken ct)
    {
        var owner = await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
            .Select(s => new Owner(s.Id, s.RootFolderId, s.FolderName, s.Title)).FirstOrDefaultAsync(ct);
        if (owner == null) return null;
        var (title, cover, files) = (await PartsAsync([owner], await MatchAsync(filter, ct, seriesId), filter, ct))[seriesId];
        // Under a state filter nothing above has read what somebody answered before.
        var reviewed = (await db.HealthFindings.Where(i => i.State == "acknowledged" || i.State == "ignored")
                .Join(db.HealthFiles.Where(f => !f.Removed && (f.SeriesId == seriesId || f.SeriesId == null)), i => i.FileId, f => f.Id, (i, f) => new { f.Id, Found = i.Version, f.Version })
                .Where(x => x.Found == x.Version).Select(x => x.Id).ToListAsync(ct)).ToHashSet();
        files = files.Select(f => f with { Reviewed = reviewed.Contains(f.Id) }).ToList();
        return new SeriesMap(seriesId, title, cover, (await HealthMonitor.OfflineRootsAsync(db, ct)).Contains(owner.RootFolderId), files);
    }

    /// <summary>
    /// Requests a new copy of every file of the series that the filter covers and that is in one of
    /// <paramref name="groups"/>. Which files, and which version of each, is settled before the first
    /// request, so one that changes meanwhile is refused like a single one would be.
    /// <para>
    /// Refuses as a whole when nothing could come of it. After that it goes to the end whatever the
    /// browser does, and each file that was left out comes back with its reason.
    /// </para>
    /// </summary>
    public async Task<RepairResult> RepairAsync(int seriesId, IReadOnlyCollection<string> groups, Filter filter, int userId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().Where(s => s.Id == seriesId).Select(s => new { s.RootFolderId, s.RootFolder!.Path }).FirstOrDefaultAsync(ct)
            ?? throw new HealthRefusedException("error.health.reviewStale");
        if (!Directory.Exists(series.Path) || (await HealthMonitor.OfflineRootsAsync(db, ct)).Contains(series.RootFolderId))
            throw new HealthRefusedException("error.health.rootUnavailable");
        if (!await sources.HasEnabledMappingAsync(db, seriesId, ct))
            throw new HealthRefusedException("error.download.noEnabledMapping");
        var matched = await MatchAsync(filter, ct, seriesId);
        var ids = matched.Files.Values
            .Where(f => f.ChapterFileId != null && matched.OwnerOf.GetValueOrDefault(f.Id) == seriesId && groups.Contains(GroupOf(Actionable(matched, f.Id, filter), filter)))
            .Select(f => f.Id).ToArray();
        if (ids.Length == 0) throw new HealthRefusedException("error.health.reviewStale");
        var files = (await db.HealthFiles.AsNoTracking().Where(f => EF.Parameter(ids).Contains(f.Id))
                .Select(f => new { f.Id, f.RelativePath, f.Size, f.VerifiedVersion }).ToListAsync(ct))
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();

        const string RateLimited = "error.sourceMapping.compareRateLimited";
        // Once every source of the series has turned a request away, the files after it are not asked for.
        var limited = false;
        var requested = 0;
        var verifying = new List<int>();
        var failures = new List<RepairFailure>();
        foreach (var file in files)
        {
            if (ComicFile.IsPdf(file.RelativePath))
            {
                failures.Add(new(file.Id, file.RelativePath, "health.repair.pdfUnsupported"));
                continue;
            }
            if (limited)
            {
                failures.Add(new(file.Id, file.RelativePath, RateLimited));
                continue;
            }
            // A replacement needs the hash of what it replaces, which a file only indexed so far has not got.
            if (file.Size >= 0 && file.VerifiedVersion != ArchiveHealthAnalyzer.VerifyVersion)
            {
                verifying.Add(file.Id);
                continue;
            }
            try
            {
                await operations.RequestAsync(file.Id, matched.Files[file.Id].Version, null, userId, CancellationToken.None);
                requested++;
                continue;
            }
            catch (HealthRefusedException ex) { failures.Add(new(file.Id, file.RelativePath, ex.Key)); }
            catch (ChapterUnavailableException ex) { failures.Add(new(file.Id, file.RelativePath, ex.Key)); }
            catch (SourceRateLimitedException)
            {
                limited = true;
                failures.Add(new(file.Id, file.RelativePath, RateLimited));
            }
            // Whatever it is, a source that timed out included: the files after it still get their turn.
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not request a replacement for health file {FileId}", file.Id);
                failures.Add(new(file.Id, file.RelativePath, "error.health.operationFailed"));
            }
            // What a failed request had tracked must not go out with the next one.
            db.ChangeTracker.Clear();
        }
        if (verifying.Count > 0)
        {
            db.HealthScans.Add(new HealthScan { FileIdsJson = JsonSerializer.Serialize(verifying), Force = true, Verify = true });
            await db.SaveChangesAsync(CancellationToken.None);
            HealthWorker.Wake();
        }
        return new RepairResult(requested, verifying.Count, failures);
    }

    public async Task<RunningOperation?> RunningAsync(int fileId, CancellationToken ct) =>
        await db.HealthOperations.AsNoTracking()
            .Where(o => o.FileId == fileId && o.Status != "completed" && o.Status != "failed" && o.Status != "cancelled")
            .OrderByDescending(o => o.Id)
            .Select(o => new RunningOperation(o.Id, o.Kind, o.Status,
                db.DownloadQueue.Count(q => q.HealthOperationId == o.Id && q.Status == QueueStatus.Completed),
                db.DownloadQueue.Count(q => q.HealthOperationId == o.Id)))
            .FirstOrDefaultAsync(ct);

    public async Task<FileSeries?> SeriesOfAsync(int fileId, CancellationToken ct)
    {
        var file = await db.HealthFiles.AsNoTracking().Where(f => f.Id == fileId)
            .Select(f => new { f.RootFolderId, f.SeriesId, f.RelativePath }).FirstOrDefaultAsync(ct);
        if (file == null) return null;
        var owner = file.SeriesId;
        if (owner == null)
        {
            var folders = await db.Series.AsNoTracking().Where(s => s.RootFolderId == file.RootFolderId)
                .Select(s => new { s.Id, s.RootFolderId, s.FolderName }).ToListAsync(ct);
            owner = new HealthMatchService.SeriesFolders(folders.Select(s => (s.Id, s.RootFolderId, s.FolderName)))
                .OwnerOf(file.RootFolderId, file.RelativePath);
        }
        var face = await db.Series.AsNoTracking().Where(s => s.Id == owner)
            .Select(s => new { s.Id, s.Title, s.OriginalTitle, s.AltTitles, s.CoverPath, s.LastMetadataRefresh }).FirstOrDefaultAsync(ct);
        if (face == null) return null;
        var language = await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);
        return new FileSeries(face.Id, SeriesDto.DisplayTitleFor(face.Title, face.OriginalTitle, face.AltTitles ?? [], language),
            SeriesDto.CoverUrlFor(face.Id, face.CoverPath, face.LastMetadataRefresh));
    }

    /// <summary>With no state asked for, what somebody already acknowledged or ignored is not offered again.</summary>
    private static IEnumerable<Finding> Actionable(Matched matched, int fileId, Filter filter)
    {
        var wantedState = filter.State ?? "open";
        var findings = matched.FindingsOf(fileId);
        for (var i = 0; i < findings.Count; i++)
            if (findings[i].State == wantedState) yield return findings[i];
    }

    /// <summary>What the row's button does, for its worst kind first, and then the rest for its menu.</summary>
    private static List<RowAction> Actions(List<MapFile> files, Matched matched, Filter filter, bool hasSource)
    {
        if (filter.State == "resolved") return [];
        var listed = files.Where(f => f.Listed)
            .Select(f => (File: f, Group: GroupOf(Actionable(matched, f.Id, filter), filter)))
            .Where(x => x.Group != Groups.Fine).ToList();
        var actions = new List<(int Rank, RowAction Action)>();
        void Add(string kind, IEnumerable<(MapFile File, string Group)> of, bool opens = false)
        {
            var all = of.ToList();
            if (all.Count > 0) actions.Add((all.Min(x => Rank[x.Group]), new RowAction(kind, all.Count, opens ? all[0].File.Id : null)));
        }
        Add(hasSource ? "download" : "sources", listed.Where(Replaceable));
        Add("compare", listed.Where(x => x.Group == Groups.Duplicate), opens: true);
        Add("import", listed.Where(x => x.Group == Groups.Unlinked && x.File.Importable));
        Add("records", listed.Where(x => x.Group == Groups.Size));
        Add("look", listed.Where(x => x.Group is Groups.Unreadable or Groups.Other
            || (x.Group == Groups.Unlinked && !x.File.Importable) || (x.Group == Groups.Damaged && !x.File.Linked)), opens: true);
        return actions.OrderBy(a => a.Rank).Select(a => a.Action).ToList();
        static bool Replaceable((MapFile File, string Group) x) => x.File.Linked && (x.Group is Groups.Missing or Groups.Damaged);
    }

    /// <summary>Title, cover and every live file of each series, in reading order.</summary>
    private async Task<Dictionary<int, (string Title, string? Cover, List<MapFile> Files)>> PartsAsync(
        List<Owner> owners, Matched matched, Filter filter, CancellationToken ct)
    {
        if (owners.Count == 0) return [];
        var ids = owners.Select(o => o.Id).ToArray();
        var idSet = ids.ToHashSet();
        var language = await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);
        var faces = await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.OriginalTitle, s.AltTitles, s.CoverPath, s.LastMetadataRefresh }).ToDictionaryAsync(s => s.Id, ct);

        var filesBySeries = new Dictionary<int, List<Row>>(ids.Length);
        if (matched.AllLiveLoaded)
        {
            foreach (var row in matched.Files.Values)
            {
                if (!matched.OwnerOf.TryGetValue(row.Id, out var ownerId) || !idSet.Contains(ownerId)) continue;
                if (row.SeriesId != null && row.SeriesId.Value != ownerId) continue;
                AddRow(filesBySeries, ownerId, row);
            }
        }
        else
        {
            await foreach (var row in db.HealthFiles.AsNoTracking()
                .Where(f => f.SeriesId != null && ids.Contains(f.SeriesId.Value) && !f.Removed)
                .Select(f => new Row(f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                AddRow(filesBySeries, row.SeriesId!.Value, row);
            }
            // Files no record points at belong to the series whose folder they sit in.
            var roots = owners.Select(o => o.RootFolderId).Distinct().ToArray();
            await foreach (var row in db.HealthFiles.AsNoTracking()
                .Where(f => !f.Removed && f.SeriesId == null && roots.Contains(f.RootFolderId) && string.Compare(f.RelativePath, "") >= 0)
                .Select(f => new Row(f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                if (matched.Folders.OwnerOf(row.RootFolderId, row.RelativePath) is { } ownerId && idSet.Contains(ownerId))
                    AddRow(filesBySeries, ownerId, row);
            }
        }

        List<int>? duplicateIds = null;
        HashSet<int>? unlinkedSeries = null;
        foreach (var (seriesId, seriesFiles) in filesBySeries)
        {
            var hasUnlinked = false;
            foreach (var f in seriesFiles)
            {
                var findings = matched.FindingsOf(f.Id);
                if (findings.Count == 0) continue;
                if (!hasUnlinked && GroupRank(findings, filter) == UnlinkedRank)
                {
                    hasUnlinked = true;
                    (unlinkedSeries ??= []).Add(seriesId);
                }
                for (var i = 0; i < findings.Count; i++)
                {
                    if (findings[i].Kind == "duplicate")
                    {
                        (duplicateIds ??= []).Add(f.Id);
                        break;
                    }
                }
            }
        }

        var byRecord = new Dictionary<int, List<ChapterRecordRow>>();
        Dictionary<int, List<ChapterSeriesRow>>? bySeries = null;
        if (unlinkedSeries == null)
        {
            await foreach (var c in db.Chapters.AsNoTracking()
                .Where(c => ids.Contains(c.SeriesId) && c.ChapterFileId != null)
                .Select(c => new ChapterRecordRow(c.ChapterFileId!.Value, c.Number, c.Volume))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                AddRecordChapter(byRecord, c.ChapterFileId, c);
            }
        }
        else
        {
            bySeries = new Dictionary<int, List<ChapterSeriesRow>>(unlinkedSeries.Count);
            IQueryable<Chapter> chapterQuery;
            if (unlinkedSeries.Count == ids.Length)
            {
                chapterQuery = db.Chapters.AsNoTracking().Where(c => ids.Contains(c.SeriesId));
            }
            else
            {
                var unlinkedIds = unlinkedSeries.ToArray();
                chapterQuery = db.Chapters.AsNoTracking()
                    .Where(c => ids.Contains(c.SeriesId) && (c.ChapterFileId != null || unlinkedIds.Contains(c.SeriesId)));
            }
            await foreach (var c in chapterQuery
                .Select(c => new ChapterSeriesRow(c.SeriesId, c.ChapterFileId, c.Number, c.Volume))
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                if (c.ChapterFileId is { } recordId)
                    AddRecordChapter(byRecord, recordId, new ChapterRecordRow(recordId, c.Number, c.Volume));
                if (unlinkedSeries.Contains(c.SeriesId))
                {
                    if (!bySeries.TryGetValue(c.SeriesId, out var list))
                    {
                        list = [];
                        bySeries[c.SeriesId] = list;
                    }
                    list.Add(c);
                }
            }
        }

        HashSet<int>? spares = null;
        if (duplicateIds != null)
        {
            var twice = duplicateIds.ToArray();
            spares = (await HealthDuplicates.GroupsAsync(db, db.HealthFiles.Where(f => EF.Parameter(twice).Contains(f.Id) && f.ContentHash != null).Select(f => f.ContentHash!).Distinct(), ct))
                .Values.SelectMany(g => g).Where(c => c.Spare).Select(c => c.Id).ToHashSet();
        }

        var result = new Dictionary<int, (string Title, string? Cover, List<MapFile> Files)>(owners.Count);
        foreach (var o in owners)
        {
            if (!faces.TryGetValue(o.Id, out var face)) continue;
            var seriesFiles = filesBySeries.TryGetValue(o.Id, out var list) ? list : null;
            List<MapFile> map;
            if (seriesFiles == null || seriesFiles.Count == 0)
            {
                map = [];
            }
            else
            {
                var entries = new List<(decimal? At, int? Volume, MapFile File)>(seriesFiles.Count);
                List<ChapterSeriesRow>? seriesChapters = null;
                bySeries?.TryGetValue(o.Id, out seriesChapters);

                foreach (var f in seriesFiles)
                {
                    var numCount = 0;
                    decimal minNum = 0, maxNum = 0;
                    var volCount = 0;
                    int minVol = 0, maxVol = 0;
                    if (f.ChapterFileId is { } record && byRecord.TryGetValue(record, out var held))
                    {
                        for (var i = 0; i < held.Count; i++)
                        {
                            var c = held[i];
                            if (c.Number is { } n)
                            {
                                if (numCount == 0) minNum = maxNum = n;
                                else { if (n < minNum) minNum = n; if (n > maxNum) maxNum = n; }
                                numCount++;
                            }
                            if (c.Volume is { } v)
                            {
                                if (volCount == 0) minVol = maxVol = v;
                                else { if (v < minVol) minVol = v; if (v > maxVol) maxVol = v; }
                                volCount++;
                            }
                        }
                    }
                    // One numbered chapter needs no name to say what it is.
                    var parsed = numCount == 1 ? new ParsedReleaseFile(null, null, null) : ReleaseNameParser.ParseFileName(f.RelativePath);
                    // A volume that holds numbered chapters still says its volume, and is read where they are.
                    var asVolume = parsed.IsVolume || (numCount == 0 && volCount > 0);
                    var listed = matched.Files.ContainsKey(f.Id);
                    var findings = matched.FindingsOf(f.Id);
                    var group = GroupOf(findings, filter);
                    var importable = false;
                    if (group == Groups.Unlinked && parsed.IsRecognized && seriesChapters != null)
                    {
                        var anyMatched = false;
                        var allFree = true;
                        for (var i = 0; i < seriesChapters.Count; i++)
                        {
                            var c = seriesChapters[i];
                            if (!parsed.Names(c.Number, c.Volume)) continue;
                            anyMatched = true;
                            if (c.ChapterFileId != null) { allFree = false; break; }
                        }
                        importable = anyMatched && allFree;
                    }
                    List<string> fileKinds;
                    if (findings.Count == 0) fileKinds = [];
                    else
                    {
                        fileKinds = new List<string>(findings.Count);
                        for (var i = 0; i < findings.Count; i++) fileKinds.Add(findings[i].Kind);
                    }
                    entries.Add((
                        At: numCount > 0 ? minNum : asVolume ? null : parsed.Number,
                        Volume: volCount > 0 ? minVol : parsed.Volume,
                        File: new MapFile(f.Id, f.Version, f.RelativePath,
                            asVolume ? null : numCount > 0 ? minNum : parsed.Number,
                            asVolume ? null : numCount > 0 ? maxNum : parsed.NumberEnd ?? parsed.Number,
                            asVolume ? parsed.Volume ?? (volCount > 0 ? minVol : null) : null,
                            asVolume ? (parsed.IsVolume ? parsed.VolumeEnd ?? parsed.Volume : (volCount > 0 ? maxVol : null)) : null,
                            group, listed, f.ChapterFileId != null, spares?.Contains(f.Id) == true, importable,
                            fileKinds, Reviewed: false)));
                }
                // Volumes without numbered chapters come before the chapters, a name that says nothing last.
                entries.Sort(static (a, b) =>
                {
                    var aUnknown = a.At == null && a.Volume == null;
                    var bUnknown = b.At == null && b.Volume == null;
                    var cmp = aUnknown.CompareTo(bUnknown);
                    if (cmp != 0) return cmp;
                    cmp = (a.At ?? decimal.MinValue).CompareTo(b.At ?? decimal.MinValue);
                    if (cmp != 0) return cmp;
                    cmp = (a.Volume ?? int.MaxValue).CompareTo(b.Volume ?? int.MaxValue);
                    if (cmp != 0) return cmp;
                    return StringComparer.OrdinalIgnoreCase.Compare(a.File.RelativePath, b.File.RelativePath);
                });
                map = new List<MapFile>(entries.Count);
                for (var i = 0; i < entries.Count; i++) map.Add(entries[i].File);
            }
            result[o.Id] = (SeriesDto.DisplayTitleFor(face.Title, face.OriginalTitle, face.AltTitles ?? [], language),
                SeriesDto.CoverUrlFor(face.Id, face.CoverPath, face.LastMetadataRefresh), map);
        }
        return result;

        static void AddRow(Dictionary<int, List<Row>> map, int seriesId, Row row)
        {
            if (!map.TryGetValue(seriesId, out var list))
            {
                list = [];
                map[seriesId] = list;
            }
            list.Add(row);
        }

        static void AddRecordChapter(Dictionary<int, List<ChapterRecordRow>> map, int recordId, ChapterRecordRow row)
        {
            if (!map.TryGetValue(recordId, out var list))
            {
                list = new List<ChapterRecordRow>(1);
                map[recordId] = list;
            }
            list.Add(row);
        }
    }

    private static List<StateRun> Runs(List<MapFile> files)
    {
        var runs = new List<StateRun>();
        foreach (var file in files)
        {
            var label = file.Group == Groups.Fine ? null : Label(file);
            if (runs.Count > 0 && runs[^1].Group == file.Group) runs[^1] = runs[^1] with { Count = runs[^1].Count + 1, Last = label };
            else runs.Add(new StateRun(file.Group, 1, label, label));
        }
        return runs;

        // Of chapters only: a run says "chapters 41 to 48".
        static string? Label(MapFile file) => file.Number?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
    }
}
