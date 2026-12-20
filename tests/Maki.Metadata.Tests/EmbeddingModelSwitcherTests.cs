namespace Maki.Metadata.Tests;
public class EmbeddingModelSwitcherTests : IDisposable {
    private readonly TempDir _dir = new();
    private readonly BlockableSettings _settings = new();
    private readonly EmbeddingIndexStatus _status = new();
    private readonly RecordingHandler _handler = new();
    private readonly EmbeddingOptions _options;
    public EmbeddingModelSwitcherTests() { _options = new EmbeddingOptions(_dir, Combine(_dir, "embeddings.db"), _dir, EmbeddingModelProfile.Base); }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
    [Fact] public void Asking_for_the_model_already_in_use_does_nothing() { var switcher = Switcher(); var start = switcher.Start("base"); False(start.Started); Equal("install.embeddingModel.alreadyOn", start.Reason); }
    [Fact] public async Task Turning_embeddings_off_disables_them_without_touching_the_network() {
        var switcher = Switcher();
        True(switcher.Start("off").Started);
        await Settled(switcher);
        False(_options.Enabled);
        Equal("off", switcher.CurrentModel);
        Null(switcher.LastError);
        Empty(_handler.Requests);
        Equal("off", _settings.Values[SettingKeys.RecommendationsEmbeddingModel]);
    }
    [Fact] public async Task Turning_embeddings_back_on_keeps_vectors_the_file_already_holds() {
        SeedLocalIndex(rows: 1500, generatedAt: DateTime.UtcNow);
        PlaceModelFiles();
        _handler.Manifest = Manifest(rows: 1500, generatedAt: DateTime.UtcNow.AddDays(-1));
        _options.Enabled = false;
        var switcher = Switcher();
        True(switcher.Start("base").Started);
        await Settled(switcher);
        True(_options.Enabled);
        DoesNotContain(_handler.Requests, r => r.EndsWith(".zst", Ordinal));
        NotEqual("install.prebuiltIndex.current", switcher.LastError);
    }
    [Fact] public async Task A_failed_switch_reports_a_catalogue_key_not_an_exception_message() { _options.Enabled = false; var switcher = Switcher(); True(switcher.Start("base").Started); await Settled(switcher); Equal("install.embeddingModel.switchFailed", switcher.LastError); }
    [Fact] public void A_raw_install_failure_is_reported_as_a_failed_switch_not_as_its_text() { var (error, args) = EmbeddingModelSwitcher.Outcome(modelReady: true, new PrebuiltIndexResult(false, "Install failed: connection reset")); Equal("install.embeddingModel.switchFailed", error); Null(args); }
    [Fact] public void An_install_already_running_is_reported_as_such_not_as_a_failure() { var (error, _) = EmbeddingModelSwitcher.Outcome(modelReady: true, new PrebuiltIndexResult(false, PrebuiltIndexInstaller.AlreadyRunningReason)); Equal("install.alreadyRunning", error); }
    [Fact] public void Catalogue_reasons_pass_through_and_current_or_installed_is_success() {
        var args = new { published = 1 };
        Equal(("install.prebuiltIndex.wrongDimensions", (object?)args), EmbeddingModelSwitcher.Outcome(true, new PrebuiltIndexResult(false, "install.prebuiltIndex.wrongDimensions", ReasonArgs: args)));
        Null(EmbeddingModelSwitcher.Outcome(true, new PrebuiltIndexResult(false, PrebuiltIndexInstaller.CurrentReason)).Error);
        Null(EmbeddingModelSwitcher.Outcome(true, new PrebuiltIndexResult(true, "install.prebuiltIndex.installed")).Error);
        Equal("install.embeddingModel.downloadFailed", EmbeddingModelSwitcher.Outcome(false, new PrebuiltIndexResult(true, "x")).Error);
    }
    [Fact] public async Task A_second_switch_while_one_runs_is_refused() {
        var release = new TaskCompletionSource();
        _settings.Block = release.Task;
        var switcher = Switcher();
        True(switcher.Start("off").Started);
        var second = switcher.Start("off");
        release.SetResult();
        await Settled(switcher);
        False(second.Started);
        Equal("install.embeddingModel.switchInProgress", second.Reason);
    }
    private EmbeddingModelSwitcher Switcher() {
        var factory = new StubHttpClientFactory(_handler);
        var modelStore = new EmbeddingModelStore(factory, _options, NullLogger<EmbeddingModelStore>.Instance);
        var embedder = new TextEmbedder(_options, modelStore, NullLogger<TextEmbedder>.Instance);
        var cache = new VectorIndexCache(_options, new MangaBakaDumpOptions(Combine(_dir, "dump.db"), _dir), NullLogger<VectorIndexCache>.Instance);
        var prebuilt = new PrebuiltIndexInstaller(factory, _options, new EmbeddingStore(_options), cache, _status, _settings, NullLogger<PrebuiltIndexInstaller>.Instance);
        return new EmbeddingModelSwitcher(_options, modelStore, embedder, cache, prebuilt, _status, _settings, NullLogger<EmbeddingModelSwitcher>.Instance);
    }
    private static async Task Settled(EmbeddingModelSwitcher switcher) { await switcher.Running.WaitAsync(Secs(20)); False(switcher.Switching, "the switch did not finish"); }
    private void SeedLocalIndex(int rows, DateTime generatedAt) {
        var store = new EmbeddingStore(_options);
        store.EnsureSchema();
        var batch = new List<(long, string, float[])>(rows);
        for (var i = 0; i < rows; i++) {
            var vec = new float[_options.Dimensions];
            vec[i % vec.Length] = 1f;
            batch.Add((i + 1, $"h{i}", vec));
        }
        store.UpsertBatch(batch);
        store.SetModelVersion(_options.ModelVersion);
        _settings.Values[SettingKeys.RecommendationsPrebuiltGeneratedAt] =
            generatedAt.ToString("O", CultureInfo.InvariantCulture);
    }
    private void PlaceModelFiles() {
        Directory.CreateDirectory(_options.ModelDirectory);
        using (var model = File.Create(_options.ModelPath)) { model.SetLength(21_000_000); }
        using var vocab = File.Create(_options.VocabPath);
        vocab.SetLength(200_000);
    }
    private byte[] Manifest(int rows, DateTime generatedAt) => UTF8.GetBytes(JsonSerializer.Serialize(new { modelVersion = _options.ModelVersion, dimensions = _options.Dimensions, rowCount = rows, generatedAt, sizeBytes = 1000, url = "https://example.test/embeddings.db.zst", }));
    private sealed class BlockableSettings : FakeAppSettings, IAppSettings {
        public Task? Block { get; set; }
        async Task IAppSettings.SetAsync(string key, string? value, CancellationToken ct) {
            if (Block is not null) { await Block; }
            await SetAsync(key, value, ct);
        }
    }
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class RecordingHandler : HttpMessageHandler {
        private readonly List<string> _requests = [];
        public IReadOnlyList<string> Requests {
            get {
                lock (_requests) { return [.. _requests]; }
            }
        }
        public byte[]? Manifest { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            lock (_requests) { _requests.Add(request.RequestUri!.AbsoluteUri); }
            var isManifest = request.RequestUri!.AbsoluteUri.EndsWith(".json", OrdinalIgnoreCase);
            return FromResult(isManifest && Manifest is not null ? new HttpResponseMessage(OK) { Content = new ByteArrayContent(Manifest) } : new HttpResponseMessage(NotFound));
        }
    }
}
