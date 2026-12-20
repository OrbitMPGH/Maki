namespace Maki.Metadata.ReaderCohorts;

public record ReaderCohortManifest : ArtifactManifestBase {
    [JsonPropertyName("cohortCount")] public int CohortCount { get; init; }
    [JsonPropertyName("cohortItemCount")] public long CohortItemCount { get; init; }
    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }
    [JsonPropertyName("trainedReaders")] public long TrainedReaders { get; init; }
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }
}

public record ReaderCohortResult(bool Installed, string Reason, long? CohortItemCount = null, object? ReasonArgs = null);

public class ReaderCohortInstaller(
    IHttpClientFactory httpClientFactory, ReaderCohortOptions options, ReaderCohortCache cache, IAppSettings settings,
    ILogger<ReaderCohortInstaller> logger) {
    public const string HttpClientName = "reader-cohorts";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "reader-cohorts-latest";
    private const long MinCohortItems = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.RecommendationsReaderCohorts, ct) != "false";
    public Task<ReaderCohortResult> InstallAsync(bool force = false, CancellationToken ct = default) =>
        ArtifactInstallerCore.InstallStandardAsync(
            IsEnabledAsync, httpClientFactory.CreateClient(HttpClientName), _installGate, settings, logger,
            new ArtifactInstallerCore.StandardInstallSpec<ReaderCohortManifest, ReaderCohortResult>(
                "Reader cohort", "reader cohorts", SettingKeys.RecommendationsReaderCohortsUrl, DefaultManifestUrl,
                SettingKeys.RecommendationsReaderCohortsGeneratedAt, options.DatabasePath, options.StagingDirectory, "reader-cohorts.db.partial",
                SupportedSchemaVersion, SupportedFormatVersion, MinCohortItems, m => m.CohortItemCount,
                m => ArtifactInstallerCore.IsFoldLimited(m.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(m.ReserveSpec),
                ValidateStaged, cache.SwapDatabaseAsync,
                r => new(false, r), rows => new(true, "install.readerCohorts.installed", rows, new { rows }),
                "install.readerCohorts.disabled", "install.readerCohorts.manifestUnavailable", "install.readerCohorts.manifestMalformed",
                "install.readerCohorts.schemaNewer", "install.readerCohorts.truncated", "install.readerCohorts.evaluationBuild", "install.readerCohorts.current"),
            force, ct);
    internal static long ValidateStaged(string staging, ReaderCohortManifest manifest) {
        using var conn = ArtifactInstallerCore.OpenStagedReadOnly(staging);
        ArtifactChecks.RequireIntegrity(conn, "file");
        ArtifactChecks.RefusePerUserTables(conn, "fetcher's");
        ArtifactChecks.RequireCompatibleFormat(conn, SupportedFormatVersion, "reader cohorts");
        ArtifactChecks.RefuseReservedBuild(conn, "reader cohorts");
        foreach (var table in new[] { "cohort", "cohort_item", "item_global" }) ArtifactInstallerCore.RequireTable(conn, table);
        if (ArtifactInstallerCore.IsFoldLimited(ArtifactInstallerCore.ReadMetaScalar(conn, "trainingFold")))
            throw new InvalidOperationException("downloaded file is a fold-limited evaluation build, not a full one");
        using var stats = conn.CreateCommand();
        stats.CommandText = "SELECT (SELECT COUNT(*) FROM cohort), (SELECT COUNT(*) FROM cohort_item), (SELECT COUNT(*) FROM item_global), (SELECT COALESCE(SUM(CASE WHEN readers IS NULL OR readers <= 0 THEN 1 ELSE 0 END), 0) FROM cohort), (SELECT COALESCE(SUM(CASE WHEN completions IS NULL OR completions <= 0 THEN 1 ELSE 0 END), 0) FROM cohort_item), (SELECT COALESCE(SUM(CASE WHEN mean IS NOT NULL AND NOT (mean > 0 AND mean <= 100) THEN 1 ELSE 0 END), 0) FROM cohort_item)";
        stats.CommandTimeout = 600;
        using var reader = stats.ExecuteReader();
        reader.Read();
        var (cohorts, cohortRows, globalRows, emptyCohorts, emptyRows, badMeans) =
            (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));
        if (cohorts is 0 or > byte.MaxValue) throw new InvalidOperationException($"downloaded file declares {cohorts} cohorts, which the row layout cannot carry");
        if (cohortRows < MinCohortItems) throw new InvalidOperationException($"downloaded file holds only {cohortRows} cohort rows");
        if (globalRows == 0) throw new InvalidOperationException("downloaded file has no global rows to divide cohort rates by");
        if (emptyCohorts > 0) throw new InvalidOperationException($"downloaded file has {emptyCohorts} cohorts with no readers");
        if (emptyRows > 0) throw new InvalidOperationException($"downloaded file has {emptyRows} cohort rows with no completions behind them");
        if (badMeans > 0) throw new InvalidOperationException($"downloaded file has {badMeans} cohort means outside the 1-100 score range");
        if (manifest.CohortItemCount > 0 && cohortRows < manifest.CohortItemCount * 0.95)
            throw new InvalidOperationException($"downloaded file holds {cohortRows} cohort rows, well short of the {manifest.CohortItemCount} advertised");
        return cohortRows;
    }
}
