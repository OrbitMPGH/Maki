namespace Maki.Metadata.Feel;

public record FeelVectorManifest : ArtifactManifestBase {
    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }
    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }
    [JsonPropertyName("trainedReaders")] public long TrainedReaders { get; init; }
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }
}

public record FeelVectorResult(bool Installed, string Reason, long? ItemCount = null, object? ReasonArgs = null);

public class FeelVectorInstaller(
    IHttpClientFactory httpClientFactory, FeelVectorOptions options, VectorIndexCache index, IAppSettings settings,
    ILogger<FeelVectorInstaller> logger) {
    public const string HttpClientName = "feel-vectors";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "feel-vectors-latest";
    public const long MinItems = 1000;
    public const int MinDimensions = 16;
    public const int MaxDimensions = 2048;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.RecommendationsFeelVectors, ct) != "false";
    public Task<FeelVectorResult> InstallAsync(bool force = false, CancellationToken ct = default) =>
        ArtifactInstallerCore.InstallStandardAsync(
            IsEnabledAsync, httpClientFactory.CreateClient(HttpClientName), _installGate, settings, logger,
            new ArtifactInstallerCore.StandardInstallSpec<FeelVectorManifest, FeelVectorResult>(
                "Feel vector", "feel vectors", SettingKeys.RecommendationsFeelVectorsUrl, DefaultManifestUrl,
                SettingKeys.RecommendationsFeelVectorsGeneratedAt, options.DatabasePath, options.StagingDirectory, "feel-vectors.db.partial",
                SupportedSchemaVersion, SupportedFormatVersion, MinItems, m => m.ItemCount,
                m => !ArtifactInstallerCore.IsFullPopulation(m.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(m.ReserveSpec),
                (s, _) => ValidateStaged(s), (s, c) => index.ReplaceLayerAsync(s, options.DatabasePath, c),
                r => new(false, r), items => new(true, "install.feelVectors.installed", items, new { items }),
                "install.feelVectors.disabled", "install.feelVectors.manifestUnavailable", "install.feelVectors.manifestMalformed",
                "install.feelVectors.schemaNewer", "install.feelVectors.truncated", "install.feelVectors.evaluationBuild", "install.feelVectors.current"),
            force, ct);
    internal static long ValidateStaged(string staging) =>
        ArtifactInstallerCore.ValidateItemVectors(staging, "feel vectors", SupportedFormatVersion, MinItems, requireFullFold: true, forbidExtraTables: true, MinDimensions, MaxDimensions);
}
