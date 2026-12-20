namespace Maki.Metadata.RecoGraph;

public record RecoGraphManifest : ArtifactManifestBase {
    [JsonPropertyName("pairCount")] public long PairCount { get; init; }
    [JsonPropertyName("seriesCount")] public long SeriesCount { get; init; }
    [JsonPropertyName("providers")] public string? Providers { get; init; }
}

public record RecoGraphResult(bool Installed, string Reason, long? PairCount = null, object? ReasonArgs = null);

public class RecoGraphInstaller(
    IHttpClientFactory httpClientFactory, RecoGraphOptions options, RecoGraphCache cache, IAppSettings settings,
    ILogger<RecoGraphInstaller> logger) {
    public const string HttpClientName = "reco-graph";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "reco-graph-latest";
    private const long MinPairs = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.RecommendationsCoGraph, ct) != "false";
    public Task<RecoGraphResult> InstallAsync(bool force = false, CancellationToken ct = default) =>
        ArtifactInstallerCore.InstallStandardAsync(
            IsEnabledAsync, httpClientFactory.CreateClient(HttpClientName), _installGate, settings, logger,
            new ArtifactInstallerCore.StandardInstallSpec<RecoGraphManifest, RecoGraphResult>(
                "Co-recommendation graph", "the co-recommendation graph", SettingKeys.RecommendationsCoGraphUrl, DefaultManifestUrl,
                SettingKeys.RecommendationsCoGraphGeneratedAt, options.DatabasePath, options.StagingDirectory, "reco-edges.db.partial",
                SupportedSchemaVersion, SupportedFormatVersion, MinPairs, m => m.PairCount,
                m => ArtifactChecks.IsManifestReserveLimited(m.ReserveSpec), ValidateStaged, cache.SwapDatabaseAsync,
                r => new(false, r), pairs => new(true, "install.recoGraph.installed", pairs, new { pairs }),
                "install.recoGraph.disabled", "install.recoGraph.manifestUnavailable", "install.recoGraph.manifestMalformed",
                "install.graph.schemaNewer", "install.graph.truncated", "install.graph.evaluationBuild", "install.recoGraph.current",
                SizeInKb: true, EvalBeforeTruncated: true),
            force, ct);
    internal static long ValidateStaged(string staging, RecoGraphManifest manifest) {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RequireIntegrity(conn, "graph");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "co-recommendation graph");
        ArtifactChecks.RefuseReservedBuild(conn, "co-recommendation graph");
        ArtifactInstallerCore.RequireTable(conn, "pair");
        using var stats = conn.CreateCommand();
        stats.CommandText = "SELECT COUNT(*), COALESCE(SUM(CASE WHEN a_id = b_id THEN 1 ELSE 0 END), 0), COALESCE(SUM(CASE WHEN anilist_votes < 0 OR mal_votes < 0 THEN 1 ELSE 0 END), 0) FROM pair";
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
