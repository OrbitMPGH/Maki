using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Naming;
using Maki.Core.Opds;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Where the feed lives, so every href the catalogue emits is built one way.
/// </summary>
/// <param name="PathBase">ASP.NET's <c>Request.PathBase</c>, so an instance hosted under a
/// sub-path still emits resolvable links. Empty in the normal case.</param>
/// <param name="Token">The OPDS token, which is part of the path rather than a header because
/// most reading apps cannot be told to send one.</param>
public record OpdsContext(string PathBase, string Token)
{
    public string Base => $"{PathBase}/api/v1/opds/{Token}";

    /// <summary>
    /// Covers are served under the token, not off <c>/api/v1/mediacover</c>.
    /// <para>
    /// That route used to be anonymous so plain <c>&lt;img&gt;</c> tags in the SPA would work, and the
    /// catalogue reused it. It is authenticated now — the SPA's images ride on the session cookie —
    /// which leaves a reading app with no credential for posters. Routing them through the token both
    /// fixes that and means the whole feed, entries and artwork alike, is reachable with exactly one
    /// secret and no anonymous surface.
    /// </para>
    /// </summary>
    public string Cover(int seriesId) => $"{Base}/cover/{seriesId}";

    /// <summary>
    /// A chapter's own thumbnail. <c>v</c> changes whenever the slice behind it does, so the
    /// response can be immutable instead of revalidating on every grid draw.
    /// </summary>
    public string ChapterThumbnail(int chapterId, string version) => $"{Base}/chapter/{chapterId}/thumbnail?v={version}";

    /// <summary>The same page at full size.</summary>
    public string ChapterCover(int chapterId, string version) => $"{Base}/chapter/{chapterId}/cover?v={version}";

    public static string ThumbnailVersion(int chapterFileId, string archiveVersion, int startPage) =>
        $"{chapterFileId}-{archiveVersion}-{startPage}";
}

/// <summary>
/// Builds the OPDS catalogue's feeds. Deliberately separate from the controller: these are plain
/// model objects, so the feed shape can be tested without an HTTP host.
/// </summary>
public class OpdsCatalogService(
    MakiDbContext db,
    ReaderService reader,
    ContinueReadingService continueReading,
    ILocalizer localizer,
    NamingService? naming = null)
{
    /// <summary>
    /// Series per page of the browse feed. OPDS readers render a feed as one scrolling list and
    /// several fetch every entry's thumbnail eagerly, so a whole library in one document is a bad
    /// experience even where it technically works.
    /// </summary>
    public const int SeriesPageSize = 50;

    /// <summary>
    /// Chapters per page. Every entry costs an archive read to get its page count, and those land
    /// in <see cref="ReaderArchiveCache"/>, which holds 256 entries for the whole process — a page
    /// of 100 would claim well over a third of the shared cache and evict what the built-in reader
    /// is using. Kept level with <see cref="SeriesPageSize"/> for that reason.
    /// </summary>
    public const int ChapterPageSize = 50;

    /// <summary>How many entries the flat "recently added" and "on deck" shelves hold.</summary>
    public const int ShelfSize = 60;

    /// <summary>
    /// Newest chapter files scanned for the recently-added shelf. Same index-ordered LIMIT the
    /// Home rail uses (see <c>HomeController.RecentFileScan</c>) — bounded, and not a time window,
    /// so a dormant library still has a shelf.
    /// </summary>
    private const int RecentFileScan = 500;

    /// <summary>Newest progress rows scanned to decide which series are "on deck".</summary>
    private const int RecentProgressScan = 2000;

    private const int OverviewLimit = 500;

    /// <summary>The catalogue root: a menu, not a shelf.</summary>
    public OpdsFeed Root(OpdsContext ctx)
    {
        var now = DateTime.UtcNow;
        OpdsEntry Nav(string slug, string title, string content) => new(
            $"urn:maki:opds:{slug}",
            title,
            now,
            content,
            Links: [new OpdsLink("subsection", $"{ctx.Base}/{slug}", OpdsXml.NavigationType)]);

        return new OpdsFeed(
            "urn:maki:opds:root",
            "Maki",
            now,
            OpdsFeedKind.Navigation,
            [
                new OpdsLink("self", ctx.Base, OpdsXml.NavigationType),
                new OpdsLink("start", ctx.Base, OpdsXml.NavigationType),
                new OpdsLink("search", $"{ctx.Base}/search.xml", OpdsXml.OpenSearchType),
            ],
            [
                Nav("series", localizer.Get("opds.series.title"), localizer.Get("opds.series.description")),
                new OpdsEntry(
                    "urn:maki:opds:on-deck",
                    localizer.Get("opds.onDeck.title"),
                    now,
                    localizer.Get("opds.onDeck.description"),
                    Links: [new OpdsLink("subsection", $"{ctx.Base}/on-deck", OpdsXml.AcquisitionType)]),
                new OpdsEntry(
                    "urn:maki:opds:recent",
                    localizer.Get("opds.recent.title"),
                    now,
                    localizer.Get("opds.recent.description"),
                    Links: [new OpdsLink("subsection", $"{ctx.Base}/recent", OpdsXml.AcquisitionType)]),
            ]);
    }

    /// <summary>Every series with at least one downloaded chapter, by title.</summary>
    public Task<OpdsFeed> SeriesFeedAsync(OpdsContext ctx, int page, CancellationToken ct) =>
        SeriesListAsync(ctx, page, query: null, ct);

    public Task<OpdsFeed> SearchFeedAsync(OpdsContext ctx, string query, int page, CancellationToken ct) =>
        SeriesListAsync(ctx, page, query, ct);

    private async Task<OpdsFeed> SeriesListAsync(OpdsContext ctx, int page, string? query, CancellationToken ct)
    {
        // Series with nothing downloaded are omitted: an OPDS reader has no concept of a series
        // Maki is merely tracking, so they would render as empty folders.
        var source = db.Series.AsNoTracking().Active().Where(s => s.Chapters.Any(c => c.ChapterFileId != null));

        List<SeriesRow> rows;
        int total;
        if (query is { Length: > 0 })
        {
            // AltTitles is a JSON text column behind a value converter, so SQL cannot match it
            // exactly. The real match runs in memory over a narrow projection; SQL only narrows the
            // rows it has to load, and only for a needle LIKE and the stored JSON agree on.
            var needle = query.Trim();
            var filtered = source;
            if (SqlPrefilterable(needle))
            {
                var pattern = "%" + needle.Replace("%", @"\%").Replace("_", @"\_") + "%";
                var altIds = db.Database.SqlQuery<int>(
                    $"SELECT \"Id\" AS \"Value\" FROM \"Series\" WHERE \"AltTitles\" LIKE {pattern} ESCAPE '\\'");
                filtered = source.Where(s =>
                    EF.Functions.Like(s.SortTitle, pattern, @"\") ||
                    EF.Functions.Like(s.Title, pattern, @"\") ||
                    EF.Functions.Like(s.OriginalTitle, pattern, @"\") ||
                    EF.Functions.Like(s.AuthorStory, pattern, @"\") ||
                    EF.Functions.Like(s.AuthorArt, pattern, @"\") ||
                    altIds.Contains(s.Id));
            }

            var candidates = await filtered
                .Select(s => new
                {
                    s.Id, s.SortTitle, s.Title, s.OriginalTitle, s.AltTitles, s.AuthorStory, s.AuthorArt
                })
                .ToListAsync(ct);

            var ids = candidates
                .Where(s =>
                    Contains(s.SortTitle, needle) ||
                    Contains(s.Title, needle) ||
                    Contains(s.OriginalTitle, needle) ||
                    Contains(s.AuthorStory, needle) ||
                    Contains(s.AuthorArt, needle) ||
                    s.AltTitles.Any(a => Contains(a.Title, needle)))
                .OrderBy(s => s.SortTitle, StringComparer.Ordinal)
                .ThenBy(s => s.Id)
                .Select(s => s.Id)
                .ToList();

            total = ids.Count;
            var pageIds = ids.Skip(page * SeriesPageSize).Take(SeriesPageSize).ToList();
            var byId = (await db.Series.AsNoTracking()
                    .Where(s => pageIds.Contains(s.Id))
                    .Select(s => new SeriesRow(s.Id, s.Title, s.Overview, s.AuthorStory, s.Genres, s.CoverPath, s.Added, s.Year))
                    .ToListAsync(ct))
                .ToDictionary(r => r.Id);
            rows = [.. pageIds.Where(byId.ContainsKey).Select(id => byId[id])];
        }
        else
        {
            total = await source.CountAsync(ct);
            rows = await source
                .OrderBy(s => s.SortTitle)
                .ThenBy(s => s.Id)
                .Skip(page * SeriesPageSize)
                .Take(SeriesPageSize)
                .Select(s => new SeriesRow(s.Id, s.Title, s.Overview, s.AuthorStory, s.Genres, s.CoverPath, s.Added, s.Year))
                .ToListAsync(ct);
        }

        var entries = rows.Select(s =>
        {
            var links = new List<OpdsLink>
            {
                new("subsection", $"{ctx.Base}/series/{s.Id}", OpdsXml.AcquisitionType),
            };

            if (s.CoverPath is not null)
            {
                links.Add(new OpdsLink(OpdsXml.ImageRel, ctx.Cover(s.Id), "image/jpeg"));
                links.Add(new OpdsLink(OpdsXml.ThumbnailRel, ctx.Cover(s.Id), "image/jpeg"));
            }

            return new OpdsEntry(
                $"urn:maki:series:{s.Id}",
                s.Year is { } year ? $"{s.Title} ({year})" : s.Title,
                s.Added,
                Truncate(s.Overview),
                s.AuthorStory,
                links,
                Categories: s.Genres);
        }).ToList();

        var self = query is { Length: > 0 }
            ? $"{ctx.Base}/search?q={Uri.EscapeDataString(query)}"
            : $"{ctx.Base}/series";

        return new OpdsFeed(
            query is { Length: > 0 } ? $"urn:maki:opds:search:{query}" : "urn:maki:opds:series",
            query is { Length: > 0 }
                ? localizer.Get("opds.search.resultsTitle", new { query })
                : localizer.Get("opds.series.title"),
            DateTime.UtcNow,
            OpdsFeedKind.Navigation,
            PagingLinks(ctx, self, OpdsXml.NavigationType, page, SeriesPageSize, total),
            entries,
            total,
            SeriesPageSize,
            page * SeriesPageSize);
    }

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a SQL <c>LIKE</c> finds everything the in-memory match does. SQLite folds case for
    /// ASCII only, and the alt titles are stored with the default JSON encoder, which writes
    /// non-ASCII and <c>" \ &amp; ' + &lt; &gt; `</c> as escapes. Any other needle scans every row.
    /// One gap is accepted: OrdinalIgnoreCase also reads a dotless i or a long s as i or s.
    /// </summary>
    internal static bool SqlPrefilterable(string needle) =>
        needle.All(c => c is >= ' ' and <= '~' and not ('"' or '\\' or '&' or '\'' or '+' or '<' or '>' or '`'));

    private record SeriesRow(
        int Id, string Title, string? Overview, string? AuthorStory, List<string> Genres, string? CoverPath,
        DateTime Added, int? Year);

    /// <summary>A series' downloaded chapters, in reading order.</summary>
    /// <returns>Null when the series does not exist.</returns>
    public async Task<OpdsFeed?> ChaptersFeedAsync(OpdsContext ctx, int seriesId, int page, CancellationToken ct)
    {
        var series = await db.Series
            .AsNoTracking()
            .Active()
            .Where(s => s.Id == seriesId)
            .Select(s => new Series
            {
                Id = s.Id,
                Title = s.Title,
                SortTitle = s.SortTitle,
                OriginalTitle = s.OriginalTitle,
                Year = s.Year,
                Type = s.Type,
                Status = s.Status,
                AuthorStory = s.AuthorStory,
                AuthorArt = s.AuthorArt,
                Publisher = s.Publisher,
                CoverPath = s.CoverPath,
            })
            .FirstOrDefaultAsync(ct);

        if (series is null)
        {
            return null;
        }

        var all = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new ChapterRow(
                c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                c.ChapterFile!.DateAdded, c.ReleaseDate, c.EditedAt,
                c.ChapterFile.Group, c.ChapterFile.ReleaseName, c.ChapterFile.RelativePath,
                    EF.Functions.Greatest(
                        c.ChapterFile.DateAdded,
                        c.ChapterFile.ReplacedAtUtc ?? c.ChapterFile.DateAdded,
                        c.ChapterFile.OriginalImageFormat != null || c.ChapterFile.SplitPageCount != null || c.ChapterFile.CheckedWith == PlanAction.UndoneName
                            ? c.ChapterFile.ConversionCheckedAtUtc ?? c.ChapterFile.DateAdded
                            : c.ChapterFile.DateAdded)))
            .ToListAsync(ct);

        // Ordered in memory, not in SQL: Chapter.Number is a decimal stored as REAL, and one-shots
        // carry no number and must sort last rather than first on a null.
        // One language after the other, the one read last first: Meguru takes the feed for the reading
        // order and went from a chapter to its copy in the other language.
        var lastRead = all.Select(c => c.Language).Distinct().Count() > 1
            ? await db.ChapterProgress.AsNoTracking()
                .Where(p => p.SeriesId == seriesId && (p.Completed || p.UnreadAt == null))
                .OrderByDescending(p => p.UpdatedAt)
                .Join(db.Chapters, p => p.ChapterId, c => c.Id, (_, c) => c.Language)
                .FirstOrDefaultAsync(ct)
            : null;
        var byVolume = await SeriesFinishRule.NumbersRestartAsync(db, seriesId, ct);
        var ordered = all.GroupBy(c => c.Language)
            .OrderByDescending(g => g.Key == lastRead).ThenByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .SelectMany(g => ChapterOrder.Sort(g, c => c.Number, c => c.Volume, c => c.IsOneShot, c => c.Id, byVolume))
            .ToList();

        var slice = ordered.Skip(page * ChapterPageSize).Take(ChapterPageSize).ToList();
        var entries = await ChapterEntriesAsync(
            ctx, slice, new Dictionary<int, Series> { [series.Id] = series }, ct, AmbiguousWithoutLanguage(ordered));

        var links = PagingLinks(
            ctx, $"{ctx.Base}/series/{seriesId}", OpdsXml.AcquisitionType, page, ChapterPageSize, ordered.Count);

        if (series.CoverPath is not null)
        {
            links.Add(new OpdsLink(OpdsXml.ImageRel, ctx.Cover(series.Id), "image/jpeg"));
            links.Add(new OpdsLink(OpdsXml.ThumbnailRel, ctx.Cover(series.Id), "image/jpeg"));
        }

        return new OpdsFeed(
            $"urn:maki:series:{seriesId}",
            series.Title,
            DateTime.UtcNow,
            OpdsFeedKind.Acquisition,
            links,
            entries,
            ordered.Count,
            ChapterPageSize,
            page * ChapterPageSize);
    }

    /// <summary>Chapters whose files arrived most recently, newest first.</summary>
    public async Task<OpdsFeed> RecentFeedAsync(OpdsContext ctx, CancellationToken ct)
    {
        var recentFiles = await db.ChapterFiles
            .AsNoTracking()
            .Where(ChapterFile.IsNewContent)
            .Where(f => db.Series.Active().Any(s => s.Id == f.SeriesId))
            .OrderByDescending(f => f.DateAdded)
            .Take(RecentFileScan)
            .Select(f => new { f.Id, f.DateAdded })
            .ToListAsync(ct);

        var fileIds = recentFiles.Select(f => f.Id).ToList();
        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => c.ChapterFileId != null && fileIds.Contains(c.ChapterFileId!.Value))
            .Select(c => new ChapterRow(
                c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                c.ChapterFile!.DateAdded, c.ReleaseDate, c.EditedAt,
                c.ChapterFile.Group, c.ChapterFile.ReleaseName, c.ChapterFile.RelativePath,
                    EF.Functions.Greatest(
                        c.ChapterFile.DateAdded,
                        c.ChapterFile.ReplacedAtUtc ?? c.ChapterFile.DateAdded,
                        c.ChapterFile.OriginalImageFormat != null || c.ChapterFile.SplitPageCount != null || c.ChapterFile.CheckedWith == PlanAction.UndoneName
                            ? c.ChapterFile.ConversionCheckedAtUtc ?? c.ChapterFile.DateAdded
                            : c.ChapterFile.DateAdded)))
            .ToListAsync(ct);

        var ordered = rows
            .OrderByDescending(c => c.Updated)
            .ThenByDescending(c => c.Number)
            .Take(ShelfSize)
            .ToList();

        return await ShelfAsync(ctx, "recent", localizer.Get("opds.recent.title"), ordered, ct);
    }

    /// <summary>
    /// The next unread chapter of each series read recently. Resolved through
    /// <see cref="ContinueReadingService"/> so the feed can never disagree with what the app's own
    /// Continue button opens.
    /// </summary>
    public async Task<OpdsFeed> OnDeckFeedAsync(OpdsContext ctx, CancellationToken ct)
    {
        var recent = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .WhereReading()
            .Where(p => db.Series.Active().Any(s => s.Id == p.SeriesId))
            .Where(p => !db.UserSeriesStates.Any(s => s.SeriesId == p.SeriesId &&
                (s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped)))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.UpdatedAt })
            .ToListAsync(ct);

        var seriesOrder = recent
            .GroupBy(p => p.SeriesId)
            .Select(g => new { SeriesId = g.Key, Last = g.Max(p => p.UpdatedAt) })
            .OrderByDescending(x => x.Last)
            .Take(ShelfSize)
            .ToList();

        var next = await continueReading.NextForAsync(seriesOrder.Select(x => x.SeriesId).ToList(), ct, followPass: true);
        var chapterIds = seriesOrder
            .Select(x => next.GetValueOrDefault(x.SeriesId)?.ChapterId)
            .OfType<int>()
            .ToList();

        var byId = (await db.Chapters
                .AsNoTracking()
                .Where(c => chapterIds.Contains(c.Id))
                .Select(c => new ChapterRow(
                    c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                    c.ChapterFile!.DateAdded, c.ReleaseDate, c.EditedAt,
                    c.ChapterFile.Group, c.ChapterFile.ReleaseName, c.ChapterFile.RelativePath,
                    EF.Functions.Greatest(
                        c.ChapterFile.DateAdded,
                        c.ChapterFile.ReplacedAtUtc ?? c.ChapterFile.DateAdded,
                        c.ChapterFile.OriginalImageFormat != null || c.ChapterFile.SplitPageCount != null || c.ChapterFile.CheckedWith == PlanAction.UndoneName
                            ? c.ChapterFile.ConversionCheckedAtUtc ?? c.ChapterFile.DateAdded
                            : c.ChapterFile.DateAdded)))
                .ToListAsync(ct))
            .ToDictionary(c => c.Id);

        // Series order, not chapter order: the shelf is "what you were reading", most recent first.
        var ordered = chapterIds.Select(byId.GetValueOrDefault).OfType<ChapterRow>().ToList();

        return await ShelfAsync(ctx, "on-deck", localizer.Get("opds.onDeck.title"), ordered, ct);
    }

    /// <param name="rows">Already free of archived series, filtered before the shelf was cut to size.</param>
    private async Task<OpdsFeed> ShelfAsync(
        OpdsContext ctx, string slug, string title, IReadOnlyList<ChapterRow> rows, CancellationToken ct)
    {
        var seriesIds = rows.Select(r => r.SeriesId).Distinct().ToList();
        var seriesById = await db.Series
            .AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new Series
            {
                Id = s.Id,
                Title = s.Title,
                SortTitle = s.SortTitle,
                OriginalTitle = s.OriginalTitle,
                Year = s.Year,
                Type = s.Type,
                Status = s.Status,
                AuthorStory = s.AuthorStory,
                AuthorArt = s.AuthorArt,
                Publisher = s.Publisher,
            })
            .ToDictionaryAsync(s => s.Id, ct);
        rows = [.. rows.Where(r => seriesById.ContainsKey(r.SeriesId))];

        var entries = await ChapterEntriesAsync(ctx, rows, seriesById, ct);

        return new OpdsFeed(
            $"urn:maki:opds:{slug}",
            title,
            DateTime.UtcNow,
            OpdsFeedKind.Acquisition,
            [
                new OpdsLink("self", $"{ctx.Base}/{slug}", OpdsXml.AcquisitionType),
                new OpdsLink("start", ctx.Base, OpdsXml.NavigationType),
            ],
            entries);
    }

    /// <summary>
    /// Turns chapter rows into acquisition entries: a CBZ download link, an OPDS-PSE streaming
    /// link, and a poster.
    /// <para>
    /// A chapter whose slice cannot be resolved — file gone, archive unreadable — is dropped
    /// rather than listed: PSE has no way to express an unknown page count, and an entry that
    /// 404s on page 0 is worse than an absent one.
    /// </para>
    /// </summary>
    private async Task<List<OpdsEntry>> ChapterEntriesAsync(
        OpdsContext ctx,
        IReadOnlyList<ChapterRow> rows,
        IReadOnlyDictionary<int, Series> seriesById,
        CancellationToken ct,
        HashSet<(int, decimal?, int?, bool)>? ambiguous = null)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(r => r.Id).ToList();
        var slices = await reader.FeedSlicesAsync(ids, ct);
        var titleFormat = naming is null ? null : await naming.ChapterTitleFormatAsync(ct);

        var progress = await db.ChapterProgress
            .AsNoTracking()
            .Where(p => ids.Contains(p.ChapterId))
            .Select(p => new
            {
                p.ChapterId, p.PageIndex, p.UpdatedAt,
                AtTheEnd = p.Completed && !(p.PageIndex < p.PageCount - 1 && p.CompletedAt != null && p.UpdatedAt > p.CompletedAt),
            })
            .ToDictionaryAsync(p => p.ChapterId, ct);

        ambiguous ??= AmbiguousWithoutLanguage(rows);

        var entries = new List<OpdsEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (!slices.TryGetValue(row.Id, out var slice))
            {
                continue;
            }

            seriesById.TryGetValue(row.SeriesId, out var series);
            var chapter = new Chapter
            {
                Id = row.Id,
                SeriesId = row.SeriesId,
                Number = row.Number,
                Volume = row.Volume,
                Title = row.Title,
                IsOneShot = row.IsOneShot,
                Language = row.Language,
                ReleaseDate = row.ReleaseDate,
                EditedAt = row.EditedAt,
            };
            var formatted = series is not null
                ? ChapterDisplayTitle.Resolve(titleFormat, series, chapter, row.Group, row.ReleaseName, row.RelativePath)
                : null;
            var meaningful = ChapterTitles.Meaningful(chapter, row.Group, row.ReleaseName, row.RelativePath);
            var label = formatted?.Text ?? ChapterLabel.For(row.Number, row.Volume, meaningful, row.IsOneShot);
            if (ambiguous.Contains(Identity(row)) && formatted is not { IncludesLanguage: true })
            {
                label = $"{label} [{row.Language}]";
            }

            // In a series' own feed too: KOReader names the file it saves after this and nothing else, so
            // the first chapters of two series would overwrite each other.
            var name = series is not null && formatted is not { IncludesSeriesTitle: true }
                ? $"{series.Title} - {label}"
                : label;

            int? lastRead = null;
            DateTime? lastReadDate = null;
            if (progress.TryGetValue(row.Id, out var saved))
            {
                lastRead = saved.AtTheEnd
                    ? slice.PageCount
                    : Math.Min(saved.PageIndex + 1, slice.PageCount);
                lastReadDate = saved.UpdatedAt;
            }

            var mimeType = OpdsXml.MimeType(slice.ArchivePath);
            var version = OpdsContext.ThumbnailVersion(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage);
            var links = new List<OpdsLink>
            {
                // Once, as Komga and Kavita do. With an open-access link beside it KOReader showed two
                // download buttons and Lagrange counted two files.
                new(OpdsXml.AcquisitionRel, $"{ctx.Base}/chapter/{row.Id}/file",
                    mimeType, Length: slice.ArchiveSize),
                new(OpdsXml.ImageRel, ctx.ChapterCover(row.Id, version), "image/jpeg"),
                new(OpdsXml.ThumbnailRel, ctx.ChapterThumbnail(row.Id, version), "image/jpeg"),
            };

            entries.Add(new OpdsEntry(
                $"urn:maki:chapter:{row.Id}",
                name,
                row.Modified,
                Links: links,
                Stream: new OpdsPseStream(
                    // {pageNumber} is substituted by the client and must survive verbatim.
                    $"{ctx.Base}/chapter/{row.Id}/page/{{pageNumber}}",
                    slice.PageCount,
                    lastRead,
                    lastReadDate)));
        }

        return entries;
    }

    /// <summary>
    /// Chapter identities that appear more than once in <paramref name="rows"/> under more than one
    /// language, and so need the language spelled out.
    /// <para>
    /// A multi-language library holds one <c>Chapter</c> row per language — identity is
    /// <c>(Number, Language)</c> — and <see cref="ChapterLabel"/> renders only the number. Left
    /// alone, a feed shows two entries both called "Ch.1" with no way to tell which is which.
    /// A series' feed decides over the whole series, which it has loaded anyway, or the two copies
    /// would both go untagged where a page ends between them. The shelves decide per page.
    /// </para>
    /// </summary>
    private static HashSet<(int, decimal?, int?, bool)> AmbiguousWithoutLanguage(
        IReadOnlyList<ChapterRow> rows) =>
        rows.GroupBy(Identity)
            .Where(g => g.Select(r => r.Language).Distinct().Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

    private static (int, decimal?, int?, bool) Identity(ChapterRow row) =>
        (row.SeriesId, row.Number, row.Volume, row.IsOneShot);

    /// <summary>Self plus the next/previous pair, omitted at the ends so readers stop paging.</summary>
    private static List<OpdsLink> PagingLinks(
        OpdsContext ctx, string self, string type, int page, int pageSize, int total)
    {
        var separator = self.Contains('?') ? '&' : '?';
        var links = new List<OpdsLink>
        {
            new("self", page == 0 ? self : $"{self}{separator}page={page}", type),
            new("start", ctx.Base, OpdsXml.NavigationType),
        };

        if (page > 0)
        {
            links.Add(new OpdsLink("previous",
                page - 1 == 0 ? self : $"{self}{separator}page={page - 1}", type));
        }

        if ((page + 1) * pageSize < total)
        {
            links.Add(new OpdsLink("next", $"{self}{separator}page={page + 1}", type));
        }

        return links;
    }

    private static string? Truncate(string? text) =>
        text is { Length: > OverviewLimit } ? text[..OverviewLimit].TrimEnd() + "…" : text;

    private record ChapterRow(
        int Id, int SeriesId, decimal? Number, int? Volume, string? Title, bool IsOneShot,
        string Language, DateTime Updated, DateTime? ReleaseDate, DateTime? EditedAt,
        string? Group, string? ReleaseName, string? RelativePath, DateTime Modified);
}
