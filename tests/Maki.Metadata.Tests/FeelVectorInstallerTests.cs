using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Metadata.Embedding;
using Maki.Metadata.Feel;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ZstdSharp;

namespace Maki.Metadata.Tests;

public class FeelVectorInstallerTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "maki-feel-install-" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();

    public FeelVectorInstallerTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "feel-vectors.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Ignore temp cleanup failure on Windows.
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void AcceptsAFullModel()
    {
        var path = Build();
        Assert.Equal(1200, FeelVectorInstaller.ValidateStaged(path));
    }

    [Theory]
    [InlineData("user_entry")]
    [InlineData("user_state")]
    [InlineData("pending_user")]
    public void RefusesPerUserReadingTables(string table)
    {
        var path = Build(extraTable: $"CREATE TABLE {table} (user_id INTEGER)");
        var ex = Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path));
        Assert.Contains("per-user", ex.Message);
    }

    [Theory]
    [InlineData("1,2,3")]
    [InlineData("")]
    public void RefusesFoldLimitedOrUnlabeledEvaluationBuild(string fold)
    {
        var path = Build(trainingFold: fold);
        var ex = Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path));
        Assert.Contains("fold-limited", ex.Message);
    }

    [Fact]
    public void RefusesMissingDimensionBadWidthBadScaleAndTruncatedFiles()
    {
        Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(dimensions: null)));
        Assert.Contains("bytes wide", Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(vectorBytes: 7))).Message);
        Assert.Contains("bytes wide", Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(nullVectorRows: 2))).Message);
        Assert.Contains("no usable scale", Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(nullScaleRows: 3))).Message);
        Assert.Contains("no usable scale", Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(zeroScaleRows: 2))).Message);
        Assert.Contains("only 10 vectors", Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(Build(rows: 10))).Message);
    }

    [Theory]
    [InlineData("CREATE TABLE reader_stats (reader INTEGER, series INTEGER)")]
    [InlineData("CREATE VIEW extra AS SELECT id FROM item_vectors")]
    public void RefusesAnythingPastItsTwoTables(string extra)
    {
        var path = Build(extraTable: extra);
        var ex = Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path));
        Assert.Contains("more than 'item_vectors' and 'meta'", ex.Message);
    }

    [Fact]
    public void AcceptsAnIndexOnItsOwnTable()
    {
        var path = Build(extraTable: "CREATE INDEX ix_scale ON item_vectors (scale)");
        Assert.Equal(1200, FeelVectorInstaller.ValidateStaged(path));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(100000)]
    public void RefusesAnImplausibleWidth(int dimensions)
    {
        var path = Build(dimensions: dimensions, vectorBytes: Math.Min(dimensions, 64));
        var ex = Assert.Throws<InvalidOperationException>(() => FeelVectorInstaller.ValidateStaged(path));
        Assert.Contains("dimensions, outside", ex.Message);
    }

    [Fact]
    public void AcceptsTheBuiltWidth()
    {
        Assert.Equal(1200, FeelVectorInstaller.ValidateStaged(Build(dimensions: 256)));
    }

    [Fact]
    public async Task InstallsValidArtifactAndRecordsTimestamp()
    {
        Publish(Build());

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.True(result.Installed, result.Reason);
        Assert.Equal(1200, result.ItemCount);
        Assert.True(File.Exists(_dbPath));
        Assert.NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsFeelVectorsGeneratedAt));

        // Second call sees it is already current and skips downloading the archive again.
        var second = await Installer().InstallAsync(ct: CancellationToken.None);
        Assert.False(second.Installed);
        Assert.Equal("install.feelVectors.current", second.Reason);
    }

    [Fact]
    public async Task KillSwitchStopsDownloadBeforeAnyRequest()
    {
        Publish(Build());
        await _settings.SetAsync(SettingKeys.RecommendationsFeelVectors, "false");

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Equal("install.feelVectors.disabled", result.Reason);
        Assert.Equal(0, _handler.Requests);
        Assert.False(File.Exists(_dbPath));
    }

    [Fact]
    public async Task ManifestFoldLimitedBuildIsRefusedBeforeDownload()
    {
        Publish(Build(), manifestFold: "1,2,3");

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Equal("install.feelVectors.evaluationBuild", result.Reason);
        Assert.Equal(1, _handler.Requests);
        Assert.False(File.Exists(_dbPath));
    }

    [Fact]
    public async Task ChecksumMismatchRefusesInstallAndLeavesNoFile()
    {
        Publish(Build(), overrideSha: new string('0', 64));

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Contains("checksum mismatch", result.Reason);
        Assert.False(File.Exists(_dbPath));
    }

    private FeelVectorInstaller Installer()
    {
        var embOptions = new EmbeddingOptions(
            Path.Combine(_dir, "embeddings.db"), Path.Combine(_dir, "models"), Path.Combine(_dir, "cache"),
            EmbeddingModelProfile.Base);
        var dumpOptions = new MangaBakaDumpOptions(Path.Combine(_dir, "mangabaka.db"), Path.Combine(_dir, "cache"));
        var feelOptions = new FeelVectorOptions(_dbPath, Path.Combine(_dir, "staging"));
        var cache = new VectorIndexCache(
            embOptions, dumpOptions, NullLogger<VectorIndexCache>.Instance, feelOptions: feelOptions);
        return new FeelVectorInstaller(
            new StubFactory(_handler), feelOptions, cache, _settings, NullLogger<FeelVectorInstaller>.Instance);
    }

    private void Publish(string dbPath, string manifestFold = "all", string? overrideSha = null)
    {
        var archivePath = Path.Combine(_dir, "feel-vectors.db.zst");
        using (var src = File.OpenRead(dbPath))
        using (var dst = File.Create(archivePath))
        using (var comp = new CompressionStream(dst, level: 3))
        {
            src.CopyTo(comp);
        }

        var archiveBytes = File.ReadAllBytes(archivePath);
        var sha = overrideSha ?? Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var archiveUrl = "https://example.test/feel-vectors.db.zst";
        var manifest = new
        {
            schemaVersion = 1,
            itemCount = 1200,
            dimensions = 16,
            trainedReaders = 50000,
            trainingFold = manifestFold,
            generatedAt = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc),
            sizeBytes = archiveBytes.Length,
            sha256 = sha,
            url = archiveUrl,
        };
        var manifestUrl = $"https://github.com/OrbitMPGH/Maki/releases/download/{FeelVectorInstaller.ReleaseTag}/manifest.json";
        _handler.Responses[manifestUrl] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
        _handler.Responses[archiveUrl] = archiveBytes;
    }

    private string Build(
        int rows = 1200, int? dimensions = 16, string trainingFold = "all", string? extraTable = null,
        int? vectorBytes = null, int nullScaleRows = 0, int zeroScaleRows = 0, int nullVectorRows = 0)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        Execute(conn, "CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL, vec BLOB)");
        Execute(conn, "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        if (extraTable is not null)
        {
            Execute(conn, extraTable);
        }

        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO item_vectors (id, scale, vec) VALUES ($i, $s, $v)";
            var pi = cmd.Parameters.Add("$i", SqliteType.Integer);
            var ps = cmd.Parameters.Add("$s", SqliteType.Real);
            var pv = cmd.Parameters.Add("$v", SqliteType.Blob);
            for (var i = 0; i < rows; i++)
            {
                pi.Value = i + 1;
                ps.Value = i < nullScaleRows
                    ? DBNull.Value
                    : i < nullScaleRows + zeroScaleRows ? 0.0 : 0.01;
                pv.Value = i < nullVectorRows ? DBNull.Value : new byte[vectorBytes ?? dimensions ?? 16];
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        using (var meta = conn.CreateCommand())
        {
            meta.CommandText = "INSERT INTO meta (key, value) VALUES ('trainingFold', $f)";
            meta.Parameters.AddWithValue("$f", trainingFold);
            meta.ExecuteNonQuery();
        }

        if (dimensions is { } dims)
        {
            using var meta = conn.CreateCommand();
            meta.CommandText = "INSERT INTO meta (key, value) VALUES ('dimensions', $d)";
            meta.Parameters.AddWithValue("$d", dims.ToString(CultureInfo.InvariantCulture));
            meta.ExecuteNonQuery();
        }

        return path;
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private sealed class FakeAppSettings : IAppSettings
    {
        public Dictionary<string, string?> Values { get; } = new(StringComparer.Ordinal);
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string? value, CancellationToken ct = default) { Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken ct = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<Dictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult(Values.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!));
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Responses { get; } = new(StringComparer.Ordinal);
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var url = request.RequestUri?.ToString() ?? "";
            if (!Responses.TryGetValue(url, out var body))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body),
            });
        }
    }
}
