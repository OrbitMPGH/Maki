namespace Maki.Api.Tests.Upscaling;
public class UpscaleModelStoreTests : IDisposable {
    private const string ChecksumKey = "error.upscaling.checksumMismatch";
    private const string DownloadKey = "error.upscaling.downloadFailed";
    private readonly TempDir _root = new();
    private readonly string _configDir;
    private readonly string _serveDir;
    private readonly FakeAppSettings _settings = new();
    public UpscaleModelStoreTests() { _configDir = Combine(_root, "config"); _serveDir = Combine(_root, "serve"); Directory.CreateDirectory(_serveDir); File.Copy(UpscaleFixture.IdentityModelPath, Combine(_serveDir, "span-s-2x.onnx")); }
    public void Dispose() => _root.Dispose();
    private string WriteManifest(string? sha256 = null, string file = "span-s-2x.onnx", string id = "span-s", int version = 1) {
        var path = Combine(_serveDir, "manifest.json");
        var model = Combine(_serveDir, "span-s-2x.onnx");
        File.WriteAllText(path, JsonSerializer.Serialize(new { version, models = new[] { new { id, file, sha256 = sha256 ?? UpscaleFixture.Sha256Of(model), bytes = new FileInfo(model).Length } } }));
        return path;
    }
    private UpscaleModelStore NewStore(HttpMessageHandler? handler = null, string? bundledDirectory = null) => new(new FakeHttpClientFactory(handler ?? new StubHandler(_ => new HttpResponseMessage(NotFound))), new AppPaths(_configDir), _settings, new UpscaleModelCatalog(), NullLogger<UpscaleModelStore>.Instance, bundledDirectory);
    private string ModelFile => Combine(_configDir, "models", "upscale", "span-s-2x.onnx");
    [Fact] public async Task A_missing_model_downloads_from_a_manifest_path_and_becomes_ready() {
        _settings.Set(SettingKeys.UpscalingManifestUrl, WriteManifest());
        var store = NewStore();
        Equal(UpscaleModelState.Missing, store.GetStatus(UpscaleModelId.SpanS).State);
        False(store.IsReady(UpscaleModelId.SpanS));
        var status = await store.DownloadAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelState.Ready, status.State);
        Null(status.ErrorKey);
        Equal(new FileInfo(UpscaleFixture.IdentityModelPath).Length, status.Bytes);
        True(store.IsReady(UpscaleModelId.SpanS));
        Equal(ModelFile, store.PathOf(UpscaleModelId.SpanS));
        Equal(UpscaleFixture.Sha256Of(UpscaleFixture.IdentityModelPath), UpscaleFixture.Sha256Of(ModelFile));
        Empty(Directory.GetFiles(GetDirectoryName(ModelFile)!, "*.partial"));
        Equal(UpscaleModelState.Missing, store.GetStatus(UpscaleModelId.RealEsrganAv3).State);
    }
    [Fact] public async Task A_file_url_manifest_works_too() { _settings.Set(SettingKeys.UpscalingManifestUrl, new Uri(WriteManifest()).AbsoluteUri); var store = NewStore(); var status = await store.DownloadAsync(UpscaleModelId.SpanS); Equal(UpscaleModelState.Ready, status.State); True(File.Exists(ModelFile)); }
    [Fact] public async Task A_wrong_checksum_deletes_the_file_and_fails_with_the_checksum_key() {
        _settings.Set(SettingKeys.UpscalingManifestUrl, WriteManifest(sha256: new string('0', 64)));
        var store = NewStore();
        var status = await store.DownloadAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelState.Failed, status.State);
        Equal(ChecksumKey, status.ErrorKey);
        False(File.Exists(ModelFile));
        Empty(Directory.GetFiles(GetDirectoryName(ModelFile)!));
        False(store.IsReady(UpscaleModelId.SpanS));
    }
    [Fact] public async Task A_failed_model_can_be_downloaded_again_once_the_manifest_is_fixed() {
        _settings.Set(SettingKeys.UpscalingManifestUrl, WriteManifest(sha256: new string('0', 64)));
        var store = NewStore();
        await store.DownloadAsync(UpscaleModelId.SpanS);
        WriteManifest();
        var status = await store.DownloadAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelState.Ready, status.State);
        Null(status.ErrorKey);
    }
    [Theory] [InlineData("other-model", "span-s-2x.onnx", 1)]
    [InlineData("span-s", "..\\evil.onnx", 1)]
    [InlineData("span-s", "../evil.onnx", 1)]
    [InlineData("span-s", "..", 1)]
    [InlineData("span-s", ".span-s-2x.onnx", 1)]
    [InlineData("span-s", "span-s-2x.onnx", 2)]
    public async Task A_manifest_that_does_not_list_the_model_cleanly_fails_the_download(string id, string file, int version) {
        _settings.Set(SettingKeys.UpscalingManifestUrl, WriteManifest(file: file, id: id, version: version));
        var store = NewStore();
        var status = await store.DownloadAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelState.Failed, status.State);
        Equal(DownloadKey, status.ErrorKey);
    }
    [Fact] public async Task An_unreadable_manifest_fails_with_the_download_key() { _settings.Set(SettingKeys.UpscalingManifestUrl, Combine(_serveDir, "nope.json")); var store = NewStore(); var status = await store.DownloadAsync(UpscaleModelId.SpanS); Equal(UpscaleModelState.Failed, status.State); Equal(DownloadKey, status.ErrorKey); }
    [Fact] public async Task Delete_returns_a_ready_model_to_missing() {
        _settings.Set(SettingKeys.UpscalingManifestUrl, WriteManifest());
        var store = NewStore();
        await store.DownloadAsync(UpscaleModelId.SpanS);
        var status = await store.DeleteAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelState.Missing, status.State);
        False(File.Exists(ModelFile));
        False(store.IsReady(UpscaleModelId.SpanS));
    }
    [Fact] public async Task A_model_already_on_disk_is_ready_at_startup_without_a_manifest() {
        Directory.CreateDirectory(GetDirectoryName(ModelFile)!);
        File.Copy(UpscaleFixture.IdentityModelPath, ModelFile);
        var store = NewStore();
        True(store.IsReady(UpscaleModelId.SpanS));
        Equal(UpscaleModelState.Ready, store.GetStatus(UpscaleModelId.SpanS).State);
        Equal(UpscaleModelState.Missing, store.GetStatus(UpscaleModelId.RealEsrganAv3).State);
        var again = await store.DownloadAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelState.Ready, again.State);
    }
    [Fact] public async Task A_bundled_model_is_ready_from_the_app_folder_and_never_downloaded_or_deleted() {
        var bundle = Combine(_root, "app", UpscaleModelStore.BundledFolder);
        Directory.CreateDirectory(bundle);
        var bundled = Combine(bundle, "maki-2x.onnx");
        File.Copy(UpscaleFixture.IdentityModelPath, bundled);
        var stale = Combine(_configDir, "models", "upscale", "maki-2x.onnx");
        Directory.CreateDirectory(GetDirectoryName(stale)!);
        File.WriteAllBytes(stale, [1, 2, 3]);
        var requests = 0;
        var handler = new StubHandler(_ => { Interlocked.Increment(ref requests); return new HttpResponseMessage(NotFound); });
        var store = NewStore(handler, bundle);
        True(store.IsBundled(UpscaleModelId.Maki2x));
        False(store.IsBundled(UpscaleModelId.SpanS));
        True(store.IsReady(UpscaleModelId.Maki2x));
        Equal(bundled, store.PathOf(UpscaleModelId.Maki2x));
        Equal(new FileInfo(bundled).Length, store.GetStatus(UpscaleModelId.Maki2x).Bytes);
        False(File.Exists(stale));
        Equal(UpscaleModelState.Ready, (await store.DownloadAsync(UpscaleModelId.Maki2x)).State);
        Equal(0, requests);
        await ThrowsAsync<InvalidOperationException>(() => store.DeleteAsync(UpscaleModelId.Maki2x));
        True(File.Exists(bundled));
    }
    [Fact] public async Task An_http_download_shows_downloading_and_a_second_call_joins_it() {
        var release = new TaskCompletionSource();
        var fileRequests = 0;
        var model = await File.ReadAllBytesAsync(Combine(_serveDir, "span-s-2x.onnx"));
        var manifest = await File.ReadAllTextAsync(WriteManifest());
        var handler = new StubHandler(async request => { var url = request.RequestUri!.AbsoluteUri; if (url == "https://models.test/v1/manifest.json") { return Text(manifest); } Equal("https://models.test/v1/span-s-2x.onnx", url); Interlocked.Increment(ref fileRequests); await release.Task; return new HttpResponseMessage(OK) { Content = new ByteArrayContent(model) }; });
        _settings.Set(SettingKeys.UpscalingManifestUrl, "https://models.test/v1/manifest.json");
        var store = NewStore(handler);
        var first = store.DownloadAsync(UpscaleModelId.SpanS);
        await WaitFor(() => Volatile.Read(ref fileRequests) == 1);
        Equal(UpscaleModelState.Downloading, store.GetStatus(UpscaleModelId.SpanS).State);
        False(store.IsReady(UpscaleModelId.SpanS));
        var second = store.DownloadAsync(UpscaleModelId.SpanS);
        release.SetResult();
        var results = await WhenAll(first, second);
        All(results, r => Equal(UpscaleModelState.Ready, r.State));
        Equal(1, fileRequests);
        True(File.Exists(ModelFile));
    }
    [Fact] public async Task An_http_error_on_the_model_file_fails_with_the_download_key() {
        var manifest = await File.ReadAllTextAsync(WriteManifest());
        var handler = new StubHandler(request => request.RequestUri!.AbsoluteUri.EndsWith("manifest.json", Ordinal) ? Text(manifest) : new HttpResponseMessage(NotFound));
        _settings.Set(SettingKeys.UpscalingManifestUrl, "https://models.test/v1/manifest.json");
        var store = NewStore(handler);
        var status = await store.DownloadAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelState.Failed, status.State);
        Equal(DownloadKey, status.ErrorKey);
    }
    [Fact] public async Task Without_an_override_the_manifest_comes_from_the_github_release() {
        string? requested = null;
        var handler = new StubHandler(request => { requested = request.RequestUri!.AbsoluteUri; return new HttpResponseMessage(NotFound); });
        var store = NewStore(handler);
        var status = await store.DownloadAsync(UpscaleModelId.SpanS);
        Equal(UpscaleModelStore.DefaultManifestUrl, requested);
        Equal(DownloadKey, status.ErrorKey);
    }
    [Fact] public void Model_ids_parse_only_for_catalogue_entries() {
        True(UpscaleModelId.TryParse("RealESRGAN-AV3", out var id));
        Equal(UpscaleModelId.RealEsrganAv3, id);
        False(UpscaleModelId.TryParse("waifu2x-art", out _));
        False(UpscaleModelId.TryParse("bogus", out _));
        False(UpscaleModelId.TryParse(null, out _));
        Equal(3, new UpscaleModelCatalog().All.Count);
    }
    [Fact] public async Task The_retired_maki_2x_hq_reads_as_maki_2x() {
        True(UpscaleModelId.TryParse(" Maki-2x-HQ ", out var id));
        Equal(UpscaleModelId.Maki2x, id);
        _settings.Set(SettingKeys.UpscalingModels, "maki-2x-hq,span-s,maki-2x");
        Equal([UpscaleModelId.Maki2x, UpscaleModelId.SpanS], (await UpscaleOptions.LoadAsync(_settings, default)).Models);
    }
    [Fact] public async Task Options_apply_defaults_and_drop_unknown_models() {
        var defaults = await UpscaleOptions.LoadAsync(_settings, default);
        False(defaults.Enabled);
        Equal([UpscaleModelId.Maki2x], defaults.Models);
        Equal(UpscaleOptions.DefaultThreads, defaults.Threads);
        Equal(1024, defaults.CacheMb);
        Null(defaults.ManifestUrl);
        _settings.Set(SettingKeys.UpscalingEnabled, "true").Set(SettingKeys.UpscalingModels, "span-s, nope ,span-s,realesrgan-av3").Set(SettingKeys.UpscalingCacheMb, "5");
        var set = await UpscaleOptions.LoadAsync(_settings, default);
        True(set.Enabled);
        Equal([UpscaleModelId.SpanS, UpscaleModelId.RealEsrganAv3], set.Models);
        Equal(UpscaleOptions.MinCacheMb, set.CacheMb);
        _settings.Set(SettingKeys.UpscalingModels, "");
        Empty((await UpscaleOptions.LoadAsync(_settings, default)).Models);
    }
    private static HttpResponseMessage Text(string body) => new(OK) { Content = new StringContent(body) };
    private static async Task WaitFor(Func<bool> condition) {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition()) { True(DateTime.UtcNow < until, "Timed out waiting for the condition."); await Task.Delay(10); }
    }
    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory {
        public HttpClient CreateClient(string name) { Equal(UpscaleModelStore.HttpClientName, name); return new HttpClient(handler, disposeHandler: false); }
    }
    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler {
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : this(request => FromResult(respond(request))) {
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request);
    }
}
