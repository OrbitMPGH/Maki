using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Maki.Core.Configuration;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.PageShare;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZstdSharp;

namespace Maki.Metadata.Ranking;

/// <summary>
/// What the published manifest says about the ranker bundle. Field names match the JSON written by
/// <c>distribution/pack-ranker.cs ranker</c>.
/// </summary>
public record RankerManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }

    [JsonPropertyName("formatVersion")] public int? FormatVersion { get; init; }

    [JsonPropertyName("featureSchema")] public string? FeatureSchema { get; init; }

    [JsonPropertyName("rowCount")] public long RowCount { get; init; }

    [JsonPropertyName("generatedAt")] public DateTime? GeneratedAt { get; init; }

    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }
}

/// <summary>Outcome of one install attempt; <see cref="Reason"/> is a server message catalogue key.</summary>
public record RankerResult(bool Installed, string Reason, long? RowCount = null, object? ReasonArgs = null);

/// <summary>
/// Downloads and installs the personal-shelf ranker published alongside Maki: a small tree model
/// plus the page-share table built from its pages, in one file. Shaped like
/// <see cref="PageShareInstaller"/>, with the same refusals for per-user tables and fold-limited
/// builds.
/// <para>
/// Unlike the crowd artifacts, the model is trained with the reserved test readers held out, on
/// purpose: it is the exact model graded on those readers, and later candidates are graded against
/// it on the same readers. So the bundle's <c>reserveSpec</c> describes the model, and only its
/// page-share table, built from everyone's pages, must declare <c>pageShareReserveSpec = none</c>.
/// </para>
/// </summary>
public class RankerInstaller(
    IHttpClientFactory httpClientFactory,
    RankerOptions options,
    RankerCache cache,
    IAppSettings settings,
    ILogger<RankerInstaller> logger)
{
    public const string HttpClientName = "ranker";

    public const int SupportedSchemaVersion = RankerModel.SupportedSchemaVersion;

    public const int SupportedFormatVersion = RankerModel.SupportedFormatVersion;

    public const string ReleaseTag = "ranker-v1-latest";

    public static string DefaultManifestUrl =>
        $"https://github.com/OrbitMPGH/Maki/releases/download/{ReleaseTag}/manifest.json";

    private readonly SemaphoreSlim _installGate = new(1, 1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Kill switch, default on. Off means no download and the hand-set blend.</summary>
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        !string.Equals(await settings.GetAsync(SettingKeys.RecommendationsRanker, ct), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Installs the published bundle when it is compatible and newer than what is here.
    /// <paramref name="force"/> skips only the freshness check, never the safety ones.
    /// </summary>
    public async Task<RankerResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct))
        {
            return new RankerResult(false, "install.ranker.disabled");
        }

        var manifestUrl = await settings.GetAsync(SettingKeys.RecommendationsRankerUrl, ct);
        manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();

        var client = httpClientFactory.CreateClient(HttpClientName);
        var fetch = await ArtifactManifestCheck.FetchAsync<RankerManifest>(
            client, settings, SettingKeys.RecommendationsRankerGeneratedAt, manifestUrl,
            hasLocalArtifact: cache.HasArtifact, force, Time, ct);
        if (fetch.Status is ArtifactManifestCheck.FetchStatus.SkippedFresh or ArtifactManifestCheck.FetchStatus.NotModified)
        {
            return new RankerResult(false, "install.ranker.current");
        }

        if (fetch.Status == ArtifactManifestCheck.FetchStatus.Unavailable)
        {
            logger.LogDebug(fetch.Error, "Ranker manifest unavailable at {Url}", manifestUrl);
            return new RankerResult(false, "install.ranker.manifestUnavailable");
        }

        var manifest = fetch.Manifest;

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url))
        {
            return new RankerResult(false, "install.ranker.manifestMalformed");
        }

        if (manifest.SchemaVersion > SupportedSchemaVersion
            || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion)
            || (manifest.FeatureSchema is { } schema && !string.Equals(schema, RankerFeatureSchema.Version, StringComparison.Ordinal)))
        {
            logger.LogInformation(
                "Ignoring the published ranker: schema {Theirs}/format {FormatTheirs}/features {Features}, this build reads {Ours}/{FormatOurs}/{FeaturesOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, manifest.FeatureSchema ?? "?",
                SupportedSchemaVersion, SupportedFormatVersion, RankerFeatureSchema.Version);
            return new RankerResult(false, "install.ranker.schemaNewer");
        }

        if (manifest.RowCount < PageShareInstaller.MinRows)
        {
            return new RankerResult(false, "install.ranker.truncated");
        }

        if (!force && !await IsNewerThanLocalAsync(manifest, ct))
        {
            await ArtifactManifestCheck.RecordCheckedAsync(
                settings, SettingKeys.RecommendationsRankerGeneratedAt, manifestUrl, fetch.ETag, Time, ct);
            return new RankerResult(false, "install.ranker.current");
        }

        var stagingDir = options.StagingDirectory ?? Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath))!;
        Directory.CreateDirectory(stagingDir);
        var staging = Path.Combine(stagingDir, "ranker.db.partial");

        if (!_installGate.Wait(0))
        {
            return new RankerResult(false, "install.alreadyRunning");
        }

        try
        {
            if (!force && !await IsNewerThanLocalAsync(manifest, ct))
            {
                return new RankerResult(false, "install.ranker.current");
            }

            await DownloadAndDecompressAsync(client, manifest, staging, ct);
            var rows = ValidateStaged(staging, manifest.RowCount);

            await cache.SwapDatabaseAsync(staging, ct);
            await ArtifactManifestCheck.RecordInstalledAsync(
                settings, SettingKeys.RecommendationsRankerGeneratedAt, manifest.GeneratedAt, manifestUrl, fetch.ETag, Time, ct);

            logger.LogInformation("Installed the ranker from {Tag} (page-share table of {Rows} series)", ReleaseTag, rows);
            return new RankerResult(true, "install.ranker.installed", rows, new { rows });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ranker install failed");
            return new RankerResult(false, $"Install failed: {ex.Message}");
        }
        finally
        {
            TryDelete(staging);
            _installGate.Release();
        }
    }

    private async Task<bool> IsNewerThanLocalAsync(RankerManifest manifest, CancellationToken ct)
    {
        if (!cache.HasArtifact)
        {
            return true;
        }

        var installedAt = await settings.GetAsync(SettingKeys.RecommendationsRankerGeneratedAt, ct);
        if (!DateTime.TryParse(installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed))
        {
            return true;
        }

        return manifest.GeneratedAt is not { } published || published > installed;
    }

    private static async Task DownloadAndDecompressAsync(
        HttpClient client, RankerManifest manifest, string staging, CancellationToken ct)
    {
        using var response = await client.GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var network = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct)))
        await using (var hashing = new HashingReadStream(network, sha256))
        await using (var decompressor = new DecompressionStream(hashing))
        await using (var output = File.Create(staging))
        {
            await decompressor.CopyToAsync(output, ct);
        }

        if (string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            return;
        }

        var actual = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"checksum mismatch (expected {manifest.Sha256}, got {actual})");
        }
    }

    /// <summary>
    /// Proves the staged file is a usable bundle before it replaces the live one: no per-user tables,
    /// a model that loads and matches its recorded hash, and a whole-population page-share table.
    /// </summary>
    internal static long ValidateStaged(string staging, long advertisedRows = 0)
    {
        var rows = ValidateFile(staging, advertisedRows);

        // Parses the model and its table exactly as the cache will, so a bundle that installs also loads.
        RankerCache.Load(staging);
        return rows;
    }

    private static long ValidateFile(string staging, long advertisedRows)
    {
        using (var conn = new SqliteConnection($"Data Source={staging};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();

            ArtifactChecks.RefusePerUserTables(conn, "ranker trainer's");
            RequireOnlyBundleTables(conn);
            ArtifactChecks.RequireIntegrity(conn, "ranker");
            ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "ranker");

            if (ReadMeta(conn, "requiresMixedEase") is not ("true" or "false"))
            {
                throw new InvalidOperationException("downloaded ranker does not say whether it needs a mixed-status EASE table");
            }

            var trainingFold = ReadMeta(conn, "trainingFold");
            if (!string.Equals(trainingFold, "all", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"downloaded ranker was trained on folds '{trainingFold ?? "<unset>"}', not every training fold");
            }

            var shareFold = ReadMeta(conn, "pageShareTrainingFold");
            if (!string.Equals(shareFold, "all", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"downloaded ranker's page-share table came from folds '{shareFold ?? "<unset>"}', not every reader");
            }

            if (!string.Equals(ReadMeta(conn, "pageShareReserveSpec")?.Trim(), "none", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("downloaded ranker's page-share table does not declare that it covers every reader");
            }

            var expectedPayload = ReadMeta(conn, "payloadSha256");
            if (string.IsNullOrWhiteSpace(expectedPayload))
            {
                throw new InvalidOperationException("downloaded ranker does not record its payload hash");
            }

            using (var count = conn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM model";
                if (count.ExecuteScalar() is not long rows || rows != 1)
                {
                    throw new InvalidOperationException("downloaded ranker must hold exactly one model row");
                }
            }

            string actual;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT payload FROM model WHERE id = 1";
                var blob = cmd.ExecuteScalar() as byte[]
                    ?? throw new InvalidOperationException("downloaded ranker has no model payload");
                actual = Convert.ToHexStringLower(SHA256.HashData(blob));
                if (!string.Equals(actual, expectedPayload.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"downloaded ranker payload does not match its recorded hash (expected {expectedPayload}, got {actual})");
                }
            }

            // The table's pages must have come from this model, or it damps another engine's hubs.
            var pairedPayload = ReadMeta(conn, "pageShareRankerPayloadSha256");
            if (!string.Equals(pairedPayload?.Trim(), actual, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"downloaded ranker's page-share table was built from another model's pages ({pairedPayload ?? "<unset>"})");
            }

            return PageShareInstaller.ValidateShareTable(conn, advertisedRows);
        }
    }

    /// <summary>Only the bundle's three tables (and indexes on them) may ship: nothing from training rides along.</summary>
    private static void RequireOnlyBundleTables(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT name FROM sqlite_master
            WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('meta', 'model', 'share')
            """;
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            throw new InvalidOperationException($"downloaded ranker carries an unexpected table '{reader.GetString(0)}'");
        }
    }

    private static string? ReadMeta(SqliteConnection conn, string key)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar()?.ToString();
        }
        catch (SqliteException)
        {
            throw new InvalidOperationException("downloaded file has no meta table");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
