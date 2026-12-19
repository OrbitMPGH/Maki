namespace Maki.Metadata.Embedding;

public enum EmbeddingProvider
{
    Cpu,
    Cuda,
}

public enum EmbeddingPrecision
{
    Int8,
    Fp32,
}

public static class EmbeddingRuntime
{
    public const string ProviderVariable = "MAKI_EMBED_PROVIDER";
    public const string PrecisionVariable = "MAKI_EMBED_PRECISION";
    public const string BatchSizeVariable = "MAKI_EMBED_BATCH";
    public const int DefaultCpuBatchSize = 32;
    public const int DefaultCudaBatchSize = 128;

    public static EmbeddingProvider ResolveProvider(string? value) =>
        string.Equals(value?.Trim(), "cuda", StringComparison.OrdinalIgnoreCase)
            ? EmbeddingProvider.Cuda
            : EmbeddingProvider.Cpu;

    public static EmbeddingPrecision ResolvePrecision(string? value, EmbeddingProvider provider) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "int8" or "quantized" => EmbeddingPrecision.Int8,
            "fp32" or "float32" => EmbeddingPrecision.Fp32,
            _ => provider == EmbeddingProvider.Cuda ? EmbeddingPrecision.Fp32 : EmbeddingPrecision.Int8,
        };

    public static int ResolveBatchSize(string? value, EmbeddingProvider provider) =>
        int.TryParse(value?.Trim(), out var n) && n > 0
            ? n
            : provider == EmbeddingProvider.Cuda ? DefaultCudaBatchSize : DefaultCpuBatchSize;

    public static string LocalFileName(EmbeddingPrecision precision) =>
        precision == EmbeddingPrecision.Fp32 ? "model.fp32.onnx" : "model.onnx";

    public static string UpstreamFileName(EmbeddingPrecision precision) =>
        precision == EmbeddingPrecision.Fp32 ? "model.onnx" : "model_quantized.onnx";
}
