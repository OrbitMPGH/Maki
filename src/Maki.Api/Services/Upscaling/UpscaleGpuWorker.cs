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
/// at most <see cref="GpuWorkerOptions.InFlight"/> inside the backend at once. Each slot has its own pinned buffers and
/// runner per model; a slot's runs go one at a time. It exits 0 on <c>quit</c> or when standard input closes, after
/// freeing requests, compiles, models and the core in that order. The backend is OpenVINO on the device it was given;
/// ONNX Runtime only in tests, so the whole protocol runs without a GPU.
/// </summary>
internal static class UpscaleGpuWorker
{
    public const string Argument = "--upscale-gpu-worker";

    public static int RunChild(string optionsJson)
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
        try
        {
            var options = JsonSerializer.Deserialize<GpuWorkerOptions>(optionsJson, UpscaleProbe.Json)
                ?? throw new InvalidDataException("The worker options are empty.");
            return Run(options, input, output);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"The GPU worker could not start: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    internal static int Run(GpuWorkerOptions options, TextReader input, TextWriter output)
    {
        using var worker = new Session(options, output);
        worker.Write(new GpuWorkerReply(0, true, Ready: true));
        while (input.ReadLine() is { } line)
        {
            GpuWorkerRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<GpuWorkerRequest>(line, UpscaleProbe.Json);
            }
            catch (JsonException)
            {
                continue;
            }

            if (request is null)
            {
                continue;
            }

            if (request.Op == GpuWorkerRequest.Quit)
            {
                break;
            }

            worker.Handle(request);
        }

        return 0;
    }

    private sealed class Session : IDisposable
    {
        private readonly GpuWorkerOptions _options;
        private readonly TextWriter _output;
        private readonly GpuTileMap _map;
        private readonly OpenVinoRuntime? _runtime;
        private readonly SemaphoreSlim _inFlight;
        private readonly SemaphoreSlim[] _slots;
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
            _slots = Enumerable.Range(0, GpuTileMap.Slots).Select(_ => new SemaphoreSlim(1)).ToArray();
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

        public void Handle(GpuWorkerRequest request)
        {
            switch (request.Op)
            {
                case GpuWorkerRequest.Run:
                    _ = Task.Run(() => Run(request));
                    break;
                case GpuWorkerRequest.Load:
                    Answer(request, () => Load(request));
                    break;
                case GpuWorkerRequest.Unload:
                    Answer(request, () =>
                    {
                        WithEverySlot(() => Drop(request.Model ?? ""));
                        return new GpuWorkerReply(request.Id, true);
                    });
                    break;
                case GpuWorkerRequest.Stats:
                    Answer(request, () => new GpuWorkerReply(request.Id, true, Stats: Stats()));
                    break;
                default:
                    Write(new GpuWorkerReply(request.Id, false, $"Unknown request '{request.Op}'."));
                    break;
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
            return WithEverySlot(() =>
            {
                if (_models.TryGetValue(info.Id.Value, out var held))
                {
                    if ((held.Width, held.Height) == (request.Width, request.Height))
                    {
                        return held.Reply(request.Id);
                    }

                    held.FreeShape();
                }

                held ??= new Loaded(LoadModel(info, path));
                _models[info.Id.Value] = held;
                var clock = Stopwatch.StartNew();
                held.Prepare(request.Width, request.Height, info.ModelScale);
                held.CompileMs = held.Model is OpenVinoTileModel ov ? ov.LastCompileMs : clock.ElapsedMilliseconds;
                return held.Reply(request.Id);
            });
        }

        private TileModel LoadModel(UpscaleModelInfo info, string path)
        {
            if (_runtime is null)
            {
                return OnnxTileModel.Load(path, info.InputName);
            }

            // The CPU device stands in for the GPU in tests: one stream per tile in flight.
            var choice = EngineChoice.Gpu(_options.Device, _options.Device) with { InFlight = 0, Streams = _options.InFlight };
            return OpenVinoTileModel.Load(_runtime, path, info, choice, NullLogger.Instance);
        }

        private void Run(GpuWorkerRequest request)
        {
            GpuWorkerReply reply;
            var slot = request.Slot;
            if ((uint)slot >= GpuTileMap.Slots)
            {
                Write(new GpuWorkerReply(request.Id, false, $"No slot {slot}."));
                return;
            }

            _slots[slot].Wait();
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
                buffers[slot].ReadInto(_map.Output(slot, buffers[slot].OutputLength));
                reply = new GpuWorkerReply(request.Id, true);
            }
            catch (Exception ex)
            {
                reply = new GpuWorkerReply(request.Id, false, $"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _slots[slot].Release();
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

        /// <summary>Runs <paramref name="work"/> with no tile running: every slot taken, in order.</summary>
        private T WithEverySlot<T>(Func<T> work)
        {
            foreach (var slot in _slots)
            {
                slot.Wait();
            }

            try
            {
                lock (_models)
                {
                    return work();
                }
            }
            finally
            {
                foreach (var slot in _slots)
                {
                    slot.Release();
                }
            }
        }

        private void WithEverySlot(Action work) => WithEverySlot(() =>
        {
            work();
            return 0;
        });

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
            long? anon = null, file = null;
            if (OperatingSystem.IsLinux())
            {
                rss = Kilobytes("/proc/self/status", "VmRSS:") ?? 0;
                anon = Kilobytes("/proc/self/smaps_rollup", "Pss_Anon:");
                file = Kilobytes("/proc/self/smaps_rollup", "Pss_File:");
            }
            else
            {
                using var self = Process.GetCurrentProcess();
                rss = self.WorkingSet64;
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

            return new GpuWorkerStats(Environment.ProcessId, rss, anon, file, gpu, Volatile.Read(ref _most), Interlocked.Read(ref _runs));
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

        // Requests, compiles and models, then the core: the order OpenVINO needs.
        public void Dispose()
        {
            WithEverySlot(() =>
            {
                foreach (var model in _models.Keys.ToList())
                {
                    Drop(model);
                }
            });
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

        public void Prepare(int width, int height, int modelScale)
        {
            var buffers = new PinnedTileBuffers[GpuTileMap.Slots];
            for (var i = 0; i < buffers.Length; i++)
            {
                buffers[i] = new PinnedTileBuffers(Model, width, height, modelScale, modelScale);
                if (buffers[i].InputLength > GpuTileMap.InputBytes || buffers[i].OutputLength > GpuTileMap.OutputBytes)
                {
                    throw new InvalidDataException($"A {width}x{height} context does not fit a slot.");
                }
            }

            Page = Model.Prepare(width, height, modelScale, GpuTileMap.Slots);
            var runners = new TileRunner[buffers.Length];
            try
            {
                for (var i = 0; i < runners.Length; i++)
                {
                    runners[i] = Page.CreateRunner(buffers[i], CancellationToken.None);
                }
            }
            catch
            {
                foreach (var runner in runners)
                {
                    runner?.Dispose();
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
            return new GpuWorkerReply(id, true, CompileMs: CompileMs, Streams: effective?.GetValueOrDefault("NUM_STREAMS"),
                Precision: effective?.GetValueOrDefault("INFERENCE_PRECISION_HINT"), OutputWidth: buffers.ResultWidth,
                OutputHeight: buffers.ResultHeight);
        }

        /// <summary>Frees the requests, then the page's hold on the compile, which the next shape's compile retires.</summary>
        public void FreeShape()
        {
            foreach (var runner in Runners ?? [])
            {
                runner.Dispose();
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
