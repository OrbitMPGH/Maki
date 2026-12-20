namespace Maki.Api.Services.Upscaling;

internal sealed class TileWorkerPool(TimeSpan? idleTimeout = null) : IDisposable {
    internal const int MaxIdleWorkers = 24;
    internal static readonly TimeSpan DefaultIdleTimeout = Secs(15);
    readonly Lock _lock = new();
    readonly List<Worker> _idle = [];
    readonly TimeSpan _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
    bool _disposed;
    internal int IdleCount { get { lock (_lock) return _idle.Count; } }
    public Task Run(Action work) {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatch(new WorkItem(work, ExecutionContext.Capture(), done));
        return done.Task;
    }

    public Task<T> Run<T>(Func<T> work) {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatch(new WorkItem(() => {
            T result = default!;
            Exception? failure = null;
            try { result = work(); } catch (Exception ex) { failure = ex; } finally { NativeHeap.FlushThreadCache(); }
            if (failure is not null) done.TrySetException(failure);
            else done.TrySetResult(result);
        }, ExecutionContext.Capture(), null));
        return done.Task;
    }

    void Dispatch(WorkItem item) {
        lock (_lock)
            if (!_disposed && _idle.Count > 0) {
                var last = _idle.Count - 1;
                var reused = _idle[last];
                _idle.RemoveAt(last);
                reused.Assign(item);
                return;
            }
        new Worker(this, item).Start();
    }

    public void Trim() { lock (_lock) WakeIdleToExitLocked(); }
    public void Dispose() {
        lock (_lock) {
            if (_disposed) return;
            _disposed = true;
            WakeIdleToExitLocked();
        }
    }

    void WakeIdleToExitLocked() {
        if (_idle.Count == 0) return;
        foreach (var worker in _idle) worker.StopLocked();
        _idle.Clear();
    }

    readonly record struct WorkItem(Action Work, ExecutionContext? Context, TaskCompletionSource? Done);
    static readonly ContextCallback InvokeWork = static state => ((Action)state!)();
    class Worker(TileWorkerPool pool, WorkItem initialItem) {
        readonly ManualResetEventSlim _wake = new(false);
        WorkItem _item = initialItem;
        bool _hasItem = true;
        bool _inIdle;
        public void Start() {
            var thread = new Thread(Loop) { IsBackground = true, Name = "maki-upscale-worker" };
            using (ExecutionContext.SuppressFlow()) thread.Start();
        }

        public void Assign(WorkItem item) { _inIdle = false; _item = item; _hasItem = true; _wake.Set(); }
        public void StopLocked() { _inIdle = false; _wake.Set(); }
        void Loop() {
            var item = _item;
            _item = default;
            _hasItem = false;
            try {
                while (true) {
                    Exception? failure = null;
                    try {
                        if (item.Context is not null) ExecutionContext.Run(item.Context, InvokeWork, item.Work);
                        else item.Work();
                    } catch (Exception ex) { failure = ex; } finally {
                        item.Context?.Dispose();
                        if (item.Done is not null) NativeHeap.FlushThreadCache();
                    }
                    if (item.Done is not null)
                        if (failure is not null) item.Done.TrySetException(failure);
                        else item.Done.TrySetResult();
                    item = default;
                    lock (pool._lock) {
                        if (pool._disposed || pool._idle.Count >= MaxIdleWorkers) return;
                        _wake.Reset();
                        _inIdle = true;
                        pool._idle.Add(this);
                    }
                    _wake.Wait(pool._idleTimeout);
                    lock (pool._lock) {
                        if (_hasItem) { item = _item; _item = default; _hasItem = false; continue; }
                        if (_inIdle) { pool._idle.Remove(this); _inIdle = false; }
                        return;
                    }
                }
            } finally { _wake.Dispose(); }
        }
    }
}
