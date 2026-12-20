using Maki.Api.Komga;
using Microsoft.AspNetCore.DataProtection;
namespace Maki.Api.Tests;
public sealed class KomgaControllerTests : IDisposable {
    private const int Pages = 4;
    private readonly TestDb _db = new();
    private readonly ReadingProgressGate _gate = new();
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();
    private readonly TempDir _root = new();
    private readonly string _configDir;
    private readonly AppPaths _paths;
    public KomgaControllerTests() { _configDir = Combine(_root, "config"); _paths = new AppPaths(_configDir); }
    public void Dispose() {
        _db.Dispose();
        _root.Dispose();}
    [Fact] public async Task The_opds_token_opens_the_api_as_an_api_key_header() { var (_, token) = SeedReader(); var http = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = token); NotNull(await Authenticator().AuthenticateAsync(http, default)); Contains(KomgaAuthenticator.CookieName, http.Response.Headers.SetCookie.ToString()); }
    [Fact] public async Task The_opds_token_opens_the_api_as_a_basic_password() {
        var (_, token) = SeedReader();
        var http = Request(r => r.Headers.Authorization = "Basic " + Convert.ToBase64String(UTF8.GetBytes($"anyone:{token}")));
        NotNull(await Authenticator().AuthenticateAsync(http, default));
    }
    [Fact] public async Task The_session_cookie_authenticates_reads_and_puts_but_never_a_post() {
        var (_, token) = SeedReader();
        var first = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = token);
        await Authenticator().AuthenticateAsync(first, default);
        var cookie = first.Response.Headers.SetCookie.ToString().Split(';')[0];
        NotNull(await Authenticator().AuthenticateAsync(Request(r => r.Headers.Cookie = cookie), default));
        NotNull(await Authenticator().AuthenticateAsync(Request(r => { r.Method = "PUT"; r.Headers.Cookie = cookie; }), default));
        Null(await Authenticator().AuthenticateAsync(Request(r => { r.Method = "POST"; r.Headers.Cookie = cookie; }), default));
    }
    [Fact] public void Only_the_list_searches_let_the_cookie_authenticate_a_post() { var marked = typeof(KomgaController).GetMethods().Where(m => m.GetCustomAttributes(typeof(KomgaReadOnlyPostAttribute), false).Length > 0).Select(m => m.Name).Order(); Equal(["BooksList", "SeriesList"], marked); }
    [Theory] [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Both_switches_have_to_be_on(bool opds, bool komga) { var (_, token) = SeedReader(opds, komga); var http = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = token); Null(await Authenticator().AuthenticateAsync(http, default)); }
    [Fact] public async Task A_full_api_key_does_not_open_it() { var (userId, _) = SeedReader(); var full = _db.SeedApiKey(userId); var http = Request(r => r.Headers[KomgaAuthenticator.ApiKeyHeader] = full); Null(await Authenticator().AuthenticateAsync(http, default)); }
    [Fact] public async Task Series_and_libraries_are_limited_to_the_granted_root_folders() {
        var granted = SeedSeries("Granted", 1m);
        var hidden = SeedSeries("Hidden", 1m);
        var (userId, _) = SeedReader(allRootFolders: false);
        _db.Do(db =>
{
db.UserRootFolders.Add(new UserRootFolder { UserId = userId, RootFolderId = RootFolderOf(granted.SeriesId) });
});
        var controller = Controller(userId, allRootFolders: false);
        var series = IsType<KomgaPage<KomgaSeries>>(Ok(await controller.Series(null, null, null, null, null, null, null, null, null)));
        Equal([granted.SeriesId.ToString()], series.Content.Select(s => s.Id));
        foreach (var sort in new[] { "lastModifiedDate,desc", "booksCount,asc", "createdDate,desc" }) { var sorted = IsType<KomgaPage<KomgaSeries>>(Ok(await controller.Series(null, null, null, null, null, null, null, null, [sort]))); Equal(1, sorted.TotalElements); }
        var libraries = IsType<List<KomgaLibrary>>(Ok(await controller.Libraries(default)));
        Equal([RootFolderOf(granted.SeriesId).ToString()], libraries.Select(l => l.Id));
        NotFoundRes(await controller.OneSeries(hidden.SeriesId.ToString(), default));
        NotFoundRes(await controller.Pages(hidden.Chapters[0].ToString(), default));
    }
    [Fact] public async Task An_archived_series_and_its_books_answer_404_everywhere() {
        var seeded = SeedSeries("Shelved", 1m, 2m);
        var kept = SeedSeries("Kept", 1m);
        var (userId, _) = SeedReader();
        _db.Do(db => db.Series.Single(s => s.Id == seeded.SeriesId).ArchivedAt = DateTime.UtcNow);
        var controller = Controller(userId);
        var series = seeded.SeriesId.ToString();
        var book = seeded.Chapters[0].ToString();
        NotFoundRes(await controller.OneSeries(series, default));
        NotFoundRes(await controller.SeriesThumbnail(series, default));
        NotFoundRes(await controller.SeriesBooks(series, null, null, unpaged: true));
        NotFoundRes(await controller.MarkSeriesRead(series, default));
        NotFoundRes(await controller.MarkSeriesUnread(series, default));
        NotFoundRes(await controller.TachiyomiProgressV2(series, default));
        NotFoundRes(await controller.SetTachiyomiProgressV2(series, new KomgaTachiyomiUpdateV2(1), default));
        NotFoundRes(await controller.Book(book, default));
        NotFoundRes(await controller.NextBook(book, default));
        NotFoundRes(await controller.PreviousBook(seeded.Chapters[1].ToString(), default));
        NotFoundRes(await controller.BookThumbnail(book, default));
        NotFoundRes(await controller.Download(book, default));
        NotFoundRes(await controller.Pages(book, default));
        NotFoundRes(await controller.Page(book, 1, null, default));
        NotFoundRes(await controller.SetBookProgress(book, new KomgaReadProgressUpdate(2, null), default));
        NotFoundRes(await controller.ClearBookProgress(book, default));
        Null(Progress(seeded.Chapters[0]));
        IsAssignableFrom<FileResult>(await controller.Page(kept.Chapters[0].ToString(), 1, null, default));
    }
    [Fact] public async Task On_deck_leaves_an_archived_series_out_of_its_total() {
        var shelved = SeedSeries("Shelved", 1m, 2m);
        var kept = SeedSeries("Kept", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        await controller.SetBookProgress(shelved.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);
        await controller.SetBookProgress(kept.Chapters[0].ToString(), new KomgaReadProgressUpdate(null, true), default);
        _db.Do(db => db.Series.Single(s => s.Id == shelved.SeriesId).ArchivedAt = DateTime.UtcNow);
        var deck = IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).OnDeck(unpaged: true)));
        Equal(1, deck.TotalElements);
        Equal(kept.Chapters[1].ToString(), Single(deck.Content).Id);
    }
    [Fact] public async Task A_page_number_far_past_the_end_is_an_empty_page() {
        var seeded = SeedSeries("Far", 1m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var series = IsType<KomgaPage<KomgaSeries>>(Ok(await controller.Series(null, null, null, null, null, null, null, null, null, page: 2_200_000, size: 1000)));
        var books = IsType<KomgaPage<KomgaBook>>(Ok(await controller.Books(null, null, null, null, page: 2_200_000, size: 1000)));
        var seriesBooks = IsType<KomgaPage<KomgaBook>>(Ok(await controller.SeriesBooks(seeded.SeriesId.ToString(), null, null, page: 2_200_000, size: 1000)));
        Empty(series.Content);
        Empty(books.Content);
        Empty(seriesBooks.Content);
    }
    [Fact] public async Task Books_unpaged_returns_unpaged_result_ignoring_size() {
        SeedSeries("Unpaged", 1m, 2m, 3m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var books = IsType<KomgaPage<KomgaBook>>(Ok(await controller.Books(null, null, null, null, page: 0, size: 1, unpaged: true)));
        var list = IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(null, null, page: 0, size: 1, unpaged: true)));
        var latest = IsType<KomgaPage<KomgaBook>>(Ok(await controller.LatestBooks(null, page: 0, size: 1, unpaged: true)));
        Equal(3, books.Content.Count);
        True(books.Pageable.Unpaged);
        Equal(3, list.Content.Count);
        True(list.Pageable.Unpaged);
        Equal(3, latest.Content.Count);
        True(latest.Pageable.Unpaged);
    }
    [Fact] public async Task The_list_api_filters_by_library_and_searches_with_escaped_terms() {
        var plain = SeedSeries("Gamma", 1m);
        var dashed = SeedSeries("Delta-X", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var search = Body($$$"""
            {"condition":{"allOf":[{"deleted":{"operator":"isFalse"}},
              {"anyOf":[{"libraryId":{"operator":"is","value":"{{{RootFolderOf(plain.SeriesId)}}}"}},
                        {"libraryId":{"operator":"is","value":"{{{RootFolderOf(dashed.SeriesId)}}}"}}]}]},
             "fullTextSearch":"delta\\-x"}
            """);
        var found = IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(search, ["relevance,asc"])));
        Equal([dashed.SeriesId.ToString()], found.Content.Select(s => s.Id));
        var oneLibrary = Body($$$"""
            {"condition":{"allOf":[{"anyOf":[{"libraryId":{"operator":"is","value":"{{{RootFolderOf(plain.SeriesId)}}}"}}]}]}}
            """);
        var series = IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(oneLibrary, null)));
        Equal([plain.SeriesId.ToString()], series.Content.Select(s => s.Id));
        var books = IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(oneLibrary, ["metadata.title,asc"])));
        Equal([plain.Chapters[0].ToString()], books.Content.Select(b => b.Id));
        var everything = IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(null, ["metadata.titleSort,asc"])));
        Equal(2, everything.TotalElements);
        var deleted = Body("""{"condition":{"deleted":{"operator":"isTrue"}}}""");
        Empty(IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(deleted, null))).Content);
    }
    [Fact] public async Task The_book_list_filters_by_series_and_all_of_needs_every_term() {
        var first = SeedSeries("Epsilon", 1m, 2m);
        var second = SeedSeries("Zeta", 1m);
        _db.Do(db =>
{
db.Series.Single(s => s.Id == first.SeriesId).Tags = ["Fantasy", "Adventure"]; db.Series.Single(s => s.Id == second.SeriesId).Tags = ["Fantasy"];
});
        var controller = Controller(SeedReader().UserId);
        var oneSeries = Body($$$"""
            {"condition":{"allOf":[{"seriesId":{"operator":"is","value":"{{{second.SeriesId}}}"}}]}}
            """);
        var books = IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(oneSeries, null)));
        Equal([second.Chapters[0].ToString()], books.Content.Select(b => b.Id));
        var unknown = Body("""{"condition":{"seriesId":{"operator":"is","value":"nope"}}}""");
        Empty(IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(unknown, null))).Content);
        var bothSeries = Body($$$"""
            {"condition":{"allOf":[{"seriesId":{"operator":"is","value":"{{{first.SeriesId}}}"}},
                                   {"seriesId":{"operator":"is","value":"{{{second.SeriesId}}}"}}]}}
            """);
        Empty(IsType<KomgaPage<KomgaBook>>(Ok(await controller.BooksList(bothSeries, null))).Content);
        var bothTags = Body("""
            {"condition":{"allOf":[{"tag":{"operator":"is","value":"Fantasy"}},{"tag":{"operator":"is","value":"Adventure"}}]}}
            """);
        var tagged = IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(bothTags, null)));
        Equal([first.SeriesId.ToString()], tagged.Content.Select(s => s.Id));
        var eitherTag = Body("""
            {"condition":{"anyOf":[{"tag":{"operator":"is","value":"Fantasy"}},{"tag":{"operator":"is","value":"Adventure"}}]}}
            """);
        Equal(2, IsType<KomgaPage<KomgaSeries>>(Ok(await controller.SeriesList(eitherTag, null))).TotalElements);
    }
    private static KomgaSearch Body(string json) => JsonSerializer.Deserialize<KomgaSearch>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    [Fact] public async Task Books_come_in_reading_order_with_their_number_and_page_count() {
        var seeded = SeedSeries("Ordered", 2m, 1m, 1.5m);
        var (userId, _) = SeedReader();
        var page = IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).SeriesBooks(seeded.SeriesId.ToString(), null, null, unpaged: true)));
        Equal([1d, 1.5d, 2d], page.Content.Select(b => b.Metadata.NumberSort));
        Equal([1, 2, 3], page.Content.Select(b => b.Number));
        All(page.Content, b => Equal(Pages, b.Media.PagesCount));
        True(page.Last);
    }
    [Fact] public async Task A_book_fetched_on_its_own_is_placed_as_in_its_series_list() {
        var seeded = SeedSeries("Placed", ["en", "es"], 3m, 1m, 2m, 2.5m);
        var other = SeedSeries("Other", 7m, 8m);
        var (userId, _) = SeedReader();
        var listed = IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).SeriesBooks(seeded.SeriesId.ToString(), null, null, unpaged: true))).Content;
        var latest = IsType<KomgaPage<KomgaBook>>(Ok(await Controller(userId).LatestBooks(null, unpaged: true))).Content;
        foreach (var book in listed) {
            var alone = IsType<KomgaBook>(Ok(await Controller(userId).Book(book.Id, default)));
            Equal((book.Number, book.Metadata.NumberSort, book.Name, book.Media.PagesCount), (alone.Number, alone.Metadata.NumberSort, alone.Name, alone.Media.PagesCount));
            var inLatest = Single(latest, b => b.Id == book.Id);
            Equal((book.Number, book.Metadata.NumberSort, book.Name), (inLatest.Number, inLatest.Metadata.NumberSort, inLatest.Name));
        }
        Equal(listed.Count + other.Chapters.Count, latest.Count);
    }
    [Fact] public async Task The_status_filter_pages_with_the_right_total() {
        var ended = Enumerable.Range(0, 3).Select(i => SeedSeries($"Ended {i}", 1m)).ToList();
        var ongoing = Enumerable.Range(0, 2).Select(i => SeedSeries($"Ongoing {i}", 1m)).ToList();
        _db.Do(db =>
{
foreach (var series in db.Series.Where(s => s.Title.StartsWith("Ended"))) { series.Status = SeriesStatus.Completed; }
});
        var (userId, _) = SeedReader();
        var first = IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(null, null, null, ["ended"], null, null, null, null, ["metadata.titleSort,asc"], page: 0, size: 2)));
        var second = IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(null, null, null, ["ENDED"], null, null, null, null, ["metadata.titleSort,asc"], page: 1, size: 2)));
        var withLibrary = IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(null, [RootFolderOf(ongoing[0].SeriesId).ToString()], null, ["ONGOING"], null, null, null, null, null)));
        Equal(3, first.TotalElements);
        Equal(ended.Select(e => e.SeriesId.ToString()), first.Content.Concat(second.Content).Select(s => s.Id));
        All(first.Content.Concat(second.Content), s => Equal("ENDED", s.Metadata.Status));
        Equal([ongoing[0].SeriesId.ToString()], withLibrary.Content.Select(s => s.Id));
    }
    [Fact] public async Task A_memory_filter_still_sends_each_series_summary() {
        var tagged = SeedSeries("Summarised", 1m);
        _db.Do(db =>
{
var series = db.Series.Single(s => s.Id == tagged.SeriesId); series.Overview = "What happens"; series.Tags = ["Drama"];
});
        var (userId, _) = SeedReader();
        var page = IsType<KomgaPage<KomgaSeries>>(Ok(await Controller(userId).Series(null, null, null, null, null, ["Drama"], null, null, null)));
        Equal("What happens", Single(page.Content).Metadata.Summary);
    }
    [Fact] public async Task Pages_are_one_based_and_fetching_one_records_nothing() {
        var seeded = SeedSeries("Paged", 1m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var chapter = seeded.Chapters[0].ToString();
        var pages = IsType<List<KomgaPageInfo>>(Ok(await controller.Pages(chapter, default)));
        Equal([1, 2, 3, 4], pages.Select(p => p.Number));
        IsAssignableFrom<FileResult>(await controller.Page(chapter, Pages, default));
        NotFoundRes(await controller.Page(chapter, 0, default));
        Null(Progress(seeded.Chapters[0]));
    }
    private static byte[] Avif() => Solid().HeifsaveBuffer(q: 60, compression: NetVips.Enums.ForeignHeifCompression.Av1);
    private static byte[] Webp() => Solid().WebpsaveBuffer(q: 80);
    private static NetVips.Image Solid() => (NetVips.Image.Black(64, 48, bands: 3) + new[] { 40.0, 120.0, 200.0 }).Cast(NetVips.Enums.BandFormat.Uchar);
    private static (int Width, int Height, ImageFormat? Format) Header(byte[] bytes) { var header = ImageCodec.Identify(bytes); return (header.Width, header.Height, header.Format); }
    [Fact] public async Task A_page_a_client_cannot_decode_is_converted_on_request() {
        var jpeg = new Raster(64, 48, bands: 3).EncodeJpeg(80);
        var seeded = SeedImageSeries("Converted", ("001.avif", Avif()), ("002.webp", Webp()), ("003.jpg", jpeg));
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var book = seeded.ChapterId.ToString();
        var pages = IsType<List<KomgaPageInfo>>(Ok(await controller.Pages(book, default)));
        Equal(["image/avif", "image/webp", "image/jpeg"], pages.Select(p => p.MediaType));
        var asIs = IsType<FileStreamResult>(await controller.Page(book, 1, null, default));
        Equal("image/avif", asIs.ContentType);
        var avifAsJpeg = IsType<FileContentResult>(await controller.Page(book, 1, "jpeg", default));
        Equal("image/jpeg", avifAsJpeg.ContentType);
        Equal((64, 48, ImageFormat.Jpeg), Header(avifAsJpeg.FileContents));
        EndsWith("-jpeg\"", avifAsJpeg.EntityTag!.Tag.ToString());
        var webpAsPng = IsType<FileContentResult>(await controller.Page(book, 2, "PNG", default));
        Equal("image/png", webpAsPng.ContentType);
        Equal((64, 48, ImageFormat.Png), Header(webpAsPng.FileContents));
        var jpegAsJpeg = IsType<FileStreamResult>(await controller.Page(book, 3, "jpeg", default));
        await using (var s = jpegAsJpeg.FileStream) { using var ms = new MemoryStream(); await s.CopyToAsync(ms); Equal(jpeg, ms.ToArray()); }
    }
    [Fact] public async Task Page_thumbnails_are_the_strip_thumbnails_not_the_pages() {
        var big = new Raster(1200, 1800, new Rgba(80, 40, 160), bands: 3).EncodeJpeg(90);
        var seeded = SeedImageSeries("Thumbs", ("001.jpg", big), ("002.png", new Raster(1000, 1500, bands: 3).EncodePng()));
        var (userId, _) = SeedReader();
        var book = seeded.ChapterId.ToString();
        foreach (var number in new[] { 1, 2 }) {
            var thumbnail = IsType<PhysicalFileResult>(await Controller(userId).PageThumbnail(book, number, default));
            Equal("image/jpeg", thumbnail.ContentType);
            Equal((200, 300, ImageFormat.Jpeg), Header(System.IO.File.ReadAllBytes(thumbnail.FileName)));
            EndsWith("-thumb\"", thumbnail.EntityTag!.Tag.ToString());
        }
        var cover = IsType<PhysicalFileResult>(await Controller(userId).BookThumbnail(book, default));
        Equal((200, 300, ImageFormat.Jpeg), Header(System.IO.File.ReadAllBytes(cover.FileName)));
        NotFoundRes(await Controller(userId).PageThumbnail(book, 3, default));
        var cached = Controller(userId);
        cached.HttpContext.Request.Headers.IfNoneMatch =
            IsType<PhysicalFileResult>(await Controller(userId).PageThumbnail(book, 1, default)).EntityTag!.Tag.ToString();
        Equal(StatusCodes.Status304NotModified, IsType<StatusCodeResult>(await cached.PageThumbnail(book, 1, default)).StatusCode);
    }
    [Fact] public async Task A_page_with_no_thumbnail_goes_out_as_it_is() {
        var bmp = new byte[] { 0x42, 0x4D, 1, 2, 3, 4 };
        var seeded = SeedImageSeries("Odd", ("001.bmp", bmp));
        var (userId, _) = SeedReader();
        var page = IsType<FileStreamResult>(await Controller(userId).PageThumbnail(seeded.ChapterId.ToString(), 1, default));
        using var copy = new MemoryStream();
        await page.FileStream.CopyToAsync(copy);
        Equal(bmp, copy.ToArray());
    }
    [Fact] public async Task A_jpeg_xl_page_is_listed_and_served_as_webp() {
        if (!JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1") { return; }
        var seeded = SeedImageSeries("Jxl", ("001.jxl", ReaderPageFormatTests.JxlPage(64, 48)));
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var book = seeded.ChapterId.ToString();
        Equal("image/webp", Single(IsType<List<KomgaPageInfo>>(Ok(await controller.Pages(book, default)))).MediaType);
        var page = IsType<FileContentResult>(await controller.Page(book, 1, null, default));
        Equal("image/webp", page.ContentType);
        Equal((64, 48, ImageFormat.Webp), Header(page.FileContents));
        EndsWith("-webp\"", page.EntityTag!.Tag.ToString());
        var jpeg = IsType<FileContentResult>(await controller.Page(book, 1, "jpeg", default));
        Equal((64, 48, ImageFormat.Jpeg), Header(jpeg.FileContents));
        EndsWith("-jpeg\"", jpeg.EntityTag!.Tag.ToString());
    }
    [Fact] public async Task An_unknown_conversion_is_refused_and_one_maki_cannot_decode_is_a_415() {
        var seeded = SeedSeries("Unconvertible", 1m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        var book = seeded.Chapters[0].ToString();
        IsType<BadRequestResult>(await controller.Page(book, 1, "gif", default));
        var refused = IsType<StatusCodeResult>(await controller.Page(book, 1, "png", default));
        Equal(StatusCodes.Status415UnsupportedMediaType, refused.StatusCode);
    }
    [Fact] public async Task A_book_progress_patch_is_saved_through_the_reader() {
        var seeded = SeedSeries("Patched", 1m, 2m);
        var (userId, _) = SeedReader();
        var controller = Controller(userId);
        await controller.SetBookProgress(seeded.Chapters[0].ToString(), new KomgaReadProgressUpdate(2, null), default);
        await controller.SetBookProgress(seeded.Chapters[1].ToString(), new KomgaReadProgressUpdate(null, true), default);
        Equal(1, Progress(seeded.Chapters[0])!.PageIndex);
        False(Progress(seeded.Chapters[0])!.Completed);
        True(Progress(seeded.Chapters[1])!.Completed);
        var book = IsType<KomgaBook>(Ok(await Controller(userId).Book(seeded.Chapters[0].ToString(), default)));
        Equal(2, book.ReadProgress!.Page);
        await Controller(userId).ClearBookProgress(seeded.Chapters[1].ToString(), default);
        False(Progress(seeded.Chapters[1])!.Completed);
    }
    [Fact] public async Task One_step_from_the_tracker_is_a_read_and_a_jump_is_a_silent_mark() {
        var seeded = SeedSeries("Tracked", 1m, 2m, 3m, 4m);
        var (userId, _) = SeedReader();
        await Controller(userId).SetTachiyomiProgressV2(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(1), default);
        True(Progress(seeded.Chapters[0])!.Completed);
        False(Progress(seeded.Chapters[0])!.BulkMarked);
        await Controller(userId).SetTachiyomiProgressV2(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdateV2(3), default);
        True(Progress(seeded.Chapters[2])!.Completed);
        True(Progress(seeded.Chapters[2])!.BulkMarked);
        Null(Progress(seeded.Chapters[3]));
        var progress = IsType<KomgaTachiyomiProgressV2>(Ok(await Controller(userId).TachiyomiProgressV2(seeded.SeriesId.ToString(), default)));
        Equal(3, progress.LastReadContinuousNumberSort);
        Equal(4, progress.MaxNumberSort);
        Equal(3, progress.BooksReadCount);
        Equal(1, progress.BooksUnreadCount);
    }
    [Fact] public async Task A_v1_tracker_update_counts_books_from_the_start() {
        var seeded = SeedSeries("Counted", 1m, 2m, 3m);
        var (userId, _) = SeedReader();
        await Controller(userId).SetTachiyomiProgress(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdate(2), default);
        True(Progress(seeded.Chapters[1])!.Completed);
        Null(Progress(seeded.Chapters[2]));
        var progress = IsType<KomgaTachiyomiProgress>(Ok(await Controller(userId).TachiyomiProgress(seeded.SeriesId.ToString(), default)));
        Equal(2, progress.LastReadContinuousIndex);
    }
    [Fact] public async Task The_tracker_counts_a_chapter_read_in_one_language_as_read() {
        var seeded = SeedSeries("Bilingual", ["en", "es"], 1m, 2m, 3m, 4m);
        var (userId, _) = SeedReader();
        await Controller(userId).SetTachiyomiProgress(seeded.SeriesId.ToString(), new KomgaTachiyomiUpdate(4), default);
        True(Progress(seeded.Chapters[3])!.Completed);
        var v1 = IsType<KomgaTachiyomiProgress>(Ok(await Controller(userId).TachiyomiProgress(seeded.SeriesId.ToString(), default)));
        Equal(4, v1.BooksCount);
        Equal(4, v1.BooksReadCount);
        Equal(4, v1.LastReadContinuousIndex);
    }
    private static object? Ok(IActionResult result) => IsType<OkObjectResult>(result).Value;
    private (int UserId, string Token) SeedReader(bool opds = true, bool komga = true, bool allRootFolders = true) {
        var userId = _db.SeedUser("reader", MakiPermission.UseOpds, allRootFolders);
        _db.SetUserConfig(userId, (SettingKeys.OpdsEnabled, opds ? "true" : "false"), (SettingKeys.KomgaEnabled, komga ? "true" : "false"));
        return (userId, _db.SeedApiKey(userId, UserApiKeyScope.Opds));
    }
    private (int SeriesId, List<int> Chapters) SeedSeries(string title, params decimal[] numbers) => SeedSeries(title, ["en"], numbers);
    private (int SeriesId, List<int> Chapters) SeedSeries(string title, string[] languages, params decimal[] numbers) {
        var seriesId = _db.SeedSeries(title);
        var folder = Combine(_root, title);
        Directory.CreateDirectory(folder);
        using var db = _db.NewContext();
        var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId);
        series.RootFolder!.Path = folder;
        series.FolderName = "";
        var chapters = new List<int>();
        foreach (var (language, number) in languages.SelectMany(l => numbers.Select(n => (l, n)))) {
            var path = Combine(folder, $"{number}-{language}.cbz");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) {
                for (var i = 1; i <= Pages; i++) {
                    using var stream = archive.CreateEntry($"{i:000}.jpg").Open();
                    stream.WriteByte(0xFF);
                }
            }
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = GetFileName(path), Size = new FileInfo(path).Length, SourceName = "Test", DateAdded = DateTime.UtcNow, };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var chapter = new Chapter { SeriesId = seriesId, Number = number, Language = language, ChapterFileId = file.Id };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            chapters.Add(chapter.Id);
        }
        return (seriesId, chapters);
    }
    private (int SeriesId, int ChapterId) SeedImageSeries(string title, params (string Name, byte[] Bytes)[] pages) {
        var seriesId = _db.SeedSeries(title);
        var folder = Combine(_root, title);
        Directory.CreateDirectory(folder);
        var path = Combine(folder, "1.cbz");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) {
            foreach (var (name, bytes) in pages) { using var stream = archive.CreateEntry(name).Open(); stream.Write(bytes); }
        }
        using var db = _db.NewContext();
        var series = db.Series.Include(s => s.RootFolder).Single(s => s.Id == seriesId);
        series.RootFolder!.Path = folder;
        series.FolderName = "";
        var file = new ChapterFile { SeriesId = seriesId, RelativePath = "1.cbz", Size = new FileInfo(path).Length, SourceName = "Test", DateAdded = DateTime.UtcNow, };
        db.ChapterFiles.Add(file);
        db.SaveChanges();
        var chapter = new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id };
        db.Chapters.Add(chapter);
        db.SaveChanges();
        return (seriesId, chapter.Id);
    }
    private int RootFolderOf(int seriesId) { return _db.Query(db => db.Series.Single(s => s.Id == seriesId).RootFolderId);}
    private ChapterProgress? Progress(int chapterId) { return _db.Query(db => db.ChapterProgress.IgnoreQueryFilters().AsNoTracking().SingleOrDefault(p => p.ChapterId == chapterId));}
    private static DefaultHttpContext Request(Action<HttpRequest> configure) {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        configure(http.Request);
        return http;
    }
    private KomgaAuthenticator Authenticator() { var nobody = new DataScope(); nobody.SetNobody(); return new KomgaAuthenticator(new OpdsAccessService(new MakiDbContext(_db.Options, nobody), TimeProvider.System), _protection); }
    private KomgaController Controller(int userId, bool allRootFolders = true) {
        var db = _db.NewContext(userId, allRootFolders);
        var reader = new ReaderService(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), new ReadingProgressService(db, _gate, NullLogger<ReadingProgressService>.Instance), InertKavitaPusher.For(_db.ScopeFactory()), new ReadingSessionService(db), NullLogger<ReaderService>.Instance);
        var catalog = new KomgaCatalogService(db, reader, new ContinueReadingService(db));
        var http = new DefaultHttpContext();
        http.Items[typeof(OpdsAccess)] = new OpdsAccess(true, userId, allRootFolders, Komga: true);
        return new KomgaController(catalog, reader, db, _paths, new ReaderThumbnailCache(_paths, reader, NullLogger<ReaderThumbnailCache>.Instance)) {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }
}
