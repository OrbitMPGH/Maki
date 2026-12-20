namespace Maki.Metadata.Tests;
public class EmbeddingRuntimeTests {
    [Theory] [InlineData("cuda", EmbeddingProvider.Cuda)]
    [InlineData("CUDA", EmbeddingProvider.Cuda)]
    [InlineData(" cuda ", EmbeddingProvider.Cuda)]
    [InlineData("cpu", EmbeddingProvider.Cpu)]
    [InlineData(null, EmbeddingProvider.Cpu)]
    public void ResolveProvider_AnythingButCuda_IsCpu(string? value, EmbeddingProvider expected) => Assert.Equal(expected, EmbeddingRuntime.ResolveProvider(value));
    [Fact] public void ResolvePrecision_Unset_FollowsTheProvider() { Assert.Equal(EmbeddingPrecision.Int8, EmbeddingRuntime.ResolvePrecision(null, EmbeddingProvider.Cpu)); Assert.Equal(EmbeddingPrecision.Fp32, EmbeddingRuntime.ResolvePrecision(null, EmbeddingProvider.Cuda)); }
    [Theory] [InlineData("int8", EmbeddingPrecision.Int8)]
    [InlineData("quantized", EmbeddingPrecision.Int8)]
    [InlineData("INT8", EmbeddingPrecision.Int8)]
    public void ResolvePrecision_Explicit_OverridesTheProviderDefault(string value, EmbeddingPrecision expected) => Assert.Equal(expected, EmbeddingRuntime.ResolvePrecision(value, EmbeddingProvider.Cuda));
    [Fact] public void ResolvePrecision_Fp16_FallsBackRatherThanResolving() => Assert.Equal(EmbeddingPrecision.Fp32, EmbeddingRuntime.ResolvePrecision("fp16", EmbeddingProvider.Cuda));
    [Theory] [InlineData(null, EmbeddingProvider.Cpu, EmbeddingRuntime.DefaultCpuBatchSize)]
    [InlineData(null, EmbeddingProvider.Cuda, EmbeddingRuntime.DefaultCudaBatchSize)]
    [InlineData("nonsense", EmbeddingProvider.Cpu, EmbeddingRuntime.DefaultCpuBatchSize)]
    [InlineData("0", EmbeddingProvider.Cpu, EmbeddingRuntime.DefaultCpuBatchSize)]
    [InlineData("256", EmbeddingProvider.Cpu, 256)]
    public void ResolveBatchSize_RejectsNonPositiveAndUnparsable(string? value, EmbeddingProvider provider, int expected) => Assert.Equal(expected, EmbeddingRuntime.ResolveBatchSize(value, provider));
    [Fact] public void LocalFileName_Int8_IsUnsuffixed() => Assert.Equal("model.onnx", EmbeddingRuntime.LocalFileName(EmbeddingPrecision.Int8));
    [Theory] [InlineData(EmbeddingPrecision.Int8, "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/onnx/model_quantized.onnx")]
    [InlineData(EmbeddingPrecision.Fp32, "https://huggingface.co/Snowflake/snowflake-arctic-embed-m-v1.5/resolve/main/onnx/model.onnx")]
    public void ModelUrlFor_SwapsOnlyTheFinalSegment(EmbeddingPrecision precision, string expected) => Assert.Equal(expected, EmbeddingModelProfile.Base.ModelUrlFor(precision));
    [Fact] public void ShippedModels_KeepClsPoolingAndTheInstructionPrefixes() {
        var profile = EmbeddingModelProfile.Resolve("base"); Assert.Equal(EmbeddingPooling.Pooled, profile.Pooling); Assert.Equal(EmbeddingPooling.Cls, EmbeddingModelProfile.ArcticV1.Pooling);
        Assert.Equal("Represent this sentence for searching relevant passages: ", profile.QueryPrefix); Assert.Equal(string.Empty, profile.PassagePrefix);
    }
}
public class EmbeddingOptionsRuntimeTests {
    private static EmbeddingOptions Options(EmbeddingProvider provider) => new("models", "vectors.db", "staging", EmbeddingModelProfile.Base) { Provider = provider };
    [Fact] public void Cpu_IsUnchangedFromBeforeTheGpuPath() { var options = Options(EmbeddingProvider.Cpu); Assert.Equal(EmbeddingPrecision.Int8, options.Precision); Assert.Equal("model.onnx", options.ModelFileName); Assert.Equal(EmbeddingModelProfile.Base.ModelUrl, options.ModelUrl); Assert.Equal(32, options.BatchSize); }
    [Fact] public void Cuda_TakesTheFp32FileAndUrl() {
        var options = Options(EmbeddingProvider.Cuda); Assert.Equal(EmbeddingPrecision.Fp32, options.Precision); Assert.Equal("model.fp32.onnx", options.ModelFileName);
        Assert.EndsWith("/onnx/model.onnx", options.ModelUrl, StringComparison.Ordinal); Assert.NotEqual(Options(EmbeddingProvider.Cpu).ModelPath, options.ModelPath);
    }
    [Fact] public void Overrides_BeatTheProviderDefaults() {
        var options = Options(EmbeddingProvider.Cuda) with { PrecisionOverride = EmbeddingPrecision.Int8, BatchSizeOverride = 7, };
        Assert.Equal("model.onnx", options.ModelFileName); Assert.Equal(7, options.BatchSize);
    }
}
