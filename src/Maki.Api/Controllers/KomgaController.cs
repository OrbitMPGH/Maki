using Maki.Api.Configuration;
using Maki.Api.Komga;
using Maki.Api.Services;
using Maki.Core.Download;
using Maki.Core.Images;
using Maki.Core.Opds;
using Maki.Core.Reading;
using Maki.Core.Io;
using Maki.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

/// <summary>
/// A Komga-compatible API under <c>/komga</c>, so apps that only speak Komga (the Mihon Komga
/// extension and tracker, Tachimanga) can read from Maki and sync progress both ways. The server
/// address those apps take is <c>http://host:port/komga</c>; they append <c>/api/v1/...</c>
/// themselves, which is why this cannot live under Maki's own <c>/api/v1</c>.
/// <para>
/// Read-only apart from reading progress, which goes through <see cref="ReaderService"/> exactly
/// as the built-in reader's does, so it reaches stats, scrobbling and Kavita push-back, and a fully
/// incognito series stays out of them. Page fetches are not progress here, unlike OPDS: every Komga
/// client that tracks reading says so explicitly.
/// </para>
/// </summary>
[ApiController]
[Route("komga/api")]
// Authenticated by KomgaAuthFilter on every action, with the user's OPDS token, because a reading
// app holds that token and nothing else. Off unless the owner turned on both OPDS and the Komga API.
[AllowAnonymous]
[ServiceFilter(typeof(KomgaAuthFilter))]
// Maki's session cookie is never the credential here, so its antiforgery check guards nothing. Mihon
// shares its cookie jar with its WebView, and a Maki sign-in there made every Komga POST a 400.
[IgnoreAntiforgeryToken]
[KomgaErrorBody]
public class KomgaController(
    KomgaCatalogService catalog,
    ReaderService reader,
    MakiDbContext db,
    AppPaths paths,
    ReaderThumbnailCache thumbnails) : ControllerBase
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 1000;

    private OpdsAccess Access => (OpdsAccess)HttpContext.Items[typeof(OpdsAccess)]!;

    /// <summary>KMReader for iOS shows its sign-in form only once this or the next one answers.</summary>
    [HttpGet("v1/claim")]
    [KomgaNoCredential]
    public IActionResult Claim() => Ok(new KomgaClaim(true));

    [HttpGet("v1/client-settings/global/list")]
    [KomgaNoCredential]
    public IActionResult GlobalClientSettings() => Ok(new Dictionary<string, object>());

    /// <summary>Settings an app keeps on the server. Maki stores none, and Koharia adds no server without the list.</summary>
    [HttpGet("v1/client-settings/user/list")]
    public IActionResult UserClientSettings() => Ok(new Dictionary<string, object>());

    [HttpGet("v1/users/me")]
    [HttpGet("v2/users/me")]
    public async Task<IActionResult> Me(CancellationToken ct) =>
        // Aidoku compares the name it sent with this one, and any name signs in here.
        Ok(await catalog.UserAsync(Access.UserId, Access.AllRootFolders, ct) is var user &&
           KomgaAuthenticator.BasicCredential(Request) is { Name: { Length: > 0 } name }
            ? user with { Email = name }
            : user);

    /// <summary>Komga's way to trade a header credential for its session cookie. The filter already set it.</summary>
    [HttpGet("v1/login/set-cookie")]
    public IActionResult SetCookie() => NoContent();

    [HttpGet("v1/libraries")]
    public async Task<IActionResult> Libraries(CancellationToken ct) => Ok(await catalog.LibrariesAsync(ct));

    [HttpGet("v1/libraries/{id}")]
    public async Task<IActionResult> Library(string id, CancellationToken ct) =>
        int.TryParse(id, out var libraryId) && await catalog.LibraryAsync(libraryId, ct) is { } library
            ? Ok(library)
            : NotFound();

    [HttpGet("v1/series")]
    public async Task<IActionResult> Series(
        [FromQuery] string? search,
        [FromQuery(Name = "library_id")] string[]? libraryId,
        [FromQuery(Name = "read_status")] string[]? readStatus,
        [FromQuery] string[]? status,
        [FromQuery] string[]? genre,
        [FromQuery] string[]? tag,
        [FromQuery] string[]? publisher,
        [FromQuery] string[]? author,
        [FromQuery] string[]? sort,
        [FromQuery] int page = 0,
        [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false,
        CancellationToken ct = default) =>
        Ok(await catalog.SeriesAsync(
            new KomgaSeriesQuery(KomgaSearchQuery.Plain(search), Ids(libraryId), Values(readStatus), Values(status), Group(Values(genre)),
                Group(Values(tag)), Values(publisher), Group(author?.ToList()), sort?.FirstOrDefault()),
            PageNumber(page), PageSize(size, unpaged), ct));

    /// <summary>Komga 1.19's list API, which the Mihon extension browses and searches through from 1.6.76.</summary>
    [HttpPost("v1/series/list")]
    [KomgaReadOnlyPost]
    public async Task<IActionResult> SeriesList(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] KomgaSearch? search,
        [FromQuery] string[]? sort,
        [FromQuery] int page = 0,
        [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false,
        CancellationToken ct = default) =>
        Ok(await catalog.SeriesAsync(KomgaSearchQuery.Series(search, sort?.FirstOrDefault()),
            PageNumber(page), PageSize(size, unpaged), ct));

    [HttpGet("v1/series/new")]
    public Task<IActionResult> NewSeries(
        [FromQuery(Name = "library_id")] string[]? libraryId, [FromQuery] int page = 0, [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false, CancellationToken ct = default) =>
        SortedSeries(libraryId, "createdDate,desc", page, size, unpaged, ct);

    [HttpGet("v1/series/updated")]
    [HttpGet("v1/series/latest")]
    public Task<IActionResult> UpdatedSeries(
        [FromQuery(Name = "library_id")] string[]? libraryId, [FromQuery] int page = 0, [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false, CancellationToken ct = default) =>
        SortedSeries(libraryId, "lastModifiedDate,desc", page, size, unpaged, ct);

    private async Task<IActionResult> SortedSeries(
        string[]? libraryId, string sort, int page, int? size, bool unpaged, CancellationToken ct) =>
        Ok(await catalog.SeriesAsync(new KomgaSeriesQuery(LibraryIds: Ids(libraryId), Sort: sort),
            PageNumber(page), PageSize(size, unpaged), ct));

    [HttpGet("v1/series/{id}")]
    public async Task<IActionResult> OneSeries(string id, CancellationToken ct) =>
        int.TryParse(id, out var seriesId) && await catalog.OneSeriesAsync(seriesId, ct) is { } series
            ? Ok(series)
            : NotFound();

    [HttpGet("v1/series/{id}/thumbnail")]
    public async Task<IActionResult> SeriesThumbnail(string id, CancellationToken ct)
    {
        if (!int.TryParse(id, out var seriesId) || !await db.Series.Active().AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        return (IActionResult?)Cover(seriesId) ?? NotFound();
    }

    [HttpGet("v1/series/{id}/books")]
    public async Task<IActionResult> SeriesBooks(
        string id,
        [FromQuery(Name = "read_status")] string[]? readStatus,
        [FromQuery] string[]? sort,
        [FromQuery] int page = 0,
        [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false,
        CancellationToken ct = default)
    {
        if (!int.TryParse(id, out var seriesId))
        {
            return NotFound();
        }

        var books = await catalog.SeriesBooksAsync(
            seriesId, Values(readStatus), sort?.FirstOrDefault(), PageNumber(page), PageSize(size, unpaged), ct);
        return books is null ? NotFound() : Ok(books);
    }

    /// <summary>Marks every book in the series read. Silent, like the app's own bulk mark-read.</summary>
    [HttpPost("v1/series/{id}/read-progress")]
    public async Task<IActionResult> MarkSeriesRead(string id, CancellationToken ct)
    {
        if (!int.TryParse(id, out var seriesId) || await catalog.SeriesChapterIdsAsync(seriesId, ct) is not { } ids)
        {
            return NotFound();
        }

        await reader.MarkReadAsync(ids, ct);
        return NoContent();
    }

    [HttpDelete("v1/series/{id}/read-progress")]
    public async Task<IActionResult> MarkSeriesUnread(string id, CancellationToken ct)
    {
        if (!int.TryParse(id, out var seriesId) || await catalog.SeriesChapterIdsAsync(seriesId, ct) is not { } ids)
        {
            return NotFound();
        }

        await reader.ClearProgressAsync(ids, ct);
        return NoContent();
    }

    [HttpGet("v1/series/{id}/read-progress/tachiyomi")]
    public async Task<IActionResult> TachiyomiProgress(string id, CancellationToken ct) =>
        int.TryParse(id, out var seriesId) && await catalog.TachiyomiProgressV1Async(seriesId, ct) is { } progress
            ? Ok(progress)
            : NotFound();

    [HttpGet("v2/series/{id}/read-progress/tachiyomi")]
    public async Task<IActionResult> TachiyomiProgressV2(string id, CancellationToken ct) =>
        int.TryParse(id, out var seriesId) && await catalog.TachiyomiProgressAsync(seriesId, ct) is { } progress
            ? Ok(progress)
            : NotFound();

    [HttpPut("v1/series/{id}/read-progress/tachiyomi")]
    public async Task<IActionResult> SetTachiyomiProgress(
        string id, [FromBody] KomgaTachiyomiUpdate request, CancellationToken ct)
    {
        if (!int.TryParse(id, out var seriesId) || request.LastBookRead is not { } count)
        {
            return BadRequest();
        }

        if (await catalog.SeriesChapterIdsAsync(seriesId, ct) is null)
        {
            return NotFound();
        }

        return await catalog.NumberSortOfBookAsync(seriesId, count, ct) is { } upTo
            ? await ApplyTrackerProgressAsync(seriesId, upTo, ct)
            : NoContent();
    }

    [HttpPut("v2/series/{id}/read-progress/tachiyomi")]
    public async Task<IActionResult> SetTachiyomiProgressV2(
        string id, [FromBody] KomgaTachiyomiUpdateV2 request, CancellationToken ct) =>
        int.TryParse(id, out var seriesId) && request.LastBookNumberSortRead is { } upTo
            ? await ApplyTrackerProgressAsync(seriesId, upTo, ct)
            : BadRequest();

    /// <summary>
    /// "Read up to <paramref name="upTo"/>", from the Mihon tracker. Only ever marks read, as Komga
    /// does. One newly crossed chapter is a read the user just finished and is recorded as one,
    /// through the reader's own save; a jump of several is a sync (binding the tracker to a series
    /// already read in Mihon, catching up after offline reading) and is marked silently, so it does
    /// not land in Rewind as a day's reading.
    /// </summary>
    private async Task<IActionResult> ApplyTrackerProgressAsync(int seriesId, double upTo, CancellationToken ct)
    {
        if (await catalog.NewlyReadAsync(seriesId, upTo, ct) is not { } groups)
        {
            return NotFound();
        }

        if (groups.Count == 1)
        {
            // Several books share a group when they share a numberSort: the same chapter in several
            // languages, or a volume's chapter 0 sorted after higher numbers, which repeats the previous
            // value. The first readable one is the read; the others are ticked off with it, silently, and
            // so is every copy when none can be opened, rather than leaving the chapter unread.
            var rest = groups[0];
            foreach (var chapterId in groups[0])
            {
                if (await reader.SliceAsync(chapterId, ct) is { } slice)
                {
                    await reader.SaveProgressAsync(slice, slice.PageCount - 1, true, ReaderService.TimeReport.None, ct);
                    rest = rest.Where(id => id != chapterId).ToList();
                    break;
                }
            }

            await reader.MarkReadAsync(rest, ct);
        }
        else if (groups.Count > 1)
        {
            await reader.MarkReadAsync(groups.SelectMany(g => g).ToList(), ct);
        }

        return NoContent();
    }

    [HttpGet("v1/books")]
    public async Task<IActionResult> Books(
        [FromQuery] string? search,
        [FromQuery(Name = "library_id")] string[]? libraryId,
        [FromQuery(Name = "read_status")] string[]? readStatus,
        [FromQuery] string[]? sort,
        [FromQuery] int page = 0,
        [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false,
        [FromQuery(Name = "series_id")] string[]? seriesId = null,
        CancellationToken ct = default) =>
        Ok(await catalog.BooksAsync(
            new KomgaBookQuery(KomgaSearchQuery.Plain(search), Ids(libraryId), Values(readStatus), sort?.FirstOrDefault(),
                Ids(seriesId)),
            PageNumber(page), PageSize(size, unpaged), ct));

    [HttpPost("v1/books/list")]
    [KomgaReadOnlyPost]
    public async Task<IActionResult> BooksList(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] KomgaSearch? search,
        [FromQuery] string[]? sort,
        [FromQuery] int page = 0,
        [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false,
        CancellationToken ct = default) =>
        Ok(await catalog.BooksAsync(KomgaSearchQuery.Books(search, sort?.FirstOrDefault()),
            PageNumber(page), PageSize(size, unpaged), ct));

    [HttpGet("v1/books/latest")]
    public async Task<IActionResult> LatestBooks(
        [FromQuery(Name = "library_id")] string[]? libraryId, [FromQuery] int page = 0, [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false, CancellationToken ct = default) =>
        Ok(await catalog.BooksAsync(new KomgaBookQuery(LibraryIds: Ids(libraryId), Sort: "createdDate,desc"),
            PageNumber(page), PageSize(size, unpaged), ct));

    [HttpGet("v1/books/ondeck")]
    public async Task<IActionResult> OnDeck(
        [FromQuery] int page = 0, [FromQuery] int? size = null, [FromQuery] bool unpaged = false,
        [FromQuery(Name = "library_id")] string[]? libraryId = null, CancellationToken ct = default) =>
        Ok(await catalog.OnDeckAsync(Ids(libraryId), PageNumber(page), PageSize(size, unpaged), ct));

    [HttpGet("v1/books/{id}")]
    public async Task<IActionResult> Book(string id, CancellationToken ct) =>
        int.TryParse(id, out var chapterId)
            ? await catalog.BookAsync(chapterId, ct) is { } book ? Ok(book) : await MissingAsync(chapterId, ct)
            : NotFound();

    [HttpGet("v1/books/{id}/next")]
    public async Task<IActionResult> NextBook(string id, CancellationToken ct) =>
        int.TryParse(id, out var chapterId) && await catalog.NeighbourAsync(chapterId, next: true, ct) is { } book
            ? Ok(book)
            : NotFound();

    [HttpGet("v1/books/{id}/previous")]
    public async Task<IActionResult> PreviousBook(string id, CancellationToken ct) =>
        int.TryParse(id, out var chapterId) && await catalog.NeighbourAsync(chapterId, next: false, ct) is { } book
            ? Ok(book)
            : NotFound();

    /// <summary>The series cover, falling back to the book's first page as a strip thumbnail.</summary>
    [HttpGet("v1/books/{id}/thumbnail")]
    public async Task<IActionResult> BookThumbnail(string id, CancellationToken ct)
    {
        if (!int.TryParse(id, out var chapterId))
        {
            return NotFound();
        }

        var seriesId = await db.Chapters.Active()
            .Where(c => c.Id == chapterId && c.ChapterFileId != null)
            .Select(c => (int?)c.SeriesId)
            .FirstOrDefaultAsync(ct);
        if (seriesId is null)
        {
            return NotFound();
        }

        return (IActionResult?)Cover(seriesId.Value) ?? await ThumbnailAsync(chapterId, 1, TranscodeFormat.Jpeg, ct);
    }

    /// <summary>The chapter's archive. A volume archive backing several chapters is served whole, as over OPDS.</summary>
    [HttpGet("v1/books/{id}/file")]
    public async Task<IActionResult> Download(string id, CancellationToken ct)
    {
        if (!int.TryParse(id, out var chapterId) || !await catalog.ServesChapterAsync(chapterId, ct) ||
            await reader.SliceAsync(chapterId, ct) is not { } slice)
        {
            return NotFound();
        }

        var name = $"{slice.Series.Title} - {ChapterLabel.For(slice.Chapter)}{Path.GetExtension(slice.ArchivePath)}";
        return PhysicalFile(slice.ArchivePath, OpdsXml.MimeType(slice.ArchivePath),
            string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)),
            enableRangeProcessing: true);
    }

    [HttpGet("v1/books/{id}/pages")]
    public async Task<IActionResult> Pages(string id, CancellationToken ct) =>
        int.TryParse(id, out var chapterId) && await catalog.PagesAsync(chapterId, ct) is { } pages
            ? Ok(pages)
            : NotFound();

    /// <summary>
    /// One page, 1-based as Komga numbers them. <c>?convert=jpeg</c> or <c>png</c> is what a Komga
    /// client sends for a page whose media type it cannot decode (an AVIF page on an older device, a
    /// WebP page in the Komga web reader on an old browser); the page is re-encoded unless its bytes
    /// already are that format. Any other value is a 400, as on Komga. Lagrange counts from 0 and says so
    /// with <c>?zero_based=true</c>.
    /// </summary>
    [HttpGet("v1/books/{id}/pages/{number:int}")]
    public async Task<IActionResult> Page(string id, int number, [FromQuery] string? convert = null,
        [FromQuery(Name = "zero_based")] bool zeroBased = false, CancellationToken ct = default)
    {
        if (!int.TryParse(id, out var chapterId))
        {
            return NotFound();
        }

        if (zeroBased)
        {
            number++;
        }

        TranscodeFormat? target;
        switch (convert?.Trim().ToLowerInvariant())
        {
            case null or "":
                target = null;
                break;
            case "jpeg" or "jpg":
                target = TranscodeFormat.Jpeg;
                break;
            case "png":
                target = TranscodeFormat.Png;
                break;
            default:
                return BadRequest();
        }

        return await PageAsync(chapterId, number, target, ct);
    }

    /// <summary>
    /// A page's thumbnail, 1-based: the reader strip's 200 px JPEG out of <see cref="ReaderThumbnailCache"/>,
    /// which OPDS shares, not the full page a client would shrink itself.
    /// </summary>
    [HttpGet("v1/books/{id}/pages/{number:int}/thumbnail")]
    public async Task<IActionResult> PageThumbnail(string id, int number, CancellationToken ct = default) =>
        int.TryParse(id, out var chapterId) ? await ThumbnailAsync(chapterId, number, null, ct) : NotFound();

    [HttpPatch("v1/books/{id}/read-progress")]
    public async Task<IActionResult> SetBookProgress(
        string id, [FromBody] KomgaReadProgressUpdate request, CancellationToken ct)
    {
        if (request.Page is null && request.Completed is null)
        {
            return BadRequest();
        }

        if (!int.TryParse(id, out var chapterId) || !await catalog.ServesChapterAsync(chapterId, ct))
        {
            return NotFound();
        }

        if (await reader.SliceAsync(chapterId, ct) is not { } slice)
        {
            return await MissingAsync(chapterId, ct);
        }

        if (request.Completed == true)
        {
            await reader.SaveProgressAsync(slice, slice.PageCount - 1, true, ReaderService.TimeReport.None, ct);
        }
        else if (request.Page is { } page)
        {
            // Null leaves the reader's own rule in charge, "the last page means finished", which is
            // Komga's too; an explicit false never un-reads a finished chapter, DELETE does that.
            await reader.SaveProgressAsync(slice, ReaderService.ClampPage(page - 1, slice.PageCount),
                request.Completed, ReaderService.TimeReport.None, ct);
        }

        return NoContent();
    }

    [HttpDelete("v1/books/{id}/read-progress")]
    public async Task<IActionResult> ClearBookProgress(string id, CancellationToken ct)
    {
        if (!int.TryParse(id, out var chapterId) ||
            !await catalog.ServesChapterAsync(chapterId, ct))
        {
            return NotFound();
        }

        await reader.ClearProgressAsync(chapterId, ct);
        return NoContent();
    }

    [HttpGet("v1/genres")]
    public async Task<IActionResult> Genres([FromQuery(Name = "library_id")] string? libraryId, CancellationToken ct) =>
        Ok(await catalog.GenresAsync(OneId(libraryId), ct));

    [HttpGet("v1/tags")]
    [HttpGet("v1/tags/series")]
    public async Task<IActionResult> Tags([FromQuery(Name = "library_id")] string? libraryId, CancellationToken ct) =>
        Ok(await catalog.TagsAsync(OneId(libraryId), ct));

    [HttpGet("v1/publishers")]
    public async Task<IActionResult> Publishers([FromQuery(Name = "library_id")] string? libraryId, CancellationToken ct) =>
        Ok(await catalog.PublishersAsync(OneId(libraryId), ct));

    [HttpGet("v1/authors")]
    public async Task<IActionResult> Authors(CancellationToken ct) => Ok(await catalog.AuthorsAsync(ct));

    [HttpGet("v2/authors")]
    public async Task<IActionResult> AuthorsPaged(
        [FromQuery] string? search, [FromQuery] int page = 0, [FromQuery] int? size = null,
        [FromQuery] bool unpaged = false, [FromQuery] string? role = null,
        [FromQuery(Name = "library_id")] string[]? libraryId = null,
        [FromQuery(Name = "series_id")] string? seriesId = null, CancellationToken ct = default)
    {
        var authors = await catalog.AuthorsAsync(ct, Ids(libraryId), seriesId is null ? null : OneId(seriesId) ?? -1);
        if (role is { Length: > 0 })
        {
            authors = authors.Where(a => a.Role.Equals(role, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (search is { Length: > 0 })
        {
            authors = authors.Where(a => a.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return Ok(KomgaPage<KomgaAuthor>.Of(authors, PageNumber(page), PageSize(size, unpaged)));
    }

    [HttpGet("v1/languages")]
    public async Task<IActionResult> Languages([FromQuery(Name = "library_id")] string[]? libraryId, CancellationToken ct) =>
        Ok(await catalog.LanguagesAsync(Ids(libraryId), ct));

    [HttpGet("v1/series/release-dates")]
    public async Task<IActionResult> ReleaseDates([FromQuery(Name = "library_id")] string[]? libraryId, CancellationToken ct) =>
        Ok(await catalog.ReleaseYearsAsync(Ids(libraryId), ct));

    /// <summary>
    /// What Maki has none of, as bare lists. Aidoku loses every filter and Komelia the rest of the screen when
    /// one of these fails.
    /// </summary>
    [HttpGet("v1/age-ratings")]
    [HttpGet("v1/sharing-labels")]
    [HttpGet("v1/tags/book")]
    [HttpGet("v1/series/{id}/collections")]
    [HttpGet("v1/books/{id}/readlists")]
    public IActionResult Nothing() => Ok(Array.Empty<object>());

    /// <summary>Maki has no collections or read lists; Komga clients list them, so they get none.</summary>
    [HttpGet("v1/collections")]
    [HttpGet("v1/readlists")]
    public IActionResult EmptyList() => Ok(KomgaPage<object>.Of([], 0, DefaultPageSize));

    /// <summary>
    /// Covers to choose between, of which Maki offers none. Komelia deletes what it downloaded when either list fails.
    /// </summary>
    [HttpGet("v1/series/{id}/thumbnails")]
    public async Task<IActionResult> SeriesThumbnails(string id, CancellationToken ct) =>
        int.TryParse(id, out var seriesId) && await catalog.SeriesChapterIdsAsync(seriesId, ct) is not null
            ? Ok(Array.Empty<object>())
            : NotFound();

    [HttpGet("v1/books/{id}/thumbnails")]
    public async Task<IActionResult> BookThumbnails(string id, CancellationToken ct) =>
        int.TryParse(id, out var chapterId) && await catalog.ServesChapterAsync(chapterId, ct)
            ? Ok(Array.Empty<object>())
            : NotFound();

    /// <summary>
    /// Anything else under <c>/komga/api</c> is a Komga endpoint Maki does not serve. Answered here so a
    /// client gets Komga's 404; <see cref="KomgaRoutes"/> does the same for the rest of <c>/komga</c>.
    /// </summary>
    [AcceptVerbs("GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", Route = "{**rest}", Order = int.MaxValue)]
    public IActionResult Unsupported() => NotFound();

    /// <summary>
    /// 503 for a book whose library folder is offline, 404 for one that is gone. Both KMReaders throw
    /// away the progress they held back when it is refused with a 404.
    /// </summary>
    private async Task<IActionResult> MissingAsync(int chapterId, CancellationToken ct) =>
        await catalog.LibraryOfflineAsync(chapterId, ct)
            ? StatusCode(StatusCodes.Status503ServiceUnavailable)
            : NotFound();

    /// <summary>
    /// The cached thumbnail of a page. A page with no thumbnail (one libvips may not open, a BMP) goes out
    /// at full size as before thumbnails were cached: as it is, or as <paramref name="fallback"/>.
    /// </summary>
    private async Task<IActionResult> ThumbnailAsync(int chapterId, int number, TranscodeFormat? fallback, CancellationToken ct)
    {
        var slice = await catalog.ServesChapterAsync(chapterId, ct) ? await reader.PageSliceAsync(chapterId, ct) : null;
        var index = number - 1;
        if (slice is null || index < 0 || index >= slice.PageCount)
        {
            return NotFound();
        }

        var etag = new EntityTagHeaderValue($"\"{slice.ChapterFileId}-{slice.ArchiveVersion}{ReaderPageOrder.Tag(slice.Pages)}-{slice.StartPage + index}-thumb\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        if (await thumbnails.GetOrRenderAsync(slice, index, ct) is not { } cached)
        {
            return await PageAsync(chapterId, number, fallback, ct);
        }

        Response.Headers.CacheControl = "private, no-cache";
        return PhysicalFile(cached, "image/jpeg", lastModified: null, entityTag: etag, enableRangeProcessing: false);
    }

    private async Task<IActionResult> PageAsync(int chapterId, int number, TranscodeFormat? target, CancellationToken ct)
    {
        var slice = await catalog.ServesChapterAsync(chapterId, ct) ? await reader.PageSliceAsync(chapterId, ct) : null;
        var index = number - 1;
        if (slice is null || index < 0 || index >= slice.PageCount)
        {
            return NotFound();
        }

        var entry = slice.Pages[slice.StartPage + index];
        var suffix = target switch
        {
            TranscodeFormat.Jpeg => "-jpeg",
            TranscodeFormat.Png => "-png",
            _ => JpegXlPages.Representation(entry, false).ETagSuffix
        };
        var etag = new EntityTagHeaderValue($"\"{slice.ChapterFileId}-{slice.ArchiveVersion}{ReaderPageOrder.Tag(slice.Pages)}-{slice.StartPage + index}{suffix}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        Response.Headers.CacheControl = "private, no-cache";
        string? rendered = null;
        if (ComicFile.IsPdf(slice.ArchivePath))
        {
            rendered = await ReaderPageCache.GetOrRenderFullPageAsync(paths, slice, slice.StartPage + index, entry, ct);
            if (rendered is null)
            {
                return NotFound();
            }

            if (target is null)
            {
                return PhysicalFile(rendered, CbzReader.ContentType(entry), lastModified: null, entityTag: etag);
            }
        }

        var stream = rendered is null ? await reader.OpenPageAsync(slice, entry, ct) : System.IO.File.OpenRead(rendered);
        if (stream is null)
        {
            return NotFound();
        }

        if (target is not { } format)
        {
            // Pages lists a JPEG XL page as WebP: most Komga clients cannot decode JPEG XL.
            if (JpegXlPages.IsJpegXl(entry))
            {
                var transcoded = await JpegXlPages.TranscodeAsync(stream, ct);
                return transcoded.Stored is { } stored
                    ? File(stored, transcoded.ContentType, lastModified: null, entityTag: etag)
                    : File(transcoded.Bytes!, transcoded.ContentType, lastModified: null, entityTag: etag);
            }

            return File(stream, CbzReader.ContentType(entry), lastModified: null, entityTag: etag);
        }

        return await ConvertedAsync(stream, format, etag, ct);
    }

    /// <summary>The page as <paramref name="format"/>, or 415 for one Maki cannot read (a BMP), which is Komga's answer too.</summary>
    private async Task<IActionResult> ConvertedAsync(Stream stream, TranscodeFormat format, EntityTagHeaderValue etag,
        CancellationToken ct) =>
        await PageTranscoder.AsAsync(stream, format, ct) switch
        {
            { AsIs: { } same } page => File(same, page.ContentType, lastModified: null, entityTag: etag),
            { Converted: { } bytes } page => File(bytes, page.ContentType, lastModified: null, entityTag: etag),
            _ => StatusCode(StatusCodes.Status415UnsupportedMediaType),
        };

    private PhysicalFileResult? Cover(int seriesId)
    {
        var path = Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover.jpg");
        if (!System.IO.File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        var etag = new EntityTagHeaderValue($"\"{seriesId}-{info.Length}-{info.LastWriteTimeUtc.Ticks}\"");
        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, "image/jpeg", lastModified: info.LastWriteTimeUtc, entityTag: etag);
    }

    private static int? PageSize(int? size, bool unpaged) =>
        unpaged ? null : Math.Clamp(size ?? DefaultPageSize, 1, MaxPageSize);

    // Capped so page times size cannot wrap past int.MaxValue into a negative offset, which reads as 0.
    private static int PageNumber(int page) => Math.Clamp(page, 0, int.MaxValue / MaxPageSize);

    /// <summary>Komga takes a list either repeated or comma-separated, and clients use both.</summary>
    private static List<string>? Values(string[]? raw) =>
        raw is null
            ? null
            : raw.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToList();

    private static List<IReadOnlyCollection<string>>? Group(List<string>? values) =>
        values is { Count: > 0 } ? [values] : null;

    private static List<int>? Ids(string[]? raw) =>
        Values(raw)?.Select(v => int.TryParse(v, out var id) ? id : -1).ToList();

    private static int? OneId(string? raw) => int.TryParse(raw, out var id) ? id : null;
}
