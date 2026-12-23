using System.Net;
using System.Text;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Metadata.Ease;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ZstdSharp;

namespace Maki.Metadata.Tests;

/// <summary>
/// The download path for <c>ease-table.db</c>: the guards it shares with the co-read installer,
/// the fold refusal it shares with the taste vectors, and the kill switch.
/// </summary>
public class EaseInstallerTests : IDisposable
{
    private readonly string _dir;
    private readonly string _tablePath;
    private readonly FakeAppSettings _settings = new();
    private readonly StubHandler _handler = new();

    public EaseInstallerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "maki-ease-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _tablePath = Path.Combine(_dir, "ease-table.db");
    }

    [Fact]
    public async Task Installs_AValidTable_AndTheCacheReadsIt()
    {
        Publish(Build());
        var cache = Cache();

        Assert.Null(await cache.GetAsync());
        var result = await Installer(cache).InstallAsync(ct: CancellationToken.None);

        Assert.True(result.Installed, result.Reason);
        Assert.Equal(EaseInstaller.MinWeights, result.WeightCount);
        Assert.NotNull(_settings.Values.GetValueOrDefault(SettingKeys.RecommendationsEaseGeneratedAt));
        var table = await cache.GetAsync();
        Assert.NotNull(table);
        Assert.Equal(EaseInstaller.MinWeights, table.WeightCount);
    }

    [Fact]
    public async Task TheKillSwitch_StopsTheDownload_BeforeAnyRequest()
    {
        Publish(Build());
        await _settings.SetAsync(SettingKeys.RecommendationsEase, "false");

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Equal("install.ease.disabled", result.Reason);
        Assert.Equal(0, _handler.Requests);
        Assert.False(File.Exists(_tablePath));
    }

    [Fact]
    public async Task AMissingManifest_IsTheNormalState_NotAnError()
    {
        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Equal("install.ease.manifestUnavailable", result.Reason);
    }

    [Fact]
    public async Task AFoldLimitedManifest_IsRefused_WithoutDownloading()
    {
        Publish(Build(), manifestFold: "1,2,3");

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.Equal("install.ease.evaluationBuild", result.Reason);
        Assert.Equal(1, _handler.Requests);
    }

    [Fact]
    public async Task AFileThatDoesNotSayWhoItWasTrainedOn_IsRefused()
    {
        Publish(Build(trainingFold: ""));

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Contains("which readers", result.Reason);
        Assert.False(File.Exists(_tablePath));
    }

    [Fact]
    public async Task AFoldLimitedFile_IsRefused_EvenWhenTheManifestSaysAll()
    {
        Publish(Build(trainingFold: "1,2,3"));

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Contains("fold-limited", result.Reason);
        Assert.False(File.Exists(_tablePath));
    }

    [Fact]
    public async Task AFileHoldingPerUserReadingRows_IsRefused()
    {
        Publish(Build(extraTable: "CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, status TEXT)"));

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Contains("per-user reading tables", result.Reason);
        Assert.False(File.Exists(_tablePath));
    }

    [Fact]
    public async Task AChecksumMismatch_IsRefused()
    {
        Publish(Build(), sha256: new string('0', 64));

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.Contains("checksum mismatch", result.Reason);
        Assert.False(File.Exists(_tablePath));
    }

    [Fact]
    public async Task ANewerSchema_IsRefused()
    {
        Publish(Build(), schemaVersion: EaseInstaller.SupportedSchemaVersion + 1);

        Assert.Equal("install.ease.schemaNewer", (await Installer().InstallAsync(ct: CancellationToken.None)).Reason);
    }

    [Fact]
    public async Task ATruncatedManifest_IsRefused()
    {
        Publish(Build(), advertised: 10);

        Assert.Equal("install.ease.truncated", (await Installer().InstallAsync(ct: CancellationToken.None)).Reason);
    }

    [Fact]
    public async Task ASecondRun_IsCurrent_UnlessForced()
    {
        Publish(Build());
        var installer = Installer();
        Assert.True((await installer.InstallAsync(ct: CancellationToken.None)).Installed);

        Assert.Equal("install.ease.current", (await installer.InstallAsync(ct: CancellationToken.None)).Reason);
        Assert.True((await installer.InstallAsync(force: true, ct: CancellationToken.None)).Installed);
    }

    [Fact]
    public void ValidateStaged_RefusesASmallFile_SelfWeightsAndEmptyWeights()
    {
        Assert.Contains("only 10 weights", Assert.Throws<InvalidOperationException>(
            () => EaseInstaller.ValidateStaged(Build(rows: 10))).Message);
        Assert.Contains("self-weights", Assert.Throws<InvalidOperationException>(
            () => EaseInstaller.ValidateStaged(Build(selfRows: 2))).Message);
        Assert.Contains("missing, zero or non-finite", Assert.Throws<InvalidOperationException>(
            () => EaseInstaller.ValidateStaged(Build(zeroRows: 2))).Message);
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e300)]
    public void ValidateStaged_RefusesWeightsTheTableWouldDrop(double bad)
    {
        Assert.Contains("non-finite", Assert.Throws<InvalidOperationException>(
            () => EaseInstaller.ValidateStaged(Build(badRows: 2, badWeight: bad))).Message);
    }

    [Fact]
    public void ValidateStaged_RefusesAFileWithNoWeightTable()
    {
        var path = Path.Combine(_dir, "empty.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            Execute(conn, "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        }

        Assert.Contains("'weight'", Assert.Throws<InvalidOperationException>(() => EaseInstaller.ValidateStaged(path)).Message);
    }

    private const string FactorTable = """
        CREATE TABLE factor (item_id INTEGER PRIMARY KEY, gain REAL NOT NULL, vec BLOB NOT NULL);
        INSERT INTO factor VALUES (1, 1.0, x'003C0000'), (1000000, 0.5, x'0000003C'), (2000000, 2.0, x'003C003C');
        INSERT INTO meta VALUES ('factorDims', '2'), ('factorUnobserved', '0.1'), ('factorRidge', '0.003'),
            ('factorTrainItems', '3'), ('factorSeedScale', '1');
        """;

    [Fact]
    public async Task ATableWithFactors_InstallsWithThem()
    {
        Publish(Build(extraTable: FactorTable));
        var cache = Cache();

        var result = await Installer(cache).InstallAsync(ct: CancellationToken.None);

        Assert.True(result.Installed, result.Reason);
        var table = (await cache.GetAsync())!;
        Assert.Equal(3, table.Factors!.Count);
        Assert.Equal(EaseInstaller.MinWeights, table.WeightCount);
    }

    [Theory]
    [InlineData("UPDATE factor SET vec = x'003C' WHERE item_id = 1", "2 bytes")]
    [InlineData("UPDATE factor SET vec = x'007C0000' WHERE item_id = 1", "non-finite")]
    [InlineData("DELETE FROM factor WHERE item_id = 1", "trained on 3")]
    [InlineData("DELETE FROM meta WHERE key = 'factorUnobserved'", "settings")]
    public async Task ATableWithDamagedFactors_IsRefused(string damage, string says)
    {
        Publish(Build(extraTable: FactorTable + damage));

        var result = await Installer().InstallAsync(ct: CancellationToken.None);

        Assert.False(result.Installed);
        Assert.Contains(says, result.Reason);
        Assert.False(File.Exists(_tablePath));
    }

    /// <summary>
    /// A seven-weight table as the build before the factors wrote it ("MKCEASE3"), made with that build,
    /// and the scores that build gave for it.
    /// </summary>
    private static readonly byte[] WeightsOnlyFile = Convert.FromBase64String(
        "TUtDRUFTRTMKZHVyYWJsZTp2MQMAAAAAAAAAAAAAAABlAAAAAAAAAGYAAAAAAAAAZwAAAAAAAAAEAAAAAAAAAAAAAAADAAAABQAAAAcAAAAGAAAA"
        + "AAAAAAAAAAAAAAAAZgAAAAAAAABuAAAAAAAAAG8AAAAAAAAAcAAAAAAAAABxAAAAAAAAAHIAAAAAAAAAAQcAAAAAAAAAAAAAAAAAAAEAAgADAAEA"
        + "BAAAAAUABwAAAAAAAAAAAAAAAAAAAAAAzczMPs3MzL3NzEw+zczMPZqZmT4AAAA/AACAPoBhrDgLX99IAQBJRFhJRU5ELg==");

    private static readonly Dictionary<long, double> WeightsOnlyScores = new()
    {
        [110] = 0.9000000134110451,
        [111] = -0.20000000298023224,
        [112] = 0.4000000059604645,
        [113] = 0.30000001192092896,
        [114] = 1,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATableFromBeforeTheFactors_IsReadAndKept_WhetherAPageOrTheDailyJobComesFirst(bool jobFirst)
    {
        var cache = Cache();
        await PlaceInstalledFileAsync(cache, WeightsOnlyFile);
        Publish(Build());

        if (jobFirst)
        {
            Assert.Equal("install.ease.current", (await Installer(cache).InstallAsync()).Reason);
        }

        var table = await cache.GetAsync();

        Assert.NotNull(table);
        Assert.False(table.CompletionOnly);
        Assert.Null(table.Factors);
        Assert.Equal(new DateTime(2026, 12, 21, 2, 36, 31, DateTimeKind.Utc), table.GeneratedAt);
        var seedWeights = new Dictionary<long, double> { [101] = 1, [102] = 0.5, [103] = 2 };
        Assert.Equal(WeightsOnlyScores, EaseScorer.Score(table, seedWeights.Keys, seedWeights, EaseTuning.Default));
        Assert.Equal(WeightsOnlyFile, await File.ReadAllBytesAsync(cache.DurablePath));
        Assert.Equal("install.ease.current", (await Installer(cache).InstallAsync()).Reason);
    }

    [Theory]
    [InlineData("layout", false)]
    [InlineData("layout", true)]
    [InlineData("cut short", false)]
    [InlineData("cut short", true)]
    [InlineData("damaged inside", false)]
    public async Task ATableThisBuildCannotRead_CountsAsMissing_AndIsFetchedAgain(string what, bool jobFirst)
    {
        var file = WeightsOnlyFile.ToArray();
        switch (what)
        {
            case "layout":
                file[7] = (byte)'9';
                break;
            case "cut short":
                file = file[..^20];
                break;
            default:
                file[20] = 200;
                break;
        }

        var cache = Cache();
        await PlaceInstalledFileAsync(cache, file);
        Publish(Build());

        if (!jobFirst)
        {
            Assert.Null(await cache.GetAsync());
            // Another build may still read its own layout; a damaged file is no use to anyone.
            Assert.Equal(what == "layout", File.Exists(cache.DurablePath));
        }

        Assert.False(cache.HasArtifact);
        var result = await Installer(cache).InstallAsync();

        Assert.True(result.Installed, result.Reason);
        Assert.Equal(EaseInstaller.MinWeights, (await cache.GetAsync())!.WeightCount);
    }

    [Fact]
    public async Task ATableInAnotherLayout_DoesNotHideADatabaseBesideIt()
    {
        var cache = Cache();
        File.Copy(Build(), _tablePath);
        var file = WeightsOnlyFile.ToArray();
        file[7] = (byte)'9';
        await PlaceInstalledFileAsync(cache, file);
        File.SetLastWriteTimeUtc(cache.DurablePath, DateTime.UtcNow.AddMinutes(1));

        Assert.True(cache.HasArtifact);
        Assert.Equal(EaseInstaller.MinWeights, (await cache.GetAsync())!.WeightCount);
        Assert.True(File.Exists(cache.DurablePath));
    }

    [Fact]
    public async Task ADamagedDatabase_IsReplacedOnceALoadHasFailed()
    {
        var cache = Cache();
        await File.WriteAllTextAsync(_tablePath, "this is not a sqlite file");
        await _settings.SetAsync(SettingKeys.RecommendationsEaseGeneratedAt, DateTime.UtcNow.AddDays(1).ToString("O"));
        Publish(Build());

        Assert.False((await Installer(cache).InstallAsync()).Installed);
        Assert.Null(await cache.GetAsync());

        var result = await Installer(cache).InstallAsync();
        Assert.True(result.Installed, result.Reason);
        Assert.NotNull(await cache.GetAsync());
    }

    [Fact]
    public async Task ATableThatCannotBeReadForAMoment_IsKept()
    {
        var cache = Cache();
        await PlaceInstalledFileAsync(cache, WeightsOnlyFile);
        // Stops readers and not a deletion: on Windows an unshared file could not be deleted either.
        var share = OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None;
        using (new FileStream(cache.DurablePath, FileMode.Open, FileAccess.Read, share))
        {
            Assert.Null(await cache.GetAsync());
        }

        Assert.Equal(WeightsOnlyFile, await File.ReadAllBytesAsync(cache.DurablePath));
        // The failed read is remembered for some minutes, by the cache that made it.
        Assert.NotNull(await Cache().GetAsync());

        // The job replaces the file when that cache has not managed to read it since.
        Publish(Build());
        Assert.False(cache.HasArtifact);
        var result = await Installer(cache).InstallAsync();
        Assert.True(result.Installed, result.Reason);
        Assert.True(cache.HasArtifact);
        Assert.NotNull(await cache.GetAsync());
    }

    /// <summary>An installed file as new as anything published, so only its readability can cause a download.</summary>
    private async Task PlaceInstalledFileAsync(EaseCache cache, byte[] file)
    {
        await File.WriteAllBytesAsync(cache.DurablePath, file);
        await _settings.SetAsync(SettingKeys.RecommendationsEaseGeneratedAt, DateTime.UtcNow.AddDays(1).ToString("O"));
    }

    private EaseCache Cache() => new(new EaseOptions(_tablePath, _dir), NullLogger<EaseCache>.Instance);

    private EaseInstaller Installer(EaseCache? cache = null) => new(
        new StubHttpClientFactory(_handler),
        new EaseOptions(_tablePath, _dir),
        cache ?? Cache(),
        _settings,
        NullLogger<EaseInstaller>.Instance);

    private static readonly Lazy<(byte[] DbBytes, byte[] ZstBytes, string ZstSha)> DefaultArtifact = new(() =>
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"maki-ease-default-{Guid.NewGuid():N}.db");
        try
        {
            BuildDbFile(tempPath, EaseInstaller.MinWeights, "all", null, 0, 0, 0, 0);
            var dbBytes = File.ReadAllBytes(tempPath);
            using var compressor = new Compressor(1);
            var zstBytes = compressor.Wrap(dbBytes).ToArray();
            var zstSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(zstBytes));
            return (dbBytes, zstBytes, zstSha);
        }
        finally
        {
            try { File.Delete(tempPath); } catch (IOException) { }
        }
    });

    private string? _lastDefaultPath;

    private string Build(
        long rows = EaseInstaller.MinWeights, string trainingFold = "all", string? extraTable = null,
        int selfRows = 0, int zeroRows = 0, int badRows = 0, double badWeight = 0)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        if (rows == EaseInstaller.MinWeights && trainingFold == "all" && extraTable is null
            && selfRows == 0 && zeroRows == 0 && badRows == 0)
        {
            File.WriteAllBytes(path, DefaultArtifact.Value.DbBytes);
            _lastDefaultPath = path;
            return path;
        }

        BuildDbFile(path, rows, trainingFold, extraTable, selfRows, zeroRows, badRows, badWeight);
        return path;
    }

    private static void BuildDbFile(
        string path, long rows, string trainingFold, string? extraTable,
        int selfRows, int zeroRows, int badRows, double badWeight)
    {
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            Execute(conn, "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;");
            Execute(conn, """
                CREATE TABLE weight (
                    seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL,
                    PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """);
            if (extraTable is not null)
            {
                Execute(conn, extraTable);
            }

            using (var tx = conn.BeginTransaction())
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO weight VALUES ($s, $t, $w)";
                var s = cmd.Parameters.Add("$s", SqliteType.Integer);
                var t = cmd.Parameters.Add("$t", SqliteType.Integer);
                var w = cmd.Parameters.Add("$w", SqliteType.Real);
                for (var i = 0L; i < rows; i++)
                {
                    s.Value = (i / 100) + 1;
                    t.Value = 1_000_000 + (i % 100);
                    w.Value = i < zeroRows ? 0.0 : i < zeroRows + badRows ? badWeight : (i % 2 == 0 ? 0.01 : -0.01);
                    cmd.ExecuteNonQuery();
                }

                for (var i = 0; i < selfRows; i++)
                {
                    s.Value = 5_000_000 + i;
                    t.Value = 5_000_000 + i;
                    w.Value = 0.5;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }

            using var meta = conn.CreateCommand();
            meta.CommandText = "INSERT INTO meta VALUES ('schemaVersion', '1'), ('trainingFold', $f), ('generatedAt', $g)";
            meta.Parameters.AddWithValue("$f", trainingFold);
            meta.Parameters.AddWithValue("$g", DateTime.UtcNow.ToString("O"));
            meta.ExecuteNonQuery();
        }
    }

    private void Publish(
        string path, string manifestFold = "all", string? sha256 = null, int schemaVersion = 1, long? advertised = null)
    {
        byte[] compressed;
        string defaultSha;
        if (string.Equals(path, _lastDefaultPath, StringComparison.Ordinal))
        {
            compressed = DefaultArtifact.Value.ZstBytes;
            defaultSha = DefaultArtifact.Value.ZstSha;
        }
        else
        {
            using var compressor = new Compressor(1);
            compressed = compressor.Wrap(File.ReadAllBytes(path)).ToArray();
            defaultSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(compressed));
        }
        _handler.Artifact = compressed;
        _handler.Manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion,
            weightCount = advertised ?? EaseInstaller.MinWeights,
            itemCount = 20000,
            trainedReaders = 20179,
            trainingFold = manifestFold,
            generatedAt = DateTime.UtcNow,
            sizeBytes = compressed.Length,
            sha256 = sha256 ?? defaultSha,
            url = "https://example.test/ease-table.db.zst",
        }));
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public byte[]? Manifest { get; set; }

        public byte[]? Artifact { get; set; }

        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            var body = request.RequestUri!.AbsoluteUri.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? Manifest : Artifact;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }
}
