namespace Maki.Metadata.Embedding;

public enum EmbeddingPooling
{
    Cls,
    Mean,
    LastToken,
    Pooled,
}

public enum EmbeddingTokenizer
{
    WordPiece,
    ByteLevelBpe,
    SentencePiece,
}

public sealed record DecoderGraph(int Layers, int KeyValueHeads, int HeadDimension);

public sealed record EmbeddingModelProfile(
    string Kind,
    string FolderName,
    int Dimensions,
    string Version,
    string ModelUrl,
    string VocabUrl,
    string PrebuiltTag)
{
    public EmbeddingPooling Pooling { get; init; } = EmbeddingPooling.Cls;
    public bool PassageFacets { get; init; }
    public EmbeddingTokenizer TokenizerKind { get; init; } = EmbeddingTokenizer.WordPiece;
    public long BeginOfSequenceToken { get; init; } = 2;
    public long EndOfSequenceToken { get; init; } = 1;
    public bool FairseqTokenIds { get; init; }
    public DecoderGraph? Decoder { get; init; }
    public string? MergesUrl { get; init; }
    public string? ModelDataUrl { get; init; }
    public string QueryPrefix { get; init; } = "Represent this sentence for searching relevant passages: ";
    public string PassagePrefix { get; init; } = "";

    public static readonly EmbeddingModelProfile Base = new(
        Kind: "base",
        FolderName: "snowflake-arctic-embed-m-v1.5",
        Dimensions: 256,
        // q4: dropped the genre/theme facet block from the embedded text and preferred the
        // MangaUpdates description where present (see SeriesEmbeddingIndexer.BuildText).
        // q5: bge-base-en-v1.5 to snowflake-arctic-embed-m.
        // q6: arctic-embed-m to arctic-embed-m-v1.5 at 256 dimensions. The version string is what
        // stops a v1 index being installed into a v1.5 install; PrebuiltIndexInstaller compares it
        // exactly. With no prebuilt index published for it, an upgraded install has no usable
        // vectors until an admin runs the local pass.
        Version: "snowflake-arctic-embed-m-v1.5-256-q6",
        ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/onnx/model_quantized.onnx",
        VocabUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/vocab.txt",
        // A new tag rather than the old one: installs still on v1 keep reading embeddings-base-latest,
        // and this one can be published before the release that reads it.
        PrebuiltTag: "embeddings-base-v15-256-latest")
    {
        Pooling = EmbeddingPooling.Pooled,
    };

    public static readonly EmbeddingModelProfile ArcticV1 = new(
        Kind: "arctic-m",
        FolderName: "snowflake-arctic-embed-m",
        Dimensions: 768,
        Version: "snowflake-arctic-embed-m-q5",
        ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m/resolve/main/onnx/model_quantized.onnx",
        VocabUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m/resolve/main/vocab.txt",
        PrebuiltTag: "embeddings-base-latest");

    public static IReadOnlyList<string> RetiredFolderNames { get; } =
        ["bge-small-en-v1.5", "bge-base-en-v1.5", "bge-large-en-v1.5", "snowflake-arctic-embed-m"];

    public static IReadOnlyDictionary<string, EmbeddingModelProfile> Candidates { get; } = BuildCandidates();

    private static Dictionary<string, EmbeddingModelProfile> BuildCandidates()
    {
        var v15 = new EmbeddingModelProfile(
            Kind: "arctic-m15",
            FolderName: "snowflake-arctic-embed-m-v1.5",
            Dimensions: 768,
            Version: "snowflake-arctic-embed-m-v1.5-eval",
            ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/onnx/model_quantized.onnx",
            VocabUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/vocab.txt",
            PrebuiltTag: "unpublished")
        {
            // Snowflake's export pools (CLS) and normalizes inside the graph, unlike v1's.
            Pooling = EmbeddingPooling.Pooled,
        };

        // A GTE-multilingual encoder despite the name: 305M parameters, a 250k XLM-R vocabulary,
        // pooled and normalized inside the graph. The repo ships only tokenizer.json, so the vocab
        // is xlm-roberta's SentencePiece model with the fairseq id shift (FairseqTokenIds).
        var v2 = new EmbeddingModelProfile(
            Kind: "arctic-m2",
            FolderName: "snowflake-arctic-embed-m-v2.0",
            Dimensions: 768,
            Version: "snowflake-arctic-embed-m-v2.0-eval",
            ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v2.0/resolve/main/onnx/model_quantized.onnx",
            VocabUrl: "https://huggingface.co/FacebookAI/xlm-roberta-base/resolve/main/sentencepiece.bpe.model",
            PrebuiltTag: "unpublished")
        {
            Pooling = EmbeddingPooling.Pooled,
            TokenizerKind = EmbeddingTokenizer.SentencePiece,
            FairseqTokenIds = true,
            BeginOfSequenceToken = 0,
            EndOfSequenceToken = 2,
            QueryPrefix = "query: ",
            PassagePrefix = "",
        };

        static EmbeddingModelProfile Narrow(EmbeddingModelProfile profile, int dimensions) => profile with
        {
            Kind = $"{profile.Kind}-{dimensions}",
            Dimensions = dimensions,
            Version = $"{profile.Version}-{dimensions}",
        };

        var all = new[] { ArcticV1, v15, Narrow(v15, 256), v2, Narrow(v2, 256) };
        return all.ToDictionary(p => p.Kind, StringComparer.OrdinalIgnoreCase);
    }

    public string ModelUrlFor(EmbeddingPrecision precision) =>
        precision == EmbeddingPrecision.Int8
            ? ModelUrl
            : ModelUrl[..(ModelUrl.LastIndexOf('/') + 1)] + EmbeddingRuntime.UpstreamFileName(precision);

    public string? ModelDataUrlFor(EmbeddingPrecision precision) =>
        ModelDataUrl is null ? null : ModelUrlFor(precision) + "_data";

    public const string OffKind = "off";
    public static bool IsOff(string? kind) => string.Equals(kind, OffKind, StringComparison.OrdinalIgnoreCase);
    public static EmbeddingModelProfile Resolve(string? kind) => Base;
}
