namespace Maki.Api.Tests;
public class ImageCacheRebuildTests : IDisposable {
    private readonly TestDb _db = new();
    private readonly TempDir _configDir = new();
    private readonly AppPaths _paths;
    public ImageCacheRebuildTests() { _paths = new AppPaths(_configDir); }
    [Fact] public async Task RebuildsOnlyThePostersThatAreMissingOrUnreadable() {
        var good = SeedSeries("Good");
        var missing = SeedSeries("Missing");
        var truncated = SeedSeries("Truncated");
        WriteCover(good, Jpeg(8));
        WriteCover(truncated, []);
        var status = new ImageCacheRebuildStatus();
        True(await Service(status).RunAsync(force: false, default));
        var snapshot = status.Snapshot();
        Equal(2, snapshot.Total);
        Equal(2, snapshot.Downloaded);
        Equal(0, snapshot.Failed);
        Equal(8, ImageCodec.IdentifyFile(CoverPath(good)).Width);
        Equal(4, ImageCodec.IdentifyFile(CoverPath(missing)).Width);
        Equal(4, ImageCodec.IdentifyFile(CoverPath(truncated)).Width);
    }
    [Fact] public async Task ForceRebuildsEveryPoster() {
        var good = SeedSeries("Good");
        SeedSeries("Missing");
        WriteCover(good, Jpeg(8));
        var status = new ImageCacheRebuildStatus();
        await Service(status).RunAsync(force: true, default);
        Equal(2, status.Snapshot().Total);
        Equal(2, status.Snapshot().Downloaded);
        Equal(4, ImageCodec.IdentifyFile(CoverPath(good)).Width);
    }
    [Fact] public async Task ClearsTheReaderAndSourcePreviewCaches() {
        var thumb = Combine(_paths.ReaderCacheDir, "12", "3400-0.jpg");
        var sample = Combine(_paths.SourcePreviewDir, "7", "mangadex", "000.jpg");
        Directory.CreateDirectory(GetDirectoryName(thumb)!);
        Directory.CreateDirectory(GetDirectoryName(sample)!);
        File.WriteAllBytes(thumb, Jpeg(4));
        File.WriteAllBytes(sample, Jpeg(4));
        var status = new ImageCacheRebuildStatus();
        await Service(status).RunAsync(force: false, default);
        False(File.Exists(thumb));
        False(File.Exists(sample));
        Empty(Directory.GetDirectories(_paths.ReaderCacheDir));
        Equal(2, status.Snapshot().ThumbnailsCleared);
    }
    [Fact] public async Task DropsPosterFoldersForSeriesThatNoLongerExist() {
        var live = SeedSeries("Live");
        WriteCover(live, Jpeg(8));
        var orphan = Combine(_paths.MediaCoverDir, "9999");
        Directory.CreateDirectory(orphan);
        File.WriteAllBytes(Combine(orphan, "cover.jpg"), Jpeg(8));
        await Service(new ImageCacheRebuildStatus()).RunAsync(force: false, default);
        False(Directory.Exists(orphan));
        True(File.Exists(CoverPath(live)));
    }
    [Fact] public async Task CountsASeriesWithNoProviderIdAsSkippedRatherThanFailed() {
        _db.SeedSeries("Manual", configure: s => s.MangaBakaId = null);
        var status = new ImageCacheRebuildStatus();
        await Service(status).RunAsync(force: false, default);
        var snapshot = status.Snapshot();
        Equal(1, snapshot.Skipped);
        Equal(0, snapshot.Failed);
        Equal(0, snapshot.Downloaded);
    }
    [Fact] public async Task RefusesASecondRunWhileOneIsInFlight() { var status = new ImageCacheRebuildStatus(); True(status.TryBegin(force: false)); False(await Service(status).RunAsync(force: false, default)); }
    private int SeedSeries(string title) => _db.SeedSeries(title, configure: s => s.MangaBakaId = 42);
    private string CoverPath(int seriesId) => Combine(_paths.MediaCoverDir, seriesId.ToString(), "cover.jpg");
    private void WriteCover(int seriesId, byte[] bytes) { Directory.CreateDirectory(GetDirectoryName(CoverPath(seriesId))!); File.WriteAllBytes(CoverPath(seriesId), bytes); }
    private ImageCacheRebuildService Service(ImageCacheRebuildStatus status) {
        var covers = new CoverService(new JpegClientFactory(Jpeg(4)), _paths, new FakeAppSettings(), NullLogger<CoverService>.Instance);
        var refresh = new SeriesMetadataRefreshService([new StubProvider()], covers);
        return new ImageCacheRebuildService(_db.NewContext(), _paths, covers, refresh, status, NullLogger<ImageCacheRebuildService>.Instance);
    }
    private static byte[] Jpeg(int size) => new Raster(size, size).EncodeJpeg(75);
    private sealed class JpegClientFactory(byte[] bytes) : IHttpClientFactory {
        public HttpClient CreateClient(string name) => new(new Handler(bytes));
        private sealed class Handler(byte[] bytes) : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => FromResult(new HttpResponseMessage { Content = new ByteArrayContent(bytes) });
        }
    }
    private sealed class StubProvider : IMetadataProvider {
        public string Name => "stub";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) => Task.FromResult<SeriesMetadata?>(new SeriesMetadata { ProviderId = providerId, Title = "Stub", CoverUrl = "https://example.test/cover.jpg" });
    }
    public void Dispose() {
        _db.Dispose();
        _configDir.Dispose();}
}
