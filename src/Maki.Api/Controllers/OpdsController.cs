using Maki.Api.Localization;
using Microsoft.AspNetCore.Authorization;
using Maki.Api.Auth;
using Maki.Api.Services;
using Maki.Core.Images;
using Maki.Core.Opds;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

/// <summary>
/// Serves the library as an OPDS 1.2 catalogue so reading apps — Panels, Chunky, KOReader, the
/// Mihon/Tachiyomi OPDS extensions — can read straight from Maki with no Kavita in between.
/// <para>
/// <b>Authentication is the token in the path</b>, not the instance API key and not a header.
/// Reading apps overwhelmingly accept a single feed URL and nothing else, and the API key would
/// hand whichever app it is pasted into the entire management API; <c>opds.token</c> is separate
/// and rotatable on its own. <c>ApiKeyMiddleware</c> therefore carves this prefix out, and every
/// action below re-checks the token itself — the carve-out is not an open door.
/// </para>
/// <para>
/// Everything answers <b>404</b> rather than 401 when OPDS is disabled or the token is wrong: a
/// disabled catalogue should not confirm that it exists, and a wrong token should not distinguish
/// itself from a wrong path.
/// </para>
/// <para>
/// A path-borne secret is also a secret that lands in request logs, so <c>Program.cs</c> drops
/// this prefix out of Serilog's request logging and the redaction below is the only thing that
/// writes an OPDS URL to a log.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/opds/{token}")]
// Authenticated by the token in the route, checked by this controller on every action, because a
// reading app takes one feed URL and cannot be told to send a header or hold a cookie. This is a
// handover to a different mechanism, not a hole: the token resolves to a specific user's API key row,
// and a wrong or revoked one answers 404 — never 401, which would confirm the catalogue exists.
[AllowAnonymous]
public class OpdsController(
    OpdsCatalogService catalog,
    OpdsAccessService access,
    ReaderService reader,
    ReaderThumbnailCache thumbnails,
    OpdsProgressWriter progressWriter,
    KoreaderDocumentIndexer koreaderDocuments,
    Maki.Data.MakiDbContext db,
    Maki.Api.Configuration.AppPaths paths,
    ILocalizer localizer,
    ILogger<OpdsController> logger) : ControllerBase
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Resolves the token in the path to the user it belongs to, or logs a redacted rejection and
    /// returns null. Callers turn a null into a 404.
    /// </summary>
    private async Task<OpdsAccess?> AuthorizeAsync(string token, CancellationToken ct)
    {
        var resolved = await access.ResolveAsync(token, ct);
        if (resolved is not null)
        {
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
        logger.LogWarning("OPDS request rejected: {Method} /api/v1/opds/<token>{Rest}",
            Request.Method,
            RemainderAfterToken());

        return null;
    }

    /// <summary>
    /// Series artwork, under the token.
    /// <para>
    /// Reading apps render a feed with thumbnails and hold exactly one credential — the feed URL — so
    /// covers have to be reachable with it. They used to come off <c>/api/v1/mediacover</c>, which was
    /// anonymous; now that it requires a session, this is where a reader gets them.
    /// </para>
    /// <para>
    /// The series is resolved through EF first, exactly as <c>MediaCoverController</c> does. The path
    /// is built from a caller-supplied id, so without a query the <c>Series</c> root-folder filter —
    /// which <see cref="AuthorizeAsync"/> just narrowed the scope for — never runs, and a token whose
    /// owner holds one root folder could walk every cover on the instance. A series the caller cannot
    /// see answers 404 rather than 403, so the endpoint does not confirm which ids exist.
    /// </para>
    /// </summary>
    [HttpGet("cover/{seriesId:int}")]
    public async Task<IActionResult> Cover(string token, int seriesId, CancellationToken ct)
    {
        if (await AuthorizeAsync(token, ct) is null)
        {
            return NotFound();
        }

        if (!await db.Series.Active().AnyAsync(s => s.Id == seriesId, ct))
        {
            return NotFound();
        }

        var path = Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover.jpg");
        if (!System.IO.File.Exists(path))
        {
            return NotFound();
        }

        // No `?v=` cache-buster on this URL, so no `immutable`: a shorter max-age plus ETag/Last-Modified lets a revalidating client pick up a replaced cover, and private matches the token's per-user scope.
        var info = new System.IO.FileInfo(path);
        var etag = new EntityTagHeaderValue($"\"{seriesId}-{info.Length}-{info.LastWriteTimeUtc.Ticks}\"");
        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, "image/jpeg", lastModified: info.LastWriteTimeUtc, entityTag: etag);
    }

    /// <summary>The request path with the token segment removed, safe to log.</summary>
    private string RemainderAfterToken()
    {
        var path = Request.Path.Value ?? string.Empty;
        const string prefix = "/api/v1/opds/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var slash = path.IndexOf('/', prefix.Length);
        return slash < 0 ? string.Empty : path[slash..];
    }

    private ContentResult Feed(OpdsFeed feed) => new()
    {
        Content = OpdsXml.Render(feed),
        ContentType = OpdsXml.ContentTypeFor(feed.Kind),
        StatusCode = StatusCodes.Status200OK,
    };

    [HttpGet("")]
    public async Task<IActionResult> Root(string token, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(catalog.Root(Context(token)));

    [HttpGet("series")]
    public async Task<IActionResult> SeriesList(string token, [FromQuery] int page = 0,
        CancellationToken ct = default) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.SeriesFeedAsync(Context(token), Math.Max(0, page), ct));

    [HttpGet("series/{seriesId:int}")]
    public async Task<IActionResult> SeriesChapters(string token, int seriesId, [FromQuery] int page = 0,
        CancellationToken ct = default)
    {
        if (await AuthorizeAsync(token, ct) is null)
        {
            return NotFound();
        }

        var feed = await catalog.ChaptersFeedAsync(Context(token), seriesId, Math.Max(0, page), ct);
        return feed is null ? NotFound() : Feed(feed);
    }

    [HttpGet("recent")]
    public async Task<IActionResult> Recent(string token, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.RecentFeedAsync(Context(token), ct));

    [HttpGet("on-deck")]
    public async Task<IActionResult> OnDeck(string token, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.OnDeckFeedAsync(Context(token), ct));

    /// <summary>
    /// The OpenSearch description the root feed's <c>rel="search"</c> link points at. Readers fetch
    /// this to learn the query template; without it their search box stays greyed out.
    /// </summary>
    [HttpGet("search.xml")]
    public async Task<IActionResult> SearchDescription(string token, CancellationToken ct)
    {
        if (await AuthorizeAsync(token, ct) is null)
        {
            return NotFound();
        }

        return new ContentResult
        {
            Content = OpdsXml.RenderOpenSearch(
                "Maki",
                localizer.Get("opds.search.description"),
                $"{Context(token).Base}/search?q={{searchTerms}}"),
            ContentType = OpdsXml.OpenSearchType,
            StatusCode = StatusCodes.Status200OK,
        };
    }

    [HttpGet("search")]
    public async Task<IActionResult> Search(string token, [FromQuery] string? q, [FromQuery] int page = 0,
        CancellationToken ct = default) =>
        await AuthorizeAsync(token, ct) is null
            ? NotFound()
            : Feed(await catalog.SearchFeedAsync(Context(token), q ?? string.Empty, Math.Max(0, page), ct));

    /// <summary>
    /// The chapter's CBZ, for readers that download rather than stream.
    /// <para>
    /// When a volume archive backs several chapters this serves the <em>whole</em> archive, not the
    /// chapter's slice of it. Re-zipping a slice per request would be the alternative, and handing
    /// over a superset is both cheaper and recoverable — the reader shows extra pages rather than
    /// silently missing some, which is the same trade <c>ReaderService.SliceBounds</c> makes.
    /// </para>
    /// <para>
    /// HEAD answers with the headers alone: KOReader asks for the name that way when "Use server
    /// filenames" is on, and calls every file "file" without it.
    /// </para>
    /// </summary>
    [HttpGet("chapter/{chapterId:int}/file")]
    [HttpHead("chapter/{chapterId:int}/file")]
    public async Task<IActionResult> Download(string token, int chapterId, CancellationToken ct)
    {
        if (await AuthorizeAsync(token, ct) is null)
        {
            return NotFound();
        }

        if (!await db.Chapters.Active().AnyAsync(c => c.Id == chapterId, ct) ||
            await reader.SliceAsync(chapterId, ct) is not { } slice)
        {
            return NotFound();
        }

        var name = SanitizeFileName(
            $"{slice.Series.Title} - {ChapterLabel.For(slice.Chapter)}{Path.GetExtension(slice.ArchivePath)}");

        var disposition = Disposition(name, chapterId);

        if (!HttpMethods.IsHead(Request.Method))
        {
            // So KOReader's progress sync can name this file by the bytes it is about to receive.
            try
            {
                await koreaderDocuments.RecordServedAsync(slice.ChapterFileId, slice.ArchivePath,
                    [name, HeaderUtilities.RemoveQuotes(disposition.FileName).ToString()], ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Recording KOReader document ids for chapter {ChapterId} failed", chapterId);
            }
        }

        Response.Headers.ContentDisposition = disposition.ToString();
        return PhysicalFile(
            slice.ArchivePath, OpdsXml.MimeType(slice.ArchivePath), enableRangeProcessing: true);
    }

    /// <summary>
    /// One page, for OPDS-PSE streaming. <paramref name="page"/> is zero-based and relative to the
    /// chapter's slice, matching both the PSE spec and the built-in reader's own page endpoint.
    /// <para>
    /// Fetching a page also records reading progress (unless <c>opds.trackprogress</c> is off),
    /// through the same <see cref="ReaderService.SaveProgressAsync"/> every other reader path uses
    /// — which is what makes an OPDS read show up in the library, in Rewind and at the trackers.
    /// PSE has no write-back call, so the page fetch is the only signal there is. The write itself
    /// happens in <see cref="OpdsProgressWriter"/>, after the bytes are on their way.
    /// </para>
    /// </summary>
    [HttpGet("chapter/{chapterId:int}/page/{page:int}")]
    public async Task<IActionResult> Page(string token, int chapterId, int page, CancellationToken ct)
    {
        if (await AuthorizeAsync(token, ct) is not { } settings)
        {
            return NotFound();
        }

        if (await ActiveSliceAsync(chapterId, ct) is not (var slice, _) || page < 0 || page >= slice.PageCount)
        {
            return NotFound();
        }

        // Deliberately before the 304 below, not after: a reader holding the page in its own cache
        // still revalidates, and that revalidation is the only evidence Maki gets that the page is
        // being looked at. Recording after the early return would make a resumed chapter stop
        // reporting progress exactly where the reader already has pages in hand.
        if (settings.TrackProgress)
        {
            progressWriter.Enqueue(settings.UserId, settings.AllRootFolders, slice.ChapterId, page, slice.PageCount);
        }

        return await PageAsync(slice, page, ct);
    }

    /// <summary>
    /// The first page at full size, for the feed's <c>image</c> link. Not <c>page/0</c>, because that
    /// counts as reading; this records nothing.
    /// </summary>
    [HttpGet("chapter/{chapterId:int}/cover")]
    public async Task<IActionResult> ChapterCover(string token, int chapterId, CancellationToken ct) =>
        await AuthorizeAsync(token, ct) is not null && await ActiveSliceAsync(chapterId, ct) is (var slice, _) && slice.PageCount > 0
            ? await PageAsync(slice, 0, ct)
            : NotFound();

    private async Task<IActionResult> PageAsync(ReaderService.PageSlice slice, int page, CancellationToken ct)
    {
        var entry = slice.Pages[slice.StartPage + page];
        // OPDS readers (KOReader, Panels, Chunky) mostly cannot decode JPEG XL or AVIF and never say, so the
        // first always goes out as WebP and the second as JPEG.
        var jpegXl = JpegXlPages.IsJpegXl(entry);
        var avif = CbzReader.ContentType(entry) == "image/avif";
        var etag = new EntityTagHeaderValue(
            $"\"{slice.ChapterFileId}-{slice.ArchiveVersion}{ReaderPageOrder.Tag(slice.Pages)}-{slice.StartPage + page}{(avif ? "-jpeg" : JpegXlPages.Representation(entry, false).ETagSuffix)}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        if (ComicFile.IsPdf(slice.ArchivePath))
        {
            var rendered = await ReaderPageCache.GetOrRenderFullPageAsync(paths, slice, slice.StartPage + page, entry, ct);
            if (rendered is null)
            {
                return NotFound();
            }

            Response.Headers.CacheControl = "private, no-cache";
            return PhysicalFile(rendered, CbzReader.ContentType(entry), lastModified: null, entityTag: etag, enableRangeProcessing: false);
        }

        var stream = await reader.OpenPageAsync(slice, entry, ct);
        if (stream is null)
        {
            return NotFound();
        }

        // Revalidated rather than immutable: the page URL stays the same across a re-download, so
        // only the ETag can tell a reader its cached copy is stale. The 304 above keeps that cheap.
        Response.Headers.CacheControl = "private, no-cache";

        if (jpegXl)
        {
            var transcoded = await JpegXlPages.TranscodeAsync(stream, ct);
            return transcoded.Stored is { } stored
                ? File(stored, transcoded.ContentType, lastModified: null, entityTag: etag)
                : File(transcoded.Bytes!, transcoded.ContentType, lastModified: null, entityTag: etag);
        }

        if (avif)
        {
            return await PageTranscoder.AsAsync(stream, TranscodeFormat.Jpeg, ct) switch
            {
                { AsIs: { } same } converted => File(same, converted.ContentType, lastModified: null, entityTag: etag),
                { Converted: { } bytes } converted => File(bytes, converted.ContentType, lastModified: null, entityTag: etag),
                _ => NotFound(),
            };
        }

        return File(stream, CbzReader.ContentType(entry), lastModified: null, entityTag: etag);
    }

    /// <summary>
    /// The chapter's own thumbnail for the feed: its first page, as the same 200px JPEG the native
    /// reader's strip uses, out of the same disk cache. Chapter entries point their
    /// <c>image/thumbnail</c> link here rather than at <c>page/0</c>, because a page fetch is
    /// the progress signal and a reader rendering its chapter grid would otherwise mark every
    /// chapter it shows as started. This records nothing. A first page that cannot be rendered
    /// falls back to the series cover, which is what chapter entries showed before.
    /// </summary>
    [HttpGet("chapter/{chapterId:int}/thumbnail")]
    public async Task<IActionResult> Thumbnail(string token, int chapterId, CancellationToken ct)
    {
        if (await AuthorizeAsync(token, ct) is null || await ActiveSliceAsync(chapterId, ct) is not (var slice, var seriesId))
        {
            return NotFound();
        }

        var version = OpdsContext.ThumbnailVersion(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage);
        var etag = new EntityTagHeaderValue($"\"{version}{ReaderPageOrder.Tag(slice.Pages)}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        if (await thumbnails.GetOrRenderAsync(slice, 0, ct) is not { } cached)
        {
            return LocalRedirect(Context(token).Cover(seriesId));
        }

        // Immutable only when the URL carries the current version; an old feed's link revalidates.
        Response.Headers.CacheControl = Request.Query["v"] == version
            ? "private, max-age=31536000, immutable"
            : "private, no-cache";
        return PhysicalFile(cached, "image/jpeg", lastModified: null, entityTag: etag, enableRangeProcessing: false);
    }

    /// <summary>The slice of an active chapter, with its series, or null when either is missing.</summary>
    private async Task<(ReaderService.PageSlice Slice, int SeriesId)?> ActiveSliceAsync(int chapterId, CancellationToken ct)
    {
        var seriesId = await db.Chapters.Active()
            .Where(c => c.Id == chapterId)
            .Select(c => (int?)c.SeriesId)
            .FirstOrDefaultAsync(ct);
        if (seriesId is null || await reader.PageSliceAsync(chapterId, ct) is not { } slice)
        {
            return null;
        }

        return (slice, seriesId.Value);
    }

    private OpdsContext Context(string token) => new(Request.PathBase.Value ?? string.Empty, token);

    /// <summary>
    /// A quote or backslash goes on every system: it would be escaped in the header, and KOReader ends
    /// the name there.
    /// </summary>
    private static string SanitizeFileName(string name) =>
        string.Concat(name.Select(c => c is '"' or '\\' || InvalidFileNameChars.Contains(c) ? '_' : c));

    /// <summary>
    /// KOReader reads only the plain <c>filename=</c>, which cannot carry a letter outside ASCII. A
    /// Japanese title would be nothing but underscores there and match the next one, so a name that
    /// lost letters gets the chapter's id.
    /// </summary>
    internal static ContentDispositionHeaderValue Disposition(string name, int chapterId)
    {
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(name);
        var plain = HeaderUtilities.RemoveQuotes(disposition.FileName).ToString();
        if (plain != name)
        {
            disposition.FileName = $"{Path.GetFileNameWithoutExtension(plain)} [{chapterId}]{Path.GetExtension(plain)}";
        }

        return disposition;
    }
}
