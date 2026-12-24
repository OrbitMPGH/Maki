using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Maki.Core.Images.Upscaling;
using static Maki.Api.Services.Upscaling.OpenVinoNative;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// A model on an OpenVINO device: the parsed model, reshaped to a static input, and compiled slots keyed
/// by context shape (<see cref="KeepShapes"/>). On the CPU (in the server) the square plan never changes the shape,
/// so a load compiles once and <see cref="UpscaleOptions.Threads"/> changing reloads it. On a GPU
/// (only in the GPU worker and the probe children, never in the server) each page shape compiles once
/// with f16, the last few stay compiled, and at most <see cref="EngineChoice.InFlight"/> tiles are on the device at once. The compile
/// holds its streams' working memory between pages; <see cref="ReleaseWorkingMemory"/> frees it and the
/// next page compiles again. A compile still in use when it is replaced is freed by its last page, and
/// the core is given back only once the model and every compile of it are freed.
/// Tiles run as asynchronous requests on the plugin's own stream threads, one per worker, which is
/// how the settings were measured.
/// </summary>
internal sealed class OpenVinoTileModel : TileModel
{
    /// <summary>Read back after each compile and logged once.</summary>
    internal static readonly string[] ReadBack =
    [
        "NUM_STREAMS", "INFERENCE_NUM_THREADS", "ENABLE_CPU_PINNING", "ENABLE_HYPER_THREADING", "INFERENCE_PRECISION_HINT",
        "OPTIMAL_NUMBER_OF_INFER_REQUESTS", "CPU_DENORMALS_OPTIMIZATION",
    ];

    private readonly OpenVinoRuntime _runtime;
    private readonly IntPtr _core;
    private readonly int _modelScale;
    private readonly int _streams;
    private readonly int _inferenceThreads;
    private readonly bool _pinned;
    private readonly string _name;
    private readonly string _device;
    private readonly string? _cacheDir;
    private readonly SemaphoreSlim? _inFlight;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private IntPtr _model;
    private (int Width, int Height)? _reshaped;
    private Compiled? _current;
    private readonly List<Compiled> _kept = [];
    private readonly bool _yields;
    private int _liveCompiles;
    private int _compiles;
    private bool _holdsCore = true;

    private OpenVinoTileModel(
        OpenVinoRuntime runtime, IntPtr core, IntPtr model, int crop, int modelScale, int streams, int inferenceThreads,
        bool pinned, string name, string device, int inFlight, string? cacheDir, bool yields, ILogger logger)
    {
        _yields = yields;
        _device = device;
        _inFlight = inFlight > 0 ? new SemaphoreSlim(inFlight) : null;
        _runtime = runtime;
        _core = core;
        _model = model;
        ContextCrop = crop;
        _modelScale = modelScale;
        _streams = streams;
        _inferenceThreads = inferenceThreads > 0 ? inferenceThreads : streams;
        _pinned = pinned;
        _name = name;
        _cacheDir = cacheDir;
        _logger = logger;
        HalfInput = IsHalf(model, input: true);
        HalfOutput = IsHalf(model, input: false);
    }

    public override UpscaleEngineKind Kind => IsGpu ? UpscaleEngineKind.OpenVinoGpu : UpscaleEngineKind.OpenVinoCpu;

    private bool IsGpu => _device.StartsWith("GPU", StringComparison.Ordinal);
    public override int ContextCrop { get; }
    public override bool HalfInput { get; }
    public override bool HalfOutput { get; }

    /// <summary>
    /// Compiled shapes held, the current one included, so a page of a shape compiled a moment ago does not compile
    /// again. 1 keeps only the current one; the GPU worker keeps <see cref="GpuKeptShapes"/>.
    /// </summary>
    internal int KeepShapes { get; set; } = 1;

    /// <summary>What the GPU worker keeps: a chapter of slices alternates between a few context shapes.</summary>
    internal const int GpuKeptShapes = 5;

    /// <summary>Compiles since load.</summary>
    internal override int Compiles => Volatile.Read(ref _compiles);

    internal long LastCompileMs { get; private set; }

    internal override (int Width, int Height)? CompiledShape => CurrentShape;

    /// <summary>The compiled context shape, or null while nothing is compiled.</summary>
    internal (int Width, int Height)? CurrentShape
    {
        get
        {
            lock (_gate)
            {
                return _current is { } c ? (c.Width, c.Height) : null;
            }
        }
    }

    /// <summary>Compiled models not yet freed: the current one and any retired one a page still uses. Tests only.</summary>
    internal int LiveCompiles
    {
        get
        {
            lock (_gate)
            {
                return _liveCompiles;
            }
        }
    }

    /// <summary>Runs on the worker's thread after a tile's cancel check and before its request starts. Tests only.</summary>
    internal Action? StartingTile { get; set; }

    /// <summary>What the last compile reported for <see cref="ReadBack"/>.</summary>
    internal IReadOnlyDictionary<string, string> EffectiveProperties { get; private set; } = new Dictionary<string, string>();

    /// <summary>
    /// Reads <paramref name="path"/> on the runtime's core. The context crop is checked first, so a model
    /// that crops past the pad fails as it would on ONNX Runtime without loading OpenVINO.
    /// </summary>
    /// <param name="yieldToRequests">Off where engines are measured against each other: ONNX Runtime does not give way.</param>
    public static OpenVinoTileModel Load(
        OpenVinoRuntime runtime, string path, UpscaleModelInfo info, EngineChoice choice, ILogger logger,
        bool yieldToRequests = true)
    {
        var crop = ContextCropOf(path, info.ContextPad);
        var device = string.IsNullOrEmpty(choice.Device) ? "CPU" : choice.Device;
        var core = runtime.AcquireCore();
        var model = IntPtr.Zero;
        OpenVinoTileModel? loaded = null;
        try
        {
            Check(OperatingSystem.IsWindows()
                ? ov_core_read_model_unicode(core, path, IntPtr.Zero, out model)
                : ov_core_read_model(core, path, IntPtr.Zero, out model), "reading the model");
            var isGpu = device.StartsWith("GPU", StringComparison.Ordinal);
            var cacheDir = choice.CacheDir ?? runtime.ResolveCacheDir(
                isGpu ? "gpu" : "cpu",
                isGpu ? choice.Runtime : OpenVinoRuntime.CpuHostKey());
            loaded = new OpenVinoTileModel(runtime, core, model, crop, info.ModelScale, choice.Streams, choice.InferenceThreads,
                choice.Pinned, info.RuntimeKey, device, choice.InFlight, cacheDir, yieldToRequests, logger);
            if (choice.SquareContext)
            {
                // Every page has this one shape, so a model whose output does not fit fails here, as a load.
                var side = UpscaleTiling.RoundUp(choice.TileSize + 2 * info.ContextPad,
                    info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4);
                lock (loaded._gate)
                {
                    loaded.Reshape(side, side);
                }
            }

            return loaded;
        }
        catch
        {
            if (loaded is not null)
            {
                loaded.Dispose();
            }
            else
            {
                if (model != IntPtr.Zero)
                {
                    ov_model_free(model);
                }

                runtime.ReleaseCore();
            }

            throw;
        }
    }

    internal static int ContextCropOf(string path, int maxPad = UpscaleTiling.ContextPad)
    {
        if (!OnnxModelMetadata.Read(path).TryGetValue(OnnxPageUpscaler.ContextCropKey, out var text))
        {
            return 0;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var crop))
        {
            throw new InvalidDataException($"The model's {OnnxPageUpscaler.ContextCropKey} '{text}' is not a number.");
        }

        return crop <= maxPad
            ? crop
            : throw new InvalidDataException(
                $"The model crops {crop} px of context per side but tiles carry {maxPad}.");
    }

    private static bool IsHalf(IntPtr model, bool input)
    {
        Check(input ? ov_model_const_input_by_index(model, 0, out var port) : ov_model_const_output_by_index(model, 0, out port),
            "reading a port");
        try
        {
            Check(ov_port_get_element_type(port, out var type), "reading a tensor type");
            return type switch
            {
                ElementF16 => true,
                ElementF32 => false,
                _ => throw new InvalidDataException($"Unsupported tensor element type {type}."),
            };
        }
        finally
        {
            ov_output_const_port_free(port);
        }
    }

    public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_model == IntPtr.Zero, this);
            var current = _current;
            if (current is null || (current.Width, current.Height) != (contextWidth, contextHeight))
            {
                var compiled = _kept.Find(c => (c.Width, c.Height) == (contextWidth, contextHeight));
                if (compiled is not null)
                {
                    _kept.Remove(compiled);
                }
                else
                {
                    Reshape(contextWidth, contextHeight);
                    compiled = Compile(contextWidth, contextHeight);
                }

                if (current is not null)
                {
                    Keep(current);
                }

                _current = current = compiled;
            }

            current.Users++;
            return new Page(this, current);
        }
    }

    /// <summary>A static <c>[1, 3, h, w]</c> input, and an output the stitch can read, checked before compiling.</summary>
    private void Reshape(int width, int height)
    {
        if (_reshaped == (width, height))
        {
            return;
        }

        Check(ov_partial_shape_create_static(4, [1, 3, height, width], out var shape), "making a shape");
        // Recorded again only once the new shape checks out, so a failed check never leaves the old one named.
        _reshaped = null;
        try
        {
            Check(ov_model_reshape_single_input(_model, shape), "reshaping the model");
        }
        finally
        {
            ov_partial_shape_free(ref shape);
        }

        Check(ov_model_const_output_by_index(_model, 0, out var port), "reading the output port");
        long[] dims;
        try
        {
            Check(ov_const_port_get_shape(port, out var output), "reading the output shape");
            try
            {
                dims = new long[output.Rank];
                Marshal.Copy(output.Dims, dims, 0, dims.Length);
            }
            finally
            {
                ov_shape_free(ref output);
            }
        }
        finally
        {
            ov_output_const_port_free(port);
        }

        long[] expected = [1, 3, (height - 2 * ContextCrop) * _modelScale, (width - 2 * ContextCrop) * _modelScale];
        if (!dims.SequenceEqual(expected))
        {
            throw new InvalidDataException(
                $"The model returns [{string.Join(", ", dims)}] for a tile that needs [{string.Join(", ", expected)}].");
        }

        _reshaped = (width, height);
    }

    private Compiled Compile(int width, int height)
    {
        var streams = _streams.ToString(CultureInfo.InvariantCulture);
        var inferenceThreads = _inferenceThreads.ToString(CultureInfo.InvariantCulture);
        // The GPU leaves NUM_STREAMS to the plugin (2 on the A310); the in-flight gate is what bounds it.
        List<(string Key, string Value)> asked = IsGpu
            ?
            [
                ("PERFORMANCE_HINT", "THROUGHPUT"),
                ("INFERENCE_PRECISION_HINT", "f16"),
                ("ALLOW_AUTO_BATCHING", "NO"),
            ]
            :
            [
                ("PERFORMANCE_HINT", "THROUGHPUT"),
                ("NUM_STREAMS", streams),
                ("INFERENCE_NUM_THREADS", inferenceThreads),
                ("ENABLE_HYPER_THREADING", "NO"),
                ("ENABLE_CPU_PINNING", _pinned ? "YES" : "NO"),
                ("INFERENCE_PRECISION_HINT", "f32"),
                ("ALLOW_AUTO_BATCHING", "NO"),
                ("CPU_DENORMALS_OPTIMIZATION", "YES"),
            ];
        if (!string.IsNullOrEmpty(_cacheDir))
        {
            asked.Add(("CACHE_DIR", _cacheDir));
        }

        var properties = new OvProperty[asked.Count];
        var clock = Stopwatch.StartNew();
        IntPtr handle;
        try
        {
            for (var i = 0; i < asked.Count; i++)
            {
                properties[i] = new OvProperty
                {
                    Key = Marshal.StringToCoTaskMemUTF8(asked[i].Key),
                    Value = Marshal.StringToCoTaskMemUTF8(asked[i].Value),
                };
            }

            if (!IsGpu)
            {
                // OpenVINO's CPU plugin enables FTZ/DAZ on the compiling thread when CPU_DENORMALS_OPTIMIZATION=YES
                // without restoring MXCSR; isolate compilation onto a short-lived thread so shared .NET pool threads
                // keep IEEE subnormal arithmetic intact.
                handle = CompileOnIsolatedThread(_core, _model, _device, properties, _yields);
            }
            else
            {
                Check(ov_core_compile_model_props(_core, _model, _device, (nuint)properties.Length, properties, out handle),
                    "compiling the model");
            }
        }
        finally
        {
            foreach (var property in properties)
            {
                Marshal.FreeCoTaskMem(property.Key);
                Marshal.FreeCoTaskMem(property.Value);
            }
        }

        _liveCompiles++;
        Interlocked.Increment(ref _compiles);
        LastCompileMs = clock.ElapsedMilliseconds;
        var effective = ReadBack.ToDictionary(key => key, key => Property(handle, key) ?? "?");
        EffectiveProperties = effective;
        var concurrency = int.TryParse(effective["NUM_STREAMS"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : Math.Max(1, _streams);
        _logger.LogInformation(
            "Compiled upscale model {Model} on OpenVINO {Device} for {Width}x{Height} in {Ms} ms: asked {Streams} streams / {Threads} threads, pinning {Pinned}; got {Properties}",
            _name, _device, width, height, LastCompileMs, _streams, _inferenceThreads, _pinned ? "on" : "off",
            string.Join(", ", effective.Select(p => $"{p.Key}={p.Value}")));
        return new Compiled(handle, width, height, concurrency);
    }

    private static IntPtr CompileOnIsolatedThread(IntPtr core, IntPtr model, string device, OvProperty[] properties, bool yields)
    {
        var handle = IntPtr.Zero;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (yields)
                {
                    // The streams' threads are created in here and inherit it.
                    ComputeThreadPriority.YieldToRequests();
                }

                Check(ov_core_compile_model_props(core, model, device, (nuint)properties.Length, properties, out handle),
                    "compiling the model");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "maki-openvino-compile",
        };
        using (ExecutionContext.SuppressFlow())
        {
            thread.Start();
        }

        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        return handle;
    }

    private static string? Property(IntPtr compiled, string key)
    {
        if (ov_compiled_model_get_property(compiled, key, out var value) != Ok)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(value);
        }
        finally
        {
            ov_free(value);
        }
    }

    /// <summary>Frees the kept compiles, and the current one and pooled buffers when no page uses it. The parsed model and the core stay.</summary>
    public override bool ReleaseWorkingMemory()
    {
        lock (_gate)
        {
            var released = _kept.Any(c => c.Users == 0);
            RetireKept();
            if (_current is { Users: 0 } idle)
            {
                Retire(idle);
                _current = null;
                released = true;
            }

            if (_current is null && _liveCompiles == 0)
            {
                ClearBufferPool();
            }

            return released;
        }
    }

    public override bool ReleaseTileBuffers()
    {
        lock (_gate)
        {
            var idle = (_current is null || _current.Users == 0) && _kept.All(c => c.Users == 0);
            return idle && ClearBufferPool();
        }
    }

    /// <summary>A compiled model is held between pages, which <see cref="ReleaseWorkingMemory"/> could free.</summary>
    public override bool HoldsWorkingMemory
    {
        get
        {
            lock (_gate)
            {
                return _current is not null || _kept.Count > 0;
            }
        }
    }

    public override void Dispose()
    {
        DisposeBufferPool();
        lock (_gate)
        {
            if (_model == IntPtr.Zero)
            {
                return;
            }

            RetireKept();
            if (_current is not null)
            {
                Retire(_current);
                _current = null;
            }

            ov_model_free(_model);
            _model = IntPtr.Zero;
            ReleaseCoreIfDone();
        }
    }

    private void Release(Compiled compiled)
    {
        lock (_gate)
        {
            compiled.Users--;
            FreeIfDone(compiled);
            ReleaseCoreIfDone();
        }
    }

    /// <summary>Holds a compile that is no longer current for a later page of its shape, retiring the oldest past <see cref="KeepShapes"/>.</summary>
    private void Keep(Compiled compiled)
    {
        _kept.Add(compiled);
        while (_kept.Count > Math.Max(1, KeepShapes) - 1)
        {
            Retire(_kept[0]);
            _kept.RemoveAt(0);
        }
    }

    private void RetireKept()
    {
        foreach (var compiled in _kept)
        {
            Retire(compiled);
        }

        _kept.Clear();
    }

    private void Retire(Compiled compiled)
    {
        compiled.Retired = true;
        FreeIfDone(compiled);
    }

    private void FreeIfDone(Compiled compiled)
    {
        if (compiled.Retired && compiled.Users == 0 && compiled.Handle != IntPtr.Zero)
        {
            ov_compiled_model_free(compiled.Handle);
            compiled.Handle = IntPtr.Zero;
            _liveCompiles--;
        }
    }

    // A compile still running a page needs the core's plugin, so the core goes back last.
    private void ReleaseCoreIfDone()
    {
        if (_holdsCore && _model == IntPtr.Zero && _liveCompiles == 0)
        {
            _holdsCore = false;
            _runtime.ReleaseCore();
        }
    }

    private sealed class Compiled(IntPtr handle, int width, int height, int concurrency)
    {
        public IntPtr Handle { get; set; } = handle;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int Concurrency { get; } = concurrency;
        public int Users { get; set; }
        public bool Retired { get; set; }
    }

    private sealed class Page(OpenVinoTileModel model, Compiled compiled) : TilePage
    {
        private int _released;

        public override int Concurrency => compiled.Concurrency;

        public override TileBuffers CreateBuffers(TileModel _, int contextWidth, int contextHeight, int modelScale, int outputScale) =>
            model.RentPinnedBuffers(contextWidth, contextHeight, modelScale, outputScale);

        public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
            new Runner(model, compiled, (PinnedTileBuffers)buffers, stop);

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                model.Release(compiled);
            }
        }
    }

    /// <summary>
    /// One infer request over the worker's pinned buffers, set as its input and output tensors so
    /// OpenVINO reads and writes them in place. Cancelling the run cancels the request mid-tile.
    /// The tensors hold only pointers into the buffers, so the runner keeps the buffers alive until
    /// the request and its tensors are freed.
    /// </summary>
    private sealed class Runner : TileRunner
    {
        private readonly OpenVinoTileModel _model;
        private readonly PinnedTileBuffers _buffers;
        private readonly IntPtr _request;
        private readonly IntPtr _input;
        private readonly IntPtr _output;
        private readonly CancellationTokenRegistration _cancel;
        private int _disposed;

        public Runner(OpenVinoTileModel model, Compiled compiled, PinnedTileBuffers buffers, CancellationToken stop)
        {
            _model = model;
            _buffers = buffers;
            Check(ov_compiled_model_create_infer_request(compiled.Handle, out _request), "creating an infer request");
            try
            {
                _input = buffers.HalfInput is { } halfIn
                    ? Tensor(ElementF16, [1, 3, buffers.ContextHeight, buffers.ContextWidth], Marshal.UnsafeAddrOfPinnedArrayElement(halfIn, 0))
                    : Tensor(ElementF32, [1, 3, buffers.ContextHeight, buffers.ContextWidth], Marshal.UnsafeAddrOfPinnedArrayElement(buffers.FloatInput!, 0));
                _output = buffers.HalfOutput is { } halfOut
                    ? Tensor(ElementF16, [1, 3, buffers.ResultHeight, buffers.ResultWidth], Marshal.UnsafeAddrOfPinnedArrayElement(halfOut, 0))
                    : Tensor(ElementF32, [1, 3, buffers.ResultHeight, buffers.ResultWidth], Marshal.UnsafeAddrOfPinnedArrayElement(buffers.FloatOutput!, 0));
                Check(ov_infer_request_set_input_tensor_by_index(_request, 0, _input), "setting the input tensor");
                Check(ov_infer_request_set_output_tensor_by_index(_request, 0, _output), "setting the output tensor");
                var request = _request;
                _cancel = stop.Register(() => ov_infer_request_cancel(request));
            }
            catch
            {
                Free();
                throw;
            }
        }

        private static IntPtr Tensor(uint type, long[] dims, IntPtr data)
        {
            var handle = GCHandle.Alloc(dims, GCHandleType.Pinned);
            try
            {
                var shape = new OvShape { Rank = dims.Length, Dims = handle.AddrOfPinnedObject() };
                Check(ov_tensor_create_from_host_ptr(type, shape, data, out var tensor), "making a tensor");
                return tensor;
            }
            finally
            {
                handle.Free();
            }
        }

        public override void Run(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _model._inFlight?.Wait(ct);
            try
            {
                _model.StartingTile?.Invoke();
                Check(ov_infer_request_start_async(_request), "starting a tile");
                // A cancel that landed before the start found the request idle and did nothing.
                if (ct.IsCancellationRequested)
                {
                    ov_infer_request_cancel(_request);
                }

                var status = ov_infer_request_wait(_request);
                ct.ThrowIfCancellationRequested();
                Check(status, "running a tile");
            }
            finally
            {
                _model._inFlight?.Release();
            }
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _cancel.Dispose();
            Free();
        }

        // Requests, then tensors: a request must be done before it is freed, and its tensors outlive it.
        private void Free()
        {
            if (_request != IntPtr.Zero)
            {
                ov_infer_request_free(_request);
            }

            if (_input != IntPtr.Zero)
            {
                ov_tensor_free(_input);
            }

            if (_output != IntPtr.Zero)
            {
                ov_tensor_free(_output);
            }

            GC.KeepAlive(_buffers);
        }
    }
}
