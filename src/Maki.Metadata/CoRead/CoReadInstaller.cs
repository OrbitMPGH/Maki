namespace Maki.Metadata.CoRead;

public record CoReadManifest : ArtifactManifestBase {
    [JsonPropertyName("pairCount")] public long PairCount { get; init; }
    [JsonPropertyName("seriesCount")] public long SeriesCount { get; init; }
    [JsonPropertyName("userCount")] public long UserCount { get; init; }
}

public record CoReadResult(bool Installed, string Reason, long? PairCount = null, object? ReasonArgs = null);

public class CoReadInstaller(
    IHttpClientFactory httpClientFactory, CoReadOptions options, CoReadCache cache, IAppSettings settings,
    ILogger<CoReadInstaller> logger) {
    public const string HttpClientName = "coread-graph";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "coread-graph-latest";
    private const long MinPairs = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.RecommendationsCoRead, ct) != "false";
    public Task<CoReadResult> InstallAsync(bool force = false, CancellationToken ct = default) =>
        ArtifactInstallerCore.InstallStandardAsync(
            IsEnabledAsync, httpClientFactory.CreateClient(HttpClientName), _installGate, settings, logger,
            new ArtifactInstallerCore.StandardInstallSpec<CoReadManifest, CoReadResult>(
                "Co-read graph", "the co-read graph", SettingKeys.RecommendationsCoReadUrl, DefaultManifestUrl,
                SettingKeys.RecommendationsCoReadGeneratedAt, options.DatabasePath, options.StagingDirectory, "coread-edges.db.partial",
                SupportedSchemaVersion, SupportedFormatVersion, MinPairs, m => m.PairCount,
                m => ArtifactChecks.IsManifestReserveLimited(m.ReserveSpec), ValidateStaged, cache.SwapDatabaseAsync,
                r => new(false, r), pairs => new(true, "install.coread.installed", pairs, new { pairs }),
                "install.coread.disabled", "install.coread.manifestUnavailable", "install.coread.manifestMalformed",
                "install.graph.schemaNewer", "install.graph.truncated", "install.graph.evaluationBuild", "install.coread.current",
                EvalBeforeTruncated: true),
            force, ct);
    internal static long ValidateStaged(string staging, CoReadManifest manifest) {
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
        stats.CommandText = "SELECT COUNT(*), COALESCE(SUM(CASE WHEN a_id = b_id THEN 1 ELSE 0 END), 0), COALESCE(SUM(CASE WHEN strength IS NULL OR NOT (strength > 0) THEN 1 ELSE 0 END), 0) FROM pair";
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
