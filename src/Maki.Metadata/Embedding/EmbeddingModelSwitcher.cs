namespace Maki.Metadata.Embedding;

public record ModelSwitchStart(bool Started, string Model, string Reason);

public class EmbeddingModelSwitcher(
    EmbeddingOptions options,
    EmbeddingModelStore modelStore,
    TextEmbedder embedder,
    VectorIndexCache cache,
    PrebuiltIndexInstaller prebuilt,
    EmbeddingIndexStatus indexStatus,
    IAppSettings settings,
    ILogger<EmbeddingModelSwitcher> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _switching;
    private volatile string? _lastError;
    private volatile object? _lastErrorArgs;
    public bool Switching => _switching;

    internal Task Running { get; private set; } = Task.CompletedTask;

    public string? LastError => _lastError;
    public object? LastErrorArgs => _lastErrorArgs;
    public string CurrentModel => options.Enabled ? options.Model.Kind : EmbeddingModelProfile.OffKind;

    public ModelSwitchStart Start(string? kind)
    {
        var off = EmbeddingModelProfile.IsOff(kind);
        var target = off ? null : EmbeddingModelProfile.Resolve(kind);
        var targetKind = off ? EmbeddingModelProfile.OffKind : target!.Kind;

        if (string.Equals(targetKind, CurrentModel, StringComparison.Ordinal))
            return new ModelSwitchStart(false, targetKind, "install.embeddingModel.alreadyOn");

        if (indexStatus.Running) return new ModelSwitchStart(false, CurrentModel, "install.embeddingModel.indexingRunning");

        // Non-blocking acquire: hold the gate for the whole background run so a second request
        // can't start an overlapping switch. Released in RunAsync's finally.
        if (!_gate.Wait(0)) return new ModelSwitchStart(false, CurrentModel, "install.embeddingModel.switchInProgress");
        _switching = true;
        _lastError = null;
        _lastErrorArgs = null;
        Running = Task.Run(() => RunAsync(targetKind, target));
        return new ModelSwitchStart(true, targetKind, "install.embeddingModel.switching");
    }

    internal static (string? Error, object? Args) Outcome(bool modelReady, PrebuiltIndexResult install)
    {
        if (!modelReady) return ("install.embeddingModel.downloadFailed", null);
        if (install.Installed || install.Reason == PrebuiltIndexInstaller.CurrentReason) return (null, null);
        return install.Reason.StartsWith("install.", StringComparison.Ordinal)
            ? (install.Reason, install.ReasonArgs)
            : ("install.embeddingModel.switchFailed", null);
    }

    private async Task RunAsync(string targetKind, EmbeddingModelProfile? target)
    {
        try
        {
            logger.LogInformation("Switching embedding model to {Model}…", targetKind);
            await settings.SetAsync(SettingKeys.RecommendationsEmbeddingModel, targetKind);

            if (target is null)
            {
                // Turn embeddings off: disable, then drop the caches so search/recs fall back to
                // lexical/genre immediately. Nothing to download.
                options.Enabled = false;
                cache.Invalidate();
                embedder.Reset();
                _lastError = null;
                logger.LogInformation("Embeddings turned off");
                return;
            }

            // Repoint first, then drop the caches that were built for the old model. A search in
            // this window sees a width mismatch and falls back to titles — degraded, never wrong.
            options.Enabled = true;
            options.Model = target;
            cache.Invalidate();
            embedder.Reset();

            await modelStore.EnsureAsync();            // downloads the target ONNX + vocab if missing
            var modelReady = await embedder.EnsureReadyAsync();

            // Not forced: the installer already treats vectors stamped with another model as worth
            // replacing, so a switch fetches the target's index when the file holds anything else and
            // leaves it alone when turning embeddings back on finds the right vectors still on disk.
            var install = await prebuilt.InstallAsync();
            (_lastError, _lastErrorArgs) = Outcome(modelReady, install);

            if (_lastError is null)
            {
                logger.LogInformation("Model switch to {Model} complete, prebuilt index installed ({Rows} rows)",
                    targetKind, install.RowCount);
            }
            else if (_lastError == PrebuiltIndexInstaller.AlreadyRunningReason)
            {
                logger.LogInformation(
                    "Model switch to {Model} complete; the index download is already running elsewhere", targetKind);
            }
            else
            {
                // _lastError is a catalogue key the settings page words; the log names it as a code.
                logger.LogWarning("Model switch to {Model} finished with a caveat (reason code {Reason})", targetKind, _lastError);
            }
        }
        catch (Exception ex)
        {
            _lastError = "install.embeddingModel.switchFailed";
            _lastErrorArgs = null;
            logger.LogError(ex, "Model switch to {Model} failed", targetKind);
        }
        finally
        {
            _switching = false;
            _gate.Release();
        }
    }
}
