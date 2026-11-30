using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Which engine a model runs on. For now only a developer can pick anything but ONNX Runtime:
/// <c>MAKI_UPSCALE_ENGINE=openvino</c> puts Maki 2x and Maki 2x HQ on OpenVINO's CPU engine where
/// <c>openvino/</c> is beside the app. There is no probe and no fallback yet, so a model OpenVINO
/// cannot run fails as unavailable. Unset, every model runs on ONNX Runtime as before.
/// </summary>
public sealed class UpscaleEngines
{
    public const string EngineVariable = "MAKI_UPSCALE_ENGINE";

    private readonly OpenVinoRuntime _runtime;
    private readonly ILogger<UpscaleEngines> _logger;
    private readonly bool _openVino;

    public UpscaleEngines(OpenVinoRuntime runtime, ILogger<UpscaleEngines> logger)
        : this(runtime, logger, Environment.GetEnvironmentVariable(EngineVariable))
    {
    }

    internal UpscaleEngines(OpenVinoRuntime runtime, ILogger<UpscaleEngines> logger, string? engine)
    {
        _runtime = runtime;
        _logger = logger;
        _openVino = string.Equals(engine?.Trim(), "openvino", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The models OpenVINO's CPU engine was measured on.</summary>
    internal static bool SuitsOpenVino(UpscaleModelId id) => id == UpscaleModelId.Maki2x || id == UpscaleModelId.Maki2xHq;

    internal EngineChoice Choose(UpscaleModelInfo info, int threads) =>
        _openVino && SuitsOpenVino(info.Id) && _runtime.Available
            ? OpenVinoCpu(info, threads, CpuTopology.PhysicalCoresAvailable, CpuTopology.MayPin)
            : EngineChoice.OnnxRuntime;

    /// <summary>
    /// The square plan (one 120 x 120 compile per model) with one single-threaded stream per worker:
    /// <c>min(threads, physical cores, MaxWorkers)</c>.
    /// </summary>
    internal static EngineChoice OpenVinoCpu(UpscaleModelInfo info, int threads, int physicalCores, bool pinned)
    {
        var tile = UpscaleTiling.Plan(UpscaleTiling.TileSize, UpscaleTiling.TileSize, multiple: 4, square: true)[0];
        var streams = Math.Max(1, Math.Min(threads, Math.Min(physicalCores, OnnxPageUpscaler.MaxWorkers(tile, info, openVino: true))));
        return new EngineChoice(UpscaleEngineKind.OpenVinoCpu, "CPU", UpscaleTiling.TileSize, SquareContext: true, InFlight: 0,
            Streams: streams, Pinned: pinned);
    }

    internal TileModel Load(UpscaleModelInfo info, EngineChoice choice, string path) => choice.Kind switch
    {
        UpscaleEngineKind.OpenVinoCpu => OpenVinoTileModel.Load(_runtime, path, info, choice, _logger),
        _ => throw new InvalidOperationException($"No loader for the {choice.Kind} engine."),
    };

    /// <summary>Frees OpenVINO's core once no model holds it.</summary>
    internal void ReleaseCoreIfUnused() => _runtime.ReleaseCoreIfUnused();
}
