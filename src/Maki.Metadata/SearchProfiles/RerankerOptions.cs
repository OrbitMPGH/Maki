namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// Locations and parameters for the optional local ONNX cross-encoder reranker
/// (<c>Xenova/ms-marco-MiniLM-L-12-v2</c> int8, ~34 MB) used only as Stage 2 of descriptive
/// search. Downloaded lazily on first Describe search and idle-unloaded alongside the embedder.
/// </summary>
public record RerankerOptions(string ModelsRootDirectory)
{
    public const string DefaultFolderName = "ms-marco-MiniLM-L-12-v2";

    public const string DefaultModelUrl =
        "https://huggingface.co/Xenova/ms-marco-MiniLM-L-12-v2/resolve/main/onnx/model_quantized.onnx";

    public const string DefaultVocabUrl =
        "https://huggingface.co/Xenova/ms-marco-MiniLM-L-12-v2/resolve/main/vocab.txt";

    /// <summary>Environment variable to disable the Stage-2 reranker without turning off embeddings (<c>0</c> = off).</summary>
    public const string EnabledVariable = "MAKI_RERANKER_ENABLED";

    public string FolderName { get; init; } = DefaultFolderName;

    public string ModelFileName { get; init; } = "model_quantized.onnx";

    public string VocabFileName { get; init; } = "vocab.txt";

    public string ModelUrl { get; init; } =
        Environment.GetEnvironmentVariable("MAKI_RERANKER_MODEL_URL") ?? DefaultModelUrl;

    public string VocabUrl { get; init; } =
        Environment.GetEnvironmentVariable("MAKI_RERANKER_VOCAB_URL") ?? DefaultVocabUrl;

    public bool Enabled { get; init; } =
        !string.Equals(Environment.GetEnvironmentVariable(EnabledVariable), "0", StringComparison.Ordinal);

    /// <summary>
    /// Total sequence length budget (<c>[CLS] query [SEP] doc [SEP]</c>). The synopsis sits last on
    /// the card, and 256 cut it off: on 80 held-out queries that dropped the model's own MRR from
    /// 0.78 to 0.68.
    /// </summary>
    public int MaxTokens { get; init; } = 384;

    /// <summary>Maximum query tokens before truncation, leaving the rest of <see cref="MaxTokens"/> for the candidate card.</summary>
    public int MaxQueryTokens { get; init; } = 64;

    /// <summary>How many query-document pairs run per ONNX forward pass.</summary>
    public int BatchSize { get; init; } = 16;

    /// <summary>How many top Stage-1 candidates are rescored by the cross-encoder.</summary>
    public int RerankDepth { get; init; } = 40;

    public string ModelDirectory => Path.Combine(ModelsRootDirectory, FolderName);

    public string ModelPath => Path.Combine(ModelDirectory, ModelFileName);

    public string VocabPath => Path.Combine(ModelDirectory, VocabFileName);
}
