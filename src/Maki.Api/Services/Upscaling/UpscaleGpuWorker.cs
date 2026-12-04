using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The GPU worker child (<c>Maki.Api --upscale-gpu-worker &lt;json&gt;</c>, dispatched in <c>Program.cs</c> before
/// logging and config): the only place besides the probe children where a GPU device is opened. It maps the server's
/// <see cref="GpuTileMap"/>, answers one JSON line per request on standard output, and runs tiles concurrently, with
/// at most <see cref="GpuWorkerOptions.InFlight"/> inside the backend at once. Standard input is read on its own
/// thread, which checks each <c>run</c>'s slot and queues it behind that slot's earlier runs, in order; a <c>load</c>
/// or <c>unload</c> waits for every run queued before it and runs before any queued after. Each slot has its own pinned
/// buffers and runner per model. On <c>quit</c> or when standard input closes it finishes the queued work, frees
/// requests, compiles, models and the core in that order and exits 0; when that takes longer than
/// <see cref="GpuWorkerOptions.ShutdownMs"/> (a hung driver call) it exits anyway. On Linux it also dies with the
/// server (<see cref="GpuChildLifetime.TieToParent"/>). The backend is OpenVINO on the device it was given; ONNX
/// Runtime only in tests, so the whole protocol runs without a GPU.
/// </summary>
internal static class UpscaleGpuWorker
{
    public const string Argument = "--upscale-gpu-worker";

    /// <summary>The exit code when the work did not finish within <see cref="GpuWorkerOptions.ShutdownMs"/>.</summary>
    internal const int ExitUnfinished = 3;

    public static int RunChild(string optionsJson)
    {
        int code;
        try
        {
            var options = JsonSerializer.Deserialize<GpuWorkerOptions>(optionsJson, UpscaleProbe.Json)
                ?? throw new InvalidDataException("The worker options are empty.");
            if (!GpuChildLifetime.TieToParent(options.ParentPid))
            {
                Console.Error.WriteLine("The server that started the GPU worker has already stopped.");
                return 1;
            }

            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
            code = Run(options, input, output);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"The GPU worker could not start: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        // A run or a free still stuck in the driver would keep an ordinary return from ending the process.
        if (code == ExitUnfinished)
        {
            Environment.Exit(code);
        }

        return code;
    }

    internal static int Run(GpuWorkerOptions options, TextReader input, TextWriter output)
    {
        var session = new Session(options, output);
        session.Write(new GpuWorkerReply(0, true, Ready: true));
        using var ended = new ManualResetEventSlim();
        var reader = new Thread(() =>
        {
            try
            {
                while (input.ReadLine() is { } line)
                {
                    if (Parse(line) is not { } request)
                    {
                        continue;
                    }

                    if (request.Op == GpuWorkerRequest.Quit)
                    {
                        break;
                    }

                    session.Handle(request);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"The GPU worker stopped reading: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                ended.Set();
            }
        })
        {
            IsBackground = true,
            Name = "gpu-worker-input",
        };
        reader.Start();
        ended.Wait();

        var stopped = Task.Run(session.Shutdown);
        try
        {
            if (stopped.Wait(Math.Max(0, options.ShutdownMs)))
            {
                return 0;
            }
        }
        catch (AggregateException ex)
        {
            Console.Error.WriteLine($"The GPU worker did not stop cleanly: {ex.InnerException?.Message}");
            return 0;
        }

        Console.Error.WriteLine($"The GPU worker's work did not finish within {options.ShutdownMs} ms; exiting.");
        return ExitUnfinished;
    }

    private static GpuWorkerRequest? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<GpuWorkerRequest>(line, UpscaleProbe.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class Session : IDisposable
    {
        private readonly GpuWorkerOptions _options;
        private readonly TextWriter _output;
        private readonly GpuTileMap _map;
        private readonly OpenVinoRuntime? _runtime;
        private readonly SemaphoreSlim _inFlight;
        private readonly Lock _order = new();
        private readonly Task[] _tails;
        private readonly Dictionary<string, Loaded> _models = [];
        private readonly UpscaleModelCatalog _catalog = new();
        private int _inside;
        private int _most;
        private long _runs;

        public Session(GpuWorkerOptions options, TextWriter output)
        {
            _options = options;
            _output = output;
            _map = GpuTileMap.Open(options.Map);
            _runtime = string.Equals(options.Backend, UpscaleOptions.OpenVinoEngine, StringComparison.OrdinalIgnoreCase)
                ? new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance,
                    options.OpenVinoFolder ?? Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName))
                : null;
            _inFlight = new SemaphoreSlim(Math.Max(1, options.InFlight));
            _tails = Enumerable.Repeat(Task.CompletedTask, GpuTileMap.Slots).ToArray();
        }

        public void Write(GpuWorkerReply reply)
        {
            var line = JsonSerializer.Serialize(reply, UpscaleProbe.Json);
            lock (_output)
            {
                _output.WriteLine(line);
                _output.Flush();
            }
        }

        /// <summary>On the input thread: never blocks on the work itself.</summary>
        public void Handle(GpuWorkerRequest request)
        {
            switch (request.Op)
            {
                case GpuWorkerRequest.Run:
                    if ((uint)request.Slot >= GpuTileMap.Slots)
                    {
                        Write(new GpuWorkerReply(request.Id, false, $"No slot {request.Slot}."));
                        return;
                    }

                    lock (_order)
                    {
                        _tails[request.Slot] = Then(_tails[request.Slot], () => Run(request));
                    }

                    break;
                case GpuWorkerRequest.Load:
                    AfterEveryRun(() => Answer(request, () => Load(request)));
                    break;
                case GpuWorkerRequest.Unload:
                    AfterEveryRun(() => Answer(request, () =>
                    {
                        lock (_models)
                        {
                            Drop(request.Model ?? "");
                        }

                        return new GpuWorkerReply(request.Id, true);
                    }));
                    break;
                case GpuWorkerRequest.Stats:
                    _ = Task.Run(() => Answer(request, () => new GpuWorkerReply(request.Id, true, Stats: Stats())));
                    break;
                default:
                    Write(new GpuWorkerReply(request.Id, false, $"Unknown request '{request.Op}'."));
                    break;
            }
        }

        /// <summary>Every queued run, then the models and the core freed. Bounded by the caller.</summary>
        public void Shutdown()
        {
            Task all;
            lock (_order)
            {
                all = Task.WhenAll(_tails);
            }

            try
            {
                all.Wait();
            }
            catch (AggregateException)
            {
            }

            Dispose();
        }

        private static Task Then(Task before, Action work) =>
            before.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);

        /// <summary><paramref name="work"/> once every run queued so far is done, and before any queued after it.</summary>
        private void AfterEveryRun(Action work)
        {
            lock (_order)
            {
                var barrier = Then(Task.WhenAll(_tails), work);
                Array.Fill(_tails, barrier);
            }
        }

        private void Answer(GpuWorkerRequest request, Func<GpuWorkerReply> work)
        {
            GpuWorkerReply reply;
            try
            {
                reply = work();
            }
            catch (Exception ex)
            {
                reply = new GpuWorkerReply(request.Id, false, $"{ex.GetType().Name}: {ex.Message}");
            }

            Write(reply);
        }

        private GpuWorkerReply Load(GpuWorkerRequest request)
        {
            var info = _catalog.Get(UpscaleModelId.Parse(request.Model ?? ""));
            var path = request.Path ?? throw new InvalidDataException("No model path.");
            lock (_models)
            {
                if (_models.TryGetValue(info.Id.Value, out var held))
                {
                    if ((held.Width, held.Height) == (request.Width, request.Height))
                    {
                        (held.Compiled, held.CompileMs) = (false, 0);
                        return held.Reply(request.Id);
                    }

                    held.FreeShape();
                }

                held ??= new Loaded(LoadModel(info, path));
                _models[info.Id.Value] = held;
                var clock = Stopwatch.StartNew();
                var compiles = held.Model.Compiles;
                held.Prepare(request.Width, request.Height, info.ModelScale);
                // A shape the model kept compiled only gets new requests; ONNX Runtime has no compile to keep.
                held.Compiled = held.Model is not OpenVinoTileModel ov || ov.Compiles != compiles;
                held.CompileMs = !held.Compiled ? 0 : held.Model is OpenVinoTileModel done ? done.LastCompileMs : clock.ElapsedMilliseconds;
                return held.Reply(request.Id);
            }
        }

        private TileModel LoadModel(UpscaleModelInfo info, string path)
        {
            if (_runtime is null)
            {
                return OnnxTileModel.Load(path, info.InputName);
            }

            // The CPU device stands in for the GPU in tests: one stream per tile in flight.
            var choice = EngineChoice.Gpu(_options.Device, _options.Device) with { InFlight = 0, Streams = _options.InFlight };
            var model = OpenVinoTileModel.Load(_runtime, path, info, choice, NullLogger.Instance);
            model.KeepShapes = OpenVinoTileModel.GpuKeptShapes;
            return model;
        }

        private void Run(GpuWorkerRequest request)
        {
            GpuWorkerReply reply;
            var slot = request.Slot;
            try
            {
                Loaded? held;
                lock (_models)
                {
                    held = _models.GetValueOrDefault(request.Model ?? "");
                }

                if (held?.Buffers is not { } buffers || held.Runners is not { } runners)
                {
                    throw new InvalidOperationException($"{request.Model} is not loaded.");
                }

                buffers[slot].FillInterleaved(_map.Input(slot, buffers[slot].InputLength));
                Infer(runners[slot]);
                var output = _map.Output(slot, buffers[slot].OutputLength);
                buffers[slot].ReadInto(output);
                if (_options.TestSkew > 0)
                {
                    foreach (ref var value in output)
                    {
                        value = (byte)(value < 128 ? value + _options.TestSkew : value - _options.TestSkew);
                    }
                }

                reply = new GpuWorkerReply(request.Id, true);
            }
            catch (Exception ex)
            {
                reply = new GpuWorkerReply(request.Id, false, $"{ex.GetType().Name}: {ex.Message}");
            }

            Write(reply);
        }

        private void Infer(TileRunner runner)
        {
            _inFlight.Wait();
            try
            {
                var now = Interlocked.Increment(ref _inside);
                int seen;
                while (now > (seen = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, now, seen) != seen)
                {
                }

                var run = Interlocked.Increment(ref _runs);
                if (_options.TestHangAt > 0 && run == _options.TestHangAt)
                {
                    Thread.Sleep(Timeout.Infinite);
                }

                if (_options.TestDelayMs > 0)
                {
                    Thread.Sleep(_options.TestDelayMs);
                }

                runner.Run(CancellationToken.None);
            }
            finally
            {
                Interlocked.Decrement(ref _inside);
                _inFlight.Release();
            }
        }

        private void Drop(string model)
        {
            if (_models.Remove(model, out var held))
            {
                held.Dispose();
            }
        }

        private GpuWorkerStats Stats()
        {
            long rss;
            long? anon = null, file = null, peak;
            if (OperatingSystem.IsLinux())
            {
                rss = Kilobytes("/proc/self/status", "VmRSS:") ?? 0;
                peak = Kilobytes("/proc/self/status", "VmHWM:");
                anon = Kilobytes("/proc/self/smaps_rollup", "Pss_Anon:");
                file = Kilobytes("/proc/self/smaps_rollup", "Pss_File:");
            }
            else
            {
                using var self = Process.GetCurrentProcess();
                rss = self.WorkingSet64;
                peak = self.PeakWorkingSet64;
            }

            string? gpu = null;
            if (_runtime is not null && _options.Device.StartsWith("GPU", StringComparison.Ordinal) && _runtime.HasCore)
            {
                var core = _runtime.AcquireCore();
                try
                {
                    gpu = OpenVinoNative.CoreProperty(core, _options.Device, "GPU_MEMORY_STATISTICS");
                }
                finally
                {
                    _runtime.ReleaseCore();
                }
            }

            return new GpuWorkerStats(Environment.ProcessId, rss, anon, file, gpu, Volatile.Read(ref _most), Interlocked.Read(ref _runs), peak);
        }

        private static long? Kilobytes(string path, string key)
        {
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (line.StartsWith(key, StringComparison.Ordinal)
                        && long.TryParse(line[key.Length..].Trim().Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                    {
                        return kb * 1024;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return null;
        }

        // Requests, compiles and models, then the core: the order OpenVINO needs. Only once no run is queued.
        public void Dispose()
        {
            lock (_models)
            {
                foreach (var model in _models.Keys.ToList())
                {
                    Drop(model);
                }
            }

            _runtime?.ReleaseCoreIfUnused();
            _map.Dispose();
        }
    }

    /// <summary>One model in the child: its compiled shape and, per slot, buffers and a runner.</summary>
    private sealed class Loaded(TileModel model) : IDisposable
    {
        public TileModel Model { get; } = model;
        public TilePage? Page { get; private set; }
        public PinnedTileBuffers[]? Buffers { get; private set; }
        public TileRunner[]? Runners { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public long CompileMs { get; set; }

        /// <summary>Whether the last <c>load</c> compiled, rather than taking a shape the model kept.</summary>
        public bool Compiled { get; set; }

        public void Prepare(int width, int height, int modelScale)
        {
            var inputBytes = (long)width * height * 3;
            var resultWidth = (width - 2 * Model.ContextCrop) * modelScale;
            var resultHeight = (height - 2 * Model.ContextCrop) * modelScale;
            var outputBytes = (long)resultWidth * resultHeight * 3;
            if (inputBytes > GpuTileMap.InputBytes || outputBytes > GpuTileMap.OutputBytes)
            {
                throw new InvalidDataException($"A {width}x{height} context does not fit a slot.");
            }

            Page = Model.Prepare(width, height, modelScale, GpuTileMap.Slots);
            var buffers = new PinnedTileBuffers[GpuTileMap.Slots];
            var runners = new TileRunner[buffers.Length];
            try
            {
                for (var i = 0; i < buffers.Length; i++)
                {
                    buffers[i] = (PinnedTileBuffers)Page.CreateBuffers(Model, width, height, modelScale, modelScale);
                    runners[i] = Page.CreateRunner(buffers[i], CancellationToken.None);
                }
            }
            catch
            {
                foreach (var runner in runners)
                {
                    runner?.Dispose();
                }

                foreach (var buffer in buffers)
                {
                    buffer?.Dispose();
                }

                Page.Dispose();
                Page = null;
                throw;
            }

            (Buffers, Runners, Width, Height) = (buffers, runners, width, height);
        }

        public GpuWorkerReply Reply(long id)
        {
            var effective = Model is OpenVinoTileModel ov ? ov.EffectiveProperties : null;
            var buffers = Buffers![0];
            return new GpuWorkerReply(id, true, CompileMs: CompileMs, Compiled: Compiled, Streams: effective?.GetValueOrDefault("NUM_STREAMS"),
                Precision: effective?.GetValueOrDefault("INFERENCE_PRECISION_HINT"), OutputWidth: buffers.ResultWidth,
                OutputHeight: buffers.ResultHeight);
        }

        /// <summary>Frees the requests, returns the pooled buffers, then releases the page's hold on the compile.</summary>
        public void FreeShape()
        {
            foreach (var runner in Runners ?? [])
            {
                runner.Dispose();
            }

            foreach (var buffer in Buffers ?? [])
            {
                buffer.Dispose();
            }

            Page?.Dispose();
            (Runners, Buffers, Page, Width, Height) = (null, null, null, 0, 0);
        }

        public void Dispose()
        {
            FreeShape();
            Model.Dispose();
        }
    }
}
