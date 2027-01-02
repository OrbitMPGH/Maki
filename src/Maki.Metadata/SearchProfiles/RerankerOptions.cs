namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// Locations and parameters for the optional local ONNX cross-encoder reranker
/// (<c>jinaai/jina-reranker-v1-turbo-en</c> int8, ~38 MB, Apache-2.0) used only as Stage 2 of descriptive
/// search. Downloaded lazily on first Describe search and idle-unloaded alongside the embedder.
/// </summary>
public record RerankerOptions(string ModelsRootDirectory)
{
    public const string DefaultFolderName = "jina-reranker-v1-turbo-en";

    // Pinned, so a change to the repository cannot change scores or break the tokenizer unnoticed.
    private const string Repository =
        "https://huggingface.co/jinaai/jina-reranker-v1-turbo-en/resolve/b8c14f4e723d9e0aab4732a7b7b93741eeeb77c2/";

    public const string DefaultModelUrl = Repository + "onnx/model_quantized.onnx";

    public const string DefaultVocabUrl = Repository + "vocab.json";

    public const string DefaultMergesUrl = Repository + "merges.txt";

    /// <summary>Environment variable to disable the Stage-2 reranker without turning off embeddings (<c>0</c> = off).</summary>
    public const string EnabledVariable = "MAKI_RERANKER_ENABLED";

    public string FolderName { get; init; } = DefaultFolderName;

    public string ModelFileName { get; init; } = "model_quantized.onnx";

    public string VocabFileName { get; init; } = "vocab.json";

    public string MergesFileName { get; init; } = "merges.txt";

    public string ModelUrl { get; init; } =
        Environment.GetEnvironmentVariable("MAKI_RERANKER_MODEL_URL") ?? DefaultModelUrl;

    public string VocabUrl { get; init; } =
        Environment.GetEnvironmentVariable("MAKI_RERANKER_VOCAB_URL") ?? DefaultVocabUrl;

    public string MergesUrl { get; init; } =
        Environment.GetEnvironmentVariable("MAKI_RERANKER_MERGES_URL") ?? DefaultMergesUrl;

    // Of the files at the pinned commit. A file from another address goes by its size alone.
    internal string? ModelSha256
    {
        get => field ?? (ModelUrl == DefaultModelUrl ? "3defdef1ae34e119bd704216087743e79665934c96aebabcb6077c239dc3ae66" : null);
        init;
    }

    internal string? VocabSha256
    {
        get => field ?? (VocabUrl == DefaultVocabUrl ? "62a861857691f39b92935580e929a31e7869056e5de5119ef81f5c62ffa1a4b5" : null);
        init;
    }

    internal string? MergesSha256
    {
        get => field ?? (MergesUrl == DefaultMergesUrl ? "34c90c55c32ada402c943c79555515b9eea2cbaf5bbcd970b012a2bc8e0ad331" : null);
        init;
    }

    public bool Enabled { get; init; } =
        !string.Equals(Environment.GetEnvironmentVariable(EnabledVariable), "0", StringComparison.Ordinal);

    /// <summary>
    /// Total sequence length budget for query and card together. A budget of 256 cut the synopsis
    /// off and cost the previous model 0.10 MRR on 80 queries.
    /// </summary>
    public int MaxTokens { get; init; } = 384;

    /// <summary>
    /// Maximum query tokens before truncation, leaving the rest of <see cref="MaxTokens"/> for the candidate card.
    /// People describe what they remember at length: 64 scored 0.162 MRR on 192 real questions, 128 and 256 both 0.180.
    /// </summary>
    public int MaxQueryTokens { get; init; } = 128;

    /// <summary>How many top Stage-1 candidates are rescored by the cross-encoder.</summary>
    public int RerankDepth { get; init; } = 40;

    public string ModelDirectory => Path.Combine(ModelsRootDirectory, FolderName);

    public string ModelPath => Path.Combine(ModelDirectory, ModelFileName);

    public string VocabPath => Path.Combine(ModelDirectory, VocabFileName);

    public string MergesPath => Path.Combine(ModelDirectory, MergesFileName);
}
