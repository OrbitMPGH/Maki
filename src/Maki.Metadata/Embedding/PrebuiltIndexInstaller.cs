namespace Maki.Metadata.Embedding;

public record PrebuiltIndexManifest
{
    [JsonPropertyName("modelVersion")] public string? ModelVersion { get; init; }
    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }
    [JsonPropertyName("rowCount")] public long RowCount { get; init; }
    [JsonPropertyName("generatedAt")] public DateTime? GeneratedAt { get; init; }
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
}

public record PrebuiltIndexResult(bool Installed, string Reason, long? RowCount = null, object? ReasonArgs = null);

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
    public const string CurrentReason = "install.prebuiltIndex.current";
    public const string AlreadyRunningReason = "install.alreadyRunning";
    private const long MinRows = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public bool Installing => _installGate.CurrentCount == 0;
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(options.Model.PrebuiltTag);

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        options.Enabled && await settings.GetAsync(SettingKeys.RecommendationsPrebuiltEnabled, ct) != "false";

    public async Task<PrebuiltIndexResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!options.Enabled) return new(false, "install.prebuiltIndex.embeddingsDisabled");
        if (!await IsEnabledAsync(ct)) return new(false, "install.prebuiltIndex.disabled");
        if (indexStatus.Running) return new(false, "install.prebuiltIndex.indexingRunning");
        var client = httpClientFactory.CreateClient(HttpClientName);
        var (ok, manifest) = await ArtifactInstallerCore.FetchManifestAsync<PrebuiltIndexManifest>(
            client, settings, SettingKeys.RecommendationsPrebuiltUrl, DefaultManifestUrl, "Prebuilt index", logger, ct);
        if (!ok) return new(false, "install.prebuiltIndex.manifestUnavailable");
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url)) return new(false, "install.prebuiltIndex.manifestMalformed");
        if (!string.Equals(manifest.ModelVersion, options.ModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation("Ignoring the prebuilt index: it was built with model {Theirs}, this install uses {Ours}",
                manifest.ModelVersion, options.ModelVersion);
            return new(false, "install.prebuiltIndex.wrongModel");
        }

        if (manifest.Dimensions != options.Dimensions)
            return new(false, "install.prebuiltIndex.wrongDimensions", ReasonArgs: new { published = manifest.Dimensions, needed = options.Dimensions });
        if (manifest.RowCount < MinRows) return new(false, "install.prebuiltIndex.truncated");
        if (!force && !await IsNewerThanLocalAsync(manifest, ct)) return new(false, CurrentReason);
        return await ArtifactInstallerCore.RunGatedAsync(
            _installGate, options.StagingDirectory, "embeddings.db.partial",
            async staging =>
            {
                await ArtifactInstallerCore.DownloadAndDecompressAsync(client, manifest.Url, manifest.SizeBytes, manifest.Sha256, staging, "the prebuilt embedding index", logger, ct);
                var rows = ValidateStaged(staging, manifest);
                if (indexStatus.Running) return new PrebuiltIndexResult(false, "install.prebuiltIndex.indexingStartedMidDownload");
                EmbeddingStore.StampModelVersion(staging, options.ModelVersion);
                EmbeddingStore.StampVectorCount(staging, rows);
                if (!await cache.SwapDatabaseAsync(staging, ct)) return new PrebuiltIndexResult(false, "install.prebuiltIndex.indexingRunning");
                await ArtifactInstallerCore.StampGeneratedAtAsync(settings, SettingKeys.RecommendationsPrebuiltGeneratedAt, manifest.GeneratedAt, ct);
                logger.LogInformation("Installed the prebuilt embedding index ({Rows} series)", rows);
                return new PrebuiltIndexResult(true, "install.prebuiltIndex.installed", rows, new { rows });
            },
            reason => new PrebuiltIndexResult(false, reason), "Prebuilt index", logger);
    }

    private async Task<bool> IsNewerThanLocalAsync(PrebuiltIndexManifest manifest, CancellationToken ct)
    {
        var localCount = store.Count();
        if (localCount < MinRows) return true;
        store.EnsureSchema();
        if (!string.Equals(store.GetModelVersion(), options.ModelVersion, StringComparison.OrdinalIgnoreCase)) return true;
        var installedAt = await settings.GetAsync(SettingKeys.RecommendationsPrebuiltGeneratedAt, ct);
        if (DateTime.TryParse(installedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var installed)
            && manifest.GeneratedAt is { } published && published <= installed)
            return false;

        return manifest.RowCount > localCount;
    }

    private long ValidateStaged(string staging, PrebuiltIndexManifest manifest)
    {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RequireIntegrity(conn, "index");

        if (EmbeddingStore.ReadModelVersion(staging) is { Length: > 0 } stamped
            && !string.Equals(stamped, options.ModelVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"downloaded index holds vectors from model {stamped}, this install uses {options.ModelVersion}");

        using var stats = conn.CreateCommand();
        stats.CommandText = "SELECT COUNT(*), COALESCE(MIN(length(vec)), 0), COALESCE(MAX(length(vec)), 0) FROM series_vectors";
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var (rows, minVec, maxVec) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));

        if (rows < MinRows) throw new InvalidOperationException($"downloaded index holds only {rows} vectors");
        if (minVec != maxVec || maxVec != options.Dimensions)
            throw new InvalidOperationException($"downloaded index has {minVec}-{maxVec} byte vectors, expected {options.Dimensions}");
        if (manifest.RowCount > 0 && rows < manifest.RowCount * 0.95)
            throw new InvalidOperationException($"downloaded index holds {rows} vectors, well short of the {manifest.RowCount} advertised");
        return rows;
    }
}
