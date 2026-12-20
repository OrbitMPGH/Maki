namespace Maki.Metadata.Embedding;

public enum EmbeddingPooling { Cls, Mean, LastToken, Pooled }
public enum EmbeddingTokenizer { WordPiece, ByteLevelBpe, SentencePiece }
public sealed record DecoderGraph(int Layers, int KeyValueHeads, int HeadDimension);

public sealed record EmbeddingModelProfile(string Kind, string FolderName, int Dimensions, string Version, string ModelUrl, string VocabUrl, string PrebuiltTag) {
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

        Version: "snowflake-arctic-embed-m-v1.5-256-q6",
        ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/onnx/model_quantized.onnx",
        VocabUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/vocab.txt",

        PrebuiltTag: "embeddings-base-v15-256-latest") { Pooling = EmbeddingPooling.Pooled, };
    public static readonly EmbeddingModelProfile ArcticV1 = new(
        Kind: "arctic-m", FolderName: "snowflake-arctic-embed-m", Dimensions: 768, Version: "snowflake-arctic-embed-m-q5",
        ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m/resolve/main/onnx/model_quantized.onnx",
        VocabUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m/resolve/main/vocab.txt",
        PrebuiltTag: "embeddings-base-latest");
    public static IReadOnlyList<string> RetiredFolderNames { get; } =
        ["bge-small-en-v1.5", "bge-base-en-v1.5", "bge-large-en-v1.5", "snowflake-arctic-embed-m"];
    public static IReadOnlyDictionary<string, EmbeddingModelProfile> Candidates { get; } = BuildCandidates();
    static Dictionary<string, EmbeddingModelProfile> BuildCandidates() {
        var v15 = new EmbeddingModelProfile(
            Kind: "arctic-m15", FolderName: "snowflake-arctic-embed-m-v1.5", Dimensions: 768,
            Version: "snowflake-arctic-embed-m-v1.5-eval",
            ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/onnx/model_quantized.onnx",
            VocabUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/vocab.txt",
            PrebuiltTag: "unpublished") {

            Pooling = EmbeddingPooling.Pooled,
        };

        var v2 = new EmbeddingModelProfile(
            Kind: "arctic-m2", FolderName: "snowflake-arctic-embed-m-v2.0", Dimensions: 768,
            Version: "snowflake-arctic-embed-m-v2.0-eval",
            ModelUrl: "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v2.0/resolve/main/onnx/model_quantized.onnx",
            VocabUrl: "https://huggingface.co/FacebookAI/xlm-roberta-base/resolve/main/sentencepiece.bpe.model",
            PrebuiltTag: "unpublished") {
            Pooling = EmbeddingPooling.Pooled, TokenizerKind = EmbeddingTokenizer.SentencePiece, FairseqTokenIds = true,
            BeginOfSequenceToken = 0, EndOfSequenceToken = 2, QueryPrefix = "query: ", PassagePrefix = ""};
        static EmbeddingModelProfile Narrow(EmbeddingModelProfile profile, int dimensions) => profile with { Kind = $"{profile.Kind}-{dimensions}", Dimensions = dimensions, Version = $"{profile.Version}-{dimensions}" };
        var all = new[] { ArcticV1, v15, Narrow(v15, 256), v2, Narrow(v2, 256) };
        return all.ToDictionary(p => p.Kind, OrdIgnoreCase);
    }

    public string ModelUrlFor(EmbeddingPrecision precision) =>
        precision == EmbeddingPrecision.Int8
            ? ModelUrl
            : ModelUrl[..(ModelUrl.LastIndexOf('/') + 1)] + EmbeddingRuntime.UpstreamFileName(precision);
    public string? ModelDataUrlFor(EmbeddingPrecision precision) =>
        ModelDataUrl is null ? null : ModelUrlFor(precision) + "_data";
    public const string OffKind = "off";
    public static bool IsOff(string? kind) => EqI(kind, OffKind);
    public static EmbeddingModelProfile Resolve(string? kind) => Base;
}
