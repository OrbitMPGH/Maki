using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Maki.Core.Configuration;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZstdSharp;

namespace Maki.Metadata.Feel;

public record FeelVectorManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }

    [JsonPropertyName("formatVersion")] public int? FormatVersion { get; init; }

    [JsonPropertyName("bundleVersion")] public string? BundleVersion { get; init; }

    [JsonPropertyName("reserveSpec")] public string? ReserveSpec { get; init; }

    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }

    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }

    [JsonPropertyName("trainedReaders")] public long TrainedReaders { get; init; }

    /// <summary>
    /// Which reader folds the training pairs came from. Only <c>all</c> is publishable; any other
    /// value (or none) is refused so an evaluation build never ships to real installs.
    /// </summary>
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }

    [JsonPropertyName("generatedAt")] public DateTime? GeneratedAt { get; init; }

    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("compact")] public CompactArtifactManifest? Compact { get; init; }
}

/// <summary>
/// <see cref="Reason"/> is a server message catalogue key, rendered by the caller in
/// <c>Maki.Api</c>, except <c>Install failed: {ex.Message}</c> which keeps the raw exception.
/// </summary>
public record FeelVectorResult(bool Installed, string Reason, long? ItemCount = null, object? ReasonArgs = null);

/// <summary>
/// Downloads and installs the recommendation-only feel vectors (<c>feel-vectors.db</c>) published
/// alongside Maki. Shaped like <see cref="Taste.TasteVectorInstaller"/>: loaded by
/// <see cref="VectorIndexCache"/> into the memory-mapped vector snapshot so installing it
/// invalidates the index, and an absent file falls back cleanly to Arctic text vectors.
///
/// <para>
/// Enforces both safety guards: refuses any database carrying per-user tables and refuses any
/// fold-limited (or unlabeled) evaluation build.
/// </para>
/// </summary>
public class FeelVectorInstaller(
    IHttpClientFactory httpClientFactory,
    FeelVectorOptions options,
    VectorIndexCache index,
    IAppSettings settings,
    ILogger<FeelVectorInstaller> logger)
{
    public const string HttpClientName = "feel-vectors";

    private readonly SemaphoreSlim _installGate = new(1, 1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    public const int SupportedSchemaVersion = 1;

    /// <summary>Geometry/scoring format version this build supports (bumped when vector geometry changes).</summary>
    public const int SupportedFormatVersion = 1;

    /// <summary>Moving release tag so the manifest URL stays stable across republishes.</summary>
    public const string ReleaseTag = "feel-vectors-latest";

    public string DefaultManifestUrl =>
        $"https://github.com/OrbitMPGH/Maki/releases/download/{ReleaseTag}/manifest.json";

    /// <summary>Sanity floor catching truncated or empty files.</summary>
    public const long MinItems = 1000;

    /// <summary>
    /// Bounds on the declared width. The built format is 256; anything outside these is a broken
    /// or foreign file, and an absurd width would size the index layer from it.
    /// </summary>
    public const int MinDimensions = 16;

    public const int MaxDimensions = 2048;

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsFeelVectors, ct) != "false";

    public async Task<FeelVectorResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct))
        {
            return new FeelVectorResult(false, "install.feelVectors.disabled");
        }

        var manifestUrl = await settings.GetAsync(SettingKeys.RecommendationsFeelVectorsUrl, ct);
        manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();

        var client = httpClientFactory.CreateClient(HttpClientName);
        var hasLocal = options.HasArtifact && !index.LayerLoadFailed(options.ActivePath);
        var fetch = await ArtifactManifestCheck.FetchAsync<FeelVectorManifest>(
            client, settings, SettingKeys.RecommendationsFeelVectorsGeneratedAt, manifestUrl,
            hasLocalArtifact: hasLocal, force, Time, ct);
        if (fetch.Status is ArtifactManifestCheck.FetchStatus.SkippedFresh or ArtifactManifestCheck.FetchStatus.NotModified)
        {
            return new FeelVectorResult(false, "install.feelVectors.current");
        }

        if (fetch.Status == ArtifactManifestCheck.FetchStatus.Unavailable)
        {
            logger.LogDebug(fetch.Error, "Feel vector manifest unavailable at {Url}", manifestUrl);
            return new FeelVectorResult(false, "install.feelVectors.manifestUnavailable");
        }

        var manifest = fetch.Manifest;

        var useCompact = manifest?.Compact is { WireVersion: >= 1 and <= CompactGraphWire.CurrentWireVersion, Url.Length: > 0 };
        if (manifest is null || (!useCompact && string.IsNullOrWhiteSpace(manifest.Url)))
        {
            return new FeelVectorResult(false, "install.feelVectors.manifestMalformed");
        }

        if (manifest.SchemaVersion > SupportedSchemaVersion
            || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation(
                "Ignoring the published feel vectors: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new FeelVectorResult(false, "install.feelVectors.schemaNewer");
        }

        if (manifest.ItemCount < MinItems)
        {
            return new FeelVectorResult(false, "install.feelVectors.truncated");
        }

        if (!IsFullPopulation(manifest.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning(
                "Refusing the published feel vectors: trained on folds '{Folds}' (reserve '{Reserve}'), not the whole population",
                manifest.TrainingFold ?? "(missing)", manifest.ReserveSpec ?? "none");
            return new FeelVectorResult(false, "install.feelVectors.evaluationBuild");
        }

        if (!force && !await IsNewerThanLocalAsync(manifest, ct))
        {
            await ArtifactManifestCheck.RecordCheckedAsync(
                settings, SettingKeys.RecommendationsFeelVectorsGeneratedAt, manifestUrl, fetch.ETag, Time, ct);
            return new FeelVectorResult(false, "install.feelVectors.current");
        }

        Directory.CreateDirectory(options.StagingDirectory);
        var staging = Path.Combine(
            options.StagingDirectory,
            useCompact ? "feel-vectors.mkbin.partial" : "feel-vectors.db.partial");
        var durableStaging = Path.Combine(options.StagingDirectory, "feel-vectors.mkvec.partial");

        if (!_installGate.Wait(0))
        {
            return new FeelVectorResult(false, "install.alreadyRunning");
        }

        try
        {
            long items;
            if (useCompact)
            {
                var compact = manifest.Compact!;
                await DownloadAndDecompressAsync(client, compact.Url!, compact.SizeBytes, compact.Sha256, staging, ct);
                items = CompactGraphWire.DecodeItemVectorsToDurable(
                    staging,
                    durableStaging,
                    CompactArtifactKind.FeelVectors,
                    DurableVectorLayer.FeelMagic,
                    SupportedSchemaVersion,
                    SupportedFormatVersion,
                    MinItems,
                    manifest.ItemCount,
                    MinDimensions,
                    MaxDimensions);
                await index.ReplaceDurableLayerAsync(durableStaging, options.DurablePath, options.DatabasePath, ct);
            }
            else
            {
                await DownloadAndDecompressAsync(client, manifest.Url!, manifest.SizeBytes, manifest.Sha256, staging, ct);
                items = ValidateStaged(staging);
                await index.ReplaceLayerAsync(staging, options.DatabasePath, ct);
            }

            await ArtifactManifestCheck.RecordInstalledAsync(
                settings, SettingKeys.RecommendationsFeelVectorsGeneratedAt, manifest.GeneratedAt, manifestUrl, fetch.ETag, Time, ct);

            logger.LogInformation("Installed feel vectors ({Items} series)", items);
            return new FeelVectorResult(true, "install.feelVectors.installed", items, new { items });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Feel vector install failed");
            return new FeelVectorResult(false, $"Install failed: {ex.Message}");
        }
        finally
        {
            TryDelete(staging);
            TryDelete(durableStaging);
            _installGate.Release();
        }
    }

    private async Task<bool> IsNewerThanLocalAsync(FeelVectorManifest manifest, CancellationToken ct)
    {
        if (!options.HasArtifact || index.LayerLoadFailed(options.ActivePath))
        {
            return true;
        }

        var installedAt = await settings.GetAsync(SettingKeys.RecommendationsFeelVectorsGeneratedAt, ct);
        if (!DateTime.TryParse(
                installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed))
        {
            return true;
        }

        return manifest.GeneratedAt is not { } published || published > installed;
    }

    private async Task DownloadAndDecompressAsync(
        HttpClient client, string url, long sizeBytes, string? expectedSha256, string staging, CancellationToken ct)
    {
        logger.LogInformation(
            "Downloading feel vectors ({Size:N0} MB)...", sizeBytes / 1_000_000);

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var network = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct)))
        await using (var hashing = new HashingReadStream(network, sha256))
        await using (var decompressor = new DecompressionStream(hashing))
        await using (var output = File.Create(staging))
        {
            await decompressor.CopyToAsync(output, ct);
        }

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return;
        }

        var actual = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"checksum mismatch (expected {expectedSha256}, got {actual})");
        }
    }

    /// <summary>Opens the staged file and proves it is usable before it replaces the live one.</summary>
    internal static long ValidateStaged(string staging)
    {
        using var conn = new SqliteConnection($"Data Source={staging};Mode=ReadOnly;Pooling=False");
        conn.Open();

        ArtifactChecks.RefusePerUserTables(conn, "trainer's");

        // The format has one exact shape. A table under any other name is refused rather than
        // matched against the per-user names, which a new per-reader table would not carry.
        using (var objects = conn.CreateCommand())
        {
            objects.CommandText = """
                SELECT COALESCE(GROUP_CONCAT(type || ' ' || name, ', '), '') FROM sqlite_master
                WHERE name NOT LIKE 'sqlite\_%' ESCAPE '\'
                  AND NOT (type = 'table' AND name IN ('item_vectors', 'meta'))
                  AND NOT (type = 'index' AND tbl_name IN ('item_vectors', 'meta'))
                """;
            if (objects.ExecuteScalar() is string { Length: > 0 } extra)
            {
                throw new InvalidOperationException(
                    $"downloaded file holds more than 'item_vectors' and 'meta': {extra}");
            }
        }

        ArtifactChecks.RequireIntegrity(conn, "file");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "feel vectors");
        ArtifactChecks.RefuseReservedBuild(conn, "feel vectors");

        using (var shape = conn.CreateCommand())
        {
            shape.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'item_vectors'";
            if (shape.ExecuteScalar() is not long found || found == 0)
            {
                throw new InvalidOperationException("downloaded file has no 'item_vectors' table");
            }
        }

        using (var fold = conn.CreateCommand())
        {
            fold.CommandText = "SELECT value FROM meta WHERE key = 'trainingFold'";
            if (!IsFullPopulation(fold.ExecuteScalar()?.ToString()))
            {
                throw new InvalidOperationException(
                    "downloaded file is a fold-limited evaluation build, not a full model");
            }
        }

        int dimensions;
        using (var meta = conn.CreateCommand())
        {
            meta.CommandText = "SELECT value FROM meta WHERE key = 'dimensions'";
            if (meta.ExecuteScalar()?.ToString() is not { Length: > 0 } value
                || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out dimensions)
                || dimensions <= 0)
            {
                throw new InvalidOperationException("downloaded file declares no usable dimension");
            }

            if (dimensions is < MinDimensions or > MaxDimensions)
            {
                throw new InvalidOperationException(
                    $"downloaded file declares {dimensions} dimensions, outside {MinDimensions} to {MaxDimensions}");
            }
        }

        using var stats = conn.CreateCommand();
        stats.CommandText = $"""
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN scale IS NULL OR NOT (scale > 0) THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN vec IS NULL OR length(vec) != {dimensions} THEN 1 ELSE 0 END), 0)
            FROM item_vectors
            """;
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var items = reader.GetInt64(0);
        var badScales = reader.GetInt64(1);
        var badWidths = reader.GetInt64(2);

        if (items < MinItems)
        {
            throw new InvalidOperationException($"downloaded file holds only {items} vectors");
        }

        if (badScales > 0)
        {
            throw new InvalidOperationException($"downloaded file has {badScales} vectors with no usable scale");
        }

        if (badWidths > 0)
        {
            throw new InvalidOperationException(
                $"downloaded file has {badWidths} vectors that are not {dimensions} bytes wide");
        }

        return items;
    }

    /// <summary>Only <c>all</c> is accepted; missing or fold-limited tags are refused.</summary>
    private static bool IsFullPopulation(string? trainingFold) =>
        trainingFold is { Length: > 0 } value && value.Equals("all", StringComparison.OrdinalIgnoreCase);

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
            // A staged file we could not clean up is harmless; the next install overwrites it.
        }
    }
}
