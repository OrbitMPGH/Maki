using Maki.Core.Sources;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Maki.Api.Services;

public sealed record ChapterFoldMissingDto(string Mapping, decimal Number);

public sealed record ChapterFoldFloorDto(
    decimal Floor,
    string Language,
    string State,
    bool Fold,
    string Reason,
    IReadOnlyDictionary<string, IReadOnlyList<decimal>> Parts,
    IReadOnlyList<string> Wholes,
    IReadOnlyDictionary<string, string> Aliases,
    IReadOnlyList<PageRatio> Ratios,
    IReadOnlyList<ChapterFoldMissingDto> MissingCounts,
    string? Nominated,
    IReadOnlyList<PageCheck> PageChecks,
    IReadOnlyDictionary<string, IReadOnlyList<decimal>> Held,
    IReadOnlyList<ChapterFoldMissingDto> MissingPages,
    IReadOnlyDictionary<string, IReadOnlyList<decimal>> Waiting);

public sealed record ChapterFoldSeriesDto(int SeriesId, string Title, IReadOnlyList<ChapterFoldFloorDto> Floors);

/// <param name="Folded">Source runs of parts already folded into their whole chapter (<see cref="Maki.Core.Entities.ChapterFold"/>).</param>
public sealed record ChapterFoldLibraryDto(
    int SeriesChecked,
    int Folded,
    int SeriesWithFolds,
    IReadOnlyDictionary<string, int> FloorsByState,
    int MissingCounts,
    IReadOnlyDictionary<string, int> MissingCountsBySource,
    int MissingPages,
    IReadOnlyDictionary<string, int> MissingPagesBySource,
    IReadOnlyList<ChapterFoldSeriesDto> Series);

/// <summary>One mapping's stored view of one chapter, with what a page count request needs.</summary>
public sealed record FoldLink(
    int SeriesId,
    int MappingId,
    string MappingName,
    string SourceName,
    string SourceSeriesId,
    int ChapterId,
    string SourceChapterId,
    string? NumberRaw,
    decimal Number,
    int? Volume,
    string? Title,
    string Language,
    DateTime? ReleaseDate,
    string? Url,
    int? PageCount,
    string? Parts = null)
{
    public SourceChapter ToSourceChapter() =>
        new(SourceName, SourceSeriesId, SourceChapterId, NumberRaw, Number, Volume, Title, Language, ReleaseDate, Url);

    /// <summary>The uploads the link stands for: each part of a folded chapter in reading order, else the link itself.</summary>
    public IReadOnlyList<SourceChapter> ToSourceChapters() =>
        Maki.Core.Entities.ChapterFoldPart.Parse(Parts) is { Count: > 0 } parts
            ? [.. parts.Select(p => new SourceChapter(SourceName, SourceSeriesId, p.SourceChapterId, p.NumberRaw, p.Number, Volume, Title, Language, ReleaseDate, Url))]
            : [ToSourceChapter()];
}

/// <summary>A decided floor of one series and language, and the links a pending one waits on for a page count or page hashes.</summary>
/// <param name="MappingIds">The series' mapping names as the decision uses them, to their ids.</param>
public sealed record FoldFloor(
    int SeriesId, string Title, string Language, FloorDecision Decision, IReadOnlyList<FoldLink> Missing, IReadOnlyList<FoldLink> MissingPages,
    IReadOnlyDictionary<string, int> MappingIds);

/// <summary>
/// What <see cref="ChapterReconciler"/> would do to each series, read from what the last syncs stored
/// (each link's page count and page hashes, each mapping's publisher numbers). Nothing is changed: this is the
/// look before any fold is acted on. Only enabled mappings of switched-on sources on series still in
/// the library count, as in sync.
/// </summary>
public class ChapterFoldPreviewService(
    MakiDbContext db, SourceAvailability sourceAvailability, IMemoryCache? cache = null)
{
    private static readonly TimeSpan LibraryCacheTtl = TimeSpan.FromMinutes(2);

    private static long _version;

    internal static long CurrentVersion => Volatile.Read(ref _version);

    internal Func<long>? VersionSource { get; init; }

    /// <summary>Invalidates cached library fold previews after folds, counts, hashes, syncs, or mapping changes.</summary>
    public static void Invalidate() => Interlocked.Increment(ref _version);

    private sealed record CachedLibraryPreview(long Version, string DisabledKey, ChapterFoldLibraryDto Dto);

    private sealed record MappingRow(
        int Id, int SeriesId, string SourceName, string SourceSeriesId, int Priority, string? PublisherNumbers, string Title);

    private readonly record struct ChapterNumberRow(int SeriesId, decimal Number);

    private readonly record struct MinimalLinkRow(
        int SourceMappingId, int ChapterId, decimal Number, string? Title, string Language, int? PageCount);

    private readonly record struct FullLinkMeta(
        string SourceChapterId, string? NumberRaw, int? Volume, string? Title, DateTime? ReleaseDate,
        string? Url, int? PageCount, string? Parts);

    private sealed record PendingDecision(
        int SeriesId,
        string Title,
        string Language,
        FloorDecision Decision,
        List<ReconcileListing> Listings,
        Dictionary<(string Mapping, decimal Number), (int MappingId, int ChapterId)> KeyToIds,
        Dictionary<string, int> IdsByName,
        IReadOnlyList<(string Mapping, decimal Number)> MissingKeys,
        IReadOnlyList<(string Mapping, decimal Number)> MissingPageKeys);

    public async Task<ChapterFoldSeriesDto?> ForSeriesAsync(int seriesId, CancellationToken ct)
    {
        var title = await db.Series.Where(s => s.Id == seriesId).Select(s => s.Title).FirstOrDefaultAsync(ct);
        if (title is null)
        {
            return null;
        }

        return (await PreviewAsync(seriesId, null, ct)).Series.FirstOrDefault() ?? new ChapterFoldSeriesDto(seriesId, title, []);
    }

    public async Task<ChapterFoldLibraryDto> ForLibraryAsync(CancellationToken ct)
    {
        if (cache is null)
        {
            return await PreviewAsync(null, null, ct);
        }

        var disabled = await sourceAvailability.DisabledAsync(ct);
        var version = VersionSource?.Invoke() ?? Volatile.Read(ref _version);
        var disabledKey = disabled.Count == 0
            ? string.Empty
            : string.Join('\0', disabled.Order(StringComparer.Ordinal));
        var cacheKey = ("chapterfolds:library", await ScopeCacheKeyAsync(ct));
        if (cache.TryGetValue(cacheKey, out CachedLibraryPreview? cached) &&
            cached is not null &&
            cached.Version == version &&
            string.Equals(cached.DisabledKey, disabledKey, StringComparison.Ordinal))
        {
            return cached.Dto;
        }

        var dto = await PreviewAsync(null, disabled, ct);
        var currentVersion = VersionSource?.Invoke() ?? Volatile.Read(ref _version);
        if (currentVersion == version)
        {
            cache.Set(cacheKey, new CachedLibraryPreview(version, disabledKey, dto), new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = LibraryCacheTtl
            });
        }
        return dto;
    }

    private async Task<string> ScopeCacheKeyAsync(CancellationToken ct)
    {
        if (db.Scope.Unrestricted || db.Scope.AllRootFolders)
        {
            return "-1";
        }

        if (db.Scope.RootFolderIds is { } folders)
        {
            return string.Join(",", folders.Order());
        }

        var granted = await db.UserRootFolders.AsNoTracking().IgnoreQueryFilters()
            .Where(g => g.UserId == db.Scope.UserId)
            .Select(g => g.RootFolderId)
            .OrderBy(id => id)
            .ToListAsync(ct);
        return string.Join(",", granted);
    }

    private async Task<ChapterFoldLibraryDto> PreviewAsync(int? seriesId, List<string>? disabled, CancellationToken ct)
    {
        var (floors, seriesChecked) = await DecideCoreAsync(seriesId, disabled, ct);
        var series = floors
            .GroupBy(f => (f.SeriesId, f.Title))
            .OrderBy(g => g.Key.SeriesId)
            .Select(g => new ChapterFoldSeriesDto(g.Key.SeriesId, g.Key.Title, [.. g.Select(f => new ChapterFoldFloorDto(
                f.Decision.Floor, f.Language, f.Decision.State.ToString(), f.Decision.Fold, f.Decision.Reason,
                f.Decision.Parts, f.Decision.Wholes, f.Decision.Aliases, f.Decision.Ratios,
                [.. f.Missing.Select(m => new ChapterFoldMissingDto(m.MappingName, m.Number))],
                f.Decision.Nominated, f.Decision.PageChecks, f.Decision.Held,
                [.. f.MissingPages.Select(m => new ChapterFoldMissingDto(m.MappingName, m.Number))], f.Decision.Waiting))]))
            .ToList();
        var missing = floors.SelectMany(f => f.Missing).DistinctBy(m => (m.MappingId, m.ChapterId)).ToList();
        var missingPages = floors.SelectMany(f => f.MissingPages).DistinctBy(m => (m.MappingId, m.ChapterId)).ToList();

        return new ChapterFoldLibraryDto(
            seriesChecked,
            await db.ChapterFolds.CountAsync(f => seriesId == null || f.SeriesId == seriesId, ct),
            series.Count(s => s.Floors.Any(f => f.Fold)),
            floors.GroupBy(f => f.Decision.State.ToString()).ToDictionary(g => g.Key, g => g.Count()),
            missing.Count,
            missing.GroupBy(m => m.SourceName).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
            missingPages.Count,
            missingPages.GroupBy(m => m.SourceName).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
            series);
    }

    /// <summary>
    /// A link's stored hashes for the page check. An empty strip means none could be made, which is a
    /// strip comparison that cannot happen rather than one still to fetch: it stands as an empty strip.
    /// </summary>
    internal static PageEvidence? Evidence(Maki.Core.Entities.ChapterSourceLink link) => Evidence(link.PageHashes, link.StripHashes);

    private static PageEvidence? Evidence(string? pageHashes, string? stripHashes) =>
        ChapterPageMatch.Parse(pageHashes) is { } pages
            ? new PageEvidence(pages, stripHashes is null ? null : ChapterPageMatch.ParseStrip(stripHashes) ?? [])
            : null;

    /// <summary>Wanted links per batch query, which keeps each query's parameter list short.</summary>
    private const int EvidenceChunk = 500;

    /// <summary>
    /// The stored hashes of only the links a page check reads. Loading them for every
    /// link held the whole library's hash text while most floors never look at it.
    /// </summary>
    private async Task<Dictionary<(int MappingId, int ChapterId), PageEvidence?>> EvidenceAsync(
        HashSet<(int MappingId, int ChapterId)> wanted, CancellationToken ct)
    {
        var evidence = new Dictionary<(int MappingId, int ChapterId), PageEvidence?>();
        if (wanted.Count == 0)
        {
            return evidence;
        }

        foreach (var chunk in wanted.OrderBy(w => w.ChapterId).Chunk(EvidenceChunk))
        {
            var chapterIds = chunk.Select(w => w.ChapterId).Distinct().ToList();
            var mappingIds = chunk.Select(w => w.MappingId).Distinct().ToList();
            var rows = await db.ChapterSourceLinks.AsNoTracking()
                .Where(l => chapterIds.Contains(l.ChapterId) && mappingIds.Contains(l.SourceMappingId) && l.PageHashes != null)
                .Select(l => new { l.SourceMappingId, l.ChapterId, l.PageHashes, l.StripHashes })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                if (wanted.Contains((row.SourceMappingId, row.ChapterId)))
                {
                    evidence[(row.SourceMappingId, row.ChapterId)] = Evidence(row.PageHashes, row.StripHashes);
                }
            }
        }

        return evidence;
    }

    /// <summary>Loads full link metadata only for links that end up in Missing or MissingPages.</summary>
    private async Task<Dictionary<(int MappingId, int ChapterId), FullLinkMeta>> FullLinkMetaAsync(
        HashSet<(int MappingId, int ChapterId)> wanted, CancellationToken ct)
    {
        var result = new Dictionary<(int MappingId, int ChapterId), FullLinkMeta>(wanted.Count);
        if (wanted.Count == 0)
        {
            return result;
        }

        foreach (var chunk in wanted.OrderBy(w => w.ChapterId).Chunk(EvidenceChunk))
        {
            var chapterIds = chunk.Select(w => w.ChapterId).Distinct().ToList();
            var mappingIds = chunk.Select(w => w.MappingId).Distinct().ToList();
            var rows = await db.ChapterSourceLinks.AsNoTracking()
                .Where(l => chapterIds.Contains(l.ChapterId) && mappingIds.Contains(l.SourceMappingId))
                .Select(l => new
                {
                    l.SourceMappingId, l.ChapterId, l.SourceChapterId, l.NumberRaw,
                    l.Volume, l.Title, l.ReleaseDate, l.Url, l.PageCount, l.Parts
                })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                var key = (row.SourceMappingId, row.ChapterId);
                if (wanted.Contains(key))
                {
                    result[key] = new FullLinkMeta(
                        row.SourceChapterId, row.NumberRaw, row.Volume, row.Title,
                        row.ReleaseDate, row.Url, row.PageCount, row.Parts);
                }
            }
        }

        return result;
    }

    /// <summary>Every floor that is not plain, per series and language, with the links each pending one waits on.</summary>
    public Task<(IReadOnlyList<FoldFloor> Floors, int SeriesChecked)> DecideAsync(int? seriesId, CancellationToken ct) =>
        DecideCoreAsync(seriesId, null, ct);

    private async Task<(IReadOnlyList<FoldFloor> Floors, int SeriesChecked)> DecideCoreAsync(
        int? seriesId, List<string>? disabled, CancellationToken ct)
    {
        disabled ??= await sourceAvailability.DisabledAsync(ct);
        var mappings = await db.SourceMappings.AsNoTracking()
            .Where(m => m.Enabled && m.Series!.ArchivedAt == null && !disabled.Contains(m.SourceName))
            .Where(m => seriesId == null || m.SeriesId == seriesId)
            .Select(m => new MappingRow(m.Id, m.SeriesId, m.SourceName, m.SourceSeriesId, m.Priority, m.PublisherNumbers, m.Series!.Title))
            .ToListAsync(ct);
        if (mappings.Count == 0)
        {
            return ([], 0);
        }

        var mappingsBySeries = new Dictionary<int, List<MappingRow>>();
        var mappingById = new Dictionary<int, MappingRow>(mappings.Count);
        foreach (var mapping in mappings)
        {
            mappingById[mapping.Id] = mapping;
            if (!mappingsBySeries.TryGetValue(mapping.SeriesId, out var list))
            {
                list = [];
                mappingsBySeries[mapping.SeriesId] = list;
            }

            list.Add(mapping);
        }

        var seriesChecked = mappingsBySeries.Count;

        // ChapterReconciler.Decide leaves every floor Plain when a series/language has zero fractional
        // chapter numbers. Scan the covering Chapters index first so whole-integer series skip ChapterSourceLinks.
        List<int> candidateSeriesIds;
        if (seriesId is { } singleSeriesId)
        {
            candidateSeriesIds = mappingsBySeries.ContainsKey(singleSeriesId) ? [singleSeriesId] : [];
        }
        else
        {
            var withFractionals = new HashSet<int>();
            await foreach (var row in db.Chapters.AsNoTracking()
                .Where(c => c.Number != null)
                .Select(c => new ChapterNumberRow(c.SeriesId, c.Number!.Value))
                .AsAsyncEnumerable()
                .WithCancellation(ct))
            {
                if (row.Number != decimal.Floor(row.Number) && mappingsBySeries.ContainsKey(row.SeriesId))
                {
                    withFractionals.Add(row.SeriesId);
                }
            }

            if (withFractionals.Count == 0)
            {
                return ([], seriesChecked);
            }

            candidateSeriesIds = [.. withFractionals];
            candidateSeriesIds.Sort();
        }

        var candidateMappingIds = new List<int>();
        foreach (var sid in candidateSeriesIds)
        {
            foreach (var m in mappingsBySeries[sid])
            {
                candidateMappingIds.Add(m.Id);
            }
        }

        var linksByMappingLang = new Dictionary<(int MappingId, string Language), List<MinimalLinkRow>>();
        var langsBySeries = new Dictionary<int, HashSet<string>>();
        var fractionalSeriesLangs = new HashSet<(int SeriesId, string Language)>();
        foreach (var chunk in candidateMappingIds.Chunk(EvidenceChunk))
        {
            await foreach (var row in db.ChapterSourceLinks.AsNoTracking()
                .Where(l => chunk.Contains(l.SourceMappingId) && l.Chapter!.Number != null)
                .Select(l => new MinimalLinkRow(
                    l.SourceMappingId, l.ChapterId, l.Chapter!.Number!.Value, l.Title, l.Chapter.Language, l.PageCount))
                .AsAsyncEnumerable()
                .WithCancellation(ct))
            {
                var key = (row.SourceMappingId, row.Language);
                if (!linksByMappingLang.TryGetValue(key, out var list))
                {
                    list = [];
                    linksByMappingLang[key] = list;
                }

                list.Add(row);
                var sid = mappingById[row.SourceMappingId].SeriesId;
                if (!langsBySeries.TryGetValue(sid, out var langs))
                {
                    langs = new HashSet<string>(StringComparer.Ordinal);
                    langsBySeries[sid] = langs;
                }

                langs.Add(row.Language);
                if (row.Number != decimal.Floor(row.Number))
                {
                    fractionalSeriesLangs.Add((sid, row.Language));
                }
            }
        }

        var decided = new List<(int SeriesId, string Title, string Language, FloorDecision Decision,
            List<ReconcileListing> Listings, Dictionary<(string Mapping, decimal Number), (int MappingId, int ChapterId)> KeyToIds,
            Dictionary<string, int> IdsByName)>();
        var wanted = new HashSet<(int MappingId, int ChapterId)>();
        var seenNumbers = new HashSet<decimal>();

        foreach (var sid in candidateSeriesIds)
        {
            if (!langsBySeries.TryGetValue(sid, out var seriesLangs))
            {
                continue;
            }

            var orderedLangs = new List<string>(seriesLangs.Count);
            foreach (var lang in seriesLangs)
            {
                if (fractionalSeriesLangs.Contains((sid, lang)))
                {
                    orderedLangs.Add(lang);
                }
            }

            if (orderedLangs.Count == 0)
            {
                continue;
            }

            orderedLangs.Sort(Comparer<string>.Default);

            // Mapping order decides ties in the rules, so it is fixed: priority, then id.
            var ordered = mappingsBySeries[sid];
            ordered.Sort(static (a, b) =>
            {
                var cmp = a.Priority.CompareTo(b.Priority);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });

            var names = new Dictionary<int, string>(ordered.Count);
            var idsByName = new Dictionary<string, int>(ordered.Count);
            var sourceCounts = new Dictionary<string, int>(ordered.Count, StringComparer.Ordinal);
            foreach (var m in ordered)
            {
                sourceCounts[m.SourceName] = sourceCounts.GetValueOrDefault(m.SourceName) + 1;
            }

            foreach (var m in ordered)
            {
                var name = sourceCounts[m.SourceName] > 1 ? $"{m.SourceName}#{m.Id}" : m.SourceName;
                names[m.Id] = name;
                idsByName[name] = m.Id;
            }

            var publisherSet = new HashSet<decimal>();
            foreach (var m in ordered)
            {
                foreach (var n in PublisherNumbering.Parse(m.PublisherNumbers))
                {
                    publisherSet.Add(n);
                }
            }

            var publisher = publisherSet.Count == 0 ? (IReadOnlyCollection<decimal>)[] : publisherSet;
            var seriesTitle = ordered[0].Title;

            foreach (var language in orderedLangs)
            {
                var listings = new List<ReconcileListing>(ordered.Count);
                var keyToIds = new Dictionary<(string Mapping, decimal Number), (int MappingId, int ChapterId)>();

                foreach (var m in ordered)
                {
                    if (!linksByMappingLang.TryGetValue((m.Id, language), out var rawLinks) || rawLinks.Count == 0)
                    {
                        continue;
                    }

                    // Per-volume numbering can list one number twice; the first one stands for it here.
                    seenNumbers.Clear();
                    var deduped = new List<MinimalLinkRow>(rawLinks.Count);
                    foreach (var link in rawLinks)
                    {
                        if (seenNumbers.Add(link.Number))
                        {
                            deduped.Add(link);
                        }
                    }

                    deduped.Sort(static (a, b) => a.Number.CompareTo(b.Number));
                    var mappingName = names[m.Id];
                    var entries = new ReconcileEntry[deduped.Count];
                    for (var i = 0; i < deduped.Count; i++)
                    {
                        var link = deduped[i];
                        entries[i] = new ReconcileEntry(link.Number, link.Title, link.PageCount);
                        keyToIds[(mappingName, link.Number)] = (m.Id, link.ChapterId);
                    }

                    listings.Add(new ReconcileListing(mappingName, entries));
                }

                if (listings.Count == 0)
                {
                    continue;
                }

                foreach (var d in ChapterReconciler.Decide(listings, publisher).Values)
                {
                    if (d.State == FoldState.Plain)
                    {
                        continue;
                    }

                    decided.Add((sid, seriesTitle, language, d, listings, keyToIds, idsByName));
                    if (d is not ({ State: FoldState.Merged } or { State: FoldState.AgreedSplit, Fold: true }))
                    {
                        continue;
                    }

                    // Exactly what CheckPages asks for: each part, and each whole at the floor.
                    foreach (var (partMapping, numbers) in d.Parts)
                    {
                        foreach (var n in numbers)
                        {
                            if (keyToIds.TryGetValue((partMapping, n), out var ids))
                            {
                                wanted.Add(ids);
                            }
                        }
                    }

                    foreach (var (partMapping, numbers) in d.LongerParts)
                    {
                        foreach (var n in numbers)
                        {
                            if (keyToIds.TryGetValue((partMapping, n), out var ids))
                            {
                                wanted.Add(ids);
                            }
                        }
                    }

                    foreach (var whole in d.Wholes)
                    {
                        if (keyToIds.TryGetValue((whole, d.Floor), out var ids))
                        {
                            wanted.Add(ids);
                        }
                    }
                }
            }
        }

        if (decided.Count == 0)
        {
            return ([], seriesChecked);
        }

        var evidence = await EvidenceAsync(wanted, ct);
        var pending = new List<PendingDecision>(decided.Count);
        var neededLinks = new HashSet<(int MappingId, int ChapterId)>();

        foreach (var (seriesKey, title, language, d, listings, keyToIds, idsByName) in decided)
        {
            ChapterReconciler.CheckPages(d, (mapping, number) =>
                keyToIds.TryGetValue((mapping, number), out var ids) ? evidence.GetValueOrDefault(ids) : null);
            var missingKeys = ChapterReconciler.MissingCounts(d, listings);
            var missingPageKeys = d.MissingPages;
            foreach (var mk in missingKeys)
            {
                if (keyToIds.TryGetValue(mk, out var ids))
                {
                    neededLinks.Add(ids);
                }
            }

            foreach (var mpk in missingPageKeys)
            {
                if (keyToIds.TryGetValue(mpk, out var ids))
                {
                    neededLinks.Add(ids);
                }
            }

            pending.Add(new PendingDecision(seriesKey, title, language, d, listings, keyToIds, idsByName, missingKeys, missingPageKeys));
        }

        var metaByLink = await FullLinkMetaAsync(neededLinks, ct);
        var floors = new List<FoldFloor>(pending.Count);
        foreach (var p in pending)
        {
            var missing = MaterializeLinks(p.SeriesId, p.Language, p.MissingKeys, p.KeyToIds, mappingById, metaByLink);
            var missingPages = MaterializeLinks(p.SeriesId, p.Language, p.MissingPageKeys, p.KeyToIds, mappingById, metaByLink);
            floors.Add(new FoldFloor(p.SeriesId, p.Title, p.Language, p.Decision, missing, missingPages, p.IdsByName));
        }

        return (floors, seriesChecked);
    }

    private static List<FoldLink> MaterializeLinks(
        int seriesId,
        string language,
        IReadOnlyList<(string Mapping, decimal Number)> keys,
        Dictionary<(string Mapping, decimal Number), (int MappingId, int ChapterId)> keyToIds,
        Dictionary<int, MappingRow> mappingById,
        Dictionary<(int MappingId, int ChapterId), FullLinkMeta> metaByLink)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        var result = new List<FoldLink>(keys.Count);
        foreach (var key in keys)
        {
            if (!keyToIds.TryGetValue(key, out var ids) ||
                !metaByLink.TryGetValue(ids, out var meta) ||
                !mappingById.TryGetValue(ids.MappingId, out var mapping))
            {
                continue;
            }

            result.Add(new FoldLink(
                seriesId, mapping.Id, key.Mapping, mapping.SourceName, mapping.SourceSeriesId, ids.ChapterId,
                meta.SourceChapterId, meta.NumberRaw, key.Number, meta.Volume, meta.Title, language,
                meta.ReleaseDate, meta.Url, meta.PageCount, meta.Parts));
        }

        return result;
    }
}
