using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Services.Upscaling;

// Out-of-process GPU worker child (--upscale-gpu-worker <json>); maps GpuTileMap and serves line-delimited IPC.
internal static class UpscaleGpuWorker
{
    public const string Argument = "--upscale-gpu-worker";
    internal const int ExitUnfinished = 3;

    public static int RunChild(string optionsJson)
    {
        int code;
        try
        {
            var options = JsonSerializer.Deserialize(optionsJson, GpuWorkerJsonContext.Default.GpuWorkerOptions)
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

        // A hung driver call would block ordinary process exit.
        if (code == ExitUnfinished) Environment.Exit(code);
        return code;
    }

    internal static int Run(GpuWorkerOptions options, TextReader input, TextWriter output)
    {
        var session = new Session(options, output);
        session.Write(new GpuWorkerReply(0, true, Ready: true));
        using var ended = new ManualResetEventSlim();
        new Thread(() =>
        {
            try
            {
                while (input.ReadLine() is { } line)
                {
                    if (GpuWorkerProtocol.DeserializeRequest(line) is not { } request) continue;
                    if (request.Op == GpuWorkerRequest.Quit) break;
                    session.Handle(request);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"The GPU worker stopped reading: {ex.GetType().Name}: {ex.Message}"); }
            finally { ended.Set(); }
        }) { IsBackground = true, Name = "gpu-worker-input" }.Start();
        ended.Wait();

        var stopped = Task.Run(session.Shutdown);
        try
        {
            if (stopped.Wait(Math.Max(0, options.ShutdownMs))) return 0;
        }
        catch (AggregateException ex)
        {
            Console.Error.WriteLine($"The GPU worker did not stop cleanly: {ex.InnerException?.Message}");
            return 0;
        }

        Console.Error.WriteLine($"The GPU worker's work did not finish within {options.ShutdownMs} ms; exiting.");
        return ExitUnfinished;
    }

    private sealed class Session(GpuWorkerOptions options, TextWriter output) : IDisposable
    {
        private readonly GpuTileMap _map = GpuTileMap.Open(options.Map);
        private readonly OpenVinoRuntime? _runtime = string.Equals(options.Backend, UpscaleOptions.OpenVinoEngine, StringComparison.OrdinalIgnoreCase)
            ? new OpenVinoRuntime(NullLogger<OpenVinoRuntime>.Instance, options.OpenVinoFolder ?? Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName))
            : null;
        private readonly SemaphoreSlim _inFlight = new(Math.Max(1, options.InFlight));
        private readonly Lock _order = new();
        private readonly Task[] _tails = [.. Enumerable.Repeat(Task.CompletedTask, GpuTileMap.Slots)];
        private readonly Dictionary<string, Loaded> _models = [];
        private readonly UpscaleModelCatalog _catalog = new();
        private int _inside, _most;
        private long _runs;

        public void Write(GpuWorkerReply reply)
        {
            var line = GpuWorkerProtocol.SerializeReply(reply);
            lock (output) { output.WriteLine(line); output.Flush(); }
        }

        public void Handle(GpuWorkerRequest request)
        {
            switch (request.Op)
            {
                case GpuWorkerRequest.Run:
                    if ((uint)request.Slot >= GpuTileMap.Slots) { Write(new GpuWorkerReply(request.Id, false, $"No slot {request.Slot}.")); return; }
                    lock (_order) _tails[request.Slot] = Then(_tails[request.Slot], () => Run(request));
                    break;
                case GpuWorkerRequest.Load:
                    AfterEveryRun(() => Answer(request, () => Load(request)));
                    break;
                case GpuWorkerRequest.Unload:
                    AfterEveryRun(() => Answer(request, () =>
                    {
                        lock (_models) Drop(request.Model ?? "");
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

        public void Shutdown()
        {
            Task all;
            lock (_order) all = Task.WhenAll(_tails);
            try { all.Wait(); } catch (AggregateException) { }
            Dispose();
        }

        private static Task Then(Task before, Action work) =>
            before.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);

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
            try { reply = work(); }
            catch (Exception ex) { reply = new GpuWorkerReply(request.Id, false, $"{ex.GetType().Name}: {ex.Message}"); }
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
                held.Compiled = held.Model is not OpenVinoTileModel ov || ov.Compiles != compiles;
                held.CompileMs = !held.Compiled ? 0 : held.Model is OpenVinoTileModel done ? done.LastCompileMs : clock.ElapsedMilliseconds;
                return held.Reply(request.Id);
            }
        }

        private TileModel LoadModel(UpscaleModelInfo info, string path)
        {
            if (_runtime is null) return OnnxTileModel.Load(path, info.InputName);
            var choice = EngineChoice.Gpu(options.Device, options.Device) with { InFlight = 0, Streams = options.InFlight, CacheDir = options.CacheDir };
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
                lock (_models) held = _models.GetValueOrDefault(request.Model ?? "");
                if (held?.Buffers is not { } buffers || held.Runners is not { } runners)
                    throw new InvalidOperationException($"{request.Model} is not loaded.");

                buffers[slot].FillInterleaved(_map.Input(slot, buffers[slot].InputLength));
                Infer(runners[slot]);
                var outSpan = _map.Output(slot, buffers[slot].OutputLength);
                buffers[slot].ReadInto(outSpan);
                if (options.TestSkew > 0)
                {
                    foreach (ref var value in outSpan)
                        value = (byte)(value < 128 ? value + options.TestSkew : value - options.TestSkew);
                }

                reply = new GpuWorkerReply(request.Id, true);
            }
            catch (Exception ex) { reply = new GpuWorkerReply(request.Id, false, $"{ex.GetType().Name}: {ex.Message}"); }

            Write(reply);
        }

        private void Infer(TileRunner runner)
        {
            _inFlight.Wait();
            try
            {
                var now = Interlocked.Increment(ref _inside);
                int seen;
                while (now > (seen = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, now, seen) != seen) { }

                var run = Interlocked.Increment(ref _runs);
                if (options.TestHangAt > 0 && run == options.TestHangAt) Thread.Sleep(Timeout.Infinite);
                if (options.TestDelayMs > 0) Thread.Sleep(options.TestDelayMs);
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
            if (_models.Remove(model, out var held)) held.Dispose();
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
            if (_runtime is not null && options.Device.StartsWith("GPU", StringComparison.Ordinal) && _runtime.HasCore)
            {
                var core = _runtime.AcquireCore();
                try { gpu = OpenVinoNative.CoreProperty(core, options.Device, "GPU_MEMORY_STATISTICS"); }
                finally { _runtime.ReleaseCore(); }
            }

            return new GpuWorkerStats(Environment.ProcessId, rss, anon, file, gpu, Volatile.Read(ref _most), Interlocked.Read(ref _runs), peak);
        }

        private static long? Kilobytes(string path, string key)
        {
            try
            {
                foreach (var line in File.ReadLines(path))
                    if (line.StartsWith(key, StringComparison.Ordinal)
                        && long.TryParse(line[key.Length..].Trim().Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                        return kb * 1024;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return null;
        }

        // OpenVINO requires freeing requests, compiles and models before releasing the core.
        public void Dispose()
        {
            lock (_models)
                foreach (var model in _models.Keys.ToList()) Drop(model);
            _runtime?.ReleaseCoreIfUnused();
            _map.Dispose();
        }
    }

    private sealed class Loaded(TileModel model) : IDisposable
    {
        public TileModel Model { get; } = model;
        public TilePage? Page { get; private set; }
        public PinnedTileBuffers[]? Buffers { get; private set; }
        public TileRunner[]? Runners { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public long CompileMs { get; set; }
        public bool Compiled { get; set; }

        public void Prepare(int width, int height, int modelScale)
        {
            var inputBytes = (long)width * height * 3;
            var outputBytes = (long)(width - 2 * Model.ContextCrop) * modelScale * (height - 2 * Model.ContextCrop) * modelScale * 3;
            if (inputBytes > GpuTileMap.InputBytes || outputBytes > GpuTileMap.OutputBytes)
                throw new InvalidDataException($"A {width}x{height} context does not fit a slot.");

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
                Free(runners, buffers, Page);
                Page = null;
                throw;
            }

            (Buffers, Runners, Width, Height) = (buffers, runners, width, height);
        }

        public GpuWorkerReply Reply(long id)
        {
            var effective = Model is OpenVinoTileModel ov ? ov.EffectiveProperties : null;
            var buffers = Buffers![0];
            return new GpuWorkerReply(id, true, CompileMs: CompileMs, Compiled: Compiled,
                Streams: effective?.GetValueOrDefault("NUM_STREAMS"),
                Precision: effective?.GetValueOrDefault("INFERENCE_PRECISION_HINT"),
                OutputWidth: buffers.ResultWidth, OutputHeight: buffers.ResultHeight);
        }

        public void FreeShape()
        {
            Free(Runners, Buffers, Page);
            (Runners, Buffers, Page, Width, Height) = (null, null, null, 0, 0);
        }

        private static void Free(TileRunner[]? runners, PinnedTileBuffers[]? buffers, TilePage? page)
        {
            if (runners is not null) foreach (var r in runners) r?.Dispose();
            if (buffers is not null) foreach (var b in buffers) b?.Dispose();
            page?.Dispose();
        }

        public void Dispose() { FreeShape(); Model.Dispose(); }
    }
}
