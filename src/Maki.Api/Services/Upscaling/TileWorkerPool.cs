using Maki.Core.Io;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// Reusable background threads for the upscaler's blocking tile workers and streamed encoders, so a page neither
/// starts new OS threads nor blocks the .NET thread pool. Idle threads exit after <see cref="DefaultIdleTimeout"/>
/// or at once on <see cref="Trim"/> and <see cref="Dispose"/>.
/// </summary>
internal sealed class TileWorkerPool : IDisposable
{
    internal const int MaxIdleWorkers = 24;
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private readonly List<Worker> _idle = [];
    private readonly TimeSpan _idleTimeout;
    private bool _disposed;

    public TileWorkerPool(TimeSpan? idleTimeout = null) =>
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;

    /// <summary>Idle threads currently parked for reuse. Tests only.</summary>
    internal int IdleCount
    {
        get
        {
            lock (_lock)
            {
                return _idle.Count;
            }
        }
    }

    public Task Run(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = ExecutionContext.Capture();
        Dispatch(new WorkItem(work, context, done));
        return done.Task;
    }

    public Task<T> Run<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = ExecutionContext.Capture();
        Dispatch(new WorkItem(() =>
        {
            T result = default!;
            Exception? failure = null;
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                // Before completion is published, so the caller's PurgeAllocator() sees this thread's frees.
                NativeHeap.FlushThreadCache();
            }

            if (failure is not null)
            {
                done.TrySetException(failure);
            }
            else
            {
                done.TrySetResult(result);
            }
        }, context, null));
        return done.Task;
    }

    private void Dispatch(WorkItem item)
    {
        lock (_lock)
        {
            if (!_disposed && _idle.Count > 0)
            {
                var last = _idle.Count - 1;
                var reused = _idle[last];
                _idle.RemoveAt(last);
                reused.Assign(item);
                return;
            }
        }

        var worker = new Worker(this, item);
        worker.Start();
    }

    public void Trim()
    {
        lock (_lock)
        {
            WakeIdleToExitLocked();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            WakeIdleToExitLocked();
        }
    }

    private void WakeIdleToExitLocked()
    {
        if (_idle.Count == 0)
        {
            return;
        }

        foreach (var worker in _idle)
        {
            worker.StopLocked();
        }

        _idle.Clear();
    }

    private readonly record struct WorkItem(Action Work, ExecutionContext? Context, TaskCompletionSource? Done);

    private static readonly ContextCallback InvokeWork = static state => ((Action)state!)();

    private sealed class Worker(TileWorkerPool pool, WorkItem initialItem)
    {
        private readonly ManualResetEventSlim _wake = new(false);
        private WorkItem _item = initialItem;
        private bool _hasItem = true;
        private bool _inIdle;

        public void Start()
        {
            var thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "maki-upscale-worker",
            };
            // Each item runs under its own captured context, so the thread starts with none.
            using (ExecutionContext.SuppressFlow())
            {
                thread.Start();
            }
        }

        // Called under pool._lock while _inIdle is true (this thread cannot exit or dispose _wake until it acquires pool._lock).
        public void Assign(WorkItem item)
        {
            _inIdle = false;
            _item = item;
            _hasItem = true;
            _wake.Set();
        }

        // Called under pool._lock while _inIdle is true.
        public void StopLocked()
        {
            _inIdle = false;
            _wake.Set();
        }

        private void Loop()
        {
            var item = _item;
            _item = default;
            _hasItem = false;
            try
            {
                while (true)
                {
                    Exception? failure = null;
                    try
                    {
                        if (item.Context is not null)
                        {
                            ExecutionContext.Run(item.Context, InvokeWork, item.Work);
                        }
                        else
                        {
                            item.Work();
                        }
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        item.Context?.Dispose();
                        if (item.Done is not null)
                        {
                            NativeHeap.FlushThreadCache();
                        }
                    }

                    if (item.Done is not null)
                    {
                        if (failure is not null)
                        {
                            item.Done.TrySetException(failure);
                        }
                        else
                        {
                            item.Done.TrySetResult();
                        }
                    }

                    item = default;

                    lock (pool._lock)
                    {
                        if (pool._disposed || pool._idle.Count >= MaxIdleWorkers)
                        {
                            return;
                        }

                        _wake.Reset();
                        _inIdle = true;
                        pool._idle.Add(this);
                    }

                    _wake.Wait(pool._idleTimeout);

                    lock (pool._lock)
                    {
                        if (_hasItem)
                        {
                            item = _item;
                            _item = default;
                            _hasItem = false;
                            continue;
                        }

                        if (_inIdle)
                        {
                            pool._idle.Remove(this);
                            _inIdle = false;
                        }

                        return;
                    }
                }
            }
            finally
            {
                _wake.Dispose();
            }
        }
    }
}
