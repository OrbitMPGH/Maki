namespace Maki.Metadata.Embedding;

public record EmbeddingOptions(string ModelsRootDirectory, string VectorDbPath, string StagingDirectory, EmbeddingModelProfile Model) {
    public EmbeddingModelProfile Model { get; set; } = Model;
    public bool Enabled { get; set; } = true;
    public int Dimensions => Model.Dimensions;
    public int MaxTokens { get; init; } = 512;
    public EmbeddingProvider Provider { get; init; } =
        EmbeddingRuntime.ResolveProvider(Environment.GetEnvironmentVariable(EmbeddingRuntime.ProviderVariable));
    public EmbeddingPrecision Precision =>
        PrecisionOverride ??
        EmbeddingRuntime.ResolvePrecision(Environment.GetEnvironmentVariable(EmbeddingRuntime.PrecisionVariable), Provider);
    public int BatchSize =>
        BatchSizeOverride ??
        EmbeddingRuntime.ResolveBatchSize(Environment.GetEnvironmentVariable(EmbeddingRuntime.BatchSizeVariable), Provider);
    public EmbeddingPrecision? PrecisionOverride { get; init; }
    public int? BatchSizeOverride { get; init; }
    public bool MapWeights { get; init; } =
        !string.Equals(Environment.GetEnvironmentVariable("MAKI_EMBED_MMAP"), "0", Ordinal);
    public string ModelVersion => Model.Version;
    public string ModelDirectory => Path.Combine(ModelsRootDirectory, Model.FolderName);
    public string ModelFileName =>
        Model.ModelDataUrl is null
            ? EmbeddingRuntime.LocalFileName(Precision)
            : Path.GetFileName(new Uri(Model.ModelUrlFor(Precision)).AbsolutePath);
    public string VocabFileName { get; init; } = "vocab.txt";

    public string ModelUrl => Environment.GetEnvironmentVariable("MAKI_EMBED_MODEL_URL") ?? Model.ModelUrlFor(Precision);
    public string VocabUrl => Environment.GetEnvironmentVariable("MAKI_EMBED_VOCAB_URL") ?? Model.VocabUrl;
    public string ModelPath => Path.Combine(ModelDirectory, ModelFileName);
    public string ModelDataPath => Model.ModelDataUrlFor(Precision) is { } url
        ? Path.Combine(ModelDirectory, Path.GetFileName(new Uri(url).AbsolutePath))
        : Path.Combine(ModelDirectory, ModelFileName + "_data");
    public string MergesPath => Path.Combine(ModelDirectory, "merges.txt");
    public string VocabPath => Path.Combine(ModelDirectory, VocabFileName);

    /// <summary>Durable memory-mapped prebuilt embedding base installed from compact wire downloads.</summary>
    public string DurableBasePath => Path.ChangeExtension(VectorDbPath, ".mkemb");
}
