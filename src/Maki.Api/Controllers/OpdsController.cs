using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/opds/{token}")]

[AllowAnonymous]
public class OpdsController(
    OpdsCatalogService catalog, OpdsAccessService access, ReaderService reader, ReaderThumbnailCache thumbnails,
    OpdsProgressWriter progressWriter, KoreaderDocumentIndexer koreaderDocuments, MakiDbContext db,
    AppPaths paths, ILocalizer localizer, ILogger<OpdsController> logger) : MakiControllerBase(localizer) {
    static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    async Task<OpdsAccess?> AuthorizeAsync(string token, CancellationToken ct) {
        var resolved = await access.ResolveAsync(token, ct);
        if (resolved is not null) {

            db.Scope.SetUser(resolved.UserId, resolved.AllRootFolders);
            HttpContext.Items[typeof(OpdsAccess)] = resolved;
            return resolved;
        }

        logger.LogWarning("OPDS request rejected: {Method} /api/v1/opds/<token>{Rest}", Request.Method, RemainderAfterToken());
        return null;
    }

    [HttpGet("cover/{seriesId:int}")]
    public async Task<IActionResult> Cover(string token, int seriesId, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is null) return NotFound();
        if (!await db.Series.Active().AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        var path = Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover.jpg");
        if (!System.IO.File.Exists(path)) return NotFound();

        var info = new System.IO.FileInfo(path);
        var etag = new EntityTagHeaderValue($"\"{seriesId}-{info.Length}-{info.LastWriteTimeUtc.Ticks}\"");
        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, "image/jpeg", lastModified: info.LastWriteTimeUtc, entityTag: etag);
    }

    string RemainderAfterToken() {
        var path = Request.Path.Value ?? "";
        const string prefix = "/api/v1/opds/";
        if (!path.StartsWith(prefix, Ordinal)) return "";
        var slash = path.IndexOf('/', prefix.Length);
        return slash < 0 ? "" : path[slash..];
    }

    ContentResult Feed(OpdsFeed feed) => new() { Content = OpdsXml.Render(feed), ContentType = OpdsXml.ContentTypeFor(feed.Kind), StatusCode = StatusCodes.Status200OK };
    [HttpGet("")]
    public async Task<IActionResult> Root(string token, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is null ? NotFound() : Feed(catalog.Root(Context(token)));
    [HttpGet("series")]
    public async Task<IActionResult> SeriesList(string token, int page = 0, CancellationToken ct = default) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.SeriesFeedAsync(Context(token), Max(0, page), ct));
    [HttpGet("series/{seriesId:int}")]
    public async Task<IActionResult> SeriesChapters(string token, int seriesId, int page = 0, CancellationToken ct = default) {
        if (await AuthorizeAsync(token, ct) is null) return NotFound();
        var feed = await catalog.ChaptersFeedAsync(Context(token), seriesId, Max(0, page), ct);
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
            Content = OpdsXml.RenderOpenSearch("Maki", Localizer.Get("opds.search.description"), $"{Context(token).Base}/search?q={{searchTerms}}"),
            ContentType = OpdsXml.OpenSearchType, StatusCode = StatusCodes.Status200OK};
    }

    [HttpGet("search")]
    public async Task<IActionResult> Search(string token, string? q, int page = 0, CancellationToken ct = default) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.SearchFeedAsync(Context(token), q ?? "", Max(0, page), ct));
    [HttpGet("chapter/{chapterId:int}/file")]
    public async Task<IActionResult> Download(string token, int chapterId, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is null) return NotFound();
        if (!await db.Chapters.Active().AnyAsync(c => c.Id == chapterId, ct) ||
            await reader.SliceAsync(chapterId, ct) is not { } slice)
            return NotFound();
        var name = SanitizeFileName($"{slice.Series.Title} - {ChapterLabel.For(slice.Chapter)}{Path.GetExtension(slice.ArchivePath)}");

        try { await koreaderDocuments.RecordServedAsync(slice.ChapterFileId, slice.ArchivePath, name, ct); } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning(e, "Recording KOReader document ids for chapter {ChapterId} failed", chapterId);
        }
        return PhysicalFile(slice.ArchivePath, OpdsXml.MimeType(slice.ArchivePath), name, enableRangeProcessing: true);
    }

    [HttpGet("chapter/{chapterId:int}/page/{page:int}")]
    public async Task<IActionResult> Page(string token, int chapterId, int page, CancellationToken ct) {
        if (await AuthorizeAsync(token, ct) is not { } settings) return NotFound();
        if (await ActiveSliceAsync(chapterId, ct) is not (var slice, _) || page < 0 || page >= slice.PageCount) return NotFound();

        if (settings.TrackProgress)
            progressWriter.Enqueue(settings.UserId, settings.AllRootFolders, slice.ChapterId, page, slice.PageCount);
        var entry = slice.Pages[slice.StartPage + page];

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

        Response.Headers.CacheControl = Request.Query["v"] == version ? "private, max-age=31536000, immutable" : "private, no-cache";
        return PhysicalFile(cached, "image/jpeg", lastModified: null, entityTag: etag, enableRangeProcessing: false);
    }

    async Task<(ReaderService.PageSlice Slice, int SeriesId)?> ActiveSliceAsync(int chapterId, CancellationToken ct) {
        var seriesId = await db.Chapters.Active().Where(c => c.Id == chapterId).Select(c => (int?)c.SeriesId).FirstOrDefaultAsync(ct);
        if (seriesId is null || await reader.PageSliceAsync(chapterId, ct) is not { } slice) return null;
        return (slice, seriesId.Value);
    }

    OpdsContext Context(string token) => new(Request.PathBase.Value ?? "", token);
    static string SanitizeFileName(string name) =>
        string.Concat(name.Select(c => InvalidFileNameChars.Contains(c) ? '_' : c));
}
