namespace Maki.Metadata.Ease;

public record EaseManifest : ArtifactManifestBase {
    [JsonPropertyName("weightCount")] public long WeightCount { get; init; }
    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }
    [JsonPropertyName("trainedReaders")] public long TrainedReaders { get; init; }
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }
}

public record EaseResult(bool Installed, string Reason, long? WeightCount = null, object? ReasonArgs = null);

public class EaseInstaller(
    IHttpClientFactory httpClientFactory, EaseOptions options, EaseCache cache, IAppSettings settings,
    ILogger<EaseInstaller> logger) {
    public const string HttpClientName = "ease-table";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "ease-table-latest";
    internal const long MinWeights = 100_000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        !string.Equals(await settings.GetAsync(SettingKeys.RecommendationsEase, ct), "false", StringComparison.OrdinalIgnoreCase);
    public Task<EaseResult> InstallAsync(bool force = false, CancellationToken ct = default) =>
        ArtifactInstallerCore.InstallStandardAsync(
            IsEnabledAsync, httpClientFactory.CreateClient(HttpClientName), _installGate, settings, logger,
            new ArtifactInstallerCore.StandardInstallSpec<EaseManifest, EaseResult>(
                "Also-finished table", "the also-finished table", SettingKeys.RecommendationsEaseUrl, DefaultManifestUrl,
                SettingKeys.RecommendationsEaseGeneratedAt, options.DatabasePath,
                options.StagingDirectory ?? Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath))!, "ease-table.db.partial",
                SupportedSchemaVersion, SupportedFormatVersion, MinWeights, m => m.WeightCount,
                m => ArtifactInstallerCore.IsFoldLimited(m.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(m.ReserveSpec),
                (s, m) => ValidateStaged(s, m.WeightCount), cache.SwapDatabaseAsync,
                r => new(false, r), weights => new(true, "install.ease.installed", weights, new { weights }),
                "install.ease.disabled", "install.ease.manifestUnavailable", "install.ease.manifestMalformed",
                "install.ease.schemaNewer", "install.ease.truncated", "install.ease.evaluationBuild", "install.ease.current"),
            force, ct);
    internal static long ValidateStaged(string staging, long advertisedWeights = 0) {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RefusePerUserTables(conn, "builder's");
        ArtifactChecks.RequireIntegrity(conn, "table");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "EASE table");
        ArtifactChecks.RefuseReservedBuild(conn, "EASE table");
        ArtifactInstallerCore.RequireTable(conn, "weight");
        var trained = ArtifactInstallerCore.ReadMetaScalar(conn, "trainingFold", missingTableError: "downloaded file has no meta table");
        if (string.IsNullOrWhiteSpace(trained)) throw new InvalidOperationException("downloaded table does not say which readers it was trained on");
        if (ArtifactInstallerCore.IsFoldLimited(trained)) throw new InvalidOperationException($"downloaded table is a fold-limited evaluation build (trained on folds '{trained}')");
        using var stats = conn.CreateCommand();
        stats.CommandText = "SELECT COUNT(*), COALESCE(SUM(CASE WHEN seed_id = item_id THEN 1 ELSE 0 END), 0), COALESCE(SUM(CASE WHEN weight IS NULL OR weight = 0 OR ABS(weight) > 3.4028234663852886e38 THEN 1 ELSE 0 END), 0) FROM weight";
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var (weights, self, empty) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        if (weights < MinWeights) throw new InvalidOperationException($"downloaded table holds only {weights} weights");
        if (self > 0) throw new InvalidOperationException($"downloaded table has {self} self-weights");
        if (empty > 0) throw new InvalidOperationException($"downloaded table has {empty} missing, zero or non-finite weights");
        if (advertisedWeights > 0 && weights < advertisedWeights * 0.95)
            throw new InvalidOperationException($"downloaded table holds {weights} weights, well short of the {advertisedWeights} advertised");
        return weights;
    }
}
