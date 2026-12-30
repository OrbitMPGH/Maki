using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Maki.Core.Configuration;
using Maki.Metadata.MangaBaka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ZstdSharp;

namespace Maki.Metadata.Embedding;

/// <summary>
/// What the published manifest says about an artifact. Field names match the JSON written by
/// <c>distribution/publish-embeddings.ps1</c>.
/// </summary>
public record PrebuiltIndexManifest
{
    [JsonPropertyName("modelVersion")] public string? ModelVersion { get; init; }

    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }

    [JsonPropertyName("rowCount")] public long RowCount { get; init; }

    [JsonPropertyName("generatedAt")] public DateTime? GeneratedAt { get; init; }

    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("compact")] public CompactArtifactManifest? Compact { get; init; }
}

/// <summary>
/// Outcome of one install attempt, for logs and the settings UI.
/// <para>
/// <see cref="Reason"/> is a server message catalogue key, not display text; this project has no
/// <c>ILocalizer</c> (see <c>AGENTS.md</c>'s directory ownership), so the caller in <c>Maki.Api</c>
/// renders it. <c>Install failed: {ex.Message}</c> is the one exception: it embeds a raw exception
/// message and stays unconverted, same as every other site in this codebase that does that.
/// </para>
/// </summary>
public record PrebuiltIndexResult(
    bool Installed, string Reason, long? RowCount = null, object? ReasonArgs = null);

/// <summary>
/// Downloads and installs the prebuilt embedding index published alongside Maki, so a fresh
/// install doesn't spend ~an hour of CPU deriving vectors that are identical on every machine.
///
/// Everything here is derived public data, so overwriting the local index loses nothing the user
/// authored — a bad swap costs CPU time, not content. That is what makes the blunt "replace the
/// file" approach acceptable, and it's why the guards are all about *compatibility* rather than
/// data safety: a file of the wrong width or model would leave search silently empty (every row
/// filtered out by <see cref="VectorIndexCache"/>) rather than loudly broken.
/// </summary>
public class PrebuiltIndexInstaller(
    IHttpClientFactory httpClientFactory,
    EmbeddingOptions options,
    EmbeddingStore store,
    VectorIndexCache cache,
    EmbeddingIndexStatus indexStatus,
    IAppSettings settings,
    ILogger<PrebuiltIndexInstaller> logger)
{
    public const string HttpClientName = "prebuilt-index";

    /// <summary>The reason an install answers when the index on disk is already as new as the published one.</summary>
    public const string CurrentReason = "install.prebuiltIndex.current";

    /// <summary>The reason a second install answers while one is already downloading.</summary>
    public const string AlreadyRunningReason = "install.alreadyRunning";

    private readonly SemaphoreSlim _installGate = new(1, 1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>True while a download is in flight.</summary>
    public bool Installing => _installGate.CurrentCount == 0;

    /// <summary>
    /// Where the artifact for the configured model is published, unless overridden in settings.
    /// Each model has its own release tag, so a base install and a large install fetch different
    /// files — and the compatibility gate below rejects the wrong one anyway.
    /// </summary>
    public string DefaultManifestUrl =>
        $"https://github.com/OrbitMPGH/Maki/releases/download/{options.Model.PrebuiltTag}/manifest.json";

    /// <summary>Sanity floor: a "full" catalogue artifact that's tiny is a mispublish.</summary>
    private const long MinRows = 1000;

    /// <summary>
    /// On by default, and gated by the model switch first: with embeddings off there is nothing for
    /// an index to serve. Beyond that the vectors are byte-identical to a local build, so the
    /// download saves ~an hour of CPU for the same file and almost nobody should want it off.
    ///
    /// <para>
    /// The switch exists anyway, because "almost nobody" is not nobody: an air-gapped install has
    /// no manifest to reach and would otherwise retry daily forever, and a fork building its own
    /// vectors wants the local pass to be the one that wins. It reads <c>"false"</c> only, so an
    /// absent value and a malformed one both mean on.
    /// </para>
    /// </summary>
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        options.Enabled && await settings.GetAsync(SettingKeys.RecommendationsPrebuiltEnabled, ct) != "false";

    /// <summary>
    /// Installs the published index when it is compatible with this build and newer than what's
    /// already here. <paramref name="force"/> skips only the freshness check (for a manual
    /// "download now"), never the compatibility ones.
    /// </summary>
    public async Task<PrebuiltIndexResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        // Embeddings off: nothing to install, even on a forced request.
        if (!options.Enabled)
        {
            return new PrebuiltIndexResult(false, "install.prebuiltIndex.embeddingsDisabled");
        }

        // Turned off explicitly. Checked here rather than only at the job, because the settings
        // page's "Download now" reaches InstallAsync directly and force is documented to skip the
        // freshness check, not the switches.
        if (!await IsEnabledAsync(ct))
        {
            return new PrebuiltIndexResult(false, "install.prebuiltIndex.disabled");
        }

        // Never swap the file out from under a running pass: the indexer holds its own
        // connections and would write its results back over whatever we installed.
        if (indexStatus.Running)
        {
            return new PrebuiltIndexResult(false, "install.prebuiltIndex.indexingRunning");
        }

        var manifestUrl = await settings.GetAsync(SettingKeys.RecommendationsPrebuiltUrl, ct);
        manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();

        var client = httpClientFactory.CreateClient(HttpClientName);
        var localRowCount = 0;
        var hasLocalArtifact = !force && HasValidLocalIndex(out localRowCount);
        var localState = hasLocalArtifact ? FormatLocalState(localRowCount, options.ModelVersion) : null;
        var fetch = await ArtifactManifestCheck.FetchAsync<PrebuiltIndexManifest>(
            client, settings, SettingKeys.RecommendationsPrebuiltGeneratedAt, manifestUrl,
            hasLocalArtifact: hasLocalArtifact, force, Time, ct, requireInstalledAt: false, localState: localState);
        if (fetch.Status is ArtifactManifestCheck.FetchStatus.SkippedFresh or ArtifactManifestCheck.FetchStatus.NotModified)
        {
            return new PrebuiltIndexResult(false, CurrentReason);
        }

        if (fetch.Status == ArtifactManifestCheck.FetchStatus.Unavailable)
        {
            logger.LogDebug(fetch.Error, "Prebuilt index manifest unavailable at {Url}", manifestUrl);
            return new PrebuiltIndexResult(false, "install.prebuiltIndex.manifestUnavailable");
        }

        var manifest = fetch.Manifest;

        var useCompact = manifest?.Compact is { WireVersion: >= 1 and <= CompactGraphWire.CurrentWireVersion, Url.Length: > 0 };
        if (manifest is null || (!useCompact && string.IsNullOrWhiteSpace(manifest.Url)))
        {
            return new PrebuiltIndexResult(false, "install.prebuiltIndex.manifestMalformed");
        }

        // Compatibility: a mismatch here is the failure that hides. Vectors of the wrong width
        // are dropped row-by-row at load, so search would just quietly return nothing.
        if (!string.Equals(manifest.ModelVersion, options.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation(
                "Ignoring the prebuilt index: it was built with model {Theirs}, this install uses {Ours}",
                manifest.ModelVersion, options.ModelVersion);
            return new PrebuiltIndexResult(false, "install.prebuiltIndex.wrongModel");
        }

        if (manifest.Dimensions != options.Dimensions)
        {
            return new PrebuiltIndexResult(
                false, "install.prebuiltIndex.wrongDimensions",
                ReasonArgs: new { published = manifest.Dimensions, needed = options.Dimensions });
        }

        if (manifest.RowCount < MinRows)
        {
            return new PrebuiltIndexResult(false, "install.prebuiltIndex.truncated");
        }

        if (!force && !await IsNewerThanLocalAsync(manifest, ct))
        {
            await ArtifactManifestCheck.RecordCheckedAsync(
                settings, SettingKeys.RecommendationsPrebuiltGeneratedAt, manifestUrl, fetch.ETag, Time, ct,
                localState: localState);
            return new PrebuiltIndexResult(false, CurrentReason);
        }

        Directory.CreateDirectory(options.StagingDirectory);
        var staging = Path.Combine(
            options.StagingDirectory,
            useCompact ? "embeddings.mkbin.partial" : "embeddings.db.partial");
        var durableStaging = Path.Combine(options.StagingDirectory, "embeddings.mkemb.partial");

        if (!_installGate.Wait(0))
        {
            return new PrebuiltIndexResult(false, AlreadyRunningReason);
        }

        try
        {
            long rows;
            if (useCompact)
            {
                var compact = manifest.Compact!;
                await DownloadAndDecompressAsync(client, compact.Url!, compact.SizeBytes, compact.Sha256, staging, ct);
                rows = CompactGraphWire.DecodeEmbeddingsToDurable(
                    staging,
                    durableStaging,
                    options.ModelVersion,
                    options.Dimensions,
                    MinRows,
                    manifest.RowCount);

                if (indexStatus.Running)
                {
                    return new PrebuiltIndexResult(false, "install.prebuiltIndex.indexingStartedMidDownload");
                }

                if (!await cache.SwapDurableBaseAsync(durableStaging, store, ct))
                {
                    return new PrebuiltIndexResult(false, "install.prebuiltIndex.indexingRunning");
                }
            }
            else
            {
                await DownloadAndDecompressAsync(client, manifest.Url!, manifest.SizeBytes, manifest.Sha256, staging, ct);
                rows = ValidateStaged(staging, manifest);

                // Re-check after the download: a pass may have started while we were fetching, and it
                // would be writing into the file we're about to replace.
                if (indexStatus.Running)
                {
                    return new PrebuiltIndexResult(false, "install.prebuiltIndex.indexingStartedMidDownload");
                }

                // Checked against the manifest above; recorded in the file so the next freshness check
                // can tell this model's vectors from another's.
                EmbeddingStore.StampModelVersion(staging, options.ModelVersion);
                // Validation just counted it, so the live file never has to.
                EmbeddingStore.StampVectorCount(staging, rows);
                if (!await cache.SwapDatabaseAsync(staging, ct))
                {
                    return new PrebuiltIndexResult(false, "install.prebuiltIndex.indexingRunning");
                }

                store.InvalidateCache();
            }

            await ArtifactManifestCheck.RecordInstalledAsync(
                settings, SettingKeys.RecommendationsPrebuiltGeneratedAt, manifest.GeneratedAt, manifestUrl, fetch.ETag, Time, ct,
                localState: FormatLocalState(rows, options.ModelVersion));

            logger.LogInformation("Installed the prebuilt embedding index ({Rows} series)", rows);
            return new PrebuiltIndexResult(true, "install.prebuiltIndex.installed", rows, new { rows });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Prebuilt index install failed");
            return new PrebuiltIndexResult(false, $"Install failed: {ex.Message}");
        }
        finally
        {
            TryDelete(staging);
            TryDelete(durableStaging);
            _installGate.Release();
        }
    }

    private static string FormatLocalState(long rowCount, string modelVersion) =>
        string.Create(CultureInfo.InvariantCulture, $"{rowCount}:{modelVersion}");

    private bool HasValidLocalIndex(out int localRowCount)
    {
        localRowCount = 0;
        if (!store.HasAnySource)
        {
            return false;
        }

        try
        {
            var count = store.Count();
            if (count < MinRows)
            {
                return false;
            }

            if (!string.Equals(store.GetModelVersion(), options.ModelVersion, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            localRowCount = count;
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the published artifact is newer than what we installed, or when the local index
    /// is too thin to be worth keeping. Never installs *older* than what's here — that would throw
    /// away work and move the user backwards.
    /// </summary>
    private async Task<bool> IsNewerThanLocalAsync(PrebuiltIndexManifest manifest, CancellationToken ct)
    {
        int localCount;
        string? modelVersion;
        try
        {
            localCount = store.Count();
            if (localCount < MinRows)
            {
                return true; // nothing worth keeping
            }

            // Vectors from another model rank as noise against this model's queries, however many there
            // are and whenever they were installed.
            store.EnsureSchema();
            modelVersion = store.GetModelVersion();
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return true;
        }

        if (!string.Equals(modelVersion, options.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var installedAt = await settings.GetAsync(SettingKeys.RecommendationsPrebuiltGeneratedAt, ct);
        if (DateTime.TryParse(
                installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed) &&
            manifest.GeneratedAt is { } published &&
            published <= installed)
        {
            return false;
        }

        // A locally-built index that already covers more series than the artifact is better than
        // what's on offer; leave it alone.
        return manifest.RowCount > localCount;
    }

    private async Task DownloadAndDecompressAsync(
        HttpClient client, string url, long sizeBytes, string? expectedSha256, string staging, CancellationToken ct)
    {
        logger.LogInformation(
            "Downloading the prebuilt embedding index ({Size:N0} MB)…", sizeBytes / 1_000_000);

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        // Hash the compressed bytes as they stream past (same shape as the dump download), so a
        // truncated or tampered artifact is caught without buffering 70 MB twice.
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

    /// <summary>Opens the staged file and proves it is a usable index before it replaces the live one.</summary>
    private long ValidateStaged(string staging, PrebuiltIndexManifest manifest)
    {
        using var conn = new SqliteConnection($"Data Source={staging};Mode=ReadOnly;Pooling=False");
        conn.Open();

        using (var check = conn.CreateCommand())
        {
            check.CommandText = "PRAGMA quick_check";
            check.CommandTimeout = 600;
            var result = check.ExecuteScalar()?.ToString();
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"downloaded index failed its integrity check ({result})");
            }
        }

        // The manifest is the publisher's claim; the file's own record is what the vectors really
        // are. An artifact that never stamped one is accepted, since the stamp is written by the
        // install itself for those.
        if (EmbeddingStore.ReadModelVersion(staging) is { Length: > 0 } stamped
            && !string.Equals(stamped, options.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"downloaded index holds vectors from model {stamped}, this install uses {options.ModelVersion}");
        }

        using var stats = conn.CreateCommand();
        stats.CommandText = "SELECT COUNT(*), COALESCE(MIN(length(vec)), 0), COALESCE(MAX(length(vec)), 0) FROM series_vectors";
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var rows = reader.GetInt64(0);
        var minVec = reader.GetInt64(1);
        var maxVec = reader.GetInt64(2);

        if (rows < MinRows)
        {
            throw new InvalidOperationException($"downloaded index holds only {rows} vectors");
        }

        // Vectors are int8: one byte per dimension. Anything else means the manifest lied about
        // the format, and every row would be discarded at load time.
        if (minVec != maxVec || maxVec != options.Dimensions)
        {
            throw new InvalidOperationException(
                $"downloaded index has {minVec}-{maxVec} byte vectors, expected {options.Dimensions}");
        }

        // Not fatal - the count is the publisher's claim, not a contract - but a big shortfall
        // means we fetched something other than what was advertised.
        if (manifest.RowCount > 0 && rows < manifest.RowCount * 0.95)
        {
            throw new InvalidOperationException(
                $"downloaded index holds {rows} vectors, well short of the {manifest.RowCount} advertised");
        }

        return rows;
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
