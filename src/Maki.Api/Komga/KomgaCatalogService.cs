using System.Globalization;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Komga;
using Maki.Core.Naming;
using Maki.Core.Opds;
using Maki.Core.Paths;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Komga;

/// <summary>
/// Series list filters, as Komga's <c>GET series</c> takes them. A list matches any of its values;
/// genres, tags and authors come in groups that every one of has to match.
/// </summary>
public record KomgaSeriesQuery(
    IReadOnlyList<KomgaText>? Search = null,
    IReadOnlyCollection<int>? LibraryIds = null,
    IReadOnlyCollection<string>? ReadStatus = null,
    IReadOnlyCollection<string>? Status = null,
    IReadOnlyList<IReadOnlyCollection<string>>? Genres = null,
    IReadOnlyList<IReadOnlyCollection<string>>? Tags = null,
    IReadOnlyCollection<string>? Publishers = null,
    IReadOnlyList<IReadOnlyCollection<string>>? Authors = null,
    string? Sort = null,
    IReadOnlyList<KomgaCondition>? Rest = null,
    IReadOnlyCollection<int>? SeriesIds = null);

/// <summary>
/// Book list filters, as Komga's <c>GET books</c> takes them. <paramref name="Numbers"/> come in groups
/// like a series' genres, and count only when one series is named: <c>numberSort</c> is a place in a series.
/// </summary>
public record KomgaBookQuery(
    IReadOnlyList<KomgaText>? Search = null,
    IReadOnlyCollection<int>? LibraryIds = null,
    IReadOnlyCollection<string>? ReadStatus = null,
    string? Sort = null,
    IReadOnlyCollection<int>? SeriesIds = null,
    IReadOnlyList<IReadOnlyCollection<KomgaNumberTest>>? Numbers = null,
    IReadOnlyList<IReadOnlyCollection<string>>? Tags = null,
    IReadOnlyList<IReadOnlyCollection<string>>? Authors = null,
    IReadOnlyList<KomgaCondition>? Rest = null);

/// <summary>
/// Maps Maki's library onto Komga's model: a root folder is a library, a series with at least one
/// downloaded chapter is a series, and a downloaded chapter is a book. Everything reads through the
/// request's <see cref="DataScope"/>, which <see cref="KomgaAuthFilter"/> narrows to the token's
/// owner, so root-folder grants apply exactly as they do in the app and over OPDS.
/// </summary>
public partial class KomgaCatalogService(
    MakiDbContext db, ReaderService reader, ContinueReadingService continueReading,
    NamingService? naming = null)
{
    public const string Unread = "UNREAD";
    public const string Read = "READ";
    public const string InProgress = "IN_PROGRESS";

    /// <summary>Same bounded scan the OPDS on-deck shelf uses.</summary>
    private const int RecentProgressScan = 2000;

    private static readonly string[] Roles = ["USER", "FILE_DOWNLOAD", "PAGE_STREAMING"];

    private sealed record SeriesRow(
        int Id,
        int RootFolderId,
        string Title,
        string SortTitle,
        string? OriginalTitle,
        List<LocalizedTitle> AltTitles,
        SeriesStatus Status,
        string? Type,
        string? Overview,
        List<string> Genres,
        List<string> Tags,
        string? Publisher,
        string? AuthorStory,
        string? AuthorArt,
        int? TotalChapters,
        string FolderName,
        DateTime Added,
        DateTime? LastFileModified,
        int BooksCount,
        int? Year);

    private sealed record ChapterRow(
        int Id,
        int SeriesId,
        decimal? Number,
        string? NumberRaw,
        int? Volume,
        string? Title,
        bool IsOneShot,
        string Language,
        DateTime? ReleaseDate,
        string RelativePath,
        long Size,
        DateTime DateAdded,
        DateTime Modified,
        int? MeasuredPages,
        bool IsSlice,
        DateTime? EditedAt,
        string? Group,
        string? ReleaseName);

    /// <summary>A chapter placed in its series: Komga's 1-based <c>number</c> and its <c>numberSort</c>.</summary>
    private sealed record Placed(ChapterRow Row, int Index, double NumberSort, bool Ambiguous);

    private sealed record ProgressRow(
        int ChapterId, int PageIndex, bool Completed, DateTime StartedAt, DateTime UpdatedAt, bool Started, bool Rereading,
        bool MarkedUnread);

    public async Task<List<KomgaLibrary>> LibrariesAsync(CancellationToken ct)
    {
        var visible = db.Series.Active().Where(s => s.Chapters.Any(c => c.ChapterFileId != null)).Select(s => s.RootFolderId);
        var folders = await db.RootFolders.AsNoTracking()
            .Where(r => visible.Contains(r.Id))
            .OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Path })
            .ToListAsync(ct);

        return folders.Select(f => Library(f.Id, f.Path)).ToList();
    }

    public async Task<KomgaLibrary?> LibraryAsync(int id, CancellationToken ct) =>
        (await LibrariesAsync(ct)).FirstOrDefault(l => l.Id == Id(id));

    private static KomgaLibrary Library(int id, string path)
    {
        // The folder's own name, never the path: a reading app has no business with the server's layout.
        var name = Path.GetFileName(path.TrimEnd('/', '\\'));
        return new KomgaLibrary(Id(id), string.IsNullOrEmpty(name) ? path : name, string.Empty,
            false, false, false, false, false, false, false, false, false, false, false,
            "DISABLED", false, false, false, false, [],
            false, false, false, "FIRST", false, false, false, false, null, false);
    }

    public async Task<KomgaPage<KomgaSeries>> SeriesAsync(KomgaSeriesQuery query, int page, int? size, CancellationToken ct)
    {
        var filtered = NeedsMemoryFilter(query) ? await FilteredSeriesAsync(query, ct) : null;
        var total = filtered?.Count ?? await VisibleSeries(query.LibraryIds).CountAsync(ct);
        var pageSize = size ?? Math.Max(total, 1);
        var number = size is null ? 0 : page;
        List<int> pageIds;
        Dictionary<int, SeriesRow> rows;
        if (filtered is not null)
        {
            // The filter already read these rows; only the summaries it left out are fetched, for this page alone.
            var cut = filtered.Skip(number * pageSize).Take(pageSize).ToList();
            pageIds = cut.Select(s => s.Id).ToList();
            var overviews = await db.Series.AsNoTracking()
                .Where(s => pageIds.Contains(s.Id))
                .Select(s => new { s.Id, s.Overview })
                .ToDictionaryAsync(s => s.Id, s => s.Overview, ct);
            rows = cut.ToDictionary(s => s.Id, s => s with { Overview = overviews.GetValueOrDefault(s.Id) });
        }
        else
        {
            pageIds = await SortedSeriesIdsAsync(query, number * pageSize, pageSize, ct);
            rows = (await SeriesRowsAsync(ct, pageIds)).ToDictionary(s => s.Id);
        }

        var counts = await ProgressCountsAsync(ct, pageIds);
        return KomgaPage<KomgaSeries>.Slice(
            pageIds.Where(rows.ContainsKey).Select(id => ToSeries(rows[id], counts)).ToList(),
            total, number, pageSize, size is null);
    }

    /// <summary>
    /// Filters and sorts that need the rows in memory: JSON list columns, alt titles, read state, random. A status
    /// filter is matched in SQL but its rows are still sorted here, with the title comparison the other filters use.
    /// </summary>
    private static bool NeedsMemoryFilter(KomgaSeriesQuery query) =>
        query.Search is { Count: > 0 } || query.Rest is { Count: > 0 } || query.ReadStatus is { Count: > 0 } || query.Status is { Count: > 0 } ||
        query.Genres is { Count: > 0 } || query.Tags is { Count: > 0 } || query.Publishers is { Count: > 0 } ||
        query.Authors is { Count: > 0 } || query.SeriesIds is not null || ParseSort(query.Sort).Field == "random";

    /// <param name="statuses">Komga status names; matched in SQL through the statuses that read as them.</param>
    private IQueryable<Series> VisibleSeries(IReadOnlyCollection<int>? libraryIds, IReadOnlyCollection<string>? statuses = null)
    {
        var source = db.Series.AsNoTracking().Active().Where(s => s.Chapters.Any(c => c.ChapterFileId != null));
        if (libraryIds is { Count: > 0 })
        {
            source = source.Where(s => libraryIds.Contains(s.RootFolderId));
        }

        if (statuses is { Count: > 0 })
        {
            var matching = Enum.GetValues<SeriesStatus>()
                .Where(v => statuses.Contains(StatusOf(v), StringComparer.OrdinalIgnoreCase))
                .ToList();
            source = source.Where(s => matching.Contains(s.Status));
        }

        return source;
    }

    private static readonly System.Linq.Expressions.Expression<Func<Series, DateTime?>> LastFileModified = s =>
        s.Chapters.Where(c => c.ChapterFileId != null).Max(c => (DateTime?)EF.Functions.Greatest(
            c.ChapterFile!.DateAdded,
            c.ChapterFile!.ReplacedAtUtc ?? c.ChapterFile!.DateAdded,
            c.ChapterFile!.OriginalImageFormat != null || c.ChapterFile!.SplitPageCount != null || c.ChapterFile!.CheckedWith == PlanAction.UndoneName
                ? c.ChapterFile!.ConversionCheckedAtUtc ?? c.ChapterFile!.DateAdded
                : c.ChapterFile!.DateAdded));

    private static readonly System.Linq.Expressions.Expression<Func<Chapter, DateTime>> FileModified = c =>
        EF.Functions.Greatest(
            c.ChapterFile!.DateAdded,
            c.ChapterFile!.ReplacedAtUtc ?? c.ChapterFile!.DateAdded,
            c.ChapterFile!.OriginalImageFormat != null || c.ChapterFile!.SplitPageCount != null || c.ChapterFile!.CheckedWith == PlanAction.UndoneName
                ? c.ChapterFile!.ConversionCheckedAtUtc ?? c.ChapterFile!.DateAdded
                : c.ChapterFile!.DateAdded);

    /// <summary>The plain browse, library filter and sort only, paged in SQL.</summary>
    private Task<List<int>> SortedSeriesIdsAsync(KomgaSeriesQuery query, int skip, int take, CancellationToken ct)
    {
        var source = VisibleSeries(query.LibraryIds);
        var (field, descending) = ParseSort(query.Sort);
        var ordered = field switch
        {
            "createdDate" or "created" => descending
                ? source.OrderByDescending(s => s.Added)
                : source.OrderBy(s => s.Added),
            "lastModifiedDate" or "lastModified" or "fileLastModified" => descending
                ? source.OrderByDescending(LastFileModified)
                : source.OrderBy(LastFileModified),
            "readDate" or "lastReadDate" => descending
                ? source.OrderByDescending(ReadDateOfSeries())
                : source.OrderBy(s => !db.ChapterProgress.Any(p => p.SeriesId == s.Id && (p.Completed || p.PageIndex > 0 || p.UnreadAt == null))).ThenBy(ReadDateOfSeries()),
            "booksMetadata.releaseDate" or "releaseDate" => descending
                ? source.OrderByDescending(s => s.Year)
                : source.OrderBy(s => s.Year == null).ThenBy(s => s.Year),
            "booksCount" => descending
                ? source.OrderByDescending(s => s.Chapters.Count(c => c.ChapterFileId != null))
                : source.OrderBy(s => s.Chapters.Count(c => c.ChapterFileId != null)),
            _ => descending
                ? source.OrderByDescending(s => s.SortTitle)
                : source.OrderBy(s => s.SortTitle),
        };

        return ordered.ThenBy(s => s.Id).Skip(skip).Take(take).Select(s => s.Id).ToListAsync(ct);
    }

    /// <summary>The filtered rows in order, without their summaries. Library and status are matched in SQL.</summary>
    private async Task<List<SeriesRow>> FilteredSeriesAsync(KomgaSeriesQuery query, CancellationToken ct)
    {
        var rows = await SeriesRowsAsync(ct, query.SeriesIds, overview: false, source: VisibleSeries(query.LibraryIds, query.Status));
        var counts = query.ReadStatus is { Count: > 0 } ? await ProgressCountsAsync(ct) : [];
        IEnumerable<SeriesRow> filtered = rows;

        foreach (var genres in query.Genres ?? [])
        {
            filtered = filtered.Where(s => s.Genres.Any(g => genres.Contains(g, StringComparer.OrdinalIgnoreCase)));
        }

        filtered = TaggedAndBy(filtered, query.Tags, query.Authors);

        if (query.Publishers is { Count: > 0 } publishers)
        {
            filtered = filtered.Where(s => s.Publisher is { } p && publishers.Contains(p, StringComparer.OrdinalIgnoreCase));
        }

        if (query.Search is { Count: > 0 } search)
        {
            filtered = filtered.Where(s => search.Any(text => Matches(s, text)));
        }

        if (query.Rest is { Count: > 0 } rest)
        {
            var facts = await SeriesFactsAsync(rest, ct);
            foreach (var test in rest.Select(c => SeriesTest(c, facts)).OfType<Func<SeriesRow, bool>>())
            {
                filtered = filtered.Where(test);
            }
        }

        if (query.ReadStatus is { Count: > 0 } readStatus)
        {
            filtered = filtered.Where(s => readStatus.Contains(ReadStatusOf(s, counts), StringComparer.OrdinalIgnoreCase));
        }

        var readDates = ParseSort(query.Sort).Field is "readDate" or "lastReadDate"
            ? await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db)
                .Where(p => p.Completed || p.PageIndex > 0 || p.UnreadAt == null).GroupBy(p => p.SeriesId)
                .Select(g => new { g.Key, At = g.Max(p => p.UpdatedAt) }).ToDictionaryAsync(g => g.Key, g => g.At, ct)
            : [];
        return SortSeries(filtered, query.Sort, readDates).ToList();
    }

    private static IEnumerable<SeriesRow> TaggedAndBy(IEnumerable<SeriesRow> rows,
        IReadOnlyList<IReadOnlyCollection<string>>? allTags, IReadOnlyList<IReadOnlyCollection<string>>? allAuthors)
    {
        foreach (var tags in allTags ?? [])
        {
            rows = rows.Where(s => s.Tags.Any(t => tags.Contains(t, StringComparer.OrdinalIgnoreCase)));
        }

        foreach (var authors in allAuthors ?? [])
        {
            // Komga sends "name,role"; only the name is matched, since Maki keeps two credit strings.
            var names = authors.Select(a => a.Split(',')[0].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows = rows.Where(s => AuthorsOf(s).Any(a => names.Contains(a.Name)));
        }

        return rows;
    }

    private System.Linq.Expressions.Expression<Func<Series, DateTime?>> ReadDateOfSeries() =>
        s => db.ChapterProgress.Where(p => p.SeriesId == s.Id && (p.Completed || p.PageIndex > 0 || p.UnreadAt == null)).Max(p => (DateTime?)p.UpdatedAt);

    public async Task<KomgaSeries?> OneSeriesAsync(int id, CancellationToken ct)
    {
        var row = (await SeriesRowsAsync(ct, [id])).FirstOrDefault();
        return row is null ? null : ToSeries(row, await ProgressCountsAsync(ct, [id]));
    }

    /// <param name="overview">False leaves the summary out, for lists that only filter and sort.</param>
    /// <param name="source">The series to read; every visible one unless given.</param>
    private Task<List<SeriesRow>> SeriesRowsAsync(
        CancellationToken ct, IReadOnlyCollection<int>? onlyIds = null, bool overview = true, IQueryable<Series>? source = null)
    {
        source ??= VisibleSeries(null);
        if (onlyIds is not null)
        {
            source = source.Where(s => EF.Parameter(onlyIds).Contains(s.Id));
        }

        return source
            .Select(s => new SeriesRow(
                s.Id, s.RootFolderId, s.Title, s.SortTitle, s.OriginalTitle, s.AltTitles, s.Status, s.Type,
                overview ? s.Overview : null, s.Genres, s.Tags, s.Publisher, s.AuthorStory, s.AuthorArt, s.TotalChapters,
                s.FolderName, s.Added,
                s.Chapters.Where(c => c.ChapterFileId != null).Max(c => (DateTime?)EF.Functions.Greatest(
                    c.ChapterFile!.DateAdded,
                    c.ChapterFile!.ReplacedAtUtc ?? c.ChapterFile!.DateAdded,
                    c.ChapterFile!.OriginalImageFormat != null || c.ChapterFile!.SplitPageCount != null || c.ChapterFile!.CheckedWith == PlanAction.UndoneName
                        ? c.ChapterFile!.ConversionCheckedAtUtc ?? c.ChapterFile!.DateAdded
                        : c.ChapterFile!.DateAdded)),
                s.Chapters.Count(c => c.ChapterFileId != null),
                s.Year))
            .ToListAsync(ct);
    }

    /// <summary>Read and in-progress books per series, for downloaded chapters only.</summary>
    private async Task<Dictionary<int, (int Read, int InProgress)>> ProgressCountsAsync(
        CancellationToken ct, IReadOnlyCollection<int>? onlySeries = null)
    {
        var progress = db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db)
            .Where(p => db.Chapters.Any(c => c.Id == p.ChapterId && c.ChapterFileId != null));
        if (onlySeries is not null)
        {
            progress = progress.Where(p => EF.Parameter(onlySeries).Contains(p.SeriesId));
        }

        return await progress
            .GroupBy(p => p.SeriesId)
            .Select(g => new
            {
                g.Key,
                Read = g.Count(p => p.Completed),
                InProgress = g.Count(p => !p.Completed && (p.PageIndex > 0 || p.UnreadAt == null)),
            })
            .ToDictionaryAsync(x => x.Key, x => (x.Read, x.InProgress), ct);
    }

    private static string ReadStatusOf(SeriesRow s, Dictionary<int, (int Read, int InProgress)> counts)
    {
        var (read, inProgress) = counts.GetValueOrDefault(s.Id);
        return read >= s.BooksCount ? Read : read + inProgress == 0 ? Unread : InProgress;
    }

    private static IEnumerable<SeriesRow> SortSeries(
        IEnumerable<SeriesRow> rows, string? sort, Dictionary<int, DateTime> readDates)
    {
        var (field, descending) = ParseSort(sort);
        if (field == "random")
        {
            return rows.OrderBy(_ => Random.Shared.Next());
        }

        IOrderedEnumerable<SeriesRow> ordered = field switch
        {
            "createdDate" or "created" => descending
                ? rows.OrderByDescending(s => s.Added)
                : rows.OrderBy(s => s.Added),
            "lastModifiedDate" or "lastModified" or "fileLastModified" => descending
                ? rows.OrderByDescending(s => s.LastFileModified)
                : rows.OrderBy(s => s.LastFileModified),
            "readDate" or "lastReadDate" => descending
                ? rows.OrderByDescending(s => readDates.GetValueOrDefault(s.Id))
                : rows.OrderBy(s => !readDates.ContainsKey(s.Id)).ThenBy(s => readDates.GetValueOrDefault(s.Id)),
            "booksMetadata.releaseDate" or "releaseDate" => descending
                ? rows.OrderByDescending(s => s.Year ?? 0)
                : rows.OrderBy(s => s.Year is null).ThenBy(s => s.Year),
            "booksCount" => descending
                ? rows.OrderByDescending(s => s.BooksCount)
                : rows.OrderBy(s => s.BooksCount),
            _ => descending
                ? rows.OrderByDescending(s => s.SortTitle, StringComparer.OrdinalIgnoreCase)
                : rows.OrderBy(s => s.SortTitle, StringComparer.OrdinalIgnoreCase),
        };

        return ordered.ThenBy(s => s.Id);
    }

    private static (string Field, bool Descending) ParseSort(string? sort)
    {
        if (string.IsNullOrWhiteSpace(sort))
        {
            return (string.Empty, false);
        }

        var parts = sort.Split(',', StringSplitOptions.TrimEntries);
        var field = parts[0].StartsWith("metadata.", StringComparison.Ordinal) ? parts[0]["metadata.".Length..] : parts[0];
        // Maki's search has no ranking, so relevance is the list's own default order.
        return field == "relevance"
            ? (string.Empty, false)
            : (field, parts.Length > 1 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase));
    }

    private static KomgaSeries ToSeries(SeriesRow s, Dictionary<int, (int Read, int InProgress)> counts)
    {
        var (read, inProgress) = counts.GetValueOrDefault(s.Id);
        read = Math.Min(read, s.BooksCount);
        inProgress = Math.Min(inProgress, s.BooksCount - read);
        var modified = s.LastFileModified ?? s.Added;
        var authors = AuthorsOf(s);

        var metadata = new KomgaSeriesMetadata(
            StatusOf(s.Status), false,
            s.Title, false,
            s.SortTitle, false,
            s.Overview ?? string.Empty, false,
            ReadingDirectionOf(s.Type), false,
            s.Publisher ?? string.Empty, false,
            null, false,
            string.Empty, false,
            s.Genres, false,
            s.Tags, false,
            s.TotalChapters, false,
            [], false,
            [], false,
            s.AltTitles.Select(a => new KomgaAlternateTitle(a.Language ?? string.Empty, a.Title)).ToList(), false,
            s.Added,
            modified);

        return new KomgaSeries(
            Id(s.Id),
            Id(s.RootFolderId),
            s.Title,
            s.FolderName,
            s.Added,
            modified,
            modified,
            s.BooksCount,
            read,
            s.BooksCount - read - inProgress,
            inProgress,
            metadata,
            new KomgaBooksMetadata(authors, [], null, string.Empty, string.Empty, s.Added, modified),
            false,
            false);
    }

    private static List<KomgaAuthor> AuthorsOf(SeriesRow s) => AuthorsOf(s.AuthorStory, s.AuthorArt);

    private static List<KomgaAuthor> AuthorsOf(string? story, string? art)
    {
        // Each credit string stays whole: a comma inside one cannot be told apart from two people.
        var authors = new List<KomgaAuthor>();
        if (!string.IsNullOrWhiteSpace(story))
        {
            authors.Add(new KomgaAuthor(story, "writer"));
        }

        if (!string.IsNullOrWhiteSpace(art))
        {
            authors.Add(new KomgaAuthor(art, "penciller"));
        }

        return authors;
    }

    private static string StatusOf(SeriesStatus status) => status switch
    {
        SeriesStatus.Completed => "ENDED",
        SeriesStatus.Hiatus => "HIATUS",
        SeriesStatus.Cancelled => "ABANDONED",
        _ => "ONGOING",
    };

    private static string ReadingDirectionOf(string? type) => type?.ToLowerInvariant() switch
    {
        "manga" => "RIGHT_TO_LEFT",
        "manhwa" or "manhua" or "webtoon" => "WEBTOON",
        "oel" or "comic" => "LEFT_TO_RIGHT",
        _ => string.Empty,
    };

    public async Task<List<string>> GenresAsync(int? libraryId, CancellationToken ct) =>
        Distinct((await VisibleSeries(InLibrary(libraryId)).Select(s => s.Genres).ToListAsync(ct)).SelectMany(g => g));

    public async Task<List<string>> TagsAsync(int? libraryId, CancellationToken ct) =>
        Distinct((await VisibleSeries(InLibrary(libraryId)).Select(s => s.Tags).ToListAsync(ct)).SelectMany(t => t));

    public async Task<List<string>> PublishersAsync(int? libraryId, CancellationToken ct) =>
        Distinct(await VisibleSeries(InLibrary(libraryId))
            .Where(s => s.Publisher != null && s.Publisher != "")
            .Select(s => s.Publisher!)
            .ToListAsync(ct));

    public async Task<List<KomgaAuthor>> AuthorsAsync(CancellationToken ct, IReadOnlyCollection<int>? libraryIds = null,
        int? seriesId = null) =>
        (await VisibleSeries(libraryIds).Where(s => seriesId == null || s.Id == seriesId)
            .Select(s => new { s.AuthorStory, s.AuthorArt }).ToListAsync(ct))
            .SelectMany(s => AuthorsOf(s.AuthorStory, s.AuthorArt))
            .DistinctBy(a => (a.Name.ToLowerInvariant(), a.Role))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The languages chapters are downloaded in.</summary>
    public async Task<List<string>> LanguagesAsync(IReadOnlyCollection<int>? libraryIds, CancellationToken ct) =>
        Distinct(await VisibleSeries(libraryIds).SelectMany(s => s.Chapters)
            .Where(c => c.ChapterFileId != null && c.Language != "").Select(c => c.Language).Distinct().ToListAsync(ct));

    /// <summary>The years series started in, newest first: Maki's only release date for one.</summary>
    public async Task<List<string>> ReleaseYearsAsync(IReadOnlyCollection<int>? libraryIds, CancellationToken ct) =>
        (await VisibleSeries(libraryIds).Where(s => s.Year > 0).Select(s => s.Year!.Value).Distinct().ToListAsync(ct))
            .OrderDescending().Select(Id).ToList();

    private static int[]? InLibrary(int? libraryId) => libraryId is { } id ? [id] : null;

    private static List<string> Distinct(IEnumerable<string> values) =>
        values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A series' books in reading order.</summary>
    /// <returns>Null when the series is not visible or has nothing downloaded.</returns>
    public async Task<KomgaPage<KomgaBook>?> SeriesBooksAsync(
        int seriesId, IReadOnlyCollection<string>? readStatus, string? sort, int page, int? size, CancellationToken ct)
    {
        var series = (await SeriesRowsAsync(ct, [seriesId])).FirstOrDefault();
        if (series is null)
        {
            return null;
        }

        var placed = (await PlaceAsync([seriesId], ct)).GetValueOrDefault(seriesId) ?? [];
        var progress = await ProgressAsync(placed.Select(p => p.Row.Id).ToList(), ct);
        IEnumerable<Placed> filtered = placed;
        if (readStatus is { Count: > 0 })
        {
            filtered = filtered.Where(p => readStatus.Contains(BookStatus(progress.GetValueOrDefault(p.Row.Id)),
                StringComparer.OrdinalIgnoreCase));
        }

        if (ParseSort(sort) is { Descending: true } && sort!.Contains("number", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Reverse();
        }

        var cut = KomgaPage<Placed>.Of(filtered.ToList(), page, size);
        var books = await ToBooksAsync(cut.Content, new Dictionary<int, SeriesRow> { [seriesId] = series }, progress, ct);
        return KomgaPage<KomgaBook>.Slice(books, cut.TotalElements, cut.Number, cut.Size, cut.Pageable.Unpaged);
    }

    /// <summary>Whether the chapter has a file and its series is still in the library.</summary>
    public Task<bool> ServesChapterAsync(int chapterId, CancellationToken ct) =>
        db.Chapters.Active().AnyAsync(c => c.Id == chapterId && c.ChapterFileId != null, ct);

    /// <summary>Whether the folder the chapter's file belongs in cannot be read now, so the file may still be there.</summary>
    public async Task<bool> LibraryOfflineAsync(int chapterId, CancellationToken ct) =>
        await db.Chapters.Active().Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(c => c.Series!.RootFolder!.Path).FirstOrDefaultAsync(ct) is { Length: > 0 } root &&
        !await RootAvailability.IsOnlineAsync(root, holdsFiles: true, ct);

    public async Task<KomgaBook?> BookAsync(int chapterId, CancellationToken ct) =>
        (await BooksByIdAsync([chapterId], ct)).FirstOrDefault();

    /// <summary>Books by chapter id, in the order given, dropping any that are not visible or downloaded.</summary>
    private async Task<List<KomgaBook>> BooksByIdAsync(IReadOnlyList<int> chapterIds, CancellationToken ct)
    {
        if (chapterIds.Count == 0)
        {
            return [];
        }

        var seriesIds = await db.Chapters.AsNoTracking().Active()
            .Where(c => EF.Parameter(chapterIds).Contains(c.Id) && c.ChapterFileId != null)
            .Select(c => c.SeriesId)
            .Distinct()
            .ToListAsync(ct);
        var placedBySeries = await PlaceAsync(seriesIds, ct, chapterIds);
        var byChapter = placedBySeries.Values.SelectMany(p => p).ToDictionary(p => p.Row.Id);
        var wanted = chapterIds.Select(byChapter.GetValueOrDefault).OfType<Placed>().ToList();

        var series = (await SeriesRowsAsync(ct, seriesIds)).ToDictionary(s => s.Id);

        var progress = await ProgressAsync(wanted.Select(p => p.Row.Id).ToList(), ct);
        return await ToBooksAsync(wanted, series, progress, ct);
    }

    /// <summary>
    /// Every book in the library, newest file first unless sorted otherwise. Paged in SQL, since
    /// unlike the series list this can run to every chapter on disk.
    /// </summary>
    public async Task<KomgaPage<KomgaBook>> BooksAsync(KomgaBookQuery query, int page, int? size, CancellationToken ct)
    {
        var source = db.Chapters.AsNoTracking().Where(c => c.ChapterFileId != null && c.Series!.ArchivedAt == null);
        if (query.LibraryIds is { Count: > 0 } libraries)
        {
            source = source.Where(c => libraries.Contains(c.Series!.RootFolderId));
        }

        if (query.SeriesIds is { Count: > 0 } seriesIds)
        {
            source = source.Where(c => seriesIds.Contains(c.SeriesId));
        }

        if (query.Tags is { Count: > 0 } || query.Authors is { Count: > 0 })
        {
            source = source.Where(InSeries(TaggedAndBy(await SeriesRowsAsync(ct, overview: false), query.Tags, query.Authors)
                .Select(s => s.Id).ToList()));
        }

        if (query.Search is { Count: > 0 } search)
        {
            var rows = search.Any(t => t.Field is not (null or "title")) ? await SeriesRowsAsync(ct, overview: false) : [];
            System.Linq.Expressions.Expression<Func<Chapter, bool>>? any = null;
            foreach (var text in search)
            {
                var found = text.Field is null or "title"
                    ? await TitledAsync(text.Text, source, ct)
                    : InSeries(rows.Where(s => Matches(s, text)).Select(s => s.Id).ToList());
                any = any is null ? found : Join(any, found, System.Linq.Expressions.Expression.OrElse);
            }

            source = source.Where(any!);
        }

        if (query.ReadStatus is { Count: > 0 } readStatus)
        {
            source = source.Where(HasStatus(readStatus));
        }

        foreach (var test in await BookTestsAsync(query.Rest ?? [], query.SeriesIds, ct))
        {
            source = source.Where(test);
        }

        var (field, descending) = ParseSort(query.Sort);
        var byNumber = field is "name" or "title" or "series" or "numberSort" or "number";
        if (query.SeriesIds is { Count: 1 } && (byNumber || query.Numbers is { Count: > 0 }))
        {
            // SQL knows only a chapter's own number, which places neither volumes nor specials.
            var matching = (await source.Select(c => c.Id).ToListAsync(ct)).ToHashSet();
            var inOrder = (await PlaceAsync(query.SeriesIds, ct)).Values.SelectMany(p => p)
                .Where(p => matching.Contains(p.Row.Id) &&
                            (query.Numbers ?? []).All(any => any.Any(test => test.Accepts(p.NumberSort))))
                .Select(p => p.Row.Id)
                .ToList();
            if (byNumber)
            {
                if (descending)
                {
                    inOrder.Reverse();
                }

                var cut = KomgaPage<int>.Of(inOrder, page, size);
                return KomgaPage<KomgaBook>.Slice(await BooksByIdAsync(cut.Content, ct), cut.TotalElements, cut.Number,
                    cut.Size, cut.Pageable.Unpaged);
            }

            source = source.Where(c => EF.Parameter(inOrder).Contains(c.Id));
        }

        var ordered = field switch
        {
            _ when byNumber => descending
                ? source.OrderByDescending(c => c.Series!.SortTitle).ThenByDescending(c => c.Number)
                : source.OrderBy(c => c.Series!.SortTitle).ThenBy(c => c.Number),
            "createdDate" or "created" when !descending => source.OrderBy(c => c.ChapterFile!.DateAdded),
            "lastModifiedDate" or "lastModified" or "fileLastModified" => descending
                ? source.OrderByDescending(FileModified)
                : source.OrderBy(FileModified),
            "readProgress.readDate" or "readProgress.lastModified" or "readDate" => descending
                ? source.OrderByDescending(ReadDate())
                : source.OrderBy(c => !db.ChapterProgress.Any(p =>
                    p.ChapterId == c.Id && (p.Completed || p.PageIndex > 0 || p.UnreadAt == null))).ThenBy(ReadDate()),
            "releaseDate" => descending
                ? source.OrderByDescending(c => c.ReleaseDate)
                : source.OrderBy(c => c.ReleaseDate == null).ThenBy(c => c.ReleaseDate),
            "fileSize" or "size" => descending
                ? source.OrderByDescending(c => c.ChapterFile!.Size)
                : source.OrderBy(c => c.ChapterFile!.Size),
            "media.pagesCount" => descending
                ? source.OrderByDescending(c => c.ChapterFile!.SplitPageCount ?? c.ChapterFile!.PageCount)
                : source.OrderBy(c => c.ChapterFile!.SplitPageCount ?? c.ChapterFile!.PageCount),
            "random" => source.OrderBy(_ => EF.Functions.Random()),
            _ => source.OrderByDescending(c => c.ChapterFile!.DateAdded),
        };

        var total = await source.CountAsync(ct);
        var pageSize = size ?? Math.Max(total, 1);
        var number = size is null ? 0 : page;
        var ids = await ordered.ThenBy(c => c.Id).Skip(number * pageSize).Take(pageSize).Select(c => c.Id).ToListAsync(ct);
        return KomgaPage<KomgaBook>.Slice(await BooksByIdAsync(ids, ct), total, number, pageSize, size is null);
    }

    /// <summary>
    /// The next unread book of each series read recently, through <see cref="ContinueReadingService"/>
    /// like the OPDS on-deck shelf, so it never disagrees with the app's own Continue button.
    /// </summary>
    public async Task<KomgaPage<KomgaBook>> OnDeckAsync(
        IReadOnlyCollection<int>? libraryIds, int page, int? size, CancellationToken ct)
    {
        var recent = await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db).WhereReading()
            .Where(p => !db.UserSeriesStates.Any(s => s.SeriesId == p.SeriesId &&
                (s.Status == ReadingStatus.OnHold || s.Status == ReadingStatus.Dropped)))
            .Where(p => db.Series.Active().Any(s => s.Id == p.SeriesId &&
                (libraryIds == null || libraryIds.Contains(s.RootFolderId))))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.UpdatedAt })
            .ToListAsync(ct);

        var seriesOrder = recent
            .GroupBy(p => p.SeriesId)
            .OrderByDescending(g => g.Max(p => p.UpdatedAt))
            .Select(g => g.Key)
            .ToList();
        var next = await continueReading.NextForAsync(seriesOrder, ct, followPass: true);
        var chapterIds = seriesOrder.Select(id => next.GetValueOrDefault(id)?.ChapterId).OfType<int>().ToList();

        var cut = KomgaPage<int>.Of(chapterIds, page, size);
        return KomgaPage<KomgaBook>.Slice(await BooksByIdAsync(cut.Content, ct), cut.TotalElements, cut.Number,
            cut.Size, cut.Pageable.Unpaged);
    }

    /// <summary>The chapter Maki's own reader would go to: the same language, and not the same file again.</summary>
    public async Task<KomgaBook?> NeighbourAsync(int chapterId, bool next, CancellationToken ct)
    {
        if (await db.Chapters.AsNoTracking().Active()
                .FirstOrDefaultAsync(c => c.Id == chapterId && c.ChapterFileId != null, ct) is not { } chapter)
        {
            return null;
        }

        var neighbours = await reader.NeighboursAsync(chapter, ct);
        return (next ? neighbours.Next : neighbours.Previous) is { } id ? await BookAsync(id, ct) : null;
    }

    public async Task<List<KomgaPageInfo>?> PagesAsync(int chapterId, CancellationToken ct)
    {
        if (!await ServesChapterAsync(chapterId, ct) || await reader.PageSliceAsync(chapterId, ct) is not { } slice)
        {
            return null;
        }

        return Enumerable.Range(0, slice.PageCount)
            .Select(i =>
            {
                var entry = slice.Pages[slice.StartPage + i];
                return new KomgaPageInfo(i + 1, entry,
                    JpegXlPages.Representation(entry, false).ContentType, null, null, null, string.Empty);
            })
            .ToList();
    }

    public async Task<KomgaUser> UserAsync(int userId, bool allRootFolders, CancellationToken ct)
    {
        var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.UserName).FirstOrDefaultAsync(ct);
        var shared = allRootFolders
            ? []
            : await db.UserRootFolders.AsNoTracking()
                .Where(g => g.UserId == userId)
                .Select(g => g.RootFolderId)
                .ToListAsync(ct);

        return new KomgaUser(Id(userId), name ?? string.Empty, Roles, allRootFolders, shared.Select(Id).ToList(), [], [], null);
    }

    /// <summary>
    /// Komga's per-series progress summary, the figure the Mihon tracker syncs on. Counted per chapter
    /// (one <c>numberSort</c> group), not per book, so a chapter downloaded in two languages and read in
    /// one counts as read, and a fully read series reaches its total.
    /// </summary>
    public async Task<KomgaTachiyomiProgressV2?> TachiyomiProgressAsync(int seriesId, CancellationToken ct)
    {
        if (await ChapterStatesAsync(seriesId, ct) is not { } chapters)
        {
            return null;
        }

        var read = chapters.Count(c => c.Status == Read);
        var inProgress = chapters.Count(c => c.Status == InProgress);
        return new KomgaTachiyomiProgressV2(
            chapters.Count,
            read,
            chapters.Count - read - inProgress,
            inProgress,
            KomgaNumbering.LastContinuousRead(chapters.Select(c => (c.NumberSort, c.Status == Read)).ToList()),
            chapters.Count == 0 ? 0 : chapters[^1].NumberSort);
    }

    /// <summary>Komga v1's version of the summary: how many chapters in a row are read, from the start.</summary>
    public async Task<KomgaTachiyomiProgress?> TachiyomiProgressV1Async(int seriesId, CancellationToken ct)
    {
        if (await ChapterStatesAsync(seriesId, ct) is not { } chapters)
        {
            return null;
        }

        var read = chapters.Count(c => c.Status == Read);
        var inProgress = chapters.Count(c => c.Status == InProgress);
        var continuous = chapters.TakeWhile(c => c.Status == Read).Count();
        return new KomgaTachiyomiProgress(chapters.Count, read, chapters.Count - read - inProgress, inProgress, continuous);
    }

    /// <summary>The <c>numberSort</c> of the <paramref name="count"/>th chapter, for a v1 tracker update.</summary>
    public async Task<double?> NumberSortOfBookAsync(int seriesId, int count, CancellationToken ct)
    {
        var sorts = ((await PlaceAsync([seriesId], ct)).GetValueOrDefault(seriesId) ?? [])
            .Select(p => p.NumberSort)
            .Distinct()
            .ToList();
        return count <= 0 || sorts.Count == 0 ? null : sorts[Math.Min(count, sorts.Count) - 1];
    }

    /// <summary>One entry per chapter in reading order: read if any copy is, else in progress if any copy is.</summary>
    private async Task<List<(double NumberSort, string Status)>?> ChapterStatesAsync(int seriesId, CancellationToken ct) =>
        await SeriesBookStatesAsync(seriesId, ct) is { } books
            ? books.GroupBy(b => b.Placed.NumberSort)
                .OrderBy(g => g.Key)
                .Select(g => (g.Key,
                    g.Any(b => b.Status == Read) ? Read : g.Any(b => b.Status == InProgress) ? InProgress : Unread))
                .ToList()
            : null;

    /// <summary>
    /// The chapters a tracker update to <paramref name="upTo"/> newly marks read, grouped by
    /// <c>numberSort</c> (one group per chapter number, however many languages it is downloaded in). An
    /// earlier chapter the user marked unread stays unread: the app reports how far it got, not that one.
    /// </summary>
    public async Task<List<List<int>>?> NewlyReadAsync(int seriesId, double upTo, CancellationToken ct)
    {
        if (await SeriesBookStatesAsync(seriesId, ct) is not { } books)
        {
            return null;
        }

        var groups = KomgaNumbering.NewlyRead(books.Select(b => (b.Placed.NumberSort, b.Status == Read)).ToList(), upTo);
        var keptUnread = books.Where(b => b.MarkedUnread && (float)b.Placed.NumberSort < (float)upTo)
            .Select(b => b.Placed.NumberSort)
            .ToHashSet();
        return groups
            .Where(n => !keptUnread.Contains(n))
            .Select(n => books.Where(b => b.Placed.NumberSort == n).Select(b => b.Placed.Row.Id).ToList())
            .ToList();
    }

    /// <summary>Every downloaded chapter id of a visible series, or null when there is no such series.</summary>
    public async Task<List<int>?> SeriesChapterIdsAsync(int seriesId, CancellationToken ct)
    {
        var ids = await db.Chapters.AsNoTracking().Active()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => c.Id)
            .ToListAsync(ct);
        return ids.Count == 0 ? null : ids;
    }

    private async Task<List<(Placed Placed, string Status, bool MarkedUnread)>?> SeriesBookStatesAsync(int seriesId, CancellationToken ct)
    {
        var placed = (await PlaceAsync([seriesId], ct)).GetValueOrDefault(seriesId);
        if (placed is null)
        {
            return null;
        }

        var progress = await ProgressAsync(placed.Select(p => p.Row.Id).ToList(), ct);
        return placed.Select(p =>
        {
            var row = progress.GetValueOrDefault(p.Row.Id);
            return (p, BookStatus(row), row?.MarkedUnread == true);
        }).ToList();
    }

    private static string BookStatus(ProgressRow? progress) =>
        progress is null ? Unread : progress.Completed ? Read : progress.Started ? InProgress : Unread;

    /// <summary>What reading order and <c>numberSort</c> are worked out from.</summary>
    private sealed record PlaceKey(int Id, int SeriesId, decimal? Number, int? Volume, bool IsOneShot, string Language);

    /// <summary>Each series' downloaded chapters in reading order, with Komga's numbering.</summary>
    /// <param name="only">
    /// When set, only these chapters come back. Their place still needs every chapter of the series, but
    /// only as the few columns the order reads, so a 1500-chapter series behind one book of
    /// <c>books/latest</c> loads no paths, titles or shared-file checks for the other 1499.
    /// </param>
    private async Task<Dictionary<int, List<Placed>>> PlaceAsync(IReadOnlyCollection<int> seriesIds, CancellationToken ct,
        IReadOnlyCollection<int>? only = null)
    {
        var chapters = db.Chapters.AsNoTracking().Active()
            .Where(c => EF.Parameter(seriesIds).Contains(c.SeriesId) && c.ChapterFileId != null);
        var volumes = await VolumesOfRestartingAsync(seriesIds, ct);
        if (only is null)
        {
            return Place(volumes, await ChapterRows(chapters).ToListAsync(ct), r => r.SeriesId, r => r.Id, r => r.Number,
                r => r.Volume, r => r.IsOneShot, r => r.Language, r => r);
        }

        var keys = await chapters
            .Select(c => new PlaceKey(c.Id, c.SeriesId, c.Number, c.Volume, c.IsOneShot, c.Language))
            .ToListAsync(ct);
        var rows = await ChapterRows(chapters.Where(c => EF.Parameter(only).Contains(c.Id))).ToDictionaryAsync(r => r.Id, ct);
        return Place(volumes, keys, k => k.SeriesId, k => k.Id, k => k.Number, k => k.Volume, k => k.IsOneShot, k => k.Language,
            k => rows.GetValueOrDefault(k.Id));
    }

    /// <summary>The highest chapter number of each volume, for the series whose numbers start over in each.</summary>
    private async Task<Dictionary<int, Dictionary<int, decimal>>> VolumesOfRestartingAsync(
        IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        var restarting = await SeriesFinishRule.RestartingAsync(db, seriesIds, ct);
        return restarting.Count == 0
            ? []
            : (await db.Chapters.AsNoTracking()
                .Where(c => EF.Parameter(restarting).Contains(c.SeriesId) && c.Number != null && c.Volume != null)
                .Select(c => new { c.SeriesId, Volume = c.Volume!.Value, Number = c.Number!.Value })
                .ToListAsync(ct))
            .GroupBy(c => c.SeriesId)
            .ToDictionary(g => g.Key, g => g.GroupBy(c => c.Volume).ToDictionary(v => v.Key, v => v.Max(c => c.Number)));
    }

    /// <summary>Orders each series' chapters and numbers them, keeping those <paramref name="row"/> answers for.</summary>
    private static Dictionary<int, List<Placed>> Place<T>(
        Dictionary<int, Dictionary<int, decimal>> volumes, List<T> chapters, Func<T, int> seriesId, Func<T, int> id,
        Func<T, decimal?> number, Func<T, int?> volume, Func<T, bool> oneShot, Func<T, string> language,
        Func<T, ChapterRow?> row)
    {
        var result = new Dictionary<int, List<Placed>>();
        foreach (var group in chapters.GroupBy(seriesId))
        {
            var lastOf = volumes.GetValueOrDefault(group.Key);
            var ordered = ChapterOrder.Sort(group, number, volume, oneShot, id, lastOf is not null);
            var sorts = KomgaNumbering.NumberSorts(lastOf is null
                ? ordered.Select(number).ToList()
                : KomgaNumbering.Continued(ordered.Select(c => (number(c), volume(c))), lastOf));
            var ambiguous = ordered
                .GroupBy(c => (number(c), volume(c), oneShot(c)))
                .Where(g => g.Select(language).Distinct().Count() > 1)
                .Select(g => g.Key)
                .ToHashSet();
            var placed = new List<Placed>();
            for (var i = 0; i < ordered.Count; i++)
            {
                var c = ordered[i];
                if (row(c) is { } kept)
                {
                    placed.Add(new Placed(kept, i + 1, sorts[i], ambiguous.Contains((number(c), volume(c), oneShot(c)))));
                }
            }

            result[group.Key] = placed;
        }

        return result;
    }

    private IQueryable<ChapterRow> ChapterRows(IQueryable<Chapter> chapters) =>
        chapters.Select(c => new ChapterRow(
            c.Id, c.SeriesId, c.Number, c.NumberRaw, c.Volume, c.Title, c.IsOneShot, c.Language, c.ReleaseDate,
            c.ChapterFile!.RelativePath, c.ChapterFile.Size, c.ChapterFile.DateAdded,
            EF.Functions.Greatest(
                c.ChapterFile.DateAdded,
                c.ChapterFile.ReplacedAtUtc ?? c.ChapterFile.DateAdded,
                c.ChapterFile.OriginalImageFormat != null || c.ChapterFile.SplitPageCount != null || c.ChapterFile.CheckedWith == PlanAction.UndoneName
                    ? c.ChapterFile.ConversionCheckedAtUtc ?? c.ChapterFile.DateAdded
                    : c.ChapterFile.DateAdded),
            c.ChapterFile.SplitPageCount ?? c.ChapterFile.PageCount,
            c.ChapterFile.ChapterMarks != null || db.Chapters.Any(o => o.ChapterFileId == c.ChapterFileId && o.Id != c.Id),
            c.EditedAt, c.ChapterFile.Group, c.ChapterFile.ReleaseName));

    private async Task<Dictionary<int, ProgressRow>> ProgressAsync(IReadOnlyCollection<int> chapterIds, CancellationToken ct) =>
        await db.ChapterProgress.AsNoTracking()
            .Where(p => EF.Parameter(chapterIds).Contains(p.ChapterId))
            .Select(p => new ProgressRow(p.ChapterId, p.PageIndex, p.Completed, p.StartedAt, p.UpdatedAt,
                p.PageIndex > 0 || p.UnreadAt == null,
                p.Completed && p.PageIndex < p.PageCount - 1 && p.UpdatedAt > p.CompletedAt,
                p.UnreadAt != null))
            .ToDictionaryAsync(p => p.ChapterId, ct);

    private async Task<List<KomgaBook>> ToBooksAsync(
        IReadOnlyList<Placed> placed,
        IReadOnlyDictionary<int, SeriesRow> series,
        IReadOnlyDictionary<int, ProgressRow> progress,
        CancellationToken ct)
    {
        // The measured page count when the file backs only this chapter, else the archive slice, the
        // same rule ReaderService.MarkReadAsync uses; a list of a long series then costs no archive reads.
        var needSlices = placed
            .Where(p => p.Row.IsSlice || p.Row.MeasuredPages is not > 0)
            .Select(p => p.Row.Id)
            .ToList();
        var slices = await reader.SlicesAsync(needSlices, ct);
        var titleFormat = naming is null ? null : await naming.ChapterTitleFormatAsync(ct);
        var seriesEntities = series.ToDictionary(
            kv => kv.Key,
            kv => new Series
            {
                Id = kv.Value.Id,
                Title = kv.Value.Title,
                SortTitle = kv.Value.SortTitle,
                OriginalTitle = kv.Value.OriginalTitle,
                Year = kv.Value.Year,
                Type = kv.Value.Type,
                Status = kv.Value.Status,
                AuthorStory = kv.Value.AuthorStory,
                AuthorArt = kv.Value.AuthorArt,
                Publisher = kv.Value.Publisher,
            });

        var books = new List<KomgaBook>(placed.Count);
        foreach (var p in placed)
        {
            if (!series.TryGetValue(p.Row.SeriesId, out var s))
            {
                continue;
            }

            var pages = !p.Row.IsSlice && p.Row.MeasuredPages is > 0 and var measured
                ? measured
                : slices.GetValueOrDefault(p.Row.Id)?.PageCount;
            if (pages is not > 0)
            {
                continue;
            }

            books.Add(ToBook(p, s, seriesEntities[s.Id], titleFormat,
                pages.Value, progress.GetValueOrDefault(p.Row.Id)));
        }

        return books;
    }

    private static KomgaBook ToBook(
        Placed p, SeriesRow s, Series seriesEntity, string? titleFormat,
        int pages, ProgressRow? progress)
    {
        var c = p.Row;
        var chapterEntity = new Chapter
        {
            Id = c.Id,
            SeriesId = c.SeriesId,
            Number = c.Number,
            NumberRaw = c.NumberRaw,
            Volume = c.Volume,
            Title = c.Title,
            IsOneShot = c.IsOneShot,
            Language = c.Language,
            ReleaseDate = c.ReleaseDate,
            EditedAt = c.EditedAt,
        };
        var formatted = ChapterDisplayTitle.Resolve(
            titleFormat, seriesEntity, chapterEntity, c.Group, c.ReleaseName, c.RelativePath);
        var meaningful = ChapterTitles.Meaningful(chapterEntity, c.Group, c.ReleaseName, c.RelativePath);
        var label = ChapterLabel.For(c.Number, c.Volume, meaningful, c.IsOneShot);
        var title = formatted?.Text ?? (!c.IsOneShot && c.Number is not null && meaningful is not null ? meaningful : label);
        if (p.Ambiguous)
        {
            label = $"{label} [{c.Language}]";
            if (formatted is not { IncludesLanguage: true })
            {
                title = $"{title} [{c.Language}]";
            }
        }

        var number = c.Number?.ToString("0.###", CultureInfo.InvariantCulture)
                     ?? p.NumberSort.ToString("0.###", CultureInfo.InvariantCulture);
        var release = c.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        KomgaReadProgress? read = null;
        if (progress is not null && (progress.Completed || progress.Started))
        {
            read = new KomgaReadProgress(
                progress is { Completed: true, Rereading: false } ? pages : Math.Clamp(progress.PageIndex + 1, 1, pages),
                progress.Completed,
                progress.UpdatedAt,
                progress.StartedAt,
                progress.UpdatedAt,
                string.Empty,
                string.Empty);
        }

        return new KomgaBook(
            Id(c.Id),
            Id(s.Id),
            s.Title,
            Id(s.RootFolderId),
            label,
            c.RelativePath,
            p.Index,
            c.DateAdded,
            c.Modified,
            c.Modified,
            c.Size,
            HumanSize(c.Size),
            new KomgaMedia("READY", MediaType(c.RelativePath), pages, string.Empty, "DIVINA", false, false),
            new KomgaBookMetadata(
                title, false,
                string.Empty, false,
                number, false,
                p.NumberSort, false,
                release, false,
                AuthorsOf(s), false,
                [], false,
                string.Empty, false,
                [], false,
                c.DateAdded,
                c.Modified),
            read,
            false,
            string.Empty,
            c.IsOneShot);
    }

    /// <summary>Komga's own word for a CBZ, not the one <c>/file</c> is served as: Komelia and Lagrange know no other.</summary>
    private static string MediaType(string path) =>
        OpdsXml.MimeType(path) is var type && type == OpdsXml.ComicBookType ? "application/zip" : type;

    private static string HumanSize(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value.ToString(unit == 0 ? "0" : "0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    public static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);
}
