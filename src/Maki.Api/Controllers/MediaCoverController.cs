using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/mediacover")]
public class MediaCoverController(
    AppPaths paths, MakiDbContext db, CoverService covers, SeriesMetadataChangeLog changeLog, ICurrentUser currentUser,
    ILocalizer localizer, KavitaScanService kavitaScans, ILogger<MediaCoverController> logger) : ControllerBase {
    internal const long CoverUploadLimit = 10 * 1024 * 1024;
    internal const int MaxCoverDimension = 8000;
    private const long FormOverhead = 64 * 1024;
    [HttpGet("{seriesId:int}/cover.jpg")]
    public async Task<IActionResult> Cover(int seriesId, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        var path = Path.Combine(paths.MediaCoverDir, seriesId.ToString(), "cover.jpg");
        if (!System.IO.File.Exists(path)) return NotFound();
        return await ServePosterAsync(path, "image/jpeg", AcceptsWebp(Request) ? () => covers.EnsureWebpCoverAsync(seriesId, ct) : null);
    }

    [HttpGet("{seriesId:int}/cover-sm.jpg")]
    public async Task<IActionResult> SmallCover(int seriesId, CancellationToken ct) {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) return NotFound();
        if (AcceptsWebp(Request) && await covers.EnsureSmallWebpCoverAsync(seriesId, ct) is { } webp)
            return ServePosterFile(webp, "image/webp", varyAccept: true);
        if (await covers.EnsureSmallCoverAsync(seriesId, ct) is not { } path) return NotFound();
        return ServePosterFile(path, "image/jpeg", varyAccept: true);
    }

    internal static bool AcceptsWebp(HttpRequest request) =>
        request.Headers.Accept.Any(v => v is not null && v.Contains("image/webp", StringComparison.OrdinalIgnoreCase));
    private async Task<IActionResult> ServePosterAsync(string jpegPath, string jpegType, Func<Task<string?>>? ensureWebp) {
        if (ensureWebp is not null && await ensureWebp() is { } webp)
            return ServePosterFile(webp, "image/webp", varyAccept: true);
        return ServePosterFile(jpegPath, jpegType, varyAccept: true);
    }

    private IActionResult ServePosterFile(string path, string contentType, bool varyAccept) {
        if (varyAccept) Response.Headers.Append(HeaderNames.Vary, HeaderNames.Accept);
        // Immutable and private: CoverUrlFor's ?v= cache-buster changes whenever the cover is rewritten, and private keeps a shared proxy cache from serving it to a user without access to this series.
        Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        var info = new FileInfo(path);
        var etag = new EntityTagHeaderValue($"\"{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}\"");
        return PhysicalFile(path, contentType, info.LastWriteTimeUtc, etag);
    }

    [Authorize(Policy = Policies.EditMetadata)]
    [HttpPost("{seriesId:int}/cover")]
    [RequestSizeLimit(CoverUploadLimit + FormOverhead)]
    [RequestFormLimits(MultipartBodyLengthLimit = CoverUploadLimit + FormOverhead)]
    public async Task<IActionResult> Upload(int seriesId, IFormFile? file, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return NotFound();
        if (file is null || file.Length == 0) return this.Fail(localizer, "error.metadata.coverMissing");
        if (file.Length > CoverUploadLimit)
            return this.Fail(localizer, "error.metadata.coverTooLarge", new { megabytes = CoverUploadLimit / (1024 * 1024) });
        byte[] bytes;
        await using (var upload = file.OpenReadStream())
            bytes = await PooledStreams.ReadAllBytesAsync(upload, "cover-upload", ct);
        using (var probe = new MemoryStream(bytes, writable: false))
            if (!IsAcceptableImage(probe))
                return this.Fail(localizer, "error.metadata.coverInvalid", new { pixels = MaxCoverDimension });
        return await StoreAsync(series, bytes, ct);
    }

    public record PageCoverRequest(int ChapterId, int Page);
    public record SourceCoverRequest(int MappingId);
    public record UrlCoverRequest(string? Url);
    [HttpGet("{seriesId:int}/cover/chapter/{chapterId:int}/pages")]
    public async Task<IActionResult> ChapterPages(int seriesId, int chapterId, [FromServices] ReaderService reader, CancellationToken ct) {
        if (!await db.Chapters.AnyAsync(c => c.Id == chapterId && c.SeriesId == seriesId, ct) ||
            await reader.PageSliceAsync(chapterId, ct) is not { } slice)
            return NotFound();
        return Ok(new { pageCount = slice.PageCount });
    }

    [Authorize(Policy = Policies.EditMetadata), HttpPost("{seriesId:int}/cover/from-page")]
    public async Task<IActionResult> FromPage(
        int seriesId, [FromBody] PageCoverRequest request, [FromServices] ReaderService reader,
        [FromServices] ReaderArchiveCache archives, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null ||
            !await db.Chapters.AnyAsync(c => c.Id == request.ChapterId && c.SeriesId == seriesId, ct) ||
            await reader.PageSliceAsync(request.ChapterId, ct) is not { } slice ||
            request.Page < 0 || request.Page >= slice.PageCount)
            return NotFound();
        var bytes = await ReaderPageCache.ReadPageBytesAsync(paths, archives, slice, slice.StartPage + request.Page, ct);
        if (bytes is null) return NotFound();
        if (!IsAcceptableImage(bytes, allowAvif: true))
            return this.Fail(localizer, "error.metadata.coverInvalid", new { pixels = MaxCoverDimension });
        return await StoreAsync(series, bytes, ct);
    }

    [Authorize(Policy = Policies.EditMetadata), HttpPost("{seriesId:int}/cover/from-source")]
    public async Task<IActionResult> FromSource(
        int seriesId, [FromBody] SourceCoverRequest request, [FromServices] SourceRegistry sources,
        [FromServices] SourceAvailability availability, [FromServices] CoverFetcher fetcher,
        [FromServices] ISourceProxyResolver proxies, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        var mapping = await db.SourceMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == request.MappingId && m.SeriesId == seriesId, ct);
        if (series is null || mapping is null || !mapping.Enabled ||
            !await availability.IsEnabledAsync(mapping.SourceName, ct) || sources.Find(mapping.SourceName) is not { } source)
            return NotFound();
        // A Suwayomi source's own host is the admin's LAN server; its thumbnails have their own relay.
        if (source is SuwayomiSource) return this.Fail(localizer, "error.search.hostNotServed");
        string? coverUrl;
        ProxyRoute route;
        try {
            coverUrl = (await source.GetSeriesAsync(mapping.SourceSeriesId, ct)).CoverUrl;
            route = await proxies.ResolveAsync(source.Name, ct);
        } catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
            logger.LogWarning(ex, "Could not read the series page of {Source} for series {SeriesId}", source.Name, seriesId);
            return this.BadGateway(localizer, "error.search.coverUnavailable");
        }
        if (coverUrl is null || !Uri.TryCreate(coverUrl, UriKind.Absolute, out var target))
            return this.BadGateway(localizer, "error.search.coverUnavailable");
        var result = await fetcher.FetchAsync(target, hop => CoverHostPolicy.Allows(source, hop), (int)CoverUploadLimit, new Uri($"{source.BaseUrl}/"), ct, route);
        switch (result.Outcome) {
            case CoverFetcher.Outcome.Refused: return this.Fail(localizer, "error.search.hostNotServed");
            case CoverFetcher.Outcome.Failed or CoverFetcher.Outcome.TooLarge:
                return this.BadGateway(localizer, "error.search.coverUnavailable");
        }
        if (!IsAcceptableImage(result.Bytes!, allowAvif: true)) return this.BadGateway(localizer, "error.search.notAnImage");
        return await StoreAsync(series, result.Bytes!, ct);
    }

    [Authorize(Policy = Policies.Admin), HttpPost("{seriesId:int}/cover/from-url")]
    public async Task<IActionResult> FromUrl(int seriesId, [FromBody] UrlCoverRequest request, [FromServices] CoverFetcher fetcher, CancellationToken ct) {
        var series = await db.Series.Include(s => s.RootFolder).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return NotFound();
        if (!Uri.TryCreate(request.Url?.Trim(), UriKind.Absolute, out var target) || !CoverFetcher.IsWebAddress(target))
            return this.Fail(localizer, "error.search.invalidUrl");
        var result = await fetcher.FetchAsync(target, CoverFetcher.IsWebAddress, (int)CoverUploadLimit, null, ct);
        switch (result.Outcome) {
            case CoverFetcher.Outcome.TooLarge:
                return this.Fail(localizer, "error.metadata.coverTooLarge", new { megabytes = CoverUploadLimit / (1024 * 1024) });
            case CoverFetcher.Outcome.Refused or CoverFetcher.Outcome.Failed:
                return this.Fail(localizer, "error.metadata.coverFetchFailed",
                    new { url = target.GetLeftPart(UriPartial.Path), reason = result.Reason, status = result.Status ?? 0 });
        }
        if (!IsAcceptableImage(result.Bytes!))
            return this.Fail(localizer, "error.metadata.coverInvalid", new { pixels = MaxCoverDimension });
        return await StoreAsync(series, result.Bytes!, ct);
    }

    private async Task<IActionResult> StoreAsync(Series series, byte[] bytes, CancellationToken ct) {
        try {
            await using var content = new MemoryStream(bytes, writable: false);
            series.CoverPath = await covers.StoreUploadedCoverAsync(series.Id, content, ct);
        } catch (NetVips.VipsException ex) {
            logger.LogInformation(ex, "Rejected a chosen cover for series {SeriesId}", series.Id);
            return this.Fail(localizer, "error.metadata.coverInvalid", new { pixels = MaxCoverDimension });
        }
        changeLog.RecordReplaced(series, SeriesMetadataField.Cover, currentUser.UserId);
        await using (var transaction = await db.Database.BeginTransactionAsync(ct)) {
            await db.SaveChangesAsync(ct);
            await SeriesMetadataLocks.ApplyAsync(db, series, SeriesMetadataField.Cover, SeriesMetadataField.None, ct);
            await transaction.CommitAsync(ct);
        }
        await covers.WriteLibraryCoverAsync(series, ct);
        if (series.RootFolder is { } rootFolder)
            kavitaScans.QueuePush(Path.Combine(rootFolder.Path, series.FolderName), series.Id);
        return Ok(
        new { coverUrl = SeriesDto.CoverUrlFor(series.Id, series.CoverPath, series.LastMetadataRefresh), lockedFields = SeriesDto.LockedFieldNames(series.LockedFields)});
    }

    internal static bool IsAcceptableImage(MemoryStream buffer) => IsAcceptableImage(buffer.ToArray());
    internal static bool IsAcceptableImage(byte[] bytes, bool allowAvif = false) {
        var mediaType = ImageValidator.SniffMediaType(bytes.AsSpan(0, Math.Min(bytes.Length, 32))) ??
                        (allowAvif && JpegXl.HasSignature(bytes) ? "image/jxl" : null);
        if (mediaType is null || (mediaType == "image/avif" && !allowAvif)) return false;
        return ImageCodec.TryIdentify(bytes) is { } info && info.Width is > 0 and <= MaxCoverDimension && info.Height is > 0 and <= MaxCoverDimension;
    }
}
