namespace Maki.Metadata.RecoGraph;

public record RecoGraphManifest : ArtifactManifestBase
{
    [JsonPropertyName("pairCount")] public long PairCount { get; init; }
    [JsonPropertyName("seriesCount")] public long SeriesCount { get; init; }
    [JsonPropertyName("providers")] public string? Providers { get; init; }
}

public record RecoGraphResult(bool Installed, string Reason, long? PairCount = null, object? ReasonArgs = null);

public class RecoGraphInstaller(
    IHttpClientFactory httpClientFactory,
    RecoGraphOptions options,
    RecoGraphCache cache,
    IAppSettings settings,
    ILogger<RecoGraphInstaller> logger)
{
    public const string HttpClientName = "reco-graph";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "reco-graph-latest";
    private const long MinPairs = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.RecommendationsCoGraph, ct) != "false";

    public async Task<RecoGraphResult> InstallAsync(bool force = false, CancellationToken ct = default)
    {
        if (!await IsEnabledAsync(ct)) return new(false, "install.recoGraph.disabled");
        var client = httpClientFactory.CreateClient(HttpClientName);
        var (ok, manifest) = await ArtifactInstallerCore.FetchManifestAsync<RecoGraphManifest>(
            client, settings, SettingKeys.RecommendationsCoGraphUrl, DefaultManifestUrl, "Co-recommendation graph", logger, ct);
        if (!ok) return new(false, "install.recoGraph.manifestUnavailable");
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url)) return new(false, "install.recoGraph.manifestMalformed");
        if (manifest.SchemaVersion > SupportedSchemaVersion || ArtifactChecks.IsManifestFormatNewer(manifest.FormatVersion, SupportedFormatVersion))
        {
            logger.LogInformation("Ignoring the published co-recommendation graph: schema {Theirs}/format {FormatTheirs}, this build reads {Ours}/{FormatOurs}",
                manifest.SchemaVersion, manifest.FormatVersion ?? 1, SupportedSchemaVersion, SupportedFormatVersion);
            return new(false, "install.graph.schemaNewer");
        }

        if (ArtifactChecks.IsManifestReserveLimited(manifest.ReserveSpec))
        {
            logger.LogWarning("Refusing the published co-recommendation graph: reserveSpec '{Reserve}' is an evaluation build", manifest.ReserveSpec);
            return new(false, "install.graph.evaluationBuild");
        }

        if (manifest.PairCount < MinPairs) return new(false, "install.graph.truncated");
        if (!force && !await ArtifactInstallerCore.IsNewerThanLocalAsync(options.DatabasePath, settings, SettingKeys.RecommendationsCoGraphGeneratedAt, manifest.GeneratedAt, ct))
            return new(false, "install.recoGraph.current");

        return await ArtifactInstallerCore.RunGatedAsync(
            _installGate, options.StagingDirectory, "reco-edges.db.partial",
            async staging =>
            {
                await ArtifactInstallerCore.DownloadAndDecompressAsync(client, manifest.Url, manifest.SizeBytes, manifest.Sha256, staging, "the co-recommendation graph", logger, ct, sizeInKb: true);
                var pairs = ValidateStaged(staging, manifest);
                await cache.SwapDatabaseAsync(staging, ct);
                await ArtifactInstallerCore.StampGeneratedAtAsync(settings, SettingKeys.RecommendationsCoGraphGeneratedAt, manifest.GeneratedAt, ct);
                logger.LogInformation("Installed the co-recommendation graph ({Pairs} pairs)", pairs);
                return new RecoGraphResult(true, "install.recoGraph.installed", pairs, new { pairs });
            },
            reason => new RecoGraphResult(false, reason), "Co-recommendation graph", logger);
    }

    internal static long ValidateStaged(string staging, RecoGraphManifest manifest)
    {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RequireIntegrity(conn, "graph");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "co-recommendation graph");
        ArtifactChecks.RefuseReservedBuild(conn, "co-recommendation graph");
        ArtifactInstallerCore.RequireTable(conn, "pair");

        using var stats = conn.CreateCommand();
        stats.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN a_id = b_id THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN anilist_votes < 0 OR mal_votes < 0 THEN 1 ELSE 0 END), 0)
            FROM pair
            """;
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var (pairs, selfPairs, negativeVotes) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));

        if (pairs < MinPairs) throw new InvalidOperationException($"downloaded graph holds only {pairs} pairs");
        if (selfPairs > 0) throw new InvalidOperationException($"downloaded graph has {selfPairs} self-pairs");
        if (negativeVotes > 0) throw new InvalidOperationException($"downloaded graph has {negativeVotes} negative vote counts");
        if (manifest.PairCount > 0 && pairs < manifest.PairCount * 0.95)
            throw new InvalidOperationException($"downloaded graph holds {pairs} pairs, well short of the {manifest.PairCount} advertised");
        return pairs;
    }
}
