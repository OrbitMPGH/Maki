namespace Maki.Api.Services;

public class SemanticSearchState(
    EmbeddingOptions options, SemanticSearcher searcher, EmbeddingIndexStatus indexStatus, PrebuiltIndexInstaller prebuilt,
    EmbeddingModelSwitcher modelSwitcher) {
    public const string Warming = "warming";
    public const string Preparing = "preparing";
    public const string Off = "off";
    public const string Unavailable = "unavailable";
    public string FallbackReason() => Classify(
        options.Enabled, searcher.IsAvailable(), searcher.CanEmbed(),
        indexStatus.Running || prebuilt.Installing || modelSwitcher.Switching);
    public static string Classify(bool enabled, bool indexed, bool canEmbed, bool preparing) {
        if (indexed && canEmbed) return Warming;
        if (preparing) return Preparing;
        return enabled ? Unavailable : Off;
    }
}
