using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Maki.Api.Services.Upscaling;

/// <summary>How the server starts a GPU worker.</summary>
/// <param name="Command">The program and the arguments before <see cref="UpscaleGpuWorker.Argument"/>; this process's own when null.</param>
/// <param name="Lease">The runtime the child runs from, held as long as it lives. Null leaves the environment alone (tests).</param>
internal sealed record GpuWorkerLaunch(
    string Backend,
    string? OpenVinoFolder,
    Func<GpuRuntimeLease?>? Lease,
    (string Executable, IReadOnlyList<string> Prefix)? Command = null,
    int TestDelayMs = 0,
    int TestHangAt = 0);

/// <summary>
/// The server's side of the GPU worker for one device (<see cref="UpscaleGpuWorker"/> is the child): starts the child
/// on the first page that needs it, with Intel's runtime in its environment from a lease held for the child's whole
/// life, and talks to it over standard input and output, one JSON line each way, while tiles go through a
/// <see cref="GpuTileMap"/>. One page uses it at a time (<see cref="EnterPage"/>). Any failure (an exit, a closed
/// pipe, a <c>load</c> past 120 s or a <c>run</c> past 30 s, an error reply) kills the child and surfaces as
/// <see cref="GpuWorkerException"/>; the next page starts a new one. It stops when its last model is released
/// (the three idle minutes, a model delete) and at shutdown: <c>quit</c>, 5 s, then the process tree is killed. The
/// child also exits when its standard input closes, so it cannot outlive the server.
/// </summary>
internal sealed class GpuWorker : IDisposable
{
    private readonly GpuWorkerLaunch _launch;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _page = new(1);
    private readonly HashSet<string> _models = [];
    private Child? _child;
    private GpuTileMap? _lastMap;
    private bool _disposed;
    private int _starts;

    public GpuWorker(string device, GpuWorkerLaunch launch, ILogger logger)
    {
        Device = device;
        _launch = launch;
        _logger = logger;
    }

    public string Device { get; }

    internal TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(60);
    internal TimeSpan LoadTimeout { get; set; } = TimeSpan.FromSeconds(120);
    internal TimeSpan RunTimeout { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan QuitWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Called with each child once it started. Tests only.</summary>
    internal Action<Process>? Started { get; set; }

    /// <summary>Children started so far.</summary>
    internal int Starts => Volatile.Read(ref _starts);

    /// <summary>The running child's process, or null. Tests and diagnostics.</summary>
    internal Process? Process
    {
        get
        {
            lock (_gate)
            {
                return _child is { Failed: null } child ? child.Process : null;
            }
        }
    }

    public bool Running => Process is not null;

    /// <summary>The running child's process id, or null.</summary>
    public int? Pid
    {
        get
        {
            lock (_gate)
            {
                return _child is { Failed: null } child ? child.Pid : null;
            }
        }
    }

    /// <summary>One page at a time: the child holds one compiled shape per model.</summary>
    public IDisposable EnterPage()
    {
        _page.Wait();
        return new PageLease(this);
    }

    /// <summary>
    /// The child, started if need be, with <paramref name="model"/> compiled for this shape. Under the page lease.
    /// Returns the map the page's buffers write into.
    /// </summary>
    public GpuTileMap Load(string model, string path, int width, int height, int crop, int modelScale)
    {
        var child = Ensure();
        lock (child.Shapes)
        {
            if (child.Shapes.TryGetValue(model, out var shape) && shape == (width, height))
            {
                return child.Map;
            }
        }

        var reply = Send(child, new GpuWorkerRequest(0, GpuWorkerRequest.Load, model, path, width, height), LoadTimeout,
            CancellationToken.None);
        if ((reply.OutputWidth, reply.OutputHeight) != ((width - 2 * crop) * modelScale, (height - 2 * crop) * modelScale))
        {
            Fail(child, $"it returned {reply.OutputWidth}x{reply.OutputHeight} for a {width}x{height} context");
            throw new GpuWorkerException($"The GPU worker returned {reply.OutputWidth}x{reply.OutputHeight} for a {width}x{height} context.");
        }

        lock (child.Shapes)
        {
            child.Shapes[model] = (width, height);
        }

        _logger.LogDebug("GPU worker compiled {Model} for {Width}x{Height} in {Ms} ms ({Streams} streams, {Precision})", model, width,
            height, reply.CompileMs, reply.Streams, reply.Precision);
        return child.Map;
    }

    /// <summary>Infers the slot's input into its output in the child. Blocks.</summary>
    public void Run(string model, int slot, CancellationToken ct)
    {
        Child child;
        lock (_gate)
        {
            child = _child is { Failed: null } running ? running : throw new GpuWorkerException("The GPU worker is not running.");
        }

        Send(child, new GpuWorkerRequest(0, GpuWorkerRequest.Run, model, Slot: slot), RunTimeout, ct);
    }

    /// <summary>The compiled shape the child holds for <paramref name="model"/>, or null.</summary>
    public (int Width, int Height)? ShapeOf(string model)
    {
        Child? child;
        lock (_gate)
        {
            child = _child is { Failed: null } running ? running : null;
        }

        if (child is null)
        {
            return null;
        }

        lock (child.Shapes)
        {
            return child.Shapes.TryGetValue(model, out var shape) ? shape : null;
        }
    }

    /// <summary>The child's own memory, or null when it is not running or does not answer in 5 s. Never kills it.</summary>
    public GpuWorkerStats? Stats()
    {
        Child? child;
        lock (_gate)
        {
            child = _child is { Failed: null } running ? running : null;
        }

        if (child is null)
        {
            return null;
        }

        var (id, reply) = Post(child, new GpuWorkerRequest(0, GpuWorkerRequest.Stats));
        try
        {
            return reply is not null && reply.Wait(TimeSpan.FromSeconds(5)) && reply.Result.Ok ? reply.Result.Stats : null;
        }
        catch (AggregateException)
        {
            return null;
        }
        finally
        {
            child.Pending.TryRemove(id, out _);
        }
    }

    public void ModelOpened(string model)
    {
        lock (_gate)
        {
            _models.Add(model);
        }
    }

    /// <summary>A model went: the child frees it, and the child stops once it holds none.</summary>
    public void ModelClosed(string model)
    {
        Child? child;
        bool last;
        lock (_gate)
        {
            _models.Remove(model);
            last = _models.Count == 0;
            child = _child is { Failed: null } running ? running : null;
        }

        if (last)
        {
            Stop();
            return;
        }

        if (child is null)
        {
            return;
        }

        lock (child.Shapes)
        {
            if (!child.Shapes.Remove(model))
            {
                return;
            }
        }

        try
        {
            Send(child, new GpuWorkerRequest(0, GpuWorkerRequest.Unload, model), TimeSpan.FromSeconds(10), CancellationToken.None);
        }
        catch (GpuWorkerException ex)
        {
            _logger.LogDebug(ex, "The GPU worker did not unload {Model}", model);
        }
    }

    /// <summary>Asks the child to quit, waits 5 s, then kills it. Waits for a page that still runs, up to 10 s.</summary>
    public void Stop()
    {
        var entered = _page.Wait(TimeSpan.FromSeconds(10));
        try
        {
            Child? child;
            lock (_gate)
            {
                child = _child;
                _child = null;
            }

            if (child is not null)
            {
                Quit(child);
            }

            if (entered)
            {
                lock (_gate)
                {
                    _lastMap?.Dispose();
                    _lastMap = null;
                }
            }
        }
        finally
        {
            if (entered)
            {
                _page.Release();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private Child Ensure()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_child is { Failed: null } running)
            {
                return running;
            }

            // Under the page lease: no page's buffers still point into the old map.
            _lastMap?.Dispose();
            _lastMap = null;
            _child = Start();
            _lastMap = _child.Map;
            return _child;
        }
    }

    private Child Start()
    {
        var command = _launch.Command
            ?? UpscaleProbe.DefaultCommand(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location)
            ?? throw new GpuWorkerException("The running executable is unknown.", crash: false);
        GpuRuntimeLease? lease = null;
        if (_launch.Lease is { } take && (lease = take()) is null)
        {
            throw new GpuWorkerException("Intel's GPU runtime is not available.", crash: false);
        }

        var map = GpuTileMap.Create(GpuTileMap.Folder());
        var options = new GpuWorkerOptions(_launch.Backend, Device, map.Path, EngineChoice.GpuInFlight, _launch.OpenVinoFolder,
            _launch.TestDelayMs, _launch.TestHangAt);
        var start = new ProcessStartInfo(command.Executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in command.Prefix)
        {
            start.ArgumentList.Add(argument);
        }

        start.ArgumentList.Add(UpscaleGpuWorker.Argument);
        start.ArgumentList.Add(JsonSerializer.Serialize(options, UpscaleProbe.Json));
        if (lease is not null)
        {
            foreach (var (key, value) in GpuRuntime.Environment(lease.Runtime))
            {
                start.Environment[key] = value;
            }
        }

        var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            map.Dispose();
            lease?.Dispose();
            throw new GpuWorkerException($"The GPU worker could not start: {ex.Message}", crash: false, ex);
        }

        Interlocked.Increment(ref _starts);
        UpscaleProbe.PreferForOom(process);
        var child = new Child(process, map, lease);
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _logger.LogDebug("GPU worker: {Line}", e.Data);
            }
        };
        process.BeginErrorReadLine();
        new Thread(() => ReadLoop(child)) { IsBackground = true, Name = "gpu-worker-reader" }.Start();
        Started?.Invoke(process);
        try
        {
            if (!child.Ready.Task.Wait(StartTimeout))
            {
                Fail(child, $"it did not start in {StartTimeout.TotalSeconds:F0} s");
            }

            if (child.Failed is { } why)
            {
                map.Dispose();
                throw new GpuWorkerException($"The GPU worker failed to start: {why}.");
            }
        }
        catch (AggregateException ex)
        {
            Fail(child, ex.InnerException?.Message ?? "it did not start");
            map.Dispose();
            throw new GpuWorkerException($"The GPU worker failed to start: {ex.InnerException?.Message}");
        }

        map.Unlink();
        _logger.LogInformation("Started the GPU upscale worker on {Device} (process {Pid})", Device, process.Id);
        return child;
    }

    private GpuWorkerReply Send(Child child, GpuWorkerRequest request, TimeSpan timeout, CancellationToken ct)
    {
        var (id, reply) = Post(child, request);
        try
        {
            if (reply is null)
            {
                throw new GpuWorkerException($"The GPU worker stopped: {child.Failed}.");
            }

            bool done;
            try
            {
                done = reply.Wait(timeout, ct);
            }
            catch (AggregateException ex) when (ex.InnerException is GpuWorkerException failed)
            {
                throw failed;
            }

            if (!done)
            {
                Fail(child, $"no answer to {request.Op} in {timeout.TotalSeconds:F0} s");
                throw new GpuWorkerException($"The GPU worker did not answer {request.Op} in {timeout.TotalSeconds:F0} s.");
            }

            if (!reply.Result.Ok)
            {
                Fail(child, $"{request.Op} failed: {reply.Result.Error}");
                throw new GpuWorkerException($"The GPU worker failed {request.Op}: {reply.Result.Error}");
            }

            return reply.Result;
        }
        finally
        {
            child.Pending.TryRemove(id, out _);
        }
    }

    /// <summary>Writes the request with a fresh id; null when the child is gone.</summary>
    private static (long Id, Task<GpuWorkerReply>? Reply) Post(Child child, GpuWorkerRequest request)
    {
        var id = Interlocked.Increment(ref child.NextId);
        var reply = new TaskCompletionSource<GpuWorkerReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Pending[id] = reply;
        if (child.Failed is not null)
        {
            return (id, null);
        }

        try
        {
            lock (child.Writer)
            {
                child.Writer.WriteLine(JsonSerializer.Serialize(request with { Id = id }, UpscaleProbe.Json));
                child.Writer.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return (id, null);
        }

        return (id, reply.Task);
    }

    private void ReadLoop(Child child)
    {
        try
        {
            while (child.Process.StandardOutput.ReadLine() is { } line)
            {
                if (!line.StartsWith('{'))
                {
                    continue;
                }

                GpuWorkerReply? reply;
                try
                {
                    reply = JsonSerializer.Deserialize<GpuWorkerReply>(line, UpscaleProbe.Json);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (reply is null)
                {
                    continue;
                }

                if (reply.Ready)
                {
                    child.Ready.TrySetResult();
                }
                else if (child.Pending.TryGetValue(reply.Id, out var waiting))
                {
                    waiting.TrySetResult(reply);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }

        var code = "unknown";
        try
        {
            if (child.Process.WaitForExit(2000))
            {
                code = child.Process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (InvalidOperationException)
        {
        }

        Fail(child, $"it exited with code {code}");
        child.Process.Dispose();
    }

    /// <summary>Kills the child once and fails everything waiting on it. The next page starts a new one.</summary>
    private void Fail(Child child, string why)
    {
        lock (child)
        {
            if (child.Failed is not null)
            {
                return;
            }

            child.Failed = why;
        }

        if (!child.Quitting)
        {
            _logger.LogInformation("The GPU upscale worker on {Device} stopped: {Why}", Device, why);
        }

        Kill(child.Process);
        child.Ready.TrySetException(new GpuWorkerException(why));
        foreach (var waiting in child.Pending.Values)
        {
            waiting.TrySetException(new GpuWorkerException($"The GPU worker stopped: {why}."));
        }

        child.Lease?.Dispose();
    }

    private void Quit(Child child)
    {
        child.Quitting = true;
        if (child.Failed is null)
        {
            try
            {
                lock (child.Writer)
                {
                    child.Writer.WriteLine(JsonSerializer.Serialize(new GpuWorkerRequest(0, GpuWorkerRequest.Quit), UpscaleProbe.Json));
                    child.Writer.Flush();
                    child.Writer.Close();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }

            try
            {
                child.Process.WaitForExit(QuitWait);
            }
            catch (InvalidOperationException)
            {
            }
        }

        Fail(child, "it was stopped");
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private sealed class Child(Process process, GpuTileMap map, GpuRuntimeLease? lease)
    {
        public Process Process { get; } = process;
        public int Pid { get; } = process.Id;
        public GpuTileMap Map { get; } = map;
        public GpuRuntimeLease? Lease { get; } = lease;
        public StreamWriter Writer { get; } = process.StandardInput;
        public ConcurrentDictionary<long, TaskCompletionSource<GpuWorkerReply>> Pending { get; } = new();
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Dictionary<string, (int Width, int Height)> Shapes { get; } = [];
        public long NextId;
        public volatile string? Failed;
        public volatile bool Quitting;
    }

    private sealed class PageLease(GpuWorker owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner._page.Release();
            }
        }
    }
}

/// <summary>
/// One model on the GPU engine, run by the device's <see cref="GpuWorker"/>. <see cref="Prepare"/> takes the worker's
/// page lease and compiles the page's shape in the child when it differs; each host worker gets a slot of the shared
/// map, and its runner sends <c>run</c> and blocks for the answer. At most two tiles are on the device at once,
/// enforced in the child. There is no cancel message: a cancelled page stops sending tiles and ignores those in flight.
/// </summary>
internal sealed class GpuWorkerTileModel : TileModel
{
    private readonly GpuWorker _worker;
    private readonly string _model;
    private readonly string _path;
    private int _loads;
    private int _disposed;

    public GpuWorkerTileModel(GpuWorker worker, UpscaleModelInfo info, string path)
    {
        _worker = worker;
        _model = info.Id.Value;
        _path = path;
        ContextCrop = OpenVinoTileModel.ContextCropOf(path);
        _worker.ModelOpened(_model);
    }

    public override UpscaleEngineKind Kind => UpscaleEngineKind.OpenVinoGpu;
    public override int ContextCrop { get; }
    public override bool HalfInput => false;
    public override bool HalfOutput => false;

    internal override int Compiles => Volatile.Read(ref _loads);

    internal override (int Width, int Height)? CompiledShape => _worker.ShapeOf(_model);

    internal GpuWorker Worker => _worker;

    public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers)
    {
        if (contextWidth > GpuTileMap.MaxContext || contextHeight > GpuTileMap.MaxContext || modelScale > GpuTileMap.MaxModelScale)
        {
            throw new InvalidOperationException($"A {contextWidth}x{contextHeight} context is past the GPU's limit.");
        }

        var lease = _worker.EnterPage();
        try
        {
            var before = _worker.ShapeOf(_model);
            var map = _worker.Load(_model, _path, contextWidth, contextHeight, ContextCrop, modelScale);
            if (before != (contextWidth, contextHeight))
            {
                Interlocked.Increment(ref _loads);
            }

            return new Page(this, lease, map, workers);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _worker.ModelClosed(_model);
        }
    }

    private sealed class Page(GpuWorkerTileModel owner, IDisposable lease, GpuTileMap map, int workers) : TilePage
    {
        private int _slots;

        public override int Concurrency => workers;

        public override TileBuffers CreateBuffers(TileModel model, int contextWidth, int contextHeight, int modelScale, int outputScale)
        {
            var slot = Interlocked.Increment(ref _slots) - 1;
            return slot < GpuTileMap.Slots
                ? new SharedTileBuffers(map, slot, model.ContextCrop, contextWidth, contextHeight, modelScale, outputScale)
                : throw new InvalidOperationException($"A GPU page has {GpuTileMap.Slots} slots.");
        }

        public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
            new Runner(owner, ((SharedTileBuffers)buffers).Slot);

        public override void Dispose() => lease.Dispose();
    }

    private sealed class Runner(GpuWorkerTileModel owner, int slot) : TileRunner
    {
        public override void Run(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            owner._worker.Run(owner._model, slot, ct);
        }

        public override void Dispose()
        {
        }
    }
}
