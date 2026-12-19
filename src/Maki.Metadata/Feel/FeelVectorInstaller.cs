using Maki.Metadata.Embedding;

namespace Maki.Metadata.Feel;

public record FeelVectorManifest : ArtifactManifestBase
{
    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }
    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }
    [JsonPropertyName("trainedReaders")] public long TrainedReaders { get; init; }
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }
}

public record FeelVectorResult(bool Installed, string Reason, long? ItemCount = null, object? ReasonArgs = null);

public class FeelVectorInstaller(
    IHttpClientFactory httpClientFactory,
    FeelVectorOptions options,
    VectorIndexCache index,
    IAppSettings settings,
    ILogger<FeelVectorInstaller> logger)
{
    public const string HttpClientName = "feel-vectors";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "feel-vectors-latest";
    public const long MinItems = 1000;
    public const int MinDimensions = 16;
    public const int MaxDimensions = 2048;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsFeelVectors, ct) != "false";

    public async Task<FeelVectorResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct)) return new(false, "install.feelVectors.disabled");
        var client = httpClientFactory.CreateClient(HttpClientName);
        var (ok, manifest) = await ArtifactInstallerCore.FetchManifestAsync<FeelVectorManifest>(
            client, settings, SettingKeys.RecommendationsFeelVectorsUrl, DefaultManifestUrl, "Feel vector", logger, ct);
        if (!ok) return new(false, "install.feelVectors.manifestUnavailable");
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url)) return new(false, "install.feelVectors.manifestMalformed");
        if (manifest.SchemaVersion > SupportedSchemaVersion || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation("Ignoring the published feel vectors: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new(false, "install.feelVectors.schemaNewer");
        }

        if (manifest.ItemCount < MinItems) return new(false, "install.feelVectors.truncated");
        if (!ArtifactInstallerCore.IsFullPopulation(manifest.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning("Refusing the published feel vectors: trained on folds '{Folds}' (reserve '{Reserve}'), not the whole population",
                manifest.TrainingFold ?? "(missing)", manifest.ReserveSpec ?? "none");
            return new(false, "install.feelVectors.evaluationBuild");
        }

        if (!force && !await ArtifactInstallerCore.IsNewerThanLocalAsync(options.DatabasePath, settings, SettingKeys.RecommendationsFeelVectorsGeneratedAt, manifest.GeneratedAt, ct))
            return new(false, "install.feelVectors.current");

        return await ArtifactInstallerCore.RunGatedAsync(
            _installGate, options.StagingDirectory, "feel-vectors.db.partial",
            async staging =>
            {
                await ArtifactInstallerCore.DownloadAndDecompressAsync(client, manifest.Url, manifest.SizeBytes, manifest.Sha256, staging, "feel vectors", logger, ct);
                var items = ValidateStaged(staging);
                await index.ReplaceLayerAsync(staging, options.DatabasePath, ct);
                await ArtifactInstallerCore.StampGeneratedAtAsync(settings, SettingKeys.RecommendationsFeelVectorsGeneratedAt, manifest.GeneratedAt, ct);
                logger.LogInformation("Installed feel vectors ({Items} series)", items);
                return new FeelVectorResult(true, "install.feelVectors.installed", items, new { items });
            },
            reason => new FeelVectorResult(false, reason), "Feel vector", logger);
    }

    internal static long ValidateStaged(string staging)
    {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RefusePerUserTables(conn, "trainer's");

        using (var objects = conn.CreateCommand())
        {
            objects.CommandText = """
                SELECT COALESCE(GROUP_CONCAT(type || ' ' || name, ', '), '') FROM sqlite_master
                WHERE name NOT LIKE 'sqlite\_%' ESCAPE '\'
                  AND NOT (type = 'table' AND name IN ('item_vectors', 'meta'))
                  AND NOT (type = 'index' AND tbl_name IN ('item_vectors', 'meta'))
                """;
            if (objects.ExecuteScalar() is string { Length: > 0 } extra)
                throw new InvalidOperationException($"downloaded file holds more than 'item_vectors' and 'meta': {extra}");
        }

        ArtifactChecks.RequireIntegrity(conn, "file");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "feel vectors");
        ArtifactChecks.RefuseReservedBuild(conn, "feel vectors");
        ArtifactInstallerCore.RequireTable(conn, "item_vectors");

        if (!ArtifactInstallerCore.IsFullPopulation(ArtifactInstallerCore.ReadMetaScalar(conn, "trainingFold")))
            throw new InvalidOperationException("downloaded file is a fold-limited evaluation build, not a full model");

        var dimStr = ArtifactInstallerCore.ReadMetaScalar(conn, "dimensions");
        if (dimStr is not { Length: > 0 } || !int.TryParse(dimStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dimensions) || dimensions <= 0)
            throw new InvalidOperationException("downloaded file declares no usable dimension");
        if (dimensions is < MinDimensions or > MaxDimensions)
            throw new InvalidOperationException($"downloaded file declares {dimensions} dimensions, outside {MinDimensions} to {MaxDimensions}");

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
        var (items, badScales, badWidths) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));

        if (items < MinItems) throw new InvalidOperationException($"downloaded file holds only {items} vectors");
        if (badScales > 0) throw new InvalidOperationException($"downloaded file has {badScales} vectors with no usable scale");
        if (badWidths > 0) throw new InvalidOperationException($"downloaded file has {badWidths} vectors that are not {dimensions} bytes wide");
        return items;
    }
}
