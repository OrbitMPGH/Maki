using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Maki.Core.Configuration;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZstdSharp;

namespace Maki.Metadata.SearchProfiles;

public record SearchProfileManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }

    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }

    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }

    [JsonPropertyName("modelVersion")] public string? ModelVersion { get; init; }

    [JsonPropertyName("generatedAt")] public DateTime? GeneratedAt { get; init; }

    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }
}

public record SearchProfileResult(bool Installed, string Reason, long? ItemCount = null, object? ReasonArgs = null);

/// <summary>
/// Downloads and installs the descriptive search profiles (<c>search-profiles.db</c>) published
/// alongside Maki. Swaps in place via <see cref="SearchProfileCache.SwapDatabaseAsync"/> without
/// invalidating the main vector index.
/// </summary>
public class SearchProfileInstaller(
    IHttpClientFactory httpClientFactory,
    SearchProfileOptions options,
    EmbeddingOptions embeddingOptions,
    SearchProfileCache cache,
    IAppSettings settings,
    ILogger<SearchProfileInstaller> logger)
{
    public const string HttpClientName = "search-profiles";

    public const int SupportedSchemaVersion = 1;

    public const string ReleaseTag = "search-profiles-latest";

    public const long MinItems = 1000;

    private readonly SemaphoreSlim _installGate = new(1, 1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    public string DefaultManifestUrl =>
        $"https://github.com/OrbitMPGH/Maki/releases/download/{ReleaseTag}/manifest.json";

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsSearchProfiles, ct) != "false";

    public async Task<SearchProfileResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct))
        {
            return new SearchProfileResult(false, "install.searchProfiles.disabled");
        }

        var manifestUrl = await settings.GetAsync(SettingKeys.RecommendationsSearchProfilesUrl, ct);
        manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();

        var client = httpClientFactory.CreateClient(HttpClientName);
        var fetch = await ArtifactManifestCheck.FetchAsync<SearchProfileManifest>(
            client, settings, SettingKeys.RecommendationsSearchProfilesGeneratedAt, manifestUrl,
            hasLocalArtifact: cache.HasArtifact, force, Time, ct);
        if (fetch.Status is ArtifactManifestCheck.FetchStatus.SkippedFresh or ArtifactManifestCheck.FetchStatus.NotModified)
        {
            return new SearchProfileResult(false, "install.searchProfiles.current");
        }

        if (fetch.Status == ArtifactManifestCheck.FetchStatus.Unavailable)
        {
            logger.LogDebug(fetch.Error, "Search profile manifest unavailable at {Url}", manifestUrl);
            return new SearchProfileResult(false, "install.searchProfiles.manifestUnavailable");
        }

        var manifest = fetch.Manifest;

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url))
        {
            return new SearchProfileResult(false, "install.searchProfiles.manifestMalformed");
        }

        if (manifest.SchemaVersion > SupportedSchemaVersion)
        {
            return new SearchProfileResult(false, "install.searchProfiles.schemaNewer");
        }

        if (manifest.ItemCount < MinItems)
        {
            return new SearchProfileResult(false, "install.searchProfiles.truncated");
        }

        if (!string.Equals(manifest.ModelVersion, embeddingOptions.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            return new SearchProfileResult(false, "install.searchProfiles.modelMismatch");
        }

        // The cache refuses another width, and by then the profiles that worked are gone.
        if (manifest.Dimensions != 0 && manifest.Dimensions != embeddingOptions.Dimensions)
        {
            return new SearchProfileResult(false, "install.searchProfiles.modelMismatch");
        }

        if (!force && !await IsNewerThanLocalAsync(manifest, ct))
        {
            await ArtifactManifestCheck.RecordCheckedAsync(
                settings, SettingKeys.RecommendationsSearchProfilesGeneratedAt, manifestUrl, fetch.ETag, Time, ct);
            return new SearchProfileResult(false, "install.searchProfiles.current");
        }

        Directory.CreateDirectory(options.StagingDirectory);
        var staging = Path.Combine(options.StagingDirectory, "search-profiles.db.partial");

        if (!_installGate.Wait(0))
        {
            return new SearchProfileResult(false, "install.alreadyRunning");
        }

        try
        {
            await DownloadAndDecompressAsync(client, manifest, staging, ct);
            var items = ValidateStaged(staging, embeddingOptions.ModelVersion, embeddingOptions.Dimensions);
            await cache.SwapDatabaseAsync(staging, ct);

            await ArtifactManifestCheck.RecordInstalledAsync(
                settings, SettingKeys.RecommendationsSearchProfilesGeneratedAt, manifest.GeneratedAt, manifestUrl, fetch.ETag, Time, ct);

            logger.LogInformation("Installed search profiles ({Items} series)", items);
            return new SearchProfileResult(true, "install.searchProfiles.installed", items, new { items });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Search profile install failed");
            return new SearchProfileResult(false, $"Install failed: {ex.Message}");
        }
        finally
        {
            TryDelete(staging);
            _installGate.Release();
        }
    }

    private async Task<bool> IsNewerThanLocalAsync(SearchProfileManifest manifest, CancellationToken ct)
    {
        if (!cache.HasArtifact)
        {
            return true;
        }

        var installedAt = await settings.GetAsync(SettingKeys.RecommendationsSearchProfilesGeneratedAt, ct);
        if (!DateTime.TryParse(
                installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed))
        {
            return true;
        }

        return manifest.GeneratedAt is not { } published || published > installed;
    }

    private async Task DownloadAndDecompressAsync(
        HttpClient client, SearchProfileManifest manifest, string staging, CancellationToken ct)
    {
        logger.LogInformation(
            "Downloading search profiles ({Size:N0} MB)...", manifest.SizeBytes / 1_000_000);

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

    internal static long ValidateStaged(string staging, string expectedModelVersion, int expectedDimensions)
    {
        using var conn = new SqliteConnection($"Data Source={staging};Mode=ReadOnly;Pooling=False");
        conn.Open();

        ArtifactChecks.RefusePerUserTables(conn, "search profile");

        using (var objects = conn.CreateCommand())
        {
            objects.CommandText = """
                SELECT COALESCE(GROUP_CONCAT(type || ' ' || name, ', '), '') FROM sqlite_master
                WHERE name NOT LIKE 'sqlite\_%' ESCAPE '\'
                  AND NOT (type = 'table' AND (name IN ('profile_vectors', 'meta', 'profile_fts') OR name LIKE 'profile\_fts\_%' ESCAPE '\'))
                  AND NOT (type = 'index' AND (tbl_name IN ('profile_vectors', 'meta', 'profile_fts') OR tbl_name LIKE 'profile\_fts\_%' ESCAPE '\'))
                """;
            if (objects.ExecuteScalar() is string { Length: > 0 } extra)
            {
                throw new InvalidOperationException(
                    $"downloaded file holds unexpected tables: {extra}");
            }
        }

        ArtifactChecks.RequireIntegrity(conn, "file");

        foreach (var required in new[] { "profile_vectors", "profile_fts", "meta" })
        {
            using var shape = conn.CreateCommand();
            shape.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{required}'";
            if (shape.ExecuteScalar() is not long found || found == 0)
            {
                throw new InvalidOperationException($"downloaded file has no '{required}' table");
            }
        }

        using (var model = conn.CreateCommand())
        {
            model.CommandText = "SELECT value FROM meta WHERE key = 'modelVersion'";
            var theirs = model.ExecuteScalar()?.ToString();
            if (!string.Equals(theirs, expectedModelVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"downloaded file is for model '{theirs ?? "(missing)"}', expected '{expectedModelVersion}'");
            }
        }

        int dimensions;
        using (var meta = conn.CreateCommand())
        {
            meta.CommandText = "SELECT value FROM meta WHERE key = 'dimensions'";
            if (meta.ExecuteScalar()?.ToString() is not { Length: > 0 } value
                || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out dimensions)
                || dimensions != expectedDimensions)
            {
                throw new InvalidOperationException(
                    $"downloaded file does not declare the {expectedDimensions} dimensions this install uses");
            }
        }

        using var stats = conn.CreateCommand();
        stats.CommandText = $"""
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN scale IS NULL OR NOT (scale > 0) THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN vec IS NULL OR length(vec) != {dimensions} THEN 1 ELSE 0 END), 0)
            FROM profile_vectors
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
            // Harmless; the next install overwrites it.
        }
    }
}
