using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/opds/{token}")]
// Authenticated by the token in the route, checked by this controller on every action, because a
// reading app takes one feed URL and cannot be told to send a header or hold a cookie. This is a
// handover to a different mechanism, not a hole: the token resolves to a specific user's API key row,
// and a wrong or revoked one answers 404 — never 401, which would confirm the catalogue exists.
[AllowAnonymous]
public class OpdsController(
    OpdsCatalogService catalog, OpdsAccessService access, ReaderService reader, ReaderThumbnailCache thumbnails,
    OpdsProgressWriter progressWriter, KoreaderDocumentIndexer koreaderDocuments, Maki.Data.MakiDbContext db,
    Maki.Api.Configuration.AppPaths paths, ILocalizer localizer, ILogger<OpdsController> logger) : ControllerBase {
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private async Task<OpdsAccess?> AuthorizeAsync(string token, CancellationToken ct) {
        var resolved = await access.ResolveAsync(token, ct);
        if (resolved is not null) {
            // The feed token is the credential, so this is where the request stops being anonymous.
            // CurrentUserMiddleware narrowed the scope to nobody (no cookie, no API key header) —
            // widening it to the token's owner here is what makes the catalogue show *their* library
            // and their progress, and it must happen before any query runs.
            db.Scope.SetUser(resolved.UserId, resolved.AllRootFolders);
            HttpContext.Items[typeof(OpdsAccess)] = resolved;
            return resolved;
        }
        // Never log the path as-is: the token is in it. Logged at all because "my reader says the
        // catalogue doesn't exist" is otherwise undebuggable — a single reason string, though,
        // because the caller gets an undifferentiated 404 and the log should not be the place that
        // distinguishes "disabled" from "revoked token" for anyone reading over a shoulder.
        logger.LogWarning("OPDS request rejected: {Method} /api/v1/opds/<token>{Rest}", Request.Method, RemainderAfterToken());
        return null;
    }

    [HttpGet("cover/{seriesId:int}")]
    public async Task<IActionResult> Cover(string token, int seriesId, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is null) return NotFound();
        if (!await db.Series.Active().AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        var path = Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover.jpg");
        if (!System.IO.File.Exists(path)) return NotFound();
        // No `?v=` cache-buster on this URL, so no `immutable`: a shorter max-age plus ETag/Last-Modified lets a revalidating client pick up a replaced cover, and private matches the token's per-user scope.
        var info = new System.IO.FileInfo(path);
        var etag = new EntityTagHeaderValue($"\"{seriesId}-{info.Length}-{info.LastWriteTimeUtc.Ticks}\"");
        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, "image/jpeg", lastModified: info.LastWriteTimeUtc, entityTag: etag);
    }

    private string RemainderAfterToken() {
        var path = Request.Path.Value ?? string.Empty;
        const string prefix = "/api/v1/opds/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return string.Empty;
        var slash = path.IndexOf('/', prefix.Length);
        return slash < 0 ? string.Empty : path[slash..];
    }

    private ContentResult Feed(OpdsFeed feed) => new() { Content = OpdsXml.Render(feed), ContentType = OpdsXml.ContentTypeFor(feed.Kind), StatusCode = StatusCodes.Status200OK };
    [HttpGet("")]
    public async Task<IActionResult> Root(string token, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is null ? NotFound() : Feed(catalog.Root(Context(token)));
    [HttpGet("series")]
    public async Task<IActionResult> SeriesList(string token, [FromQuery] int page = 0, CancellationToken ct = default) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.SeriesFeedAsync(Context(token), Math.Max(0, page), ct));
    [HttpGet("series/{seriesId:int}")]
    public async Task<IActionResult> SeriesChapters(string token, int seriesId, [FromQuery] int page = 0, CancellationToken ct = default) {
        if (await AuthorizeAsync(token, ct) is null) return NotFound();
        var feed = await catalog.ChaptersFeedAsync(Context(token), seriesId, Math.Max(0, page), ct);
        return feed is null ? NotFound() : Feed(feed);
    }

    [HttpGet("recent")]
    public async Task<IActionResult> Recent(string token, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is null ? NotFound() : Feed(await catalog.RecentFeedAsync(Context(token), ct));
    [HttpGet("on-deck")]
    public async Task<IActionResult> OnDeck(string token, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is null ? NotFound() : Feed(await catalog.OnDeckFeedAsync(Context(token), ct));
    [HttpGet("search.xml")]
    public async Task<IActionResult> SearchDescription(string token, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is null) return NotFound();
        return new ContentResult {
            Content = OpdsXml.RenderOpenSearch("Maki", localizer.Get("opds.search.description"), $"{Context(token).Base}/search?q={{searchTerms}}"),
            ContentType = OpdsXml.OpenSearchType, StatusCode = StatusCodes.Status200OK};
    }

    [HttpGet("search")]
    public async Task<IActionResult> Search(string token, [FromQuery] string? q, [FromQuery] int page = 0, CancellationToken ct = default) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.SearchFeedAsync(Context(token), q ?? string.Empty, Math.Max(0, page), ct));
    [HttpGet("chapter/{chapterId:int}/file")]
    public async Task<IActionResult> Download(string token, int chapterId, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is null) return NotFound();
        if (!await db.Chapters.Active().AnyAsync(c => c.Id == chapterId, ct) ||
            await reader.SliceAsync(chapterId, ct) is not { } slice)
            return NotFound();
        var name = SanitizeFileName($"{slice.Series.Title} - {ChapterLabel.For(slice.Chapter)}{Path.GetExtension(slice.ArchivePath)}");
        // So KOReader's progress sync can name this file by the bytes it is about to receive.
        try { await koreaderDocuments.RecordServedAsync(slice.ChapterFileId, slice.ArchivePath, name, ct); } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "Recording KOReader document ids for chapter {ChapterId} failed", chapterId);
        }
        return PhysicalFile(slice.ArchivePath, OpdsXml.MimeType(slice.ArchivePath), name, enableRangeProcessing: true);
    }

    [HttpGet("chapter/{chapterId:int}/page/{page:int}")]
    public async Task<IActionResult> Page(string token, int chapterId, int page, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is not { } settings) return NotFound();
        if (await ActiveSliceAsync(chapterId, ct) is not (var slice, _) || page < 0 || page >= slice.PageCount) return NotFound();
        // Deliberately before the 304 below, not after: a reader holding the page in its own cache
        // still revalidates, and that revalidation is the only evidence Maki gets that the page is
        // being looked at. Recording after the early return would make a resumed chapter stop
        // reporting progress exactly where the reader already has pages in hand.
        if (settings.TrackProgress)
            progressWriter.Enqueue(settings.UserId, settings.AllRootFolders, slice.ChapterId, page, slice.PageCount);
        var entry = slice.Pages[slice.StartPage + page];
        // OPDS readers (KOReader, Panels, Chunky) mostly cannot decode JPEG XL and never say, so it always goes out as WebP.
        var jpegXl = JpegXlPages.IsJpegXl(entry);
        var etag = new EntityTagHeaderValue(
            $"\"{slice.ChapterFileId}-{slice.ArchiveVersion}-{slice.StartPage + page}{JpegXlPages.Representation(entry, false).ETagSuffix}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
            return StatusCode(StatusCodes.Status304NotModified);
        if (ComicFile.IsPdf(slice.ArchivePath)) {
            var rendered = await ReaderPageCache.GetOrRenderFullPageAsync(paths, slice, slice.StartPage + page, entry, ct);
            if (rendered is null) return NotFound();
            Response.Headers.CacheControl = "private, no-cache";
            return PhysicalFile(rendered, CbzReader.ContentType(entry), lastModified: null, entityTag: etag, enableRangeProcessing: false);
        }
        var stream = await reader.OpenPageAsync(slice, entry, ct);
        if (stream is null) return NotFound();
        // Revalidated rather than immutable: the page URL stays the same across a re-download, so
        // only the ETag can tell a reader its cached copy is stale. The 304 above keeps that cheap.
        Response.Headers.CacheControl = "private, no-cache";
        if (jpegXl) {
            var transcoded = await JpegXlPages.TranscodeAsync(stream, ct);
            return transcoded.Stored is { } stored
                ? File(stored, transcoded.ContentType, lastModified: null, entityTag: etag)
                : File(transcoded.Bytes!, transcoded.ContentType, lastModified: null, entityTag: etag);
        }
        return File(stream, CbzReader.ContentType(entry), lastModified: null, entityTag: etag);
    }

    [HttpGet("chapter/{chapterId:int}/thumbnail")]
    public async Task<IActionResult> Thumbnail(string token, int chapterId, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is null || await ActiveSliceAsync(chapterId, ct) is not (var slice, var seriesId))
            return NotFound();
        var version = OpdsContext.ThumbnailVersion(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage);
        var etag = new EntityTagHeaderValue($"\"{version}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
            return StatusCode(StatusCodes.Status304NotModified);
        if (await thumbnails.GetOrRenderAsync(slice, 0, ct) is not { } cached)
            return LocalRedirect(Context(token).Cover(seriesId));
        // Immutable only when the URL carries the current version; an old feed's link revalidates.
        Response.Headers.CacheControl = Request.Query["v"] == version ? "private, max-age=31536000, immutable" : "private, no-cache";
        return PhysicalFile(cached, "image/jpeg", lastModified: null, entityTag: etag, enableRangeProcessing: false);
    }

    private async Task<(ReaderService.PageSlice Slice, int SeriesId)?> ActiveSliceAsync(int chapterId, CancellationToken ct) {
        var seriesId = await db.Chapters.Active().Where(c => c.Id == chapterId).Select(c => (int?)c.SeriesId).FirstOrDefaultAsync(ct);
        if (seriesId is null || await reader.PageSliceAsync(chapterId, ct) is not { } slice) return null;
        return (slice, seriesId.Value);
    }

    private OpdsContext Context(string token) => new(Request.PathBase.Value ?? string.Empty, token);
    private static string SanitizeFileName(string name) =>
        string.Concat(name.Select(c => InvalidFileNameChars.Contains(c) ? '_' : c));
}
