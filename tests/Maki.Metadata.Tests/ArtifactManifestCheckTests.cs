using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.PageShare;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ZstdSharp;

namespace Maki.Metadata.Tests;

/// <summary>
/// Warm-start freshness gate and conditional ETag handling for prebuilt artifact installers:
/// skips redundant <c>manifest.json</c> HTTP fetches inside the 12-hour window while bypassing
/// immediately when missing, damaged/failed, expired, URL-changed, or forced.
/// </summary>
public sealed class ArtifactManifestCheckTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "maki-manifest-gate-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAppSettings _settings = new();

    public ArtifactManifestCheckTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class AdjustableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ETagHandler : HttpMessageHandler
    {
        public byte[]? Manifest { get; set; }
        public byte[]? Artifact { get; set; }
        public string? ETag { get; set; }
        public int ManifestRequests { get; private set; }
        public int ArtifactRequests { get; private set; }
        public List<string?> SeenIfNoneMatch { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsoluteUri.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                ManifestRequests++;
                var ifNoneMatch = request.Headers.IfNoneMatch.Count > 0
                    ? request.Headers.IfNoneMatch.ToString()
                    : null;
                SeenIfNoneMatch.Add(ifNoneMatch);

                if (ETag is not null && string.Equals(ifNoneMatch, ETag, StringComparison.Ordinal))
                {
                    var notModified = new HttpResponseMessage(HttpStatusCode.NotModified);
                    notModified.Headers.ETag = EntityTagHeaderValue.Parse(ETag);
                    return Task.FromResult(notModified);
                }

                if (Manifest is null)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Manifest),
                };
                if (ETag is not null)
                {
                    ok.Headers.ETag = EntityTagHeaderValue.Parse(ETag);
                }

                return Task.FromResult(ok);
            }

            ArtifactRequests++;
            return Task.FromResult(Artifact is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Artifact) });
        }
    }

    [Fact]
    public async Task EaseInstaller_WarmStartWithinWindow_SkipsHttp_AndBypassesOnExpiryForceFailureOrMissing()
    {
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var handler = new ETagHandler { ETag = "\"ease-v1\"" };
        PublishEase(handler, clock.Now.UtcDateTime);

        var dbPath = Path.Combine(_dir, "ease-table.db");
        var options = new EaseOptions(dbPath, _dir);
        var cache = new EaseCache(options, NullLogger<EaseCache>.Instance);
        EaseInstaller MakeInstaller() => new(
            new StubHttpClientFactory(handler), options, cache, _settings, NullLogger<EaseInstaller>.Instance)
        {
            Time = clock,
        };

        // Cold install fetches manifest + artifact.
        var first = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.True(first.Installed, first.Reason);
        Assert.Equal(1, handler.ManifestRequests);
        Assert.Equal(1, handler.ArtifactRequests);

        // Warm restart 2 hours later skips manifest HTTP fetch completely.
        clock.Now = clock.Now.AddHours(2);
        var warm = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(warm.Installed);
        Assert.Equal("install.ease.current", warm.Reason);
        Assert.Equal(1, handler.ManifestRequests);

        // After 12+ hours, polls with If-None-Match and honours 304 Not Modified.
        clock.Now = clock.Now.AddHours(11);
        var rechecked = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(rechecked.Installed);
        Assert.Equal("install.ease.current", rechecked.Reason);
        Assert.Equal(2, handler.ManifestRequests);
        Assert.Equal("\"ease-v1\"", handler.SeenIfNoneMatch[^1]);
        Assert.Equal(1, handler.ArtifactRequests);

        // Another warm restart 1 hour after 304 skips HTTP again.
        clock.Now = clock.Now.AddHours(1);
        var after304 = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(after304.Installed);
        Assert.Equal("install.ease.current", after304.Reason);
        Assert.Equal(2, handler.ManifestRequests);

        // force: true always bypasses both the freshness window and If-None-Match.
        var forced = await MakeInstaller().InstallAsync(force: true, ct: CancellationToken.None);
        Assert.True(forced.Installed, forced.Reason);
        Assert.Equal(3, handler.ManifestRequests);
        Assert.Null(handler.SeenIfNoneMatch[^1]);
        Assert.Equal(2, handler.ArtifactRequests);

        // Missing artifact immediately bypasses the freshness window.
        SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
        Assert.False(cache.HasArtifact);
        var missing = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.True(missing.Installed, missing.Reason);
        Assert.Equal(4, handler.ManifestRequests);
        Assert.Equal(3, handler.ArtifactRequests);

        // Damaged file that fails to load makes HasArtifact false and immediately bypasses the window.
        SqliteConnection.ClearAllPools();
        await File.WriteAllTextAsync(dbPath, "corrupted");
        Assert.Null(await cache.GetAsync());
        Assert.False(cache.HasArtifact);
        var repaired = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.True(repaired.Installed, repaired.Reason);
        Assert.Equal(5, handler.ManifestRequests);
        Assert.Equal(4, handler.ArtifactRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PageShareInstaller_TextAndFeel_SkipsWithinWindow_AndBypassesOnUrlChange(bool feel)
    {
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var handler = new ETagHandler { ETag = feel ? "\"ps-feel-1\"" : "\"ps-text-1\"" };
        PublishPageShare(handler, clock.Now.UtcDateTime);

        var dbPath = Path.Combine(_dir, feel ? "page-share-feel.db" : "page-share.db");
        var options = new PageShareOptions(dbPath, _dir, Feel: feel);
        var cache = new PageShareCache(options, NullLogger<PageShareCache>.Instance);
        PageShareInstaller MakeInstaller() => new(
            new StubHttpClientFactory(handler), options, cache, _settings, NullLogger<PageShareInstaller>.Instance)
        {
            Time = clock,
        };

        Assert.True((await MakeInstaller().InstallAsync(ct: CancellationToken.None)).Installed);
        Assert.Equal(1, handler.ManifestRequests);

        // Within window: 0 HTTP requests.
        clock.Now = clock.Now.AddHours(6);
        var warm = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(warm.Installed);
        Assert.Equal("install.pageShare.current", warm.Reason);
        Assert.Equal(1, handler.ManifestRequests);

        // Changing the override URL immediately bypasses the cached stamp for the old URL.
        var urlKey = feel ? SettingKeys.RecommendationsPageShareFeelUrl : SettingKeys.RecommendationsPageShareUrl;
        await _settings.SetAsync(urlKey, "https://mirror.example.test/manifest.json");
        var moved = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(moved.Installed);
        Assert.Equal("install.pageShare.current", moved.Reason);
        Assert.Equal(2, handler.ManifestRequests);
        Assert.Null(handler.SeenIfNoneMatch[^1]);

        // Subsequent warm run against the new URL skips again.
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal("install.pageShare.current", (await MakeInstaller().InstallAsync(ct: CancellationToken.None)).Reason);
        Assert.Equal(2, handler.ManifestRequests);
    }

    [Fact]
    public async Task FeelVectorInstaller_SkipsWithinWindow_AndBypassesWhenLayerLoadFailed()
    {
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var handler = new ETagHandler { ETag = "\"feel-1\"" };
        PublishFeel(handler, clock.Now.UtcDateTime);

        var embOptions = new EmbeddingOptions(
            Path.Combine(_dir, "embeddings.db"), Path.Combine(_dir, "models"), _dir,
            EmbeddingModelProfile.Base with { Dimensions = 8 });
        var dumpOptions = new MangaBakaDumpOptions(Path.Combine(_dir, "mangabaka.db"), _dir);
        var feelPath = Path.Combine(_dir, "feel-vectors.db");
        var feelOptions = new FeelVectorOptions(feelPath, _dir);
        var indexCache = new VectorIndexCache(
            embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, feelOptions: feelOptions);

        FeelVectorInstaller MakeInstaller() => new(
            new StubHttpClientFactory(handler), feelOptions, indexCache, _settings, NullLogger<FeelVectorInstaller>.Instance)
        {
            Time = clock,
        };

        Assert.True((await MakeInstaller().InstallAsync(ct: CancellationToken.None)).Installed);
        Assert.Equal(1, handler.ManifestRequests);

        // Warm restart within window skips HTTP.
        clock.Now = clock.Now.AddHours(4);
        var warm = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(warm.Installed);
        Assert.Equal("install.feelVectors.current", warm.Reason);
        Assert.Equal(1, handler.ManifestRequests);

        // Record a layer load failure on the active path -> must bypass freshness window immediately.
        await File.WriteAllTextAsync(feelPath, "not sqlite");
        indexCache.RecordLayerLoadFailureForTest(feelPath);
        Assert.True(indexCache.LayerLoadFailed(feelOptions.ActivePath));

        var repaired = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.True(repaired.Installed, repaired.Reason);
        Assert.Equal(2, handler.ManifestRequests);
        Assert.Equal(2, handler.ArtifactRequests);
    }

    [Fact]
    public async Task PrebuiltIndexInstaller_SkipsWithinWindow_AndBypassesOnModelVersionChange()
    {
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var handler = new ETagHandler { ETag = "\"emb-v1\"" };
        PublishPrebuilt(handler, clock.Now.UtcDateTime);

        var vectorPath = Path.Combine(_dir, "embeddings.db");
        var embOptions = new EmbeddingOptions(
            _dir, vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 8 });
        var dumpOptions = new MangaBakaDumpOptions(Path.Combine(_dir, "mangabaka.db"), _dir);
        var store = new EmbeddingStore(embOptions);
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance);
        var status = new EmbeddingIndexStatus();

        PrebuiltIndexInstaller MakeInstaller() => new(
            new StubHttpClientFactory(handler), embOptions, store, cache, status, _settings,
            NullLogger<PrebuiltIndexInstaller>.Instance)
        {
            Time = clock,
        };

        Assert.True((await MakeInstaller().InstallAsync(ct: CancellationToken.None)).Installed);
        Assert.Equal(1, handler.ManifestRequests);

        // Warm restart within window skips HTTP.
        clock.Now = clock.Now.AddHours(3);
        var warm = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(warm.Installed);
        Assert.Equal(PrebuiltIndexInstaller.CurrentReason, warm.Reason);
        Assert.Equal(1, handler.ManifestRequests);

        // Model upgrade changes local model version -> must bypass freshness window immediately.
        store.SetModelVersion("older-model");
        SqliteConnection.ClearAllPools();
        var upgraded = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.True(upgraded.Installed, upgraded.Reason);
        Assert.Equal(2, handler.ManifestRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrebuiltIndexInstaller_CorruptEmbeddingsDb_BypassesGateAndRepairs(bool force)
    {
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var handler = new ETagHandler { ETag = "\"emb-v1\"" };
        PublishPrebuilt(handler, clock.Now.UtcDateTime);

        var vectorPath = Path.Combine(_dir, "embeddings.db");
        var embOptions = new EmbeddingOptions(
            _dir, vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 8 });
        var dumpOptions = new MangaBakaDumpOptions(Path.Combine(_dir, "mangabaka.db"), _dir);
        var store = new EmbeddingStore(embOptions);
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance);
        var status = new EmbeddingIndexStatus();

        PrebuiltIndexInstaller MakeInstaller() => new(
            new StubHttpClientFactory(handler), embOptions, store, cache, status, _settings,
            NullLogger<PrebuiltIndexInstaller>.Instance)
        {
            Time = clock,
        };

        Assert.True((await MakeInstaller().InstallAsync(ct: CancellationToken.None)).Installed);
        Assert.Equal(1, handler.ManifestRequests);
        Assert.Equal(1, handler.ArtifactRequests);

        // Corrupt embeddings.db inside the 12-hour freshness window.
        SqliteConnection.ClearAllPools();
        await File.WriteAllTextAsync(vectorPath, "corrupted sqlite bytes");
        clock.Now = clock.Now.AddHours(1);

        var repaired = await MakeInstaller().InstallAsync(force: force, ct: CancellationToken.None);
        Assert.True(repaired.Installed, repaired.Reason);
        Assert.Equal(2, handler.ManifestRequests);
        Assert.Null(handler.SeenIfNoneMatch[^1]);
        Assert.Equal(2, handler.ArtifactRequests);
        Assert.Equal(1200, store.Count());
    }

    [Fact]
    public async Task PrebuiltIndexInstaller_PrunedLocalIndex_InvalidatesEtagAndInstallsPublished()
    {
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var handler = new ETagHandler { ETag = "\"emb-1200\"" };
        PublishPrebuilt(handler, clock.Now.UtcDateTime);

        var vectorPath = Path.Combine(_dir, "embeddings.db");
        var embOptions = new EmbeddingOptions(
            _dir, vectorPath, _dir, EmbeddingModelProfile.Base with { Dimensions = 8 });
        var dumpOptions = new MangaBakaDumpOptions(Path.Combine(_dir, "mangabaka.db"), _dir);
        var store = new EmbeddingStore(embOptions);
        var cache = new VectorIndexCache(embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance);
        var status = new EmbeddingIndexStatus();

        // Seed a local index with 1,300 rows (larger than the 1,200-row published manifest).
        store.EnsureSchema();
        var batch = new List<(long, string, float[])>(1300);
        for (var i = 0; i < 1300; i++)
        {
            var vec = new float[8];
            vec[i % 8] = 1f;
            batch.Add((i + 1, $"local-{i}", vec));
        }

        store.UpsertBatch(batch);
        store.SetModelVersion(EmbeddingModelProfile.Base.Version);
        Assert.Equal(1300, store.Count());

        PrebuiltIndexInstaller MakeInstaller() => new(
            new StubHttpClientFactory(handler), embOptions, store, cache, status, _settings,
            NullLogger<PrebuiltIndexInstaller>.Instance)
        {
            Time = clock,
        };

        // First check fetches manifest, sees 1,300 >= 1,200, and stamps ETag + local state.
        var first = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.False(first.Installed);
        Assert.Equal(PrebuiltIndexInstaller.CurrentReason, first.Reason);
        Assert.Equal(1, handler.ManifestRequests);
        Assert.Equal(0, handler.ArtifactRequests);

        // Warm check while still at 1,300 rows skips HTTP.
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(PrebuiltIndexInstaller.CurrentReason, (await MakeInstaller().InstallAsync(ct: CancellationToken.None)).Reason);
        Assert.Equal(1, handler.ManifestRequests);

        // Local index is pruned down to 1,100 rows while server keeps the exact same ETag.
        store.PruneExcept(Enumerable.Range(1, 1100).Select(i => (long)i).ToList());
        Assert.Equal(1100, store.Count());

        // Even inside the freshness window (and without sending If-None-Match), the installer
        // re-fetches the manifest and installs the 1,200-row published artifact.
        var reinstalled = await MakeInstaller().InstallAsync(ct: CancellationToken.None);
        Assert.True(reinstalled.Installed, reinstalled.Reason);
        Assert.Equal(1200, reinstalled.RowCount);
        Assert.Equal(2, handler.ManifestRequests);
        Assert.Null(handler.SeenIfNoneMatch[^1]);
        Assert.Equal(1, handler.ArtifactRequests);
        Assert.Equal(1200, store.Count());
    }

    private sealed class StallingBodyContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await Task.Delay(Timeout.InfiniteTimeSpan);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StallingBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StallingBodyContent(),
            });
    }

    [Fact]
    public async Task FetchAsync_StalledManifestBody_TimesOutAsUnavailable()
    {
        using var handler = new StallingBodyHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(150) };
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));

        var result = await ArtifactManifestCheck.FetchAsync<PrebuiltIndexManifest>(
            client, _settings, SettingKeys.RecommendationsPrebuiltGeneratedAt,
            "https://example.test/manifest.json", hasLocalArtifact: false, force: false, clock, CancellationToken.None,
            requireInstalledAt: false);

        Assert.Equal(ArtifactManifestCheck.FetchStatus.Unavailable, result.Status);
        Assert.IsType<TaskCanceledException>(result.Error);
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task FetchAsync_CallerCancellation_PropagatesOperationCanceledException()
    {
        using var handler = new BlockingHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArtifactManifestCheck.FetchAsync<PrebuiltIndexManifest>(
                client, _settings, SettingKeys.RecommendationsPrebuiltGeneratedAt,
                "https://example.test/manifest.json", hasLocalArtifact: false, force: false, clock, cts.Token,
                requireInstalledAt: false));
    }

    [Fact]
    public async Task FetchAsync_BackwardsClockSkewAndMalformedStamps_DoNotSkipFresh()
    {
        var clock = new AdjustableTime(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var handler = new ETagHandler { ETag = "\"v1\"" };
        PublishPrebuilt(handler, clock.Now.UtcDateTime);
        using var client = new HttpClient(handler, disposeHandler: false);
        const string url = "https://example.test/manifest.json";
        const string key = SettingKeys.RecommendationsPrebuiltGeneratedAt;

        // Record a valid stamp at 10:00 UTC, then move the clock backwards to 09:00 UTC.
        await ArtifactManifestCheck.RecordCheckedAsync(_settings, key, url, "\"v1\"", clock, CancellationToken.None);
        clock.Now = clock.Now.AddHours(-1);

        var skewed = await ArtifactManifestCheck.FetchAsync<PrebuiltIndexManifest>(
            client, _settings, key, url, hasLocalArtifact: true, force: false, clock, CancellationToken.None,
            requireInstalledAt: false);
        Assert.Equal(ArtifactManifestCheck.FetchStatus.NotModified, skewed.Status);
        Assert.Equal(1, handler.ManifestRequests);
        Assert.Equal("\"v1\"", handler.SeenIfNoneMatch[^1]);

        // Legacy 3-line stamp remains parseable with null localState.
        var threeLine = $"{clock.Now.UtcDateTime:O}\n{url}\n\"v1\"";
        Assert.True(ArtifactManifestCheck.TryParseStamp(threeLine, out _, out var parsedUrl, out var parsedEtag, out var parsedState));
        Assert.Equal(url, parsedUrl);
        Assert.Equal("\"v1\"", parsedEtag);
        Assert.Null(parsedState);

        // Malformed stamps are rejected and bypass cache without sending If-None-Match.
        string?[] malformed =
        [
            null,
            "",
            "   ",
            "not-a-date\nhttps://example.test/manifest.json\n\"v1\"",
            $"{clock.Now.UtcDateTime:O}",
            $"{clock.Now.UtcDateTime:O}\n   \n\"v1\"",
            $"{clock.Now.UtcDateTime:O}\n{url}\n\"v1\"\nstate\nextra-line",
        ];

        var expectedRequests = handler.ManifestRequests;
        foreach (var bad in malformed)
        {
            Assert.False(ArtifactManifestCheck.TryParseStamp(bad, out _, out _, out _, out _));
            await _settings.SetAsync(SettingKeys.ArtifactManifestCheckKey(key), bad);
            var fetched = await ArtifactManifestCheck.FetchAsync<PrebuiltIndexManifest>(
                client, _settings, key, url, hasLocalArtifact: true, force: false, clock, CancellationToken.None,
                requireInstalledAt: false);
            expectedRequests++;
            Assert.Equal(ArtifactManifestCheck.FetchStatus.Fetched, fetched.Status);
            Assert.Equal(expectedRequests, handler.ManifestRequests);
            Assert.Null(handler.SeenIfNoneMatch[^1]);
        }
    }

    private void PublishPrebuilt(ETagHandler handler, DateTime generatedAt)
    {
        var path = Path.Combine(_dir, $"emb-src-{Guid.NewGuid():N}.db");
        var source = new EmbeddingStore(new EmbeddingOptions(_dir, path, _dir, EmbeddingModelProfile.Base with { Dimensions = 8 }));
        source.EnsureSchema();
        var batch = new List<(long, string, float[])>(1200);
        for (var i = 0; i < 1200; i++)
        {
            var vec = new float[8];
            vec[i % 8] = 1f;
            batch.Add((i + 1, $"h{i}", vec));
        }

        source.UpsertBatch(batch);
        source.SetModelVersion(EmbeddingModelProfile.Base.Version);
        SqliteConnection.ClearAllPools();

        using var comp = new Compressor(1);
        var compressed = comp.Wrap(File.ReadAllBytes(path)).ToArray();
        handler.Artifact = compressed;
        handler.Manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            modelVersion = EmbeddingModelProfile.Base.Version,
            dimensions = 8,
            rowCount = 1200,
            generatedAt,
            sizeBytes = compressed.Length,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(compressed)),
            url = "https://example.test/embeddings.db.zst",
        }));
    }

    private void PublishEase(ETagHandler handler, DateTime generatedAt)
    {
        var path = Path.Combine(_dir, $"ease-src-{Guid.NewGuid():N}.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '2'), ('trainingFold', 'all');
                """;
            create.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO weight VALUES ($s, $i, 0.25)";
            var ps = ins.Parameters.Add("$s", SqliteType.Integer);
            var pi = ins.Parameters.Add("$i", SqliteType.Integer);
            for (var i = 0; i < EaseInstaller.MinWeights; i++)
            {
                ps.Value = (i / 100) + 1;
                pi.Value = 1_000_000 + (i % 100);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        SqliteConnection.ClearAllPools();
        using var comp = new Compressor(1);
        var compressed = comp.Wrap(File.ReadAllBytes(path)).ToArray();
        handler.Artifact = compressed;
        handler.Manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            formatVersion = 2,
            weightCount = EaseInstaller.MinWeights,
            itemCount = 1000,
            trainedReaders = 5000,
            trainingFold = "all",
            generatedAt,
            sizeBytes = compressed.Length,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(compressed)),
            url = "https://example.test/ease-table.db.zst",
        }));
    }

    private void PublishPageShare(ETagHandler handler, DateTime generatedAt)
    {
        var path = Path.Combine(_dir, $"ps-src-{Guid.NewGuid():N}.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '1'), ('trainingFold', 'all');
                """;
            create.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO share VALUES ($id, 0.1)";
            var id = ins.Parameters.Add("$id", SqliteType.Integer);
            for (var i = 1; i <= PageShareInstaller.MinRows; i++)
            {
                id.Value = i;
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        SqliteConnection.ClearAllPools();
        using var comp = new Compressor(1);
        var compressed = comp.Wrap(File.ReadAllBytes(path)).ToArray();
        handler.Artifact = compressed;
        handler.Manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            formatVersion = 1,
            rowCount = PageShareInstaller.MinRows,
            readers = 5000,
            trainingFold = "all",
            generatedAt,
            sizeBytes = compressed.Length,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(compressed)),
            url = "https://example.test/page-share.db.zst",
        }));
    }

    private void PublishFeel(ETagHandler handler, DateTime generatedAt)
    {
        var path = Path.Combine(_dir, $"feel-src-{Guid.NewGuid():N}.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '1'), ('trainingFold', 'all'), ('dimensions', '16');
                """;
            create.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO item_vectors VALUES ($id, 0.01, $vec)";
            var id = ins.Parameters.Add("$id", SqliteType.Integer);
            ins.Parameters.AddWithValue("$vec", new byte[16]);
            for (var i = 1; i <= 1200; i++)
            {
                id.Value = i;
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        SqliteConnection.ClearAllPools();
        using var comp = new Compressor(1);
        var compressed = comp.Wrap(File.ReadAllBytes(path)).ToArray();
        handler.Artifact = compressed;
        handler.Manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            formatVersion = 1,
            itemCount = 1200,
            dimensions = 16,
            trainedReaders = 5000,
            trainingFold = "all",
            generatedAt,
            sizeBytes = compressed.Length,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(compressed)),
            url = "https://example.test/feel-vectors.db.zst",
        }));
    }
}
