using Maki.Metadata.Embedding;

namespace Maki.Metadata.Taste;

public record TasteVectorManifest : ArtifactManifestBase
{
    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }
    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }
    [JsonPropertyName("trainedReaders")] public long TrainedReaders { get; init; }
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }
}

public record TasteVectorResult(bool Installed, string Reason, long? ItemCount = null, object? ReasonArgs = null);

public class TasteVectorInstaller(
    IHttpClientFactory httpClientFactory,
    TasteVectorOptions options,
    VectorIndexCache index,
    IAppSettings settings,
    ILogger<TasteVectorInstaller> logger)
{
    public const string HttpClientName = "taste-vectors";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "taste-vectors-latest";
    private const long MinItems = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsTasteVectors, ct) != "false";

    public async Task<TasteVectorResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct)) return new(false, "install.tasteVectors.disabled");
        var client = httpClientFactory.CreateClient(HttpClientName);
        var (ok, manifest) = await ArtifactInstallerCore.FetchManifestAsync<TasteVectorManifest>(
            client, settings, SettingKeys.RecommendationsTasteVectorsUrl, DefaultManifestUrl, "Taste vector", logger, ct);
        if (!ok) return new(false, "install.tasteVectors.manifestUnavailable");
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url)) return new(false, "install.tasteVectors.manifestMalformed");
        if (manifest.SchemaVersion > SupportedSchemaVersion || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation("Ignoring the published taste vectors: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new(false, "install.tasteVectors.schemaNewer");
        }

        if (manifest.ItemCount < MinItems) return new(false, "install.tasteVectors.truncated");
        if (ArtifactInstallerCore.IsFoldLimited(manifest.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning("Refusing the published taste vectors: trained on folds '{Folds}' (reserve '{Reserve}'), not the whole population",
                manifest.TrainingFold, manifest.ReserveSpec ?? "none");
            return new(false, "install.tasteVectors.evaluationBuild");
        }

        if (!force && !await ArtifactInstallerCore.IsNewerThanLocalAsync(options.DatabasePath, settings, SettingKeys.RecommendationsTasteVectorsGeneratedAt, manifest.GeneratedAt, ct))
            return new(false, "install.tasteVectors.current");

        return await ArtifactInstallerCore.RunGatedAsync(
            _installGate, options.StagingDirectory, "taste-vectors.db.partial",
            async staging =>
            {
                await ArtifactInstallerCore.DownloadAndDecompressAsync(client, manifest.Url, manifest.SizeBytes, manifest.Sha256, staging, "behavioural vectors", logger, ct);
                var items = ValidateStaged(staging);
                await index.ReplaceLayerAsync(staging, options.DatabasePath, ct);
                await ArtifactInstallerCore.StampGeneratedAtAsync(settings, SettingKeys.RecommendationsTasteVectorsGeneratedAt, manifest.GeneratedAt, ct);
                logger.LogInformation("Installed behavioural vectors ({Items} series)", items);
                return new TasteVectorResult(true, "install.tasteVectors.installed", items, new { items });
            },
            reason => new TasteVectorResult(false, reason), "Behavioural vector", logger);
    }

    internal static long ValidateStaged(string staging)
    {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RefusePerUserTables(conn, "trainer's");
        ArtifactChecks.RequireIntegrity(conn, "file");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "taste vectors");
        ArtifactChecks.RefuseReservedBuild(conn, "taste vectors");
        ArtifactInstallerCore.RequireTable(conn, "item_vectors");

        if (ArtifactInstallerCore.IsFoldLimited(ArtifactInstallerCore.ReadMetaScalar(conn, "trainingFold")))
            throw new InvalidOperationException("downloaded file is a fold-limited evaluation build, not a full model");

        var dimStr = ArtifactInstallerCore.ReadMetaScalar(conn, "dimensions");
        if (dimStr is not { Length: > 0 } || !int.TryParse(dimStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dimensions) || dimensions <= 0)
            throw new InvalidOperationException("downloaded file declares no usable dimension");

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
