namespace Maki.Metadata.CoRead;

public record CoReadManifest : ArtifactManifestBase
{
    [JsonPropertyName("pairCount")] public long PairCount { get; init; }
    [JsonPropertyName("seriesCount")] public long SeriesCount { get; init; }
    [JsonPropertyName("userCount")] public long UserCount { get; init; }
}

public record CoReadResult(bool Installed, string Reason, long? PairCount = null, object? ReasonArgs = null);

public class CoReadInstaller(
    IHttpClientFactory httpClientFactory,
    CoReadOptions options,
    CoReadCache cache,
    IAppSettings settings,
    ILogger<CoReadInstaller> logger)
{
    public const string HttpClientName = "coread-graph";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "coread-graph-latest";
    private const long MinPairs = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsCoRead, ct) != "false";

    public async Task<CoReadResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct)) return new(false, "install.coread.disabled");
        var client = httpClientFactory.CreateClient(HttpClientName);
        var (ok, manifest) = await ArtifactInstallerCore.FetchManifestAsync<CoReadManifest>(
            client, settings, SettingKeys.RecommendationsCoReadUrl, DefaultManifestUrl, "Co-read graph", logger, ct);
        if (!ok) return new(false, "install.coread.manifestUnavailable");
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url)) return new(false, "install.coread.manifestMalformed");
        if (manifest.SchemaVersion > SupportedSchemaVersion || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation("Ignoring the published co-read graph: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new(false, "install.graph.schemaNewer");
        }

        if (ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning("Refusing the published co-read graph: reserveSpec '{Reserve}' is an evaluation build", manifest.ReserveSpec);
            return new(false, "install.graph.evaluationBuild");
        }

        if (manifest.PairCount < MinPairs) return new(false, "install.graph.truncated");
        if (!force && !await ArtifactInstallerCore.IsNewerThanLocalAsync(options.DatabasePath, settings, SettingKeys.RecommendationsCoReadGeneratedAt, manifest.GeneratedAt, ct))
            return new(false, "install.coread.current");

        return await ArtifactInstallerCore.RunGatedAsync(
            _installGate, options.StagingDirectory, "coread-edges.db.partial",
            async staging =>
            {
                await ArtifactInstallerCore.DownloadAndDecompressAsync(client, manifest.Url, manifest.SizeBytes, manifest.Sha256, staging, "the co-read graph", logger, ct);
                var pairs = ValidateStaged(staging, manifest);
                await cache.SwapDatabaseAsync(staging, ct);
                await ArtifactInstallerCore.StampGeneratedAtAsync(settings, SettingKeys.RecommendationsCoReadGeneratedAt, manifest.GeneratedAt, ct);
                logger.LogInformation("Installed the co-read graph ({Pairs} pairs)", pairs);
                return new CoReadResult(true, "install.coread.installed", pairs, new { pairs });
            },
            reason => new CoReadResult(false, reason), "Co-read graph", logger);
    }

    internal static long ValidateStaged(string staging, CoReadManifest manifest)
    {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RequireIntegrity(conn, "graph");
        ArtifactChecks.RefusePerUserTables(conn, "fetcher's");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "co-read graph");
        ArtifactChecks.RefuseReservedBuild(conn, "co-read graph");
        ArtifactInstallerCore.RequireTable(conn, "pair");

        var trained = ArtifactInstallerCore.ReadMetaScalar(conn, "trainingFold", swallowSqlite: true);
        if (ArtifactInstallerCore.IsFoldLimited(trained))
            throw new InvalidOperationException($"downloaded graph is a fold-limited evaluation build (trained on folds '{trained}')");

        using var stats = conn.CreateCommand();
        stats.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN a_id = b_id THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN strength IS NULL OR NOT (strength > 0) THEN 1 ELSE 0 END), 0)
            FROM pair
            """;
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var (pairs, selfPairs, badStrengths) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));

        if (pairs < MinPairs) throw new InvalidOperationException($"downloaded graph holds only {pairs} pairs");
        if (selfPairs > 0) throw new InvalidOperationException($"downloaded graph has {selfPairs} self-pairs");
        if (badStrengths > 0) throw new InvalidOperationException($"downloaded graph has {badStrengths} missing or non-positive strengths");
        if (manifest.PairCount > 0 && pairs < manifest.PairCount * 0.95)
            throw new InvalidOperationException($"downloaded graph holds {pairs} pairs, well short of the {manifest.PairCount} advertised");
        return pairs;
    }
}
