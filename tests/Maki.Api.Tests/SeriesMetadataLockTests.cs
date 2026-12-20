using System.Reflection;
using Microsoft.AspNetCore.Authorization;
namespace Maki.Api.Tests;
public class SeriesMetadataLockTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _configDir = new();
    private readonly AppPaths _paths;
    public SeriesMetadataLockTests() { _paths = new AppPaths(_configDir); }
    private static SeriesMetadata ProviderValues() => new() {
        ProviderId = "42",
        Title = "Provider Title",
        Description = "Provider synopsis",
        Status = SeriesStatus.Completed,
        TotalChapters = 120,
        TotalVolumes = 12,
        Genres = ["Action"],
        CoverUrl = "https://example.test/cover.jpg",
        Year = 1989,
        AuthorStory = "Provider Writer",
        AuthorArt = "Provider Artist",
        Publisher = "Provider Press",
        AltTitles = [new LocalizedTitle("Provider Alt", "en")],
        Type = SeriesTypes.Manhwa,
        ContentRating = "suggestive",
    };
    private static Series UserSeries(SeriesMetadataField locked) => new() {
        Id = 7,
        MangaBakaId = 42,
        Title = "My Title",
        SortTitle = "my title",
        Overview = "My synopsis",
        Status = SeriesStatus.Ongoing,
        TotalChapters = 5,
        TotalVolumes = 1,
        Genres = ["Drama"],
        Year = 2001,
        AuthorStory = "My Writer",
        AuthorArt = "My Artist",
        Publisher = "My Press",
        AltTitles = [new LocalizedTitle("My Alt", "ja")],
        Type = SeriesTypes.Manga,
        ContentRating = "safe",
        LockedFields = locked,
    };
    private static readonly SeriesMetadataField[] Lockable =
    [SeriesMetadataField.Title, SeriesMetadataField.Overview, SeriesMetadataField.Status, SeriesMetadataField.TotalChapters, SeriesMetadataField.TotalVolumes, SeriesMetadataField.Genres, SeriesMetadataField.Year, SeriesMetadataField.AuthorStory, SeriesMetadataField.AuthorArt, SeriesMetadataField.Publisher, SeriesMetadataField.AltTitles, SeriesMetadataField.Type, SeriesMetadataField.ContentRating,
    ];
    public static TheoryData<SeriesMetadataField> LockableFields => new(Lockable);
    private static object? ValueOf(Series s, SeriesMetadataField field) => field switch {
        SeriesMetadataField.Title => s.Title,
        SeriesMetadataField.Overview => s.Overview,
        SeriesMetadataField.Status => s.Status,
        SeriesMetadataField.TotalChapters => s.TotalChapters,
        SeriesMetadataField.TotalVolumes => s.TotalVolumes,
        SeriesMetadataField.Genres => string.Join(",", s.Genres),
        SeriesMetadataField.Year => s.Year,
        SeriesMetadataField.AuthorStory => s.AuthorStory,
        SeriesMetadataField.AuthorArt => s.AuthorArt,
        SeriesMetadataField.Publisher => s.Publisher,
        SeriesMetadataField.AltTitles => string.Join(",", s.AltTitles.Select(t => $"{t.Title}:{t.Language}")),
        SeriesMetadataField.Type => s.Type,
        SeriesMetadataField.ContentRating => s.ContentRating,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };
    [Theory] [MemberData(nameof(LockableFields))]
    public async Task A_refresh_keeps_a_locked_field_and_updates_the_rest(SeriesMetadataField field) {
        var series = UserSeries(field);
        var before = ValueOf(series, field);
        True(await Refresh(ProviderValues()).RefreshAsync(series, includeCover: false));
        Equal(before, ValueOf(series, field));
        foreach (var other in Lockable.Where(f => f != field)) { NotEqual(ValueOf(UserSeries(SeriesMetadataField.None), other), ValueOf(series, other)); }
    }
    [Fact] public async Task A_locked_title_keeps_its_sort_title() { var series = UserSeries(SeriesMetadataField.Title); await Refresh(ProviderValues()).RefreshAsync(series, includeCover: false); Equal("my title", series.SortTitle); }
    [Fact] public async Task A_locked_sort_title_survives_a_title_refresh() { var series = UserSeries(SeriesMetadataField.SortTitle); series.SortTitle = "title, my"; await Refresh(ProviderValues()).RefreshAsync(series, includeCover: false); Equal("Provider Title", series.Title); Equal("title, my", series.SortTitle); }
    [Fact]
    public async Task Restoring_the_sort_title_derives_it_from_the_current_title() { var series = UserSeries(SeriesMetadataField.Title); series.SortTitle = "zzz"; await Refresh(ProviderValues()).RefreshAsync(series, includeCover: false, SeriesMetadataField.SortTitle); Equal("My Title", series.Title); Equal("my title", series.SortTitle); }
    [Fact] public async Task Restored_details_take_an_empty_provider_value() {
        var series = UserSeries(SeriesMetadataField.None);
        var empty = ProviderValues() with { Year = null, AuthorStory = null, Publisher = null, ContentRating = null };
        await Refresh(empty).RefreshAsync(series, includeCover: false, SeriesMetadataField.Year | SeriesMetadataField.AuthorStory | SeriesMetadataField.ContentRating);
        Null(series.Year);
        Null(series.AuthorStory);
        Null(series.ContentRating);
        Equal("My Press", series.Publisher);
    }
    [Fact] public async Task Editing_the_details_sets_them_and_locks_each_one() {
        var id = _db.SeedSeries("Berserk", configure: s => { s.MangaBakaId = 42; s.ContentRating = "safe"; });
        await using var db = _db.NewContext();
        var result = await Controller(db, ProviderValues()).Edit(id, new SeriesMetadataController.EditMetadataRequest(["year", "authorStory", "authorArt", "publisher", "altTitles", "sortTitle", "type", "contentRating"], Year: 1989, AuthorStory: " Kentaro Miura ", AuthorArt: "", Publisher: "Hakusensha", AltTitles: [new("ベルセルク", " JA "), new(" ", "en"), new("Berserk", null), new("berserk", "")],
            SortTitle: "  Berserk, The ", Type: "Manga", ContentRating: "Suggestive"), default);
        IsType<OkObjectResult>(result);
        var series = await Reload(id);
        Equal(1989, series.Year);
        Equal("Kentaro Miura", series.AuthorStory);
        Null(series.AuthorArt);
        Equal("Hakusensha", series.Publisher);
        Equal([new LocalizedTitle("ベルセルク", "ja"), new LocalizedTitle("Berserk", null)], series.AltTitles);
        Equal("berserk, the", series.SortTitle);
        Equal(SeriesTypes.Manga, series.Type);
        Equal("suggestive", series.ContentRating);
        Equal(SeriesMetadataField.Year | SeriesMetadataField.AuthorStory | SeriesMetadataField.AuthorArt | SeriesMetadataField.Publisher | SeriesMetadataField.AltTitles | SeriesMetadataField.SortTitle | SeriesMetadataField.Type | SeriesMetadataField.ContentRating, series.LockedFields);
        await using var read = _db.NewContext();
        var fields = await read.SeriesMetadataChanges.Where(c => c.SeriesId == id).Select(c => c.Field).ToListAsync();
        Contains(SeriesMetadataField.SortTitle, fields);
        Contains(SeriesMetadataField.AltTitles, fields);
        Contains(SeriesMetadataField.ContentRating, fields);
    }
    [Fact] public async Task A_title_edit_keeps_a_locked_sort_title() {
        var id = _db.SeedSeries("Berserk", configure: s => { s.SortTitle = "berserk, the"; s.LockedFields = SeriesMetadataField.SortTitle; });
        await using var db = _db.NewContext();
        await Controller(db, ProviderValues()).Edit(id, new SeriesMetadataController.EditMetadataRequest(["title"], Title: "Berserk Deluxe"), default);
        Equal("berserk, the", (await Reload(id)).SortTitle);
    }
    [Theory] [InlineData("year", 1700, null, null, null)]
    [InlineData("year", 2200, null, null, null)]
    [InlineData("sortTitle", null, " ", null, null)]
    [InlineData("type", null, null, "webcomic", null)]
    [InlineData("contentRating", null, null, null, "explicit")]
    public async Task Editing_validates_the_details(string field, int? year, string? sortTitle, string? type, string? rating) {
        var id = _db.SeedSeries("Berserk", configure: s => s.ContentRating = "safe");
        await using var db = _db.NewContext();
        BadReq(await Controller(db, ProviderValues()).Edit(id, new SeriesMetadataController.EditMetadataRequest([field], Year: year, SortTitle: sortTitle, Type: type, ContentRating: rating), default));
        Equal(SeriesMetadataField.None, (await Reload(id)).LockedFields);
    }
    [Theory] [InlineData("safe", "pornographic")]
    [InlineData("pornographic", "safe")]
    [InlineData(null, "safe")]
    [InlineData("safe", null)]
    public async Task A_content_rating_edit_stays_within_the_editors_ceiling(string? current, string? requested) {
        var id = _db.SeedSeries("Berserk", configure: s => s.ContentRating = current);
        await using var db = _db.NewContext();
        BadReq(await Controller(db, ProviderValues()).Edit(id, new SeriesMetadataController.EditMetadataRequest(["contentRating"], ContentRating: requested), default));
        Equal(current, (await Reload(id)).ContentRating);
    }
    [Fact] public async Task An_unrestricted_editor_may_clear_a_content_rating() {
        var id = _db.SeedSeries("Berserk", configure: s => s.ContentRating = "pornographic");
        await using var db = _db.NewContext();
        IsType<OkObjectResult>(await Controller(db, ProviderValues(), maxContentRating: "pornographic").Edit(id, new SeriesMetadataController.EditMetadataRequest(["contentRating"], ContentRating: null), default));
        Null((await Reload(id)).ContentRating);
    }
    [Fact] public async Task Resetting_a_content_rating_above_the_ceiling_is_refused() {
        var id = _db.SeedSeries("Berserk", configure: s => { s.MangaBakaId = 42; s.ContentRating = "pornographic"; s.LockedFields = SeriesMetadataField.ContentRating; });
        await using var db = _db.NewContext();
        BadReq(await Controller(db, ProviderValues()).Reset(id, new SeriesMetadataController.ResetMetadataRequest(["contentRating"]), default));
        Equal(SeriesMetadataField.ContentRating, (await Reload(id)).LockedFields);
    }
    [Fact] public async Task Linking_a_local_series_takes_the_providers_values_and_matches_again() {
        var id = _db.SeedSeries("名偵探柯南", configure: s => s.Overview = "From ComicInfo");
        var queue = new SourceMatchQueue();
        await using var db = _db.NewContext();
        var result = await Controller(db, ProviderValues() with { MangaBakaId = 42 }).Link(id, new SeriesMetadataController.LinkMetadataRequest("42"), [new Provider(ProviderValues() with { MangaBakaId = 42 })], queue, default);
        IsType<OkObjectResult>(result);
        var series = await Reload(id);
        Equal(42, series.MangaBakaId);
        Equal("Provider Title", series.Title);
        Equal("Provider synopsis", series.Overview);
        True(series.SourceMatchPending);
        True(queue.TryReadMatch(out var queued));
        Equal(id, queued);
    }
    [Fact] public async Task A_series_with_a_match_or_a_taken_match_is_not_linked() {
        var matched = _db.SeedSeries("Berserk", configure: s => s.MangaBakaId = 42);
        var local = _db.SeedSeries("Local");
        var provider = new Provider(ProviderValues() with { MangaBakaId = 42 });
        await using var db = _db.NewContext();
        var controller = Controller(db, ProviderValues() with { MangaBakaId = 42 });
        IsType<ConflictObjectResult>(await controller.Link(matched, new SeriesMetadataController.LinkMetadataRequest("42"), [provider], new SourceMatchQueue(), default));
        IsType<ConflictObjectResult>(await controller.Link(local, new SeriesMetadataController.LinkMetadataRequest("42"), [provider], new SourceMatchQueue(), default));
        Null((await Reload(local)).MangaBakaId);
    }
    [Fact] public async Task A_link_above_the_editors_content_ceiling_is_refused() {
        var id = _db.SeedSeries("Local");
        var adult = ProviderValues() with { MangaBakaId = 42, ContentRating = "pornographic" };
        await using var db = _db.NewContext();
        BadReq(await Controller(db, adult, maxContentRating: "suggestive").Link(id, new SeriesMetadataController.LinkMetadataRequest("42"), [new Provider(adult)], new SourceMatchQueue(), default));
        Null((await Reload(id)).MangaBakaId);
    }
    [Fact] public async Task A_link_that_read_the_series_before_another_link_landed_is_refused() {
        var id = _db.SeedSeries("Local");
        await using var stale = _db.NewContext();
        Null((await stale.Series.SingleAsync(s => s.Id == id)).MangaBakaId);
        await using (var db = _db.NewContext()) {
            var first = ProviderValues() with { MangaBakaId = 42 };
            IsType<OkObjectResult>(await Controller(db, first).Link(id, new SeriesMetadataController.LinkMetadataRequest("42"), [new Provider(first)], new SourceMatchQueue(), default));
        }
        var second = ProviderValues() with { MangaBakaId = 43 };
        var controller = Controller(stale, second);
        IsType<ConflictObjectResult>(await controller.Link(id, new SeriesMetadataController.LinkMetadataRequest("43"), [new Provider(second)], new SourceMatchQueue(), default));
        Equal(42, (await Reload(id)).MangaBakaId);
    }
    [Fact] public async Task A_restored_field_takes_an_empty_provider_value() {
        var series = UserSeries(SeriesMetadataField.None);
        var empty = ProviderValues() with { Description = null, TotalChapters = null };
        await Refresh(empty).RefreshAsync(series, includeCover: false, SeriesMetadataField.Overview | SeriesMetadataField.TotalChapters);
        Null(series.Overview);
        Null(series.TotalChapters);
        Equal(12, series.TotalVolumes);
    }
    [Fact] public async Task Editing_sets_the_value_and_locks_it() {
        var id = _db.SeedSeries("Berserk", configure: s => s.MangaBakaId = 42);
        await using var db = _db.NewContext();
        IsType<OkObjectResult>(await Controller(db, ProviderValues()).Edit(id, new SeriesMetadataController.EditMetadataRequest(["title", "status", "totalChapters", "genres", "overview"], Title: "  Berserk Deluxe ", Status: "hiatus", TotalChapters: 380, Genres: ["Dark Fantasy", " ", "dark fantasy"], Overview: "  "), default));
        var series = await Reload(id);
        Equal("Berserk Deluxe", series.Title);
        Equal("berserk deluxe", series.SortTitle);
        Equal(SeriesStatus.Hiatus, series.Status);
        Equal(380, series.TotalChapters);
        Equal(["Dark Fantasy"], series.Genres);
        Null(series.Overview);
        Equal(SeriesMetadataField.Title | SeriesMetadataField.Status | SeriesMetadataField.TotalChapters | SeriesMetadataField.Genres | SeriesMetadataField.Overview, series.LockedFields);
    }
    [Theory] [InlineData("cover")]
    [InlineData("tags")]
    [InlineData("4")]
    public async Task Editing_refuses_a_field_that_cannot_be_set_by_hand(string field) {
        var id = _db.SeedSeries("Berserk");
        await using var db = _db.NewContext();
        BadReq(await Controller(db, ProviderValues()).Edit(id, new SeriesMetadataController.EditMetadataRequest([field], Title: "x"), default));
        Equal(SeriesMetadataField.None, (await Reload(id)).LockedFields);
    }
    [Theory] [InlineData("title", null, null, null)]
    [InlineData("status", null, "7", null)]
    [InlineData("totalChapters", null, null, -1)]
    public async Task Editing_validates_values(string field, string? title, string? status, int? chapters) {
        var id = _db.SeedSeries("Berserk");
        await using var db = _db.NewContext();
        BadReq(await Controller(db, ProviderValues()).Edit(id, new SeriesMetadataController.EditMetadataRequest([field], Title: title, Status: status, TotalChapters: chapters), default));
        Equal("Berserk", (await Reload(id)).Title);
    }
    [Fact] public async Task Resetting_unlocks_and_restores_the_provider_value() {
        var id = _db.SeedSeries("My Title", configure: s => { s.MangaBakaId = 42; s.Status = SeriesStatus.Hiatus; s.LockedFields = SeriesMetadataField.Title | SeriesMetadataField.Status; });
        await using var db = _db.NewContext();
        var result = await Controller(db, ProviderValues()).Reset(id, new SeriesMetadataController.ResetMetadataRequest(["title"]), default);
        var state = IsType<SeriesMetadataController.MetadataStateDto>(IsType<OkObjectResult>(result).Value);
        True(state.Refreshed);
        Equal(["status"], state.LockedFields);
        var series = await Reload(id);
        Equal("Provider Title", series.Title);
        Equal(SeriesStatus.Hiatus, series.Status);
        Equal(SeriesMetadataField.Status, series.LockedFields);
    }
    [Fact] public async Task A_refresh_never_replaces_a_user_cover() {
        var series = UserSeries(SeriesMetadataField.Cover);
        WriteCover(series.Id, Jpeg(8));
        var covers = Covers();
        await new SeriesMetadataRefreshService([new Provider(ProviderValues())], covers).RefreshAsync(series, includeCover: true);
        False(await new SeriesMetadataRefreshService([new Provider(ProviderValues())], covers).RefreshCoverAsync(series));
        Equal(8, ImageCodec.IdentifyFile(covers.CoverPathFor(series.Id)).Width);
    }
    [Fact] public async Task Resetting_the_cover_downloads_the_provider_poster() {
        var id = _db.SeedSeries("Berserk", configure: s => { s.MangaBakaId = 42; s.LockedFields = SeriesMetadataField.Cover; });
        WriteCover(id, Jpeg(8));
        await using var db = _db.NewContext();
        await Controller(db, ProviderValues()).Reset(id, new SeriesMetadataController.ResetMetadataRequest(["cover"]), default);
        Equal(4, ImageCodec.IdentifyFile(Covers().CoverPathFor(id)).Width);
        Equal(SeriesMetadataField.None, (await Reload(id)).LockedFields);
    }
    [Theory] [InlineData(false)]
    [InlineData(true)]
    public async Task Resetting_the_cover_says_so_when_the_provider_poster_did_not_come_down(bool providerHasUrl) {
        var id = _db.SeedSeries("Berserk", configure: s => { s.MangaBakaId = 42; s.LockedFields = SeriesMetadataField.Cover; });
        WriteCover(id, Jpeg(8));
        await using var db = _db.NewContext();
        var metadata = ProviderValues() with { CoverUrl = providerHasUrl ? "https://example.test/broken.jpg" : null };
        var controller = Controller(db, metadata, new JpegClientFactory([1, 2, 3]));
        var result = await controller.Reset(id, new SeriesMetadataController.ResetMetadataRequest(["cover"]), default);
        var state = IsType<SeriesMetadataController.MetadataStateDto>(IsType<OkObjectResult>(result).Value);
        True(state.Refreshed);
        False(state.CoverRestored);
        Equal(8, ImageCodec.IdentifyFile(Covers().CoverPathFor(id)).Width);
    }
    [Fact] public async Task The_image_cache_rebuild_skips_a_user_cover_even_when_forced() {
        var locked = _db.SeedSeries("Locked", configure: s => { s.MangaBakaId = 42; s.LockedFields = SeriesMetadataField.Cover; });
        var missing = _db.SeedSeries("LockedMissing", configure: s => { s.MangaBakaId = 42; s.LockedFields = SeriesMetadataField.Cover; });
        WriteCover(locked, Jpeg(8));
        var covers = Covers();
        var status = new ImageCacheRebuildStatus();
        await using var db = _db.NewContext();
        var rebuild = new ImageCacheRebuildService(db, _paths, covers, new SeriesMetadataRefreshService([new Provider(ProviderValues())], covers), status, NullLogger<ImageCacheRebuildService>.Instance);
        True(await rebuild.RunAsync(force: true, default));
        Equal(8, ImageCodec.IdentifyFile(covers.CoverPathFor(locked)).Width);
        False(File.Exists(covers.CoverPathFor(missing)));
        Equal(2, status.Snapshot().Skipped);
    }
    [Fact] public async Task An_uploaded_cover_is_stored_resized_and_locked() {
        var id = _db.SeedSeries("Berserk");
        await using var db = _db.NewContext();
        IsType<OkObjectResult>(await CoverController(db).Upload(id, FormFile(Png(900, 1200)), default));
        var series = await Reload(id);
        True(series.IsLocked(SeriesMetadataField.Cover));
        Equal(Covers().CoverPathFor(id), series.CoverPath);
        var stored = ImageCodec.IdentifyFile(series.CoverPath!);
        Equal(400, stored.Width);
        Equal(ImageFormat.Jpeg, stored.Format);
        await using var read = _db.NewContext();
        var change = Single(read.SeriesMetadataChanges.Where(c => c.SeriesId == id));
        Equal((SeriesMetadataField.Cover, MetadataChangeSource.User, 1), (change.Field, change.Source, change.UserId));
    }
    public static TheoryData<string, byte[]> NotImages => new() {
        { "html", "<html><script>alert(1)</script></html>"u8.ToArray() },
        { "svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray() },
        { "truncated png", Png(10, 10)[..24] },
        { "too many pixels", Png(MediaCoverController.MaxCoverDimension + 1, 1) },
    };
    [Theory] [MemberData(nameof(NotImages))]
    public async Task An_upload_that_is_not_a_usable_image_is_refused(string what, byte[] bytes) {
        var id = _db.SeedSeries("Berserk");
        await using var db = _db.NewContext();
        var result = await CoverController(db).Upload(id, FormFile(bytes), default);
        True(result is BadRequestObjectResult, what);
        var series = await Reload(id);
        False(series.IsLocked(SeriesMetadataField.Cover));
        False(File.Exists(Covers().CoverPathFor(id)));
    }
    [Fact] public async Task An_empty_upload_is_refused() { var id = _db.SeedSeries("Berserk"); await using var db = _db.NewContext(); BadReq(await CoverController(db).Upload(id, null, default)); BadReq(await CoverController(db).Upload(id, FormFile([]), default)); }
    [Fact] public async Task An_upload_for_a_series_out_of_reach_is_not_found() {
        var id = _db.SeedSeries("Berserk");
        var reader = _db.SeedUser("restricted", MakiPermission.EditMetadata, allRootFolders: false);
        await using var db = _db.NewContext(reader, allRootFolders: false);
        NotFoundRes(await CoverController(db).Upload(id, FormFile(Png(10, 10)), default));
        False(File.Exists(Covers().CoverPathFor(id)));
    }
    [Theory] [InlineData(typeof(SeriesMetadataController), nameof(SeriesMetadataController.Edit))]
    [InlineData(typeof(SeriesMetadataController), nameof(SeriesMetadataController.Reset))]
    [InlineData(typeof(MediaCoverController), nameof(MediaCoverController.Upload))]
    public void Every_metadata_write_needs_EditMetadata(Type controller, string action) { var policies = controller.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy); Equal([Policies.EditMetadata], policies); }
    private async Task<Series> Reload(int id) { await using var db = _db.NewContext(); return await db.Series.AsNoTracking().SingleAsync(s => s.Id == id); }
    private SeriesMetadataController Controller(MakiDbContext db, SeriesMetadata metadata, IHttpClientFactory? http = null, string maxContentRating = "erotica") {
        var covers = http is null ? Covers() : new CoverService(http, _paths, new FakeAppSettings(), NullLogger<CoverService>.Instance);
        return new SeriesMetadataController(Loc, db, new SeriesMetadataRefreshService([new Provider(metadata)], covers), ChangeLog(db), new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance), new TestCurrentUser(1, maxContentRating: maxContentRating), Kavita());
    }
    private MediaCoverController CoverController(MakiDbContext db) => new(_paths, db, Covers(), ChangeLog(db), new TestCurrentUser(1), Loc, Kavita(), NullLogger<MediaCoverController>.Instance);
    private static SeriesMetadataChangeLog ChangeLog(MakiDbContext db) => new(db, new RecordingInbox(), new RecordingNotifications(), LocaleRes, Loc, TimeProvider.System, NullLogger<SeriesMetadataChangeLog>.Instance);
    private KavitaScanService Kavita() => new(new KavitaClient(new StubHttpClientFactory("{}")), new FakeAppSettings(), _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance);
    private CoverService Covers() => new(new JpegClientFactory(Jpeg(4)), _paths, new FakeAppSettings(), NullLogger<CoverService>.Instance);
    private static SeriesMetadataRefreshService Refresh(SeriesMetadata metadata) => new([new Provider(metadata)], null!);
    private void WriteCover(int seriesId, byte[] bytes) { var path = Covers().CoverPathFor(seriesId); Directory.CreateDirectory(GetDirectoryName(path)!); File.WriteAllBytes(path, bytes); }
    private static IFormFile FormFile(byte[] bytes) => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "cover.png");
    private static byte[] Jpeg(int size) => new Raster(size, size).EncodeJpeg(75);
    private static byte[] Png(int width, int height) => new Raster(width, height).EncodePng();
    private sealed class Provider(SeriesMetadata metadata) : IMetadataProvider {
        public string Name => "stub";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) => Task.FromResult<SeriesMetadata?>(metadata);
    }
    private sealed class JpegClientFactory(byte[] bytes) : IHttpClientFactory {
        public HttpClient CreateClient(string name) => new(new Handler(bytes));
        private sealed class Handler(byte[] bytes) : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage { Content = new ByteArrayContent(bytes) });
        }
    }
    public void Dispose() {
        _db.Dispose();
        _configDir.Dispose();}
}
