namespace Maki.Metadata.Taste;

public record TasteVectorManifest : ArtifactManifestBase {
    [JsonPropertyName("itemCount")] public long ItemCount { get; init; }
    [JsonPropertyName("dimensions")] public int Dimensions { get; init; }
    [JsonPropertyName("trainedReaders")] public long TrainedReaders { get; init; }
    [JsonPropertyName("trainingFold")] public string? TrainingFold { get; init; }
}

public record TasteVectorResult(bool Installed, string Reason, long? ItemCount = null, object? ReasonArgs = null);

public class TasteVectorInstaller(
    IHttpClientFactory httpClientFactory, TasteVectorOptions options, VectorIndexCache index, IAppSettings settings,
    ILogger<TasteVectorInstaller> logger) {
    public const string HttpClientName = "taste-vectors";
    public const int SupportedSchemaVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string ReleaseTag = "taste-vectors-latest";
    private const long MinItems = 1000;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    public string DefaultManifestUrl => ArtifactInstallerCore.ManifestUrlFor(ReleaseTag);
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.RecommendationsTasteVectors, ct) != "false";
    public Task<TasteVectorResult> InstallAsync(bool force = false, CancellationToken ct = default) =>
        ArtifactInstallerCore.InstallStandardAsync(
            IsEnabledAsync, httpClientFactory.CreateClient(HttpClientName), _installGate, settings, logger,
            new ArtifactInstallerCore.StandardInstallSpec<TasteVectorManifest, TasteVectorResult>(
                "Behavioural vector", "behavioural vectors", SettingKeys.RecommendationsTasteVectorsUrl, DefaultManifestUrl,
                SettingKeys.RecommendationsTasteVectorsGeneratedAt, options.DatabasePath, options.StagingDirectory, "taste-vectors.db.partial",
                SupportedSchemaVersion, SupportedFormatVersion, MinItems, m => m.ItemCount,
                m => ArtifactInstallerCore.IsFoldLimited(m.TrainingFold) || ArtifactChecks.IsManifestReserveLimited(m.ReserveSpec),
                (s, _) => ValidateStaged(s), (s, c) => index.ReplaceLayerAsync(s, options.DatabasePath, c),
                r => new(false, r), items => new(true, "install.tasteVectors.installed", items, new { items }),
                "install.tasteVectors.disabled", "install.tasteVectors.manifestUnavailable", "install.tasteVectors.manifestMalformed",
                "install.tasteVectors.schemaNewer", "install.tasteVectors.truncated", "install.tasteVectors.evaluationBuild", "install.tasteVectors.current"),
            force, ct);
    internal static long ValidateStaged(string staging) =>
        ArtifactInstallerCore.ValidateItemVectors(staging, "taste vectors", SupportedFormatVersion, MinItems, requireFullFold: false, forbidExtraTables: false);
}
