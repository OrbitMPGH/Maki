namespace Maki.Metadata.PageShare;

public record PageShareManifest : ArtifactManifestBase
{
    [JsonPropertyName("rowCount")] public long RowCount { get; init; }
    [JsonPropertyName("readers")] public long Readers { get; init; }
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }
}

public record PageShareResult(bool Installed, string Reason, long? RowCount = null, object? ReasonArgs = null);

public class PageShareInstaller(
    IHttpClientFactory httpClientFactory,
    PageShareOptions options,
    PageShareCache cache,
    IAppSettings settings,
    ILogger<PageShareInstaller> logger)
{
    public const string HttpClientName = "page-share";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "page-share-latest";
    public const string FeelReleaseTag = "page-share-feel-latest";
    internal const long MinRows = 1_000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string Tag => options.Feel ? FeelReleaseTag : ReleaseTag;
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(Tag);
    private string UrlKey => options.Feel ? SettingKeys.RecommendationsPageShareFeelUrl : SettingKeys.RecommendationsPageShareUrl;
    private string GeneratedAtKey => options.Feel ? SettingKeys.RecommendationsPageShareFeelGeneratedAt : SettingKeys.RecommendationsPageShareGeneratedAt;

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        !string.Equals(await settings.GetAsync(SettingKeys.RecommendationsPageShare, ct), "false", StringComparison.OrdinalIgnoreCase);

    public async Task<PageShareResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct)) return new(false, "install.pageShare.disabled");
        var client = httpClientFactory.CreateClient(HttpClientName);
        var (ok, manifest) = await ArtifactInstallerCore.FetchManifestAsync<PageShareManifest>(
            client, settings, UrlKey, DefaultManifestUrl, "Page-share table", logger, ct);
        if (!ok) return new(false, "install.pageShare.manifestUnavailable");
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url)) return new(false, "install.pageShare.manifestMalformed");
        if (manifest.SchemaVersion > SupportedSchemaVersion || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation("Ignoring the published page-share table: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new(false, "install.pageShare.schemaNewer");
        }

        if (manifest.RowCount < MinRows) return new(false, "install.pageShare.truncated");
        if (ArtifactInstallerCore.IsFoldLimited(manifest.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning("Refusing the published page-share table: built on folds '{Folds}' (reserve '{Reserve}'), not the whole population",
                manifest.TrainingFold, manifest.ReserveSpec ?? "none");
            return new(false, "install.pageShare.evaluationBuild");
        }

        if (!force && !await ArtifactInstallerCore.IsNewerThanLocalAsync(options.DatabasePath, settings, GeneratedAtKey, manifest.GeneratedAt, ct))
            return new(false, "install.pageShare.current");

        var stagingDir = options.StagingDirectory ?? Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath))!;
        return await ArtifactInstallerCore.RunGatedAsync(
            _installGate, stagingDir, options.Feel ? "page-share-feel.db.partial" : "page-share.db.partial",
            async staging =>
            {
                if (!force && !await ArtifactInstallerCore.IsNewerThanLocalAsync(options.DatabasePath, settings, GeneratedAtKey, manifest.GeneratedAt, ct))
                    return new PageShareResult(false, "install.pageShare.current");

                await ArtifactInstallerCore.DownloadAndDecompressAsync(client, manifest.Url, manifest.SizeBytes, manifest.Sha256, staging, null, logger, ct);
                var rows = ValidateStaged(staging, manifest.RowCount);
                await cache.SwapDatabaseAsync(staging, ct);
                await ArtifactInstallerCore.StampGeneratedAtAsync(settings, GeneratedAtKey, manifest.GeneratedAt, ct);
                logger.LogInformation("Installed the page-share table from {Tag} ({Rows} series)", Tag, rows);
                return new PageShareResult(true, "install.pageShare.installed", rows, new { rows });
            },
            reason => new PageShareResult(false, reason), "Page-share table", logger);
    }

    internal static long ValidateStaged(string staging, long advertisedRows = 0)
    {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RefusePerUserTables(conn, "page-share builder's");
        ArtifactChecks.RequireIntegrity(conn, "table");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "page-share table");
        ArtifactChecks.RefuseReservedBuild(conn, "page-share table");
        ArtifactInstallerCore.RequireTable(conn, "share");

        var trained = ArtifactInstallerCore.ReadMetaScalar(conn, "trainingFold", missingTableError: "downloaded file has no meta table");
        if (string.IsNullOrWhiteSpace(trained))
            throw new InvalidOperationException("downloaded table does not say which readers its pages came from");
        if (ArtifactInstallerCore.IsFoldLimited(trained))
            throw new InvalidOperationException($"downloaded table is a fold-limited evaluation build (folds '{trained}')");

        using var stats = conn.CreateCommand();
        stats.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN share IS NULL OR NOT (share BETWEEN 0 AND 1) THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN typeof(series_id) <> 'integer' OR series_id <= 0 THEN 1 ELSE 0 END), 0),
                   COUNT(DISTINCT series_id)
            FROM share
            """;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var (rows, bad, badIds, distinctIds) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));

        if (rows < MinRows) throw new InvalidOperationException($"downloaded table holds only {rows} series");
        if (bad > 0) throw new InvalidOperationException($"downloaded table has {bad} missing or out-of-range shares");
        if (badIds > 0) throw new InvalidOperationException($"downloaded table has {badIds} rows without an integer series id");
        if (distinctIds != rows) throw new InvalidOperationException($"downloaded table repeats series ids ({rows - distinctIds} duplicates)");
        if (advertisedRows > 0 && rows < advertisedRows * 0.95)
            throw new InvalidOperationException($"downloaded table holds {rows} series, well short of the {advertisedRows} advertised");
        return rows;
    }
}
