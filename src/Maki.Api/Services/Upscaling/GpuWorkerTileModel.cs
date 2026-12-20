namespace Maki.Api.Services.Upscaling;

internal sealed record GpuWorkerLaunch(
    string Backend, string? OpenVinoFolder, Func<GpuRuntimeLease?>? Lease,
    (string Executable, IReadOnlyList<string> Prefix)? Command = null, int TestDelayMs = 0, int TestHangAt = 0,
    string? Device = null, int TestSkew = 0, string? CacheRoot = null, string? OpenVinoIdentity = null);

internal readonly record struct GpuTarget(string Device, string Runtime);

internal sealed class GpuDeviceGate {
    private readonly Lock _lock = new();
    private int _pages;
    private bool _probe;
    private TaskCompletionSource? _idle;
    private CancellationTokenSource? _background;
    private TaskCompletionSource? _released;
    private long _lastPage = Stopwatch.GetTimestamp();
    private int _waiting;
    private readonly SemaphoreSlim _foreground = new(1, 1);
    internal TimeSpan BackgroundYield { get; set; } = TimeSpan.FromSeconds(15);
    public bool Probing {
        get {
            lock (_lock) return _probe && _background is null;
        }
    }

    public bool QuietFor(TimeSpan span) {
        lock (_lock) return _pages == 0 && !_probe && Stopwatch.GetElapsedTime(_lastPage) >= span;
    }

    public void Touch() {
        lock (_lock) _lastPage = Stopwatch.GetTimestamp();
    }

    public bool TryEnterPage(CancellationToken ct = default) {
        Wait(+1);
        try {
            if (!StopBackground(ct)) return false;
            lock (_lock) {
                if (_probe) return false;
                _pages++;
                _lastPage = Stopwatch.GetTimestamp();
                return true;
            }
        } finally { Wait(-1); }
    }

    private void Wait(int delta) {
        lock (_lock) {
            _waiting += delta;
            _lastPage = Stopwatch.GetTimestamp();
        }
    }

    public void ExitPage() {
        lock (_lock) {
            _lastPage = Stopwatch.GetTimestamp();
            if (--_pages == 0) _idle?.TrySetResult();
        }
    }

    public async Task<IDisposable> ProbeAsync(CancellationToken ct) {
        await _foreground.WaitAsync(ct);
        try { return new ForegroundHold(await ProbeTurnAsync(ct), _foreground); } catch {
            _foreground.Release();
            throw;
        }
    }

    private async Task<IDisposable> ProbeTurnAsync(CancellationToken ct) {
        Task idle;
        Wait(+1);
        try {
            if (!await StopBackgroundAsync(ct))
                throw new InvalidOperationException("A background GPU probe did not let go of the device.");
            lock (_lock) {
                if (_probe) throw new InvalidOperationException("A GPU probe already holds the device.");
                _probe = true;
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_pages == 0) _idle.TrySetResult();
                idle = _idle.Task;
            }
        } finally { Wait(-1); }
        var hold = new Hold(this, null);
        try { await idle.WaitAsync(ct); } catch {
            hold.Dispose();
            throw;
        }
        return hold;
    }

    public BackgroundHold? TryBackground(TimeSpan quiet = default) {
        lock (_lock) {
            if (_probe || _pages > 0 || _waiting > 0 || Stopwatch.GetElapsedTime(_lastPage) < quiet) return null;
            _probe = true;
            _background = new CancellationTokenSource();
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new BackgroundHold(new Hold(this, _released), _background.Token);
        }
    }

    public void CancelBackground() {
        CancellationTokenSource? stop;
        lock (_lock) stop = _background;
        try { stop?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private bool StopBackground(CancellationToken ct) => Stopping() is not { } released || released.Wait(BackgroundYield, ct);
    private async Task<bool> StopBackgroundAsync(CancellationToken ct) {
        if (Stopping() is not { } released) return true;
        try {
            await released.WaitAsync(BackgroundYield, ct);
            return true;
        } catch (TimeoutException) { return false; }
    }

    private Task? Stopping() {
        CancellationTokenSource? stop;
        Task released;
        lock (_lock) {
            if (_background is null || _released is null) return null;
            stop = _background;
            released = _released.Task;
        }
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
        return released;
    }

    private sealed class ForegroundHold(IDisposable hold, SemaphoreSlim turn) : IDisposable {
        private int _disposed;
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            hold.Dispose();
            turn.Release();
        }
    }

    internal sealed class BackgroundHold(IDisposable hold, CancellationToken stop) : IDisposable {
        public CancellationToken Stop { get; } = stop;
        public void Dispose() => hold.Dispose();
    }

    private sealed class Hold(GpuDeviceGate owner, TaskCompletionSource? released) : IDisposable {
        private int _disposed;
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            CancellationTokenSource? background;
            lock (owner._lock) {
                owner._probe = false;
                owner._idle = null;
                background = released is not null ? owner._background : null;
                if (released is not null) {
                    owner._background = null;
                    owner._released = null;
                }
            }
            released?.TrySetResult();
            background?.Dispose();
        }
    }
}

internal sealed class GpuWorker : IDisposable {
    private readonly GpuWorkerLaunch _launch;
    private readonly GpuDeviceGate _device;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _page = new(1);
    private readonly Dictionary<string, int> _models = [];
    private Child? _child;
    private GpuTileMap? _lastMap;
    private bool _disposed;
    private int _starts;
    public GpuWorker(string key, GpuWorkerLaunch launch, ILogger logger, GpuDeviceGate? device = null) {
        Device = key;
        _launch = launch;
        _logger = logger;
        _device = device ?? new GpuDeviceGate();
    }

    public string Device { get; }
    internal TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(60);
    internal TimeSpan LoadTimeout { get; set; } = TimeSpan.FromSeconds(120);
    internal TimeSpan RunTimeout { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan QuitWait { get; set; } = TimeSpan.FromSeconds(5);
    internal TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(10);
    internal Func<GpuTileMap> CreateMap { get; set; } = static () => GpuTileMap.Create(GpuTileMap.Folder());
    internal Action<Process>? Started { get; set; }
    internal int Starts => Volatile.Read(ref _starts);
    internal Process? Process {
        get {
            lock (_gate) return _child is { Failed: null } child ? child.Process : null;
        }
    }

    public bool Running => Process is not null;
    public int? Pid {
        get {
            lock (_gate) return _child is { Failed: null } child ? child.Pid : null;
        }
    }

    public string? Runtime {
        get {
            lock (_gate) return _child is { Failed: null } child ? child.Runtime : null;
        }
    }

    public IDisposable EnterPage(CancellationToken ct = default) {
        if (!_device.TryEnterPage(ct)) throw new GpuWorkerException("A GPU probe is using the device.", crash: false);
        try { _page.Wait(ct); } catch {
            _device.ExitPage();
            throw;
        }
        return new PageLease(this);
    }

    public GpuTileMap Load(string model, string path, int width, int height, int crop, int modelScale, GpuTarget target, out bool compiled) {
        compiled = false;
        var child = Ensure(target);
        lock (child.Shapes)
            if (child.Shapes.TryGetValue(model, out var shape) && shape == (width, height)) return child.Map;
        var reply = Send(child, new GpuWorkerRequest(0, GpuWorkerRequest.Load, model, path, width, height), LoadTimeout,
            CancellationToken.None);
        if ((reply.OutputWidth, reply.OutputHeight) != ((width - 2 * crop) * modelScale, (height - 2 * crop) * modelScale)) {
            Fail(child, $"it returned {reply.OutputWidth}x{reply.OutputHeight} for a {width}x{height} context");
            throw new GpuWorkerException($"The GPU worker returned {reply.OutputWidth}x{reply.OutputHeight} for a {width}x{height} context.",
                worker: child.Id);
        }
        lock (child.Shapes) child.Shapes[model] = (width, height);
        compiled = reply.Compiled;
        if (compiled)
            _logger.LogDebug("GPU worker compiled {Model} for {Width}x{Height} in {Ms} ms ({Streams} streams, {Precision})", model, width,
                height, reply.CompileMs, reply.Streams, reply.Precision);
        return child.Map;
    }

    public void Run(string model, int slot, CancellationToken ct) {
        Child? child;
        lock (_gate) child = _child;
        if (child is null) throw new GpuWorkerException("The GPU worker was stopped.", crash: false);
        if (child.Failed is { } why)
            throw new GpuWorkerException($"The GPU worker stopped: {why}.", !child.Quitting, worker: child.Id);
        Send(child, new GpuWorkerRequest(0, GpuWorkerRequest.Run, model, Slot: slot), RunTimeout, ct);
    }

    public (int Width, int Height)? ShapeOf(string model) {
        Child? child;
        lock (_gate) child = _child is { Failed: null } running ? running : null;
        if (child is null) return null;
        lock (child.Shapes) return child.Shapes.TryGetValue(model, out var shape) ? shape : null;
    }

    public GpuWorkerStats? Stats() {
        Child? child;
        lock (_gate) child = _child is { Failed: null } running ? running : null;
        if (child is null) return null;
        var (id, reply) = Post(child, new GpuWorkerRequest(0, GpuWorkerRequest.Stats));
        try { return reply is not null && reply.Wait(TimeSpan.FromSeconds(5)) && reply.Result.Ok ? reply.Result.Stats : null; } catch (AggregateException) { return null; } finally { child.Pending.TryRemove(id, out _); }
    }

    public void ModelOpened(string model) {
        lock (_gate) _models[model] = _models.GetValueOrDefault(model) + 1;
    }

    public void ModelClosed(string model) {
        Child? child;
        bool last;
        lock (_gate) {
            if (!_models.TryGetValue(model, out var holders)) return;
            if (holders > 1) {
                _models[model] = holders - 1;
                return;
            }
            _models.Remove(model);
            last = _models.Count == 0;
            child = _child is { Failed: null } running ? running : null;
        }
        if (last) {
            Stop();
            return;
        }
        if (child is null) return;
        lock (child.Shapes)
            if (!child.Shapes.Remove(model)) return;
        try {
            Send(child, new GpuWorkerRequest(0, GpuWorkerRequest.Unload, model), TimeSpan.FromSeconds(10), CancellationToken.None);
        } catch (GpuWorkerException ex) { _logger.LogDebug(ex, "The GPU worker did not unload {Model}", model); }
    }

    public void Stop() {
        var entered = _page.Wait(StopWait);
        try {
            Child? child;
            lock (_gate) {
                child = _child;
                _child = null;
            }
            if (child is not null) Quit(child);
            if (entered) lock (_gate) { _lastMap?.Dispose(); _lastMap = null; }
        } finally { if (entered) _page.Release(); }
    }

    public void Dispose() {
        lock (_gate) {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }

    private void ExitPage() {
        try { Drain(); } finally {
            _page.Release();
            _device.ExitPage();
        }
    }

    private void Drain() {
        Child? child;
        lock (_gate) child = _child is { Failed: null } running ? running : null;
        foreach (var run in child?.Runs.Values ?? []) {
            var left = run.Posted + (long)RunTimeout.TotalMilliseconds - Environment.TickCount64;
            bool answered;
            try { answered = run.Reply.Task.Wait(TimeSpan.FromMilliseconds(Math.Max(0, left))); } catch (AggregateException) { answered = true; }
            if (!answered) {
                Fail(child!, $"no answer to a cancelled page's run in {RunTimeout.TotalSeconds:F0} s");
                return;
            }
        }
    }

    private Child Ensure(GpuTarget target) {
        Child? old;
        lock (_gate) {
            if (_disposed) throw new GpuWorkerException("The GPU worker was stopped.", crash: false);
            if (_child is { Failed: null } running && Serves(running, target)) return running;
            old = _child is { Failed: null } live ? live : null;
            _child = null;
            // Under the page lease: no page's buffers still point into the old map.
            _lastMap?.Dispose();
            _lastMap = null;
        }
        if (old is not null) {
            _logger.LogInformation("Restarting the GPU upscale worker on {Device}: it runs {Runtime} on {OldDevice}, the page needs {Target} on {NewDevice}",
                Device, old.Runtime, old.Device, target.Runtime, target.Device);
            Quit(old);
            old.Map.Dispose();
        }
        // Outside the lock, which diagnostics and shutdown take; the page lease keeps starts one at a time.
        var child = Start(target);
        bool disposed;
        lock (_gate) {
            disposed = _disposed;
            if (!disposed) {
                _child = child;
                _lastMap = child.Map;
            }
        }
        if (disposed) {
            Quit(child);
            child.Map.Dispose();
            throw new GpuWorkerException("The GPU worker was stopped.", crash: false);
        }
        return child;
    }

    private bool Serves(Child child, GpuTarget target) =>
        child.Device == (_launch.Device ?? target.Device)
        && (_launch.Lease is null || target.Runtime.Length == 0 || child.Runtime == target.Runtime);
    private Child Start(GpuTarget target) {
        GpuRuntimeLease? lease = null;
        GpuTileMap? map = null;
        Child? child = null;
        var reading = false;
        try {
            var command = _launch.Command
                ?? UpscaleProbe.DefaultCommand(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location)
                ?? throw new GpuWorkerException("The running executable is unknown.", crash: false);
            string? runtime = null;
            if (_launch.Lease is { } take) {
                lease = take() ?? throw new GpuWorkerException("Intel's GPU runtime is not available.", crash: false);
                runtime = lease.Runtime.Identity;
                if (target.Runtime.Length > 0 && runtime != target.Runtime)
                    throw new GpuWorkerException(
                        $"Intel's GPU runtime is {runtime} now, not {target.Runtime} that the page was checked for.", crash: false);
            }
            map = CreateMap();
            var device = _launch.Device ?? target.Device;
            var cacheDir = OpenVinoRuntime.PrepareCacheDir(_launch.CacheRoot, "gpu", $"{_launch.OpenVinoIdentity ?? "none"}|{runtime ?? "none"}");
            var options = new GpuWorkerOptions(_launch.Backend, device, map.Path, EngineChoice.GpuInFlight, _launch.OpenVinoFolder,
                _launch.TestDelayMs, _launch.TestHangAt, Environment.ProcessId, TestSkew: _launch.TestSkew, CacheDir: cacheDir);
            var start = new ProcessStartInfo(command.Executable) {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true};
            foreach (var argument in command.Prefix) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(UpscaleGpuWorker.Argument);
            start.ArgumentList.Add(JsonSerializer.Serialize(options, GpuWorkerJsonContext.Default.GpuWorkerOptions));
            if (lease is not null)
                foreach (var (key, value) in GpuRuntime.Environment(lease.Runtime))
                    start.Environment[key] = value;
            var process = new Process { StartInfo = start };
            try { GpuChildLifetime.Start(process); } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) {
                process.Dispose();
                throw new GpuWorkerException($"The GPU worker could not start: {ex.Message}", crash: false, ex);
            }
            child = new Child(process, map, lease, device, runtime);
            (map, lease) = (null, null);
            Interlocked.Increment(ref _starts);
            GpuChildLifetime.Adopt(process);
            UpscaleProbe.PreferForOom(process);
            process.ErrorDataReceived += (_, e) => {
                if (!string.IsNullOrWhiteSpace(e.Data)) _logger.LogDebug("GPU worker: {Line}", e.Data);
            };
            process.BeginErrorReadLine();
            var reader = child;
            new Thread(() => ReadLoop(reader)) { IsBackground = true, Name = "gpu-worker-reader" }.Start();
            reading = true;
            Started?.Invoke(process);
            bool ready;
            try { ready = child.Ready.Task.Wait(StartTimeout); } catch (AggregateException ex) {
                throw new GpuWorkerException($"The GPU worker failed to start: {ex.InnerException?.Message}", worker: child.Id);
            }
            if (!ready) Fail(child, $"it did not start in {StartTimeout.TotalSeconds:F0} s");
            if (child.Failed is { } why)
                throw new GpuWorkerException($"The GPU worker failed to start: {why}.", worker: child.Id);
            child.Map.Unlink();
            _logger.LogInformation("Started the GPU upscale worker on {Device} (process {Pid}, {Runtime})", Device, process.Id,
                runtime ?? "no runtime");
            var started = child;
            child = null;
            return started;
        } finally {
            if (child is not null) {
                Fail(child, "it did not start");
                if (!reading) child.Release();
                child.Map.Dispose();
            }
            map?.Dispose();
            lease?.Dispose();
        }
    }

    private GpuWorkerReply Send(Child child, GpuWorkerRequest request, TimeSpan timeout, CancellationToken ct) {
        var (id, reply) = Post(child, request);
        try {
            if (reply is null)
                throw new GpuWorkerException($"The GPU worker stopped: {child.Failed}.", !child.Quitting, worker: child.Id);
            bool done;
            try { done = reply.Wait(timeout, ct); } catch (AggregateException ex) when (ex.InnerException is GpuWorkerException failed) { throw failed; }
            if (!done) {
                Fail(child, $"no answer to {request.Op} in {timeout.TotalSeconds:F0} s");
                throw new GpuWorkerException($"The GPU worker did not answer {request.Op} in {timeout.TotalSeconds:F0} s.", worker: child.Id);
            }
            if (!reply.Result.Ok) {
                Fail(child, $"{request.Op} failed: {reply.Result.Error}");
                throw new GpuWorkerException($"The GPU worker failed {request.Op}: {reply.Result.Error}", worker: child.Id);
            }
            return reply.Result;
        } finally { child.Pending.TryRemove(id, out _); }
    }

    private static (long Id, Task<GpuWorkerReply>? Reply) Post(Child child, GpuWorkerRequest request) {
        var id = Interlocked.Increment(ref child.NextId);
        var reply = new TaskCompletionSource<GpuWorkerReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Pending[id] = reply;
        var run = request.Op == GpuWorkerRequest.Run;
        if (run) child.Runs[id] = (reply, Environment.TickCount64);
        if (child.Failed is not null) {
            child.Runs.TryRemove(id, out _);
            return (id, null);
        }
        try {
            lock (child.Writer) {
                child.Writer.WriteLine(GpuWorkerProtocol.SerializeRequest(request, id));
                child.Writer.Flush();
            }
        } catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) {
            child.Runs.TryRemove(id, out _);
            return (id, null);
        }
        return (id, reply.Task);
    }

    private void ReadLoop(Child child) {
        try {
            while (child.Process.StandardOutput.ReadLine() is { } line) {
                if (!line.StartsWith('{')) continue;
                var reply = GpuWorkerProtocol.DeserializeReply(line);
                if (reply is null) continue;
                if (reply.Ready) {
                    child.Ready.TrySetResult();
                    continue;
                }
                if (child.Pending.TryGetValue(reply.Id, out var waiting)) waiting.TrySetResult(reply);
                if (child.Runs.TryRemove(reply.Id, out var run)) run.Reply.TrySetResult(reply);
            }
        } catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        var code = "unknown";
        try {
            if (child.Process.WaitForExit(2000))
                code = child.Process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        Fail(child, $"it exited with code {code}");
        child.Release();
    }

    private void Fail(Child child, string why) {
        lock (child) {
            if (child.Failed is not null) return;
            child.Failed = why;
        }
        var crash = !child.Quitting;
        if (crash) _logger.LogInformation("The GPU upscale worker on {Device} stopped: {Why}", Device, why);
        Kill(child.Process);
        child.Ready.TrySetException(new GpuWorkerException(why, crash, worker: child.Id));
        foreach (var waiting in child.Pending.Values)
            waiting.TrySetException(new GpuWorkerException($"The GPU worker stopped: {why}.", crash, worker: child.Id));
        foreach (var run in child.Runs.Values)
            run.Reply.TrySetException(new GpuWorkerException($"The GPU worker stopped: {why}.", crash, worker: child.Id));
        child.Lease?.Dispose();
        child.Release();
    }

    private void Quit(Child child) {
        child.Quitting = true;
        if (child.Failed is null) {
            try {
                lock (child.Writer) {
                    child.Writer.WriteLine(GpuWorkerProtocol.SerializeRequest(new GpuWorkerRequest(0, GpuWorkerRequest.Quit), 0));
                    child.Writer.Flush();
                    child.Writer.Close();
                }
            } catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            try { child.Process.WaitForExit(QuitWait); } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        }
        Fail(child, "it was stopped");
    }

    private static void Kill(Process process) {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception) {
        }
    }

    private sealed class Child(Process process, GpuTileMap map, GpuRuntimeLease? lease, string device, string? runtime) {
        private int _holds = 2;
        public Process Process { get; } = process;
        public int Pid { get; } = process.Id;
        public GpuTileMap Map { get; } = map;
        public GpuRuntimeLease? Lease { get; } = lease;
        public string Device { get; } = device;
        public string? Runtime { get; } = runtime;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public StreamWriter Writer { get; } = process.StandardInput;
        public ConcurrentDictionary<long, TaskCompletionSource<GpuWorkerReply>> Pending { get; } = new();
        public ConcurrentDictionary<long, (TaskCompletionSource<GpuWorkerReply> Reply, long Posted)> Runs { get; } = new();
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Dictionary<string, (int Width, int Height)> Shapes { get; } = [];
        public long NextId;
        public volatile string? Failed;
        public volatile bool Quitting;
        public void Release() {
            if (Interlocked.Decrement(ref _holds) == 0) Process.Dispose();
        }
    }

    private sealed class PageLease(GpuWorker owner) : IDisposable {
        private int _disposed;
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.ExitPage();
        }
    }
}

internal sealed class GpuWorkerTileModel : TileModel {
    private readonly GpuWorker _worker;
    private readonly string _model;
    private readonly string _path;
    private readonly GpuTarget _target;
    private readonly SharedTileBufferPool _sharedPool = new();
    private readonly Lock _pageGate = new();
    private int _activePages;
    private int _loads;
    private int _disposed;
    public GpuWorkerTileModel(GpuWorker worker, UpscaleModelInfo info, string path, GpuTarget? target = null) {
        _worker = worker;
        _model = info.Id.Value;
        _path = path;
        _target = target ?? new GpuTarget(worker.Device, "");
        ContextCrop = OpenVinoTileModel.ContextCropOf(path);
        _worker.ModelOpened(_model);
    }

    public override UpscaleEngineKind Kind => UpscaleEngineKind.OpenVinoGpu;
    public override int ContextCrop { get; }
    public override bool HalfInput => false;
    public override bool HalfOutput => false;
    public override bool ReleaseTileBuffers() {
        lock (_pageGate) return _activePages == 0 && _sharedPool.Clear();
    }

    internal override int Compiles => Volatile.Read(ref _loads);
    internal override (int Width, int Height)? CompiledShape => _worker.ShapeOf(_model);
    internal GpuWorker Worker => _worker;
    public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers) =>
        Prepare(contextWidth, contextHeight, modelScale, workers, CancellationToken.None);
    public override TilePage Prepare(int contextWidth, int contextHeight, int modelScale, int workers, CancellationToken ct) {
        if (contextWidth > GpuTileMap.MaxContext || contextHeight > GpuTileMap.MaxContext || modelScale > GpuTileMap.MaxModelScale)
            throw new InvalidOperationException($"A {contextWidth}x{contextHeight} context is past the GPU's limit.");
        var lease = _worker.EnterPage(ct);
        try {
            var map = _worker.Load(_model, _path, contextWidth, contextHeight, ContextCrop, modelScale, _target, out var compiled);
            if (compiled) Interlocked.Increment(ref _loads);
            lock (_pageGate) _activePages++;
            return new Page(this, lease, map, workers);
        } catch {
            lease.Dispose();
            throw;
        }
    }

    private void ReleasePage() {
        lock (_pageGate) _activePages--;
    }

    public override void Dispose() {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) {
            _sharedPool.Dispose();
            DisposeBufferPool();
            _worker.ModelClosed(_model);
        }
    }

    private sealed class Page(GpuWorkerTileModel owner, IDisposable lease, GpuTileMap map, int workers) : TilePage {
        private int _slots;
        private int _disposed;
        public override int Concurrency => workers;
        public override TileBuffers CreateBuffers(TileModel model, int contextWidth, int contextHeight, int modelScale, int outputScale) {
            var slot = Interlocked.Increment(ref _slots) - 1;
            return slot < GpuTileMap.Slots
                ? owner._sharedPool.Rent(map, slot, model.ContextCrop, contextWidth, contextHeight, modelScale, outputScale)
                : throw new InvalidOperationException($"A GPU page has {GpuTileMap.Slots} slots.");
        }
        public override TileRunner CreateRunner(TileBuffers buffers, CancellationToken stop) =>
            new Runner(owner, ((SharedTileBuffers)buffers).Slot);
        public override void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) try { lease.Dispose(); } finally { owner.ReleasePage(); }
        }
    }

    private sealed class Runner(GpuWorkerTileModel owner, int slot) : TileRunner {
        public override void Run(CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            owner._worker.Run(owner._model, slot, ct);
        }
        public override void Dispose() { }
    }
}
