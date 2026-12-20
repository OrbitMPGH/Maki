namespace Maki.Metadata.Embedding;

public record ModelSwitchStart(bool Started, string Model, string Reason);

public class EmbeddingModelSwitcher(
    EmbeddingOptions options, EmbeddingModelStore modelStore, TextEmbedder embedder, VectorIndexCache cache,
    PrebuiltIndexInstaller prebuilt, EmbeddingIndexStatus indexStatus, IAppSettings settings,
    ILogger<EmbeddingModelSwitcher> logger) {
    readonly SemaphoreSlim _gate = new(1, 1);
    volatile bool _switching;
    volatile string? _lastError;
    volatile object? _lastErrorArgs;
    public bool Switching => _switching;
    internal Task Running { get; private set; } = Task.CompletedTask;
    public string? LastError => _lastError;
    public object? LastErrorArgs => _lastErrorArgs;
    public string CurrentModel => options.Enabled ? options.Model.Kind : EmbeddingModelProfile.OffKind;
    public ModelSwitchStart Start(string? kind) {
        var off = EmbeddingModelProfile.IsOff(kind);
        var target = off ? null : EmbeddingModelProfile.Resolve(kind);
        var targetKind = off ? EmbeddingModelProfile.OffKind : target!.Kind;
        if (Eq(targetKind, CurrentModel))
            return new ModelSwitchStart(false, targetKind, "install.embeddingModel.alreadyOn");
        if (indexStatus.Running) return new ModelSwitchStart(false, CurrentModel, "install.embeddingModel.indexingRunning");

        if (!_gate.Wait(0)) return new ModelSwitchStart(false, CurrentModel, "install.embeddingModel.switchInProgress");
        _switching = true;
        _lastError = null;
        _lastErrorArgs = null;
        Running = Task.Run(() => RunAsync(targetKind, target));
        return new ModelSwitchStart(true, targetKind, "install.embeddingModel.switching");
    }

    internal static (string? Error, object? Args) Outcome(bool modelReady, PrebuiltIndexResult install) {
        if (!modelReady) return ("install.embeddingModel.downloadFailed", null);
        if (install.Installed || install.Reason == PrebuiltIndexInstaller.CurrentReason) return (null, null);
        return install.Reason.StartsWith("install.", Ordinal)
            ? (install.Reason, install.ReasonArgs)
            : ("install.embeddingModel.switchFailed", null);
    }

    async Task RunAsync(string targetKind, EmbeddingModelProfile? target) {
        try {
            logger.LogInformation("Switching embedding model to {Model}…", targetKind);
            await settings.SetAsync(RecommendationsEmbeddingModel, targetKind);
            if (target is null) {

                options.Enabled = false;
                cache.Invalidate();
                embedder.Reset();
                _lastError = null;
                logger.LogInformation("Embeddings turned off");
                return;
            }

            options.Enabled = true;
            options.Model = target;
            cache.Invalidate();
            embedder.Reset();
            await modelStore.EnsureAsync();
            var modelReady = await embedder.EnsureReadyAsync();

            var install = await prebuilt.InstallAsync();
            (_lastError, _lastErrorArgs) = Outcome(modelReady, install);
            if (_lastError is null)
                logger.LogInformation("Model switch to {Model} complete, prebuilt index installed ({Rows} rows)", targetKind, install.RowCount);
            else if (_lastError == PrebuiltIndexInstaller.AlreadyRunningReason)
                logger.LogInformation("Model switch to {Model} complete; the index download is already running elsewhere", targetKind);
            else {

                logger.LogWarning("Model switch to {Model} finished with a caveat (reason code {Reason})", targetKind, _lastError);
            }
        } catch (Exception ex) {
            _lastError = "install.embeddingModel.switchFailed";
            _lastErrorArgs = null;
            logger.LogError(ex, "Model switch to {Model} failed", targetKind);
        } finally {
            _switching = false;
            _gate.Release();
        }
    }
}
