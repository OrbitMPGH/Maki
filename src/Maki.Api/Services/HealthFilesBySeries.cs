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
    IUserSettings userSettings, ILogger<HealthFilesBySeries> logger)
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

    /// <param name="Kind">download, import, compare, records or look.</param>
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

    private sealed record Row(int Id, int RootFolderId, int? SeriesId, int? ChapterFileId, string RelativePath, string Version);
    private sealed record Finding(int FileId, string Kind, string State);
    private sealed record Owner(int Id, int RootFolderId, string FolderName, string Title);

    private sealed class Matched
    {
        public required Dictionary<int, Row> Files { get; init; }
        public required ILookup<int, Finding> Findings { get; init; }
        /// <summary>A file's series, by its record or by the folder it sits in. Absent when no series owns it.</summary>
        public required Dictionary<int, int> OwnerOf { get; init; }
        public required Dictionary<int, Owner> Series { get; init; }
        public required List<KindCount> Kinds { get; init; }
    }

    private static readonly Dictionary<string, int> Rank = Groups.Worst.Select((g, i) => (g, i)).ToDictionary(x => x.g, x => x.i);

    /// <summary>The findings a file stands for under the filter: the kind asked for, or else its worst.</summary>
    private static string GroupOf(IEnumerable<Finding> findings, Filter filter)
    {
        string? worst = null;
        foreach (var finding in findings)
        {
            var group = Groups.Of(finding.Kind);
            if (filter.Kind == finding.Kind) return group;
            if (worst == null || Rank[group] < Rank[worst]) worst = group;
        }
        return worst ?? Groups.Fine;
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
            null => db.HealthFindings.Where(i => i.State != "resolved"),
            "open" => db.HealthFindings.Where(i => i.State == "open"),
            _ => db.HealthFindings.Where(i => i.State == state),
        };
        List<Row> rows;
        List<Finding> findings;
        HashSet<int>? ofKind = null;
        if (state == null)
        {
            // The comparison is always true: it lets SQLite walk the index of live paths instead of the
            // whole table, whose Removed column sits behind the analysis.
            rows = await live.Where(f => string.Compare(f.RelativePath, "") >= 0)
                .Select(f => new Row(f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version)).ToListAsync(ct);
            var versions = rows.ToDictionary(f => f.Id, f => f.Version);
            findings = (await stated.Select(i => new { i.FileId, i.Kind, i.State, i.Version }).ToListAsync(ct))
                .Where(i => versions.TryGetValue(i.FileId, out var version) && version == i.Version)
                .Select(i => new Finding(i.FileId, i.Kind, i.State)).ToList();
            if (filter.Kind is { } anyState)
            {
                ofKind = (await db.HealthFindings.Where(i => i.Kind == anyState).Select(i => new { i.FileId, i.Version }).ToListAsync(ct))
                    .Where(i => versions.TryGetValue(i.FileId, out var version) && version == i.Version)
                    .Select(i => i.FileId).ToHashSet();
            }
        }
        else
        {
            var found = await stated
                .Join(live, i => i.FileId, f => f.Id, (i, f) => new { i.Kind, i.State, Found = i.Version, f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version })
                .Where(x => x.Found == x.Version).ToListAsync(ct);
            findings = found.Select(x => new Finding(x.Id, x.Kind, x.State)).ToList();
            rows = found.DistinctBy(x => x.Id)
                .Select(x => new Row(x.Id, x.RootFolderId, x.SeriesId, x.ChapterFileId, x.RelativePath, x.Version)).ToList();
        }

        var series = await db.Series.AsNoTracking().Select(s => new Owner(s.Id, s.RootFolderId, s.FolderName, s.Title)).ToListAsync(ct);
        var byId = series.ToDictionary(s => s.Id);
        var folders = new HealthMatchService.SeriesFolders(series.Select(s => (s.Id, s.RootFolderId, s.FolderName)));
        var ownerOf = new Dictionary<int, int>();
        foreach (var row in rows)
            if ((row.SeriesId is { } linked && byId.ContainsKey(linked) ? linked : folders.OwnerOf(row.RootFolderId, row.RelativePath)) is { } owner)
                ownerOf[row.Id] = owner;

        if (search != null)
        {
            var titled = (await db.Series.AsNoTracking().Select(s => new { s.Id, s.Title, s.OriginalTitle, s.AltTitles }).ToListAsync(ct))
                .Where(s => Has(s.Title) || Has(s.OriginalTitle) || (s.AltTitles?.Any(a => Has(a.Title)) ?? false))
                .Select(s => s.Id).ToHashSet();
            // Case counts for a path, as in the list of files. A title is found either way.
            rows = rows.Where(f => f.RelativePath.Contains(search, StringComparison.Ordinal)
                || (ownerOf.TryGetValue(f.Id, out var owner) && titled.Contains(owner))).ToList();
            bool Has(string? title) => title?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;
        }

        var kept = rows.Select(f => f.Id).ToHashSet();
        var byFile = findings.ToLookup(i => i.FileId);
        // Without a state the list takes a resolved finding of the kind too, which nothing here has read.
        var kinds = state == null ? [] : findings.Where(i => kept.Contains(i.FileId)).GroupBy(i => i.Kind)
            .Select(g => new KindCount(g.Key, g.Select(i => i.FileId).Distinct().Count())).ToList();
        if (filter.Kind is { } kind)
            rows = rows.Where(f => ofKind?.Contains(f.Id) ?? byFile[f.Id].Any(i => i.Kind == kind)).ToList();
        if (filter is { Kind: "unlinked", Case: { } wanted })
        {
            var ids = rows.Select(f => f.Id).ToArray();
            var ofCase = (await matches.ClassifyAsync(db.HealthFiles.Where(f => EF.Parameter(ids).Contains(f.Id)), ct))
                .Where(c => c.Case == wanted).Select(c => c.Id).ToHashSet();
            rows = rows.Where(f => ofCase.Contains(f.Id)).ToList();
        }
        return new Matched { Files = rows.ToDictionary(f => f.Id), Findings = byFile, OwnerOf = ownerOf, Series = byId, Kinds = kinds };
    }

    public async Task<SeriesPage> PageAsync(Filter filter, int page, CancellationToken ct)
    {
        var matched = await MatchAsync(filter, ct);
        var offline = await HealthMonitor.OfflineRootsAsync(db, ct);
        var groups = matched.Files.Values.Where(f => matched.OwnerOf.ContainsKey(f.Id))
            .GroupBy(f => matched.OwnerOf[f.Id])
            .Select(g =>
            {
                var owner = matched.Series[g.Key];
                return new { Owner = owner, Files = g.Count(), Counts = Count(g), Offline = offline.Contains(owner.RootFolderId) };
            })
            // What can be acted on first; then what is lost or broken, most files first.
            .OrderBy(g => g.Offline)
            .ThenByDescending(g => Of(g.Counts, Groups.Missing) + Of(g.Counts, Groups.Damaged))
            .ThenByDescending(g => g.Files)
            .ThenBy(g => g.Owner.Title, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Owner.Id)
            .ToList();
        var skip = (Math.Clamp(page, 1, int.MaxValue / PageSize) - 1) * PageSize;
        var shown = groups.Skip(skip).Take(PageSize).ToList();
        var parts = await PartsAsync(shown.Select(g => g.Owner).ToList(), matched, filter, ct);
        var loose = matched.Files.Values.Where(f => !matched.OwnerOf.ContainsKey(f.Id)).ToList();
        var looseFolders = loose.GroupBy(f => LibraryPaths.TopFolder(f.RelativePath) ?? "", LibraryPaths.FolderComparer)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
        return new SeriesPage(groups.Count, matched.Files.Count, groups.Take(skip).Sum(g => g.Files),
            shown.Select(g =>
            {
                var (title, cover, files) = parts[g.Owner.Id];
                return new SeriesRow(g.Owner.Id, title, cover, g.Files, files.Count, g.Counts, Runs(files), g.Offline,
                    g.Offline ? [] : Actions(files, matched, filter));
            }).ToList(),
            loose.Count == 0 ? null : new LooseFiles(loose.Count, looseFolders.Count,
                looseFolders.Take(LooseNames).Select(g => g.Key).ToList(), Count(loose)),
            matched.Kinds);

        List<GroupCount> Count(IEnumerable<Row> files) => files
            .GroupBy(f => GroupOf(matched.Findings[f.Id], filter)).Where(g => g.Key != Groups.Fine)
            .Select(g => new GroupCount(g.Key, g.Count())).OrderBy(g => Rank[g.Group]).ToList();
        static int Of(List<GroupCount> counts, string group) => counts.FirstOrDefault(c => c.Group == group)?.Count ?? 0;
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
        if (!await db.SourceMappings.AnyAsync(m => m.Enabled && m.SeriesId == seriesId, ct))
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
    private static IEnumerable<Finding> Actionable(Matched matched, int fileId, Filter filter) =>
        matched.Findings[fileId].Where(i => i.State == (filter.State ?? "open"));

    /// <summary>What the row's button does, for its worst kind first, and then the rest for its menu.</summary>
    private static List<RowAction> Actions(List<MapFile> files, Matched matched, Filter filter)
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
        Add("download", listed.Where(Replaceable));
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
        var language = await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);
        var faces = await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.OriginalTitle, s.AltTitles, s.CoverPath, s.LastMetadataRefresh }).ToDictionaryAsync(s => s.Id, ct);

        var files = await db.HealthFiles.AsNoTracking().Where(f => f.SeriesId != null && ids.Contains(f.SeriesId.Value) && !f.Removed)
            .Select(f => new Row(f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version)).ToListAsync(ct);
        // Files no record points at belong to the series whose folder they sit in.
        var folders = new HealthMatchService.SeriesFolders(matched.Series.Values.Select(s => (s.Id, s.RootFolderId, s.FolderName)));
        var roots = owners.Select(o => o.RootFolderId).Distinct().ToArray();
        var owned = files.ToLookup(f => f.SeriesId!.Value);
        var unowned = (await db.HealthFiles.AsNoTracking()
                .Where(f => !f.Removed && f.SeriesId == null && roots.Contains(f.RootFolderId) && string.Compare(f.RelativePath, "") >= 0)
                .Select(f => new Row(f.Id, f.RootFolderId, f.SeriesId, f.ChapterFileId, f.RelativePath, f.Version)).ToListAsync(ct))
            .Select(f => (File: f, Owner: folders.OwnerOf(f.RootFolderId, f.RelativePath)))
            .Where(x => x.Owner is { } o && ids.Contains(o)).ToLookup(x => x.Owner!.Value, x => x.File);

        var chapters = (await db.Chapters.AsNoTracking().Where(c => ids.Contains(c.SeriesId))
            .Select(c => new { c.SeriesId, c.ChapterFileId, c.Number, c.Volume }).ToListAsync(ct));
        var byRecord = chapters.Where(c => c.ChapterFileId != null).ToLookup(c => c.ChapterFileId!.Value);
        var bySeries = chapters.ToLookup(c => c.SeriesId);

        var twice = files.Concat(unowned.SelectMany(g => g)).Select(f => f.Id).Where(id => matched.Findings[id].Any(i => i.Kind == "duplicate")).ToArray();
        var spares = twice.Length == 0
            ? []
            : (await HealthDuplicates.GroupsAsync(db, db.HealthFiles.Where(f => EF.Parameter(twice).Contains(f.Id) && f.ContentHash != null).Select(f => f.ContentHash!).Distinct(), ct))
                .Values.SelectMany(g => g).Where(c => c.Spare).Select(c => c.Id).ToHashSet();

        return owners.Where(o => faces.ContainsKey(o.Id)).ToDictionary(o => o.Id, o =>
        {
            var face = faces[o.Id];
            var map = owned[o.Id].Concat(unowned[o.Id]).Select(f =>
            {
                var held = f.ChapterFileId is { } record ? byRecord[record].ToList() : [];
                var numbers = held.Where(c => c.Number != null).Select(c => c.Number!.Value).ToList();
                var volumes = held.Where(c => c.Volume != null).Select(c => c.Volume!.Value).ToList();
                // One numbered chapter needs no name to say what it is.
                var parsed = numbers.Count == 1 ? new ParsedReleaseFile(null, null, null) : ReleaseNameParser.ParseFileName(f.RelativePath);
                // A volume that holds numbered chapters still says its volume, and is read where they are.
                var asVolume = parsed.IsVolume || (numbers.Count == 0 && volumes.Count > 0);
                var listed = matched.Files.ContainsKey(f.Id);
                var findings = matched.Findings[f.Id].ToList();
                var group = GroupOf(findings, filter);
                var importable = group == Groups.Unlinked && parsed.IsRecognized
                    && bySeries[o.Id].Where(c => parsed.Names(c.Number, c.Volume)).ToList() is { Count: > 0 } named
                    && named.All(c => c.ChapterFileId == null);
                return (
                    At: numbers.Count > 0 ? numbers.Min() : asVolume ? null : parsed.Number,
                    Volume: volumes.Count > 0 ? volumes.Min() : parsed.Volume,
                    File: new MapFile(f.Id, f.Version, f.RelativePath,
                        asVolume ? null : numbers.Count > 0 ? numbers.Min() : parsed.Number,
                        asVolume ? null : numbers.Count > 0 ? numbers.Max() : parsed.NumberEnd ?? parsed.Number,
                        asVolume ? parsed.Volume ?? volumes.Min() : null,
                        asVolume ? parsed.IsVolume ? parsed.VolumeEnd ?? parsed.Volume : volumes.Max() : null,
                        group, listed, f.ChapterFileId != null, spares.Contains(f.Id), importable,
                        findings.Select(i => i.Kind).ToList(), Reviewed: false));
            })
            // Volumes without numbered chapters come before the chapters, a name that says nothing last.
            .OrderBy(x => x.At == null && x.Volume == null)
            .ThenBy(x => x.At ?? decimal.MinValue).ThenBy(x => x.Volume ?? int.MaxValue)
            .ThenBy(x => x.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.File).ToList();
            return (SeriesDto.DisplayTitleFor(face.Title, face.OriginalTitle, face.AltTitles ?? [], language),
                SeriesDto.CoverUrlFor(face.Id, face.CoverPath, face.LastMetadataRefresh), map);
        });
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
