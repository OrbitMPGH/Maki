using System.Globalization;
using System.Runtime.InteropServices;
using Maki.Core.Images;
using Maki.Core.Images.Upscaling;
using Maki.Metadata.Embedding;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Maki.Api.Services.Upscaling;

internal enum UpscaleEngineKind
{
    OnnxCpu,
    OpenVinoCpu,
    OpenVinoGpu,
}

/// <summary>What a page needs to know to plan and run its tiles on one engine.</summary>
/// <param name="SquareContext">Every page uses the full <c>TileSize + 2 * pad</c> square context.</param>
/// <param name="InFlight">GPU: tiles on the device at once; else 0, one per worker.</param>
/// <param name="Streams">OpenVINO CPU: the <c>NUM_STREAMS</c> asked for; else 0.</param>
/// <param name="Pinned">OpenVINO CPU: <c>ENABLE_CPU_PINNING</c>.</param>
internal sealed record EngineChoice(
    UpscaleEngineKind Kind,
    string DeviceName,
    int TileSize,
    bool SquareContext,
    int InFlight,
    int Streams = 0,
    bool Pinned = false)
{
    public static readonly EngineChoice OnnxRuntime = new(UpscaleEngineKind.OnnxCpu, "CPU", UpscaleTiling.TileSize, false, 0);
}

/// <summary>One loaded model on one engine.</summary>
internal abstract class TileModel : IDisposable
{
    public abstract UpscaleEngineKind Kind { get; }

    /// <summary>Source px per side of the context tile the model's output already leaves out.</summary>
    public abstract int ContextCrop { get; }

    public abstract bool HalfInput { get; }

    public abstract bool HalfOutput { get; }

    /// <summary>
    /// Readies the model for one page: its context shape and the most tiles it will run at once.
    /// An engine that compiles per shape compiles here.
    /// </summary>
    public abstract TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers);

    /// <summary>
    /// Frees what a burst left behind and the next page can rebuild cheaply, when no page uses it.
    /// True when something was freed. Nothing for ONNX Runtime.
    /// </summary>
    public virtual bool ReleaseWorkingMemory() => false;

    /// <summary>Whether <see cref="ReleaseWorkingMemory"/> has anything it could free now.</summary>
    public virtual bool HoldsWorkingMemory => false;

    public abstract void Dispose();
}

/// <summary>One page's use of a <see cref="TileModel"/>, at the page's one context shape.</summary>
internal abstract class TilePage : IDisposable
{
    /// <summary>How many tiles this page may infer at once, at least 1.</summary>
    public abstract int Concurrency { get; }

    public abstract TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop);

    public virtual void Dispose()
    {
    }
}

/// <summary>Infers one worker's tiles, one at a time, over that worker's <see cref="TileBuffers"/>.</summary>
internal abstract class TileRunner : IDisposable
{
    /// <summary>Infers the buffers' input into their output. Blocks. Throws <see cref="OperationCanceledException"/> once stopped.</summary>
    public abstract void Run(CancellationToken ct);

    public abstract void Dispose();
}

/// <summary>
/// One worker's tensors and scratch for one context shape. The input and output live in pinned arrays
/// so an engine can bind them and write each result in place. The output is the context tile less the
/// model's <see cref="TileModel.ContextCrop"/> per side, at the model's scale.
/// </summary>
internal sealed class TileBuffers
{
    private static readonly float[] FloatLevels = Enumerable.Range(0, 256).Select(v => v / 255f).ToArray();
    private static readonly Half[] HalfLevels = FloatLevels.Select(v => (Half)v).ToArray();

    private readonly int[] _columns;
    private readonly byte[] _rgb;

    public TileBuffers(TileModel model, int contextWidth, int contextHeight, int modelScale, int outputScale)
    {
        ContextWidth = contextWidth;
        ContextHeight = contextHeight;
        var crop = model.ContextCrop;
        ResultWidth = (contextWidth - 2 * crop) * modelScale;
        ResultHeight = (contextHeight - 2 * crop) * modelScale;
        InputLength = contextWidth * contextHeight * 3;
        OutputLength = ResultWidth * ResultHeight * 3;
        if (model.HalfInput)
        {
            HalfInput = GC.AllocateUninitializedArray<Float16>(InputLength, pinned: true);
        }
        else
        {
            FloatInput = GC.AllocateUninitializedArray<float>(InputLength, pinned: true);
        }

        if (model.HalfOutput)
        {
            HalfOutput = GC.AllocateUninitializedArray<Float16>(OutputLength, pinned: true);
        }
        else
        {
            FloatOutput = GC.AllocateUninitializedArray<float>(OutputLength, pinned: true);
        }

        _columns = new int[contextWidth];
        _rgb = GC.AllocateUninitializedArray<byte>(OutputLength);
        Resized = modelScale == outputScale ? [] : GC.AllocateUninitializedArray<byte>(InputLength * outputScale * outputScale);
    }

    public int ContextWidth { get; }
    public int ContextHeight { get; }
    public int ResultWidth { get; }
    public int ResultHeight { get; }
    public int InputLength { get; }
    public int OutputLength { get; }
    public float[]? FloatInput { get; }
    public Float16[]? HalfInput { get; }
    public float[]? FloatOutput { get; }
    public Float16[]? HalfOutput { get; }

    /// <summary>Where a 4x tile is resized to the output scale.</summary>
    public byte[] Resized { get; }

    public void Fill(Raster source, UpscaleTile tile)
    {
        var w = tile.ContextWidth;
        var h = tile.ContextHeight;
        var plane = w * h;
        var bands = source.Bands;
        for (var x = 0; x < w; x++)
        {
            _columns[x] = tile.SourceX(x, source.Width) * bands;
        }

        var pixels = source.Pixels;
        if (HalfInput is not null)
        {
            var halves = MemoryMarshal.Cast<Float16, Half>(HalfInput.AsSpan(0, plane * 3));
            if (bands == 1)
            {
                for (var y = 0; y < h; y++)
                {
                    var row = tile.SourceY(y, source.Height) * source.Stride;
                    var o = y * w;
                    for (var x = 0; x < w; x++)
                    {
                        var v = HalfLevels[pixels[row + _columns[x]]];
                        halves[o + x] = v;
                        halves[plane + o + x] = v;
                        halves[2 * plane + o + x] = v;
                    }
                }

                return;
            }

            for (var y = 0; y < h; y++)
            {
                var row = tile.SourceY(y, source.Height) * source.Stride;
                var o = y * w;
                for (var x = 0; x < w; x++)
                {
                    var p = row + _columns[x];
                    halves[o + x] = HalfLevels[pixels[p]];
                    halves[plane + o + x] = HalfLevels[pixels[p + 1]];
                    halves[2 * plane + o + x] = HalfLevels[pixels[p + 2]];
                }
            }

            return;
        }

        var floats = FloatInput.AsSpan(0, plane * 3);
        if (bands == 1)
        {
            for (var y = 0; y < h; y++)
            {
                var row = tile.SourceY(y, source.Height) * source.Stride;
                var o = y * w;
                for (var x = 0; x < w; x++)
                {
                    var v = FloatLevels[pixels[row + _columns[x]]];
                    floats[o + x] = v;
                    floats[plane + o + x] = v;
                    floats[2 * plane + o + x] = v;
                }
            }

            return;
        }

        for (var y = 0; y < h; y++)
        {
            var row = tile.SourceY(y, source.Height) * source.Stride;
            var o = y * w;
            for (var x = 0; x < w; x++)
            {
                var p = row + _columns[x];
                floats[o + x] = FloatLevels[pixels[p]];
                floats[plane + o + x] = FloatLevels[pixels[p + 1]];
                floats[2 * plane + o + x] = FloatLevels[pixels[p + 2]];
            }
        }
    }

    /// <summary>What the model returned, as interleaved 8-bit RGB at the model's scale.</summary>
    public (byte[] Rgb, int Width, int Height) Read()
    {
        var plane = ResultWidth * ResultHeight;
        var rgb = _rgb;
        if (HalfOutput is not null)
        {
            var halves = MemoryMarshal.Cast<Float16, Half>(HalfOutput.AsSpan(0, plane * 3));
            for (var s = 0; s < plane; s++)
            {
                rgb[s * 3] = ToByte((float)halves[s]);
                rgb[s * 3 + 1] = ToByte((float)halves[plane + s]);
                rgb[s * 3 + 2] = ToByte((float)halves[2 * plane + s]);
            }
        }
        else
        {
            var floats = FloatOutput.AsSpan(0, plane * 3);
            for (var s = 0; s < plane; s++)
            {
                rgb[s * 3] = ToByte(floats[s]);
                rgb[s * 3 + 1] = ToByte(floats[plane + s]);
                rgb[s * 3 + 2] = ToByte(floats[2 * plane + s]);
            }
        }

        return (rgb, ResultWidth, ResultHeight);
    }

    private static byte ToByte(float value) =>
        value > 0f ? value < 1f ? (byte)(value * 255f + 0.5f) : (byte)255 : (byte)0;
}

/// <summary>A model on ONNX Runtime's CPU provider, with one intra-op thread: a page's workers are the parallelism.</summary>
internal sealed class OnnxTileModel : TileModel
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _outputName;

    private OnnxTileModel(InferenceSession session, string inputName, string outputName, bool halfInput, bool halfOutput, int crop)
    {
        _session = session;
        _inputName = inputName;
        _outputName = outputName;
        HalfInput = halfInput;
        HalfOutput = halfOutput;
        ContextCrop = crop;
    }

    public override UpscaleEngineKind Kind => UpscaleEngineKind.OnnxCpu;
    public override int ContextCrop { get; }
    public override bool HalfInput { get; }
    public override bool HalfOutput { get; }

    public static OnnxTileModel Load(string path, string inputName)
    {
        InferenceSession? session = null;
        try
        {
            using var options = OnnxMemoryOptions.Create(intraOpThreads: 1, fixedShapes: true);
            session = new InferenceSession(path, options);
            var output = session.OutputNames[0];
            var inputType = ElementType(session.InputMetadata[inputName]);
            var outputType = ElementType(session.OutputMetadata[output]);
            var crop = ReadContextCrop(session);
            return new OnnxTileModel(session, inputName, output,
                inputType == TensorElementType.Float16, outputType == TensorElementType.Float16, crop);
        }
        catch
        {
            session?.Dispose();
            throw;
        }
    }

    public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers) => new Page(this, workers);

    public override void Dispose() => _session.Dispose();

    private static int ReadContextCrop(InferenceSession session)
    {
        if (!session.ModelMetadata.CustomMetadataMap.TryGetValue(OnnxPageUpscaler.ContextCropKey, out var text))
        {
            return 0;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var crop))
        {
            throw new InvalidDataException($"The model's {OnnxPageUpscaler.ContextCropKey} '{text}' is not a number.");
        }

        return crop <= UpscaleTiling.ContextPad
            ? crop
            : throw new InvalidDataException(
                $"The model crops {crop} px of context per side but tiles carry {UpscaleTiling.ContextPad}.");
    }

    private static TensorElementType ElementType(NodeMetadata metadata) =>
        metadata.ElementDataType is TensorElementType.Float or TensorElementType.Float16
            ? metadata.ElementDataType
            : throw new InvalidDataException($"Unsupported tensor type {metadata.ElementDataType}.");

    private sealed class Page(OnnxTileModel model, int workers) : TilePage
    {
        public override int Concurrency => workers;

        public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) => new Runner(model, buffers, stop);
    }

    /// <summary>One <see cref="OrtValue"/> pair over the worker's buffers, bound once, so ORT writes each result in place.</summary>
    private sealed class Runner : TileRunner
    {
        private readonly OnnxTileModel _model;
        private readonly OrtIoBinding _binding;
        private readonly OrtValue _input;
        private readonly OrtValue _output;
        private readonly RunOptions _runOptions = new();
        private readonly CancellationTokenRegistration _terminate;

        public Runner(OnnxTileModel model, TileBuffers buffers, CancellationToken stop)
        {
            _model = model;
            long[] inputShape = [1, 3, buffers.ContextHeight, buffers.ContextWidth];
            long[] outputShape = [1, 3, buffers.ResultHeight, buffers.ResultWidth];
            OrtValue? input = null;
            OrtValue? output = null;
            OrtIoBinding? binding = null;
            try
            {
                input = buffers.HalfInput is not null
                    ? OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.HalfInput.AsMemory(0, buffers.InputLength), inputShape)
                    : OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.FloatInput.AsMemory(0, buffers.InputLength), inputShape);
                output = buffers.HalfOutput is not null
                    ? OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.HalfOutput.AsMemory(0, buffers.OutputLength), outputShape)
                    : OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, buffers.FloatOutput.AsMemory(0, buffers.OutputLength), outputShape);
                binding = model._session.CreateIoBinding();
                binding.BindInput(model._inputName, input);
                binding.BindOutput(model._outputName, output);
                _terminate = stop.Register(() => _runOptions.Terminate = true);
            }
            catch
            {
                binding?.Dispose();
                input?.Dispose();
                output?.Dispose();
                _runOptions.Dispose();
                throw;
            }

            _input = input;
            _output = output;
            _binding = binding;
        }

        public override void Run(CancellationToken ct)
        {
            try
            {
                _model._session.RunWithBinding(_runOptions, _binding);
            }
            catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
        }

        public override void Dispose()
        {
            _terminate.Dispose();
            _runOptions.Dispose();
            _binding.Dispose();
            _input.Dispose();
            _output.Dispose();
        }
    }
}
