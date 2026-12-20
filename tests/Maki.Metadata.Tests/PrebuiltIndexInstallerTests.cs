namespace Maki.Metadata.Tests;
public class PrebuiltIndexInstallerTests : IDisposable {
    private const int Dimensions = 8;
    private readonly TempDir _dir = new();
    private readonly string _vectorPath;
    private readonly FakeAppSettings _settings = new();
    private readonly EmbeddingIndexStatus _status = new();
    private readonly StubHandler _handler = new();
    public PrebuiltIndexInstallerTests() { _vectorPath = Combine(_dir, "embeddings.db"); }
    [Fact] public async Task Installs_AValidArtifact() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version);
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        True(result.Installed, result.Reason);
        Equal(2000, result.RowCount);
        Equal(2000, Store().Count());
        NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsPrebuiltGeneratedAt));
    }
    [Theory] [InlineData("false", false)]
    [InlineData("yes", true)]
    public async Task Honours_TheDownloadKillSwitch(string stored, bool expectInstall) {
        _settings.Values[SettingKeys.RecommendationsPrebuiltEnabled] = stored;
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version);
        var installer = Installer();
        Equal(expectInstall, await installer.IsEnabledAsync(default));
        var result = await installer.InstallAsync(force: true, default);
        Equal(expectInstall, result.Installed);
        Equal(expectInstall, File.Exists(_vectorPath));
    }
    [Fact] public async Task Refuses_AnArtifactBuiltForADifferentModel() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: "some-other-model-v9");
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.prebuiltIndex.wrongModel", result.Reason);
        False(File.Exists(_vectorPath));
    }
    [Fact] public async Task Refuses_AnArtifactOfTheWrongWidth() {
        Publish(rows: 2000, dimensions: Dimensions * 2, modelVersion: EmbeddingModelProfile.Base.Version);
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.prebuiltIndex.wrongDimensions", result.Reason);
        Equivalent(new { published = Dimensions * 2, needed = Dimensions }, result.ReasonArgs);
        False(File.Exists(_vectorPath));
    }
    [Fact] public async Task Refuses_WhenTheChecksumDoesNotMatch() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version, sha256Override: new string('a', 64));
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Contains("checksum mismatch", result.Reason);
        False(File.Exists(_vectorPath));
    }
    [Fact] public async Task Refuses_WhileAnIndexingPassIsRunning() { Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version); _status.Begin(); var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Equal("install.prebuiltIndex.indexingRunning", result.Reason); }
    [Fact] public async Task Skips_WhenTheLocalIndexIsAlreadyCurrent() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version);
        var installer = Installer();
        True((await installer.InstallAsync(ct: CancellationToken.None)).Installed);
        var second = await installer.InstallAsync(ct: CancellationToken.None);
        False(second.Installed);
        Equal("install.prebuiltIndex.current", second.Reason);
    }
    [Fact] public async Task Replaces_A_local_index_built_with_another_model_version() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version);
        var installer = Installer();
        True((await installer.InstallAsync(ct: CancellationToken.None)).Installed);
        Store().SetModelVersion("previous-model");
        SqliteConnection.ClearAllPools();
        var second = await installer.InstallAsync(ct: CancellationToken.None);
        True(second.Installed, second.Reason);
        Equal(EmbeddingModelProfile.Base.Version, Store().GetModelVersion());
    }
    [Fact] public async Task Force_ReinstallsEvenWhenCurrent() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version);
        var installer = Installer();
        await installer.InstallAsync(ct: CancellationToken.None);
        var forced = await installer.InstallAsync(force: true, ct: CancellationToken.None);
        True(forced.Installed, forced.Reason);
    }
    [Fact] public async Task Refuses_AFileWhoseOwnStampNamesAnotherModel() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version, stampedModel: "some-other-model-v9");
        var result = await Installer().InstallAsync(ct: CancellationToken.None);
        False(result.Installed);
        Contains("some-other-model-v9", result.Reason);
        False(File.Exists(_vectorPath));
    }
    [Fact] public async Task Force_StillRespectsCompatibility() { Publish(rows: 2000, dimensions: Dimensions, modelVersion: "some-other-model-v9"); var result = await Installer().InstallAsync(force: true, ct: CancellationToken.None); False(result.Installed); Equal("install.prebuiltIndex.wrongModel", result.Reason); }
    [Fact] public async Task Skips_WhenEmbeddingsAreOff() {
        Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version);
        var result = await Installer(enabled: false).InstallAsync(force: true, ct: CancellationToken.None);
        False(result.Installed);
        Equal("install.prebuiltIndex.embeddingsDisabled", result.Reason);
        False(File.Exists(_vectorPath));
    }
    [Fact] public async Task Skips_WhenTheManifestIsUnreachable() { _handler.ManifestStatus = NotFound; var result = await Installer().InstallAsync(ct: CancellationToken.None); False(result.Installed); Contains("manifest", result.Reason); }
    [Fact] public async Task Tolerates_AManifestWithAByteOrderMark() { Publish(rows: 2000, dimensions: Dimensions, modelVersion: EmbeddingModelProfile.Base.Version, withBom: true); var result = await Installer().InstallAsync(ct: CancellationToken.None); True(result.Installed, result.Reason); }
    private EmbeddingOptions Options() => new(_dir, _vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = Dimensions });
    private EmbeddingStore Store() => new(Options());
    private PrebuiltIndexInstaller Installer(bool enabled = true) {
        var options = Options();
        options.Enabled = enabled;
        var cache = new VectorIndexCache(options, new MangaBaka.MangaBakaDumpOptions(Combine(_dir, "dump.db"), _dir), NullLogger<VectorIndexCache>.Instance);
        return new PrebuiltIndexInstaller(new StubHttpClientFactory(_handler), options, new EmbeddingStore(options), cache, _status, _settings, NullLogger<PrebuiltIndexInstaller>.Instance);
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int Rows, int Dimensions, string? StampedModel), (byte[] Compressed, string Sha256)> ArtifactCache = new();
    private void Publish(int rows, int dimensions, string modelVersion, string? sha256Override = null, bool withBom = false, string? stampedModel = null) {
        var (compressed, computedSha) = ArtifactCache.GetOrAdd((rows, dimensions, stampedModel), static key => { var (r, d, stamped) = key; var tempDir = Combine(GetTempPath(), "maki-prebuilt-art-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tempDir); try { var sourcePath = Combine(tempDir, "artifact.db");
                var source = new EmbeddingStore(new EmbeddingOptions(tempDir, sourcePath, tempDir, EmbeddingModelProfile.Base with { Dimensions = d }));
                source.EnsureSchema();
                var batch = new List<(long, string, float[])>(r);
                for (var i = 0; i < r; i++) {
                    var vec = new float[d];
                    vec[i % d] = 1f;
                    batch.Add((i + 1, $"h{i}", vec));
                }
                source.UpsertBatch(batch);
                if (stamped is not null) { source.SetModelVersion(stamped); }
                SqliteConnection.ClearAllPools();
                var raw = File.ReadAllBytes(sourcePath);
                using var compressor = new Compressor(1);
                var zst = compressor.Wrap(raw).ToArray();
                var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(zst));
                return (zst, sha);
            } finally {
                try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
            }
        });
        _handler.Artifact = compressed;
        var manifest = JsonSerializer.Serialize(new { modelVersion, dimensions, quantized = true, rowCount = rows, generatedAt = DateTime.UtcNow, fileName = "embeddings.db.zst", sizeBytes = compressed.Length, sha256 = sha256Override ?? computedSha, url = "https://example.test/embeddings.db.zst", });
        _handler.Manifest = withBom ? UTF8.GetPreamble().Concat(UTF8.GetBytes(manifest)).ToArray() : UTF8.GetBytes(manifest);
    }
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class StubHandler : HttpMessageHandler {
        public byte[]? Manifest { get; set; }
        public byte[]? Artifact { get; set; }
        public HttpStatusCode ManifestStatus { get; set; } = OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var isManifest = request.RequestUri!.AbsoluteUri.EndsWith(".json", OrdinalIgnoreCase);
            if (isManifest) {
                if (ManifestStatus != OK || Manifest is null) { return FromResult(new HttpResponseMessage(NotFound)); }
                return FromResult(new HttpResponseMessage(OK) { Content = new ByteArrayContent(Manifest), });
            }
            return FromResult(Artifact is null ? new HttpResponseMessage(NotFound) : new HttpResponseMessage(OK) { Content = new ByteArrayContent(Artifact) });
        }
    }
}
